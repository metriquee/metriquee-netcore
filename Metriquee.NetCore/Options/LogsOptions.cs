namespace Metriquee.NetCore.Options;

/// <summary>
///     Sending the app's own <c>ILogger</c> entries to the platform. Which levels are sent is set per app in the
///     Metriquee dashboard (default: <c>Information</c>, and <c>Warning</c> for <c>Microsoft.*</c> and
///     <c>System.*</c>); the console keeps the standard <c>Logging:LogLevel</c> settings.
/// </summary>
public sealed record LogsOptions
{
    /// <summary>Send log entries to the platform (only when <c>Sender.ConnectionString</c> is set).</summary>
    public bool IsEnabled { get; set; } = true;
}
