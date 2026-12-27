using System.Collections.Concurrent;
using System.Security.Claims;
using System.Threading.RateLimiting;

namespace FinanceControl.Bff.Auth;

/// <summary>
/// P6-7 with the QA Release finding A1: two fixed-window buckets per authenticated account (JWT "sub"), never by
/// IP or forwarding header. The attempts bucket is wide and is consumed by every well-formed request, including
/// requests to a missing target (which create nothing); the creations bucket is narrow and is consumed only when
/// the request is about to be handed to the debt-service. Both are configurable and each announces its own
/// declared window in Retry-After.
/// </summary>
public sealed class FriendRequestsLimiter
{
    private readonly ConcurrentDictionary<string, Buckets> _buckets = new(StringComparer.Ordinal);

    public FriendRequestsLimiter(
        int attemptsPermitLimit,
        int attemptsWindowSeconds,
        int permitLimit,
        int windowSeconds)
    {
        AttemptsPermitLimit = attemptsPermitLimit;
        AttemptsWindowSeconds = attemptsWindowSeconds;
        PermitLimit = permitLimit;
        WindowSeconds = windowSeconds;
    }

    public int AttemptsPermitLimit { get; }
    public int AttemptsWindowSeconds { get; }
    public int PermitLimit { get; }
    public int WindowSeconds { get; }

    /// <summary>Key of both buckets: the authenticated account, or a dedicated per-address bucket for a request
    /// that somehow arrives without authentication (it is refused with 401 before the handler runs).</summary>
    public static string PartitionKey(HttpContext context)
    {
        var account = context.User.FindFirstValue("sub");
        return account is null
            ? $"ip:{ClientIp.PartitionKey(context.Connection.RemoteIpAddress)}"
            : $"account:{account}";
    }

    /// <summary>Consumes one unit of the attempts bucket; null when the account spent its attempt allowance.</summary>
    public RateLimitLease? TryAcquireAttempt(string partitionKey) =>
        Acquire(BucketsFor(partitionKey).Attempts);

    /// <summary>Consumes one unit of the creations bucket; null when the account spent its creation allowance.</summary>
    public RateLimitLease? TryAcquireCreation(string partitionKey) =>
        Acquire(BucketsFor(partitionKey).Creations);

    private static RateLimitLease? Acquire(FixedWindowRateLimiter limiter)
    {
        var lease = limiter.AttemptAcquire(1);
        if (lease.IsAcquired) return lease;
        lease.Dispose();
        return null;
    }

    private Buckets BucketsFor(string partitionKey) =>
        _buckets.GetOrAdd(partitionKey, _ => new Buckets(
            new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
            {
                PermitLimit = AttemptsPermitLimit,
                Window = TimeSpan.FromSeconds(AttemptsWindowSeconds),
                QueueLimit = 0,
                AutoReplenishment = true
            }),
            new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
            {
                PermitLimit = PermitLimit,
                Window = TimeSpan.FromSeconds(WindowSeconds),
                QueueLimit = 0,
                AutoReplenishment = true
            })));

    private sealed record Buckets(FixedWindowRateLimiter Attempts, FixedWindowRateLimiter Creations);
}
