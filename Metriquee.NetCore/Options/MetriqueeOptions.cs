using Metriquee.NetCore.Abstractions;

namespace Metriquee.NetCore.Options;

public sealed record MetriqueeOptions
{
    public HttpOptions Http { get; set; } = new();
    public ExceptionOptions Exceptions { get; set; } = new();
    public MetricsOptions Metrics { get; set; } = new();
    public HealthOptions Health { get; set; } = new();
    public BatchOptions Batch { get; set; } = new();
    public SenderOptions Sender { get; set; } = new();
    public ResourceOptions Resource { get; set; } = new();
    public ConsoleOptions Console { get; set; } = new();
    public LogsOptions Logs { get; set; } = new();
    public TracingOptions Tracing { get; set; } = new();

    /// <summary>
    ///     Called for every HTTP and exception event before it is queued: change the event (remove a header, cut a
    ///     body, add a tag) and return true to send it, or return false to drop it. Runs on the request's thread
    ///     for exceptions and after the response for HTTP events, so keep it fast. A callback that throws is
    ///     logged and the event is sent unchanged.
    /// </summary>
    public Func<MetriqueeEvent, bool>? BeforeSend { get; set; }
}