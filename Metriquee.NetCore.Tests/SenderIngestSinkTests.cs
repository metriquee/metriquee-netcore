using Xunit;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Text.Json;
using Metriquee.NetCore.Models;
using Metriquee.NetCore.Options;
using Metriquee.NetCore.Sinks;
using Microsoft.Extensions.Logging.Abstractions;

namespace Metriquee.NetCore.Tests;

public class SenderIngestSinkTests
{
    [Fact]
    public async Task Temporary_failures_are_retried_and_the_batch_keeps_its_id()
    {
        var handler = new FakeIngest(HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable,
            HttpStatusCode.Accepted);
        await using var sink = CreateSink(handler);

        await sink.TrackHttpAsync(Http("/a"));
        await sink.StopAsync(CancellationToken.None); // final flush: one attempt
        Assert.Single(handler.Requests);

        // A normal send retries within one round.
        var handler2 = new FakeIngest(HttpStatusCode.ServiceUnavailable, HttpStatusCode.TooManyRequests,
            HttpStatusCode.Accepted);
        await using var sink2 = CreateSink(handler2, maxBatch: 1);
        await sink2.StartAsync(CancellationToken.None);
        await sink2.TrackHttpAsync(Http("/b"));

        await handler2.WaitForAsync(3);
        var ids = handler2.Requests.Select(r => r.RootElement.GetProperty("batchId").GetGuid()).Distinct().ToList();
        Assert.Single(ids);
        Assert.NotEqual(Guid.Empty, ids[0]);
    }

    [Fact]
    public async Task Every_event_carries_its_own_id_and_a_retry_resends_it()
    {
        var handler = new FakeIngest(HttpStatusCode.BadGateway, HttpStatusCode.Accepted);
        await using var sink = CreateSink(handler, maxBatch: 2);
        await sink.StartAsync(CancellationToken.None);

        var first = Http("/a");
        await sink.TrackHttpAsync(first);
        await sink.TrackHttpAsync(Http("/b"));
        await handler.WaitForAsync(2);

        var sent = handler.Requests.Select(r => r.RootElement.GetProperty("httpEvents")[0].GetProperty("id").GetGuid())
            .ToList();
        Assert.Equal([first.Id, first.Id], sent);
        Assert.NotEqual(Guid.Empty, first.Id);
    }

    [Fact]
    public async Task Rejections_other_than_408_and_429_are_not_retried()
    {
        var handler = new FakeIngest(HttpStatusCode.BadRequest, HttpStatusCode.Accepted);
        await using var sink = CreateSink(handler, maxBatch: 1);
        await sink.StartAsync(CancellationToken.None);

        await sink.TrackHttpAsync(Http("/a"));
        await handler.WaitForAsync(1);
        await sink.TrackHttpAsync(Http("/b"));
        await handler.WaitForAsync(2);

        // The second request carries the second event: the rejected one was not sent again.
        Assert.Equal("/b", handler.Requests[1].RootElement.GetProperty("httpEvents")[0].GetProperty("path").GetString());
    }

    [Fact]
    public async Task A_full_queue_drops_the_oldest_and_reports_the_count_with_the_next_batch()
    {
        var handler = new FakeIngest(HttpStatusCode.Accepted);
        await using var sink = CreateSink(handler, maxBatch: 100, maxQueue: 3);

        for (var i = 0; i < 5; i++) await sink.TrackHttpAsync(Http($"/{i}"));
        Assert.Equal(3, sink.QueuedCount);
        Assert.Equal(2, sink.DroppedNotReported);

        await sink.StopAsync(CancellationToken.None);

        var body = Assert.Single(handler.Requests).RootElement;
        Assert.Equal(2, body.GetProperty("droppedEvents").GetInt64());
        var paths = body.GetProperty("httpEvents").EnumerateArray().Select(e => e.GetProperty("path").GetString());
        Assert.Equal(["/2", "/3", "/4"], paths);
        Assert.Equal(0, sink.DroppedNotReported);
    }

    [Fact]
    public async Task Repeated_failure_opens_the_breaker_and_keeps_the_batch()
    {
        var handler = new FakeIngest(HttpStatusCode.InternalServerError, HttpStatusCode.InternalServerError,
            HttpStatusCode.Accepted);
        await using var sink = CreateSink(handler, maxBatch: 1, attempts: 2, breaker: TimeSpan.FromMilliseconds(200));
        await sink.StartAsync(CancellationToken.None);

        await sink.TrackHttpAsync(Http("/kept"));
        await handler.WaitForAsync(3);

        Assert.All(handler.Requests,
            r => Assert.Equal("/kept", r.RootElement.GetProperty("httpEvents")[0].GetProperty("path").GetString()));
    }

    private static SenderIngestSink CreateSink(FakeIngest handler, int maxBatch = 100, int maxQueue = 10_000,
        int attempts = 3, TimeSpan? breaker = null)
    {
        var options = new MetriqueeOptions
        {
            Sender = new SenderOptions { ConnectionString = "http://mq_test_key@ingest.test" },
            Batch = new BatchOptions { MaxBatchSize = maxBatch, MaxQueueSize = maxQueue, FlushIntervalSeconds = 60 }
        };
        return new SenderIngestSink(new SingleClientFactory(handler),
            Microsoft.Extensions.Options.Options.Create(options), NullLogger<SenderIngestSink>.Instance)
        {
            MaxAttempts = attempts,
            RetryBaseDelay = TimeSpan.FromMilliseconds(10),
            BreakerMinDuration = breaker ?? TimeSpan.FromMilliseconds(100),
            BreakerMaxDuration = TimeSpan.FromSeconds(1)
        };
    }

    private static HttpEvent Http(string path) => new()
    {
        Timestamp = DateTimeOffset.UtcNow,
        Path = path,
        Method = "GET",
        StatusCode = 200,
        DurationMs = 1,
        Headers = new Dictionary<string, string?[]>(),
        TraceId = "t"
    };

    private sealed class SingleClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, false);
    }

    /// <summary>Answers each request with the next status in the list (the last one repeats).</summary>
    private sealed class FakeIngest(params HttpStatusCode[] statuses) : HttpMessageHandler
    {
        private readonly ConcurrentQueue<HttpStatusCode> _statuses = new(statuses);
        private HttpStatusCode _last = statuses[^1];
        public List<JsonDocument> Requests { get; } = [];

        public async Task WaitForAsync(int count)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (true)
            {
                lock (Requests)
                    if (Requests.Count >= count) return;
                if (DateTime.UtcNow > deadline) throw new TimeoutException($"Expected {count} request(s)");
                await Task.Delay(20);
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Assert.Equal("mq_test_key", request.Headers.GetValues("X-Api-Key").Single());
            var json = await ReadBodyAsync(request);
            lock (Requests) Requests.Add(JsonDocument.Parse(json));
            var status = _statuses.TryDequeue(out var s) ? _last = s : _last;
            return new HttpResponseMessage(status);
        }

        // Batches are gzip-compressed by default.
        private static async Task<string> ReadBodyAsync(HttpRequestMessage request)
        {
            Assert.Equal("gzip", Assert.Single(request.Content!.Headers.ContentEncoding));
            await using var gzip = new GZipStream(await request.Content.ReadAsStreamAsync(), CompressionMode.Decompress);
            using var reader = new StreamReader(gzip);
            return await reader.ReadToEndAsync();
        }
    }
}
