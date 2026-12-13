using Metriquee.NetCore.Internal;

namespace Metriquee.NetCore.Options;

public sealed record SenderOptions
{
    /// <summary>
    ///     Ingest API endpoint and ingest key combined into one value:
    ///     <c>scheme://&lt;apiKey&gt;@host[:port][/path]</c>
    ///     (e.g. <c>https://mq_live_abc123@metriquee.example.com/ingest</c>). This is the single value the
    ///     Metriquee dashboard hands you when you register an app — it is the only sender endpoint config.
    ///     Telemetry is sent only when it is set; without it nothing leaves the app.
    /// </summary>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>Ingest API base URL, parsed from <see cref="ConnectionString" />.</summary>
    public string BaseUrl =>
        SenderConnectionString.TryParse(ConnectionString, out var baseUrl, out _) ? baseUrl : string.Empty;

    /// <summary>Ingest key (sent as <c>X-Api-Key</c>), parsed from <see cref="ConnectionString" />.</summary>
    public string ApiKey =>
        SenderConnectionString.TryParse(ConnectionString, out _, out var apiKey) ? apiKey : string.Empty;

    /// <summary>Whether a connection string is set, so telemetry is sent.</summary>
    public bool IsConfigured => !string.IsNullOrWhiteSpace(ConnectionString);
}