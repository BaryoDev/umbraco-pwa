using System.Net;
using System.Net.Sockets;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;

namespace BaryoDev.Umbraco.Pwa.Controllers;

/// <summary>
/// A fixed one minute window per caller, shared by the anonymous endpoints so they partition
/// callers the same way.
/// </summary>
/// <remarks>
/// <c>System.Threading.RateLimiting</c> rather than a dictionary of counters: a hand-rolled one
/// keyed by address is itself an unbounded allocation. The address partitions the limiter and is
/// never stored, logged or returned.
/// </remarks>
internal sealed class PwaCallerRateLimiter : IDisposable
{
    private readonly PartitionedRateLimiter<HttpContext> _limiter;
    private readonly Func<int> _permitsPerMinute;

    public PwaCallerRateLimiter(Func<int> permitsPerMinute)
    {
        _permitsPerMinute = permitsPerMinute;

        _limiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        {
            var permits = permitsPerMinute();

            if (permits <= 0)
            {
                return RateLimitPartition.GetNoLimiter("off");
            }

            // A caller with no remote address, which happens in some hosting shapes, shares one
            // partition rather than escaping the limit.
            var key = PartitionKey(context.Connection.RemoteIpAddress);

            return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permits,
                Window = TimeSpan.FromMinutes(1),

                // No queue. Holding a request open to admit it later buys nothing and costs a
                // connection.
                QueueLimit = 0,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                AutoReplenishment = true,
            });
        });
    }

    /// <summary>True when the configured limit is zero or less, which turns limiting off.</summary>
    public bool IsOff => _permitsPerMinute() <= 0;

    public ValueTask<RateLimitLease> AcquireAsync(HttpContext context, CancellationToken cancellationToken) =>
        _limiter.AcquireAsync(context, 1, cancellationToken);

    /// <summary>
    /// The limiter partition for a caller. IPv4 is the full address. IPv6 is the /64 prefix,
    /// because one subscriber is usually handed a whole /64 and can pick any address in it, so a
    /// per-address budget would give them 2^64 budgets. An IPv4-mapped IPv6 address is the same
    /// client as its IPv4 form and shares that budget.
    /// </summary>
    internal static string PartitionKey(IPAddress? address)
    {
        if (address is null) return "unknown";

        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();

        if (address.AddressFamily != AddressFamily.InterNetworkV6) return address.ToString();

        Span<byte> bytes = stackalloc byte[16];
        if (!address.TryWriteBytes(bytes, out _)) return address.ToString();

        return "v6/64:" + Convert.ToHexString(bytes[..8]);
    }

    public void Dispose() => _limiter.Dispose();
}
