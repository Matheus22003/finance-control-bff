using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FinanceControl.Bff.Auth;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace FinanceControl.Bff.Tests;

// End to end for the sign-in throttle (contract CRITERIOS-LOGIN-PROTECAO-POR-CONTA-20261227, CL1-CL12): keyed by
// the normalized e-mail, never by the address; the failure is delayed and the answer is unchanged; a correct
// password is always accepted. A recording clock replaces TimeProvider so the measured wait is the one the app
// asked for, not the machine's real elapsed time (no sleep in the assertions).
public sealed class LoginThrottleApiTests
{
    [Fact]
    public async Task BruteForceOnOneAccount_IsHeldEvenWhenTheAddressChangesOnEveryRequest()
    {
        // CL2 (M1: key by address) — a new IP and forged header on every try do not reset the wait.
        var (factory, clock) = WithThrottle(free: 2, secondsPerFailure: 30, maxDelay: 120, windowMinutes: 15);
        using var client = CreateHttpsClient(factory);

        for (var attempt = 1; attempt <= 4; attempt++)
        {
            using var wrong = await PostLoginAsync(client, BffApplicationFactory.DemoEmail, "WrongPassword1!",
                clientIp: $"198.51.100.{attempt}", forwardedFor: $"203.0.113.{attempt}");
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }

        // Past the free allowance, the failing answer is delayed; the wait is recorded and grows.
        Assert.True(clock.RequestedDelays.Any(delay => delay > TimeSpan.Zero),
            "The throttle asked for no delay after the free allowance.");
    }

    [Theory]
    [InlineData("/api/v1/auth/login", BffApplicationFactory.DemoEmail)]
    [InlineData("/api/v1/auth/login", "nobody-eleventh@example.com")]
    [InlineData("/api/v1/auth/mobile/login", BffApplicationFactory.DemoEmail)]
    [InlineData("/api/v1/auth/mobile/login", "nobody-eleventh@example.com")]
    public async Task EleventhWrongTry_IsTheFirstDelayed_WithDefaultSettings(string path, string email)
    {
        // CL1 (D2: registering after the wait moves the first delay to the 12th try) — with the shipped defaults
        // (10 free, 2 s each) the first ten wrong tries ask for no wait at all and the eleventh asks for 2 s, for a
        // real account and a missing one alike (CL4: the missing account walks the same sequence try by try).
        var (factory, clock) = WithThrottle(free: 10, secondsPerFailure: 2, maxDelay: 60, windowMinutes: 15);
        using var client = CreateHttpsClient(factory);

        for (var attempt = 1; attempt <= 10; attempt++)
        {
            using var wrong = await PostWrongAsync(client, path, email, "WrongPassword1!", $"198.51.100.{attempt}");
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
            Assert.Empty(clock.RequestedDelays);
        }

        using var eleventh = await PostWrongAsync(client, path, email, "WrongPassword1!", "198.51.100.11");
        Assert.Equal(HttpStatusCode.Unauthorized, eleventh.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(2), Assert.Single(clock.RequestedDelays));
    }

    [Fact]
    public async Task AFailureCancelledDuringTheWait_StillCounts()
    {
        // CL1 (D1: registering after the wait) — a client that drops the connection mid-wait is still counted, so
        // the abandoned attempt pays like any other. With the failure registered after the wait, the counter stayed
        // at the free allowance and the next try was not delayed.
        var clock = new HangingClock();
        using var factory = WithClock(clock, free: 10, secondsPerFailure: 2, maxDelay: 60, windowMinutes: 15);
        using var client = CreateHttpsClient(factory);
        var throttle = factory.Services.GetRequiredService<LoginThrottle>();

        for (var attempt = 1; attempt <= 10; attempt++)
        {
            using var wrong = await PostLoginAsync(client, BffApplicationFactory.DemoEmail, "WrongPassword1!", $"198.51.100.{attempt}");
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }
        Assert.Equal(0, throttle.DelayFor(BffApplicationFactory.DemoEmail));

        using var cts = new CancellationTokenSource();
        var eleventh = PostLoginAsync(client, BffApplicationFactory.DemoEmail, "WrongPassword1!", "198.51.100.11", cancellationToken: cts.Token);
        var requested = await clock.NextDelayRequested.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(TimeSpan.FromSeconds(2), requested);

        // The client gives up while the answer is still waiting; the server never finishes that request.
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => eleventh);

