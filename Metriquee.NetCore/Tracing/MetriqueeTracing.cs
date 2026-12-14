using System.Diagnostics;
using System.Reflection;
using Metriquee.NetCore.Options;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Instrumentation.AspNetCore;
using OpenTelemetry.Instrumentation.Http;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Metriquee.NetCore.Tracing;

/// <summary>
///     Sets up the official OpenTelemetry .NET SDK for <see cref="TracingOptions" />: ASP.NET Core and HttpClient
///     instrumentation, the app's sources, and an OTLP/HTTP exporter to <c>{ingest}/v1/traces</c> with the ingest
///     key as <c>X-Api-Key</c>. The exporter is created when the tracer provider starts, from the options as they
///     are then (appsettings included); without a connection string nothing is exported.
/// </summary>
internal static class MetriqueeTracing
{
    public const string TracesPath = "/v1/traces";

    public static void AddMetriqueeTracing(this IServiceCollection services, TracingOptions probe)
    {
        if (!probe.IsEnabled) return;

        // Requests the SDK does not record (Http.ExcludedPaths, e.g. health probes) get no span either.
        services.AddOptions<AspNetCoreTraceInstrumentationOptions>()
            .Configure<IOptions<MetriqueeOptions>>((o, metriquee) =>
            {
                var previous = o.Filter;
                o.Filter = context => !IsExcluded(context, metriquee.Value) && (previous?.Invoke(context) ?? true);
            });
        // Metriquee's own calls (batches, log-level rules) are not part of the app's traces.
        services.AddOptions<HttpClientTraceInstrumentationOptions>()
            .Configure<IOptions<MetriqueeOptions>>((o, metriquee) =>
            {
                var previous = o.FilterHttpRequestMessage;
                o.FilterHttpRequestMessage = request =>
                    !IsToMetriquee(request.RequestUri, metriquee.Value) && (previous?.Invoke(request) ?? true);
            });

        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddDetector(sp =>
                new MetriqueeResourceDetector(sp.GetRequiredService<IOptions<MetriqueeOptions>>().Value)))
            .WithTracing(tracing =>
            {
                tracing.AddAspNetCoreInstrumentation();
                if (probe.HttpClientSpans) tracing.AddHttpClientInstrumentation();
                if (probe.Sources.Count > 0) tracing.AddSource([.. probe.Sources]);

                tracing.SetSampler(sp =>
                {
                    var rate = sp.GetRequiredService<IOptions<MetriqueeOptions>>().Value.Tracing.SampleRate;
                    return new ParentBasedSampler(rate >= 1
                        ? new AlwaysOnSampler()
                        : new TraceIdRatioBasedSampler(Math.Clamp(rate, 0, 1)));
                });

                tracing.AddProcessor(sp =>
                {
                    var options = sp.GetRequiredService<IOptions<MetriqueeOptions>>().Value;
                    return ExporterOptions(options) is { } exporter
                        ? new BatchActivityExportProcessor(new OtlpTraceExporter(exporter))
                        : new NoExportProcessor();
                });
            });
    }

    /// <summary>The OTLP exporter settings for the app's connection string; null when nothing is to be sent.</summary>
    internal static OtlpExporterOptions? ExporterOptions(MetriqueeOptions options)
    {
        if (!options.Tracing.IsEnabled || !options.Sender.IsConfigured || options.Sender.BaseUrl.Length == 0)
            return null;

        return new OtlpExporterOptions
        {
            Endpoint = new Uri(options.Sender.BaseUrl + TracesPath),
            Protocol = OtlpExportProtocol.HttpProtobuf,
            Headers = $"X-Api-Key={options.Sender.ApiKey}",
            TimeoutMilliseconds = Math.Max(1, options.Batch.RequestTimeoutSeconds) * 1000
        };
    }

    internal static bool IsToMetriquee(Uri? uri, MetriqueeOptions options)
    {
        var baseUrl = options.Sender.BaseUrl;
        return uri is not null && baseUrl.Length > 0
                               && uri.AbsoluteUri.StartsWith(baseUrl + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsExcluded(HttpContext context, MetriqueeOptions options)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        return options.Http.ExcludedPaths.Any(excluded => path.StartsWith(excluded, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>service.name, service.version, deployment.environment.name and host.name from the SDK's options.</summary>
    private sealed class MetriqueeResourceDetector(MetriqueeOptions options) : IResourceDetector
    {
        public Resource Detect()
        {
            var attributes = new List<KeyValuePair<string, object>>
            {
                new("service.name", options.Tracing.ServiceName is { Length: > 0 } name
                    ? name
                    : Assembly.GetEntryAssembly()?.GetName().Name ?? "unknown_service")
            };
            if (options.Resource.Release.Length > 0) attributes.Add(new("service.version", options.Resource.Release));
            if (options.Resource.Environment.Length > 0)
                attributes.Add(new("deployment.environment.name", options.Resource.Environment));
            if (options.Resource.Host.Length > 0) attributes.Add(new("host.name", options.Resource.Host));
            return new Resource(attributes);
        }
    }

    // Stands in for the exporter when there is no connection string: spans are made (trace ids still tie
    // requests, exceptions and logs together) but go nowhere.
    private sealed class NoExportProcessor : BaseProcessor<Activity>;
}
