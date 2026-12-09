using System.Collections.Concurrent;
using FinanceControl.Bff.Email;

namespace FinanceControl.Bff.Tests;

public sealed class TestEmailSender : IApplicationEmailSender
{
    private readonly ConcurrentQueue<SentEmail> _messages = new();

    public IReadOnlyList<SentEmail> Messages => _messages.ToArray();

    public string? FailingRecipient { get; set; }

    public Exception? FailureException { get; set; }

    public Task SendAsync(
        string recipientAddress,
        string recipientName,
        string subject,
        string htmlBody,
        CancellationToken cancellationToken)
    {
        if (string.Equals(FailingRecipient, recipientAddress, StringComparison.OrdinalIgnoreCase))
        {
            throw FailureException ?? new InvalidOperationException(
                "The test email sender is configured to fail for this recipient.");
        }

        _messages.Enqueue(new SentEmail(recipientAddress, recipientName, subject, htmlBody));
        return Task.CompletedTask;
    }
}

public sealed record SentEmail(
    string RecipientAddress,
    string RecipientName,
    string Subject,
    string HtmlBody);
