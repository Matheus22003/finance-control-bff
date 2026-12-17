using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using FinanceControl.Bff.Auth;
using FinanceControl.Bff.Endpoints;
using FinanceControl.Bff.Persistence;
using FinanceControl.Bff.Provisioning;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FinanceControl.Bff.Tests;

public sealed class QaProvisioningTests
{
    [Fact]
    public async Task Invitation_ContainsNoPassword_AndPersistsOnlyVerifier()
    {
        using var factory = new BffApplicationFactory("QA");
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<QaProvisioner>().ProvisionAsync();
        var message = Assert.Single(scope.ServiceProvider.GetRequiredService<TestEmailSender>().Messages);
        var invitation = ExtractInvitation(message.HtmlBody);
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = (await userManager.FindByIdAsync(invitation.UserId.ToString()))!;
        Assert.False(user.EmailConfirmed);
        Assert.False(message.HtmlBody.Contains("senha inicial", StringComparison.OrdinalIgnoreCase));
        var stored = (await userManager.GetAuthenticationTokenAsync(user,
            QaProvisioner.InvitationProvider, QaProvisioner.InvitationName));
        Assert.NotNull(stored);
        Assert.False(stored.Contains(invitation.Token, StringComparison.Ordinal));
        Assert.True(JsonSerializer.Deserialize<QaInvitationVerifier>(stored)!.TokenHash ==
            QaProvisioner.HashToken(invitation.Token));
    }

    [Fact]
    public async Task ExplicitClaim_ConfirmsMailbox_CreatesSession_RejectsReplay()
    {
        using var factory = new BffApplicationFactory("QA");
        var invitation = await ProvisionAsync(factory);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
            { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
        var landing = await client.GetAsync("/api/v1/auth/qa-access");
        Assert.Equal(HttpStatusCode.OK, landing.StatusCode);
        Assert.True(landing.Headers.CacheControl!.NoStore);
        await using (var before = factory.Services.CreateAsyncScope())
        {
            var db = before.ServiceProvider.GetRequiredService<BffDbContext>();
            Assert.False((await db.Users.SingleAsync(x => x.Id == invitation.UserId)).EmailConfirmed);
            Assert.Empty(await db.UserSessions.Where(x => x.UserId == invitation.UserId).ToArrayAsync());
        }
        using var claim = await ClaimAsync(client, invitation);
        Assert.Equal(HttpStatusCode.OK, claim.StatusCode);
        Assert.Contains(claim.Headers.GetValues("Set-Cookie"), cookie =>
            cookie.Contains("httponly", StringComparison.OrdinalIgnoreCase) &&
            cookie.Contains("secure", StringComparison.OrdinalIgnoreCase));
        await using (var after = factory.Services.CreateAsyncScope())
        {
            var db = after.ServiceProvider.GetRequiredService<BffDbContext>();
            Assert.True((await db.Users.SingleAsync(x => x.Id == invitation.UserId)).EmailConfirmed);
            Assert.Single(await db.UserSessions.Where(x => x.UserId == invitation.UserId).ToArrayAsync());
        }
        using var replay = await ClaimAsync(client, invitation);
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        Assert.False(replay.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task LandingPage_UsesPrivateHeaders_AndRedirectsToDashboardAfterClaim()
    {
        using var factory = new BffApplicationFactory("QA");
        var invitation = await ProvisionAsync(factory);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/api/v1/auth/qa-access");
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
        Assert.Contains("location.replace('/dashboard')", html, StringComparison.Ordinal);
        Assert.DoesNotContain(invitation.Token, html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExpiredInvitation_DoesNotConfirmOrCreateSession()
    {
        using var factory = new BffApplicationFactory("QA");
        var invitation = await ProvisionAsync(factory);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var manager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = (await manager.FindByIdAsync(invitation.UserId.ToString()))!;
            var expired = new QaInvitationVerifier("synthetic-expiry-test",
                QaProvisioner.HashToken(invitation.Token), DateTimeOffset.UtcNow.AddMinutes(-1));
            await manager.SetAuthenticationTokenAsync(user, QaProvisioner.InvitationProvider,
                QaProvisioner.InvitationName, JsonSerializer.Serialize(expired));
        }
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
            { BaseAddress = new Uri("https://localhost") });
        using var response = await ClaimAsync(client, invitation);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertUnclaimedAsync(factory, invitation.UserId);
    }

    [Theory]
    [InlineData("wrong-token")]
    [InlineData("wrong-user")]
    [InlineData("wrong-origin")]
    public async Task InvalidClaim_DoesNotConsumeTheValidInvitation(string scenario)
    {
        using var factory = new BffApplicationFactory("QA");
        var invitation = await ProvisionAsync(factory);
        var invalid = scenario switch
        {
            "wrong-token" => invitation with { Token = new string('x', 43) },
            "wrong-user" => invitation with { UserId = Guid.NewGuid() },
            _ => invitation
        };
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
            { BaseAddress = new Uri("https://localhost") });
        using var rejected = await ClaimAsync(client, invalid,
            scenario == "wrong-origin" ? "https://other.invalid" : "https://localhost");
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        await AssertUnclaimedAsync(factory, invitation.UserId);
        using var valid = await ClaimAsync(client, invitation);
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
    }

    [Fact]
    public async Task DuplicateProvisioning_DoesNotSendAnotherInvitation()
    {
        using var factory = new BffApplicationFactory("QA");
        await ProvisionAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scope.ServiceProvider.GetRequiredService<QaProvisioner>().ProvisionAsync());
        Assert.Single(scope.ServiceProvider.GetRequiredService<TestEmailSender>().Messages);
    }

    [Fact]
    public async Task UncertainSubmission_PreservesIdentity_AndPreventsBlindRetry()
    {
        using var factory = new BffApplicationFactory("QA");
        await using var scope = factory.Services.CreateAsyncScope();
        var sender = scope.ServiceProvider.GetRequiredService<TestEmailSender>();
        sender.FailingRecipient = "qa2@test.com";
        var provisioner = scope.ServiceProvider.GetRequiredService<QaProvisioner>();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => provisioner.ProvisionAsync());
        Assert.Contains("uncertain", failure.Message, StringComparison.Ordinal);
        var db = scope.ServiceProvider.GetRequiredService<BffDbContext>();
        Assert.False((await db.Users.SingleAsync(x => x.Email == "qa2@test.com")).EmailConfirmed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => provisioner.ProvisionAsync());
    }

