using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FinanceControl.Bff.Contracts.Auth;
using FinanceControl.Bff.Email;
using FinanceControl.Bff.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FinanceControl.Bff.Tests;

public sealed class EmailDispatchIntegrationTests
{
    [Fact]
    public async Task PausedWorkerCannotClaimOrChangeAnyOutboxColumnAndAuthenticatedReadsWork()
    {
        using var factory = new BffApplicationFactory();
        using var client = factory.CreateClient();
        var email = await Register(client);
        var baseline = await Queue(factory);
        factory.SetDispatchSignal("Paused");
        for (var i = 0; i < 3; i++) Assert.False(await factory.ProcessNextConfirmationEmailAsync(email));
        Assert.Equal(baseline, await Queue(factory));
        Assert.Empty(factory.Services.GetRequiredService<TestEmailSender>().Messages);
        var login = await client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email = BffApplicationFactory.DemoEmail, password = BffApplicationFactory.DemoPassword
        });
        login.EnsureSuccessStatusCode();
        var session = await login.Content.ReadFromJsonAsync<LoginResponse>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session!.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/debts/summary")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/users/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        Assert.Equal(baseline, await Queue(factory));
    }

    [Fact]
    public async Task InFlightWorkerDrainsThenBaselineRemainsInvariant()
    {
        using var factory = new BffApplicationFactory();
        using var client = factory.CreateClient();
        var email = await Register(client);
        var sender = factory.Services.GetRequiredService<TestEmailSender>();
        var controller = factory.Services.GetRequiredService<EmailDispatchController>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sender.BeforeSendAsync = async token => { entered.SetResult(); await release.Task.WaitAsync(token); };
        var processing = factory.ProcessNextConfirmationEmailAsync(email);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        factory.SetDispatchSignal("Paused");
        Assert.Equal("Pausing", controller.GetStatus().State);
        Assert.Equal(2, controller.GetStatus().InFlight);
        Assert.False(await factory.ProcessNextConfirmationEmailAsync(email));
        release.SetResult();
        Assert.True(await processing);
        Assert.Equal("Paused", controller.GetStatus().State);
        Assert.Equal(0, controller.GetStatus().Unresolved);
        Assert.Single(sender.Messages);
        var baseline = await Queue(factory);
        Assert.False(await factory.ProcessNextConfirmationEmailAsync(email));
        Assert.Equal(baseline, await Queue(factory));
    }

    [Fact]
    public async Task UncertainProviderResultLeavesProcessingAndBlocksExpiredLeaseRetry()
    {
        using var factory = new BffApplicationFactory();
        using var client = factory.CreateClient();
        var email = await Register(client);
        var sender = factory.Services.GetRequiredService<TestEmailSender>();
        sender.BeforeSendAsync = _ => throw new HttpRequestException("Synthetic uncertain response.");
        await Assert.ThrowsAsync<EmailDeliveryUncertainException>(() => factory.ProcessNextConfirmationEmailAsync(email));
        var controller = factory.Services.GetRequiredService<EmailDispatchController>();
        Assert.Equal("Pausing", controller.GetStatus().State);
        Assert.Equal(2, controller.GetStatus().Unresolved);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BffDbContext>();
            var message = await db.ConfirmationEmailOutbox.SingleAsync();
            Assert.Equal(ConfirmationEmailOutboxStatus.Processing, message.Status);
            Assert.Equal(1, message.AttemptCount);
            message.LeaseExpiresAt = DateTimeOffset.UtcNow.AddHours(-1);
            await db.SaveChangesAsync();
        }
        var baseline = await Queue(factory);
        factory.SetDispatchSignal("Running");
        Assert.False(await factory.ProcessNextConfirmationEmailAsync(email));
        Assert.Equal(baseline, await Queue(factory));
    }

    [Fact]
    public async Task PausedPasswordResetIsUniformAndDirectEmailChangeCannotSend()
    {
        using var factory = new BffApplicationFactory();
        using var client = factory.CreateClient();
        var login = await client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email = BffApplicationFactory.DemoEmail, password = BffApplicationFactory.DemoPassword
        });
        var session = await login.Content.ReadFromJsonAsync<LoginResponse>();
        factory.SetDispatchSignal("Paused");
        foreach (var email in new[] { BffApplicationFactory.DemoEmail, "missing@example.com" })
        {
            var response = await client.PostAsJsonAsync("/api/v1/auth/forgot-password", new { email });
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        }
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session!.AccessToken);
        var change = await client.PostAsJsonAsync("/api/v1/users/me/email-change", new
        {
            newEmail = "new@example.com", password = BffApplicationFactory.DemoPassword
        });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, change.StatusCode);
        Assert.Empty(factory.Services.GetRequiredService<TestEmailSender>().Messages);
    }

    [Theory]
    [InlineData("127.0.0.1", HttpStatusCode.OK)]
    [InlineData("192.0.2.1", HttpStatusCode.NotFound)]
    public async Task InternalStatusChecksSocketPeerBeforeForwardedHeaders(string peer, HttpStatusCode expected)
    {
        using var factory = new BffApplicationFactory("Testing", enableTestClientIpHeader: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Client-IP", peer);
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "127.0.0.1");
        client.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        var response = await client.GetAsync(EmailDispatchEndpoints.StatusPath);
        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.OK)
        {
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            var status = await response.Content.ReadFromJsonAsync<EmailDispatchStatus>();
            Assert.Equal("Running", status!.State);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync(EmailDispatchEndpoints.StatusPath, null)).StatusCode);
    }

    private static async Task<string> Register(HttpClient client)
    {
        var email = Guid.NewGuid().ToString("N") + "@example.com";
        var response = await client.PostAsJsonAsync("/api/v1/auth/register", new
        {
            displayName = "Barrier fixture", email, password = BffApplicationFactory.DemoPassword
        });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return email;
    }

    private static async Task<string> Queue(BffApplicationFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BffDbContext>();
        return JsonSerializer.Serialize(await db.ConfirmationEmailOutbox.AsNoTracking().OrderBy(m => m.Id).ToArrayAsync());
    }
}
