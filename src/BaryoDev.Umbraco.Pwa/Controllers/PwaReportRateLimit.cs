using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BaryoDev.Umbraco.Pwa.Controllers;

/// <summary>
/// Bounds how many install reports one caller can have stored.
/// </summary>
/// <remarks>
/// The report endpoint has to be anonymous, and it inserts a row for each novel
/// <c>deviceId</c>, which the client generates. A loop with fresh ids inserts rows without limit.
///
/// An action filter rather than the rate limiting middleware, because this package is a composer
/// and adding middleware means reaching into the host's pipeline for one endpoint. The limiter
/// itself is <c>System.Threading.RateLimiting</c> rather than a dictionary of counters: a
/// hand-rolled one keyed by address is itself an unbounded allocation, which is the bug being
/// fixed rather than a fix for it. See <see cref="PwaCallerRateLimiter"/>.
/// </remarks>
internal sealed class PwaReportRateLimitFilter : IAsyncActionFilter, IDisposable
{
    private readonly PwaCallerRateLimiter _limiter;
    private readonly IOptionsMonitor<PwaOptions> _options;
    private readonly ILogger<PwaReportRateLimitFilter> _logger;

    // Ticks of the last warning, so a flood logs once per window instead of once per request.
    private long _lastWarnedAt = long.MinValue;

    private static readonly long WindowTicks = (long)(TimeSpan.FromMinutes(1).TotalSeconds * System.Diagnostics.Stopwatch.Frequency);

    public PwaReportRateLimitFilter(IOptionsMonitor<PwaOptions> options, ILogger<PwaReportRateLimitFilter> logger)
    {
        _options = options;
        _logger = logger;
        _limiter = new PwaCallerRateLimiter(() => options.CurrentValue.MaxReportsPerMinute);
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        if (_limiter.IsOff)
        {
            await next();
            return;
        }

        using var lease = await _limiter.AcquireAsync(context.HttpContext, context.HttpContext.RequestAborted);

        if (!lease.IsAcquired)
        {
            // 202, not 429. The endpoint has one answer for everything on purpose: a
            // distinguishable response would let an anonymous caller learn something, and here it
            // would also tell them exactly where the limit is and when it resets. Dropping the
            // report is correct. Saying so is not.
            context.Result = new AcceptedResult();
            WarnOncePerWindow();
            return;
        }

        await next();
    }

    // Operators see the drop here, not the caller. Nothing identifying goes in the message: the
    // address partitions the limiter and is never logged.
    private void WarnOncePerWindow()
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var last = Interlocked.Read(ref _lastWarnedAt);

        if (last != long.MinValue && now - last < WindowTicks) return;
        if (Interlocked.CompareExchange(ref _lastWarnedAt, now, last) != last) return;

        _logger.LogWarning(
            "PWA install reports are being dropped by the per-address limit of {Limit} a minute. "
            + "Behind a reverse proxy or CDN without forwarded headers every visitor shares one address, "
            + "so ordinary traffic can hit it. Configure forwarded headers or raise MaxReportsPerMinute.",
            _options.CurrentValue.MaxReportsPerMinute);
    }

    public void Dispose() => _limiter.Dispose();
}
