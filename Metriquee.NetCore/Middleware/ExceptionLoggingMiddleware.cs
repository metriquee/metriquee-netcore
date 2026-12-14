using Metriquee.NetCore.Internal;
using Metriquee.NetCore.Options;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Metriquee.NetCore.Middleware;

internal sealed class ExceptionLoggingMiddleware(
    RequestDelegate next,
    IOptions<MetriqueeOptions> options,
    EventPipeline pipeline)
{
    public async Task Invoke(HttpContext context)
    {
        var opt = options.Value;
        if (!opt.Exceptions.IsEnabled)
        {
            await next(context);
            return;
        }

        try
        {
            await next(context);
        }
        catch (Exception ex)
        {
            var exTypeName = ex.GetType().FullName ?? ex.GetType().Name;
            // Captured with IMetriquee.CaptureException and rethrown: already sent.
            if (!opt.Exceptions.ExcludedExceptions.Contains(exTypeName) && !ExceptionEvents.WasSent(ex))
            {
                ExceptionEvents.MarkSent(ex);
                RequestScope.Of(context).ExceptionSent = true;
                await pipeline.SendExceptionAsync(ExceptionEvents.Create(ex, context, opt.Exceptions, handled: false));
            }

            throw;
        }
    }
}
