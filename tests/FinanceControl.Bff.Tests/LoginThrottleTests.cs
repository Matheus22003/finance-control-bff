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
            Assert.Equal(LoginThrottleDecision.Serve, (await throttle.CheckAsync("someone@example.com")).Decision);
        }
    }

    [Fact]
    public async Task DelayGrowsPastTheFreeAllowance_AndIsCapped()
    {
        var clock = new ManualClock();
        var throttle = Create(clock, free: 0, secondsPerFailure: 5, maxDelay: 12);
        await throttle.RegisterFailureAsync("a@example.com");
        Assert.Equal(5, (await throttle.CheckAsync("a@example.com")).DelaySeconds);
        await throttle.RegisterFailureAsync("a@example.com");
        await throttle.RegisterFailureAsync("a@example.com");
        // 3 failures x 5 s = 15 s, capped to 12.
        Assert.Equal(12, (await throttle.CheckAsync("a@example.com")).DelaySeconds);
    }

    [Fact]
    public async Task WaitingTheDelayRestoresServing_WithoutAnyoneUnlocking()
    {
        var clock = new ManualClock();
        var throttle = Create(clock, free: 0, secondsPerFailure: 5, maxDelay: 60);
        await throttle.RegisterFailureAsync("a@example.com");
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(LoginThrottleDecision.Serve, (await throttle.CheckAsync("a@example.com")).Decision);
    }

    [Fact]
    public async Task FailuresExpireAfterTheWindow_SoTheOwnerRecovers()
    {
        var clock = new ManualClock();
        var throttle = Create(clock, free: 0, secondsPerFailure: 60, maxDelay: 3_600, windowMinutes: 15);
        for (var attempt = 1; attempt <= 20; attempt++) await throttle.RegisterFailureAsync("a@example.com");
        Assert.Equal(LoginThrottleDecision.Delay, (await throttle.CheckAsync("a@example.com")).Decision);

        clock.Advance(TimeSpan.FromMinutes(16));
        Assert.Equal(LoginThrottleDecision.Serve, (await throttle.CheckAsync("a@example.com")).Decision);
    }

    [Fact]
    public async Task SuccessResetsTheCounter()
    {
        var clock = new ManualClock();
        var throttle = Create(clock, free: 0, secondsPerFailure: 30, maxDelay: 60);
        await throttle.RegisterFailureAsync("a@example.com");
        await throttle.ResetAsync("a@example.com");
        Assert.Equal(LoginThrottleDecision.Serve, (await throttle.CheckAsync("a@example.com")).Decision);
    }

    [Fact]
    public async Task AccountsDoNotShareACounter_AndTheKeyIgnoresCase()
    {
        var clock = new ManualClock();
        var throttle = Create(clock, free: 0, secondsPerFailure: 30, maxDelay: 60);
        await throttle.RegisterFailureAsync("First@Example.com");
        Assert.Equal(LoginThrottleDecision.Delay, (await throttle.CheckAsync("first@example.com")).Decision);
        Assert.Equal(LoginThrottleDecision.Serve, (await throttle.CheckAsync("second@example.com")).Decision);
    }

    private static LoginThrottle Create(ManualClock clock, int free, int secondsPerFailure = 2,
        int maxDelay = 60, int windowMinutes = 15) =>
        new(Options.Create(new LoginThrottleOptions
        {
            FreeAttempts = free,
            SecondsPerFailure = secondsPerFailure,
            MaxDelaySeconds = maxDelay,
            WindowMinutes = windowMinutes
        }), clock);

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 27, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
