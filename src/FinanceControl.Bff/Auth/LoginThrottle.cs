using System.Collections.Concurrent;
using Microsoft.Extensions.Options;

namespace FinanceControl.Bff.Auth;

public enum LoginThrottleDecision
{
    Serve,
    Delay
}

public readonly record struct LoginThrottleOutcome(LoginThrottleDecision Decision, int DelaySeconds)
{
    public static LoginThrottleOutcome Allow => new(LoginThrottleDecision.Serve, 0);
}

/// <summary>
/// In-memory, per-account failure counter. It never blocks an account: once the free attempts are spent it asks
/// the caller to wait a few seconds before trying again, and the wait grows with the failures and is capped. The
/// record also expires, so an owner who stops guessing returns to zero without anyone unlocking anything.
/// Process-local and rebuilt on restart by design: losing the counters weakens the delay for a moment, it does
/// not lock anybody out, which is the safer failure for an authentication path.
/// </summary>
public sealed class LoginThrottle(IOptions<LoginThrottleOptions> options, TimeProvider timeProvider)
{
    private readonly LoginThrottleOptions _options = options.Value;
    private readonly ConcurrentDictionary<string, Attempt> _attempts = new(StringComparer.Ordinal);

    public static string KeyFor(string email) => email.Trim().ToLowerInvariant();

    public Task<LoginThrottleOutcome> CheckAsync(string email, CancellationToken cancellationToken = default)
    {
        var key = KeyFor(email);
        var now = timeProvider.GetUtcNow();
        if (!_attempts.TryGetValue(key, out var attempt)) return Task.FromResult(LoginThrottleOutcome.Allow);

        if (now - attempt.LastFailure >= TimeSpan.FromMinutes(_options.WindowMinutes))
        {
            _attempts.TryRemove(key, out _);
            return Task.FromResult(LoginThrottleOutcome.Allow);
        }

        var delay = DelayFor(attempt.Failures);
        if (delay <= 0) return Task.FromResult(LoginThrottleOutcome.Allow);

        var wait = attempt.LastFailure.AddSeconds(delay) - now;
        return Task.FromResult(wait > TimeSpan.Zero
            ? new LoginThrottleOutcome(LoginThrottleDecision.Delay, (int)Math.Ceiling(wait.TotalSeconds))
            : LoginThrottleOutcome.Allow);
    }

    public Task RegisterFailureAsync(string email, CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow();
        _attempts.AddOrUpdate(KeyFor(email),
            _ => new Attempt(1, now),
            (_, current) => now - current.LastFailure >= TimeSpan.FromMinutes(_options.WindowMinutes)
                ? new Attempt(1, now)
                : new Attempt(current.Failures + 1, now));
        return Task.CompletedTask;
    }

    public Task ResetAsync(string email, CancellationToken cancellationToken = default)
    {
        _attempts.TryRemove(KeyFor(email), out _);
        return Task.CompletedTask;
    }

    private int DelayFor(int failures)
    {
        var over = failures - _options.FreeAttempts;
        if (over <= 0) return 0;
        return (int)Math.Min((long)over * _options.SecondsPerFailure, _options.MaxDelaySeconds);
    }

    private readonly record struct Attempt(int Failures, DateTimeOffset LastFailure);
}
