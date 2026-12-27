using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FinanceControl.Bff.Contracts.Auth;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace FinanceControl.Bff.Tests;

// Contract: CRITERIOS-ITEM14-LIMITE-POR-CONTA-20261227.md (CA1–CA12, M1–M5). The search limit is counted per
// authenticated account: behind the edge the peer address is the zrok hop and changes per request, so an address
// is not a client. Anonymous callers keep the address as their key and live in a separate namespace.
public sealed class UserSearchAccountRateLimitTests
{
    private const string ClientA = "198.51.100.10";
    private const string ClientB = "198.51.100.11";
    private const string ClientC = "198.51.100.12";
    private const string FriendEmail = "friend@test.local";
    private const string JwtKey = "integration-test-key-with-at-least-32-bytes-2026";
    private const string JwtIssuer = "finance-control-bff-tests";
    private const string JwtAudience = "finance-control-bff-tests";

    // CA1 / CA6 (M1: address key) — the bucket follows the account, not where the request came from.
    [Fact]
    public async Task SameAccount_IsLimitedEvenWhenTheAddressChangesOnEveryRequest()
    {
        using var factory = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        using var client = CreateHttpsClient(factory);
        var accessToken = await LoginAsync(client, BffApplicationFactory.DemoEmail, ClientA);

        // A different address on every request: if the address were the key, no bucket would ever fill.
        for (var attempt = 1; attempt <= 60; attempt++)
        {
            using var response = await SearchAsync(
                client, accessToken, $"198.51.100.{attempt}", BffApplicationFactory.DemoEmail);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        using var rejected = await SearchAsync(client, accessToken, "198.51.100.200", BffApplicationFactory.DemoEmail);
        await AssertRateLimitProblemDetailsAsync(rejected);
    }

    // CA2 / CA5 (M3: constant key) — distinct accounts keep distinct buckets, even from one address.
    [Fact]
    public async Task DifferentAccounts_UseSeparateBuckets_FromTheSameAddress()
    {
        using var factory = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        using var client = CreateHttpsClient(factory);
        var demoToken = await LoginAsync(client, BffApplicationFactory.DemoEmail, ClientA);
        var friendToken = await LoginAsync(client, FriendEmail, ClientA);

        for (var attempt = 1; attempt <= 60; attempt++)
        {
            using var response = await SearchAsync(
                client, demoToken, ClientA, BffApplicationFactory.DemoEmail);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        using var demoRejected = await SearchAsync(client, demoToken, ClientA, BffApplicationFactory.DemoEmail);
        await AssertRateLimitProblemDetailsAsync(demoRejected);

        // The friend shares the address and is not affected by the other account's bucket.
        using var friendSearch = await SearchAsync(client, friendToken, ClientA, BffApplicationFactory.DemoEmail);
        Assert.Equal(HttpStatusCode.OK, friendSearch.StatusCode);
    }

    // CA3 (M2: sid key) — two sessions of the same account share one bucket.
    [Fact]
    public async Task TwoSessionsOfTheSameAccount_ShareOneBucket()
    {
        using var factory = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        using var client = CreateHttpsClient(factory);
        var firstSession = await LoginAsync(client, BffApplicationFactory.DemoEmail, ClientA);
        var secondSession = await LoginAsync(client, BffApplicationFactory.DemoEmail, ClientB);
        Assert.NotEqual(SidOf(firstSession), SidOf(secondSession));

        for (var attempt = 1; attempt <= 30; attempt++)
        {
            using var response = await SearchAsync(client, firstSession, ClientA, BffApplicationFactory.DemoEmail);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        for (var attempt = 1; attempt <= 30; attempt++)
        {
            using var response = await SearchAsync(client, secondSession, ClientB, BffApplicationFactory.DemoEmail);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        // The 61st of the account, from either session, is rejected.
        using var rejected = await SearchAsync(client, secondSession, ClientA, BffApplicationFactory.DemoEmail);
        await AssertRateLimitProblemDetailsAsync(rejected);
    }

    // CA4 (M2: sid key) — a fresh login after logout does not refill the account's bucket.
    [Fact]
    public async Task FreshSessionAfterLogout_DoesNotRefillTheBucket()
    {
        using var factory = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        using var client = CreateHttpsClient(factory);
        var firstToken = await LoginAsync(client, BffApplicationFactory.DemoEmail, ClientA);

        for (var attempt = 1; attempt <= 60; attempt++)
        {
            using var response = await SearchAsync(client, firstToken, ClientA, BffApplicationFactory.DemoEmail);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        using (var logout = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/logout"))
        {
            logout.Headers.Authorization = new AuthenticationHeaderValue("Bearer", firstToken);
            using var logoutResponse = await client.SendAsync(logout);
            Assert.Equal(HttpStatusCode.NoContent, logoutResponse.StatusCode);
        }

        var secondToken = await LoginAsync(client, BffApplicationFactory.DemoEmail, ClientA);
        Assert.NotEqual(SidOf(firstToken), SidOf(secondToken));

        using var rejected = await SearchAsync(client, secondToken, ClientA, BffApplicationFactory.DemoEmail);
        await AssertRateLimitProblemDetailsAsync(rejected);
    }

    // CA7 — a forged forwarding header cannot choose another account's bucket, in either direction.
    [Fact]
    public async Task ForgedForwardedFor_DoesNotChooseAnotherAccountsBucket()
    {
        using var original = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        using var factory = ConfigureProxy(original);
        using var client = CreateHttpsClient(factory);
        var demoToken = await LoginAsync(client, BffApplicationFactory.DemoEmail, ClientA);
        var friendToken = await LoginAsync(client, FriendEmail, ClientA);

        for (var attempt = 1; attempt <= 60; attempt++)
        {
            using var response = await SearchAsync(
                client, demoToken, ClientA, BffApplicationFactory.DemoEmail, forwardedFor: ClientA);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        using var demoRejected = await SearchAsync(
            client, demoToken, ClientA, BffApplicationFactory.DemoEmail, forwardedFor: ClientA);
        await AssertRateLimitProblemDetailsAsync(demoRejected);

        // The friend names demo's address in the header and is still served: the key is not the header.
        using var friendForging = await SearchAsync(
            client, friendToken, ClientA, BffApplicationFactory.DemoEmail, forwardedFor: ClientA);
        Assert.Equal(HttpStatusCode.OK, friendForging.StatusCode);

        // And demo does not recover by naming the friend's address.
        using var demoEscaping = await SearchAsync(
            client, demoToken, ClientA, BffApplicationFactory.DemoEmail, forwardedFor: ClientB);
        await AssertRateLimitProblemDetailsAsync(demoEscaping);
    }

    // CA8 (M4: anonymous nulls collapsed into the account key) — anonymous and account buckets are disjoint.
    [Fact]
    public async Task AnonymousBucket_IsSeparateFromAccountBuckets()
    {
        using var factory = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        using var client = CreateHttpsClient(factory);

        for (var attempt = 1; attempt <= 60; attempt++)
        {
            using var response = await SearchAsync(client, accessToken: null, ClientA, BffApplicationFactory.DemoEmail);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
        // The 61st anonymous one is 401 (or 429 from the anonymous bucket), never a 429 owed to an account.
        using var anonymousOver = await SearchAsync(client, accessToken: null, ClientA, BffApplicationFactory.DemoEmail);
        Assert.True(anonymousOver.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.TooManyRequests);

        // Option (b), one shared anonymous bucket, was refused: anonymous callers from another address are not
        // spent by the first address (M4, which collapses every null onto one constant, must fail here).
        using var otherAnonymous = await SearchAsync(client, accessToken: null, ClientB, BffApplicationFactory.DemoEmail);
        Assert.Equal(HttpStatusCode.Unauthorized, otherAnonymous.StatusCode);

        // The account, from that same address, still has its full allowance.
        var demoToken = await LoginAsync(client, BffApplicationFactory.DemoEmail, ClientA);
        for (var attempt = 1; attempt <= 60; attempt++)
        {
            using var response = await SearchAsync(
                client, demoToken, ClientA, BffApplicationFactory.DemoEmail);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        using var demoRejected = await SearchAsync(client, demoToken, ClientA, BffApplicationFactory.DemoEmail);
        await AssertRateLimitProblemDetailsAsync(demoRejected);
    }

    // CA9 — the 429 body leaks no account data, including the sub from the token.
    [Fact]
    public async Task RejectionBody_CarriesNoAccountData()
    {
        using var factory = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        using var client = CreateHttpsClient(factory);
        var accessToken = await LoginAsync(client, BffApplicationFactory.DemoEmail, ClientA);

        for (var attempt = 1; attempt <= 60; attempt++)
        {
            using var response = await SearchAsync(client, accessToken, ClientA, BffApplicationFactory.DemoEmail);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        using var rejected = await SearchAsync(client, accessToken, ClientA, BffApplicationFactory.DemoEmail);
        await AssertRateLimitProblemDetailsAsync(rejected);
        var body = await rejected.Content.ReadAsStringAsync();
        Assert.DoesNotContain(BffApplicationFactory.DemoEmail, body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("displayName", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(SubOf(accessToken), body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(SidOf(accessToken), body, StringComparison.OrdinalIgnoreCase);
    }

    // CA10 — the search bucket is its own: exhausting it does not block login, and vice versa.
    [Fact]
    public async Task SearchBucket_IsIndependentFromAuthSensitive()
    {
        using var factory = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        using var client = CreateHttpsClient(factory);
        var accessToken = await LoginAsync(client, BffApplicationFactory.DemoEmail, ClientA);

        for (var attempt = 1; attempt <= 60; attempt++)
        {
            using var response = await SearchAsync(client, accessToken, ClientA, BffApplicationFactory.DemoEmail);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        using var searchRejected = await SearchAsync(client, accessToken, ClientA, BffApplicationFactory.DemoEmail);
        await AssertRateLimitProblemDetailsAsync(searchRejected);

        // Exhausted search does not block the account's login.
        using var stillLogsIn = await PostLoginAsync(client, BffApplicationFactory.DemoEmail, ClientB);
        Assert.Equal(HttpStatusCode.OK, stillLogsIn.StatusCode);

        // Filling auth-sensitive does not block the search of another account from the same address.
        var friendToken = await LoginAsync(client, FriendEmail, ClientB);
        for (var attempt = 1; attempt <= 10; attempt++)
        {
            using var accepted = await ForgotPasswordAsync(client, ClientC, $"user-{attempt}@example.com");
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        }
        using var sensitiveRejected = await ForgotPasswordAsync(client, ClientC, "user-11@example.com");
        await AssertRateLimitProblemDetailsAsync(sensitiveRejected);

        using var friendSearch = await SearchAsync(client, friendToken, ClientB, BffApplicationFactory.DemoEmail);
        Assert.Equal(HttpStatusCode.OK, friendSearch.StatusCode);
    }

    // CA11 — the number is validated at startup.
    [Fact]
    public void ZeroPermitLimit_FailsAtStartup()
    {
        using var original = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        using var factory = original.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["RateLimiting:UserSearchPermitLimit"] = "0"
                })));

        var error = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
        Assert.Contains("UserSearchPermitLimit", error.Message);
    }

    // CA12 — an expired token opens no bucket and never becomes a 500.
    [Fact]
    public async Task ExpiredToken_IsRejectedWithoutOpeningABucket()
    {
        using var factory = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        using var client = CreateHttpsClient(factory);
        var expired = ExpiredTokenFor(Guid.NewGuid());

        for (var attempt = 1; attempt <= 61; attempt++)
        {
            using var response = await SearchAsync(client, expired, $"198.51.100.{attempt}", BffApplicationFactory.DemoEmail);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
    }

    private static WebApplicationFactory<Program> ConfigureProxy(BffApplicationFactory original) =>
        original.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ReverseProxy:KnownProxies:0"] = "10.211.240.5"
            })));

    private static string ExpiredTokenFor(Guid userId)
    {
        var now = DateTime.UtcNow.AddHours(-2);
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtKey));
        var token = new JwtSecurityToken(
            issuer: JwtIssuer,
            audience: JwtAudience,
            claims:
            [
                new Claim(JwtRegisteredClaimNames.Sub, userId.ToString()),
                new Claim(JwtRegisteredClaimNames.Email, "expired@test.local"),
                new Claim(JwtRegisteredClaimNames.Sid, Guid.NewGuid().ToString())
            ],
            notBefore: now,
            expires: now.AddMinutes(5),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static string SubOf(string accessToken) =>
        ReadClaim(accessToken, JwtRegisteredClaimNames.Sub);

    private static string SidOf(string accessToken) =>
        ReadClaim(accessToken, JwtRegisteredClaimNames.Sid);

    private static string ReadClaim(string accessToken, string type)
    {
        var token = new JwtSecurityTokenHandler().ReadJwtToken(accessToken);
        return Assert.IsType<string>(token.Claims.Single(claim => claim.Type == type).Value);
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

    private static async Task<string> LoginAsync(HttpClient client, string email, string clientIp)
    {
        using var response = await PostLoginAsync(client, email, clientIp);
        response.EnsureSuccessStatusCode();
        var login = await response.Content.ReadFromJsonAsync<LoginResponse>();
        return Assert.IsType<string>(login?.AccessToken);
    }

    private static Task<HttpResponseMessage> PostLoginAsync(HttpClient client, string email, string clientIp)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/login")
        {
            Content = JsonContent.Create(new { email, password = BffApplicationFactory.DemoPassword })
        };
        request.Headers.Add("X-Test-Client-IP", clientIp);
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
        HttpClient client, string? accessToken, string clientIp, string email, string? forwardedFor = null)
    {
        var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/v1/users/search?email={Uri.EscapeDataString(email)}");
        if (accessToken is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        }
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
