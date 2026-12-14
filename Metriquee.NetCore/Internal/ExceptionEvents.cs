using System.Diagnostics;
using Metriquee.NetCore.Models;
using Metriquee.NetCore.Options;
using Microsoft.AspNetCore.Http;

namespace Metriquee.NetCore.Internal;

/// <summary>Builds the <see cref="ExceptionEvent" /> for an unhandled or a captured exception.</summary>
internal static class ExceptionEvents
{
    // Set on an exception once it was sent, so a captured-then-rethrown exception is not sent twice.
    private const string SentMarker = "Metriquee.Sent";

    public static bool WasSent(Exception ex) => ex.Data.Contains(SentMarker);

    public static void MarkSent(Exception ex)
    {
        try
        {
            ex.Data[SentMarker] = true;
        }
        catch
        {
            // A few exception types have a read-only Data; such an exception may then be sent twice.
        }
    }

    public static ExceptionEvent Create(Exception ex, HttpContext? http, ExceptionOptions exOpt, bool handled,
        IReadOnlyDictionary<string, string>? extraTags = null)
    {
        var scope = RequestScope.Find(http);
        return new ExceptionEvent
        {
            Timestamp = DateTimeOffset.UtcNow,
            Type = ex.GetType().FullName ?? ex.GetType().Name,
            Message = ex.Message,
            StackTrace = exOpt.IncludeStackTrace
                ? TruncateStackTrace(ex.StackTrace ?? string.Empty, exOpt.MaxStackTraceLines)
                : string.Empty,
            InnerException = ex.InnerException is null ? null : ToInner(ex.InnerException, exOpt),
            TraceId = Activity.Current?.TraceId.ToString() ?? http?.TraceIdentifier ?? string.Empty,
            Path = http is null ? null : http.Request.Path.HasValue ? http.Request.Path.Value : null,
            Route = http is null ? null : RouteTemplate.Of(http),
            Method = http?.Request.Method,
            User = EventTags.Limit(scope?.User),
            Tags = scope is null ? EventTags.Limit(extraTags) : scope.TagsWith(extraTags),
            Handled = handled
        };
    }

    private static InnerExceptionInfo ToInner(Exception ex, ExceptionOptions exOpt)
    {
        return new InnerExceptionInfo
        {
            Type = ex.GetType().FullName ?? ex.GetType().Name,
            Message = ex.Message,
            StackTrace = exOpt.IncludeStackTrace
                ? TruncateStackTrace(ex.StackTrace ?? string.Empty, exOpt.MaxStackTraceLines)
                : null,
            InnerException = ex.InnerException is null ? null : ToInner(ex.InnerException, exOpt)
        };
    }

    private static string TruncateStackTrace(string stackTrace, int maxLines)
    {
        if (maxLines <= 0 || string.IsNullOrEmpty(stackTrace)) return stackTrace;

        var lines = stackTrace.ReplaceLineEndings("\n").Split('\n');
        if (lines.Length <= maxLines) return stackTrace;

        return string.Join('\n', lines.Take(maxLines)) + $"\n... truncated ({lines.Length - maxLines} more lines)";
    }
}
