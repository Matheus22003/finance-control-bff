using System.Net.Http.Json;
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
            throw EmailDeliveryException.FromHttpResponse(
                response.StatusCode,
                response.Headers.RetryAfter);
        }
    }
}
