using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using FinanceControl.Bff.Endpoints;
using FinanceControl.Bff.Persistence;
using FinanceControl.Bff.Provisioning;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace FinanceControl.Bff.Tests;

public sealed class QaProvisioningPostgresTests
{
    [PostgresFact]
    public async Task ConcurrentClaims_ConsumeExactlyOnce_AndPersistExactlyOneSession()
    {
        var barrier = new ConcurrentDeletes();
        using var factory = new BffApplicationFactory("QA", qaPostgresInterceptor: barrier);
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
    }

    [PostgresFact]
    public async Task FailureBeforeCommit_RestoresInvitation_AndLeavesNoConfirmationOrSession()
    {
        var fault = new FailBeforeCommit();
        using var factory = new BffApplicationFactory("QA", qaPostgresInterceptor: fault);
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
