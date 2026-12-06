using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace FamilyTree.ServiceDefaults;

/// <summary>
/// Defense-in-depth span scrubber registered before OTLP export. Strips any
/// non-allowlisted tag, status description, or tracestate and drops spans that
/// carry non-allowlisted display names, links, events, or ambient baggage.
/// </summary>
public sealed class FamilyTelemetryScrubberProcessor : BaseProcessor<Activity>
{
    public override void OnEnd(Activity data)
    {
        if (data is null)
            return;

        if (!FamilyTelemetry.IsAllowedDisplayName(data.DisplayName))
        {
            data.DisplayName = "familytree.scrubbed";
            data.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
        }

        if (data.Events.Any() || data.Baggage.Any() || data.Links.Any())
            data.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;

        if (!string.IsNullOrEmpty(data.TraceStateString))
            data.TraceStateString = null;

        if (!string.IsNullOrEmpty(data.StatusDescription))
            data.SetStatus(data.Status, null);

        var rejectedKeys = data.TagObjects
            .Where(tag => !FamilyTelemetry.IsAllowedTag(tag.Key, tag.Value))
            .Select(tag => tag.Key)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        foreach (var key in rejectedKeys)
        {
            while (data.TagObjects.Any(tag => string.Equals(tag.Key, key, StringComparison.Ordinal)))
                data.SetTag(key, null);
        }
    }
}

/// <summary>
/// Privacy-first opt-in OpenTelemetry. Default = no SDK exporter, no network output.
/// Local Aspire can opt in using OTLP over localhost. Remote OTLP requires
/// explicit owner approval, HTTPS (TLS), mandatory span scrubbing, and a bounded
/// sampling policy.
/// </summary>
public static class ObservabilityExtensions
{
    public const double DefaultRemoteSamplingRatio = 0.1;
    public const double MaxRemoteSamplingRatio = 0.25;

    public static IServiceCollection AddFamilyTreeObservability(
        this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        if (!bool.TryParse(configuration["FAMILYTREE_OTLP_ENABLED"], out var enabled) || !enabled)
            return services;

        var endpointText = configuration["OTEL_EXPORTER_OTLP_ENDPOINT"];
        if (!Uri.TryCreate(endpointText, UriKind.Absolute, out var endpoint)
            || endpoint.Scheme is not ("http" or "https")
            || !string.IsNullOrEmpty(endpoint.UserInfo)
            || !string.IsNullOrEmpty(endpoint.Query)
            || !string.IsNullOrEmpty(endpoint.Fragment))
        {
            throw new InvalidOperationException(
                "Opt-in OTLP requires an explicit HTTP(S) OTEL_EXPORTER_OTLP_ENDPOINT without credentials, query, or fragment.");
        }

        // No silent remote exporting. Remote OTLP requires explicit owner
        // approval, TLS (HTTPS), active scrubbing, and bounded sampling.
        if (!endpoint.IsLoopback)
        {
            if (!string.Equals(configuration["FAMILYTREE_REMOTE_OTLP_APPROVED"],
                "true", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "Remote OTLP is disabled until a specific privacy and cost approval is given.");
            }

            if (!string.Equals(endpoint.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "Remote OTLP requires HTTPS (TLS).");
            }
        }

        var scrubberSetting = configuration["FAMILYTREE_OTLP_SCRUBBER_ENABLED"];
        if (!string.IsNullOrWhiteSpace(scrubberSetting) &&
            !string.Equals(scrubberSetting, "true", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Telemetry scrubber policy cannot be disabled.");
        }

        var samplingRatio = ResolveSamplingRatio(configuration["FAMILYTREE_OTLP_SAMPLING_RATIO"], endpoint.IsLoopback);
        var protocol = ResolveProtocol(configuration["OTEL_EXPORTER_OTLP_PROTOCOL"]);
        Sampler sampler = samplingRatio >= 1.0
            ? new AlwaysOnSampler()
            : new TraceIdRatioBasedSampler(samplingRatio);

        services.AddOpenTelemetry()
            .WithTracing(tracing => tracing
                .AddSource(FamilyTelemetry.SourceName)
                .SetSampler(sampler)
                .AddProcessor(new FamilyTelemetryScrubberProcessor())
                .AddOtlpExporter(options =>
                {
                    options.Endpoint = protocol == OtlpExportProtocol.HttpProtobuf
                        ? SignalEndpoint(endpoint, "traces") : endpoint;
                    options.Protocol = protocol;
                }))
            .WithMetrics(metrics => metrics
                .AddMeter(FamilyTelemetry.SourceName)
                .AddOtlpExporter(options =>
                {
                    options.Endpoint = protocol == OtlpExportProtocol.HttpProtobuf
                        ? SignalEndpoint(endpoint, "metrics") : endpoint;
                    options.Protocol = protocol;
                }));

        // Do not export framework/application logs. Their arbitrary text could
        // include names, user-supplied values or path/query contents.
        return services;
    }

    private static double ResolveSamplingRatio(string? raw, bool isLoopback)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return isLoopback ? 1.0 : DefaultRemoteSamplingRatio;

        var maxRatio = isLoopback ? 1.0 : MaxRemoteSamplingRatio;
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var ratio)
            || !double.IsFinite(ratio) || ratio <= 0.0 || ratio > maxRatio)
        {
            throw new InvalidOperationException(
                "Invalid FAMILYTREE_OTLP_SAMPLING_RATIO for target OTLP endpoint.");
        }

        return ratio;
    }

    private static OtlpExportProtocol ResolveProtocol(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) ||
            string.Equals(raw, "grpc", StringComparison.OrdinalIgnoreCase))
            return OtlpExportProtocol.Grpc;
        if (string.Equals(raw, "http/protobuf", StringComparison.OrdinalIgnoreCase))
            return OtlpExportProtocol.HttpProtobuf;
        throw new InvalidOperationException(
            "Unsupported OTEL_EXPORTER_OTLP_PROTOCOL; expected 'grpc' or 'http/protobuf'.");
    }

    private static Uri SignalEndpoint(Uri endpoint, string signal)
    {
        var builder = new UriBuilder(endpoint)
        {
            Path = endpoint.AbsolutePath.TrimEnd('/') + "/v1/" + signal
        };
        return builder.Uri;
    }
}
