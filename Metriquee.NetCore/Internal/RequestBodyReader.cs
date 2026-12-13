using System.Buffers;
using System.Text;
using Metriquee.NetCore.Options;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace Metriquee.NetCore.Internal;

/// <summary>
///     Reads a request body for capture without ever pulling more than
///     <see cref="BodyCapture.MaskReadLimitBytes" /> into memory, and rewinds it so the application still
///     sees the whole body.
/// </summary>
internal static class RequestBodyReader
{
    private const int CopyBufferBytes = 16 * 1024;

    public static async Task<CapturedBody> ReadAsync(HttpRequest request, HttpOptions options, CancellationToken ct)
    {
        var contentType = request.ContentType;
        if (contentType is null) return CapturedBody.None;

        if (BodyCapture.MediaType(contentType) == "multipart/form-data")
            return await SummarizeMultipartAsync(request, contentType, options, ct);

        if (!BodyCapture.IsCapturedContentType(contentType, options))
            // Binary bodies are never read: record what it was and how big, if declared.
            return new CapturedBody(BodyCapture.BinaryMarker(contentType, request.ContentLength),
                BodyCapture.StatusBinary);

        // A declared size over the limit is decided without reading a byte.
        if (request.ContentLength > BodyCapture.MaskReadLimitBytes)
            return new CapturedBody(BodyCapture.OmittedMarker(request.ContentLength.Value),
                BodyCapture.StatusTooLarge);

        // No buffer limit: capping EnableBuffering would make it throw (and fail the request) on a body
        // larger than the cap. Only the prefix we read is buffered; the app streams the rest as usual.
        request.EnableBuffering();
        request.Body.Position = 0;
        try
        {
            // Read one byte past the limit to tell "exactly the limit" from "larger" (chunked bodies).
            var buffer = ArrayPool<byte>.Shared.Rent(BodyCapture.MaskReadLimitBytes + 1);
            try
            {
                var read = await ReadUpToAsync(request.Body, buffer, BodyCapture.MaskReadLimitBytes + 1, ct);
                if (read > BodyCapture.MaskReadLimitBytes)
                    return new CapturedBody(BodyCapture.OmittedOverLimitMarker, BodyCapture.StatusTooLarge);

                var body = Encoding.UTF8.GetString(buffer, 0, read);
                return BodyCapture.ProcessWithStatus(body, read, contentType, options);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        finally
        {
            request.Body.Position = 0;
        }
    }

    /// <summary>
    ///     multipart/form-data: only part names, file names, content types and sizes are recorded; field
    ///     values are masked and file contents are skipped, never kept. Reading stops at the limit.
    /// </summary>
    private static async Task<CapturedBody> SummarizeMultipartAsync(HttpRequest request, string contentType,
        HttpOptions options, CancellationToken ct)
    {
        var header = new StringBuilder("[multipart/form-data");
        if (request.ContentLength is { } total) header.Append(", ").Append(BodyCapture.FormatSize(total));
        header.Append(']');

        if (!MediaTypeHeaderValue.TryParse(contentType, out var mediaType) ||
            HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value is not { Length: > 0 } boundary)
            return new CapturedBody(header.ToString(), BodyCapture.StatusFull);

        var lines = new List<string> { header.ToString() };

        request.EnableBuffering();
        request.Body.Position = 0;
        var skipBuffer = ArrayPool<byte>.Shared.Rent(CopyBufferBytes);
        try
        {
            var reader = new MultipartReader(boundary, request.Body);
            while (true)
            {
                if (request.Body.Position > BodyCapture.MaskReadLimitBytes)
                {
                    lines.Add($"(further parts not read: over {BodyCapture.FormatSize(BodyCapture.MaskReadLimitBytes)})");
                    break;
                }

                var section = await reader.ReadNextSectionAsync(ct);
                if (section is null) break;

                var disposition = section.GetContentDispositionHeader();
                var name = disposition is null ? "" : HeaderUtilities.RemoveQuotes(disposition.Name).Value ?? "";
                string? fileName = null;
                if (disposition is not null)
                {
                    var raw = disposition.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName;
                    if (raw.HasValue) fileName = HeaderUtilities.RemoveQuotes(raw).Value;
                }

                var (size, complete) = await SkipAsync(section.Body, request.Body, skipBuffer, ct);
                var sizeText = complete ? BodyCapture.FormatSize(size) : $"over {BodyCapture.FormatSize(size)}";

                lines.Add(fileName is null
                    ? $"name=\"{name}\" = {BodyCapture.MaskedValue}"
                    : $"name=\"{name}\"; filename=\"{fileName}\"; content-type={section.ContentType ?? "unknown"}; size={sizeText}");
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            lines.Add("(malformed multipart body)");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(skipBuffer);
            request.Body.Position = 0;
        }

        return BodyCapture.Truncated(string.Join('\n', lines), options.MaxBodyBytes);
    }

    // Drains a section without keeping its bytes; stops once the request has been read past the limit.
    private static async Task<(long Size, bool Complete)> SkipAsync(Stream section, Stream requestBody,
        byte[] buffer, CancellationToken ct)
    {
        long size = 0;
        while (true)
        {
            if (requestBody.Position > BodyCapture.MaskReadLimitBytes) return (size, false);
            var read = await section.ReadAsync(buffer, ct);
            if (read == 0) return (size, true);
            size += read;
        }
    }

    private static async Task<int> ReadUpToAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
    {
        var total = 0;
        while (total < count)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, count - total), ct);
            if (read == 0) break;
            total += read;
        }

        return total;
    }
}
