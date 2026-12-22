using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FinanceControl.Bff.Clients.Finance;
using FinanceControl.Bff.Contracts.Auth;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FinanceControl.Bff.Tests;

public sealed class FinanceImportTests(BffApplicationFactory factory) : IClassFixture<BffApplicationFactory>
{
    [Fact]
    public async Task UploadRequiresAuthenticationAndForwardsOnlyBoundedRawPdf()
    {
        var finance = new RecordingFinanceClient();
        using var app = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IFinanceServiceClient>();
            services.AddSingleton<IFinanceServiceClient>(finance);
        }));
        using var client = app.CreateClient();
        const string path = "/api/v1/finance/imports?kind=STATEMENT&periodEnd=2026-12-22";
        byte[] fakePdf = "%PDF-1.4 test"u8.ToArray();

        using var anonymous = await client.PostAsync(path, Pdf(fakePdf));
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Null(finance.Received);

        using var loginResponse = await client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email = BffApplicationFactory.DemoEmail,
            password = BffApplicationFactory.DemoPassword
        });
        loginResponse.EnsureSuccessStatusCode();
        var login = await loginResponse.Content.ReadFromJsonAsync<LoginResponse>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login!.AccessToken);

        using var wrongMedia = await client.PostAsJsonAsync(path, new { file = "fake" });
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, wrongMedia.StatusCode);
        using var tooLarge = await client.PostAsync(path, Pdf(new byte[5 * 1024 * 1024 + 1]));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);
        Assert.Null(finance.Received);

        using var upload = await client.PostAsync(path, Pdf(fakePdf));
        upload.EnsureSuccessStatusCode();
        Assert.True(upload.Headers.CacheControl?.NoStore);
        Assert.Equal(fakePdf, finance.Received);
        Assert.Equal("STATEMENT", finance.Kind);
        Assert.Equal(new DateOnly(2026, 12, 22), finance.PeriodEnd);
    }

    private static ByteArrayContent Pdf(byte[] bytes)
    {
        return new ByteArrayContent(bytes)
        {
            Headers = { ContentType = new MediaTypeHeaderValue("application/pdf") }
        };
    }

    private sealed class RecordingFinanceClient : FinanceServiceClientStub
    {
        public byte[]? Received { get; private set; }
        public string? Kind { get; private set; }
        public DateOnly? PeriodEnd { get; private set; }

        public override async Task<ImportDraft> UploadPdfImportAsync(
            Stream pdf, string kind, DateOnly? periodEnd, CancellationToken ct)
        {
            using var copy = new MemoryStream();
            await pdf.CopyToAsync(copy, ct);
            Received = copy.ToArray();
            Kind = kind;
            PeriodEnd = periodEnd;
            return new ImportDraft(Guid.NewGuid(), kind, "REVIEW", DateTimeOffset.UtcNow.AddDays(1), 0, [], null);
        }
    }
}
