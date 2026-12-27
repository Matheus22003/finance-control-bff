using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using FinanceControl.Bff.Clients.Debt;
using FinanceControl.Bff.Clients.Finance;
using FinanceControl.Bff.Contracts.Auth;
using FinanceControl.Bff.Contracts.Reports;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FinanceControl.Bff.Tests;

// UX-009b, criterion C09b (CRITERIOS-ITEM16-REMEDIO-E-UX-009B-20261227): the best month is the one with the
// highest balance among the months that had movement; a month without income and without expense is never
// highlighted, and a window with no movement at all has no best month (null).
public sealed class ReportHighlightsBestMonthTests(BffApplicationFactory factory) : IClassFixture<BffApplicationFactory>
{
    [Fact]
    public async Task WindowWithNoMovement_ReturnsNullBestMonth_AndKeepsEveryMonth()
    {
        // C09b proof 1 (mutation: plain MaxBy makes this fail) — the 13 empty periods measured on the device.
        var months = Months(
            ("2025-06", 0m, 0m),
            ("2025-07", 0m, 0m),
            ("2025-08", 0m, 0m),
            ("2025-09", 0m, 0m),
            ("2025-10", 0m, 0m),
            ("2025-11", 0m, 0m));
        using var app = WithFinanceReport(months);
        using var client = app.CreateClient();
        var token = await LoginAsync(client);

        var overview = await GetOverviewAsync(client, token, "2025-06", "2025-11");

        Assert.Null(overview.Highlights.BestBalanceMonth);
        Assert.Equal(6, overview.Finance.Months.Count);
        Assert.Equal(months.Select(month => month.ReferenceMonth), overview.Finance.Months.Select(month => month.ReferenceMonth));
    }

    [Fact]
    public async Task ZeroMonthsBesideANegativeMonth_PicksTheMonthWithMovement()
    {
        // C09b proof 2 (mutation: plain MaxBy makes this fail) — today's real case: jul-dec 2026, December -43.75.
        var months = Months(
            ("2026-07", 0m, 0m),
            ("2026-08", 0m, 0m),
            ("2026-09", 0m, 0m),
            ("2026-10", 0m, 0m),
            ("2026-11", 0m, 0m),
            ("2026-12", 0m, 43.75m));
        using var app = WithFinanceReport(months);
        using var client = app.CreateClient();
        var token = await LoginAsync(client);

        var overview = await GetOverviewAsync(client, token, "2026-07", "2026-12");

        Assert.Equal("2026-12", overview.Highlights.BestBalanceMonth);
        Assert.Equal(6, overview.Finance.Months.Count);
    }

    [Fact]
    public async Task EveryMonthWithMovementAndAllNegative_PicksTheSmallestLoss()
    {
        // C09b proof 3 — null would erase useful information; the least bad month is still the best of those there were.
        var months = Months(
            ("2026-01", 100m, 300m),
            ("2026-02", 100m, 150m),
            ("2026-03", 200m, 250m));
        using var app = WithFinanceReport(months);
        using var client = app.CreateClient();
        var token = await LoginAsync(client);

        var overview = await GetOverviewAsync(client, token, "2026-01", "2026-03");

        Assert.Equal("2026-02", overview.Highlights.BestBalanceMonth);
    }

    [Fact]
    public async Task SeveralMonthsWithMovement_KeepsTheHighestBalance_AndTiesKeepTheFirst()
    {
        // The unchanged behaviour: among the months with movement the highest balance wins; a tie keeps the first.
        var months = Months(
            ("2026-01", 0m, 0m),
            ("2026-02", 500m, 100m),
            ("2026-03", 100m, 50m),
            ("2026-04", 500m, 100m));
        using var app = WithFinanceReport(months);
        using var client = app.CreateClient();
        var token = await LoginAsync(client);

        var overview = await GetOverviewAsync(client, token, "2026-01", "2026-04");

        Assert.Equal("2026-02", overview.Highlights.BestBalanceMonth);
        Assert.Equal(4, overview.Finance.Months.Count);
    }

