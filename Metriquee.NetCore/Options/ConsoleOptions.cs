namespace Metriquee.NetCore.Options;

/// <summary>Colours for the Metriquee console output.</summary>
public enum ConsoleTheme
{
    /// <summary>Colours for a dark terminal background.</summary>
    Dark,

    /// <summary>Colours for a light terminal background.</summary>
    Light,

    /// <summary>Plain text, no colour codes (also used when the NO_COLOR environment variable is set).</summary>
    None
}

/// <summary>
///     The app's <c>ILogger</c> output on the console. Level filters stay the standard
///     <c>Logging:LogLevel</c> settings.
/// </summary>
public sealed record ConsoleOptions
{
    /// <summary>Format console logs with the Metriquee formatter (coloured, one line per entry).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    ///     Remove the host's default logging providers (console, debug, event source, event log) so the
    ///     Metriquee console is the only output. When false, the other providers stay and only the console
    ///     format changes. Read from the <c>AddMetriquee</c> lambda.
    /// </summary>
    public bool ReplaceDefaultLogger { get; set; } = true;

    public ConsoleTheme Theme { get; set; } = ConsoleTheme.Dark;

    /// <summary>.NET format string for the time at the start of each line.</summary>
    public string TimestampFormat { get; set; } = "HH:mm:ss";

    /// <summary>Append the current trace id to each line logged inside a request.</summary>
    public bool ShowTraceId { get; set; } = true;
}
