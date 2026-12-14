using Metriquee.NetCore.Abstractions;
using Metriquee.NetCore.Internal;
using Metriquee.NetCore.Middleware;
using Metriquee.NetCore.Options;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Metriquee.NetCore.Tests;

public class RouteTemplateTests
{
    [Theory]
    [InlineData("api/orders/{id:int}", "/api/orders/{id}")]
    [InlineData("/files/{**path}", "/files/{**path}")]
    [InlineData("/users/{name=me}/items/{page?}", "/users/{name}/items/{page}")]
    [InlineData("/api/orders/", "/api/orders")]
    [InlineData("/", "/")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Templates_are_normalized(string? raw, string? expected) =>
        Assert.Equal(expected, RouteTemplate.Normalize(raw));

    [Fact]
    public async Task The_route_that_handled_the_request_is_sent_with_the_raw_path()
    {
        var sink = new RecordingSink();
        using var host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddSingleton<IIngestSink>(sink);
                    services.AddSingleton<RequestCounters>();
                    services.AddSingleton<EventPipeline>();
                    services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new MetriqueeOptions()));
                })
                .Configure(app =>
                {
                    app.UseMiddleware<HttpLoggingMiddleware>();
                    app.UseRouting();
                    app.UseEndpoints(e => e.MapGet("/orders/{id:int}", (int id) => id));
                }))
            .StartAsync();

        await host.GetTestClient().GetAsync("/orders/42");
        await host.GetTestClient().GetAsync("/missing/7");
        await host.StopAsync();

        Assert.Contains(sink.Http, e => e is { Path: "/orders/42", Route: "/orders/{id}" });
        Assert.Contains(sink.Http, e => e is { Path: "/missing/7", Route: null });
    }
}
