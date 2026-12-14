using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FinanceControl.Bff.Contracts.Auth;
using FinanceControl.Bff.Notifications;
using FinanceControl.Bff.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace FinanceControl.Bff.Tests;

public sealed class NotificationHubTests(BffApplicationFactory factory)
    : IClassFixture<BffApplicationFactory>
{
    [Fact]
    public async Task LongPolling_EndsIdlePollAndDeliversUserScopedNotificationsAfterRenewalAndReconnect()
    {
        using var client = factory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(45);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = cancellation.Token;

        using var loginResponse = await client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email = BffApplicationFactory.DemoEmail,
            password = BffApplicationFactory.DemoPassword
        }, ct);
        loginResponse.EnsureSuccessStatusCode();
        var login = await loginResponse.Content.ReadFromJsonAsync<LoginResponse>(ct);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", Assert.IsType<string>(login?.AccessToken));

        string? connectionPath = null;
        try
        {
            connectionPath = await OpenLongPollingAsync(client, ct);

            var elapsed = Stopwatch.StartNew();
            using var idlePoll = await client.GetAsync(connectionPath, ct);
            var idleBody = await idlePoll.Content.ReadAsStringAsync(ct);
            elapsed.Stop();

            Assert.Equal(HttpStatusCode.OK, idlePoll.StatusCode);
            Assert.Empty(idleBody);
            Assert.InRange(elapsed.Elapsed.TotalSeconds, 20, 40);

            var unrelatedTitle = $"Other recipient {Guid.NewGuid()}";
            await PublishAsync(BffDatabaseInitializer.FriendUserId, unrelatedTitle, ct);
            var renewedTitle = $"After idle poll {Guid.NewGuid()}";
            await PublishAsync(BffDatabaseInitializer.DemoUserId, renewedTitle, ct);

            var renewedBody = await client.GetStringAsync(connectionPath, ct);
            AssertNotification(renewedBody, renewedTitle);
            Assert.DoesNotContain(unrelatedTitle, renewedBody);

            using var disconnect = await client.DeleteAsync(connectionPath, ct);
            disconnect.EnsureSuccessStatusCode();
            connectionPath = null;

            // A new negotiation must still authenticate and receive this user's hints.
            connectionPath = await OpenLongPollingAsync(client, ct);
            var reconnectedTitle = $"After reconnect {Guid.NewGuid()}";
            await PublishAsync(BffDatabaseInitializer.DemoUserId, reconnectedTitle, ct);
            var reconnectedBody = await client.GetStringAsync(connectionPath, ct);
            AssertNotification(reconnectedBody, reconnectedTitle);
            Assert.DoesNotContain(unrelatedTitle, reconnectedBody);

            // SignalR remains a hint; REST is still the persistent source of truth.
            var notifications = await client.GetFromJsonAsync<NotificationResponse[]>(
                "/api/v1/notifications", ct);
            Assert.NotNull(notifications);
            Assert.Contains(notifications, notification => notification.Title == renewedTitle);
            Assert.Contains(notifications, notification => notification.Title == reconnectedTitle);
            Assert.DoesNotContain(notifications, notification => notification.Title == unrelatedTitle);
        }
        finally
        {
            if (connectionPath is not null)
            {
                using var disconnect = await client.DeleteAsync(connectionPath);
            }
        }
    }

    private static async Task<string> OpenLongPollingAsync(HttpClient client, CancellationToken ct)
    {
        using var negotiation = await client.PostAsync(
            "/api/v1/notifications/hub/negotiate?negotiateVersion=1", null, ct);
        negotiation.EnsureSuccessStatusCode();
        using var payload = JsonDocument.Parse(await negotiation.Content.ReadAsStringAsync(ct));
        var connectionToken = Assert.IsType<string>(
            payload.RootElement.GetProperty("connectionToken").GetString());
        var path = $"/api/v1/notifications/hub?id={Uri.EscapeDataString(connectionToken)}";

        using var initialPoll = await client.GetAsync(path, ct);
        Assert.Equal(HttpStatusCode.OK, initialPoll.StatusCode);
        Assert.Empty(await initialPoll.Content.ReadAsStringAsync(ct));

        using var handshakeContent = new StringContent(
            "{\"protocol\":\"json\",\"version\":1}\u001e", Encoding.UTF8, "text/plain");
        using var handshake = await client.PostAsync(path, handshakeContent, ct);
        handshake.EnsureSuccessStatusCode();
        Assert.Equal("{}\u001e", await client.GetStringAsync(path, ct));
        return path;
    }

    private async Task PublishAsync(Guid userId, string title, CancellationToken ct)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<NotificationService>().PublishAsync(
            [userId], NotificationType.PaymentRecorded, title,
            "Isolated long-polling integration test.", "/debts", ct);
    }

    private static void AssertNotification(string body, string title)
    {
        var invocation = Assert.Single(body.Split('\u001e', StringSplitOptions.RemoveEmptyEntries)
            .Select(frame => JsonSerializer.Deserialize<JsonElement>(frame)),
            frame => frame.TryGetProperty("target", out var target) &&
                     target.GetString() == NotificationService.ReceivedEvent);
        Assert.Equal(1, invocation.GetProperty("type").GetInt32());
        Assert.Equal(title, invocation.GetProperty("arguments")[0].GetProperty("title").GetString());
    }
}
