using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Metriquee.NetCore.Abstractions;
using Metriquee.NetCore.Internal;
using Metriquee.NetCore.Models;
using Metriquee.NetCore.Options;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Metriquee.NetCore.Logging;

/// <summary>
///     Sends the app's <c>ILogger</c> entries to the platform. Every entry passes the standard logging
///     filters for this provider first (<c>AddMetriquee</c> opens them fully for it), then the per-app level
///     rules set in the dashboard (<see cref="LogLevelRules" />). The SDK's own categories are never sent.
///     Structured values and scope values become properties; a property whose name is sensitive
///     (<see cref="HttpOptions.MaskedFields" />) is masked, in the properties and in the rendered message.
/// </summary>
[ProviderAlias("Metriquee")]
internal sealed class MetriqueeLoggerProvider(LogForwarder forwarder) : ILoggerProvider, ISupportExternalScope
{
    private IExternalScopeProvider? _scopes;

    public ILogger CreateLogger(string categoryName) => new MetriqueeLogger(categoryName, forwarder, () => _scopes);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

    public void Dispose()
    {
    }
}

internal sealed partial class MetriqueeLogger(
    string category,
    LogForwarder forwarder,
    Func<IExternalScopeProvider?> scopes) : ILogger
{
    internal const int MaxMessageLength = 8 * 1024;
    internal const int MaxExceptionLength = 32 * 1024;
    internal const int MaxProperties = 40;
    internal const int MaxPropertyLength = 1024;
    private const string OriginalFormat = "{OriginalFormat}";

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull =>
        scopes()?.Push(state);

    public bool IsEnabled(LogLevel logLevel) => forwarder.IsEnabled(category, logLevel);

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;

        try
        {
            forwarder.Write(Build(logLevel, eventId, state, exception, formatter));
        }
        catch
        {
            // Logging must never break the app.
        }
    }

    private LogEvent Build<TState>(LogLevel level, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        var masked = forwarder.MaskedFields;
        var properties = new Dictionary<string, string?>(StringComparer.Ordinal);
        string? template = null;
        var sensitive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (state is IEnumerable<KeyValuePair<string, object?>> values)
            foreach (var (key, value) in values)
            {
                if (key == OriginalFormat)
                {
                    template = value?.ToString();
                    continue;
                }

                Add(properties, sensitive, key, value, masked);
            }

        scopes()?.ForEachScope((scope, props) =>
        {
            if (scope is IEnumerable<KeyValuePair<string, object?>> scopeValues)
                foreach (var (key, value) in scopeValues)
                    if (key != OriginalFormat && !props.ContainsKey(key))
                        Add(props, sensitive, key, value, masked);
        }, properties);

        var message = sensitive.Count > 0 && template is not null
            ? Render(template, properties)
            : formatter(state, exception);

        var activity = Activity.Current;
        return new LogEvent
        {
            Timestamp = DateTimeOffset.UtcNow,
            Level = level.ToString(),
            Category = category,
            Message = Cut(message, MaxMessageLength) ?? "",
            MessageTemplate = Cut(template, MaxMessageLength),
            EventId = eventId.Id != 0 ? eventId.Id : null,
            EventName = eventId.Name,
            Properties = properties.Count > 0 ? properties : null,
            ExceptionType = exception?.GetType().FullName,
            Exception = exception is null ? null : Cut(StackLines(exception.ToString()), MaxExceptionLength),
            TraceId = activity?.TraceId.ToString(),
            SpanId = activity?.SpanId.ToString()
        };
    }

    private static void Add(Dictionary<string, string?> properties, HashSet<string> sensitive, string key,
        object? value, IReadOnlyCollection<string> masked)
    {
        if (properties.Count >= MaxProperties || string.IsNullOrEmpty(key)) return;

        if (SensitiveNames.IsSensitive(key, masked))
        {
            sensitive.Add(key);
            properties[key] = BodyCapture.MaskedValue;
            return;
        }

        properties[key] = Cut(Format(value), MaxPropertyLength);
    }

    private static string? Format(object? value) => value switch
    {
        null => null,
        string s => s,
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        System.Collections.IEnumerable e => string.Join(", ", e.Cast<object?>().Take(20).Select(Format)),
        _ => value.ToString()
    };

    // Re-renders a structured message from its template with the (masked) property values, so a sensitive
    // value never appears in the message text.
    internal static string Render(string template, IReadOnlyDictionary<string, string?> properties) =>
        Placeholder().Replace(template, m =>
        {
            var name = m.Groups["name"].Value;
            return properties.TryGetValue(name, out var v) ? v ?? "(null)" : m.Value;
        });

    private string StackLines(string text)
    {
        var max = forwarder.MaxStackTraceLines;
        if (max <= 0) return text;
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        return lines.Length <= max
            ? text
            : string.Join('\n', lines.Take(max)) + $"\n... truncated ({lines.Length - max} more lines)";
    }

    private static string? Cut(string? value, int max)
    {
        if (value is null || value.Length <= max) return value;
        var sb = new StringBuilder(value, 0, max, max + 16);
        sb.Append("… [cut]");
        return sb.ToString();
    }

    [GeneratedRegex(@"\{[@$]?(?<name>[A-Za-z0-9_\.]+)(?:[,:][^}]*)?\}")]
    private static partial Regex Placeholder();
}

/// <summary>Connects the <see cref="LogForwarder" /> to the ingest sink when the host starts.</summary>
internal sealed class LogForwarderAttacher(
    LogForwarder forwarder,
    IIngestSink sink,
    IOptions<MetriqueeOptions> options) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        forwarder.Attach(sink, options.Value);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
