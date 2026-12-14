namespace Metriquee.NetCore.Abstractions;

/// <summary>Which kind of event <see cref="Options.MetriqueeOptions.BeforeSend" /> is looking at.</summary>
public enum MetriqueeEventKind
{
    Http,
    Exception
}

/// <summary>
///     An HTTP or exception event on its way to the platform, as <see cref="Options.MetriqueeOptions.BeforeSend" />
///     sees it. Change what you need (drop a header, cut a body, rewrite a message, add a tag) and return true to
///     send it, or return false to drop it. Fields that do not apply to the kind are null.
/// </summary>
public sealed class MetriqueeEvent
{
    internal MetriqueeEvent(MetriqueeEventKind kind, DateTimeOffset timestamp, string traceId)
    {
        Kind = kind;
        Timestamp = timestamp;
        TraceId = traceId;
    }

    public MetriqueeEventKind Kind { get; }
    public DateTimeOffset Timestamp { get; }
    public string TraceId { get; }

    public string? Path { get; set; }
    public string? Route { get; set; }
    public string? Method { get; internal set; }

    /// <summary>HTTP only.</summary>
    public int? StatusCode { get; internal set; }

    /// <summary>HTTP only.</summary>
    public double? DurationMs { get; internal set; }

    /// <summary>HTTP only: the request headers (sensitive ones are already masked).</summary>
    public IDictionary<string, string?[]>? Headers { get; set; }

    /// <summary>HTTP only, when body capture is on (already masked and cut to the size limit).</summary>
    public string? RequestBody { get; set; }

    /// <summary>HTTP only, when body capture is on (already masked and cut to the size limit).</summary>
    public string? ResponseBody { get; set; }

    /// <summary>Exception only: the full type name.</summary>
    public string? ExceptionType { get; internal set; }

    /// <summary>Exception only.</summary>
    public string? ExceptionMessage { get; set; }

    /// <summary>Exception only.</summary>
    public string? StackTrace { get; set; }

    public MetriqueeUser? User { get; set; }

    public IDictionary<string, string> Tags { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
}
