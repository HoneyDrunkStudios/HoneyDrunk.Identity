using System.Net.Http.Headers;

namespace HoneyDrunk.Identity.Api.Configuration;

/// <summary>Adds the cached Pulse collector token to each OTLP export request.</summary>
/// <remarks>The OTLP HTTP exporter sends synchronously, so both send paths are covered.</remarks>
/// <param name="token">The shared token cache.</param>
public sealed class PulseTokenHandler(PulseAccessToken token) : DelegatingHandler
{
    /// <inheritdoc />
    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        Authorize(request, token.Get(cancellationToken));
        return base.Send(request, cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        Authorize(request, await token.GetAsync(cancellationToken).ConfigureAwait(false));
        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private static void Authorize(HttpRequestMessage request, string? value)
    {
        if (value is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", value);
    }
}
