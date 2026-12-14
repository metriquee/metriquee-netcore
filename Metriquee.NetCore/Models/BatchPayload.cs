namespace Metriquee.NetCore.Models;

internal sealed record BatchPayload
{
    // Fixed when the batch is built, so a retry of the same batch carries the same id.
    public Guid BatchId { get; init; }

    // Events dropped since the last accepted batch because the queue was full (see BatchOptions.MaxQueueSize).
    public long? DroppedEvents { get; init; }

    public required DateTimeOffset FlushedAt { get; init; }

    // Process-wide resource tags (see ResourceOptions). Carried at the batch level since they are
    // constant for the lifetime of the process.
    public string? Environment { get; init; }
    public string? Release { get; init; }
    public string? Host { get; init; }

    public List<HttpEvent> HttpEvents { get; init; } = [];
    public List<ExceptionEvent> ExceptionEvents { get; init; } = [];
    public List<MetricsEvent> MetricsEvents { get; init; } = [];
    public List<HealthEvent> HealthEvents { get; init; } = [];
    public List<LogEvent> LogEvents { get; init; } = [];
}