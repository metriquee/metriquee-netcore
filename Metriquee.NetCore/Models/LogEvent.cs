namespace Metriquee.NetCore.Models;

/// <summary>One <c>ILogger</c> entry of the app, sent to the platform.</summary>
internal sealed record LogEvent
{
    // Stable id, set once when the event is created: a retried batch resends the same ids, so the platform
    // stores each event once.
    public Guid Id { get; init; } = Guid.NewGuid();

    public required DateTimeOffset Timestamp { get; init; }

    /// <summary>Trace, Debug, Information, Warning, Error or Critical.</summary>
    public required string Level { get; init; }

    public required string Category { get; init; }

    /// <summary>The rendered message (sensitive values masked).</summary>
    public required string Message { get; init; }

    /// <summary>The message template (<c>{OriginalFormat}</c>), when the entry was a structured one.</summary>
    public string? MessageTemplate { get; init; }

    public int? EventId { get; init; }
    public string? EventName { get; init; }

    /// <summary>Structured values of the entry and of its scopes, as text (sensitive names masked).</summary>
    public IReadOnlyDictionary<string, string?>? Properties { get; init; }

    public string? ExceptionType { get; init; }

    /// <summary>The exception with its inner exceptions and stack traces (<c>Exception.ToString()</c>).</summary>
    public string? Exception { get; init; }

    public string? TraceId { get; init; }
    public string? SpanId { get; init; }
}