    [Fact]
    public async Task OutsideQa_NoProvisioningAndNoClaimRoutes()
    {
        using var factory = new BffApplicationFactory();
        using var client = factory.CreateClient();
        await using var scope = factory.Services.CreateAsyncScope();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scope.ServiceProvider.GetRequiredService<QaProvisioner>().ProvisionAsync());
        var routes = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>();
        Assert.DoesNotContain(routes, route => route.RoutePattern.RawText?.Contains("qa-access") == true);
    }

    [Fact]
    public void QaProvisioningDisabled_StartsWithoutQaTargetOrPublicUrl()
    {
        using var factory = new BffApplicationFactory("Testing", omitQaProvisioningValues: true);

        var routes = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>();

        Assert.DoesNotContain(routes, route => route.RoutePattern.RawText?.Contains("qa-access") == true);
    }

    [Theory]
    [InlineData("http://qa.test")]
    [InlineData("https://qa.test/claim")]
    [InlineData("https://qa.test/?next=/dashboard")]
    [InlineData("https://user:password@qa.test")]
    public void PublicBaseUrl_RejectsNonOriginValues(string value)
    {
        var options = new QaProvisioningOptions { PublicBaseUrl = value };

        Assert.False(options.HasValidPublicBaseUrl);
    }

    private static async Task<QaAccessRequest> ProvisionAsync(BffApplicationFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<QaProvisioner>().ProvisionAsync();
        var message = Assert.Single(scope.ServiceProvider.GetRequiredService<TestEmailSender>().Messages);
        return ExtractInvitation(message.HtmlBody);
    }

    private static QaAccessRequest ExtractInvitation(string html)
    {
        var match = Regex.Match(html, "href=\"(?<link>[^\"]+)\"");
        Assert.True(match.Success);
        var link = new Uri(WebUtility.HtmlDecode(match.Groups["link"].Value));
        Assert.Empty(link.Query);
        var fragment = QueryHelpers.ParseQuery(link.Fragment.TrimStart('#'));
        return new QaAccessRequest(Guid.Parse(fragment["userId"].Single()!), fragment["token"].Single()!);
    }

    private static Task<HttpResponseMessage> ClaimAsync(HttpClient client, QaAccessRequest invitation,
        string origin = "https://localhost")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/qa-access/claim")
            { Content = JsonContent.Create(invitation) };
        request.Headers.Add("Origin", origin);
        return client.SendAsync(request);
    }

    private static async Task AssertUnclaimedAsync(BffApplicationFactory factory, Guid id)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BffDbContext>();
        Assert.False((await db.Users.SingleAsync(x => x.Id == id)).EmailConfirmed);
        Assert.Empty(await db.UserSessions.Where(x => x.UserId == id).ToArrayAsync());
    }
}
