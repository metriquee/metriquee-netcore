namespace Metriquee.NetCore.Models;

internal sealed record MetricsEvent
{
    // Stable id, set once when the event is created: a retried batch resends the same ids, so the platform
    // stores each event once.
    public Guid Id { get; init; } = Guid.NewGuid();

    public required DateTimeOffset Timestamp { get; init; }

    public double? CpuProcessPercent { get; init; }
    public long? WorkingSetBytes { get; init; }
    public long? ManagedHeapBytes { get; init; }

    public int Gen0Collections { get; init; }
    public int Gen1Collections { get; init; }
    public int Gen2Collections { get; init; }

    public int ThreadPoolAvailableWorkerThreads { get; init; }
    public int ThreadPoolAvailableIoThreads { get; init; }
    public int ThreadPoolMaxWorkerThreads { get; init; }
    public int ThreadPoolMaxIoThreads { get; init; }

    public double? RequestsPerSecond { get; init; }
}