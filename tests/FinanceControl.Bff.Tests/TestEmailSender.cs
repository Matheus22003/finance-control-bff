using System.Collections.Concurrent;
using FinanceControl.Bff.Email;

namespace FinanceControl.Bff.Tests;

public sealed class TestEmailSender : IApplicationEmailSender, IQaInvitationSender
{
    private readonly ConcurrentQueue<SentEmail> _messages = new();

    public IReadOnlyList<SentEmail> Messages => _messages.ToArray();

    public string? FailingRecipient { get; set; }

    public Exception? FailureException { get; set; }

    public Func<CancellationToken, Task>? BeforeSendAsync { get; set; }

    Task IQaInvitationSender.SendInvitationAsync(Guid operation, string authorizationDirectory, string address, string name, string subject, string html,
        CancellationToken cancellationToken) => SendAsync(address, name, subject, html, cancellationToken);

    public async Task SendAsync(
        string recipientAddress,
        string recipientName,
        string subject,
        string htmlBody,
        CancellationToken cancellationToken)
    {
        if (BeforeSendAsync is { } beforeSend) await beforeSend(cancellationToken);
        if (string.Equals(FailingRecipient, recipientAddress, StringComparison.OrdinalIgnoreCase))
        {
            // The fake explicitly rejects without accepting. Unknown transport
            // exceptions are tested separately and must NOT schedule a retry.
            throw FailureException ?? new EmailDeliveryException("email_provider_http_429", isTransient: true);
        }

        _messages.Enqueue(new SentEmail(recipientAddress, recipientName, subject, htmlBody));
    }
}

public sealed record SentEmail(
    string RecipientAddress,
    string RecipientName,
    string Subject,
    string HtmlBody);
