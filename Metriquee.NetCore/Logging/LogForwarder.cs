using System.Collections.Concurrent;
using Metriquee.NetCore.Abstractions;
using Metriquee.NetCore.Models;
using Metriquee.NetCore.Options;
using Microsoft.Extensions.Logging;

namespace Metriquee.NetCore.Logging;

/// <summary>
///     Hands log entries from <see cref="MetriqueeLoggerProvider" /> to the ingest sink. It has no
///     dependencies of its own: the logger provider is created by the logging system, and the sink itself
///     logs, so the provider must not depend on the sink directly (that would be a cycle). The sink is
///     attached when the host starts (<see cref="LogForwarderAttacher" />); entries written before that wait
///     in a small buffer.
/// </summary>
internal sealed class LogForwarder
{
    private const int EarlyBufferSize = 500;

    // The SDK's own output never goes to the platform: its sender, the per-request log line (the HTTP event
    // already holds it) and the sender's HttpClient.
    private static readonly string[] ExcludedPrefixes =
    [
        "Metriquee.NetCore", "Metriquee.Http", "System.Net.Http.HttpClient.Metriquee"
    ];

    private readonly ConcurrentQueue<LogEvent> _early = new();
    private volatile IIngestSink? _sink;
    private volatile bool _enabled = true;
    private volatile LogLevelRules _rules = LogLevelRules.Default;

    public IReadOnlyCollection<string> MaskedFields { get; private set; } = new HttpOptions().MaskedFields;
    public int MaxStackTraceLines { get; private set; } = new ExceptionOptions().MaxStackTraceLines;

    public LogLevelRules Rules
    {
        get => _rules;
        set => _rules = value;
    }

    public bool IsEnabled(string category, LogLevel level) =>
        _enabled && _rules.Allows(category, level) && !IsExcluded(category);

    public void Write(LogEvent evt)
    {
        var sink = _sink;
        if (sink is not null)
        {
            _ = sink.TrackLogAsync(evt);
            return;
        }

        _early.Enqueue(evt);
        while (_early.Count > EarlyBufferSize && _early.TryDequeue(out _))
        {
        }
    }

    /// <summary>Connects the sink. With logs disabled the buffer is dropped and nothing more is kept.</summary>
    public void Attach(IIngestSink sink, MetriqueeOptions options)
    {
        MaskedFields = options.Http.MaskedFields;
        MaxStackTraceLines = options.Exceptions.MaxStackTraceLines;
        _enabled = options.Logs.IsEnabled && options.Sender.IsConfigured;
        if (!_enabled)
        {
            _early.Clear();
            return;
        }

        _sink = sink;
        while (_early.TryDequeue(out var evt)) _ = sink.TrackLogAsync(evt);
    }

    internal static bool IsExcluded(string category)
    {
        foreach (var prefix in ExcludedPrefixes)
            if (category.StartsWith(prefix, StringComparison.Ordinal)) return true;
        return false;
    }
}
