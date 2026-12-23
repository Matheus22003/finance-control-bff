using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FinanceControl.Bff.Clients;
using FinanceControl.Bff.Clients.Finance;
using FinanceControl.Bff.Contracts.Auth;
using FinanceControl.Bff.Notifications;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FinanceControl.Bff.Tests;

/// <summary>
/// Offline sync contract at the public BFF boundary: optional headers pass through, replays do not
/// publish the budget alert again, and the Finance Service 409 body reaches the client intact.
/// </summary>
public sealed class FinanceOfflineSyncApiTests(BffApplicationFactory factory) : IClassFixture<BffApplicationFactory>
{
    private static readonly Guid ExpenseId = Guid.Parse("e54edb88-3dc2-4534-b95b-f9c845683252");
    private static readonly Guid IncomeId = Guid.Parse("b04e4d90-6b5a-4b0e-9a55-3f5f6f1f2a10");
    private static readonly DateTimeOffset When = new(2026, 7, 31, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ListensToSyncHeaders_ForwardsThemToFinanceService_AndKeepsBehaviorWithoutThem()
    {
        var finance = new RecordingFinanceClient();
        using var app = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IFinanceServiceClient>();
            services.AddSingleton<IFinanceServiceClient>(finance);
        }));
        using var client = app.CreateClient();
        await LoginAsync(client);

        var key = Guid.NewGuid().ToString();
        using (var post = ExpensePost(key))
        {
            var response = await client.SendAsync(post);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            Assert.Equal("false", Assert.Single(response.Headers.GetValues("Idempotent-Replayed")));
            Assert.Equal(key, finance.LastIdempotencyKey);
            Assert.Null(finance.LastExpectedUpdatedAt);
        }

        // Same key again: the fake answers as a replay, like the Finance Service does.
        using (var replay = ExpensePost(key))
        {
            var response = await client.SendAsync(replay);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            Assert.Equal("true", Assert.Single(response.Headers.GetValues("Idempotent-Replayed")));
            Assert.Equal(key, finance.LastIdempotencyKey);
            Assert.Equal(1, finance.CreateExpenseCalls);
        }

        var expected = "2026-07-31T12:00:00.123456Z";
        using (var put = Json(HttpMethod.Put, $"/api/v1/finance/expenses/{ExpenseId}", new { description = "Mercado", amount = 180.00, transactionDate = "2026-07-31", category = "FOOD" }, ("X-Expected-Updated-At", expected)))
        {
            var response = await client.SendAsync(put);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(expected, finance.LastExpectedUpdatedAt);
        }

        using (var delete = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/finance/expenses/{ExpenseId}"))
        {
            delete.Headers.TryAddWithoutValidation("X-Expected-Updated-At", expected);
            var response = await client.SendAsync(delete);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            Assert.Equal(expected, finance.LastExpectedUpdatedAt);
        }

        using (var post = Json(HttpMethod.Post, "/api/v1/finance/incomes", new { description = "Salario", amount = 8000.00, transactionDate = "2026-07-05" }, ("Idempotency-Key", key)))
        {
            var response = await client.SendAsync(post);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            Assert.Equal(key, finance.LastIdempotencyKey);
        }

        using (var put = Json(HttpMethod.Put, $"/api/v1/finance/incomes/{IncomeId}", new { description = "Salario", amount = 8100.00, transactionDate = "2026-07-05" }, ("X-Expected-Updated-At", expected)))
        {
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(put)).StatusCode);
            Assert.Equal(expected, finance.LastExpectedUpdatedAt);
        }

        using (var delete = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/finance/incomes/{IncomeId}"))
        {
            delete.Headers.TryAddWithoutValidation("X-Expected-Updated-At", expected);
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(delete)).StatusCode);
            Assert.Equal(expected, finance.LastExpectedUpdatedAt);
        }

        // Without the headers: nothing is invented and the flags stay false.
        finance.LastIdempotencyKey = null;
        finance.LastExpectedUpdatedAt = null;
        var plainKey = Guid.NewGuid().ToString();
        using (var post = Json(HttpMethod.Post, "/api/v1/finance/expenses", new { description = "Mercado", amount = 180.00, transactionDate = "2026-07-31", category = "FOOD" }))
        {
            var response = await client.SendAsync(post);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            Assert.Equal("false", Assert.Single(response.Headers.GetValues("Idempotent-Replayed")));
            Assert.Null(finance.LastIdempotencyKey);
            Assert.NotEqual(plainKey, finance.LastIdempotencyKey);
        }

        using (var put = Json(HttpMethod.Put, $"/api/v1/finance/expenses/{ExpenseId}", new { description = "Mercado", amount = 180.00, transactionDate = "2026-07-31", category = "FOOD" }))
        {
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(put)).StatusCode);
            Assert.Null(finance.LastExpectedUpdatedAt);
        }
    }

    [Fact]
    public async Task ReplayedExpenseCreation_ReturnsTheSameExpenseAndDoesNotPublishTheBudgetAlertTwice()
    {
        var finance = new RecordingFinanceClient { BudgetBefore = 70m, BudgetAfterFirstWrite = 85m };
        using var app = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IFinanceServiceClient>();
            services.AddSingleton<IFinanceServiceClient>(finance);
        }));
        using var client = app.CreateClient();
        var token = await LoginAsync(client);
        var key = Guid.NewGuid().ToString();

        using var first = ExpensePost(key);
        first.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var firstResponse = await client.SendAsync(first);
        Assert.Equal(HttpStatusCode.Created, firstResponse.StatusCode);
        Assert.Equal("false", Assert.Single(firstResponse.Headers.GetValues("Idempotent-Replayed")));
        var firstBody = await firstResponse.Content.ReadAsStringAsync();
        var budgetReadsAfterFirst = finance.BudgetReads;

        using var replay = ExpensePost(key);
        replay.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var replayResponse = await client.SendAsync(replay);
        Assert.Equal(HttpStatusCode.Created, replayResponse.StatusCode);
        Assert.Equal("true", Assert.Single(replayResponse.Headers.GetValues("Idempotent-Replayed")));
        Assert.Equal(firstBody, await replayResponse.Content.ReadAsStringAsync());
        Assert.Equal(1, finance.CreateExpenseCalls);
        // First write read the budget before and after the create (2 reads) to detect the crossing;
        // the replay only read it before the create (1 more) and returned right after, publishing nothing.
        Assert.Equal(2, budgetReadsAfterFirst);
        Assert.Equal(3, finance.BudgetReads);

        using var list = new HttpRequestMessage(HttpMethod.Get, "/api/v1/notifications");
        list.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var listResponse = await client.SendAsync(list);
        listResponse.EnsureSuccessStatusCode();
        var notifications = await listResponse.Content.ReadFromJsonAsync<IReadOnlyList<NotificationResponse>>();
        var alert = Assert.Single(notifications!, notification => notification.Type == "BUDGET_WARNING");
        Assert.Contains("Alimenta", alert.Title);
        Assert.Contains("85%", alert.Message);
    }

    [Fact]
    public async Task FinanceServiceConflicts_ReachTheClientWithStatusAndProblemFieldsIntact()
    {
        var finance = new RecordingFinanceClient
        {
            Conflict = new UpstreamProblemDetails(
                "Stale version",
                "The Expense changed since it was read. The current state is in the current property.",
                new Dictionary<string, JsonElement>
                {
                    ["code"] = JsonDocument.Parse("\"STALE_VERSION\"").RootElement.Clone(),
                    ["current"] = JsonDocument.Parse($$"""
                        {"id":"{{ExpenseId}}","description":"Mercado maior","amount":200.00,"transactionDate":"2026-07-31","category":"FOOD","createdAt":"2026-07-31T12:00:00Z","updatedAt":"2026-07-31T12:05:00.654321Z"}
                        """).RootElement.Clone(),
                    ["correlationId"] = JsonDocument.Parse("\"61ec8ba6-c359-48c1-b2d7-f57ec7309369\"").RootElement.Clone()
                })
        };
        using var app = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IFinanceServiceClient>();
            services.AddSingleton<IFinanceServiceClient>(finance);
        }));
        using var client = app.CreateClient();
        await LoginAsync(client);

        using var put = Json(HttpMethod.Put, $"/api/v1/finance/expenses/{ExpenseId}", new { description = "Outra", amount = 1.00, transactionDate = "2026-01-01", category = "OTHER" }, ("X-Expected-Updated-At", "2026-07-31T12:00:00.123456Z"));
        var response = await client.SendAsync(put);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal(409, problem["status"]!.GetValue<int>());
        Assert.Equal("Stale version", problem["title"]!.GetValue<string>());
        Assert.Equal("STALE_VERSION", problem["code"]!.GetValue<string>());
        Assert.Equal("Mercado maior", problem["current"]!["description"]!.GetValue<string>());
        Assert.Equal(200.00m, problem["current"]!["amount"]!.GetValue<decimal>());
        Assert.Equal("2026-07-31T12:05:00.654321Z", problem["current"]!["updatedAt"]!.GetValue<string>());
        // The upstream extension is carried through, and the BFF keeps its own correlation id for the request.
        Assert.True(Guid.TryParse(problem["correlationId"]!.GetValue<string>(), out _));
    }

    [Fact]
    public async Task ReusedIdempotencyKeyConflict_ReachesTheClientWithCode()
    {
        var finance = new RecordingFinanceClient
        {
            Conflict = new UpstreamProblemDetails(
                "Idempotency key reused",
                "This Idempotency-Key was already used with a different request.",
                new Dictionary<string, JsonElement>
                {
                    ["code"] = JsonDocument.Parse("\"IDEMPOTENCY_KEY_REUSED\"").RootElement.Clone()
                })
        };
        using var app = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IFinanceServiceClient>();
            services.AddSingleton<IFinanceServiceClient>(finance);
        }));
        using var client = app.CreateClient();
        await LoginAsync(client);

        using var post = Json(HttpMethod.Post, "/api/v1/finance/incomes", new { description = "Salario", amount = 8000.00, transactionDate = "2026-07-05" }, ("Idempotency-Key", Guid.NewGuid().ToString()));
        var response = await client.SendAsync(post);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal("IDEMPOTENCY_KEY_REUSED", problem["code"]!.GetValue<string>());
        Assert.False(problem.ContainsKey("current"));
    }

    private static async Task<string> LoginAsync(HttpClient client)
    {
        using var loginResponse = await client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email = BffApplicationFactory.DemoEmail,
            password = BffApplicationFactory.DemoPassword
        });
        loginResponse.EnsureSuccessStatusCode();
        var login = await loginResponse.Content.ReadFromJsonAsync<LoginResponse>();
        var token = Assert.IsType<string>(login?.AccessToken);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return token;
    }

    private static HttpRequestMessage ExpensePost(string idempotencyKey) =>
        Json(HttpMethod.Post, "/api/v1/finance/expenses", new { description = "Mercado", amount = 175.90, transactionDate = "2026-07-31", category = "FOOD" }, ("Idempotency-Key", idempotencyKey));

    private static HttpRequestMessage Json(HttpMethod method, string path, object body, params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(method, path)
        {
            Content = JsonContent.Create(body)
        };
        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        return request;
    }

    private sealed class RecordingFinanceClient : FinanceServiceClientStub
    {
        private readonly Dictionary<string, bool> _seenKeys = new(StringComparer.Ordinal);

        public string? LastIdempotencyKey { get; set; }
        public string? LastExpectedUpdatedAt { get; set; }
        public int CreateExpenseCalls { get; private set; }
        public int BudgetReads { get; private set; }
        public decimal BudgetBefore { get; init; } = 10m;
        public decimal BudgetAfterFirstWrite { get; init; } = 20m;
        public UpstreamProblemDetails? Conflict { get; init; }

        // Like a real ledger: the budget only reflects the expense after the first write created it.
        public override Task<MonthlyBudgetResponse> GetMonthlyBudgetAsync(string? month, CancellationToken cancellationToken)
        {
            BudgetReads++;
            var usage = CreateExpenseCalls == 0 ? BudgetBefore : BudgetAfterFirstWrite;
            return Task.FromResult(Budget(month, usage));
        }

        public override Task<LedgerCreateResult<ExpenseResponse>> CreateExpenseAsync(ExpenseRequest request, CancellationToken cancellationToken, string? idempotencyKey = null)
        {
            LastIdempotencyKey = idempotencyKey;
            if (Conflict is not null)
            {
                throw new FinanceServiceException(FinanceServiceFailure.Rejected, "Finance Service returned HTTP 409.", upstreamStatusCode: 409, upstreamProblem: Conflict);
            }

            var replayed = idempotencyKey is not null && !_seenKeys.TryAdd(idempotencyKey, true);
            if (!replayed)
            {
                CreateExpenseCalls++;
            }

            return Task.FromResult(new LedgerCreateResult<ExpenseResponse>(
                new ExpenseResponse(ExpenseId, request.Description, request.Amount, request.TransactionDate, request.Category, When, When),
                replayed));
        }

        public override Task<LedgerCreateResult<IncomeResponse>> CreateIncomeAsync(IncomeRequest request, CancellationToken cancellationToken, string? idempotencyKey = null)
        {
            LastIdempotencyKey = idempotencyKey;
            if (Conflict is not null)
            {
                throw new FinanceServiceException(FinanceServiceFailure.Rejected, "Finance Service returned HTTP 409.", upstreamStatusCode: 409, upstreamProblem: Conflict);
            }

            var replayed = idempotencyKey is not null && !_seenKeys.TryAdd(idempotencyKey, true);
            return Task.FromResult(new LedgerCreateResult<IncomeResponse>(
                new IncomeResponse(IncomeId, request.Description, request.Amount, request.TransactionDate, When, When),
                replayed));
        }

        public override Task<ExpenseResponse> UpdateExpenseAsync(Guid id, ExpenseRequest request, CancellationToken cancellationToken, string? expectedUpdatedAt = null)
        {
            LastExpectedUpdatedAt = expectedUpdatedAt;
            if (Conflict is not null)
            {
                throw new FinanceServiceException(FinanceServiceFailure.Rejected, "Finance Service returned HTTP 409.", upstreamStatusCode: 409, upstreamProblem: Conflict);
            }

            return Task.FromResult(new ExpenseResponse(id, request.Description, request.Amount, request.TransactionDate, request.Category, When, When));
        }

        public override Task DeleteExpenseAsync(Guid id, CancellationToken cancellationToken, string? expectedUpdatedAt = null)
        {
            LastExpectedUpdatedAt = expectedUpdatedAt;
            return Task.CompletedTask;
        }

        public override Task<IncomeResponse> UpdateIncomeAsync(Guid id, IncomeRequest request, CancellationToken cancellationToken, string? expectedUpdatedAt = null)
        {
            LastExpectedUpdatedAt = expectedUpdatedAt;
            return Task.FromResult(new IncomeResponse(id, request.Description, request.Amount, request.TransactionDate, When, When));
        }

        public override Task DeleteIncomeAsync(Guid id, CancellationToken cancellationToken, string? expectedUpdatedAt = null)
        {
            LastExpectedUpdatedAt = expectedUpdatedAt;
            return Task.CompletedTask;
        }

        private static MonthlyBudgetResponse Budget(string? month, decimal usagePercentage) =>
            new(month ?? "2026-07", 1_000m, 1_000m * usagePercentage / 100m, 1_000m - (1_000m * usagePercentage / 100m),
                [new BudgetCategoryResponse("FOOD", "Alimentação", 1_000m, 1_000m * usagePercentage / 100m, 1_000m - (1_000m * usagePercentage / 100m), usagePercentage)]);
    }
}
