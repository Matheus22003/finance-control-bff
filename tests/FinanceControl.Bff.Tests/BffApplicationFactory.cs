using FinanceControl.Bff.Clients.Debt;
using FinanceControl.Bff.Clients.Finance;
using FinanceControl.Bff.Email;
using FinanceControl.Bff.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using System.Net;
using Npgsql;

namespace FinanceControl.Bff.Tests;

public sealed class BffApplicationFactory : WebApplicationFactory<Program>
{
    public const string DemoEmail = "demo@test.local";
    public const string DemoPassword = "TestPassword123!";
    private readonly string _environment;
    private readonly bool _enableTestClientIpHeader;
    private readonly bool _omitQaProvisioningValues;
    private readonly IInterceptor? _qaPostgresInterceptor;
    private readonly string? _qaAuthorizationDirectory;
    private readonly Guid _qaDatabaseId;
    public string DispatchDirectory { get; } = Path.Combine(Path.GetTempPath(), "bff-dispatch-tests-" + Guid.NewGuid().ToString("N"));

    public string SetDispatchSignal(string state)
    {
        var generation = Guid.NewGuid().ToString("D");
        var path = Path.Combine(DispatchDirectory, "control.json");
        var temporary = path + ".new";
        File.WriteAllText(temporary, System.Text.Json.JsonSerializer.Serialize(new { state, generation }));
        File.Move(temporary, path, overwrite: true);
        return generation;
    }

    public BffApplicationFactory()
        : this("Testing")
    {
    }

    internal BffApplicationFactory(
        string environment,
        bool enableTestClientIpHeader = false,
        bool omitQaProvisioningValues = false,
        IInterceptor? qaPostgresInterceptor = null,
        string? qaAuthorizationDirectory = null, Guid? qaDatabaseId = null)
    {
        _environment = environment;
        _enableTestClientIpHeader = enableTestClientIpHeader;
        _omitQaProvisioningValues = omitQaProvisioningValues;
        _qaPostgresInterceptor = qaPostgresInterceptor;
        _qaAuthorizationDirectory = qaAuthorizationDirectory;
        _qaDatabaseId = qaDatabaseId ?? Guid.NewGuid();
        Directory.CreateDirectory(DispatchDirectory);
        SetDispatchSignal("Running");
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        var host = base.CreateHost(builder);
        using var scope = host.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<BffDatabaseInitializer>()
            .InitializeAsync()
            .GetAwaiter()
            .GetResult();
        return host;
    }

