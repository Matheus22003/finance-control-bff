using System.Net;
using System.Net.Http.Json;
using FinanceControl.Bff.Auth;
using FinanceControl.Bff.Contracts.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace FinanceControl.Bff.Tests;

public sealed class ReverseProxyTests
{
    [Theory]
    [InlineData("10.211.240.5", "https", true)]
    [InlineData("::ffff:10.211.240.5", "https", true)]
    [InlineData("10.211.240.5", "http", false)]
    [InlineData("10.211.240.6", "https", false)]
    [InlineData("127.0.0.1", "https", false)]
    [InlineData("10.211.240.5", "http, https", true)]
    [InlineData("10.211.240.5", "https, http", false)]
    public async Task Login_UsesProtocolOnlyFromConfiguredImmediatePeer(
        string peer, string forwardedProtocol, bool expectedSecure)
    {
        using var original = new BffApplicationFactory("Testing", enableTestClientIpHeader: true);
        using var factory = ConfigurePeer(original);
        using var client = CreateClient(factory, peer, forwardedProtocol);
        using var response = await Login(client);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertCookie(response, expectedSecure);
        var options = factory.Services.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;
        Assert.Equal(1, options.ForwardLimit);
        Assert.Empty(options.KnownIPNetworks);
        Assert.Equal(IPAddress.Parse("10.211.240.5"), Assert.Single(options.KnownProxies));
    }

    [Fact]
    public async Task TrustedHttps_LoginRefreshAndLogoutEmitSecureCookies()
    {
        using var original = new BffApplicationFactory("Testing", enableTestClientIpHeader: true);
        using var factory = ConfigurePeer(original);
        using var client = CreateClient(factory, "10.211.240.5", "https");
        using var login = await Login(client);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var first = AssertCookie(login, true);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/refresh");
        request.Headers.Add("Cookie", $"{first.Name}={first.Value}");
        using var refresh = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);
        var successor = AssertCookie(refresh, true);
        Assert.NotEqual(first.Value, successor.Value);
        var session = await refresh.Content.ReadFromJsonAsync<LoginResponse>();
        Assert.NotNull(session);
        using var logoutRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/logout");
        logoutRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", session.AccessToken);
        logoutRequest.Headers.Add("Cookie", $"{successor.Name}={successor.Value}");
        using var logout = await client.SendAsync(logoutRequest);
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        AssertCookie(logout, true);
    }

    [Theory]
    [InlineData("edge.internal")]
    [InlineData("10.211.240.0/24")]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("")]
    [InlineData("10.211.240.5 ")]
    [InlineData("10.1")]
    public void InvalidTrustConfigurationRefuses(string address)
    {
        var configuration = Config(new() { ["ReverseProxy:KnownProxies:0"] = address });
        Assert.Throws<InvalidOperationException>(() =>
            ReverseProxyConfiguration.Configure(configuration, new ForwardedHeadersOptions()));
    }

    [Fact]
    public void GlobalForwardingSwitchRefusesEvenWithExplicitPeer()
    {
        var configuration = Config(new()
        {
            ["ReverseProxy:KnownProxies:0"] = "10.211.240.5",
            ["ASPNETCORE_FORWARDEDHEADERS_ENABLED"] = "true"
        });
        Assert.Throws<InvalidOperationException>(() =>
            ReverseProxyConfiguration.Configure(configuration, new ForwardedHeadersOptions()));
    }

    [Fact]
    public void AbsentConfigurationPreservesLoopbackDefaultsAndOneHop()
    {
        var options = new ForwardedHeadersOptions();
        var proxies = options.KnownProxies.ToArray();
        var networks = options.KnownIPNetworks.ToArray();
        ReverseProxyConfiguration.Configure(Config(new()), options);
        Assert.Equal(proxies, options.KnownProxies);
        Assert.Equal(networks, options.KnownIPNetworks);
        Assert.Equal(1, options.ForwardLimit);
    }

    private static IConfiguration Config(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private static WebApplicationFactory<Program> ConfigurePeer(BffApplicationFactory original) =>
        original.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ReverseProxy:KnownProxies:0"] = "10.211.240.5"
            })));

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory, string peer, string protocol)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("http://localhost"), HandleCookies = false, AllowAutoRedirect = false
        });
        client.DefaultRequestHeaders.Add("X-Test-Client-IP", peer);
        client.DefaultRequestHeaders.Add("X-Forwarded-Proto", protocol);
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "198.51.100.10, 203.0.113.10");
        return client;
    }

    private static Task<HttpResponseMessage> Login(HttpClient client) =>
        client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email = BffApplicationFactory.DemoEmail, password = BffApplicationFactory.DemoPassword
        });

    private static SetCookieHeaderValue AssertCookie(HttpResponseMessage response, bool secure)
    {
        var cookie = Assert.Single(SetCookieHeaderValue.ParseList(
            response.Headers.GetValues("Set-Cookie").ToList()),
            value => value.Name == "finance_control_refresh");
        Assert.Equal(secure, cookie.Secure);
        Assert.True(cookie.HttpOnly);
        Assert.Equal(Microsoft.Net.Http.Headers.SameSiteMode.Strict, cookie.SameSite);
        Assert.Equal("/api/v1/auth", cookie.Path.ToString());
        return cookie;
    }
}
