using System.Buffers;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Threading.RateLimiting;
using FinanceControl.Bff.Auth;
using FinanceControl.Bff.Clients.Finance;
using Microsoft.AspNetCore.RateLimiting;

namespace FinanceControl.Bff.Endpoints;

internal static class FinanceImportEndpoints
{
    private const int MaxPdfBytes = 5 * 1024 * 1024;

    internal static void AddFinanceImportRateLimit(this RateLimiterOptions options)
    {
        options.AddPolicy("finance-pdf-import", context => RateLimitPartition.GetFixedWindowLimiter(
            context.User.FindFirstValue("sub") ?? ClientIp.PartitionKey(context.Connection.RemoteIpAddress),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 5,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));
    }

    internal static void MapFinanceImports(this RouteGroupBuilder finance)
    {
        var imports = finance.MapGroup("/imports").WithTags("PDF imports");
        imports.AddEndpointFilter(async (invocation, next) =>
        {
            invocation.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(invocation);
        });

        imports.MapPost("", UploadAsync)
            .WithName("UploadFinancePdf")
            .WithSummary("Upload a text PDF in BRL for review")
            .Accepts<Stream>("application/pdf")
            .RequireRateLimiting("finance-pdf-import")
            .Produces<ImportDraft>()
            .ProducesProblem(400).ProducesProblem(413).ProducesProblem(415)
            .ProducesProblem(422).ProducesProblem(429).ProducesProblem(502)
            .ProducesProblem(503).ProducesProblem(504);

        imports.MapGet("/{id:guid}", async (Guid id, IFinanceServiceClient client, CancellationToken ct) =>
                Results.Ok(await client.GetPdfImportAsync(id, ct)))
            .WithName("GetFinancePdfImport")
            .Produces<ImportDraft>()
            .ProducesProblem(404).ProducesProblem(502).ProducesProblem(503).ProducesProblem(504);

        imports.MapPut("/{id:guid}/items/{itemId:guid}", async (
                Guid id, Guid itemId, ImportEditRequest request, IFinanceServiceClient client, CancellationToken ct) =>
                Results.Ok(await client.EditPdfImportAsync(id, itemId, request, ct)))
            .WithName("EditFinancePdfImportItem")
            .Produces<ImportDraft>()
            .ProducesProblem(400).ProducesProblem(404).ProducesProblem(409)
            .ProducesProblem(502).ProducesProblem(503).ProducesProblem(504);

        imports.MapPost("/{id:guid}/confirm", async (
                Guid id, ImportConfirmRequest request, IFinanceServiceClient client, CancellationToken ct) =>
                Results.Ok(await client.ConfirmPdfImportAsync(id, request, ct)))
            .WithName("ConfirmFinancePdfImport")
            .Produces<ImportReceipt>()
            .ProducesProblem(400).ProducesProblem(404).ProducesProblem(409)
            .ProducesProblem(502).ProducesProblem(503).ProducesProblem(504);
    }

    private static async Task<IResult> UploadAsync(
        HttpRequest request, string kind, DateOnly? periodEnd, IFinanceServiceClient client, CancellationToken ct)
    {
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var type) ||
            !string.Equals(type.MediaType, "application/pdf", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Problem(statusCode: 415, title: "Expected application/pdf");
        }

        if (kind is not ("STATEMENT" or "CARD_BILL"))
        {
            return Results.Problem(statusCode: 400, title: "Invalid PDF document kind");
        }

        if (request.ContentLength > MaxPdfBytes)
        {
            return PdfTooLarge();
        }

        using var pdf = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            int count;
            while ((count = await request.Body.ReadAsync(buffer.AsMemory(), ct)) != 0)
            {
                if (pdf.Length + count > MaxPdfBytes)
                {
                    return PdfTooLarge();
                }

                pdf.Write(buffer.AsSpan(0, count));
            }

            pdf.Position = 0;
            return Results.Ok(await client.UploadPdfImportAsync(pdf, kind, periodEnd, ct));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static IResult PdfTooLarge() =>
        Results.Problem(statusCode: 413, title: "PDF too large", detail: "The PDF exceeds 5 MiB.");
}
