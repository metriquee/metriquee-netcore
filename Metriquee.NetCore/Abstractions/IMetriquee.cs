namespace Metriquee.NetCore.Abstractions;

/// <summary>
///     Manual capture and per-request context, injected from DI (<c>AddMetriquee</c> registers it). Calls never
///     throw and never block: events are queued like the automatic ones.
/// </summary>
public interface IMetriquee
{
    /// <summary>
    ///     Sends a handled exception. Inside a request it carries the request's path, route, method, trace id and
    ///     the user and tags set with <see cref="SetUser" /> and <see cref="SetTag" />; <paramref name="tags" />
    ///     are added on top (and win on the same key). The request it happened in is always sent, whatever the
    ///     HTTP sample rate. An exception captured here and then rethrown is not sent a second time. Does nothing
    ///     when exception capture is off (<c>Exceptions.IsEnabled</c>).
    /// </summary>
    void CaptureException(Exception exception, IReadOnlyDictionary<string, string>? tags = null);

    /// <summary>
    ///     The user of the current request, sent with its HTTP event and its exceptions. <c>null</c> clears it.
    ///     Outside a request it does nothing.
    /// </summary>
    void SetUser(MetriqueeUser? user);

    /// <summary>
    ///     A tag on the current request, sent with its HTTP event and its exceptions; <c>null</c> removes it.
    ///     Outside a request it does nothing. Keys are at most 64 characters, values 200; at most 50 tags per
    ///     event (longer values are cut, further tags are dropped).
    /// </summary>
    void SetTag(string key, string? value);
}

/// <summary>Who made a request. Every field is optional; send what identifies the user in your app.</summary>
public sealed record MetriqueeUser(string? Id, string? Email = null, string? Name = null);
