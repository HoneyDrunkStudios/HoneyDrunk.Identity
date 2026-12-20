using Azure.Core;

namespace HoneyDrunk.Identity.Api.Configuration;

/// <summary>
/// Caches the Microsoft Entra token that Identity presents to the Pulse collector, so telemetry
/// export signs in once per token lifetime rather than once per batch.
/// </summary>
/// <remarks>
/// A failed sign-in returns no token and the batch is sent without one; the collector then still
/// forwards it to its other sinks but does not store it. Sign-in is retried after one minute.
/// </remarks>
public sealed partial class PulseAccessToken : IDisposable
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FailureBackoff = TimeSpan.FromMinutes(1);

    // Shorter than the exporter's 10-second request timeout, so a stalled sign-in backs off.
    private static readonly TimeSpan SignInPatience = TimeSpan.FromSeconds(5);

    private readonly TokenCredential credential;
    private readonly TokenRequestContext request;
    private readonly TimeProvider time;
    private readonly ILogger<PulseAccessToken> logger;
    private readonly SemaphoreSlim gate = new(1, 1);
    private volatile Cached? cached;
    private DateTimeOffset retryAt = DateTimeOffset.MinValue;

    /// <summary>Initializes a new instance of the <see cref="PulseAccessToken"/> class.</summary>
    /// <param name="credential">The credential that signs in, normally the app's managed identity.</param>
    /// <param name="scope">The collector scope, <c>&lt;audience&gt;/.default</c>.</param>
    /// <param name="time">The clock used for token expiry.</param>
    /// <param name="logger">Receives sign-in failures, never token values.</param>
    public PulseAccessToken(TokenCredential credential, string scope, TimeProvider time, ILogger<PulseAccessToken> logger)
    {
        ArgumentNullException.ThrowIfNull(credential);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        this.credential = credential;
        this.request = new TokenRequestContext([scope]);
        this.time = time;
        this.logger = logger;
    }

    /// <summary>Returns a valid token, signing in only when the cached one is due for refresh.</summary>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The bearer token, or <see langword="null"/> while sign-in is failing.</returns>
    public string? Get(CancellationToken cancellationToken)
    {
        if (this.Current() is { } token)
            return token;
        this.gate.Wait(cancellationToken);
        try
        {
            if (this.Settled(out var settled))
                return settled;
            using var patience = Patience(cancellationToken);
            return this.Store(this.credential.GetToken(this.request, patience.Token));
        }
        catch (Exception error) when (IsSignInFailure(error, cancellationToken))
        {
            return this.Failed(error);
        }
        finally
        {
            this.gate.Release();
        }
    }

    /// <summary>Returns a valid token, signing in only when the cached one is due for refresh.</summary>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The bearer token, or <see langword="null"/> while sign-in is failing.</returns>
    public async ValueTask<string?> GetAsync(CancellationToken cancellationToken)
    {
        if (this.Current() is { } token)
            return token;
        await this.gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (this.Settled(out var settled))
                return settled;
            using var patience = Patience(cancellationToken);
            return this.Store(await this.credential.GetTokenAsync(this.request, patience.Token).ConfigureAwait(false));
        }
        catch (Exception error) when (IsSignInFailure(error, cancellationToken))
        {
            return this.Failed(error);
        }
        finally
        {
            this.gate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose() => this.gate.Dispose();

    // The caller's cancellation propagates; the sign-in time limit counts as a failure.
    private static bool IsSignInFailure(Exception error, CancellationToken cancellationToken) =>
        error is not OperationCanceledException || !cancellationToken.IsCancellationRequested;

    [LoggerMessage(EventId = 4100, Level = LogLevel.Warning,
        Message = "Pulse collector sign-in failed ({ErrorType}); telemetry is sent without a token and retried in one minute.")]
    private static partial void LogSignInFailed(ILogger logger, string errorType);

    private static CancellationTokenSource Patience(CancellationToken cancellationToken)
    {
        var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        patience.CancelAfter(SignInPatience);
        return patience;
    }

    // Inside the gate: another caller may have signed in, or sign-in is backing off.
    private bool Settled(out string? token)
    {
        token = this.Current();
        return token is not null || this.time.GetUtcNow() < this.retryAt;
    }

    private string? Current()
    {
        var token = this.cached;
        return token is not null && this.time.GetUtcNow() < token.RefreshAt ? token.Value : null;
    }

    private string Store(AccessToken issued)
    {
        var refreshAt = issued.RefreshOn ?? issued.ExpiresOn - RefreshMargin;
        this.cached = new Cached(issued.Token, refreshAt < issued.ExpiresOn ? refreshAt : issued.ExpiresOn);
        this.retryAt = DateTimeOffset.MinValue;
        return issued.Token;
    }

    private string? Failed(Exception error)
    {
        this.retryAt = this.time.GetUtcNow() + FailureBackoff;
        this.cached = null;
        LogSignInFailed(this.logger, error.GetType().Name);
        return null;
    }

    private sealed record Cached(string Value, DateTimeOffset RefreshAt);
}
