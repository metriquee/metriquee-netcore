using Metriquee.NetCore.Abstractions;
using Metriquee.NetCore.Internal;
using Metriquee.NetCore.Options;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Metriquee.NetCore.Services;

/// <summary>The <see cref="IMetriquee" /> registered by <c>AddMetriquee</c>.</summary>
internal sealed class MetriqueeService(
    IHttpContextAccessor httpContextAccessor,
    EventPipeline pipeline,
    IOptions<MetriqueeOptions> options) : IMetriquee
{
    public void CaptureException(Exception exception, IReadOnlyDictionary<string, string>? tags = null)
    {
        if (exception is null || !options.Value.Exceptions.IsEnabled || ExceptionEvents.WasSent(exception)) return;

        var http = httpContextAccessor.HttpContext;
        ExceptionEvents.MarkSent(exception);
        if (http is not null) RequestScope.Of(http).ExceptionSent = true;

        var send = pipeline.SendExceptionAsync(
            ExceptionEvents.Create(exception, http, options.Value.Exceptions, handled: true, tags));
        // The sender only queues the event; observe it anyway if a custom sink completes later.
        if (!send.IsCompletedSuccessfully) _ = send.AsTask();
    }

    public void SetUser(MetriqueeUser? user)
    {
        if (httpContextAccessor.HttpContext is { } http) RequestScope.Of(http).SetUser(user);
    }

    public void SetTag(string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        if (httpContextAccessor.HttpContext is { } http) RequestScope.Of(http).SetTag(key.Trim(), value);
    }
}
