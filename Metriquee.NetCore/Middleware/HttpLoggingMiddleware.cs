using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using Metriquee.NetCore.Internal;
using Metriquee.NetCore.Models;
using Metriquee.NetCore.Options;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Metriquee.NetCore.Middleware;

internal sealed class HttpLoggingMiddleware(
    RequestDelegate next,
    IOptions<MetriqueeOptions> options,
    EventPipeline pipeline,
    RequestCounters counters,
    ILoggerFactory loggerFactory)
{
    // One line per request in the app's log (5xx as Error, 4xx as Warning). Filter it with
    // Logging:LogLevel:Metriquee.Http like any other category.
    private readonly ILogger _requestLog = loggerFactory.CreateLogger("Metriquee.Http");

    public async Task Invoke(HttpContext context)
    {
        var opt = options.Value;
        if (!opt.Http.IsEnabled)
        {
            await next(context);
            return;
        }

        var requestPath = context.Request.Path.HasValue ? context.Request.Path.Value! : "/";
        if (opt.Http.ExcludedPaths.Any(excluded =>
                requestPath.StartsWith(excluded, StringComparison.OrdinalIgnoreCase)))
        {
            await next(context);
            return;
        }

        counters.Increment();

        var stopwatch = Stopwatch.StartNew();
        var traceId = Activity.Current?.TraceId.ToString() ?? context.TraceIdentifier;

        // Counts the request bytes actually read (by the app or the capture), for bodies without a
        // Content-Length (chunked).
        CountingReadStream? requestCounter = null;
        if (context.Request.Body.CanRead)
        {
            requestCounter = new CountingReadStream(context.Request.Body);
            context.Request.Body = requestCounter;
        }

        var requestBody = CapturedBody.None;
        if (opt.Http.ShouldCaptureRequestBody && context.Request.Body.CanRead)
            requestBody = await TryReadRequestBody(context, opt);

        // Every response is counted (its real size is reported even without a Content-Length); its body
        // is mirrored only when response capture is on.
        var originalResponseBody = context.Response.Body;
        MemoryStream? responseCapture = null;
        TeeStream? responseTee = null;
        if (context.Response.Body.CanWrite)
        {
            var capturing = opt.Http.ShouldCaptureResponseBody;
            responseCapture = capturing ? new MemoryStream() : null;
            // Capture one byte past the masking limit: that is enough to tell the body is too big to
            // mask (it is then not sent) while bounding memory for large or streaming responses.
            // Only text content types are mirrored; the decision is made on the first write, once the
            // handler has set Content-Type. Binary responses are counted but never copied.
            responseTee = new TeeStream(originalResponseBody, responseCapture, BodyCapture.MaskReadLimitBytes + 1,
                () => capturing && BodyCapture.IsCapturedContentType(context.Response.ContentType, opt.Http));
            context.Response.Body = responseTee;
        }

        // OnCompleted fires after the response is fully flushed to the client,
        // including any response written by outer middleware (e.g. DeveloperExceptionPageMiddleware).
        // DO NOT restore context.Response.Body before this — TeeStream must stay active
        // so that error responses written by outer middleware are also captured.
        context.Response.OnCompleted(async () =>
        {
            // Restore the original stream now that everything has been written.
            if (responseTee is not null)
                context.Response.Body = originalResponseBody;

            stopwatch.Stop();

            // Sampling: errors (5xx, or an exception of this request was sent) are always sent; other
            // requests at SampleRate, carrying the rate so the platform can weigh them.
            var scope = RequestScope.Find(context);
            var always = context.Response.StatusCode >= 500 || scope?.ExceptionSent == true;
            var rate = opt.Http.SampleRate;
            var sampledOut = !always && rate < 1 && Random.Shared.NextDouble() >= rate;

            var responseBody = CapturedBody.None;
            try
            {
                if (responseCapture is not null && !sampledOut)
                    responseBody = TryReadResponseBody(responseCapture, responseTee!.TotalBytes,
                        context.Response.ContentType, context.Response.ContentLength, opt);
            }
            finally
            {
                responseCapture?.Dispose();
            }

            var requestRead = requestCounter?.BytesRead ?? 0;
            var responseWritten = responseTee?.TotalBytes ?? 0;

            var httpEvent = new HttpEvent
            {
                Timestamp = DateTimeOffset.UtcNow,
                Path = requestPath,
                Route = RouteTemplate.Of(context),
                Method = context.Request.Method,
                StatusCode = context.Response.StatusCode,
                DurationMs = Math.Round(stopwatch.Elapsed.TotalMilliseconds, 1),
                Headers = FilterHeaders(context.Request.Headers, opt),
                // Real sizes: the declared Content-Length, else the bytes counted on the stream (null when
                // there was no body). Independent of what was captured, which is cut at MaxBodyBytes.
                RequestSizeBytes = context.Request.ContentLength ?? (requestRead > 0 ? requestRead : null),
                ResponseSizeBytes = responseWritten > 0 ? responseWritten : context.Response.ContentLength,
                RequestBody = requestBody.Text,
                ResponseBody = responseBody.Text,
                RequestBodyStatus = requestBody.Status,
                ResponseBodyStatus = responseBody.Status,
                RequestContentType = BodyCapture.MediaType(context.Request.ContentType),
                ResponseContentType = BodyCapture.MediaType(context.Response.ContentType),
                TraceId = traceId,
                User = EventTags.Limit(scope?.User),
                Tags = scope?.TagsWith(null),
                SampleRate = always || rate >= 1 ? null : rate
            };

            LogRequest(httpEvent);
            if (!sampledOut) await pipeline.SendHttpAsync(httpEvent);
        });

        // No finally block restoring the stream — OnCompleted handles it.
        await next(context);
    }

    private void LogRequest(HttpEvent evt)
    {
        var level = evt.StatusCode >= 500 ? LogLevel.Error
            : evt.StatusCode >= 400 ? LogLevel.Warning
            : LogLevel.Information;
        if (!_requestLog.IsEnabled(level)) return;

        _requestLog.Log(level, "HTTP {Method} {Path} responded {StatusCode} in {Elapsed} ms",
            evt.Method, evt.Path, evt.StatusCode, evt.DurationMs);
    }

    private static ReadOnlyDictionary<string, string?[]> FilterHeaders(IHeaderDictionary headers,
        MetriqueeOptions opt)
    {
        var dict = new Dictionary<string, string?[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in headers)
            if (opt.Http.SensitiveHeaders.Contains(kv.Key) || SensitiveNames.IsSensitive(kv.Key, opt.Http.MaskedFields))
                dict[kv.Key] = [BodyCapture.MaskedValue];
            else if (kv.Key.Equals("Referer", StringComparison.OrdinalIgnoreCase))
                // The previous page's URL can carry tokens in its query string.
                dict[kv.Key] = kv.Value.Select(v => v is null ? null : SensitiveNames.MaskQuery(v, opt.Http.MaskedFields))
                    .ToArray();
            else
                dict[kv.Key] = kv.Value.ToArray();

        return dict.AsReadOnly();
    }

    private static async Task<CapturedBody> TryReadRequestBody(HttpContext ctx, MetriqueeOptions opt)
    {
        try
        {
            return await RequestBodyReader.ReadAsync(ctx.Request, opt.Http, ctx.RequestAborted);
        }
        catch
        {
            // Body capture must never affect request handling.
            return CapturedBody.None;
        }
    }

    private static CapturedBody TryReadResponseBody(MemoryStream captured, long totalBytes, string? contentType,
        long? contentLength, MetriqueeOptions opt)
    {
        if (!opt.Http.ShouldCaptureResponseBody || totalBytes == 0 || contentType is null) return CapturedBody.None;
        if (!BodyCapture.IsCapturedContentType(contentType, opt.Http))
            return new CapturedBody(BodyCapture.BinaryMarker(contentType, contentLength ?? totalBytes),
                BodyCapture.StatusBinary);
        if (totalBytes > BodyCapture.MaskReadLimitBytes)
            return new CapturedBody(BodyCapture.OmittedMarker(totalBytes), BodyCapture.StatusTooLarge);

        captured.Position = 0;
        using var reader = new StreamReader(captured, Encoding.UTF8,
            false, leaveOpen: true);
        var body = reader.ReadToEnd();

        if (string.IsNullOrWhiteSpace(body)) return CapturedBody.None;

        return BodyCapture.ProcessWithStatus(body, totalBytes, contentType, opt.Http);
    }

    // Passes every write straight through to the original response stream, while mirroring
    // at most maxCaptureBytes into the capture buffer and counting every byte written. This bounds
    // memory even for large or streaming responses, instead of duplicating the entire payload in RAM.
    private sealed class TeeStream(Stream original, MemoryStream? capture, int maxCaptureBytes,
        Func<bool> shouldCapture) : Stream
    {
        private bool? _capturing;

        // Evaluated once, on the first write, when the response headers (Content-Type) are final.
        private int CaptureRemaining =>
            capture is not null && (_capturing ??= shouldCapture()) ? maxCaptureBytes - (int)capture.Length : 0;

        /// <summary>Total bytes written to the response, captured or not.</summary>
        public long TotalBytes { get; private set; }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => original.Length;

        public override long Position
        {
            get => original.Position;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
            original.Flush();
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            return original.FlushAsync(cancellationToken);
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            original.SetLength(value);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            TotalBytes += count;
            var capturable = Math.Min(count, CaptureRemaining);
            if (capturable > 0)
                capture!.Write(buffer, offset, capturable);
            original.Write(buffer, offset, count);
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count,
            CancellationToken cancellationToken)
        {
            TotalBytes += count;
            var capturable = Math.Min(count, CaptureRemaining);
            if (capturable > 0)
                await capture!.WriteAsync(buffer.AsMemory(offset, capturable), cancellationToken);
            await original.WriteAsync(buffer.AsMemory(offset, count), cancellationToken);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            TotalBytes += buffer.Length;
            var capturable = Math.Min(buffer.Length, CaptureRemaining);
            if (capturable > 0)
                await capture!.WriteAsync(buffer[..capturable], cancellationToken);
            await original.WriteAsync(buffer, cancellationToken);
        }
    }
}