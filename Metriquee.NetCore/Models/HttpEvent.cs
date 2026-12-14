namespace Metriquee.NetCore.Models;

internal sealed record HttpEvent
{
    // Stable id, set once when the event is created: a retried batch resends the same ids, so the platform
    // stores each event once.
    public Guid Id { get; init; } = Guid.NewGuid();

    public required DateTimeOffset Timestamp { get; init; }

    public required string Path { get; init; }

    // The route template that handled the request ("/orders/{id}"); null when no routed endpoint ran.
    public string? Route { get; init; }
    public required string Method { get; init; }
    public required int StatusCode { get; init; }
    // Milliseconds with 0.1 ms precision: fast endpoints take well under a millisecond.
    public required double DurationMs { get; init; }

    public required IReadOnlyDictionary<string, string?[]> Headers { get; init; }

    public long? RequestSizeBytes { get; init; }
    public long? ResponseSizeBytes { get; init; }

    public string? RequestBody { get; init; }
    public string? ResponseBody { get; init; }

    // "full", "truncated", "binary", "too_large" or "unmaskable"; null when the body was not captured.
    public string? RequestBodyStatus { get; init; }
    public string? ResponseBodyStatus { get; init; }

    // Media type of each body without parameters (e.g. application/json).
    public string? RequestContentType { get; init; }
    public string? ResponseContentType { get; init; }

    public required string TraceId { get; init; }
}