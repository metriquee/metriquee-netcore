using System.Diagnostics;
using System.Globalization;
using System.Text;
using Metriquee.NetCore.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;

namespace Metriquee.NetCore.Logging;

/// <summary>
///     One coloured line per log entry, in the style of Serilog's console output:
///     <c>[12:04:31 INF] Category  Message with {Highlighted} values (trace 4bf92f…)</c>, the exception (if
///     any) on the following lines. Colours follow <see cref="ConsoleOptions.Theme" />.
/// </summary>
internal sealed class MetriqueeConsoleFormatter(IOptionsMonitor<MetriqueeOptions> options)
    : ConsoleFormatter(FormatterName)
{
    public const string FormatterName = "metriquee";

    private const string Reset = "\u001b[0m";

    public override void Write<TState>(in LogEntry<TState> logEntry, IExternalScopeProvider? scopeProvider,
        TextWriter textWriter)
    {
        var console = options.CurrentValue.Console;
        var palette = Palette.For(console.Theme);
        var line = new StringBuilder(256);

        var time = DateTimeOffset.Now.ToString(console.TimestampFormat, CultureInfo.InvariantCulture);
        line.Append(palette.Dim).Append('[').Append(time).Append(' ').Append(palette.Reset)
            .Append(palette.Level(logEntry.LogLevel)).Append(LevelText(logEntry.LogLevel)).Append(palette.Reset)
            .Append(palette.Dim).Append("] ").Append(ShortCategory(logEntry.Category)).Append(palette.Reset)
            .Append(' ');

        if (logEntry.State is IReadOnlyList<KeyValuePair<string, object?>> values &&
            values.FirstOrDefault(v => v.Key == "{OriginalFormat}").Value is string template)
            RenderTemplate(line, template, values, palette);
        else
            line.Append(logEntry.Formatter(logEntry.State, logEntry.Exception));

        if (console.ShowTraceId && Activity.Current is { } activity)
            line.Append(palette.Dim).Append(" (trace ").Append(activity.TraceId.ToHexString()).Append(')')
                .Append(palette.Reset);

        textWriter.WriteLine(line.ToString());

        if (logEntry.Exception is { } ex) WriteException(textWriter, ex, palette);
    }

    // Replaces each {Name} / {Name:format} / {Name,align} hole with its value, coloured by type.
    internal static void RenderTemplate(StringBuilder sb, string template,
        IReadOnlyList<KeyValuePair<string, object?>> values, Palette palette)
    {
        var index = 0;
        for (var i = 0; i < template.Length; i++)
        {
            var c = template[i];
            if (c == '{' && i + 1 < template.Length && template[i + 1] == '{')
            {
                sb.Append('{');
                i++;
                continue;
            }

            if (c == '}' && i + 1 < template.Length && template[i + 1] == '}')
            {
                sb.Append('}');
                i++;
                continue;
            }

            var end = c == '{' ? template.IndexOf('}', i + 1) : -1;
            if (end < 0)
            {
                sb.Append(c);
                continue;
            }

            var hole = template[(i + 1)..end];
            var colon = hole.IndexOf(':');
            var comma = hole.IndexOf(',');
            var nameEnd = new[] { colon, comma, hole.Length }.Where(x => x >= 0).Min();
            var name = hole[..nameEnd].TrimStart('@', '$');
            var format = colon >= 0 ? hole[(colon + 1)..] : null;

            // Values are positional in the state; fall back to a lookup by name.
            object? value = null;
            if (index < values.Count && values[index].Key != "{OriginalFormat}") value = values[index].Value;
            else
                foreach (var kv in values)
                    if (kv.Key == name)
                    {
                        value = kv.Value;
                        break;
                    }

            index++;
            sb.Append(palette.Value(value)).Append(FormatValue(value, format)).Append(palette.Reset);
            i = end;
        }
    }

    private static string FormatValue(object? value, string? format) => value switch
    {
        null => "null",
        string s => s,
        IFormattable f => f.ToString(format, CultureInfo.InvariantCulture),
        System.Collections.IEnumerable e => "[" + string.Join(", ", e.Cast<object?>().Select(x => FormatValue(x, null))) + "]",
        _ => value.ToString() ?? ""
    };

    private static void WriteException(TextWriter writer, Exception ex, Palette palette)
    {
        var text = ex.ToString();
        var firstBreak = text.IndexOf('\n');
        var head = firstBreak < 0 ? text : text[..firstBreak].TrimEnd('\r');
        writer.WriteLine(palette.Error + head + palette.Reset);
        if (firstBreak >= 0) writer.WriteLine(palette.Dim + text[(firstBreak + 1)..].TrimEnd() + palette.Reset);
    }

    private static string LevelText(LogLevel level) => level switch
    {
        LogLevel.Trace => "VRB",
        LogLevel.Debug => "DBG",
        LogLevel.Information => "INF",
        LogLevel.Warning => "WRN",
        LogLevel.Error => "ERR",
        LogLevel.Critical => "FTL",
        _ => "???"
    };

    // Microsoft.AspNetCore.Hosting.Diagnostics → Hosting.Diagnostics: the last two segments.
    private static string ShortCategory(string category)
    {
        var last = category.LastIndexOf('.');
        if (last <= 0) return category;
        var previous = category.LastIndexOf('.', last - 1);
        return previous < 0 ? category : category[(previous + 1)..];
    }

    internal sealed class Palette
    {
        private static readonly Palette Plain = new(false, "", "", "", "", "", "", "", "", "", "");

        private static readonly Palette DarkTheme = new(true, "\u001b[90m", "\u001b[37m", "\u001b[97m", "\u001b[33;1m",
            "\u001b[31;1m", "\u001b[97;41m", "\u001b[36m", "\u001b[35m", "\u001b[34m", "\u001b[91m");

        private static readonly Palette LightTheme = new(true, "\u001b[90m", "\u001b[90m", "\u001b[30m", "\u001b[33m",
            "\u001b[31m", "\u001b[97;41m", "\u001b[34m", "\u001b[35m", "\u001b[36m", "\u001b[31m");

        private readonly string _debug, _info, _warn, _error, _fatal, _string, _number, _other;

        private Palette(bool colour, string dim, string debug, string info, string warn, string error, string fatal,
            string str, string number, string other, string exception)
        {
            Dim = dim;
            Reset = colour ? MetriqueeConsoleFormatter.Reset : "";
            Error = exception;
            _debug = debug;
            _info = info;
            _warn = warn;
            _error = error;
            _fatal = fatal;
            _string = str;
            _number = number;
            _other = other;
        }

        public string Dim { get; }
        public string Reset { get; }
        public string Error { get; }

        public static Palette For(ConsoleTheme theme)
        {
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"))) return Plain;
            return theme switch
            {
                ConsoleTheme.Dark => DarkTheme,
                ConsoleTheme.Light => LightTheme,
                _ => Plain
            };
        }

        public string Level(LogLevel level) => level switch
        {
            LogLevel.Trace or LogLevel.Debug => _debug,
            LogLevel.Information => _info,
            LogLevel.Warning => _warn,
            LogLevel.Error => _error,
            LogLevel.Critical => _fatal,
            _ => ""
        };

        public string Value(object? value) => value switch
        {
            string => _string,
            byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal => _number,
            _ => _other
        };
    }
}
