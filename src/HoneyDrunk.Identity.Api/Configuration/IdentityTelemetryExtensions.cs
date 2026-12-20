using Azure.Core;
using Azure.Identity;
using HoneyDrunk.Telemetry.Abstractions.Conventions;
using HoneyDrunk.Telemetry.OpenTelemetry.Extensions;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace HoneyDrunk.Identity.Api.Configuration;

/// <summary>Preserves HoneyDrunk resources and instrumentation with HTTP signal routing.</summary>
public static class IdentityTelemetryExtensions
{
    /// <summary>The collector's Entra audience (the client ID of its app registration); not a secret.</summary>
    public const string PulseAudienceKey = "Pulse:Audience";

    // OpenTelemetry's documented IHttpClientFactory client names for its OTLP HTTP exporters.
    private static readonly string[] ExporterClients = ["OtlpTraceExporter", "OtlpMetricExporter", "OtlpLogExporter"];

    /// <summary>Registers telemetry for the public Pulse HTTP receiver.</summary>
    /// <param name="services">Application services.</param>
    /// <param name="configuration">Runtime configuration.</param>
    /// <param name="environment">Host environment name.</param>
    /// <param name="pulseCredential">Signs in to Pulse; defaults to the app's managed identity.</param>
    /// <returns>The configured services.</returns>
    /// <remarks>
    /// When <see cref="PulseAudienceKey"/> is set, every export carries a cached Microsoft Entra
    /// token for that audience, so the collector stores Identity's telemetry.
    /// </remarks>
    public static IServiceCollection AddIdentityTelemetry(
        this IServiceCollection services, IConfiguration configuration, string environment, TokenCredential? pulseCredential = null)
    {
        var endpoint = configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]
            ?? throw new InvalidOperationException("Configure OTEL_EXPORTER_OTLP_ENDPOINT for the deployed telemetry collector.");
        var baseUri = new Uri(endpoint, UriKind.Absolute);
        var audience = configuration[PulseAudienceKey];
        if (!string.IsNullOrWhiteSpace(audience))
            services.AddPulseSignIn(baseUri, audience.Trim(), pulseCredential);

        // The pinned HoneyDrunk exporter assigns one literal URL to all signals.
        // Retain its resource conventions; UseOtlpExporter supplies the signal paths.
        services.AddHoneyDrunkOpenTelemetry(options =>
        {
            options.ServiceName = "honeydrunk-identity";
            options.Environment = environment;
            options.EnableTracing = false;
            options.EnableMetrics = false;
            options.EnableLogging = false;
        });
        services.AddOpenTelemetry()
            .WithTracing(tracing => tracing
                .AddSource(
                    TelemetryNames.ActivitySources.PulseCollector,
                    TelemetryNames.ActivitySources.Kernel,
                    TelemetryNames.ActivitySources.Transport,
                    TelemetryNames.ActivitySources.Vault,
                    TelemetryNames.GetActivitySourceName("honeydrunk-identity"),
                    "HoneyDrunk.Data")
                .AddAspNetCoreInstrumentation(options => options.RecordException = true)
                .AddHttpClientInstrumentation(options => options.RecordException = true))
            .WithMetrics(metrics => metrics
                .AddMeter(
                    TelemetryNames.Meters.PulseCollector,
                    TelemetryNames.Meters.Kernel,
                    TelemetryNames.GetMeterName("honeydrunk-identity"))
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation()
                .AddProcessInstrumentation())
            .UseOtlpExporter(OtlpExportProtocol.HttpProtobuf, baseUri);
        return services;
    }

    private static void AddPulseSignIn(this IServiceCollection services, Uri collector, string audience, TokenCredential? credential)
    {
        if (collector.Scheme != Uri.UriSchemeHttps && !collector.IsLoopback)
            throw new InvalidOperationException("A Pulse token is sent only to an HTTPS collector; use an HTTPS OTEL_EXPORTER_OTLP_ENDPOINT.");
        var scope = audience.EndsWith("/.default", StringComparison.Ordinal) ? audience : audience + "/.default";
        services.AddSingleton(provider => new PulseAccessToken(
            credential ?? new DefaultAzureCredential(),
            scope,
            provider.GetService<TimeProvider>() ?? TimeProvider.System,
            provider.GetRequiredService<ILogger<PulseAccessToken>>()));
        foreach (var client in ExporterClients)
        {
            services.AddHttpClient(client)
                .AddHttpMessageHandler(provider => new PulseTokenHandler(provider.GetRequiredService<PulseAccessToken>()));
        }
    }
}
