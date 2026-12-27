using System.Collections.Concurrent;
using Microsoft.Extensions.Options;

namespace FinanceControl.Bff.Auth;

/// <summary>
/// In-memory, per-account failure counter, keyed by the normalized e-mail so existing and missing accounts take
/// exactly the same path. It never refuses a sign-in: once the free attempts are spent it asks the caller to wait
/// before answering, and the wait grows with the failures up to a cap. Records expire, so an owner who stops
/// guessing returns to zero without anyone unlocking anything, and the store has a fixed ceiling with the oldest
/// entry evicted first, so a flood of distinct addresses cannot grow memory without bound.
/// </summary>
public sealed class LoginThrottle(IOptions<LoginThrottleOptions> options, TimeProvider timeProvider)
{
    private readonly LoginThrottleOptions _options = options.Value;
    private readonly ConcurrentDictionary<string, Attempt> _attempts = new(StringComparer.Ordinal);
    private readonly object _pruneGate = new();

    public static string KeyFor(string email) => email.Trim().ToLowerInvariant();

    /// <summary>Number of tracked accounts; bounded by <see cref="LoginThrottleOptions.MaxEntries"/>.</summary>
    public int TrackedAccounts => _attempts.Count;

    /// <summary>Seconds this account must wait before its next answer; 0 within the free allowance.</summary>
    public int DelayFor(string email)
    {
        var now = timeProvider.GetUtcNow();
        return _attempts.TryGetValue(KeyFor(email), out var attempt) ? DelayFor(attempt, now) : 0;
    }

    public Task RegisterFailureAsync(string email, CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow();
        var window = TimeSpan.FromMinutes(_options.WindowMinutes);
        _attempts.AddOrUpdate(KeyFor(email),
            _ => new Attempt(1, now),
            (_, current) => now - current.LastFailure >= window
                ? new Attempt(1, now)
                : new Attempt(current.Failures + 1, now));
        Prune();
        return Task.CompletedTask;
    }

    public Task ResetAsync(string email, CancellationToken cancellationToken = default)
    {
        _attempts.TryRemove(KeyFor(email), out _);
        return Task.CompletedTask;
    }

    /// <summary>Drops expired records first, then the oldest ones, until the store is under the ceiling.</summary>
    private void Prune()
    {
        if (_attempts.Count <= _options.MaxEntries) return;

        lock (_pruneGate)
        {
            if (_attempts.Count <= _options.MaxEntries) return;
            var window = TimeSpan.FromMinutes(_options.WindowMinutes);
            var now = timeProvider.GetUtcNow();
            foreach (var entry in _attempts)
            {
                if (now - entry.Value.LastFailure >= window) _attempts.TryRemove(entry.Key, out _);
            }

            while (_attempts.Count > _options.MaxEntries)
            {
                string? oldest = null;
                var oldestAt = DateTimeOffset.MaxValue;
                foreach (var entry in _attempts)
                {
                    if (entry.Value.LastFailure < oldestAt)
                    {
                        oldestAt = entry.Value.LastFailure;
                        oldest = entry.Key;
                    }
                }
                if (oldest is null) break;
                _attempts.TryRemove(oldest, out _);
            }
        }
    }

    private int DelayFor(Attempt attempt, DateTimeOffset now)
    {
        if (now - attempt.LastFailure >= TimeSpan.FromMinutes(_options.WindowMinutes)) return 0;
        var over = attempt.Failures - _options.FreeAttempts;
        if (over <= 0) return 0;
        return (int)Math.Min((long)over * _options.SecondsPerFailure, _options.MaxDelaySeconds);
    }

    private readonly record struct Attempt(int Failures, DateTimeOffset LastFailure);
}
