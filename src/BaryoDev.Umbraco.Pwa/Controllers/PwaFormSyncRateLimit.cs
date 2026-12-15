using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;

namespace BaryoDev.Umbraco.Pwa.Controllers;

/// <summary>
/// Bounds how often one caller can use the forms sync endpoints. Both endpoints share one budget.
/// </summary>
internal sealed class PwaFormSyncRateLimitFilter : IAsyncActionFilter, IDisposable
{
    private readonly PwaCallerRateLimiter _limiter;
    private readonly IOptionsMonitor<PwaOptions> _options;

    public PwaFormSyncRateLimitFilter(IOptionsMonitor<PwaOptions> options)
    {
        _options = options;
        _limiter = new PwaCallerRateLimiter(() => options.CurrentValue.FormSync.MaxRequestsPerMinute);
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        // Off means the controller answers 404, and that must not cost a permit.
        if (!_options.CurrentValue.FormSync.Enabled || _limiter.IsOff)
        {
            await next();
            return;
        }

        using var lease = await _limiter.AcquireAsync(context.HttpContext, context.HttpContext.RequestAborted);

        if (!lease.IsAcquired)
        {
            if (!lease.TryGetMetadata(System.Threading.RateLimiting.MetadataName.RetryAfter, out TimeSpan retry))
            {
                retry = TimeSpan.FromMinutes(1);
            }

            var seconds = Math.Max(1, (int)Math.Ceiling(retry.TotalSeconds));
            context.HttpContext.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            context.Result = new StatusCodeResult(StatusCodes.Status429TooManyRequests);
            return;
        }

        await next();
    }

    public void Dispose() => _limiter.Dispose();
}
