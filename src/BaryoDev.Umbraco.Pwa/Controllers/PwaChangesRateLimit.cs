using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;

namespace BaryoDev.Umbraco.Pwa.Controllers;

/// <summary>
/// Bounds how often one caller can ask what content changed.
/// </summary>
/// <remarks>
/// Unlike the report endpoint this one says so when it declines: 429 with <c>Retry-After</c>. The
/// answer is public data, so telling a caller where the limit is leaks nothing, and a well behaved
/// client should be told to back off.
/// </remarks>
internal sealed class PwaChangesRateLimitFilter : IAsyncActionFilter, IDisposable
{
    private readonly PwaCallerRateLimiter _limiter;

    private readonly IOptionsMonitor<PwaOptions> _options;

    public PwaChangesRateLimitFilter(IOptionsMonitor<PwaOptions> options)
    {
        _options = options;
        _limiter = new PwaCallerRateLimiter(() => options.CurrentValue.ServiceWorker.ContentSync.MaxRequestsPerMinute);
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        // Off means the controller answers 404, and that must not cost a permit.
        if (!_options.CurrentValue.ServiceWorker.ContentSync.Enabled || _limiter.IsOff)
        {
            await next();
            return;
        }

        using var lease = await _limiter.AcquireAsync(context.HttpContext, context.HttpContext.RequestAborted);

        if (!lease.IsAcquired)
        {
            // The fixed window limiter reports when it replenishes. A full minute is the fallback.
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
