namespace FinanceControl.Bff.Email;

public interface IApplicationEmailSender
{
    Task SendAsync(
        string recipientAddress,
        string recipientName,
        string subject,
        string htmlBody,
        CancellationToken cancellationToken);
}

internal interface IQaEmailTransport
{
    string Transport { get; }
    Task SendQaAsync(string correlation, string address, string name, string subject, string html,
        CancellationToken cancellationToken);
}

internal interface IQaInvitationSender
{
    Task SendInvitationAsync(Guid operation, string address, string name, string subject, string html,
        CancellationToken cancellationToken);
}
