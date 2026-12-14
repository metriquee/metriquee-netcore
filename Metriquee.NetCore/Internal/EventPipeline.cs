using Metriquee.NetCore.Abstractions;
using Metriquee.NetCore.Models;
using Metriquee.NetCore.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Metriquee.NetCore.Internal;

/// <summary>
///     The last step of HTTP and exception events before the sink: runs <see cref="MetriqueeOptions.BeforeSend" />,
///     which may change or drop the event. A callback that throws is logged and the event is sent as it was.
/// </summary>
internal sealed class EventPipeline(IIngestSink sink, IOptions<MetriqueeOptions> options, ILoggerFactory loggerFactory)
{
    // A Metriquee.* category: the SDK's own logs are never sent to the platform.
    private readonly ILogger _logger = loggerFactory.CreateLogger("Metriquee.BeforeSend");

    public ValueTask SendHttpAsync(HttpEvent evt) =>
        Filter(evt) is { } kept ? sink.TrackHttpAsync(kept) : ValueTask.CompletedTask;

    public ValueTask SendExceptionAsync(ExceptionEvent evt) =>
        Filter(evt) is { } kept ? sink.TrackExceptionAsync(kept) : ValueTask.CompletedTask;

    private HttpEvent? Filter(HttpEvent evt)
    {
        var callback = options.Value.BeforeSend;
        if (callback is null) return evt;

        var view = new MetriqueeEvent(MetriqueeEventKind.Http, evt.Timestamp, evt.TraceId)
        {
            Path = evt.Path,
            Route = evt.Route,
            Method = evt.Method,
            StatusCode = evt.StatusCode,
            DurationMs = evt.DurationMs,
            Headers = new Dictionary<string, string?[]>(evt.Headers, StringComparer.OrdinalIgnoreCase),
            RequestBody = evt.RequestBody,
            ResponseBody = evt.ResponseBody,
            User = evt.User
        };
        CopyTags(evt.Tags, view);
        if (!Run(callback, view, evt)) return null;

        return evt with
        {
            Path = view.Path ?? evt.Path,
            Route = view.Route,
            Headers = view.Headers is null
                ? new Dictionary<string, string?[]>()
                : new Dictionary<string, string?[]>(view.Headers, StringComparer.OrdinalIgnoreCase),
            // A body the callback removed is not sent; its status says why it is missing.
            RequestBody = view.RequestBody,
            ResponseBody = view.ResponseBody,
            RequestBodyStatus = view.RequestBody is null && evt.RequestBody is not null ? null : evt.RequestBodyStatus,
            ResponseBodyStatus = view.ResponseBody is null && evt.ResponseBody is not null ? null : evt.ResponseBodyStatus,
            User = EventTags.Limit(view.User),
            Tags = EventTags.Limit(view.Tags)
        };
    }

    private ExceptionEvent? Filter(ExceptionEvent evt)
    {
        var callback = options.Value.BeforeSend;
        if (callback is null) return evt;

        var view = new MetriqueeEvent(MetriqueeEventKind.Exception, evt.Timestamp, evt.TraceId)
        {
            Path = evt.Path,
            Route = evt.Route,
            Method = evt.Method,
            ExceptionType = evt.Type,
            ExceptionMessage = evt.Message,
            StackTrace = evt.StackTrace,
            User = evt.User
        };
        CopyTags(evt.Tags, view);
        if (!Run(callback, view, evt)) return null;

        return evt with
        {
            Path = view.Path,
            Route = view.Route,
            Message = view.ExceptionMessage ?? string.Empty,
            StackTrace = view.StackTrace ?? string.Empty,
            User = EventTags.Limit(view.User),
            Tags = EventTags.Limit(view.Tags)
        };
    }

    private static void CopyTags(IReadOnlyDictionary<string, string>? tags, MetriqueeEvent view)
    {
        if (tags is null) return;
        foreach (var (key, value) in tags) view.Tags[key] = value;
    }

    private bool Run(Func<MetriqueeEvent, bool> callback, MetriqueeEvent view, object original)
    {
        try
        {
            return callback(view);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "BeforeSend threw for a {Kind} event; it is sent unchanged", view.Kind);
            // The caller then uses the view; make it say what the event said.
            RestoreFrom(original, view);
            return true;
        }
    }

    private static void RestoreFrom(object original, MetriqueeEvent view)
    {
        view.Tags.Clear();
        switch (original)
        {
            case HttpEvent h:
                view.Path = h.Path;
                view.Route = h.Route;
                view.Headers = new Dictionary<string, string?[]>(h.Headers, StringComparer.OrdinalIgnoreCase);
                view.RequestBody = h.RequestBody;
                view.ResponseBody = h.ResponseBody;
                view.User = h.User;
                CopyTags(h.Tags, view);
                break;
            case ExceptionEvent e:
                view.Path = e.Path;
                view.Route = e.Route;
                view.ExceptionMessage = e.Message;
                view.StackTrace = e.StackTrace;
                view.User = e.User;
                CopyTags(e.Tags, view);
                break;
        }
    }
}
