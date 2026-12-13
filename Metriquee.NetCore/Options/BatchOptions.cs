namespace Metriquee.NetCore.Options;

public sealed record BatchOptions
{
    // Maximum number of items in a single batch
    public int MaxBatchSize { get; init; } = 100;

    // The platform rejects ingest requests above 10 MB, so larger configured values are lowered to it.
    public const int MaxAllowedPayloadSizeMb = 10;

    private readonly int _maxPayloadSizeMb = 2;

    // Maximum payload size in megabytes (batches above it are split). Capped at MaxAllowedPayloadSizeMb.
    public int MaxPayloadSizeMb
    {
        get => _maxPayloadSizeMb;
        init => _maxPayloadSizeMb = Math.Min(value, MaxAllowedPayloadSizeMb);
    }

    // Maximum time to wait before flushing a batch
    public int FlushIntervalSeconds { get; init; } = 5;

    // Timeout of one request to the ingest API. A timeout counts as a temporary failure and is retried.
    public int RequestTimeoutSeconds { get; init; } = 10;
}