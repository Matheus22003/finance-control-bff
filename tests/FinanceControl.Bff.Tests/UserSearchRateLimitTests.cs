using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FinanceControl.Bff.Contracts.Auth;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace FinanceControl.Bff.Tests;

public sealed class UserSearchRateLimitTests
{
    private const string ClientA = "198.51.100.10";
    private const string TrustedProxy = "10.211.240.5"; // Caddy edge in production.
    private const string ClientB = "198.51.100.11";
    private const string UntrustedPeer = "203.0.113.77";

    [Fact]
    public async Task UserSearchRateLimit_AllowsSixtyRequestsOutsideTestingThenRejectsTheSixtyFirst()
    {
        using var factory = new BffApplicationFactory("Production");
        using var client = CreateHttpsClient(factory);
        var accessToken = await LoginAsync(client, ClientA);

        for (var attempt = 1; attempt <= 60; attempt++)
        {
            using var response = await SearchAsync(client, accessToken, ClientA, BffApplicationFactory.DemoEmail);
            // Searching for the caller itself answers 404 "User not found"; it is still a served request.
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        using var rejected = await SearchAsync(client, accessToken, ClientA, BffApplicationFactory.DemoEmail);
        await AssertRateLimitProblemDetailsAsync(rejected);
        var body = await rejected.Content.ReadAsStringAsync();
        Assert.DoesNotContain(BffApplicationFactory.DemoEmail, body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("displayName", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("email", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UserSearchRateLimit_UsesItsOwnBucketAndDoesNotConsumeAuthSensitive()
    {
        using var factory = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        using var client = CreateHttpsClient(factory);
        var firstLogin = await LoginAsync(client, ClientA);

        for (var attempt = 1; attempt <= 60; attempt++)
        {
            using var response = await SearchAsync(client, firstLogin, ClientA, BffApplicationFactory.DemoEmail);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        // 61st search in the same window is rejected by the search bucket...
        using var rejected = await SearchAsync(client, firstLogin, ClientA, BffApplicationFactory.DemoEmail);
        await AssertRateLimitProblemDetailsAsync(rejected);

        // ...while auth-sensitive, its own bucket, still admits the next login from the same client.
        using var secondLogin = await PostLoginAsync(client, ClientA);
        Assert.Equal(HttpStatusCode.OK, secondLogin.StatusCode);
    }

    [Fact]
    public async Task UserSearchRateLimit_IsNotBlockedWhenAuthSensitiveBucketIsExhausted()
    {
        using var factory = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        using var client = CreateHttpsClient(factory);
        var accessToken = await LoginAsync(client, ClientA);

        // The login above spent 1 of the 10 auth-sensitive permits; nine more forgot-password calls fill it.
        for (var attempt = 1; attempt <= 9; attempt++)
        {
            using var accepted = await ForgotPasswordAsync(client, ClientA, $"user-{attempt}@example.com");
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        }

        using var sensitiveRejected = await ForgotPasswordAsync(client, ClientA, "user-11@example.com");
        await AssertRateLimitProblemDetailsAsync(sensitiveRejected);

        // The search has its own bucket and is still served.
        using var search = await SearchAsync(client, accessToken, ClientA, BffApplicationFactory.DemoEmail);
        Assert.Equal(HttpStatusCode.NotFound, search.StatusCode);
    }

    [Fact]
    public async Task UserSearchRateLimit_BehindTheTrustedProxy_DistinctRealClientsGetDistinctBuckets()
    {
        using var original = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        using var factory = ConfigurePeer(original);
        using var client = CreateHttpsClient(factory);
        var accessToken = await LoginAsync(client, TrustedProxy, ClientA);

        for (var attempt = 1; attempt <= 60; attempt++)
        {
            using var response = await SearchAsync(client, accessToken, TrustedProxy, ClientA, BffApplicationFactory.DemoEmail);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        using var exhausted = await SearchAsync(client, accessToken, TrustedProxy, ClientA, BffApplicationFactory.DemoEmail);
        await AssertRateLimitProblemDetailsAsync(exhausted);

        // Client A's bucket is full; client B, behind the same proxy, is still served.
        using var otherClient = await SearchAsync(client, accessToken, TrustedProxy, ClientB, BffApplicationFactory.DemoEmail);
        Assert.Equal(HttpStatusCode.NotFound, otherClient.StatusCode);
    }

    [Fact]
    public async Task UserSearchRateLimit_IPv4MappedForwardedAddress_CountsInTheSameBucketAsThePlainIPv4Address()
    {
        using var original = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        using var factory = ConfigurePeer(original);
        using var client = CreateHttpsClient(factory);
        var accessToken = await LoginAsync(client, TrustedProxy, ClientA);

        for (var attempt = 1; attempt <= 60; attempt++)
        {
            using var response = await SearchAsync(client, accessToken, TrustedProxy, ClientA, BffApplicationFactory.DemoEmail);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        // Same client written in IPv4-mapped IPv6 form: same bucket, not a fresh one.
        using var mapped = await SearchAsync(
            client, accessToken, TrustedProxy, $"::ffff:{ClientA}", BffApplicationFactory.DemoEmail);
        await AssertRateLimitProblemDetailsAsync(mapped);

        using var otherClient = await SearchAsync(client, accessToken, TrustedProxy, ClientB, BffApplicationFactory.DemoEmail);
        Assert.Equal(HttpStatusCode.NotFound, otherClient.StatusCode);
    }

    // Declares the no-X-Forwarded-For path instead of leaving it unknown: whatever arrives without the
    // header is keyed by the peer address itself (in production the edge's container IP, shared by all).
    [Fact]
    public async Task UserSearchRateLimit_WithoutForwardedFor_ProxyPathFallsToThePeer_AndUntrustedPeerStaysInItsOwnBucket()
    {
        using var original = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        using var factory = ConfigurePeer(original);
        using var client = CreateHttpsClient(factory);

        // Through the configured proxy with no X-Forwarded-For, login and search land in the peer's bucket.
        var accessToken = await LoginAsync(client, TrustedProxy, forwardedFor: null);
        for (var attempt = 1; attempt <= 60; attempt++)
        {
            using var response = await SearchAsync(client, accessToken, TrustedProxy, forwardedFor: null);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        using var peerExhausted = await SearchAsync(client, accessToken, TrustedProxy, forwardedFor: null);
        await AssertRateLimitProblemDetailsAsync(peerExhausted);

        // That exhaustion is the peer's bucket only: an honest client named by the proxy is still served.
        using var honest = await SearchAsync(client, accessToken, TrustedProxy, forwardedFor: ClientA);
        Assert.Equal(HttpStatusCode.NotFound, honest.StatusCode);

        // An untrusted peer that forges a different address on every request never leaves its own bucket.
        for (var attempt = 1; attempt <= 60; attempt++)
        {
            using var response = await SearchAsync(
                client, accessToken, UntrustedPeer, forwardedFor: $"198.51.100.{attempt}");
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        using var forgedExhausted = await SearchAsync(client, accessToken, UntrustedPeer, forwardedFor: "198.51.100.200");
        await AssertRateLimitProblemDetailsAsync(forgedExhausted);

        // Neither exhausted bucket consumed the honest client's.
        using var stillServed = await SearchAsync(client, accessToken, TrustedProxy, forwardedFor: ClientA);
        Assert.Equal(HttpStatusCode.NotFound, stillServed.StatusCode);
    }

    private static WebApplicationFactory<Program> ConfigurePeer(BffApplicationFactory original) =>
        original.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ReverseProxy:KnownProxies:0"] = TrustedProxy
            })));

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

    private static async Task<string> LoginAsync(HttpClient client, string clientIp, string? forwardedFor = null)
    {
        using var response = await PostLoginAsync(client, clientIp, forwardedFor);
        response.EnsureSuccessStatusCode();
        var login = await response.Content.ReadFromJsonAsync<LoginResponse>();
        return Assert.IsType<string>(login?.AccessToken);
    }

    private static Task<HttpResponseMessage> PostLoginAsync(HttpClient client, string clientIp, string? forwardedFor = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/login")
        {
            Content = JsonContent.Create(new
            {
                email = BffApplicationFactory.DemoEmail,
                password = BffApplicationFactory.DemoPassword
            })
        };
        request.Headers.Add("X-Test-Client-IP", clientIp);
        if (forwardedFor is not null)
        {
            request.Headers.Add("X-Forwarded-For", forwardedFor);
        }
        return client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> ForgotPasswordAsync(HttpClient client, string clientIp, string email)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/forgot-password")
        {
            Content = JsonContent.Create(new { email })
        };
        request.Headers.Add("X-Test-Client-IP", clientIp);
        return client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> SearchAsync(
        HttpClient client, string accessToken, string clientIp, string email) =>
        SearchAsync(client, accessToken, clientIp, forwardedFor: null, email);

    // forwardedFor null means the request arrives with no X-Forwarded-For header at all.
    private static Task<HttpResponseMessage> SearchAsync(
        HttpClient client, string accessToken, string clientIp, string? forwardedFor, string email = BffApplicationFactory.DemoEmail)
    {
        var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/v1/users/search?email={Uri.EscapeDataString(email)}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Add("X-Test-Client-IP", clientIp);
        if (forwardedFor is not null)
        {
            request.Headers.Add("X-Forwarded-For", forwardedFor);
        }
        return client.SendAsync(request);
    }

    private static async Task AssertRateLimitProblemDetailsAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(429, document.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("Too many requests", document.RootElement.GetProperty("title").GetString());
        Assert.Contains("Try again shortly", document.RootElement.GetProperty("detail").GetString());
    }
}
