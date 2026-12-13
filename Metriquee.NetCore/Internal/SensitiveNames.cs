using System.Text;

namespace Metriquee.NetCore.Internal;

/// <summary>
///     Decides whether a field, header or query parameter name is sensitive, given the configured list
///     (<see cref="Options.HttpOptions.MaskedFields" />). Matching ignores case and separators
///     (<c>access_token</c>, <c>accessToken</c> and <c>Access-Token</c> are the same) and is partial: a name
///     that contains an entry matches (<c>user_password</c>, <c>X-Auth-Token</c>). Entries of three
///     letters or fewer (<c>pin</c>, <c>pwd</c>, <c>otp</c>, …) must be a whole word of the name instead, so
///     <c>userPin</c> matches but <c>shipping</c> does not.
/// </summary>
internal static class SensitiveNames
{
    private const int ShortEntryLength = 3;

    public static bool IsSensitive(string? name, IReadOnlyCollection<string> entries)
    {
        if (string.IsNullOrEmpty(name) || entries.Count == 0) return false;

        var words = Words(name);
        var compact = string.Concat(words);
        foreach (var entry in entries)
        {
            var key = string.Concat(Words(entry));
            if (key.Length == 0) continue;

            if (key.Length <= ShortEntryLength
                    ? compact == key || words.Contains(key)
                    : compact.Contains(key, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    /// <summary>
    ///     Masks the values of sensitive parameters in a URL's query string (e.g. a <c>Referer</c> header).
    ///     Everything else is kept as it is.
    /// </summary>
    public static string MaskQuery(string url, IReadOnlyCollection<string> entries)
    {
        var q = url.IndexOf('?');
        if (q < 0 || q == url.Length - 1) return url;

        var hash = url.IndexOf('#', q);
        var query = hash < 0 ? url[(q + 1)..] : url[(q + 1)..hash];
        var masked = MaskPairs(query, entries);
        return url[..(q + 1)] + masked + (hash < 0 ? "" : url[hash..]);
    }

    /// <summary>Masks the values of sensitive keys in <c>key=value&amp;key2=value2</c> text.</summary>
    public static string MaskPairs(string text, IReadOnlyCollection<string> entries)
    {
        var pairs = text.Split('&');
        for (var i = 0; i < pairs.Length; i++)
        {
            var eq = pairs[i].IndexOf('=');
            var rawKey = eq >= 0 ? pairs[i][..eq] : pairs[i];
            if (IsSensitive(Decode(rawKey), entries))
                pairs[i] = rawKey + "=" + BodyCapture.MaskedValue;
        }

        return string.Join('&', pairs);
    }

    private static string Decode(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value.Replace('+', ' '));
        }
        catch (UriFormatException)
        {
            return value;
        }
    }

    // Lowercase words of a name: split on anything that is not a letter or digit, and on camelCase.
    private static List<string> Words(string name)
    {
        var words = new List<string>();
        var current = new StringBuilder();
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (!char.IsLetterOrDigit(c))
            {
                Flush();
                continue;
            }

            if (char.IsUpper(c) && current.Length > 0 && (char.IsLower(name[i - 1]) ||
                                                          (i + 1 < name.Length && char.IsLower(name[i + 1]))))
                Flush();
            current.Append(char.ToLowerInvariant(c));
        }

        Flush();
        return words;

        void Flush()
        {
            if (current.Length == 0) return;
            words.Add(current.ToString());
            current.Clear();
        }
    }
}
