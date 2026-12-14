using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Metriquee.NetCore.Internal;

/// <summary>
///     The route template that handled a request ("/orders/{id}"), sent with the raw path so the platform
///     groups endpoints by route instead of by every distinct URL. Null when no routed endpoint ran
///     (static files, a 404, middleware that answered itself); the platform then normalizes the path.
/// </summary>
internal static partial class RouteTemplate
{
    public static string? Of(HttpContext context)
    {
        // After UseExceptionHandler re-executes, the endpoint is the error page's; the original is on this feature.
        var endpoint = context.Features.Get<IExceptionHandlerPathFeature>()?.Endpoint ?? context.GetEndpoint();
        return Normalize((endpoint as RouteEndpoint)?.RoutePattern.RawText);
    }

    /// <summary>
    ///     "api/orders/{id:int}" → "/api/orders/{id}": a leading slash, no constraints, defaults or optional marks,
    ///     and no trailing slash, so <c>MapGroup("/api/orders").MapGet("/")</c> is "/api/orders" like its path.
    /// </summary>
    public static string? Normalize(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return null;
        var template = Parameter().Replace(rawText.Trim(), "{$1$2}").TrimEnd('/');
        return template.StartsWith('/') ? template : "/" + template;
    }

    [GeneratedRegex(@"\{(\*{0,2})([^}:=?]+)[^}]*\}")]
    private static partial Regex Parameter();
}
