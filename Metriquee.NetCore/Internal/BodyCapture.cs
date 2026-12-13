using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Metriquee.NetCore.Options;

namespace Metriquee.NetCore.Internal;

/// <summary>
///     Turns a captured request/response body into what is sent to the platform. The whole body is
///     masked first and only then truncated, so a masked field can never survive past the cut. A body
///     that cannot be masked safely is not sent at all.
/// </summary>
internal static class BodyCapture
{
    // What happened to a body; sent next to it so the dashboard can say why a body is missing or cut.
    public const string StatusFull = "full";
    public const string StatusTruncated = "truncated";
    public const string StatusBinary = "binary";
    public const string StatusTooLarge = "too_large";
    public const string StatusUnmaskable = "unmaskable";

    /// <summary>
    ///     Bodies are read up to this size so they can be masked as a whole. Larger bodies are not sent.
    ///     This is a read limit for masking only; what is stored is capped by <see cref="HttpOptions.MaxBodyBytes" />.
    /// </summary>
    public const int MaskReadLimitBytes = 1024 * 1024;

    public const string MaskedValue = "***";
    public const string UnmaskableMarker = "[body omitted: could not be masked]";

    /// <summary>
    ///     Whether a body of this content type is captured as text (see
    ///     <see cref="HttpOptions.CapturedContentTypes" />). A missing content type is never captured.
    /// </summary>
    public static bool IsCapturedContentType(string? contentType, HttpOptions options)
    {
        var mediaType = MediaType(contentType);
        if (mediaType is null) return false;

        foreach (var pattern in options.CapturedContentTypes)
        {
            if (string.Equals(pattern, mediaType, StringComparison.OrdinalIgnoreCase)) return true;
            if (pattern.StartsWith("*+", StringComparison.Ordinal) &&
                mediaType.EndsWith(pattern[1..], StringComparison.OrdinalIgnoreCase)) return true;
            if (pattern.EndsWith("/*", StringComparison.Ordinal) &&
                mediaType.StartsWith(pattern[..^1], StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    /// <summary>Recorded in place of a body whose content type is not captured.</summary>
    public static string BinaryMarker(string? contentType, long? sizeBytes)
    {
        var mediaType = MediaType(contentType) ?? "unknown";
        return sizeBytes is { } size ? $"[binary: {mediaType}, {FormatSize(size)}]" : $"[binary: {mediaType}]";
    }

    /// <summary>A body of unknown size (chunked) that turned out to be over the limit while reading.</summary>
    public static readonly string OmittedOverLimitMarker = $"[body omitted: over {FormatSize(MaskReadLimitBytes)}]";

    public static string OmittedMarker(long sizeBytes)
    {
        return $"[body omitted: {FormatSize(sizeBytes)}]";
    }

    /// <summary>
    ///     Masks, then truncates a body. <paramref name="totalBytes" /> is the body's full size, which may
    ///     exceed what was read.
    /// </summary>
    public static string? Process(string? body, long totalBytes, string? contentType, HttpOptions options) =>
        ProcessWithStatus(body, totalBytes, contentType, options).Text;

    /// <summary>As <see cref="Process" />, also saying whether the body is whole, cut, or not sent.</summary>
    public static CapturedBody ProcessWithStatus(string? body, long totalBytes, string? contentType,
        HttpOptions options)
    {
        if (string.IsNullOrEmpty(body)) return CapturedBody.None;
        if (totalBytes > MaskReadLimitBytes) return new CapturedBody(OmittedMarker(totalBytes), StatusTooLarge);

        string masked;
        if (IsFormUrlEncoded(contentType))
            masked = SensitiveNames.MaskPairs(body, options.MaskedFields);
        else if (TryMaskJson(body, options.MaskedFields, out var json))
            masked = json;
        else if (IsJson(contentType))
            // Declared JSON that does not parse could still hold secrets in a shape we cannot see.
            return new CapturedBody(UnmaskableMarker, StatusUnmaskable);
        else
            masked = body;

        return Truncated(masked, options.MaxBodyBytes);
    }

    /// <summary>Cuts text at the stored-size limit and says whether it was cut.</summary>
    public static CapturedBody Truncated(string text, int maxBytes)
    {
        var cut = TruncateToUtf8Bytes(text, maxBytes);
        return new CapturedBody(cut, cut.Length < text.Length ? StatusTruncated : StatusFull);
    }

    public static string FormatSize(long bytes)
    {
        return bytes switch
        {
            >= 1024 * 1024 => $"{bytes / (1024d * 1024d):0.#} MB",
            >= 1024 => $"{bytes / 1024d:0.#} KB",
            _ => $"{bytes} B"
        };
    }

    // Truncates a string so its UTF-8 encoding is at most maxBytes, without splitting a
    // multi-byte character. Returns the input unchanged when it already fits.
    public static string TruncateToUtf8Bytes(string value, int maxBytes)
    {
        if (maxBytes <= 0 || string.IsNullOrEmpty(value)) return value;
        if (Encoding.UTF8.GetByteCount(value) <= maxBytes) return value;

        var bytes = Encoding.UTF8.GetBytes(value);
        var count = maxBytes;
        // Walk back off any continuation byte (10xxxxxx) so we cut on a char boundary.
        while (count > 0 && (bytes[count] & 0b1100_0000) == 0b1000_0000)
            count--;

        return Encoding.UTF8.GetString(bytes, 0, count);
    }

    public static bool IsJson(string? contentType)
    {
        var mediaType = MediaType(contentType);
        return mediaType is not null &&
               (mediaType == "application/json" || mediaType.EndsWith("+json", StringComparison.Ordinal));
    }

    public static bool IsFormUrlEncoded(string? contentType)
    {
        return MediaType(contentType) == "application/x-www-form-urlencoded";
    }

    /// <summary>The lowercased media type without parameters (<c>application/json; charset=utf-8</c> → <c>application/json</c>).</summary>
    public static string? MediaType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType)) return null;
        var semicolon = contentType.IndexOf(';');
        var mediaType = (semicolon >= 0 ? contentType[..semicolon] : contentType).Trim();
        return mediaType.Length == 0 ? null : mediaType.ToLowerInvariant();
    }

    private static bool TryMaskJson(string body, HashSet<string> maskedFields, out string masked)
    {
        masked = body;
        try
        {
            var node = JsonNode.Parse(body);
            if (node is null) return false;
            MaskNode(node, maskedFields);
            masked = node.ToJsonString();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void MaskNode(JsonNode node, HashSet<string> maskedFields)
    {
        if (node is JsonObject obj)
        {
            foreach (var prop in obj.ToList())
                if (SensitiveNames.IsSensitive(prop.Key, maskedFields))
                    obj[prop.Key] = MaskedValue;
                else if (prop.Value is not null)
                    MaskNode(prop.Value, maskedFields);
        }
        else if (node is JsonArray arr)
        {
            foreach (var item in arr)
                if (item is not null)
                    MaskNode(item, maskedFields);
        }
    }
}
