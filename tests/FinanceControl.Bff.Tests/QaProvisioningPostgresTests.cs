using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FinanceControl.Bff.Email;
using FinanceControl.Bff.Endpoints;
using FinanceControl.Bff.Persistence;
using FinanceControl.Bff.Provisioning;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace FinanceControl.Bff.Tests;

public sealed class QaProvisioningPostgresTests
{
    [PostgresFact]
    public async Task ConcurrentClaims_ConsumeExactlyOnce_AndPersistExactlyOneSession()
    {
        var barrier = new ConcurrentDeletes();
        using var window = new ProductionWindow();
        using var factory = window.CreateFactory(barrier);
        using var preflight = CreateClient(factory);
        using var probe = await preflight.GetAsync("/api/v1/auth/qa-access?ngsw-bypass=true");
        Assert.Equal(HttpStatusCode.OK, probe.StatusCode);
        Assert.Equal("true", Assert.Single(probe.Headers.GetValues("X-QA-Worker-Bypass")));
        Assert.False(probe.Headers.Contains("Set-Cookie"));
        var invitation = await ProvisionAsync(factory);
        Assert.Equal((false, 1, 0), await ReadStateAsync(factory, invitation.UserId));

        using var first = CreateClient(factory);
        using var second = CreateClient(factory);
        var firstClaim = ClaimAsync(first, invitation);
        var secondClaim = ClaimAsync(second, invitation);
        await Task.WhenAll(firstClaim, secondClaim);
        using var firstResponse = await firstClaim;
        using var secondResponse = await secondClaim;
        var responses = new[] { firstResponse, secondResponse };

        // Both transactions reached the DELETE, so a sequential replay cannot pass this test.
        Assert.Equal(2, barrier.Arrivals);
        Assert.True(Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK).Headers.Contains("Set-Cookie"));
        Assert.False(Assert.Single(responses, r => r.StatusCode == HttpStatusCode.BadRequest).Headers.Contains("Set-Cookie"));
        Assert.Equal((true, 0, 1), await ReadStateAsync(factory, invitation.UserId));
        using var restarted = window.CreateFactory(barrier);
        using var afterRestart = CreateClient(restarted);
        using var closed = await afterRestart.GetAsync("/api/v1/auth/qa-access");
        Assert.Equal(HttpStatusCode.NotFound, closed.StatusCode);
        await AssertIssuanceRefusedAsync(restarted);
    }

    [PostgresFact]
    public async Task FailureBeforeCommit_RestoresInvitation_AndLeavesNoConfirmationOrSession()
    {
        var fault = new FailBeforeCommit();
        using var window = new ProductionWindow();
        using var factory = window.CreateFactory(fault);
        var invitation = await ProvisionAsync(factory);
        Assert.Equal((false, 1, 0), await ReadStateAsync(factory, invitation.UserId));
        using var client = CreateClient(factory);

        fault.Arm(invitation.UserId);
        using var response = await ClaimAsync(client, invitation);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.True(fault.SawAllWritesBeforeCommit);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.Equal((false, 1, 0), await ReadStateAsync(factory, invitation.UserId));

        using var retry = await ClaimAsync(client, invitation);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal((true, 0, 1), await ReadStateAsync(factory, invitation.UserId));
    }

    [PostgresFact]
    public async Task FlagWithoutApproval_DoesNotOpenLandingOrIssue()
    {
        using var window = new ProductionWindow(approve: false);
        using var factory = window.CreateFactory(new FailBeforeCommit());
        using var client = CreateClient(factory);
        using var landing = await client.GetAsync("/api/v1/auth/qa-access");
        Assert.Equal(HttpStatusCode.NotFound, landing.StatusCode);
        await AssertIssuanceRefusedAsync(factory);
    }

    [PostgresFact]
    public async Task UncertainSubmission_IsSpentAndClosedAfterRestart()
    {
        using var window = new ProductionWindow();
        using var factory = window.CreateFactory(new FailBeforeCommit());
        factory.Services.GetRequiredService<TestEmailSender>().FailingRecipient = "qa2@test.com";
        await AssertIssuanceRefusedAsync(factory);
        Assert.Equal((false, 1, 0), await ReadStateAsync(factory, window.OperationId));
        using var restarted = window.CreateFactory(new FailBeforeCommit());
        using var client = CreateClient(restarted);
        using var landing = await client.GetAsync("/api/v1/auth/qa-access");
        Assert.Equal(HttpStatusCode.NotFound, landing.StatusCode);
        await AssertIssuanceRefusedAsync(restarted);
        Assert.Empty(restarted.Services.GetRequiredService<TestEmailSender>().Messages);
    }

    [PostgresFact]
    public async Task DefinitiveRejection_RevokesEvenTheExactInvitationAndUnblocksDispatch()
    {
        using var window = new ProductionWindow();
        using var parent = window.CreateFactory(new FailBeforeCommit());
        var transport = new RejectingTransport();
        using var factory = parent.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            // Model the one-off host: no server worker may admit outbox work during issuance.
            foreach (var worker in services.Where(x => x.ServiceType == typeof(IHostedService) &&
                x.ImplementationType == typeof(ConfirmationEmailOutboxWorker)).ToArray()) services.Remove(worker);
            services.AddSingleton<IApplicationEmailSender>(provider =>
                new ControlledEmailSender(transport, provider.GetRequiredService<EmailDispatchController>()));
        }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
            { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
        await using var scope = factory.Services.CreateAsyncScope();
        var provisioner = scope.ServiceProvider.GetRequiredService<QaProvisioner>();
        Assert.IsType<ControlledEmailSender>(scope.ServiceProvider.GetRequiredService<IApplicationEmailSender>());
        var dispatch = scope.ServiceProvider.GetRequiredService<EmailDispatchController>();
        Assert.Null(dispatch.GetStatus().Fault);
        Assert.Equal("Running", dispatch.GetStatus().State);
        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => provisioner.ProvisionAsync());
        Assert.Single(transport.Attempts);
        Assert.True(File.Exists(Path.Combine(parent.DispatchDirectory, $"qa2-{window.OperationId:N}.rejection.json")));
        Assert.Contains("rejected by the transport", refusal.Message);
        Assert.Equal(0, dispatch.GetStatus().Unresolved);
        Assert.Equal("Running", dispatch.GetStatus().State);

        var html = Assert.Single(transport.Attempts);
        var start = html.IndexOf("href=\"", StringComparison.Ordinal) + 6;
        var end = html.IndexOf('"', start);
        var fragment = QueryHelpers.ParseQuery(new Uri(WebUtility.HtmlDecode(html[start..end])).Fragment.TrimStart('#'));
        using var claim = await ClaimAsync(client,
            new QaAccessRequest(Guid.Parse(fragment["userId"].Single()!), fragment["token"].Single()!));
        Assert.Equal(HttpStatusCode.BadRequest, claim.StatusCode);
        Assert.False(claim.Headers.Contains("Set-Cookie"));
        using var landing = await client.GetAsync("/api/v1/auth/qa-access");
        Assert.Equal(HttpStatusCode.NotFound, landing.StatusCode);
        await Assert.ThrowsAsync<InvalidOperationException>(() => provisioner.ProvisionAsync());
        Assert.Single(transport.Attempts);
    }

    private sealed class RejectingTransport : IApplicationEmailSender, IQaEmailTransport
    {
        public string Transport => "smtp";
        public List<string> Attempts { get; } = [];
        public Task SendAsync(string address, string name, string subject, string html, CancellationToken cancellationToken) =>
            throw new InvalidOperationException();
        public Task SendQaAsync(string correlation, string address, string name, string subject, string html,
            CancellationToken cancellationToken)
        {
            Attempts.Add(html);
            throw new QaSubmissionRejectedException("smtp", "MessageNotAccepted", 550);
        }
    }

    [PostgresFact]
    public async Task ConcurrentIssuance_SpendsApprovalOnce_BeforeEmail()
    {
        using var window = new ProductionWindow();
        using var factory = window.CreateFactory(new FailBeforeCommit());
        var services = factory.Services;
        async Task<bool> Issue()
        {
            await using var scope = services.CreateAsyncScope();
            try { await scope.ServiceProvider.GetRequiredService<QaProvisioner>().ProvisionAsync(); return true; }
            catch (InvalidOperationException e) when (e.Message.StartsWith("QA issuance refused", StringComparison.Ordinal))
            { return false; }
        }

        var attempts = await Task.WhenAll(Task.Run(Issue), Task.Run(Issue));
        Assert.Single(attempts, success => success);
        Assert.Single(services.GetRequiredService<TestEmailSender>().Messages);
        Assert.Equal((false, 1, 0), await ReadStateAsync(factory, window.OperationId));
    }

    [PostgresFact]
    public async Task RevokedExpiredOrReplacedApproval_RejectsIssuedInvitationAfterRestart()
    {
        foreach (var change in new[] { "expire", "revoke", "replace" })
        {
            using var window = new ProductionWindow();
            using var factory = window.CreateFactory(new FailBeforeCommit());
            var invitation = await ProvisionAsync(factory);
            if (change == "revoke") window.Revoke();
            else if (change == "expire") window.Expire();
            else window.Replace();
            using var restarted = window.CreateFactory(new FailBeforeCommit());
            using var client = CreateClient(restarted);
            using var landing = await client.GetAsync("/api/v1/auth/qa-access");
            using var result = await ClaimAsync(client, invitation);
            Assert.Equal(HttpStatusCode.NotFound, landing.StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
            Assert.False(result.Headers.Contains("Set-Cookie"));
            Assert.Equal((false, 1, 0), await ReadStateAsync(restarted, invitation.UserId));
        }
    }

    private static async Task AssertIssuanceRefusedAsync(BffApplicationFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scope.ServiceProvider.GetRequiredService<QaProvisioner>().ProvisionAsync());
    }

    private sealed class ProductionWindow : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), $"bff-qa-window-{Guid.NewGuid():N}");
        private readonly Guid _databaseId = Guid.NewGuid();
        public Guid OperationId { get; } = Guid.NewGuid();

        public ProductionWindow(bool approve = true)
        {
            Directory.CreateDirectory(_directory);
            if (approve) WriteApproval(DateTimeOffset.UtcNow.AddMinutes(10));
        }

        public BffApplicationFactory CreateFactory(IInterceptor interceptor) => new("Production",
            qaPostgresInterceptor: interceptor, qaAuthorizationDirectory: _directory, qaDatabaseId: _databaseId);

        public void Revoke() => File.WriteAllText(Path.Combine(_directory, $"{OperationId:N}.revoked"), "1");
        public void Expire() => WriteApproval(DateTimeOffset.UtcNow.AddMinutes(-1));
        public void Replace() => WriteApproval(DateTimeOffset.UtcNow.AddMinutes(11));
        private void WriteApproval(DateTimeOffset expiry) => File.WriteAllText(Path.Combine(_directory, "approval.json"),
            JsonSerializer.Serialize(new QaProductionGate.Approval(OperationId, expiry, "qa2@test.com", "https://localhost")));
        public void Dispose() => Directory.Delete(_directory, recursive: true);
    }

    private static HttpClient CreateClient(BffApplicationFactory factory) => factory.CreateClient(
        new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false });

    private static async Task<QaAccessRequest> ProvisionAsync(BffApplicationFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BffDbContext>();
        Assert.Equal("Npgsql.EntityFrameworkCore.PostgreSQL", db.Database.ProviderName);
        await scope.ServiceProvider.GetRequiredService<QaProvisioner>().ProvisionAsync();
        var message = Assert.Single(scope.ServiceProvider.GetRequiredService<TestEmailSender>().Messages);
        var start = message.HtmlBody.IndexOf("href=\"", StringComparison.Ordinal) + 6;
        var end = message.HtmlBody.IndexOf('"', start);
        var link = new Uri(WebUtility.HtmlDecode(message.HtmlBody[start..end]));
        var fragment = QueryHelpers.ParseQuery(link.Fragment.TrimStart('#'));
        return new QaAccessRequest(Guid.Parse(fragment["userId"].Single()!), fragment["token"].Single()!);
    }

    private static async Task<HttpResponseMessage> ClaimAsync(HttpClient client, QaAccessRequest invitation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/qa-access/claim")
            { Content = JsonContent.Create(invitation) };
        request.Headers.Add("Origin", "https://localhost");
        return await client.SendAsync(request);
    }

    private static async Task<(bool Confirmed, int Invitations, int Sessions)> ReadStateAsync(
        BffApplicationFactory factory, Guid userId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BffDbContext>();
        return (await db.Users.Where(x => x.Id == userId).Select(x => x.EmailConfirmed).SingleAsync(),
            await db.UserTokens.CountAsync(x => x.UserId == userId &&
                x.LoginProvider == QaProvisioner.InvitationProvider && x.Name == QaProvisioner.InvitationName),
            await db.UserSessions.CountAsync(x => x.UserId == userId));
    }

    private sealed class ConcurrentDeletes : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _bothReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrivals;
        public int Arrivals => Volatile.Read(ref _arrivals);

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("DELETE FROM user_tokens", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref _arrivals) == 2)
                    _bothReady.TrySetResult();
                await _bothReady.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            }
            return result;
        }
    }

    private sealed class FailBeforeCommit : DbTransactionInterceptor
    {
        private Guid _userId;
        private int _armed;
        public bool SawAllWritesBeforeCommit { get; private set; }

        public void Arm(Guid userId)
        {
            _userId = userId;
            Volatile.Write(ref _armed, 1);
        }

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _armed, 0) == 0) return result;

            // Read within the actual uncommitted transaction, not EF's tracked entities.
            await using var command = transaction.Connection!.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SELECT EXISTS (SELECT 1 FROM users WHERE "Id" = @id AND "EmailConfirmed")
                   AND NOT EXISTS (SELECT 1 FROM user_tokens WHERE "UserId" = @id)
                   AND (SELECT count(*) FROM user_sessions WHERE "UserId" = @id) = 1
                """;
            var parameter = command.CreateParameter();
            parameter.ParameterName = "id";
            parameter.Value = _userId;
            command.Parameters.Add(parameter);
            SawAllWritesBeforeCommit = await command.ExecuteScalarAsync(cancellationToken) is true;
            throw new InvalidOperationException("Synthetic interruption before PostgreSQL commit.");
        }
    }

    private sealed class PostgresFactAttribute : FactAttribute
    {
        public PostgresFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("BFF_RUN_QA_POSTGRES_TESTS") != "1")
                Skip = "Requires the disposable PostgreSQL QA service on loopback port 55491.";
        }
    }
}
