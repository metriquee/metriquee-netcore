using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using Metriquee.NetCore.Abstractions;
using Metriquee.NetCore.Internal;
using Metriquee.NetCore.Models;
using Metriquee.NetCore.Options;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Metriquee.NetCore.Middleware;

internal sealed class HttpLoggingMiddleware(
    RequestDelegate next,
    IOptions<MetriqueeOptions> options,
    IIngestSink sink,
    RequestCounters counters)
{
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

        string? requestBody = null;
        if (opt.Http.ShouldCaptureRequestBody && context.Request.Body.CanRead)
            requestBody = await TryReadRequestBody(context, opt);

        var originalResponseBody = context.Response.Body;
        MemoryStream? responseCapture = null;
        TeeStream? responseTee = null;
        if (opt.Http.ShouldCaptureResponseBody && context.Response.Body.CanWrite)
        {
            responseCapture = new MemoryStream();
            // Capture one byte past the masking limit: that is enough to tell the body is too big to
            // mask (it is then not sent) while bounding memory for large or streaming responses.
            // Only text content types are mirrored; the decision is made on the first write, once the
            // handler has set Content-Type. Binary responses are counted but never copied.
            responseTee = new TeeStream(originalResponseBody, responseCapture, BodyCapture.MaskReadLimitBytes + 1,
                () => BodyCapture.IsCapturedContentType(context.Response.ContentType, opt.Http));
            context.Response.Body = responseTee;
        }

        // OnCompleted fires after the response is fully flushed to the client,
        // including any response written by outer middleware (e.g. DeveloperExceptionPageMiddleware).
        // DO NOT restore context.Response.Body before this — TeeStream must stay active
        // so that error responses written by outer middleware are also captured.
        context.Response.OnCompleted(async () =>
        {
            // Restore the original stream now that everything has been written.
            if (responseCapture is not null)
                context.Response.Body = originalResponseBody;

            stopwatch.Stop();

            string? responseBody = null;
            try
            {
                if (responseCapture is not null)
                    responseBody = TryReadResponseBody(responseCapture, responseTee!.TotalBytes,
                        context.Response.ContentType, context.Response.ContentLength, opt);
            }
            finally
            {
                responseCapture?.Dispose();
            }

            var httpEvent = new HttpEvent
            {
                Timestamp = DateTimeOffset.UtcNow,
                Path = requestPath,
                Method = context.Request.Method,
                StatusCode = context.Response.StatusCode,
                DurationMs = stopwatch.ElapsedMilliseconds,
                Headers = FilterHeaders(context.Request.Headers, opt),
                RequestSizeBytes = context.Request.ContentLength,
                // Capture is capped at MaxBodyBytes, so its length is not a reliable size —
                // only report the declared Content-Length, leaving null when unknown.
                ResponseSizeBytes = context.Response.ContentLength,
                RequestBody = requestBody,
                ResponseBody = responseBody,
                TraceId = traceId
            };

            await sink.TrackHttpAsync(httpEvent);
        });

        // No finally block restoring the stream — OnCompleted handles it.
        await next(context);
    }

    private static ReadOnlyDictionary<string, string?[]> FilterHeaders(IHeaderDictionary headers,
        MetriqueeOptions opt)
    {
        var dict = new Dictionary<string, string?[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in headers)
            if (opt.Http.SensitiveHeaders.Contains(kv.Key))
                dict[kv.Key] = ["***"];
            else
                dict[kv.Key] = kv.Value.ToArray();

        return dict.AsReadOnly();
    }

    private static async Task<string?> TryReadRequestBody(HttpContext ctx, MetriqueeOptions opt)
    {
        // No buffer limit: capping it here would make EnableBuffering throw on any body larger
        // than the *log* cap, failing the request. We only want to log a prefix, never reject.
        try
        {
            var contentType = ctx.Request.ContentType;
            if (contentType is null) return null;
            if (!BodyCapture.IsCapturedContentType(contentType, opt.Http))
                // Binary bodies are never read: record what it was and how big, if declared.
                return BodyCapture.BinaryMarker(contentType, ctx.Request.ContentLength);

            ctx.Request.EnableBuffering();
            ctx.Request.Body.Position = 0;

            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8, false, leaveOpen: true);
            var body = await reader.ReadToEndAsync();
            ctx.Request.Body.Position = 0;

            return BodyCapture.Process(body, Encoding.UTF8.GetByteCount(body), contentType, opt.Http);
        }
        catch
        {
            // Body capture must never affect request handling.
            return null;
        }
    }

    private static string? TryReadResponseBody(MemoryStream captured, long totalBytes, string? contentType,
        long? contentLength, MetriqueeOptions opt)
    {
        if (!opt.Http.ShouldCaptureResponseBody || totalBytes == 0 || contentType is null) return null;
        if (!BodyCapture.IsCapturedContentType(contentType, opt.Http))
            return BodyCapture.BinaryMarker(contentType, contentLength ?? totalBytes);
        if (totalBytes > BodyCapture.MaskReadLimitBytes) return BodyCapture.OmittedMarker(totalBytes);

        captured.Position = 0;
        using var reader = new StreamReader(captured, Encoding.UTF8,
            false, leaveOpen: true);
        var body = reader.ReadToEnd();

        if (string.IsNullOrWhiteSpace(body)) return null;

        return BodyCapture.Process(body, totalBytes, contentType, opt.Http);
    }

    // Passes every write straight through to the original response stream, while mirroring
    // at most maxCaptureBytes into the capture buffer and counting every byte written. This bounds
    // memory even for large or streaming responses, instead of duplicating the entire payload in RAM.
    private sealed class TeeStream(Stream original, MemoryStream capture, int maxCaptureBytes,
        Func<bool> shouldCapture) : Stream
    {
        private bool? _capturing;

        // Evaluated once, on the first write, when the response headers (Content-Type) are final.
        private int CaptureRemaining => (_capturing ??= shouldCapture()) ? maxCaptureBytes - (int)capture.Length : 0;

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
                capture.Write(buffer, offset, capturable);
            original.Write(buffer, offset, count);
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count,
            CancellationToken cancellationToken)
        {
            TotalBytes += count;
            var capturable = Math.Min(count, CaptureRemaining);
            if (capturable > 0)
                await capture.WriteAsync(buffer.AsMemory(offset, capturable), cancellationToken);
            await original.WriteAsync(buffer.AsMemory(offset, count), cancellationToken);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            TotalBytes += buffer.Length;
            var capturable = Math.Min(buffer.Length, CaptureRemaining);
            if (capturable > 0)
                await capture.WriteAsync(buffer[..capturable], cancellationToken);
            await original.WriteAsync(buffer, cancellationToken);
        }
    }
}