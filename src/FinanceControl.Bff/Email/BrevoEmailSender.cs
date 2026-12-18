using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace FinanceControl.Bff.Email;

public sealed class BrevoEmailSender(HttpClient httpClient, IOptions<EmailOptions> options)
    : IApplicationEmailSender, IQaEmailTransport
{
    private readonly EmailOptions _options = options.Value;

    public Task SendAsync(string recipientAddress, string recipientName, string subject, string htmlBody,
        CancellationToken cancellationToken) => SendCoreAsync(recipientAddress, recipientName, subject, htmlBody, cancellationToken);

    string IQaEmailTransport.Transport => "brevo";
    Task IQaEmailTransport.SendQaAsync(string correlation, string address, string name, string subject, string html,
        CancellationToken cancellationToken) => SendCoreAsync(address, name, subject, html, cancellationToken, correlation);

    private async Task SendCoreAsync(
        string recipientAddress,
        string recipientName,
        string subject,
        string htmlBody,
        CancellationToken cancellationToken, string? correlation = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "smtp/email");
        request.Headers.Add("api-key", _options.ApiKey);
        var payload = new Dictionary<string, object>
        {
            ["sender"] = new
            {
                email = _options.FromAddress,
                name = _options.FromName
            },
            ["to"] = new[]
            {
                new
                {
                    email = recipientAddress,
                    name = recipientName
                }
            },
            ["subject"] = subject,
            ["htmlContent"] = htmlBody
        };
        if (correlation is not null) payload["tags"] = new[] { correlation };
        request.Content = JsonContent.Create(payload);

        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            if (correlation is not null && (int)response.StatusCode == 400 &&
                await HasSubmissionValidationErrorAsync(response.Content, cancellationToken))
                throw new QaSubmissionRejectedException("brevo", "request-validation", 400);
            throw EmailDeliveryException.FromHttpResponse(
                response.StatusCode,
                response.Headers.RetryAfter);
        }
    }

    private static async Task<bool> HasSubmissionValidationErrorAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentType?.MediaType != "application/json" || content.Headers.ContentLength is > 4096) return false;
        await using var input = await content.ReadAsStreamAsync(cancellationToken);
        var buffer = new byte[4097];
        var count = await input.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken);
        if (count > 4096) return false;
        try
        {
            using var json = JsonDocument.Parse(buffer.AsMemory(0, count));
            return json.RootElement.ValueKind == JsonValueKind.Object &&
                json.RootElement.EnumerateObject().Count(p => p.NameEquals("code")) == 1 &&
                json.RootElement.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String &&
                code.GetString() is "invalid_parameter" or "missing_parameter";
        }
        catch (JsonException) { return false; }
    }
}
