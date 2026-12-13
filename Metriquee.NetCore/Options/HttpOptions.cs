namespace Metriquee.NetCore.Options;

public sealed record HttpOptions
{
    // Indicates whether HTTP logging is enabled
    public bool IsEnabled { get; set; } = true;

    // Indicates whether to capture HTTP request bodies
    public bool ShouldCaptureRequestBody { get; set; }

    // Indicates whether to capture HTTP response bodies
    public bool ShouldCaptureResponseBody { get; set; }

    // The platform stores at most this much of each body; larger configured values are lowered to it.
    public const int MaxAllowedBodyBytes = 128 * 1024;

    private int _maxBodyBytes = 32 * 1024;

    // Maximum stored size of each body in bytes, applied separately to the request and the response
    // body (after masking). Default 32 KB, capped at MaxAllowedBodyBytes (128 KB).
    public int MaxBodyBytes
    {
        get => _maxBodyBytes;
        set => _maxBodyBytes = Math.Min(value, MaxAllowedBodyBytes);
    }

    // URL paths to exclude from logging (case-insensitive prefix match). Example: "/api/health"
    public HashSet<string> ExcludedPaths { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // Header names whose values will be replaced with "***" in logs. Example: "Authorization"
    public HashSet<string> SensitiveHeaders { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization", "Cookie", "Set-Cookie"
    };

    // Content types whose bodies are captured (case-insensitive). Entries are exact media types,
    // "type/*" (any subtype) or "*+suffix" (structured-syntax suffix such as application/problem+json).
    // Any other content type is recorded as "[binary: <content-type>, <size>]" instead of its body;
    // a body without a Content-Type is not captured.
    public HashSet<string> CapturedContentTypes { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "application/json", "*+json", "text/*", "application/xml", "*+xml", "application/x-www-form-urlencoded"
    };

    // JSON field names whose values will be replaced with "***" in logged bodies (case-insensitive). Example: "password"
    public HashSet<string> MaskedFields { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "password"
    };
}