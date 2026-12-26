using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FinanceControl.Bff.Auth;
using FinanceControl.Bff.Contracts.Auth;
using FinanceControl.Bff.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Net.Http.Headers;

namespace FinanceControl.Bff.Tests;

// UX-020: a rotation committed without its Set-Cookie reaching the browser leaves the
// browser holding the immediate predecessor. Inside the configured grace window the BFF
// rotates that active successor forward instead of revoking the family (conditions in
// PARECER-UX020-DIAGNOSTICO-E-DESENHO-20261225.md, section 3.2).
public sealed class RefreshReuseGraceTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 26, 0, 0, 0, TimeSpan.Zero);
    private const string InvalidSessionDetail = "The refresh session is missing, expired, revoked, or invalid.";

    [Fact]
    public async Task ImmediatePredecessorInsideGraceWindow_RotatesForwardAndKeepsFamilyAlive()
    {
        using var host = CreateHost();
        var (login, c0) = await LoginAsync(host.Client);
        var id0 = SessionId(login.AccessToken);

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        using var first = await RefreshAsync(host.Client, c0);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var c1 = CookiePair(SingleRefreshCookie(first));
        var l1 = await ReadLoginAsync(first);
        var id1 = SessionId(l1.AccessToken);
        Assert.NotEqual(id0, id1);
        Assert.NotEqual(c0, c1);

        // The Set-Cookie of this rotation is "lost": the browser keeps presenting c0.
        host.Clock.Advance(TimeSpan.FromSeconds(2));
        using var grace = await RefreshAsync(host.Client, c0);
        Assert.Equal(HttpStatusCode.OK, grace.StatusCode);
        var graceCookie = SingleRefreshCookie(grace);
        AssertCookieAttributes(graceCookie, secure: true);
        var c2 = CookiePair(graceCookie);
        var l2 = await ReadLoginAsync(grace);
        var id2 = SessionId(l2.AccessToken);
        Assert.NotEqual(c1, c2);
        Assert.NotEqual(c0, c2);
        Assert.NotEqual(id1, id2);
        Assert.NotEqual(id0, id2);

        var sessions = await SessionsAsync(host);
        var familyId = Assert.Single(sessions.Select(session => session.FamilyId).Distinct());
        Assert.Equal(3, sessions.Count);
        var predecessor = sessions.Single(session => session.Id == id0);
        var successor = sessions.Single(session => session.Id == id1);
        var active = sessions.Single(session => session.Id == id2);
        Assert.Equal(Start.AddSeconds(1), predecessor.RevokedAt);
        Assert.Equal(id1, predecessor.ReplacedBySessionId);
        Assert.Equal(Start.AddSeconds(3), successor.RevokedAt);
        Assert.Equal(Start.AddSeconds(3), successor.LastUsedAt);
        Assert.Equal(id2, successor.ReplacedBySessionId);
        Assert.Equal(familyId, active.FamilyId);
        Assert.Null(active.RevokedAt);
        Assert.Equal(Start.AddSeconds(3), active.CreatedAt);
        Assert.Equal(Start.AddSeconds(3).AddDays(30), active.ExpiresAt);
        Assert.Equal(id2, Assert.Single(sessions, session => session.RevokedAt is null).Id);

        // The browser leaves the full load with a working access token and refresh cookie.
        using var sessionsRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/sessions");
        sessionsRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", l2.AccessToken);
        using var sessionsResponse = await host.Client.SendAsync(sessionsRequest);
        Assert.Equal(HttpStatusCode.OK, sessionsResponse.StatusCode);
        var listed = await sessionsResponse.Content.ReadFromJsonAsync<IReadOnlyList<SessionResponse>>();
        var current = Assert.Single(listed!);
        Assert.Equal(id2, current.Id);
        Assert.True(current.IsCurrent);

        // The next full load rotates normally with the new cookie and stays in the family.
        host.Clock.Advance(TimeSpan.FromSeconds(60));
        using var nextLoad = await RefreshAsync(host.Client, c2);
        Assert.Equal(HttpStatusCode.OK, nextLoad.StatusCode);
        var l3 = await ReadLoginAsync(nextLoad);
        var id3 = SessionId(l3.AccessToken);
        sessions = await SessionsAsync(host);
        Assert.Equal(4, sessions.Count);
        Assert.Equal(familyId, Assert.Single(sessions.Select(session => session.FamilyId).Distinct()));
        Assert.Equal(id3, Assert.Single(sessions, session => session.RevokedAt is null).Id);
        Assert.Equal(id3, sessions.Single(session => session.Id == id2).ReplacedBySessionId);
    }

    [Fact]
    public async Task GraceRotation_ReturnsSameResponseShapeAndCookieAttributesAsNormalRotation()
    {
        using var host = CreateHost();
        var (_, c0) = await LoginAsync(host.Client);

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        using var normal = await RefreshAsync(host.Client, c0);
        Assert.Equal(HttpStatusCode.OK, normal.StatusCode);
        var normalCookie = SingleRefreshCookie(normal);
        var normalBody = await normal.Content.ReadAsStringAsync();

        host.Clock.Advance(TimeSpan.FromSeconds(2));
        using var grace = await RefreshAsync(host.Client, c0);
        Assert.Equal(HttpStatusCode.OK, grace.StatusCode);
        var graceCookie = SingleRefreshCookie(grace);
        var graceBody = await grace.Content.ReadAsStringAsync();

        Assert.Equal(normal.StatusCode, grace.StatusCode);
        Assert.Equal(normal.Content.Headers.ContentType?.MediaType, grace.Content.Headers.ContentType?.MediaType);
        Assert.Equal("application/json", grace.Content.Headers.ContentType?.MediaType);
        Assert.Equal(PropertyNames(normalBody), PropertyNames(graceBody));

        using var normalJson = JsonDocument.Parse(normalBody);
        using var graceJson = JsonDocument.Parse(graceBody);
        Assert.Equal(
            PropertyNames(normalJson.RootElement.GetProperty("user").GetRawText()),
            PropertyNames(graceJson.RootElement.GetProperty("user").GetRawText()));
        Assert.Equal("Bearer", graceJson.RootElement.GetProperty("tokenType").GetString());
        Assert.False(string.IsNullOrWhiteSpace(graceJson.RootElement.GetProperty("accessToken").GetString()));
        Assert.Equal(
            normalJson.RootElement.GetProperty("user").GetProperty("email").GetString(),
            graceJson.RootElement.GetProperty("user").GetProperty("email").GetString());

        Assert.Equal(normalCookie.Name, graceCookie.Name);
        Assert.Equal(normalCookie.Path, graceCookie.Path);
        Assert.Equal(normalCookie.SameSite, graceCookie.SameSite);
        Assert.Equal(normalCookie.HttpOnly, graceCookie.HttpOnly);
        Assert.Equal(normalCookie.Secure, graceCookie.Secure);
        Assert.NotNull(normalCookie.Expires);
        Assert.NotNull(graceCookie.Expires);
        AssertCookieAttributes(graceCookie, secure: true);
    }

    [Fact]
    public async Task ImmediatePredecessorAtWindowBoundary_IsStillTolerated()
    {
        using var host = CreateHost();
        var (login, c0) = await LoginAsync(host.Client);
        var id0 = SessionId(login.AccessToken);

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        using var first = await RefreshAsync(host.Client, c0);
        first.EnsureSuccessStatusCode();
        var id1 = SessionId((await ReadLoginAsync(first)).AccessToken);

        host.Clock.Advance(TimeSpan.FromSeconds(10));
        using var grace = await RefreshAsync(host.Client, c0);
        Assert.Equal(HttpStatusCode.OK, grace.StatusCode);
        var id2 = SessionId((await ReadLoginAsync(grace)).AccessToken);
        var sessions = await SessionsAsync(host);
        Assert.Equal(id2, Assert.Single(sessions, session => session.RevokedAt is null).Id);
        Assert.Equal(id2, sessions.Single(session => session.Id == id1).ReplacedBySessionId);
        Assert.Equal(id1, sessions.Single(session => session.Id == id0).ReplacedBySessionId);
    }

    [Fact]
    public async Task ImmediatePredecessorPastWindow_RevokesFamilyDeletesCookieAndReturns401()
    {
        using var host = CreateHost();
        var (login, c0) = await LoginAsync(host.Client);
        var id0 = SessionId(login.AccessToken);

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        using var first = await RefreshAsync(host.Client, c0);
        first.EnsureSuccessStatusCode();
        var c1 = CookiePair(SingleRefreshCookie(first));
        var id1 = SessionId((await ReadLoginAsync(first)).AccessToken);

        host.Clock.Advance(TimeSpan.FromSeconds(10) + TimeSpan.FromMilliseconds(1));
        using var replay = await RefreshAsync(host.Client, c0);
        await AssertInvalidSessionAsync(replay);
        AssertDeletedRefreshCookie(replay);

        var sessions = await SessionsAsync(host);
        Assert.All(sessions, session => Assert.NotNull(session.RevokedAt));
        Assert.Equal(Start.AddSeconds(11).AddMilliseconds(1), sessions.Single(session => session.Id == id1).RevokedAt);
        Assert.Equal(id1, sessions.Single(session => session.Id == id0).ReplacedBySessionId);

        using var family = await RefreshAsync(host.Client, c1);
        await AssertInvalidSessionAsync(family);
        AssertDeletedRefreshCookie(family);
    }

    [Fact]
    public async Task SecondReplayOfSamePredecessor_RevokesFamilyAndReturns401()
    {
        using var host = CreateHost();
        var (_, c0) = await LoginAsync(host.Client);

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        using var first = await RefreshAsync(host.Client, c0);
        first.EnsureSuccessStatusCode();
        var id1 = SessionId((await ReadLoginAsync(first)).AccessToken);

        host.Clock.Advance(TimeSpan.FromSeconds(2));
        using var grace = await RefreshAsync(host.Client, c0);
        grace.EnsureSuccessStatusCode();
        var c2 = CookiePair(SingleRefreshCookie(grace));
        var id2 = SessionId((await ReadLoginAsync(grace)).AccessToken);

        // One grace rotation per predecessor: the same old cookie again is a replay.
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        using var secondReplay = await RefreshAsync(host.Client, c0);
        await AssertInvalidSessionAsync(secondReplay);
        AssertDeletedRefreshCookie(secondReplay);

        var sessions = await SessionsAsync(host);
        Assert.Equal(3, sessions.Count);
        Assert.All(sessions, session => Assert.NotNull(session.RevokedAt));
        Assert.Equal(id2, sessions.Single(session => session.Id == id1).ReplacedBySessionId);

        using var rotatedCookie = await RefreshAsync(host.Client, c2);
        await AssertInvalidSessionAsync(rotatedCookie);
    }

    [Fact]
    public async Task OlderAncestorInsideWindow_RevokesFamilyAndReturns401()
    {
        using var host = CreateHost();
        var (_, c0) = await LoginAsync(host.Client);

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        using var first = await RefreshAsync(host.Client, c0);
        first.EnsureSuccessStatusCode();
        var c1 = CookiePair(SingleRefreshCookie(first));

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        using var second = await RefreshAsync(host.Client, c1);
        second.EnsureSuccessStatusCode();
        var c2 = CookiePair(SingleRefreshCookie(second));
        var id2 = SessionId((await ReadLoginAsync(second)).AccessToken);

        // c0 is not the immediate predecessor of the active session (c1 is), even inside the window.
        using var ancestorReplay = await RefreshAsync(host.Client, c0);
        await AssertInvalidSessionAsync(ancestorReplay);
        AssertDeletedRefreshCookie(ancestorReplay);

        var sessions = await SessionsAsync(host);
        Assert.All(sessions, session => Assert.NotNull(session.RevokedAt));
        Assert.NotNull(sessions.Single(session => session.Id == id2).RevokedAt);

        using var family = await RefreshAsync(host.Client, c2);
        await AssertInvalidSessionAsync(family);
    }

    [Fact]
    public async Task UnknownToken_Returns401WithoutRevokingAnyFamilyAndWithoutOracle()
    {
        using var host = CreateHost();
        var (_, c0) = await LoginAsync(host.Client);

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        using var unknown = await RefreshAsync(host.Client, $"unknown-{Guid.NewGuid():N}");
        var unknownProblem = await AssertInvalidSessionAsync(unknown);
        Assert.False(unknown.Headers.Contains("Set-Cookie"));

        var sessions = await SessionsAsync(host);
        var active = Assert.Single(sessions);
        Assert.Null(active.RevokedAt);

        // The legitimate family is untouched by someone else's random cookie.
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        using var stillWorks = await RefreshAsync(host.Client, c0);
        Assert.Equal(HttpStatusCode.OK, stillWorks.StatusCode);

        // A revoked predecessor outside the window gets the exact same error as a random token.
        host.Clock.Advance(TimeSpan.FromSeconds(11));
        using var replay = await RefreshAsync(host.Client, c0);
        var replayProblem = await AssertInvalidSessionAsync(replay);
        Assert.Equal(unknownProblem, replayProblem);
    }

    [Fact]
    public async Task NormalRotation_RemainsSingleUseAndRejectsReplayOutsideWindow()
    {
        using var host = CreateHost();
        var (_, c0) = await LoginAsync(host.Client);

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        using var first = await RefreshAsync(host.Client, c0);
        first.EnsureSuccessStatusCode();
        var c1 = CookiePair(SingleRefreshCookie(first));
        var id1 = SessionId((await ReadLoginAsync(first)).AccessToken);

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        using var second = await RefreshAsync(host.Client, c1);
        second.EnsureSuccessStatusCode();
        var c2 = CookiePair(SingleRefreshCookie(second));
        var id2 = SessionId((await ReadLoginAsync(second)).AccessToken);

        Assert.Equal(3, new[] { c0, c1, c2 }.Distinct().Count());
        var sessions = await SessionsAsync(host);
        Assert.Equal(3, sessions.Count);
        Assert.Equal(id2, Assert.Single(sessions, session => session.RevokedAt is null).Id);
        Assert.Equal(Start.AddSeconds(1), sessions.Single(session => session.ReplacedBySessionId == id1).RevokedAt);
        Assert.Equal(Start.AddSeconds(2), sessions.Single(session => session.ReplacedBySessionId == id2).RevokedAt);

        host.Clock.Advance(TimeSpan.FromSeconds(11));
        using var replay = await RefreshAsync(host.Client, c1);
        await AssertInvalidSessionAsync(replay);
        var afterReplay = await SessionsAsync(host);
        Assert.All(afterReplay, session => Assert.NotNull(session.RevokedAt));

        using var family = await RefreshAsync(host.Client, c2);
        await AssertInvalidSessionAsync(family);
    }

    [Fact]
    public async Task PredecessorAfterLogout_Returns401AndLeavesNoActiveSession()
    {
        using var host = CreateHost();
        var (_, c0) = await LoginAsync(host.Client);

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        using var first = await RefreshAsync(host.Client, c0);
        first.EnsureSuccessStatusCode();
        var c1 = CookiePair(SingleRefreshCookie(first));
        var l1 = await ReadLoginAsync(first);
        var id1 = SessionId(l1.AccessToken);

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        using var logout = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/logout");
        logout.Headers.Authorization = new AuthenticationHeaderValue("Bearer", l1.AccessToken);
        logout.Headers.Add("Cookie", c1);
        using var logoutResponse = await host.Client.SendAsync(logout);
        Assert.Equal(HttpStatusCode.NoContent, logoutResponse.StatusCode);
        AssertDeletedRefreshCookie(logoutResponse);

        var afterLogout = await SessionsAsync(host);
        var loggedOut = afterLogout.Single(session => session.Id == id1);
        Assert.Equal(Start.AddSeconds(2), loggedOut.RevokedAt);
        Assert.Null(loggedOut.ReplacedBySessionId);

        // Logout revoked the active successor without a rotation: presenting the old cookie stays a 401.
        using var replay = await RefreshAsync(host.Client, c0);
        await AssertInvalidSessionAsync(replay);
        AssertDeletedRefreshCookie(replay);

        var sessions = await SessionsAsync(host);
        Assert.All(sessions, session => Assert.NotNull(session.RevokedAt));

        using var loggedOutCookie = await RefreshAsync(host.Client, c1);
        await AssertInvalidSessionAsync(loggedOutCookie);
    }

    [Fact]
    public async Task SuccessorRevokedByAdmin_InsideWindow_Returns401WithoutGrace()
    {
        using var host = CreateHost();
        var (_, c0) = await LoginAsync(host.Client);

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        using var first = await RefreshAsync(host.Client, c0);
        first.EnsureSuccessStatusCode();
        var l1 = await ReadLoginAsync(first);
        var id1 = SessionId(l1.AccessToken);

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        using var revoke = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/auth/sessions/{id1}");
        revoke.Headers.Authorization = new AuthenticationHeaderValue("Bearer", l1.AccessToken);
        using var revokeResponse = await host.Client.SendAsync(revoke);
        Assert.Equal(HttpStatusCode.NoContent, revokeResponse.StatusCode);

        var afterRevoke = await SessionsAsync(host);
        var revoked = afterRevoke.Single(session => session.Id == id1);
        Assert.Equal(Start.AddSeconds(2), revoked.RevokedAt);
        Assert.Null(revoked.ReplacedBySessionId);

        using var replay = await RefreshAsync(host.Client, c0);
        await AssertInvalidSessionAsync(replay);
        AssertDeletedRefreshCookie(replay);
        Assert.All(await SessionsAsync(host), session => Assert.NotNull(session.RevokedAt));
    }

    [Fact]
    public async Task SuccessorExpired_Returns401WithoutGrace()
    {
        using var host = CreateHost();
        var (_, c0) = await LoginAsync(host.Client);

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        using var first = await RefreshAsync(host.Client, c0);
        first.EnsureSuccessStatusCode();
        var c1 = CookiePair(SingleRefreshCookie(first));

        host.Clock.Advance(TimeSpan.FromDays(30));
        using var replay = await RefreshAsync(host.Client, c0);
        await AssertInvalidSessionAsync(replay);
        AssertDeletedRefreshCookie(replay);
        Assert.All(await SessionsAsync(host), session => Assert.NotNull(session.RevokedAt));

        using var expired = await RefreshAsync(host.Client, c1);
        await AssertInvalidSessionAsync(expired);
    }

    // QA Release observation O1: the grace eligibility must also reject an expired predecessor.
    [Fact]
    public async Task ExpiredPredecessor_InsideWindow_Returns401WithoutGraceAndRevokesFamily()
    {
        using var host = CreateHost();
        var (login, c0) = await LoginAsync(host.Client);
        var id0 = SessionId(login.AccessToken);

        // Rotate in the last second of the predecessor's 30-day life: the successor is still valid
        // and recent when the old cookie is presented, but the predecessor itself is already expired.
        host.Clock.Advance(TimeSpan.FromDays(30) - TimeSpan.FromSeconds(1));
        using var first = await RefreshAsync(host.Client, c0);
        first.EnsureSuccessStatusCode();
        var c1 = CookiePair(SingleRefreshCookie(first));
        var id1 = SessionId((await ReadLoginAsync(first)).AccessToken);

        // now = Start + 30 d + 1 s: predecessor expired 1 s ago; successor created 2 s ago (inside the 10 s window).
        host.Clock.Advance(TimeSpan.FromSeconds(2));
        using var replay = await RefreshAsync(host.Client, c0);
        await AssertInvalidSessionAsync(replay);
        AssertDeletedRefreshCookie(replay);

        var sessions = await SessionsAsync(host);
        Assert.Equal(2, sessions.Count);
        Assert.All(sessions, session => Assert.NotNull(session.RevokedAt));
        var predecessor = sessions.Single(session => session.Id == id0);
        var successor = sessions.Single(session => session.Id == id1);
        Assert.Equal(Start.AddDays(30), predecessor.ExpiresAt);
        Assert.Equal(Start.AddDays(30).AddSeconds(-1), predecessor.RevokedAt);
        Assert.Equal(id1, predecessor.ReplacedBySessionId);
        Assert.True(successor.ExpiresAt > Start.AddDays(30).AddSeconds(1));
        Assert.Equal(Start.AddDays(30).AddSeconds(1), successor.RevokedAt);
        Assert.Null(successor.ReplacedBySessionId);

        using var family = await RefreshAsync(host.Client, c1);
        await AssertInvalidSessionAsync(family);
    }

    [Fact]
    public async Task UnconfirmedEmail_InsideWindow_Returns401WithoutGraceRotation()
    {
        using var host = CreateHost();
        var (_, c0) = await LoginAsync(host.Client);

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        using var first = await RefreshAsync(host.Client, c0);
        first.EnsureSuccessStatusCode();
        var id1 = SessionId((await ReadLoginAsync(first)).AccessToken);

        await using (var scope = host.Factory.Services.CreateAsyncScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<BffDbContext>();
            var user = await dbContext.Users.SingleAsync(candidate => candidate.Email == BffApplicationFactory.DemoEmail);
            user.EmailConfirmed = false;
            await dbContext.SaveChangesAsync();
        }

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        using var replay = await RefreshAsync(host.Client, c0);
        await AssertInvalidSessionAsync(replay);
        AssertDeletedRefreshCookie(replay);

        // Same as before UX-020: the unconfirmed-email branch returns before any rotation.
        var sessions = await SessionsAsync(host);
        Assert.Equal(2, sessions.Count);
        Assert.Null(sessions.Single(session => session.Id == id1).RevokedAt);
    }

    [Fact]
    public async Task ChangePassword_InsideWindow_RevokesFamilyAndRejectsPredecessor()
    {
        using var host = CreateHost();
        var (_, c0) = await LoginAsync(host.Client);

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        using var first = await RefreshAsync(host.Client, c0);
        first.EnsureSuccessStatusCode();
        var c1 = CookiePair(SingleRefreshCookie(first));
        var l1 = await ReadLoginAsync(first);

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        using var change = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/change-password")
        {
            Content = JsonContent.Create(new
            {
                currentPassword = BffApplicationFactory.DemoPassword,
                newPassword = "ChangedPassword789!"
            })
        };
        change.Headers.Authorization = new AuthenticationHeaderValue("Bearer", l1.AccessToken);
        using var changed = await host.Client.SendAsync(change);
        Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        using var replay = await RefreshAsync(host.Client, c0);
        await AssertInvalidSessionAsync(replay);
        AssertDeletedRefreshCookie(replay);
        Assert.All(await SessionsAsync(host), session => Assert.NotNull(session.RevokedAt));

        using var oldCookie = await RefreshAsync(host.Client, c1);
        await AssertInvalidSessionAsync(oldCookie);
    }

    [Fact]
    public async Task GraceDisabledWhenWindowIsZero_KeepsCurrentBehavior()
    {
        using var host = CreateHost(graceSeconds: 0);
        var (_, c0) = await LoginAsync(host.Client);

        using var first = await RefreshAsync(host.Client, c0);
        first.EnsureSuccessStatusCode();
        var c1 = CookiePair(SingleRefreshCookie(first));

        // Elapsed is zero, but a zero window disables the tolerance entirely.
        using var replay = await RefreshAsync(host.Client, c0);
        await AssertInvalidSessionAsync(replay);
        AssertDeletedRefreshCookie(replay);
        Assert.All(await SessionsAsync(host), session => Assert.NotNull(session.RevokedAt));

        using var family = await RefreshAsync(host.Client, c1);
        await AssertInvalidSessionAsync(family);
    }

    [Fact]
    public async Task MobileRefreshTokenPresentedAsCookie_GetsNoGrace()
    {
        using var host = CreateHost();
        const string installationId = "2f3c5d7e-8a9b-4c1d-9e0f-1a2b3c4d5e6f";
        using var mobileLogin = await host.Client.PostAsJsonAsync("/api/v1/auth/mobile/login", new
        {
            email = BffApplicationFactory.DemoEmail,
            password = BffApplicationFactory.DemoPassword,
            deviceInstallationId = installationId,
            deviceName = "Pixel 9",
            platform = "android",
            appVersion = "1.0.0"
        });
        mobileLogin.EnsureSuccessStatusCode();
        using var loginJson = JsonDocument.Parse(await mobileLogin.Content.ReadAsStringAsync());
        var r0 = loginJson.RootElement.GetProperty("refreshToken").GetString()!;

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        using var mobileRefresh = await host.Client.PostAsJsonAsync("/api/v1/auth/mobile/refresh", new
        {
            refreshToken = r0,
            deviceInstallationId = installationId
        });
        mobileRefresh.EnsureSuccessStatusCode();
        using var refreshJson = JsonDocument.Parse(await mobileRefresh.Content.ReadAsStringAsync());
        var r1 = refreshJson.RootElement.GetProperty("refreshToken").GetString()!;
        Assert.NotEqual(r0, r1);

        // Mobile sessions never get the web cookie tolerance, even when presented to the cookie route.
        using var asCookie = await RefreshAsync(host.Client, $"finance_control_refresh={r0}");
        await AssertInvalidSessionAsync(asCookie);
        AssertDeletedRefreshCookie(asCookie);
        Assert.All(await SessionsAsync(host), session => Assert.NotNull(session.RevokedAt));

        using var mobileFamily = await host.Client.PostAsJsonAsync("/api/v1/auth/mobile/refresh", new
        {
            refreshToken = r1,
            deviceInstallationId = installationId
        });
        Assert.Equal(HttpStatusCode.Unauthorized, mobileFamily.StatusCode);
    }

    [Fact]
    public async Task GraceRotation_WhenConcurrencyConflictOccurs_DeletesCookieReturns401AndKeepsSuccessorActive()
    {
        var interceptor = new SimulatedConcurrencyConflictInterceptor();
        using var host = CreateHost(interceptor: interceptor);
        var (_, c0) = await LoginAsync(host.Client);

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        using var first = await RefreshAsync(host.Client, c0);
        first.EnsureSuccessStatusCode();
        var id1 = SessionId((await ReadLoginAsync(first)).AccessToken);

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        interceptor.Armed = true;
        using var conflicted = await RefreshAsync(host.Client, c0);
        interceptor.Armed = false;
        await AssertInvalidSessionAsync(conflicted);
        AssertDeletedRefreshCookie(conflicted);

        var afterConflict = await SessionsAsync(host);
        Assert.Equal(2, afterConflict.Count);
        var successor = afterConflict.Single(session => session.Id == id1);
        Assert.Null(successor.RevokedAt);
        Assert.Null(successor.ReplacedBySessionId);

        // The failed save consumed nothing: the same predecessor is still inside the window.
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        using var grace = await RefreshAsync(host.Client, c0);
        Assert.Equal(HttpStatusCode.OK, grace.StatusCode);
        var id2 = SessionId((await ReadLoginAsync(grace)).AccessToken);
        var sessions = await SessionsAsync(host);
        Assert.Equal(3, sessions.Count);
        Assert.Equal(id2, Assert.Single(sessions, session => session.RevokedAt is null).Id);
        Assert.Equal(id2, sessions.Single(session => session.Id == id1).ReplacedBySessionId);
    }

    [Fact]
    public async Task NormalRotation_WhenConcurrencyConflictOccurs_DeletesCookieAndKeepsSessionActive()
    {
        var interceptor = new SimulatedConcurrencyConflictInterceptor();
        using var host = CreateHost(interceptor: interceptor);
        var (login, c0) = await LoginAsync(host.Client);
        var id0 = SessionId(login.AccessToken);

        interceptor.Armed = true;
        using var conflicted = await RefreshAsync(host.Client, c0);
        interceptor.Armed = false;
        await AssertInvalidSessionAsync(conflicted);
        AssertDeletedRefreshCookie(conflicted);

        var sessions = await SessionsAsync(host);
        var session = Assert.Single(sessions);
        Assert.Equal(id0, session.Id);
        Assert.Null(session.RevokedAt);
        Assert.Null(session.ReplacedBySessionId);

        using var retried = await RefreshAsync(host.Client, c0);
        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
        Assert.Equal(2, (await SessionsAsync(host)).Count);
    }

    private static TestHost CreateHost(int? graceSeconds = null, ISaveChangesInterceptor? interceptor = null)
    {
        var clock = new AdjustableTimeProvider(Start);
        var original = new BffApplicationFactory();
        var databaseName = $"bff-grace-tests-{Guid.NewGuid()}";
        var factory = original.WithWebHostBuilder(builder =>
        {
            if (graceSeconds is not null)
            {
                builder.ConfigureAppConfiguration((_, configuration) =>
                    configuration.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["AuthSession:RefreshReuseGraceSeconds"] =
                            graceSeconds.Value.ToString(CultureInfo.InvariantCulture)
                    }));
            }

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
                if (interceptor is not null)
                {
                    services.RemoveAll<DbContextOptions<BffDbContext>>();
                    services.RemoveAll<IDbContextOptionsConfiguration<BffDbContext>>();
                    services.RemoveAll<BffDbContext>();
                    services.AddDbContext<BffDbContext>(options =>
                        options.UseInMemoryDatabase(databaseName)
                            .AddInterceptors(interceptor));
                }
            });
        });
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = false,
            AllowAutoRedirect = false
        });
        return new TestHost(original, factory, client, clock);
    }

    private static async Task<(LoginResponse Response, string Cookie)> LoginAsync(HttpClient client)
    {
        using var login = await client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email = BffApplicationFactory.DemoEmail,
            password = BffApplicationFactory.DemoPassword
        });
        login.EnsureSuccessStatusCode();
        var response = await ReadLoginAsync(login);
        return (response, CookiePair(SingleRefreshCookie(login)));
    }

    private static async Task<LoginResponse> ReadLoginAsync(HttpResponseMessage response)
    {
        var login = await response.Content.ReadFromJsonAsync<LoginResponse>();
        Assert.NotNull(login);
        return login;
    }

    private static Task<HttpResponseMessage> RefreshAsync(HttpClient client, string? rawCookie)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/refresh")
        {
            Content = JsonContent.Create(new { })
        };
        if (rawCookie is not null) request.Headers.Add("Cookie", rawCookie);
        return SendAndDisposeRequestAsync(client, request);
    }

    private static async Task<HttpResponseMessage> SendAndDisposeRequestAsync(HttpClient client, HttpRequestMessage request)
    {
        using (request)
        {
            return await client.SendAsync(request);
        }
    }

    private static Guid SessionId(string accessToken) =>
        Guid.Parse(new JwtSecurityTokenHandler().ReadJwtToken(accessToken).Claims
            .Single(claim => claim.Type == "sid").Value);

    private static async Task<List<UserSession>> SessionsAsync(TestHost host)
    {
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<BffDbContext>();
        return await dbContext.UserSessions.AsNoTracking().ToListAsync();
    }

    private static SetCookieHeaderValue SingleRefreshCookie(HttpResponseMessage response) =>
        Assert.Single(
            SetCookieHeaderValue.ParseList(response.Headers.GetValues("Set-Cookie").ToList()),
            cookie => cookie.Name == "finance_control_refresh");

    private static string CookiePair(SetCookieHeaderValue cookie) => $"{cookie.Name}={cookie.Value}";

    private static void AssertCookieAttributes(SetCookieHeaderValue cookie, bool secure)
    {
        Assert.Equal("finance_control_refresh", cookie.Name.ToString());
        Assert.True(cookie.HttpOnly);
        Assert.Equal(secure, cookie.Secure);
        Assert.Equal(Microsoft.Net.Http.Headers.SameSiteMode.Strict, cookie.SameSite);
        Assert.Equal("/api/v1/auth", cookie.Path.ToString());
        Assert.NotNull(cookie.Expires);
        Assert.False(string.IsNullOrEmpty(cookie.Value.ToString()));
    }

    private static void AssertDeletedRefreshCookie(HttpResponseMessage response)
    {
        var cookie = SingleRefreshCookie(response);
        Assert.True(string.IsNullOrEmpty(cookie.Value.ToString()));
        Assert.Equal("/api/v1/auth", cookie.Path.ToString());
        Assert.True(cookie.HttpOnly);
        Assert.Equal(Microsoft.Net.Http.Headers.SameSiteMode.Strict, cookie.SameSite);
    }

    private static async Task<string[]> AssertInvalidSessionAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = problem.RootElement;
        Assert.Equal(401, root.GetProperty("status").GetInt32());
        Assert.Equal("Invalid session", root.GetProperty("title").GetString());
        Assert.Equal(InvalidSessionDetail, root.GetProperty("detail").GetString());
        return
        [
            root.TryGetProperty("type", out var type) ? type.GetString() ?? string.Empty : string.Empty,
            root.GetProperty("title").GetString() ?? string.Empty,
            root.GetProperty("status").GetInt32().ToString(CultureInfo.InvariantCulture),
            root.GetProperty("detail").GetString() ?? string.Empty
        ];
    }

    private static string[] PropertyNames(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray();
    }

    private sealed class TestHost(
        BffApplicationFactory original,
        WebApplicationFactory<Program> factory,
        HttpClient client,
        AdjustableTimeProvider clock) : IDisposable
    {
        public BffApplicationFactory Original { get; } = original;
        public WebApplicationFactory<Program> Factory { get; } = factory;
        public HttpClient Client { get; } = client;
        public AdjustableTimeProvider Clock { get; } = clock;

        public void Dispose()
        {
            Client.Dispose();
            Factory.Dispose();
            Original.Dispose();
        }
    }

    private sealed class SimulatedConcurrencyConflictInterceptor : SaveChangesInterceptor
    {
        public bool Armed { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Armed) throw new DbUpdateConcurrencyException("Simulated concurrency conflict.");
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }
}

internal sealed class AdjustableTimeProvider(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan delta) => _now += delta;
}
