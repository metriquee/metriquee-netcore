namespace Metriquee.NetCore.Options;

/// <summary>
///     Distributed tracing with OpenTelemetry. <c>AddMetriquee</c> sets up the official OpenTelemetry .NET SDK:
///     spans for incoming requests and outgoing <c>HttpClient</c> calls (W3C <c>traceparent</c>), plus the app's
///     own <see cref="Sources" />, exported over OTLP to the Metriquee ingest endpoint. Sent only when
///     <c>Sender.ConnectionString</c> is set. An app that configures OpenTelemetry itself keeps its own exporters;
///     Metriquee adds one more.
/// </summary>
public sealed record TracingOptions
{
    /// <summary>Set up tracing at all. Read when <c>AddMetriquee</c> runs, so set it in its configure lambda.</summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>
    ///     Share of new traces that are recorded, from 0 to 1 (default 1, every trace). A request that arrives with
    ///     a <c>traceparent</c> follows the caller's decision, so a trace is never cut in half.
    /// </summary>
    public double SampleRate { get; set; } = 1.0;

    /// <summary>
    ///     Names of the app's own <c>ActivitySource</c>s to record, e.g. <c>"Shop.Checkout"</c> or <c>"Shop.*"</c>.
    ///     Read when <c>AddMetriquee</c> runs, so add them in its configure lambda.
    /// </summary>
    public HashSet<string> Sources { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Record outgoing <c>HttpClient</c> calls as client spans (calls to Metriquee itself never are).</summary>
    public bool HttpClientSpans { get; set; } = true;

    /// <summary>The OpenTelemetry <c>service.name</c>; defaults to the entry assembly's name.</summary>
    public string? ServiceName { get; set; }
}