    public async Task<bool> ProcessNextConfirmationEmailAsync(
        string email,
        CancellationToken cancellationToken = default)
    {
        await using var scope = Services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<BffDbContext>();
        var user = await dbContext.Users.SingleOrDefaultAsync(candidate => candidate.Email == email,
            cancellationToken);
        if (user is null) return false;

        var processor = scope.ServiceProvider.GetRequiredService<ConfirmationEmailOutboxProcessor>();
        return await processor.ProcessNextAsync(cancellationToken, user.Id);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(_environment);
        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            var settings = new Dictionary<string, string?>
            {
                ["Jwt:Issuer"] = "finance-control-bff-tests",
                ["Jwt:Audience"] = "finance-control-bff-tests",
                ["Jwt:Key"] = "integration-test-key-with-at-least-32-bytes-2026",
                ["Jwt:ExpiresMinutes"] = "5",
                ["DemoUser:Email"] = DemoEmail,
                ["DemoUser:Password"] = DemoPassword,
                ["DemoUser:FriendEmail"] = "friend@test.local",
                ["DemoUser:FriendPassword"] = DemoPassword,
                ["QaProvisioning:Enabled"] = _environment == "QA" || _qaAuthorizationDirectory is not null ? "true" : "false",
                ["QaProvisioning:AuthorizationDirectory"] = _qaAuthorizationDirectory,
                ["Testing:SkipDatabaseInitialization"] = "true",
                ["ConnectionStrings:BffDatabase"] = "Host=localhost;Database=bff_tests;Username=test;Password=test",
                ["FinanceService:BaseUrl"] = "http://finance-service.test",
                ["FinanceService:TimeoutSeconds"] = "2",
                ["DebtService:BaseUrl"] = "http://debt-service.test",
                ["DebtService:TimeoutSeconds"] = "2",
                ["Email:Host"] = "smtp.test.local",
                ["Email:Port"] = "1025",
                ["Email:FromAddress"] = "no-reply@test.local",
                ["Email:FromName"] = "Finance Control Tests",
                ["Email:Security"] = "None",
                ["Email:FrontendBaseUrl"] = _environment == "QA" ? "https://localhost" : "http://frontend.test",
                ["EmailDispatch:ControlPath"] = Path.Combine(DispatchDirectory, "control.json"),
                ["EmailDispatch:JournalPath"] = DispatchDirectory,
                ["EmailOutboxWorker:Enabled"] = "false"
            };
            if (!_omitQaProvisioningValues)
            {
                settings["QaProvisioning:TargetEmail"] = "qa2@test.com";
                settings["QaProvisioning:DisplayName"] = "Conta QA2";
                settings["QaProvisioning:PublicBaseUrl"] = "https://localhost";
            }
            configuration.AddInMemoryCollection(settings);
        });
        builder.ConfigureServices(services =>
        {
            if (_enableTestClientIpHeader)
            {
                services.AddTransient<IStartupFilter, TestClientIpStartupFilter>();
            }

            var databaseName = $"bff-tests-{Guid.NewGuid()}";
            var postgresDatabaseName = $"qa_gate_{_qaDatabaseId:N}";
            services.RemoveAll<DbContextOptions<BffDbContext>>();
            services.RemoveAll<Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptionsConfiguration<BffDbContext>>();
            services.RemoveAll<BffDbContext>();
            services.AddDbContext<BffDbContext>(options =>
            {
                if (_qaPostgresInterceptor is null)
                {
                    options.UseInMemoryDatabase(databaseName);
                    return;
                }

                if (_environment is not ("QA" or "Production") || Environment.GetEnvironmentVariable("BFF_RUN_QA_POSTGRES_TESTS") != "1")
                    throw new InvalidOperationException("PostgreSQL QA tests require an explicit disposable-server opt-in.");

                // No environment-supplied connection string or existing database is accepted.
                // CI owns this synthetic credential and the dedicated loopback service port.
                var connection = new NpgsqlConnectionStringBuilder
                {
                    Host = "127.0.0.1",
                    Port = 55491,
                    Database = postgresDatabaseName,
                    Username = "qa_gate",
                    Password = "synthetic-fixture-not-a-secret",
                    SslMode = SslMode.Disable,
                    Pooling = false,
                    Timeout = 5,
                    CommandTimeout = 20
                };
                options.UseNpgsql(connection.ConnectionString).AddInterceptors(_qaPostgresInterceptor);
            });
            services.RemoveAll<IFinanceServiceClient>();
            services.AddSingleton<IFinanceServiceClient, FakeFinanceServiceClient>();
            services.RemoveAll<IDebtServiceClient>();
            services.AddSingleton<IDebtServiceClient, FakeDebtServiceClient>();
            services.RemoveAll<IApplicationEmailSender>();
            services.AddSingleton<TestEmailSender>();
            services.AddSingleton<IApplicationEmailSender>(provider =>
            {
                var sender = provider.GetRequiredService<TestEmailSender>();
                return _qaPostgresInterceptor is not null
                    ? sender
                    : new ControlledEmailSender(sender, provider.GetRequiredService<EmailDispatchController>());
            });
        });
    }

    private sealed class TestClientIpStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                if (context.Request.Headers.TryGetValue("X-Test-Client-IP", out var value) &&
                    IPAddress.TryParse(value.ToString(), out var address))
                {
                    context.Connection.RemoteIpAddress = address;
                }

                await nextMiddleware();
            });

            next(app);
        };
    }

    private sealed class FakeFinanceServiceClient : FinanceServiceClientStub
    {
        public override Task<FinanceSummaryResponse> GetMonthlySummaryAsync(
            string? month,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(new FinanceSummaryResponse(
                "2026-07",
                5_000.00m,
                3_749.25m,
                1_250.75m));
        }

        public override Task<IReadOnlyList<FinanceCategoryResponse>> GetCategoriesAsync(
            CancellationToken cancellationToken)
        {
            var now = DateTimeOffset.UtcNow;
            IReadOnlyList<FinanceCategoryResponse> categories =
            [
                new(1, "FOOD", "Alimentação", true, now, now),
                new(2, "TRANSPORT", "Transporte", true, now, now),
                new(3, "OTHER", "Outros", true, now, now)
            ];
            return Task.FromResult(categories);
        }

        public override Task<FinanceReportResponse> GetReportAsync(
            string fromMonth,
            string toMonth,
            CancellationToken cancellationToken) =>
            Task.FromResult(new FinanceReportResponse(
                fromMonth,
                toMonth,
                1_200m,
                700m,
                500m,
                41.67m,
                1,
                2,
                [new FinanceReportMonthResponse("2026-01", 1_200m, 700m, 500m)],
                [new FinanceReportCategoryResponse("FOOD", "Alimentação", 700m, 100m)],
                [new FinanceReportExpenseResponse(
                    Guid.Parse("716963d9-e79b-42ca-bbc7-e99c3fb8f438"),
                    "Supermercado",
                    700m,
                    new DateOnly(2026, 1, 15),
                    "FOOD",
                    "Alimentação")]));

        public override Task<IReadOnlyList<IncomeResponse>> GetIncomesAsync(
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<IncomeResponse>>([]);

        public override Task<IReadOnlyList<ExpenseResponse>> GetExpensesAsync(
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ExpenseResponse>>([
                new ExpenseResponse(
                    Guid.NewGuid(),
                    "Private expense description",
                    1_200m,
                    new DateOnly(2026, 7, 10),
                    "FOOD",
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow)
            ]);

        public override Task<TransactionConversionResponse> ConvertTransactionAsync(
            Guid id,
            TransactionConversionRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new TransactionConversionResponse(
                id,
                request.SourceType,
                Guid.Parse("a9925880-c05a-41cc-ae2b-7f44931bc799"),
                request.TargetType,
                request.Description,
                request.Amount,
                request.TransactionDate,
                request.Category,
                null,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow));
    }

    private sealed class FakeDebtServiceClient : DebtServiceClientStub
    {
        public override Task<DebtSummaryResponse> GetSummaryAsync(
            CancellationToken cancellationToken)
        {
            return Task.FromResult(new DebtSummaryResponse(
                420.00m,
                180.00m,
                3));
        }

        public override Task<DebtAnalysisContextResponse> GetAnalysisContextAsync(
            CancellationToken cancellationToken) =>
            Task.FromResult(new DebtAnalysisContextResponse(
                DateTimeOffset.UtcNow,
                420m,
                180m,
                3,
                1,
                1,
                1,
                [new DebtAnalysisCategoryResponse("FOOD", 420m, 180m, 3)],
                [new DebtAnalysisGroupResponse(
                    Guid.Parse("00000000-0000-0000-0000-000000000123"),
                    "Private family group",
                    420m,
                    180m,
                    3)],
                [new DebtAnalysisDriverResponse(
                    "FOOD",
                    Guid.Parse("00000000-0000-0000-0000-000000000123"),
                    "Private family group",
                    420m,
                    0m,
                    new DateOnly(2026, 7, 1),
                    true)]));

        public override Task<DebtReportResponse> GetReportAsync(
            DateOnly from,
            DateOnly to,
            CancellationToken cancellationToken) =>
            Task.FromResult(new DebtReportResponse(
                from,
                to,
                450m,
                200m,
                80m,
                2,
                1,
                [new DebtReportMonthResponse("2026-01", 450m, 200m, 80m, 3)],
                [new DebtReportCategoryResponse("TRAVEL", 450m, 200m, 80m, 3)],
                [new DebtReportItemResponse(
                    Guid.Parse("e6df8be5-0266-434d-b281-3546c91d661f"),
                    "Viagem compartilhada",
                    "TRAVEL",
                    450m,
                    200m,
                    80m,
                    "OPEN",
                    null,
                    new DateTimeOffset(2026, 1, 10, 12, 0, 0, TimeSpan.Zero))]));

        public override Task<SimplifiedSettlementResponse> GetSimplifiedSettlementsAsync(
            Guid? groupId,
            CancellationToken cancellationToken) =>
            Task.FromResult(new SimplifiedSettlementResponse(600m, 4, 2, []));

        public override Task<IReadOnlyList<PersonResponse>> GetPeopleAsync(
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<PersonResponse>>([]);

        public override Task<IReadOnlyList<DebtResponse>> GetDebtsAsync(
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<DebtResponse>>([]);

        public override Task<IReadOnlyList<FriendResponse>> GetFriendsAsync(
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<FriendResponse>>([]);

        public override Task<IReadOnlyList<FriendshipResponse>> GetIncomingFriendRequestsAsync(
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<FriendshipResponse>>([]);

        public override Task<IReadOnlyList<FriendshipResponse>> GetOutgoingFriendRequestsAsync(
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<FriendshipResponse>>([]);

        public override Task<IReadOnlyList<GroupResponse>> GetGroupsAsync(
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<GroupResponse>>([]);
    }
}
