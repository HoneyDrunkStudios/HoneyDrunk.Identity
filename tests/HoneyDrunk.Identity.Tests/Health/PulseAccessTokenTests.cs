using Azure.Core;
using HoneyDrunk.Identity.Api.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace HoneyDrunk.Identity.Tests.Health;

/// <summary>Verifies that Pulse export signs in once per token lifetime, not once per batch.</summary>
public sealed class PulseAccessTokenTests
{
    private const string Scope = "pulse-audience/.default";

    /// <summary>One token serves every batch until its refresh time.</summary>
    [Fact]
    public void ReusesTheTokenUntilFiveMinutesBeforeItExpires()
    {
        var time = new StepTime();
        var credential = new CountingCredential(time, TimeSpan.FromMinutes(60));
        using var token = new PulseAccessToken(credential, Scope, time, NullLogger<PulseAccessToken>.Instance);

        Assert.Equal("token-1", token.Get(CancellationToken.None));
        Assert.Equal("token-1", token.Get(CancellationToken.None));
        time.Advance(TimeSpan.FromMinutes(54));
        Assert.Equal("token-1", token.Get(CancellationToken.None));
        Assert.Equal(1, credential.Calls);

        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal("token-2", token.Get(CancellationToken.None));
        Assert.Equal(2, credential.Calls);
        Assert.Equal([Scope, Scope], credential.Scopes);
    }

    /// <summary>The credential's own refresh hint wins over the expiry margin.</summary>
    [Fact]
    public void RefreshesAtTheCredentialsRefreshHint()
    {
        var time = new StepTime();
        var credential = new CountingCredential(time, TimeSpan.FromMinutes(60), refreshAfter: TimeSpan.FromMinutes(30));
        using var token = new PulseAccessToken(credential, Scope, time, NullLogger<PulseAccessToken>.Instance);

        Assert.Equal("token-1", token.Get(CancellationToken.None));
        time.Advance(TimeSpan.FromMinutes(29));
        Assert.Equal("token-1", token.Get(CancellationToken.None));
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal("token-2", token.Get(CancellationToken.None));
    }

    /// <summary>A failed sign-in sends anonymously and waits a minute before asking again.</summary>
    /// <returns>The asynchronous verification.</returns>
    [Fact]
    public async Task BacksOffAfterAFailedSignIn()
    {
        var time = new StepTime();
        var credential = new CountingCredential(time, TimeSpan.FromMinutes(60)) { Fail = true };
        using var token = new PulseAccessToken(credential, Scope, time, NullLogger<PulseAccessToken>.Instance);

        Assert.Null(token.Get(CancellationToken.None));
        Assert.Null(await token.GetAsync(CancellationToken.None));
        time.Advance(TimeSpan.FromSeconds(59));
        Assert.Null(token.Get(CancellationToken.None));
        Assert.Equal(1, credential.Calls);

        credential.Fail = false;
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("token-2", await token.GetAsync(CancellationToken.None));
        Assert.Equal(2, credential.Calls);
    }

    /// <summary>Concurrent exporters share one sign-in.</summary>
    /// <returns>The asynchronous verification.</returns>
    [Fact]
    public async Task ConcurrentCallersShareOneSignIn()
    {
        var time = new StepTime();
        using var release = new ManualResetEventSlim();
        var credential = new CountingCredential(time, TimeSpan.FromMinutes(60)) { Hold = release };
        using var token = new PulseAccessToken(credential, Scope, time, NullLogger<PulseAccessToken>.Instance);

        var callers = Enumerable.Range(0, 8).Select(index => index % 2 == 0
            ? Task.Run(() => token.GetAsync(CancellationToken.None).AsTask())
            : Task.Run(() => token.Get(CancellationToken.None))).ToArray();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (credential.Calls == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        await Task.Delay(200);
        release.Set();
        var results = await Task.WhenAll(callers);

        Assert.All(results, result => Assert.Equal("token-1", result));
        Assert.Equal(1, credential.Calls);
    }

    /// <summary>A manually advanced clock.</summary>
    internal sealed class StepTime : TimeProvider
    {
        private DateTimeOffset now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

        /// <inheritdoc />
        public override DateTimeOffset GetUtcNow() => this.now;

        /// <summary>Moves the clock forward.</summary>
        /// <param name="step">The time to add.</param>
        public void Advance(TimeSpan step) => this.now += step;
    }

    /// <summary>A credential that counts sign-ins and numbers its tokens.</summary>
    /// <param name="time">The clock tokens expire against.</param>
    /// <param name="lifetime">Each token's lifetime.</param>
    /// <param name="refreshAfter">Optional refresh hint after issue.</param>
    internal sealed class CountingCredential(TimeProvider time, TimeSpan lifetime, TimeSpan? refreshAfter = null) : TokenCredential
    {
        private int calls;

        /// <summary>Gets the number of sign-ins.</summary>
        public int Calls => Volatile.Read(ref this.calls);

        /// <summary>Gets the scopes requested, in order.</summary>
        public List<string> Scopes { get; } = [];

        /// <summary>Gets or sets a value indicating whether sign-in fails.</summary>
        public bool Fail { get; set; }

        /// <summary>Gets or sets a signal each sign-in waits for, up to ten seconds.</summary>
        public ManualResetEventSlim? Hold { get; set; }

        /// <inheritdoc />
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            var number = Interlocked.Increment(ref this.calls);
            lock (this.Scopes)
                this.Scopes.AddRange(requestContext.Scopes);
            this.Hold?.Wait(TimeSpan.FromSeconds(10), cancellationToken);
            if (this.Fail)
                throw new InvalidOperationException("No identity available.");
            var issued = time.GetUtcNow();
            return new AccessToken($"token-{number}", issued + lifetime, issued + refreshAfter);
        }

        /// <inheritdoc />
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(this.GetToken(requestContext, cancellationToken));
    }
}
