using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Metriquee.NetCore.Logging;
using Metriquee.NetCore.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Metriquee.NetCore.Tests;

public class RemoteLogLevelsTests
{
    [Fact]
    public async Task Rules_from_the_platform_replace_the_defaults_and_an_unchanged_config_is_a_304()
    {
        var platform = new FakePlatform();
        platform.Respond(HttpStatusCode.OK, """
            {"version":3,"logLevels":[{"category":"","level":"Warning"},{"category":"MyApp.Orders","level":"Debug"},{"category":"Microsoft","level":"None"}]}
            """, "\"v3\"");
        var (service, forwarder) = Create(platform);

        Assert.True(await service.RefreshAsync(CancellationToken.None));
        Assert.Equal(3, service.Version);
        Assert.True(forwarder.IsEnabled("MyApp.Orders.Checkout", LogLevel.Debug));
        Assert.False(forwarder.IsEnabled("MyApp.Users", LogLevel.Information));
        Assert.True(forwarder.IsEnabled("MyApp.Users", LogLevel.Warning));
        Assert.False(forwarder.IsEnabled("Microsoft.AspNetCore.Hosting", LogLevel.Critical));

        var first = platform.Requests[0];
        Assert.Equal("https://metriquee.example.com/ingest/api/logs/config", first.Uri);
        Assert.Equal("mq_live_key", first.ApiKey);
        Assert.Null(first.IfNoneMatch);

        platform.Respond(HttpStatusCode.NotModified);
        Assert.False(await service.RefreshAsync(CancellationToken.None));
        Assert.Equal("\"v3\"", platform.Requests[1].IfNoneMatch);
        Assert.True(forwarder.IsEnabled("MyApp.Orders", LogLevel.Debug));
    }

    [Fact]
    public async Task A_failed_read_keeps_the_last_known_rules()
    {
        var platform = new FakePlatform();
        platform.Respond(HttpStatusCode.OK, """{"version":1,"logLevels":[{"category":"","level":"Error"}]}""");
        var (service, forwarder) = Create(platform);
        Assert.True(await service.RefreshAsync(CancellationToken.None));

        platform.Respond(HttpStatusCode.ServiceUnavailable);
        Assert.False(await service.RefreshAsync(CancellationToken.None));
        platform.Fail();
        Assert.False(await service.RefreshAsync(CancellationToken.None));

        Assert.False(forwarder.IsEnabled("MyApp", LogLevel.Warning));
        Assert.True(forwarder.IsEnabled("MyApp", LogLevel.Error));
    }

    [Fact]
    public async Task Until_the_first_read_succeeds_the_defaults_apply()
    {
        var platform = new FakePlatform();
        platform.Fail();
        var (service, forwarder) = Create(platform);

        Assert.False(await service.RefreshAsync(CancellationToken.None));
        Assert.Equal(0, service.Version);
        Assert.True(forwarder.IsEnabled("MyApp", LogLevel.Information));
        Assert.False(forwarder.IsEnabled("Microsoft.AspNetCore", LogLevel.Information));
    }

    private static (RemoteLogLevelsService Service, LogForwarder Forwarder) Create(FakePlatform platform)
    {
        var options = new MetriqueeOptions();
        options.Sender.ConnectionString = "https://mq_live_key@metriquee.example.com/ingest";
        var forwarder = new LogForwarder();
        var service = new RemoteLogLevelsService(new ClientFactory(platform),
            Microsoft.Extensions.Options.Options.Create(options), forwarder,
            NullLogger<RemoteLogLevelsService>.Instance);
        return (service, forwarder);
    }

    private sealed class ClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, false);
    }

    private sealed record SeenRequest(string Uri, string? ApiKey, string? IfNoneMatch);

    private sealed class FakePlatform : HttpMessageHandler
    {
        private Func<HttpResponseMessage> _next = () => new HttpResponseMessage(HttpStatusCode.NotFound);
        public List<SeenRequest> Requests { get; } = [];

        public void Respond(HttpStatusCode status, string? json = null, string? etag = null) =>
            _next = () =>
            {
                var response = new HttpResponseMessage(status);
                if (json is not null) response.Content = new StringContent(json, Encoding.UTF8, "application/json");
                if (etag is not null) response.Headers.ETag = EntityTagHeaderValue.Parse(etag);
                return response;
            };

        public void Fail() => _next = () => throw new HttpRequestException("connection refused");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(new SeenRequest(request.RequestUri!.ToString(),
                request.Headers.TryGetValues("X-Api-Key", out var key) ? key.Single() : null,
                request.Headers.IfNoneMatch.FirstOrDefault()?.ToString()));
            return Task.FromResult(_next());
        }
    }
}