    [Fact]
    public async Task CsvExport_IsByteForByteUnchanged_WithAndWithoutMovement()
    {
        // C09b proof 5 — the CSV does not read highlights, so it is the same bytes (BOM included) before and after.
        // Expected bytes are the ones the BFF produced for these fixtures before the change, captured from the endpoint.
        var withMovement = Months(
            ("2026-07", 0m, 0m),
            ("2026-08", 0m, 0m),
            ("2026-09", 0m, 0m),
            ("2026-10", 0m, 0m),
            ("2026-11", 0m, 0m),
            ("2026-12", 0m, 43.75m));
        using var app = WithFinanceReport(withMovement);
        using var client = app.CreateClient();
        var token = await LoginAsync(client);

        var csv = await ExportCsvAsync(client, token, "2026-07", "2026-12");

        var expected = string.Join(Environment.NewLine,
            "Secao;Referencia;Receitas;Despesas;Saldo;A pagar;A receber;Volume",
            "\"Mensal\";\"2026-07\";0.00;0.00;0.00;0.00;0.00;0.00",
            "\"Mensal\";\"2026-08\";0.00;0.00;0.00;0.00;0.00;0.00",
            "\"Mensal\";\"2026-09\";0.00;0.00;0.00;0.00;0.00;0.00",
            "\"Mensal\";\"2026-10\";0.00;0.00;0.00;0.00;0.00;0.00",
            "\"Mensal\";\"2026-11\";0.00;0.00;0.00;0.00;0.00;0.00",
            "\"Mensal\";\"2026-12\";0.00;43.75;-43.75;0.00;0.00;0.00",
            "\"Categoria financeira\";\"Alimentação\";0.00;43.75;-43.75;0.00;0.00;0.00") + Environment.NewLine;
        var preamble = new byte[] { 0xEF, 0xBB, 0xBF };
        Assert.Equal(preamble.Concat(Encoding.UTF8.GetBytes(expected)), csv);
    }

    private static IReadOnlyList<FinanceReportMonthResponse> Months(params (string Month, decimal Income, decimal Expenses)[] rows) =>
        rows.Select(row => new FinanceReportMonthResponse(row.Month, row.Income, row.Expenses, row.Income - row.Expenses)).ToList();

    private WebApplicationFactory<Program> WithFinanceReport(IReadOnlyList<FinanceReportMonthResponse> months)
    {
        var finance = new MultiMonthFinanceClient(months);
        return factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IFinanceServiceClient>();
            services.AddSingleton<IFinanceServiceClient>(finance);
            services.RemoveAll<IDebtServiceClient>();
            services.AddSingleton<IDebtServiceClient>(new NoDebtClient());
        }));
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
        return login!.AccessToken!;
    }

    private static async Task<ReportOverviewResponse> GetOverviewAsync(HttpClient client, string token, string from, string to)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get, $"/api/v1/reports/overview?from={from}&to={to}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var overview = await response.Content.ReadFromJsonAsync<ReportOverviewResponse>();
        return overview!;
    }

    private static async Task<byte[]> ExportCsvAsync(HttpClient client, string token, string from, string to)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get, $"/api/v1/reports/export.csv?from={from}&to={to}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        Assert.Equal("text/csv", response.Content.Headers.ContentType?.MediaType);
        return await response.Content.ReadAsByteArrayAsync();
    }

    private sealed class NoDebtClient : DebtServiceClientStub
    {
        public override Task<DebtReportResponse> GetReportAsync(DateOnly from, DateOnly to, CancellationToken cancellationToken) =>
            Task.FromResult(new DebtReportResponse(from, to, 0m, 0m, 0m, 0, 0, [], [], []));
    }

    private sealed class MultiMonthFinanceClient(IReadOnlyList<FinanceReportMonthResponse> months) : FinanceServiceClientStub
    {
        public override Task<FinanceReportResponse> GetReportAsync(
            string fromMonth,
            string toMonth,
            CancellationToken cancellationToken) =>
            Task.FromResult(new FinanceReportResponse(
                fromMonth,
                toMonth,
                months.Sum(month => month.TotalIncome),
                months.Sum(month => month.TotalExpenses),
                months.Sum(month => month.Balance),
                0m,
                0,
                months.Count(month => month.TotalExpenses != 0m),
                months,
                [new FinanceReportCategoryResponse("FOOD", "Alimentação", months.Sum(month => month.TotalExpenses), 100m)],
                []));
    }
}
