using System.Collections.Concurrent;
using Metriquee.NetCore.Abstractions;
using Metriquee.NetCore.Internal;
using Metriquee.NetCore.Middleware;
using Metriquee.NetCore.Models;
using Metriquee.NetCore.Options;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Metriquee.NetCore.Tests;

/// <summary>Records what the middleware would send to the platform.</summary>
internal sealed class RecordingSink : IIngestSink
{
    public ConcurrentQueue<HttpEvent> Http { get; } = new();
    private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ValueTask TrackHttpAsync(HttpEvent evt, CancellationToken ct = default)
    {
        Http.Enqueue(evt);
        _first.TrySetResult();
        return ValueTask.CompletedTask;
    }

    public ConcurrentQueue<ExceptionEvent> Exceptions { get; } = new();

    public ValueTask TrackExceptionAsync(ExceptionEvent evt, CancellationToken ct = default)
    {
        Exceptions.Enqueue(evt);
        return ValueTask.CompletedTask;
    }
    public ValueTask TrackMetricsAsync(MetricsEvent evt, CancellationToken ct = default) => ValueTask.CompletedTask;
    public ValueTask TrackHealthAsync(HealthEvent evt, CancellationToken ct = default) => ValueTask.CompletedTask;

    public ConcurrentQueue<LogEvent> Logs { get; } = new();

    public ValueTask TrackLogAsync(LogEvent evt, CancellationToken ct = default)
    {
        Logs.Enqueue(evt);
        return ValueTask.CompletedTask;
    }

    public async Task<HttpEvent> FirstAsync()
    {
        await _first.Task.WaitAsync(TimeSpan.FromSeconds(10));
        return Http.First();
    }
}

/// <summary>
///     An in-memory ASP.NET Core host running only <see cref="HttpLoggingMiddleware" /> in front of a
///     handler, so tests can send real requests and inspect the captured <see cref="HttpEvent" />.
/// </summary>
internal sealed class HttpCaptureHost : IAsyncDisposable
{
    private readonly IHost _host;

    private HttpCaptureHost(IHost host, RecordingSink sink)
    {
        _host = host;
        Sink = sink;
    }

    public RecordingSink Sink { get; }
    public HttpClient Client => _host.GetTestClient();

    public static async Task<HttpCaptureHost> StartAsync(Action<HttpOptions> configure, RequestDelegate handler)
    {
        var sink = new RecordingSink();
        var options = new MetriqueeOptions();
        options.Http.ShouldCaptureRequestBody = true;
        options.Http.ShouldCaptureResponseBody = true;
        configure(options.Http);

        var host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(services =>
                {
                    services.AddSingleton<IIngestSink>(sink);
                    services.AddSingleton<RequestCounters>();
                    services.AddSingleton<EventPipeline>();
                    services.AddSingleton(Microsoft.Extensions.Options.Options.Create(options));
                })
                .Configure(app =>
                {
                    app.UseMiddleware<HttpLoggingMiddleware>();
                    app.Run(handler);
                }))
            .StartAsync();

        return new HttpCaptureHost(host, sink);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }
}
