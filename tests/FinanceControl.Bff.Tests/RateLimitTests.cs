using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace FinanceControl.Bff.Tests;

public sealed class RateLimitTests
{
    [Fact]
    public async Task RefreshRateLimit_RejectsTheThirtyFirstRequestOutsideTesting()
    {
        using var factory = new BffApplicationFactory("Production");
        using var client = CreateHttpsClient(factory);

        HttpResponseMessage? rejected = null;
        for (var attempt = 1; attempt <= 31; attempt++)
        {
            var response = await client.PostAsJsonAsync("/api/v1/auth/refresh", new { });
            if (attempt == 31)
            {
                rejected = response;
            }
            else
            {
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
                response.Dispose();
            }
        }

        Assert.NotNull(rejected);
        await AssertRateLimitProblemDetailsAsync(rejected!);
        rejected.Dispose();
    }

    [Fact]
    public async Task RefreshRateLimit_AllowsOneThousandRequestsInTestingThenRejectsTheNext()
    {
        using var factory = new BffApplicationFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            HandleCookies = false,
            AllowAutoRedirect = false
        });

        for (var attempt = 1; attempt <= 1_000; attempt++)
        {
            using var response = await client.PostAsJsonAsync("/api/v1/auth/refresh", new { });
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        using var rejected = await client.PostAsJsonAsync("/api/v1/auth/refresh", new { });
        await AssertRateLimitProblemDetailsAsync(rejected);
    }

    [Fact]
    public async Task RefreshRateLimit_UsesASeparatePartitionForEachClientIp()
    {
        using var factory = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        using var client = CreateHttpsClient(factory);

        for (var attempt = 1; attempt <= 30; attempt++)
        {
            using var response = await SendRefreshAsync(client, "198.51.100.10");
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        using var firstClientRejected = await SendRefreshAsync(client, "198.51.100.10");
        await AssertRateLimitProblemDetailsAsync(firstClientRejected);

        using var secondClientResponse = await SendRefreshAsync(client, "198.51.100.11");
        Assert.Equal(HttpStatusCode.Unauthorized, secondClientResponse.StatusCode);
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

    private static async Task AssertRateLimitProblemDetailsAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(429, document.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("Too many requests", document.RootElement.GetProperty("title").GetString());
        Assert.Contains("Try again shortly", document.RootElement.GetProperty("detail").GetString());
    }

    private static Task<HttpResponseMessage> SendRefreshAsync(HttpClient client, string clientIp)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/refresh")
        {
            Content = JsonContent.Create(new { })
        };
        request.Headers.Add("X-Test-Client-IP", clientIp);
        return client.SendAsync(request);
    }
}
