using FinanceControl.Bff.Auth;
using Microsoft.Extensions.Options;

namespace FinanceControl.Bff.Tests;

public sealed class LoginThrottleTests
{
    [Fact]
    public async Task FailuresUpToTheFreeAllowance_DoNotDelay()
    {
        var clock = new ManualClock();
        var throttle = Create(clock, free: 3);
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            await throttle.RegisterFailureAsync("Someone@Example.com");
            Assert.Equal(0, throttle.DelayFor("someone@example.com"));
        }
    }

    [Fact]
    public async Task DelayGrowsPastTheFreeAllowance_AndIsCapped()
    {
        // CL9 (M: growth without cap) and CL1 — the wait rises then stops at the declared maximum.
        var clock = new ManualClock();
        var throttle = Create(clock, free: 0, secondsPerFailure: 5, maxDelay: 12);
        await throttle.RegisterFailureAsync("a@example.com");
        Assert.Equal(5, throttle.DelayFor("a@example.com"));
        await throttle.RegisterFailureAsync("a@example.com");
        Assert.Equal(10, throttle.DelayFor("a@example.com"));
        await throttle.RegisterFailureAsync("a@example.com");
        Assert.Equal(12, throttle.DelayFor("a@example.com"));

        for (var attempt = 1; attempt <= 100; attempt++) await throttle.RegisterFailureAsync("a@example.com");
        Assert.Equal(12, throttle.DelayFor("a@example.com"));
    }

    [Fact]
    public async Task FailuresExpireAfterTheWindow_SoTheOwnerRecovers()
    {
        // CL8 (M5: window never expires) — past the window the record is gone and the wait is back to zero.
        var clock = new ManualClock();
        var throttle = Create(clock, free: 0, secondsPerFailure: 60, maxDelay: 3_600, windowMinutes: 15);
        for (var attempt = 1; attempt <= 20; attempt++) await throttle.RegisterFailureAsync("a@example.com");
        Assert.True(throttle.DelayFor("a@example.com") > 0);

        clock.Advance(TimeSpan.FromMinutes(16));
        Assert.Equal(0, throttle.DelayFor("a@example.com"));
    }

    [Fact]
    public async Task SuccessResetsTheCounter()
    {
        // CL6 (M4: no reset on success).
        var clock = new ManualClock();
        var throttle = Create(clock, free: 0, secondsPerFailure: 30, maxDelay: 60);
        await throttle.RegisterFailureAsync("a@example.com");
        await throttle.ResetAsync("a@example.com");
        Assert.Equal(0, throttle.DelayFor("a@example.com"));
        Assert.Equal(0, throttle.TrackedAccounts);
    }

    [Fact]
    public async Task AccountsDoNotShareACounter_AndTheKeyIgnoresCaseAndSpace()
    {
        // CL3 (M: shared key) and the normalization the register uses (Trim + ToLowerInvariant).
        var clock = new ManualClock();
        var throttle = Create(clock, free: 0, secondsPerFailure: 30, maxDelay: 60);
        await throttle.RegisterFailureAsync("First@Example.com");
        Assert.True(throttle.DelayFor("  first@example.com ") > 0);
        Assert.Equal(0, throttle.DelayFor("second@example.com"));
    }

    [Fact]
    public async Task TheStoreIsBounded_WhenDistinctAddressesFloodIt()
    {
        // CL7 (M6: store without a ceiling) — 10 000 distinct accounts do not grow memory past the declared cap.
        var clock = new ManualClock();
        var throttle = Create(clock, free: 0, secondsPerFailure: 1, maxDelay: 5, maxEntries: 500);
        for (var attempt = 0; attempt < 10_000; attempt++)
        {
            await throttle.RegisterFailureAsync($"nobody-{attempt}@example.com");
        }

        Assert.True(throttle.TrackedAccounts <= 500, $"Tracked {throttle.TrackedAccounts} entries over a 500 ceiling.");
    }

    [Fact]
    public async Task ExpiredRecordsAreEvictedFirst_KeepingTheStoreUnderTheCeiling()
    {
        var clock = new ManualClock();
        var throttle = Create(clock, free: 0, secondsPerFailure: 1, maxDelay: 5, maxEntries: 100, windowMinutes: 1);
        for (var attempt = 0; attempt < 60; attempt++) await throttle.RegisterFailureAsync($"old-{attempt}@example.com");
        clock.Advance(TimeSpan.FromMinutes(2));
        for (var attempt = 0; attempt < 60; attempt++) await throttle.RegisterFailureAsync($"new-{attempt}@example.com");

        Assert.True(throttle.TrackedAccounts <= 100);
        // A brand-new failure is still tracked, so eviction did not wipe the current account.
        await throttle.RegisterFailureAsync("current@example.com");
        Assert.True(throttle.DelayFor("current@example.com") > 0);
    }

    private static LoginThrottle Create(ManualClock clock, int free, int secondsPerFailure = 2,
        int maxDelay = 60, int windowMinutes = 15, int maxEntries = 20_000) =>
        new(Options.Create(new LoginThrottleOptions
        {
            FreeAttempts = free,
            SecondsPerFailure = secondsPerFailure,
            MaxDelaySeconds = maxDelay,
            WindowMinutes = windowMinutes,
            MaxEntries = maxEntries
        }), clock);

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 27, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            throw new NotSupportedException("The unit tests never schedule the delay.");
        public void Advance(TimeSpan by) => _now += by;
    }
}
