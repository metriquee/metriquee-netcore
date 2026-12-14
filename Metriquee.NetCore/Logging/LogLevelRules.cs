using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Metriquee.NetCore.Logging;

/// <summary>
///     Which log entries are sent to the platform: a category prefix → minimum level list. The longest
///     matching prefix wins; the empty prefix is the default. Matching is on whole name segments
///     (<c>Microsoft</c> matches <c>Microsoft.AspNetCore</c> but not <c>MicrosoftX</c>).
/// </summary>
internal sealed class LogLevelRules
{
    private readonly (string Prefix, LogLevel Level)[] _rules;
    private readonly ConcurrentDictionary<string, LogLevel> _byCategory = new(StringComparer.Ordinal);

    public LogLevelRules(IEnumerable<(string Prefix, LogLevel Level)> rules)
    {
        _rules = rules
            .Select(r => (Prefix: (r.Prefix ?? "").Trim().TrimEnd('*').TrimEnd('.'), r.Level))
            .GroupBy(r => r.Prefix, StringComparer.Ordinal)
            .Select(g => g.Last())
            .OrderByDescending(r => r.Prefix.Length)
            .ToArray();
    }

    /// <summary>Information by default; Warning for <c>Microsoft.*</c> and <c>System.*</c>.</summary>
    public static LogLevelRules Default { get; } = new([
        ("", LogLevel.Information),
        ("Microsoft", LogLevel.Warning),
        ("System", LogLevel.Warning)
    ]);

    public IReadOnlyList<(string Prefix, LogLevel Level)> Rules => _rules;

    public bool Allows(string category, LogLevel level) =>
        level != LogLevel.None && level >= MinimumFor(category);

    public LogLevel MinimumFor(string category) => _byCategory.GetOrAdd(category, Resolve);

    private LogLevel Resolve(string category)
    {
        foreach (var (prefix, level) in _rules)
            if (prefix.Length == 0
                || (category.StartsWith(prefix, StringComparison.Ordinal)
                    && (category.Length == prefix.Length || category[prefix.Length] == '.')))
                return level;

        return LogLevel.Information;
    }

    /// <summary>Parses a level name as the platform sends it (e.g. <c>Warning</c>); null when unknown.</summary>
    public static LogLevel? ParseLevel(string? value) =>
        Enum.TryParse<LogLevel>(value, true, out var level) && Enum.IsDefined(level) ? level : null;
}
