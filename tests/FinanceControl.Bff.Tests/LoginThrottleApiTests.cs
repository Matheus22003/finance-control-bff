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
        var factory = new BffApplicationFactory("Production", true).WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["LoginThrottle:FreeAttempts"] = free.ToString(),
                    ["LoginThrottle:SecondsPerFailure"] = secondsPerFailure.ToString(),
                    ["LoginThrottle:MaxDelaySeconds"] = maxDelay.ToString(),
                    ["LoginThrottle:WindowMinutes"] = windowMinutes.ToString()
                }));
            builder.ConfigureServices(services => services.AddSingleton<TimeProvider>(clock));
        });
        return (factory, clock);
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
        string clientIp, string? forwardedFor = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/login")
        {
            Content = JsonContent.Create(new { email, password })
        };
        request.Headers.Add("X-Test-Client-IP", clientIp);
        if (forwardedFor is not null) request.Headers.Add("X-Forwarded-For", forwardedFor);
        return client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> PostMobileLoginAsync(HttpClient client, string email, string password)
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
        request.Headers.Add("X-Test-Client-IP", "198.51.100.10");
        return client.SendAsync(request);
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
