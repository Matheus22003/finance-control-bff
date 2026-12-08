using System.Net;
using System.Net.Http.Headers;

namespace FinanceControl.Bff.Email;

public sealed class EmailDeliveryException : Exception
{
    public EmailDeliveryException(
        string failureCode,
        bool isTransient,
        TimeSpan? retryDelay = null,
        Exception? innerException = null)
        : base("The email provider could not accept the message.", innerException)
    {
        FailureCode = failureCode;
        IsTransient = isTransient;
        RetryDelay = retryDelay;
    }

    public string FailureCode { get; }

    public bool IsTransient { get; }

    public TimeSpan? RetryDelay { get; }

    public static EmailDeliveryException FromHttpResponse(
        HttpStatusCode statusCode,
        RetryConditionHeaderValue? retryAfter)
    {
        var numericStatus = (int)statusCode;
        var retryDelay = retryAfter?.Delta;
        if (retryDelay is null && retryAfter?.Date is { } retryAt)
        {
            retryDelay = retryAt - DateTimeOffset.UtcNow;
        }

        return new EmailDeliveryException(
            $"email_provider_http_{numericStatus}",
            numericStatus is 408 or 429 || numericStatus >= 500,
            retryDelay,
            new HttpRequestException(
                "The email provider returned a non-success status.",
                null,
                statusCode));
    }

    public static EmailDeliveryException FromSmtpStatus(int statusCode, Exception innerException) =>
        new(
            $"email_provider_smtp_{statusCode}",
            statusCode is >= 400 and < 500,
            innerException: innerException);
}
