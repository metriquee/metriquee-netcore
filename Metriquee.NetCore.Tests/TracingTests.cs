using System.Diagnostics;
using Metriquee.NetCore.Abstractions;
using Metriquee.NetCore.Extensions;
using Metriquee.NetCore.Options;
using Metriquee.NetCore.Tracing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Instrumentation.Http;
using OpenTelemetry.Trace;
using Xunit;

namespace Metriquee.NetCore.Tests;

/// <summary>
///     ActivitySource listeners are process-wide: another test's tracer provider would see (and sample) these
///     requests too, so the tracing tests run alone.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class TracingCollection
{
    public const string Name = "Tracing";
}

/// <summary>3.3: OpenTelemetry tracing set up by AddMetriquee and exported over OTLP.</summary>
[Collection(TracingCollection.Name)]
public class TracingTests
{
    private const string Connection = "https://mq_test_key@metriquee.invalid/ingest";
    private static readonly ActivitySource Shop = new("Tests.Shop");

    private static async Task<(IHost Host, RecordingSink Sink, List<Activity> Spans)> StartAsync(
        Action<MetriqueeOptions>? configure = null)
    {
        var sink = new RecordingSink();
        var spans = new List<Activity>();
        var host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddSingleton<IIngestSink>(sink);
                    services.AddMetriquee(o =>
                    {
                        o.Metrics.IsEnabled = false;
                        o.Health.IsEnabled = false;
                        o.Console.Enabled = false;
                        o.Logs.IsEnabled = false;
                        o.Sender.ConnectionString = Connection;
                        o.Resource.Environment = "Staging";
                        o.Resource.Release = "1.4.2";
                        o.Tracing.ServiceName = "shop";
                        o.Tracing.Sources.Add("Tests.Shop");
                        o.Http.ExcludedPaths.Add("/health");
                        configure?.Invoke(o);
                    });
                    services.ConfigureOpenTelemetryTracerProvider(b => b.AddInMemoryExporter(spans));
                })
                .Configure(app =>
                {
                    app.UseMetriquee();
                    app.UseRouting();
                    app.UseEndpoints(e =>
                    {
                        e.MapGet("/orders/{id:int}", (int id) =>
                        {
                            using var charge = Shop.StartActivity("charge card");
                            charge?.SetTag("order.id", id);
                            return Results.Ok(id);
                        });
                        e.MapGet("/health", () => "ok");
                    });
                }))
            .StartAsync();
        return (host, sink, spans);
    }

    private static async Task<List<Activity>> SpansAsync(List<Activity> spans, int count)
    {
        for (var i = 0; i < 100; i++)
        {
            lock (spans)
                if (spans.Count >= count) return [.. spans];
            await Task.Delay(20);
        }

        lock (spans) return [.. spans];
    }

    [Fact]
    public async Task Requests_and_the_apps_own_sources_become_spans_on_the_requests_trace_id()
    {
        var (host, sink, spans) = await StartAsync();
        await using var _ = host as IAsyncDisposable;

        await host.GetTestClient().GetAsync("/orders/7");
        await host.GetTestClient().GetAsync("/health");

        var recorded = await SpansAsync(spans, 2);
        var server = Assert.Single(recorded, a => a.Kind == ActivityKind.Server);
        var charge = Assert.Single(recorded, a => a.DisplayName == "charge card");
        Assert.Equal("GET /orders/{id:int}", server.DisplayName);
        Assert.Equal(server.SpanId, charge.ParentSpanId);
        Assert.Equal(server.TraceId, charge.TraceId);
        // The request's HTTP event carries the same W3C trace id, so the trace page joins them.
        Assert.Equal(server.TraceId.ToString(), (await sink.FirstAsync()).TraceId);
        // Excluded paths are neither recorded as requests nor as spans.
        Assert.DoesNotContain(recorded, a => a.GetTagItem("url.path") as string == "/health");

        var resource = host.Services.GetRequiredService<TracerProvider>().GetResource().Attributes
            .ToDictionary(a => a.Key, a => a.Value);
        Assert.Equal("shop", resource["service.name"]);
        Assert.Equal("1.4.2", resource["service.version"]);
        Assert.Equal("Staging", resource["deployment.environment.name"]);
    }

    [Fact]
    public async Task An_incoming_traceparent_is_continued_even_when_new_traces_are_not_sampled()
    {
        var (host, sink, spans) = await StartAsync(o => o.Tracing.SampleRate = 0);
        await using var _ = host as IAsyncDisposable;

        await host.GetTestClient().GetAsync("/orders/1");
        var request = new HttpRequestMessage(HttpMethod.Get, "/orders/2");
        request.Headers.Add("traceparent", "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01");
        await host.GetTestClient().SendAsync(request);

        var recorded = await SpansAsync(spans, 2);
        Assert.All(recorded, a => Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", a.TraceId.ToString()));
        Assert.Contains(recorded, a => a.Kind == ActivityKind.Server && a.ParentSpanId.ToString() == "00f067aa0ba902b7");
        // Unsampled requests are still captured as HTTP events, with their own trace ids.
        await sink.FirstAsync();
        Assert.Equal(2, sink.Http.Count);
    }

    [Fact]
    public async Task Calls_to_Metriquee_itself_are_not_traced()
    {
        var (host, _, _) = await StartAsync();
        await using var __ = host as IAsyncDisposable;

        var filter = host.Services.GetRequiredService<IOptionsMonitor<HttpClientTraceInstrumentationOptions>>()
            .CurrentValue.FilterHttpRequestMessage!;
        Assert.False(filter(new HttpRequestMessage(HttpMethod.Post, "https://metriquee.invalid/ingest/api/logs")));
        Assert.True(filter(new HttpRequestMessage(HttpMethod.Get, "https://payments.example.com/charge")));
        Assert.True(filter(new HttpRequestMessage(HttpMethod.Get, "https://metriquee.invalid/ingest-other/x")));
    }

    [Fact]
    public void The_exporter_sends_OTLP_protobuf_with_the_ingest_key_and_only_with_a_connection_string()
    {
        var options = new MetriqueeOptions { Sender = { ConnectionString = Connection } };
        var exporter = MetriqueeTracing.ExporterOptions(options)!;
        Assert.Equal("https://metriquee.invalid/ingest/v1/traces", exporter.Endpoint.ToString());
        Assert.Equal(OtlpExportProtocol.HttpProtobuf, exporter.Protocol);
        Assert.Equal("X-Api-Key=mq_test_key", exporter.Headers);

        Assert.Null(MetriqueeTracing.ExporterOptions(new MetriqueeOptions()));
        options.Tracing.IsEnabled = false;
        Assert.Null(MetriqueeTracing.ExporterOptions(options));
    }

    [Fact]
    public void Tracing_can_be_turned_off()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IHostEnvironment>(new FakeEnvironment());
        services.AddMetriquee(o => o.Tracing.IsEnabled = false);
        using var provider = services.BuildServiceProvider();
        Assert.Null(provider.GetService<TracerProvider>());
    }

    private sealed class FakeEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "Tests";
        public string ContentRootPath { get; set; } = "/";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }
}
