using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FinanceControl.Bff.Contracts.Auth;
using Microsoft.AspNetCore.Mvc.Testing;

namespace FinanceControl.Bff.Tests;

public sealed class UserSearchRateLimitTests
{
    private const string ClientA = "198.51.100.10";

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

    private static HttpClient CreateHttpsClient(BffApplicationFactory factory)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            HandleCookies = false,
            AllowAutoRedirect = false
        });
        client.BaseAddress = new Uri("https://localhost");
        return client;
    }

    private static async Task<string> LoginAsync(HttpClient client, string clientIp)
    {
        using var response = await PostLoginAsync(client, clientIp);
        response.EnsureSuccessStatusCode();
        var login = await response.Content.ReadFromJsonAsync<LoginResponse>();
        return Assert.IsType<string>(login?.AccessToken);
    }

    private static Task<HttpResponseMessage> PostLoginAsync(HttpClient client, string clientIp)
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
        HttpClient client, string accessToken, string clientIp, string email)
    {
        var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/v1/users/search?email={Uri.EscapeDataString(email)}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Add("X-Test-Client-IP", clientIp);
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
