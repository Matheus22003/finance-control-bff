using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FinanceControl.Bff.Contracts.Auth;
using FinanceControl.Bff.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FinanceControl.Bff.Tests;

public sealed class SessionOwnershipTests
{
    [Fact]
    public async Task RevokeSession_OfAnotherUser_Returns404AndLeavesTheOwnersSessionActive()
    {
        using var factory = new BffApplicationFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            HandleCookies = false,
            AllowAutoRedirect = false
        });

        var demoToken = await LoginAsync(client, BffApplicationFactory.DemoEmail);
        var friendToken = await LoginAsync(client, "friend@test.local");
        var friendSessionId = Assert.Single(await ListSessionsAsync(client, friendToken)).Id;

        using var crossUser = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/auth/sessions/{friendSessionId}");
        crossUser.Headers.Authorization = new AuthenticationHeaderValue("Bearer", demoToken);
        using var crossUserResponse = await client.SendAsync(crossUser);

        Assert.Equal(HttpStatusCode.NotFound, crossUserResponse.StatusCode);
        using (var problem = JsonDocument.Parse(await crossUserResponse.Content.ReadAsStringAsync()))
        {
            Assert.Equal(404, problem.RootElement.GetProperty("status").GetInt32());
            Assert.Equal("Session not found", problem.RootElement.GetProperty("title").GetString());
        }

        // The owner still sees the session as active; nothing was revoked on their behalf.
        var friendSessionsAfter = await ListSessionsAsync(client, friendToken);
        Assert.Contains(friendSessionsAfter, session => session.Id == friendSessionId && session.IsCurrent);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<BffDbContext>();
            var stored = await dbContext.UserSessions.AsNoTracking().SingleAsync(session => session.Id == friendSessionId);
            Assert.Null(stored.RevokedAt);
            Assert.True(stored.ExpiresAt > DateTimeOffset.UtcNow);
        }

        // Control: the owner revoking the same session is accepted, so the 404 above is ownership, not a bad id.
        using var own = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/auth/sessions/{friendSessionId}");
        own.Headers.Authorization = new AuthenticationHeaderValue("Bearer", friendToken);
        using var ownResponse = await client.SendAsync(own);
        Assert.Equal(HttpStatusCode.NoContent, ownResponse.StatusCode);
        Assert.Empty(await ListSessionsAsync(client, friendToken));
    }

    private static async Task<string> LoginAsync(HttpClient client, string email)
    {
        using var response = await client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email,
            password = BffApplicationFactory.DemoPassword
        });
        response.EnsureSuccessStatusCode();
        var login = await response.Content.ReadFromJsonAsync<LoginResponse>();
        return Assert.IsType<string>(login?.AccessToken);
    }

    private static async Task<IReadOnlyList<SessionResponse>> ListSessionsAsync(HttpClient client, string accessToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/sessions");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var sessions = await response.Content.ReadFromJsonAsync<List<SessionResponse>>();
        return Assert.IsAssignableFrom<IReadOnlyList<SessionResponse>>(sessions);
    }
}
