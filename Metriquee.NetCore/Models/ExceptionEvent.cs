using Metriquee.NetCore.Abstractions;

namespace Metriquee.NetCore.Models;

internal sealed record ExceptionEvent
{
    // Stable id, set once when the event is created: a retried batch resends the same ids, so the platform
    // stores each event once.
    public Guid Id { get; init; } = Guid.NewGuid();

    public required DateTimeOffset Timestamp { get; init; }

    public required string Type { get; init; }
    public required string Message { get; init; }
    public required string StackTrace { get; init; }

    public InnerExceptionInfo? InnerException { get; init; }

    public required string TraceId { get; init; }

    public string? Path { get; init; }
    public string? Route { get; init; }
    public string? Method { get; init; }

    // The request's user and tags (IMetriquee.SetUser / SetTag), plus the tags given to CaptureException.
    public MetriqueeUser? User { get; init; }
    public IReadOnlyDictionary<string, string>? Tags { get; init; }

    // True when sent with IMetriquee.CaptureException (the app handled it), false when it was unhandled.
    public bool Handled { get; init; }
}

internal sealed record InnerExceptionInfo
{
    public required string Type { get; init; }
    public required string Message { get; init; }
    public string? StackTrace { get; init; }
    public InnerExceptionInfo? InnerException { get; init; }
}