using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Metriquee.NetCore.Abstractions;
using Metriquee.NetCore.Models;
using Metriquee.NetCore.Options;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Metriquee.NetCore.Sinks;

/// <summary>
///     Sends telemetry to the ingest API in batches. Events wait in one bounded in-memory queue
///     (<see cref="BatchOptions.MaxQueueSize" />; when it is full the oldest are dropped and counted, and the
///     count goes to the platform with the next accepted batch). One background loop sends: temporary
///     failures (network, timeout, 408, 429, 5xx) are retried with exponential backoff and jitter, honouring
///     <c>Retry-After</c>; repeated failure opens a circuit breaker (30 seconds, doubling up to 5 minutes)
///     during which nothing is sent and the unsent batch is kept. Other 4xx answers (400, 401, 413, …) are
///     not retried. On shutdown the queue is flushed once. Nothing is written to disk.
/// </summary>
internal sealed class SenderIngestSink(
    IHttpClientFactory httpClientFactory,
    IOptions<MetriqueeOptions> options,
    ILogger<SenderIngestSink> logger,
    TimeProvider? timeProvider = null) : IIngestSink, IHostedService, IAsyncDisposable
{
    public const string HttpClientName = "Metriquee";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentQueue<object> _queue = new();
    private readonly SemaphoreSlim _batchReady = new(0, 1);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    // Payloads taken from the queue but not yet accepted: kept across a breaker pause, sent in order.
    // Touched only by the send loop (and by the final flush once the loop has ended).
    private readonly List<BatchPayload> _unsent = [];

    private int _queued;
    private long _dropped;
    private bool _unauthorizedLogged;
    private int _breakerOpenings;
    private DateTimeOffset _breakerOpenUntil = DateTimeOffset.MinValue;
    private Task? _loop;
    private volatile bool _disposed;

    /// <summary>Attempts per batch before the circuit breaker opens.</summary>
    internal int MaxAttempts { get; init; } = 3;

    /// <summary>First retry delay; doubles per attempt (plus up to 50% jitter).</summary>
    internal TimeSpan RetryBaseDelay { get; init; } = TimeSpan.FromSeconds(1);

    internal TimeSpan BreakerMinDuration { get; init; } = TimeSpan.FromSeconds(30);
    internal TimeSpan BreakerMaxDuration { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Events dropped (queue full) and not yet reported to the platform.</summary>
    internal long DroppedNotReported => Interlocked.Read(ref _dropped);

    internal int QueuedCount => Volatile.Read(ref _queued);

    private MetriqueeOptions Options => options.Value;

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        await ShutdownAsync(CancellationToken.None);
        _cts.Dispose();
        _batchReady.Dispose();
    }

    public ValueTask TrackHttpAsync(HttpEvent evt, CancellationToken ct = default) => Enqueue(evt);
    public ValueTask TrackExceptionAsync(ExceptionEvent evt, CancellationToken ct = default) => Enqueue(evt);
    public ValueTask TrackMetricsAsync(MetricsEvent evt, CancellationToken ct = default) => Enqueue(evt);
    public ValueTask TrackHealthAsync(HealthEvent evt, CancellationToken ct = default) => Enqueue(evt);
    public ValueTask TrackLogAsync(LogEvent evt, CancellationToken ct = default) => Enqueue(evt);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // No connection string: telemetry stays in the app (events are not even queued).
        if (!Options.Sender.IsConfigured) return Task.CompletedTask;
        _loop = Task.Run(() => RunAsync(_cts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => ShutdownAsync(cancellationToken);

    private ValueTask Enqueue(object evt)
    {
        if (!Options.Sender.IsConfigured) return ValueTask.CompletedTask;

        _queue.Enqueue(evt);
        var queued = Interlocked.Increment(ref _queued);

        // Full: drop the oldest events, so the newest (the most useful once the platform is back) stay.
        var max = Math.Max(1, Options.Batch.MaxQueueSize);
        while (queued > max && _queue.TryDequeue(out _))
        {
            queued = Interlocked.Decrement(ref _queued);
            Interlocked.Increment(ref _dropped);
        }

        if (queued >= Options.Batch.MaxBatchSize && _batchReady.CurrentCount == 0)
            try
            {
                _batchReady.Release();
            }
            catch (SemaphoreFullException)
            {
                // Already signalled.
            }

        return ValueTask.CompletedTask;
    }

    // Cancels the loop, waits for it, then sends what is left once (no backoff, no breaker wait).
    private async Task ShutdownAsync(CancellationToken cancellationToken)
    {
        if (!_cts.IsCancellationRequested)
            await _cts.CancelAsync();

        if (_loop is not null)
            try
            {
                await _loop;
            }
            catch (OperationCanceledException)
            {
            }

        _loop = null;
        try
        {
            await DrainAsync(true, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Host shutdown timeout reached: what is left is lost.
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(1, Options.Batch.FlushIntervalSeconds));
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var pause = _breakerOpenUntil - _time.GetUtcNow();
                if (pause > TimeSpan.Zero)
                    await Task.Delay(pause, _time, ct);
                else
                    await _batchReady.WaitAsync(interval, ct);

                await DrainAsync(false, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // The loop must survive anything; the unsent payloads stay for the next round.
                logger.LogError(ex, "Metriquee sender loop failed; retrying on the next flush");
            }
        }
    }

    // Sends every queued event. Stops early when a batch keeps failing (the breaker opens) unless final.
    private async Task DrainAsync(bool final, CancellationToken ct)
    {
        while (true)
        {
            if (_unsent.Count == 0 && !TakeBatch()) return;

            var payload = _unsent[0];
            var outcome = await SendWithRetryAsync(payload, final ? 1 : MaxAttempts, ct);
            switch (outcome)
            {
                case Outcome.Accepted:
                    _unsent.RemoveAt(0);
                    if (payload.DroppedEvents is { } reported and > 0)
                        Interlocked.Add(ref _dropped, -reported);
                    if (_breakerOpenings > 0)
                        logger.LogInformation("Metriquee ingest reachable again; sending resumed");
                    _breakerOpenings = 0;
                    break;

                case Outcome.Rejected:
                    _unsent.RemoveAt(0);
                    break;

                case Outcome.Failed:
                    if (final) return;
                    OpenBreaker();
                    return;
            }
        }
    }

    // Moves up to MaxBatchSize events from the queue into one or more payloads (split by size).
    private bool TakeBatch()
    {
        var max = Math.Max(1, Options.Batch.MaxBatchSize);
        var events = new List<object>(Math.Min(max, Volatile.Read(ref _queued)));
        while (events.Count < max && _queue.TryDequeue(out var evt))
        {
            Interlocked.Decrement(ref _queued);
            events.Add(evt);
        }

        if (events.Count == 0) return false;

        var payloads = BuildBatches(
            events.OfType<HttpEvent>().ToList(),
            events.OfType<ExceptionEvent>().ToList(),
            events.OfType<MetricsEvent>().ToList(),
            events.OfType<HealthEvent>().ToList(),
            events.OfType<LogEvent>().ToList());

        // The drop count rides on the first payload; it is subtracted only once that one is accepted.
        var dropped = Interlocked.Read(ref _dropped);
        if (dropped > 0) payloads[0] = payloads[0] with { DroppedEvents = dropped };

        _unsent.AddRange(payloads);
        return true;
    }

    private void OpenBreaker()
    {
        var factor = Math.Pow(2, Math.Min(_breakerOpenings, 10));
        var duration = TimeSpan.FromTicks(Math.Min(BreakerMaxDuration.Ticks, (long)(BreakerMinDuration.Ticks * factor)));
        _breakerOpenings++;
        _breakerOpenUntil = _time.GetUtcNow() + duration;
        logger.LogWarning(
            "Metriquee ingest unreachable; pausing sends for {Seconds:0} s ({Queued} event(s) waiting, at most {Max} kept)",
            duration.TotalSeconds, QueuedCount + _unsent.Sum(Count), Options.Batch.MaxQueueSize);
    }

    private async Task<Outcome> SendWithRetryAsync(BatchPayload payload, int attempts, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            TimeSpan? retryAfter = null;
            string failure;
            try
            {
                using var response = await SendOnceAsync(payload, ct);
                var status = (int)response.StatusCode;
                if (response.IsSuccessStatusCode)
                {
                    _unauthorizedLogged = false;
                    return Outcome.Accepted;
                }

                if (!IsTransient(response.StatusCode))
                {
                    LogRejected(response.StatusCode, payload);
                    return Outcome.Rejected;
                }

                retryAfter = RetryAfter(response);
                failure = $"HTTP {status}";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException)
            {
                // Network error, or the request timeout (Batch.RequestTimeoutSeconds).
                failure = ex is TaskCanceledException ? "timeout" : ex.Message;
            }

            if (attempt >= attempts)
            {
                logger.LogWarning("Metriquee batch of {Count} event(s) not sent after {Attempts} attempt(s): {Failure}",
                    Count(payload), attempt, failure);
                return Outcome.Failed;
            }

            var delay = retryAfter ?? Backoff(attempt);
            // A server asking for a long pause gets it through the breaker instead of a blocked loop.
            if (delay > BreakerMaxDuration) return Outcome.Failed;
            logger.LogDebug("Metriquee batch send failed ({Failure}); retry {Attempt} in {Delay}", failure, attempt,
                delay);
            await Task.Delay(delay, _time, ct);
        }
    }

    private async Task<HttpResponseMessage> SendOnceAsync(BatchPayload payload, CancellationToken ct)
    {
        var client = httpClientFactory.CreateClient(HttpClientName);
        var baseUrl = Options.Sender.BaseUrl.TrimEnd('/');

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/logs");
        request.Headers.Add("X-Api-Key", Options.Sender.ApiKey);
        var json = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        request.Content = new ByteArrayContent(Options.Batch.CompressPayload ? Gzip(json) : json);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        if (Options.Batch.CompressPayload) request.Content.Headers.ContentEncoding.Add("gzip");

        return await client.SendAsync(request, ct);
    }

    // Telemetry JSON compresses well (often 5-10x), which matters most for request bodies.
    private static byte[] Gzip(byte[] data)
    {
        using var output = new MemoryStream(data.Length / 4 + 64);
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, true))
            gzip.Write(data);
        return output.ToArray();
    }

    private void LogRejected(HttpStatusCode status, BatchPayload payload)
    {
        if (status == HttpStatusCode.Unauthorized)
        {
            // Logged once until a batch is accepted again: every batch would fail the same way.
            if (_unauthorizedLogged) return;
            _unauthorizedLogged = true;
            logger.LogError(
                "Metriquee ingest rejected the ingest key (401). Check Sender.ConnectionString; batches are dropped until it is fixed");
            return;
        }

        logger.LogWarning("Metriquee ingest rejected a batch of {Count} event(s) with HTTP {Status}; it is not retried",
            Count(payload), (int)status);
    }

    private static bool IsTransient(HttpStatusCode status) =>
        status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)status >= 500;

    private TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta) return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        if (header?.Date is { } date)
        {
            var wait = date - _time.GetUtcNow();
            return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }

        return null;
    }

    private TimeSpan Backoff(int attempt)
    {
        var baseDelay = RetryBaseDelay.TotalMilliseconds * Math.Pow(2, attempt - 1);
        var jitter = Random.Shared.NextDouble() * 0.5 * baseDelay;
        return TimeSpan.FromMilliseconds(Math.Min(baseDelay + jitter, TimeSpan.FromSeconds(30).TotalMilliseconds));
    }

    private static int Count(BatchPayload p) =>
        p.HttpEvents.Count + p.ExceptionEvents.Count + p.MetricsEvents.Count + p.HealthEvents.Count + p.LogEvents.Count;

    private List<BatchPayload> BuildBatches(
        List<HttpEvent> httpEvents,
        List<ExceptionEvent> exceptionEvents,
        List<MetricsEvent> metricsEvents,
        List<HealthEvent> healthEvents,
        List<LogEvent> logEvents)
    {
        var maxSize = Options.Batch.MaxPayloadSizeMb * 1024L * 1024L;
        var payload = new BatchPayload
        {
            BatchId = Guid.NewGuid(),
            FlushedAt = _time.GetUtcNow(),
            Environment = Options.Resource.Environment,
            Release = Options.Resource.Release,
            Host = Options.Resource.Host,
            HttpEvents = httpEvents,
            ExceptionEvents = exceptionEvents,
            MetricsEvents = metricsEvents,
            HealthEvents = healthEvents,
            LogEvents = logEvents
        };

        var totalEvents = httpEvents.Count + exceptionEvents.Count + metricsEvents.Count + healthEvents.Count +
                          logEvents.Count;

        // Fits within the limit, or is a single event that cannot be split further: send as one.
        if (totalEvents <= 1 || JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions).Length <= maxSize)
            return [payload];

        // Halve every event list and recurse on each side until each batch fits.
        var (httpA, httpB) = SplitHalf(httpEvents);
        var (exA, exB) = SplitHalf(exceptionEvents);
        var (metA, metB) = SplitHalf(metricsEvents);
        var (healthA, healthB) = SplitHalf(healthEvents);
        var (logA, logB) = SplitHalf(logEvents);

        var batches = BuildBatches(httpA, exA, metA, healthA, logA);
        batches.AddRange(BuildBatches(httpB, exB, metB, healthB, logB));
        return batches;
    }

    private static (List<T> First, List<T> Second) SplitHalf<T>(List<T> source)
    {
        var mid = source.Count / 2;
        return (source.GetRange(0, mid), source.GetRange(mid, source.Count - mid));
    }

    private enum Outcome
    {
        Accepted,
        Rejected,
        Failed
    }
}
