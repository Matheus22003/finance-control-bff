using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FinanceControl.Bff.Auth;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace FinanceControl.Bff.Tests;

// End-to-end proof that the BFF partitions rate limits by the real client IP behind the trusted
// edge proxy (Caddy), and only behind it. The peer address is injected by the existing test-only
// filter (X-Test-Client-IP), the same way ReverseProxyTests does; nothing here exists in the product.
public sealed class RealClientIpRateLimitTests
{
    private const string TrustedProxy = "10.211.240.5";
    private const string ClientA = "198.51.100.10";
    private const string ClientB = "198.51.100.11";
    private const string UntrustedPeer = "203.0.113.77";

    [Fact]
    public async Task AuthRefresh_DifferentForwardedClientsFromTheTrustedProxyUseSeparateBuckets()
    {
        using var original = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        using var factory = ConfigurePeer(original);
        using var client = CreateClient(factory);

        for (var attempt = 1; attempt <= 30; attempt++)
        {
            using var response = await SendAsync(client, HttpMethod.Post, "/api/v1/auth/refresh", TrustedProxy, ClientA);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        using var exhausted = await SendAsync(client, HttpMethod.Post, "/api/v1/auth/refresh", TrustedProxy, ClientA);
        await AssertRateLimitProblemDetailsAsync(exhausted);

        // A second real client behind the same proxy is not affected by the first one's bucket.
        using var otherClient = await SendAsync(client, HttpMethod.Post, "/api/v1/auth/refresh", TrustedProxy, ClientB);
        Assert.Equal(HttpStatusCode.Unauthorized, otherClient.StatusCode);
    }

    [Fact]
    public async Task AuthSensitive_SameForwardedClientSharesOneBucketAndIsRejectedOnTheEleventhRequest()
    {
        using var original = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        using var factory = ConfigurePeer(original);
        using var client = CreateClient(factory);

        for (var attempt = 1; attempt <= 10; attempt++)
        {
            using var response = await ForgotPasswordAsync(client, TrustedProxy, ClientA, $"user-{attempt}@example.com");
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }

        using var rejected = await ForgotPasswordAsync(client, TrustedProxy, ClientA, "user-11@example.com");
        await AssertRateLimitProblemDetailsAsync(rejected);

        using var otherClient = await ForgotPasswordAsync(client, TrustedProxy, ClientB, "other@example.com");
        Assert.Equal(HttpStatusCode.Accepted, otherClient.StatusCode);
    }

    [Fact]
    public async Task ForgedForwardedFor_FromAnUntrustedPeerDoesNotEscapeItsOwnBucket()
    {
        using var original = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        using var factory = ConfigurePeer(original);
        using var client = CreateClient(factory);

        // Each request claims a different client IP; if the header were trusted, every one would
        // open a fresh bucket and none would ever be limited. The peer itself is the only valid key,
        // so the 31st request is rejected by the 30/min refresh policy.
        for (var attempt = 1; attempt <= 30; attempt++)
        {
            using var response = await SendAsync(client, HttpMethod.Post, "/api/v1/auth/refresh",
                UntrustedPeer, $"198.51.100.{attempt}");
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        using var rejected = await SendAsync(client, HttpMethod.Post, "/api/v1/auth/refresh",
            UntrustedPeer, "198.51.100.200");
        await AssertRateLimitProblemDetailsAsync(rejected);
    }

    [Fact]
    public async Task ForgedForwardedFor_FromAnUntrustedPeerDoesNotConsumeATrustedClientsBucket()
    {
        using var original = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        using var factory = ConfigurePeer(original);
        using var client = CreateClient(factory);

        // An untrusted peer spends its own bucket while naming the trusted client's IP in the header.
        for (var attempt = 1; attempt <= 10; attempt++)
        {
            using var forged = await ForgotPasswordAsync(client, UntrustedPeer, ClientA, "attacker@example.com");
            Assert.Equal(HttpStatusCode.Accepted, forged.StatusCode);
        }
        using var untrustedLimited = await ForgotPasswordAsync(client, UntrustedPeer, ClientA, "attacker@example.com");
        await AssertRateLimitProblemDetailsAsync(untrustedLimited);

        // The trusted client, coming through the configured proxy, still has its full allowance.
        for (var attempt = 1; attempt <= 10; attempt++)
        {
            using var real = await ForgotPasswordAsync(client, TrustedProxy, ClientA, "real@example.com");
            Assert.Equal(HttpStatusCode.Accepted, real.StatusCode);
        }
        using var realLimited = await ForgotPasswordAsync(client, TrustedProxy, ClientA, "real@example.com");
        await AssertRateLimitProblemDetailsAsync(realLimited);
    }

    [Fact]
    public async Task ForwardedListFromTheTrustedProxy_IsAnchoredAtTheRightMostEntry()
    {
        using var original = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        using var factory = ConfigurePeer(original);
        using var client = CreateClient(factory);

        for (var attempt = 1; attempt <= 30; attempt++)
        {
            using var response = await SendAsync(client, HttpMethod.Post, "/api/v1/auth/refresh", TrustedProxy, ClientA);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        // A left-hand entry that the client could have written does not open a new bucket:
        // only the right-most address, the one the trusted proxy saw, is the partition key.
        using var withLeftNoise = await SendAsync(client, HttpMethod.Post, "/api/v1/auth/refresh",
            TrustedProxy, $"203.0.113.9, {ClientA}");
        await AssertRateLimitProblemDetailsAsync(withLeftNoise);

        // And another client behind the same proxy is still free.
        using var otherClient = await SendAsync(client, HttpMethod.Post, "/api/v1/auth/refresh", TrustedProxy, ClientB);
        Assert.Equal(HttpStatusCode.Unauthorized, otherClient.StatusCode);
    }

    [Fact]
    public async Task IPv4MappedForwardedAddress_CountsInTheSameBucketAsThePlainIPv4Address()
    {
        using var original = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        using var factory = ConfigurePeer(original);
        using var client = CreateClient(factory);

        for (var attempt = 1; attempt <= 30; attempt++)
        {
            using var response = await SendAsync(client, HttpMethod.Post, "/api/v1/auth/refresh", TrustedProxy, ClientA);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        // Same client, written in IPv4-mapped IPv6 form: it must hit the same bucket, not a new one.
        using var mapped = await SendAsync(client, HttpMethod.Post, "/api/v1/auth/refresh", TrustedProxy, $"::ffff:{ClientA}");
        await AssertRateLimitProblemDetailsAsync(mapped);

        using var otherClient = await SendAsync(client, HttpMethod.Post, "/api/v1/auth/refresh", TrustedProxy, ClientB);
        Assert.Equal(HttpStatusCode.Unauthorized, otherClient.StatusCode);
    }

    [Fact]
    public async Task ForgotPassword_KnownConfirmedAccountAndUnknownAddressGetTheSameNeutral202()
    {
        using var original = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        using var factory = ConfigurePeer(original);
        using var client = CreateClient(factory);

        using var known = await ForgotPasswordAsync(client, TrustedProxy, ClientA, BffApplicationFactory.DemoEmail);
        using var unknown = await ForgotPasswordAsync(client, TrustedProxy, ClientA, $"nobody-{Guid.NewGuid():N}@example.com");

        Assert.Equal(HttpStatusCode.Accepted, known.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, unknown.StatusCode);
        Assert.Equal(string.Empty, await known.Content.ReadAsStringAsync());
        Assert.Equal(string.Empty, await unknown.Content.ReadAsStringAsync());
        Assert.Equal(known.Content.Headers.ContentType?.MediaType, unknown.Content.Headers.ContentType?.MediaType);
    }

    private static (Guid UserId, string Token) ExtractSecurityLink(string htmlBody)
    {
        var match = System.Text.RegularExpressions.Regex.Match(htmlBody, "href=\"(?<link>[^\"]+)\"");
        Assert.True(match.Success);
        var link = Uri.UnescapeDataString(match.Groups["link"].Value);
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(link).Query);
        return (Guid.Parse(query["userId"].Single()!), query["token"].Single()!);
    }

    [Theory]
    [InlineData("198.51.100.10", "198.51.100.10")]
    [InlineData("::ffff:198.51.100.10", "198.51.100.10")]
    [InlineData("2001:db8::10", "2001:db8::10")]
    [InlineData("2001:DB8:0:0::10", "2001:db8::10")]
    public void PartitionKey_FoldsIPv4MappedAddresses(string address, string expected)
    {
        Assert.Equal(expected, ClientIp.PartitionKey(IPAddress.Parse(address)));
    }

    [Fact]
    public void PartitionKey_KeepsMissingAddressAsUnknown()
    {
        Assert.Equal("unknown", ClientIp.PartitionKey(null));
    }

    private static WebApplicationFactory<Program> ConfigurePeer(BffApplicationFactory original) =>
        original.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ReverseProxy:KnownProxies:0"] = TrustedProxy
            })));

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = false,
            AllowAutoRedirect = false
        });
        return client;
    }

    private static Task<HttpResponseMessage> SendAsync(
        HttpClient client, HttpMethod method, string path, string peer, string forwardedFor)
    {
        var request = new HttpRequestMessage(method, path)
        {
            Content = method == HttpMethod.Post ? JsonContent.Create(new { }) : null
        };
        request.Headers.Add("X-Test-Client-IP", peer);
        request.Headers.Add("X-Forwarded-For", forwardedFor);
        return client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> ForgotPasswordAsync(
        HttpClient client, string peer, string forwardedFor, string email)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/forgot-password")
        {
            Content = JsonContent.Create(new { email })
        };
        request.Headers.Add("X-Test-Client-IP", peer);
        request.Headers.Add("X-Forwarded-For", forwardedFor);
        return client.SendAsync(request);
    }

    private static async Task AssertRateLimitProblemDetailsAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(429, document.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("Too many requests", document.RootElement.GetProperty("title").GetString());
    }
}
