using System.Net;
using System.Net.Http.Json;
using System.Linq;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace FinanceControl.Bff.Tests;

// End to end for the sign-in throttle: it is keyed by the account (the normalized e-mail), not by the address,
// because behind the edge the address is the zrok hop and rotates per request. These prove the three properties
// the Muse asked for: brute force on one account is held even when the address changes; the owner is never locked
// out for good; other accounts do not pay.
public sealed class LoginThrottleApiTests
{
    [Fact]
    public async Task BruteForceOnOneAccount_IsHeldEvenWhenTheAddressChangesOnEveryRequest()
    {
        using var factory = WithThrottle(free: 2, secondsPerFailure: 30, maxDelay: 120, windowMinutes: 15);
        using var client = CreateHttpsClient(factory);

        // Two wrong tries are free; the third is served too, and once that failure is counted the wait starts.
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            using var wrong = await PostLoginAsync(client, BffApplicationFactory.DemoEmail, "WrongPassword1!", $"198.51.100.{attempt}");
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }

        using var held = await PostLoginAsync(client, BffApplicationFactory.DemoEmail, "WrongPassword1!", "198.51.100.50");
        Assert.Equal(HttpStatusCode.TooManyRequests, held.StatusCode);

        // A different address does not reset it, and neither does the correct password: the wait is the account's.
        using var otherAddress = await PostLoginAsync(client, BffApplicationFactory.DemoEmail, "WrongPassword1!", "203.0.113.9");
        Assert.Equal(HttpStatusCode.TooManyRequests, otherAddress.StatusCode);
        using var withCorrectPassword = await PostLoginAsync(client, BffApplicationFactory.DemoEmail, BffApplicationFactory.DemoPassword, "203.0.113.9");
        Assert.Equal(HttpStatusCode.TooManyRequests, withCorrectPassword.StatusCode);
    }

    [Fact]
    public async Task ThrottledResponse_IsGenericAndCarriesRetryAfter()
    {
        using var factory = WithThrottle(free: 0, secondsPerFailure: 30, maxDelay: 120, windowMinutes: 15);
        using var client = CreateHttpsClient(factory);

        using var first = await PostLoginAsync(client, BffApplicationFactory.DemoEmail, "WrongPassword1!", "198.51.100.10");
        Assert.Equal(HttpStatusCode.Unauthorized, first.StatusCode);

        using var wrong = await PostLoginAsync(client, BffApplicationFactory.DemoEmail, "WrongPassword1!", "198.51.100.10");
        Assert.Equal(HttpStatusCode.TooManyRequests, wrong.StatusCode);

        Assert.Equal("application/problem+json", wrong.Content.Headers.ContentType?.MediaType);
        Assert.NotNull(wrong.Headers.RetryAfter);
        var body = await wrong.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        Assert.Equal(429, document.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("Too many attempts", document.RootElement.GetProperty("title").GetString());
        // No oracle: the body says nothing about whether the account exists.
        Assert.DoesNotContain(BffApplicationFactory.DemoEmail, body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UnknownAccount_AndRealAccount_BehaveTheSame_SoTheBodyIsNoOracle()
    {
        using var factory = WithThrottle(free: 0, secondsPerFailure: 30, maxDelay: 120, windowMinutes: 15);
        using var client = CreateHttpsClient(factory);

        using var realFirst = await PostLoginAsync(client, BffApplicationFactory.DemoEmail, "WrongPassword1!", "198.51.100.10");
        using var unknownFirst = await PostLoginAsync(client, "nobody-here@example.com", "WrongPassword1!", "198.51.100.11");
        Assert.Equal(realFirst.StatusCode, unknownFirst.StatusCode);

        using var real = await PostLoginAsync(client, BffApplicationFactory.DemoEmail, "WrongPassword1!", "198.51.100.10");
        using var unknown = await PostLoginAsync(client, "nobody-here@example.com", "WrongPassword1!", "198.51.100.11");
        Assert.Equal(HttpStatusCode.TooManyRequests, real.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, unknown.StatusCode);
        // Same body apart from the per-request trace id: existing and missing accounts are indistinguishable.
        Assert.Equal(
            WithoutTraceId(await real.Content.ReadAsStringAsync()),
            WithoutTraceId(await unknown.Content.ReadAsStringAsync()));
    }

    [Fact]
    public async Task OtherAccounts_AreNotAffectedByOneAccountsFailures()
    {
        using var factory = WithThrottle(free: 0, secondsPerFailure: 30, maxDelay: 120, windowMinutes: 15);
        using var client = CreateHttpsClient(factory);

        using var demoTry = await PostLoginAsync(client, BffApplicationFactory.DemoEmail, "WrongPassword1!", "198.51.100.10");
        Assert.Equal(HttpStatusCode.Unauthorized, demoTry.StatusCode);
        using var demoWrong = await PostLoginAsync(client, BffApplicationFactory.DemoEmail, "WrongPassword1!", "198.51.100.10");
        Assert.Equal(HttpStatusCode.TooManyRequests, demoWrong.StatusCode);

        using var friendOk = await PostLoginAsync(client, "friend@test.local", BffApplicationFactory.DemoPassword, "198.51.100.11");
        Assert.Equal(HttpStatusCode.OK, friendOk.StatusCode);
    }

    // A successful sign-in clears the failures: the owner who remembers the password is not left half-throttled.
    [Fact]
    public async Task SuccessfulSignIn_ResetsTheAccountsFailures()
    {
        using var factory = WithThrottle(free: 1, secondsPerFailure: 60, maxDelay: 120, windowMinutes: 15);
        using var client = CreateHttpsClient(factory);

        // One free failure, then the correct password: the counter goes back to zero.
        using var wrong = await PostLoginAsync(client, BffApplicationFactory.DemoEmail, "WrongPassword1!", "198.51.100.10");
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        using var ok = await PostLoginAsync(client, BffApplicationFactory.DemoEmail, BffApplicationFactory.DemoPassword, "198.51.100.10");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        // The free allowance is available again: two more wrong tries are 401. Without the reset the account
        // would already carry one failure, so the second of these would come back 429.
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            using var wrongAgain = await PostLoginAsync(client, BffApplicationFactory.DemoEmail, "WrongPassword1!", $"198.51.100.{10 + attempt}");
            Assert.Equal(HttpStatusCode.Unauthorized, wrongAgain.StatusCode);
        }
        using var throttle = await PostLoginAsync(client, BffApplicationFactory.DemoEmail, "WrongPassword1!", "198.51.100.20");
        Assert.Equal(HttpStatusCode.TooManyRequests, throttle.StatusCode);
    }

    private static WebApplicationFactory<Program> WithThrottle(int free, int secondsPerFailure, int maxDelay,
        int windowMinutes) =>
        new BffApplicationFactory("Production", enableTestClientIpHeader: true)
            .WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["LoginThrottle:FreeAttempts"] = free.ToString(),
                    ["LoginThrottle:SecondsPerFailure"] = secondsPerFailure.ToString(),
                    ["LoginThrottle:MaxDelaySeconds"] = maxDelay.ToString(),
                    ["LoginThrottle:WindowMinutes"] = windowMinutes.ToString()
                })));

    private static string WithoutTraceId(string body)
    {
        using var document = JsonDocument.Parse(body);
        var fields = document.RootElement.EnumerateObject()
            .Where(field => field.Name is not ("traceId" or "correlationId"))
            .Select(field => $"{field.Name}={field.Value.GetRawText()}");
        return string.Join(";", fields);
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

    private static Task<HttpResponseMessage> PostLoginAsync(HttpClient client, string email, string password, string clientIp)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/login")
        {
            Content = JsonContent.Create(new { email, password })
        };
        request.Headers.Add("X-Test-Client-IP", clientIp);
        return client.SendAsync(request);
    }
}
