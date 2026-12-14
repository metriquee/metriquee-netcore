namespace Metriquee.NetCore.Options;

public sealed record HttpOptions
{
    // Indicates whether HTTP logging is enabled
    public bool IsEnabled { get; set; } = true;

    private double _sampleRate = 1;

    // Share of requests sent to the platform, 0 to 1 (default 1, every request). Requests that end with a
    // 5xx status or had an exception sent are always sent. The platform counts each sampled request as
    // 1 / SampleRate requests, so totals and rates stay right; the request list shows only the sent ones.
    public double SampleRate
    {
        get => _sampleRate;
        set => _sampleRate = double.IsNaN(value) ? 1 : Math.Clamp(value, 0, 1);
    }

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

    // Header names whose values are replaced with "***" (exact, case-insensitive). A header whose name
    // matches MaskedFields (e.g. X-Auth-Token) is masked too. Add or remove entries as needed.
    public HashSet<string> SensitiveHeaders { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization", "Cookie", "Set-Cookie", "X-Api-Key", "Proxy-Authorization"
    };

    // Content types whose bodies are captured (case-insensitive). Entries are exact media types,
    // "type/*" (any subtype) or "*+suffix" (structured-syntax suffix such as application/problem+json).
    // Any other content type is recorded as "[binary: <content-type>, <size>]" instead of its body;
    // a body without a Content-Type is not captured.
    public HashSet<string> CapturedContentTypes { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "application/json", "*+json", "text/*", "application/xml", "*+xml", "application/x-www-form-urlencoded"
    };

    // Names whose values are replaced with "***": JSON fields (at any depth), form fields, query string
    // parameters in URL headers such as Referer, and header names. Matching ignores case and separators and
    // is partial ("user_password", "accessToken" match); entries of three letters or fewer must be a whole
    // word ("userPin" matches "pin", "shipping" does not). Add or remove entries as needed.
    public HashSet<string> MaskedFields { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "password", "passwd", "pwd", "secret", "token", "access_token", "refresh_token", "apikey", "api_key",
        "authorization", "cardnumber", "cvv", "cvc", "pin", "iban", "ssn", "otp", "privatekey", "clientsecret",
        "connectionstring"
    };
}