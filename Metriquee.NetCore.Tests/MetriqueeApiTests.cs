using Metriquee.NetCore.Abstractions;
using Metriquee.NetCore.Extensions;
using Metriquee.NetCore.Options;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Metriquee.NetCore.Tests;

/// <summary>IMetriquee (3.1): manual capture, per-request user and tags, BeforeSend and HTTP sampling.</summary>
public class MetriqueeApiTests
{
    private static async Task<(IHost Host, RecordingSink Sink)> StartAsync(Action<MetriqueeOptions>? configure = null)
    {
        var sink = new RecordingSink();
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
                        configure?.Invoke(o);
                    });
                })
                .Configure(app =>
                {
                    app.UseMetriquee();
                    app.UseRouting();
                    app.UseEndpoints(e =>
                    {
                        e.MapGet("/orders/{id:int}", (int id, IMetriquee mq) =>
                        {
                            mq.SetUser(new MetriqueeUser("u-7", "ada@example.com", "Ada"));
                            mq.SetTag("tenant", "acme");
                            mq.SetTag("removed", "x");
                            mq.SetTag("removed", null);
                            try
                            {
                                throw new InvalidOperationException("payment declined");
                            }
                            catch (Exception ex)
                            {
                                mq.CaptureException(ex, new Dictionary<string, string> { ["step"] = "pay", ["tenant"] = "override" });
                            }

                            return Results.Ok(id);
                        });
                        e.MapGet("/rethrow", (IMetriquee mq) =>
                        {
                            var ex = new ArgumentException("bad");
                            mq.CaptureException(ex);
                            throw ex;
                        });
                        e.MapGet("/ok", () => "ok");
                        e.MapGet("/fail", () => Results.StatusCode(503));
                    });
                }))
            .StartAsync();
        return (host, sink);
    }

    private static async Task GetAsync(IHost host, string path)
    {
        try
        {
            await host.GetTestClient().GetAsync(path);
        }
        catch (Exception)
        {
            // TestServer rethrows unhandled exceptions of the app.
        }
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(20);
    }

    [Fact]
    public async Task Captured_exception_carries_the_request_user_and_merged_tags()
    {
        var (host, sink) = await StartAsync();
        using var _ = host;
        await GetAsync(host, "/orders/5");
        await WaitForAsync(() => !sink.Http.IsEmpty);

        var ex = Assert.Single(sink.Exceptions);
        Assert.True(ex.Handled);
        Assert.Equal("System.InvalidOperationException", ex.Type);
        Assert.Equal("/orders/5", ex.Path);
        Assert.Equal("/orders/{id}", ex.Route);
        Assert.Equal("GET", ex.Method);
        Assert.Equal(new MetriqueeUser("u-7", "ada@example.com", "Ada"), ex.User);
        Assert.Equal("override", ex.Tags!["tenant"]);
        Assert.Equal("pay", ex.Tags!["step"]);
        Assert.False(ex.Tags.ContainsKey("removed"));

        var http = Assert.Single(sink.Http);
        Assert.Equal(200, http.StatusCode);
        Assert.Equal("ada@example.com", http.User!.Email);
        Assert.Equal("acme", http.Tags!["tenant"]);
        Assert.False(http.Tags.ContainsKey("step"));
        await host.StopAsync();
    }

    [Fact]
    public async Task A_captured_then_rethrown_exception_is_sent_once()
    {
        var (host, sink) = await StartAsync();
        using var _ = host;
        await GetAsync(host, "/rethrow");
        await WaitForAsync(() => !sink.Http.IsEmpty);

        var ex = Assert.Single(sink.Exceptions);
        Assert.True(ex.Handled);
        await host.StopAsync();
    }

    [Fact]
    public async Task Outside_a_request_capture_works_and_user_and_tags_are_ignored()
    {
        var (host, sink) = await StartAsync();
        using var _ = host;
        var mq = host.Services.GetRequiredService<IMetriquee>();
        mq.SetUser(new MetriqueeUser("ignored"));
        mq.SetTag("ignored", "1");
        mq.CaptureException(new TimeoutException("job timed out"), new Dictionary<string, string> { ["job"] = "nightly" });

        var ex = Assert.Single(sink.Exceptions);
        Assert.Null(ex.Path);
        Assert.Null(ex.User);
        Assert.Equal("nightly", Assert.Single(ex.Tags!).Value);
        await host.StopAsync();
    }

    [Fact]
    public async Task BeforeSend_can_change_and_drop_events()
    {
        var (host, sink) = await StartAsync(o => o.BeforeSend = e =>
        {
            if (e.Path == "/ok") return false;
            e.Headers?.Remove("X-Secret");
            e.Tags["region"] = "eu";
            if (e.Kind == MetriqueeEventKind.Exception) e.ExceptionMessage = "redacted";
            return true;
        });
        using var _ = host;
        var request = new HttpRequestMessage(HttpMethod.Get, "/orders/1");
        request.Headers.Add("X-Secret", "s3cr3t");
        await host.GetTestClient().SendAsync(request);
        await GetAsync(host, "/ok");
        await WaitForAsync(() => sink.Http.Count >= 1);
        await Task.Delay(100);

        var http = Assert.Single(sink.Http);
        Assert.Equal("/orders/1", http.Path);
        Assert.False(http.Headers.ContainsKey("X-Secret"));
        Assert.Equal("eu", http.Tags!["region"]);
        Assert.Equal("redacted", Assert.Single(sink.Exceptions).Message);
        await host.StopAsync();
    }

    [Fact]
    public async Task A_throwing_BeforeSend_sends_the_event_unchanged()
    {
        var (host, sink) = await StartAsync(o => o.BeforeSend = e =>
        {
            e.Path = "/changed";
            throw new InvalidOperationException("bug in callback");
        });
        using var _ = host;
        await GetAsync(host, "/ok");
        await WaitForAsync(() => !sink.Http.IsEmpty);

        Assert.Equal("/ok", Assert.Single(sink.Http).Path);
        await host.StopAsync();
    }

    [Fact]
    public async Task Sampling_keeps_errors_and_marks_the_rate_on_kept_requests()
    {
        var (host, sink) = await StartAsync(o => o.Http.SampleRate = 0);
        using var _ = host;
        for (var i = 0; i < 5; i++) await GetAsync(host, "/ok");
        await GetAsync(host, "/fail");
        await GetAsync(host, "/orders/2"); // 200, but an exception of it was captured
        await WaitForAsync(() => sink.Http.Count >= 2);
        await Task.Delay(100);

        Assert.Equal(2, sink.Http.Count);
        Assert.Contains(sink.Http, e => e.StatusCode == 503 && e.SampleRate == null);
        Assert.Contains(sink.Http, e => e.Path == "/orders/2" && e.SampleRate == null);
        await host.StopAsync();
    }

    [Fact]
    public async Task Sampled_requests_carry_their_rate()
    {
        var (host, sink) = await StartAsync(o => o.Http.SampleRate = 0.5);
        using var _ = host;
        for (var i = 0; i < 60; i++) await GetAsync(host, "/ok");
        await Task.Delay(200);

        Assert.InRange(sink.Http.Count, 5, 55);
        Assert.All(sink.Http, e => Assert.Equal(0.5, e.SampleRate));
        await host.StopAsync();
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(2, 1)]
    [InlineData(double.NaN, 1)]
    public void SampleRate_is_kept_within_0_and_1(double value, double expected) =>
        Assert.Equal(expected, new HttpOptions { SampleRate = value }.SampleRate);
}
