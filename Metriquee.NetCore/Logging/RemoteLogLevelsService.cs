using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Metriquee.NetCore.Options;
using Metriquee.NetCore.Sinks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Metriquee.NetCore.Logging;

/// <summary>
///     Keeps <see cref="LogForwarder.Rules" /> in step with the app's log-level rules in the dashboard. It
///     reads <c>GET {ingest}/api/logs/config</c> when the host starts and then every
///     <see cref="Interval" />, sending the last ETag so an unchanged config costs a 304. A failed or
///     unreachable read keeps the last known rules (the defaults until the first read succeeds), so the
///     app never needs a restart and never stops logging because the platform is down.
/// </summary>
internal sealed class RemoteLogLevelsService(
    IHttpClientFactory httpClientFactory,
    IOptions<MetriqueeOptions> options,
    LogForwarder forwarder,
    ILogger<RemoteLogLevelsService> logger,
    TimeProvider? timeProvider = null) : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private EntityTagHeaderValue? _etag;

    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>The config version last applied; 0 before the first successful read.</summary>
    public long Version { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var o = options.Value;
        if (!o.Logs.IsEnabled || !o.Sender.IsConfigured) return;

        while (!stoppingToken.IsCancellationRequested)
        {
            await RefreshAsync(stoppingToken);
            try
            {
                await Task.Delay(Interval, _time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>One read of the platform config. Returns true when new rules were applied.</summary>
    internal async Task<bool> RefreshAsync(CancellationToken ct)
    {
        try
        {
            var sender = options.Value.Sender;
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{sender.BaseUrl.TrimEnd('/')}/api/logs/config");
            request.Headers.Add("X-Api-Key", sender.ApiKey);
            if (_etag is not null) request.Headers.IfNoneMatch.Add(_etag);

            using var response = await httpClientFactory.CreateClient(SenderIngestSink.HttpClientName)
                .SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.NotModified) return false;
            if (!response.IsSuccessStatusCode)
            {
                logger.LogDebug("Metriquee log-level config read failed with HTTP {Status}; keeping the current rules",
                    (int)response.StatusCode);
                return false;
            }

            var config = await response.Content.ReadFromJsonAsync<LogConfigResponse>(JsonOptions, ct);
            if (config?.LogLevels is null) return false;

            var rules = new List<(string, Microsoft.Extensions.Logging.LogLevel)>();
            foreach (var rule in config.LogLevels)
                if (LogLevelRules.ParseLevel(rule.Level) is { } level)
                    rules.Add((rule.Category ?? "", level));

            forwarder.Rules = new LogLevelRules(rules);
            Version = config.Version;
            _etag = response.Headers.ETag;
            logger.LogDebug("Metriquee log-level rules version {Version} applied ({Count} rule(s))", config.Version,
                rules.Count);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Metriquee log-level config read failed; keeping the current rules");
            return false;
        }
    }

    private sealed record LogConfigResponse(long Version, List<LogLevelRuleDto>? LogLevels);

    private sealed record LogLevelRuleDto(string? Category, string? Level);
}