        // Eleven failures are on record: the abandoned try counted, so the account sits at 2 s, not back at zero.
        Assert.Equal(2, throttle.DelayFor(BffApplicationFactory.DemoEmail));
    }

    [Fact]
    public async Task CorrectPassword_IsAlwaysAccepted_EvenAtMaximumDelay()
    {
        // CL10 (M7: block the success) — the account is slow, but the right password still returns 200 with a token.
        var (factory, clock) = WithThrottle(free: 0, secondsPerFailure: 30, maxDelay: 120, windowMinutes: 15);
        using var client = CreateHttpsClient(factory);

        for (var attempt = 1; attempt <= 5; attempt++)
        {
            using var wrong = await PostLoginAsync(client, BffApplicationFactory.DemoEmail, "WrongPassword1!", "198.51.100.10");
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }

        using var correct = await PostLoginAsync(client, BffApplicationFactory.DemoEmail, BffApplicationFactory.DemoPassword, "198.51.100.10");
        Assert.Equal(HttpStatusCode.OK, correct.StatusCode);
        var login = await correct.Content.ReadFromJsonAsync<FinanceControl.Bff.Contracts.Auth.LoginResponse>();
        Assert.False(string.IsNullOrWhiteSpace(login?.AccessToken));
    }

    [Fact]
    public async Task UnknownAccount_AndRealAccount_GetTheSameAnswerAndTheSameDelay()
    {
        // CL4 (M3: delay only real accounts) and CL5 (M5 body) — the missing account is not an oracle.
        var (factory, clock) = WithThrottle(free: 0, secondsPerFailure: 30, maxDelay: 120, windowMinutes: 15);
        using var client = CreateHttpsClient(factory);

        var unknown = $"nobody-{Guid.NewGuid():N}@example.com";
        using var real = await PostLoginAsync(client, BffApplicationFactory.DemoEmail, "WrongPassword1!", "198.51.100.10");
        using var missing = await PostLoginAsync(client, unknown, "WrongPassword1!", "198.51.100.11");
        Assert.Equal(HttpStatusCode.Unauthorized, real.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
        Assert.Equal(
            WithoutTraceId(await real.Content.ReadAsStringAsync()),
            WithoutTraceId(await missing.Content.ReadAsStringAsync()));

        // One more wrong try for each: from the second failure on the answer is delayed. The wait the app actually
        // applied, read from the recording clock rather than the counter, must be the same for both accounts — that
        // is what catches "delay only real accounts" (M3), which the counter alone would hide.
        var beforeUnknown = clock.RequestedDelays.Count;
        using var missingAgain = await PostLoginAsync(client, unknown, "WrongPassword1!", "198.51.100.11");
        var missingDelays = clock.RequestedDelays.Count - beforeUnknown;

        using var realAgain = await PostLoginAsync(client, BffApplicationFactory.DemoEmail, "WrongPassword1!", "198.51.100.10");
        var realDelay = clock.RequestedDelays[^1];

        Assert.Equal(HttpStatusCode.Unauthorized, realAgain.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, missingAgain.StatusCode);
        Assert.True(realDelay > TimeSpan.Zero, "The real account was not delayed.");
        // The missing account must have asked for a delay of its own, not inherited the real account's.
        Assert.Equal(1, missingDelays);
        Assert.Equal(realDelay, clock.RequestedDelays[beforeUnknown]);
    }

    [Fact]
    public async Task OtherAccounts_AreNotAffectedByOneAccountsFailures()
    {
        // CL3 (M1 shared key) — the friend signs in normally while the demo account is throttled.
        var (factory, clock) = WithThrottle(free: 0, secondsPerFailure: 30, maxDelay: 120, windowMinutes: 15);
        using var client = CreateHttpsClient(factory);

        using var demoWrong = await PostLoginAsync(client, BffApplicationFactory.DemoEmail, "WrongPassword1!", "198.51.100.10");
        Assert.Equal(HttpStatusCode.Unauthorized, demoWrong.StatusCode);

        var throttle = factory.Services.GetRequiredService<LoginThrottle>();
        Assert.Equal(0, throttle.DelayFor("friend@test.local"));

        using var friendOk = await PostLoginAsync(client, "friend@test.local", BffApplicationFactory.DemoPassword, "198.51.100.10");
        Assert.Equal(HttpStatusCode.OK, friendOk.StatusCode);
    }

    [Fact]
    public async Task SuccessfulSignIn_ResetsTheAccountsFailures()
    {
        // CL6 (M4: no reset on success) — after a correct password the free allowance is back.
        var (factory, clock) = WithThrottle(free: 1, secondsPerFailure: 60, maxDelay: 120, windowMinutes: 15);
        using var client = CreateHttpsClient(factory);

        using var wrong = await PostLoginAsync(client, BffApplicationFactory.DemoEmail, "WrongPassword1!", "198.51.100.10");
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        using var ok = await PostLoginAsync(client, BffApplicationFactory.DemoEmail, BffApplicationFactory.DemoPassword, "198.51.100.10");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        var throttle = factory.Services.GetRequiredService<LoginThrottle>();
        Assert.Equal(0, throttle.DelayFor(BffApplicationFactory.DemoEmail));
        Assert.Equal(0, throttle.TrackedAccounts);
    }

    [Fact]
    public async Task MobileLogin_RegistersFailureAndResetsOnSuccess_LikeTheWebLogin()
    {
        // CL12 (M: instrument only the web login).
        var (factory, clock) = WithThrottle(free: 0, secondsPerFailure: 30, maxDelay: 120, windowMinutes: 15);
        using var client = CreateHttpsClient(factory);
        var throttle = factory.Services.GetRequiredService<LoginThrottle>();

        using var wrong = await PostMobileLoginAsync(client, BffApplicationFactory.DemoEmail, "WrongPassword1!");
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.True(throttle.DelayFor(BffApplicationFactory.DemoEmail) > 0);

        using var correct = await PostMobileLoginAsync(client, BffApplicationFactory.DemoEmail, BffApplicationFactory.DemoPassword);
        Assert.Equal(HttpStatusCode.OK, correct.StatusCode);
        Assert.Equal(0, throttle.TrackedAccounts);
    }

    private static string WithoutTraceId(string body)
    {
        using var document = JsonDocument.Parse(body);
        var fields = document.RootElement.EnumerateObject()
            .Where(field => field.Name is not ("traceId" or "correlationId"))
            .Select(field => $"{field.Name}={field.Value.GetRawText()}");
        return string.Join(";", fields);
    }

    // Each factory gets its own recording clock so the tests read the wait the app asked for without sleeping.
    private static (WebApplicationFactory<Program> Factory, RecordingClock Clock) WithThrottle(
        int free, int secondsPerFailure, int maxDelay, int windowMinutes)
    {
        var clock = new RecordingClock();
        return (WithClock(clock, free, secondsPerFailure, maxDelay, windowMinutes), clock);
    }

    private static WebApplicationFactory<Program> WithClock(
        TimeProvider clock, int free, int secondsPerFailure, int maxDelay, int windowMinutes)
    {
        return new BffApplicationFactory("Production", true).WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["LoginThrottle:FreeAttempts"] = free.ToString(),
                    ["LoginThrottle:SecondsPerFailure"] = secondsPerFailure.ToString(),
                    ["LoginThrottle:MaxDelaySeconds"] = maxDelay.ToString(),
                    ["LoginThrottle:WindowMinutes"] = windowMinutes.ToString()
                }));
            builder.ConfigureServices(services => services.AddSingleton(clock));
        });
    }

    private static HttpClient CreateHttpsClient(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            HandleCookies = false,
            AllowAutoRedirect = false
        });
        client.BaseAddress = new Uri("https://localhost");
        return client;
    }

    private static Task<HttpResponseMessage> PostLoginAsync(HttpClient client, string email, string password,
        string clientIp, string? forwardedFor = null, CancellationToken cancellationToken = default)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/login")
        {
            Content = JsonContent.Create(new { email, password })
        };
        request.Headers.Add("X-Test-Client-IP", clientIp);
        if (forwardedFor is not null) request.Headers.Add("X-Forwarded-For", forwardedFor);
        return client.SendAsync(request, cancellationToken);
    }

    private static Task<HttpResponseMessage> PostWrongAsync(HttpClient client, string path, string email,
        string password, string clientIp) => path.EndsWith("/mobile/login", StringComparison.Ordinal)
        ? PostMobileLoginAsync(client, email, password, clientIp)
        : PostLoginAsync(client, email, password, clientIp);

    private static Task<HttpResponseMessage> PostMobileLoginAsync(HttpClient client, string email, string password,
        string clientIp = "198.51.100.10")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/mobile/login")
        {
            Content = JsonContent.Create(new
            {
                email,
                password,
                deviceInstallationId = "6f1b2c3d-4e5f-4a6b-8c9d-0e1f2a3b4c5d",
                deviceName = "Pixel QA",
                platform = "android",
                appVersion = "1.0.1"
            })
        };
        request.Headers.Add("X-Test-Client-IP", clientIp);
        return client.SendAsync(request);
    }
}

// Never fires: the request stays awaiting its answer until the client cancels or the server gives up.
internal sealed class HangingClock : TimeProvider
{
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
    private readonly TaskCompletionSource<TimeSpan> _next = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<TimeSpan> NextDelayRequested => _next.Task;

    public override DateTimeOffset GetUtcNow() => _now;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        _next.TrySetResult(dueTime);
        return new HangingTimer();
    }

    private sealed class HangingTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

internal sealed class RecordingClock : TimeProvider
{
    private DateTimeOffset _now = DateTimeOffset.UtcNow;
    public List<TimeSpan> RequestedDelays { get; } = [];

    public override DateTimeOffset GetUtcNow() => _now;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        RequestedDelays.Add(dueTime);
        // Fire at once so no real time passes; the recording is what the assertions read.
        callback(state);
        return NoopTimer.Instance;
    }

    public void Advance(TimeSpan by) => _now += by;

    private sealed class NoopTimer : ITimer
    {
        public static readonly NoopTimer Instance = new();
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
