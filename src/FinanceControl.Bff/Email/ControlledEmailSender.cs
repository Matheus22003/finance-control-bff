namespace FinanceControl.Bff.Email;

public sealed class EmailDispatchPausedException() : Exception("Email delivery is temporarily paused.");
public sealed class EmailDeliveryUncertainException(Exception innerException)
    : Exception("Email delivery requires operator reconciliation.", innerException);

// Decorates the single application interface: password reset, email change,
// notification delivery and the outbox all share the same admission barrier.
public sealed class ControlledEmailSender(
    IApplicationEmailSender sender, EmailDispatchController controller) : IApplicationEmailSender
{
    public async Task SendAsync(string recipientAddress, string recipientName,
        string subject, string htmlBody, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var operation = controller.TryBegin("delivery")
            ?? throw new EmailDispatchPausedException();
        try
        {
            await sender.SendAsync(recipientAddress, recipientName, subject, htmlBody, cancellationToken);
            operation.Complete();
        }
        catch (EmailDeliveryException exception) when (IsDefiniteRejection(exception))
        {
            operation.Complete();
            throw;
        }
        catch (Exception exception)
        {
            // Timeout, cancellation, disconnect or server error may follow an
            // acceptance. Leave a durable unresolved entry; never retry blindly.
            throw new EmailDeliveryUncertainException(exception);
        }
    }

    private static bool IsDefiniteRejection(EmailDeliveryException exception) =>
        exception.FailureCode.StartsWith("email_provider_smtp_", StringComparison.Ordinal) ||
        (exception.FailureCode.StartsWith("email_provider_http_", StringComparison.Ordinal) &&
         int.TryParse(exception.FailureCode[20..], out var code) && code is >= 400 and < 500 && code != 408);
}
