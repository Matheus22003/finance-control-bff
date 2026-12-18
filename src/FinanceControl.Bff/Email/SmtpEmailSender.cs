using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;

namespace FinanceControl.Bff.Email;

public sealed class SmtpEmailSender(IOptions<EmailOptions> options) : IApplicationEmailSender, IQaEmailTransport
{
    private readonly EmailOptions _options = options.Value;

    public Task SendAsync(string recipientAddress, string recipientName, string subject, string htmlBody,
        CancellationToken cancellationToken) => SendCoreAsync(recipientAddress, recipientName, subject, htmlBody, cancellationToken);

    string IQaEmailTransport.Transport => "smtp";
    Task IQaEmailTransport.SendQaAsync(string correlation, string address, string name, string subject, string html,
        CancellationToken cancellationToken) => SendCoreAsync(address, name, subject, html, cancellationToken, correlation);

    private async Task SendCoreAsync(
        string recipientAddress,
        string recipientName,
        string subject,
        string htmlBody,
        CancellationToken cancellationToken, string? correlation = null)
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(_options.FromName, _options.FromAddress));
        message.To.Add(new MailboxAddress(recipientName, recipientAddress));
        message.Subject = subject;
        if (correlation is not null) message.MessageId = $"{correlation}@finance-control.invalid";
        message.Body = new BodyBuilder
        {
            HtmlBody = htmlBody,
            TextBody = "Esta mensagem contém um link de segurança do Finance Control. " +
                       "Abra a versão HTML do e-mail para continuar."
        }.ToMessageBody();

        using var client = new SmtpClient();
        try
        {
            await client.ConnectAsync(
                _options.Host,
                _options.Port,
                ToSecureSocketOptions(_options.Security),
                cancellationToken);

            if (!string.IsNullOrWhiteSpace(_options.UserName))
            {
                await client.AuthenticateAsync(_options.UserName, _options.Password, cancellationToken);
            }

            try { await client.SendAsync(message, cancellationToken); }
            catch (SmtpCommandException ex) when (correlation is not null && (int)ex.StatusCode is >= 500 and <= 599 &&
                ex.ErrorCode is SmtpErrorCode.SenderNotAccepted or SmtpErrorCode.RecipientNotAccepted or SmtpErrorCode.MessageNotAccepted)
            {
                throw new QaSubmissionRejectedException("smtp", ex.ErrorCode.ToString(), (int)ex.StatusCode);
            }
            await client.DisconnectAsync(true, cancellationToken);
        }
        catch (SmtpCommandException exception)
        {
            throw EmailDeliveryException.FromSmtpStatus((int)exception.StatusCode, exception);
        }
    }

    private static SecureSocketOptions ToSecureSocketOptions(SmtpSecurityMode security) => security switch
    {
        SmtpSecurityMode.None => SecureSocketOptions.None,
        SmtpSecurityMode.StartTls => SecureSocketOptions.StartTls,
        SmtpSecurityMode.SslOnConnect => SecureSocketOptions.SslOnConnect,
        _ => throw new ArgumentOutOfRangeException(nameof(security), security, "Unknown SMTP security mode.")
    };
}
