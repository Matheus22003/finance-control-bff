using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FinanceControl.Bff.Contracts.Auth;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace FinanceControl.Bff.Tests;

// The search limit is counted per authenticated account: behind the edge the peer address is the zrok hop and
// changes per request, so an address is not a client. Anonymous callers, who never reach the handler, keep the
// address as their key.
public sealed class UserSearchAccountRateLimitTests
{
    private const string ClientA = "198.51.100.10";
    private const string ClientB = "198.51.100.11";
    private const string FriendEmail = "friend@test.local";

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

    [Fact]
    public async Task AnonymousRequest_HasNoAccountToKeyOn_SoTheAddressCountsItAndThenAuthorizationAnswers()
    {
        using var factory = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        using var client = CreateHttpsClient(factory);

        for (var attempt = 1; attempt <= 60; attempt++)
        {
            using var response = await SearchAsync(client, accessToken: null, ClientA, BffApplicationFactory.DemoEmail);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        // The limiter runs before authorization, so the anonymous bucket fills too; nothing leaks past the 401 body.
        using var rejected = await SearchAsync(client, accessToken: null, ClientA, BffApplicationFactory.DemoEmail);
        await AssertRateLimitProblemDetailsAsync(rejected);
        Assert.DoesNotContain(BffApplicationFactory.DemoEmail, await rejected.Content.ReadAsStringAsync());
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

    private static Task<HttpResponseMessage> SearchAsync(
        HttpClient client, string? accessToken, string clientIp, string email)
    {
        var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/v1/users/search?email={Uri.EscapeDataString(email)}");
        if (accessToken is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        }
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
