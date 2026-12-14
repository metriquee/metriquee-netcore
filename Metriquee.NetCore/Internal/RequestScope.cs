using Metriquee.NetCore.Abstractions;
using Microsoft.AspNetCore.Http;

namespace Metriquee.NetCore.Internal;

/// <summary>
///     What <see cref="IMetriquee" /> set on one request (user, tags) and whether an exception of it was sent.
///     Lives in <c>HttpContext.Items</c>, so it ends with the request and needs no middleware of its own.
/// </summary>
internal sealed class RequestScope
{
    private const string ItemKey = "Metriquee.RequestScope";

    private readonly Lock _lock = new();
    private readonly Dictionary<string, string> _tags = new(StringComparer.Ordinal);
    private MetriqueeUser? _user;

    /// <summary>An exception of this request was sent (captured or unhandled): its HTTP event is always sent.</summary>
    public bool ExceptionSent { get; set; }

    public static RequestScope Of(HttpContext http)
    {
        if (http.Items[ItemKey] is RequestScope scope) return scope;
        scope = new RequestScope();
        http.Items[ItemKey] = scope;
        return scope;
    }

    public static RequestScope? Find(HttpContext? http) => http?.Items[ItemKey] as RequestScope;

    public void SetUser(MetriqueeUser? user)
    {
        lock (_lock) _user = user;
    }

    public void SetTag(string key, string? value)
    {
        lock (_lock)
        {
            if (value is null) _tags.Remove(key);
            else _tags[key] = value;
        }
    }

    public MetriqueeUser? User
    {
        get
        {
            lock (_lock) return _user;
        }
    }

    /// <summary>The request's tags with <paramref name="extra" /> on top (extra wins), within the limits.</summary>
    public IReadOnlyDictionary<string, string>? TagsWith(IReadOnlyDictionary<string, string>? extra)
    {
        lock (_lock) return EventTags.Merge(_tags, extra);
    }
}

/// <summary>The limits every event's tags and user are sent within.</summary>
internal static class EventTags
{
    public const int MaxTags = 50;
    public const int MaxKeyLength = 64;
    public const int MaxValueLength = 200;
    public const int MaxUserFieldLength = 200;

    public static IReadOnlyDictionary<string, string>? Merge(IReadOnlyDictionary<string, string>? first,
        IReadOnlyDictionary<string, string>? second)
    {
        if (first is not { Count: > 0 } && second is not { Count: > 0 }) return null;
        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var source in new[] { first, second })
            if (source is not null)
                foreach (var (key, value) in source)
                    merged[key] = value;
        return Limit(merged);
    }

    /// <summary>Drops blank keys and keys over the length limit, cuts long values, keeps the first 50.</summary>
    public static IReadOnlyDictionary<string, string>? Limit(IEnumerable<KeyValuePair<string, string>>? tags)
    {
        if (tags is null) return null;
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in tags)
        {
            if (result.Count == MaxTags) break;
            var k = key?.Trim();
            if (string.IsNullOrEmpty(k) || k.Length > MaxKeyLength || value is null) continue;
            result[k] = Cut(value, MaxValueLength)!;
        }

        return result.Count > 0 ? result : null;
    }

    public static MetriqueeUser? Limit(MetriqueeUser? user)
    {
        if (user is null) return null;
        var limited = new MetriqueeUser(Cut(Blank(user.Id), MaxUserFieldLength), Cut(Blank(user.Email), MaxUserFieldLength),
            Cut(Blank(user.Name), MaxUserFieldLength));
        return limited is { Id: null, Email: null, Name: null } ? null : limited;
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? Cut(string? value, int max) => value is { Length: > 0 } && value.Length > max ? value[..max] : value;
}
