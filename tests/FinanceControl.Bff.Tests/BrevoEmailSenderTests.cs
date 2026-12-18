using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using FinanceControl.Bff.Email;
using Microsoft.Extensions.Options;

namespace FinanceControl.Bff.Tests;

public sealed class BrevoEmailSenderTests
{
    [Fact]
    public async Task SendAsyncPostsTransactionalEmailWithApiKey()
    {
        var handler = new RecordingHandler();
        using var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://api.brevo.com/v3/")
        };
        var options = Options.Create(new EmailOptions
        {
            Provider = EmailOptions.BrevoProvider,
            FromAddress = "no-reply@example.com",
            FromName = "Finance Control",
            ApiKey = "test-api-key",
            FrontendBaseUrl = "https://finance-control.pages.dev"
        });
        var sender = new BrevoEmailSender(httpClient, options);

        await sender.SendAsync(
            "person@example.com",
            "Person",
            "Confirm your account",
            "<strong>Confirm</strong>",
            CancellationToken.None);

        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.Equal("https://api.brevo.com/v3/smtp/email", handler.RequestUri?.ToString());
        Assert.Equal("test-api-key", handler.ApiKey);

        using var payload = JsonDocument.Parse(Assert.IsType<string>(handler.Body));
        Assert.Equal("no-reply@example.com", payload.RootElement.GetProperty("sender").GetProperty("email").GetString());
        Assert.Equal("person@example.com", payload.RootElement.GetProperty("to")[0].GetProperty("email").GetString());
        Assert.Equal("Confirm your account", payload.RootElement.GetProperty("subject").GetString());
        Assert.Equal("<strong>Confirm</strong>", payload.RootElement.GetProperty("htmlContent").GetString());
        Assert.False(payload.RootElement.TryGetProperty("tags", out _));
    }

    [Fact]
    public async Task QaSubmissionUsesTheBrevoTransactionalTag()
    {
        var handler = new RecordingHandler();
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://api.brevo.com/v3/") };
        IQaEmailTransport sender = new BrevoEmailSender(client, Options.Create(new EmailOptions
        { FromAddress = "sender@example.com", FromName = "Synthetic", ApiKey = "synthetic" }));
        var tag = $"fcqa2-{Guid.NewGuid():N}";
        await sender.SendQaAsync(tag, "recipient@example.com", "Synthetic", "test", "test", default);
        using var payload = JsonDocument.Parse(handler.Body!);
        Assert.Equal(tag, Assert.Single(payload.RootElement.GetProperty("tags").EnumerateArray()).GetString());
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, false, "email_provider_http_401")]
    [InlineData(HttpStatusCode.BadRequest, false, "email_provider_http_400")]
    [InlineData(HttpStatusCode.TooManyRequests, true, "email_provider_http_429")]
    [InlineData(HttpStatusCode.ServiceUnavailable, true, "email_provider_http_503")]
    public async Task SendAsyncClassifiesProviderFailures(
        HttpStatusCode statusCode,
        bool expectedTransient,
        string expectedFailureCode)
    {
        var handler = new RecordingHandler(statusCode, TimeSpan.FromMinutes(7));
        using var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://api.brevo.com/v3/")
        };
        var options = Options.Create(new EmailOptions
        {
            Provider = EmailOptions.BrevoProvider,
            FromAddress = "no-reply@example.com",
            FromName = "Finance Control",
            ApiKey = "test-api-key",
            FrontendBaseUrl = "https://finance-control.pages.dev"
        });
        var sender = new BrevoEmailSender(httpClient, options);

        var exception = await Assert.ThrowsAsync<EmailDeliveryException>(() => sender.SendAsync(
            "person@example.com",
            "Person",
            "Confirm your account",
            "<strong>Confirm</strong>",
            CancellationToken.None));

        Assert.Equal(expectedTransient, exception.IsTransient);
        Assert.Equal(expectedFailureCode, exception.FailureCode);
        Assert.Equal(TimeSpan.FromMinutes(7), exception.RetryDelay);
    }

    [Theory]
    [InlineData(400, "invalid_parameter", true)]
    [InlineData(400, "missing_parameter", true)]
    [InlineData(400, "bad_request", false)]
    [InlineData(408, "invalid_parameter", false)]
    [InlineData(429, "invalid_parameter", false)]
    [InlineData(503, "invalid_parameter", false)]
    public async Task QaRecognizesOnlyDocumentedRequestValidation(int status, string code, bool rejection)
    {
        using var client = new HttpClient(new RecordingHandler((HttpStatusCode)status) { ValidationCode = code })
        { BaseAddress = new Uri("https://api.brevo.com/v3/") };
        IQaEmailTransport sender = new BrevoEmailSender(client, Options.Create(new EmailOptions
        { FromAddress = "sender@example.com", FromName = "Synthetic", ApiKey = "synthetic" }));
        var error = await Record.ExceptionAsync(() => sender.SendQaAsync("fcqa2-test", "recipient@example.com",
            "Synthetic", "test", "test", default));
        Assert.NotNull(error);
        Assert.Equal(rejection, error is QaSubmissionRejectedException);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _statusCode;
        private readonly TimeSpan? _retryAfter;

        public RecordingHandler(
            HttpStatusCode statusCode = HttpStatusCode.Created,
            TimeSpan? retryAfter = null)
        {
            _statusCode = statusCode;
            _retryAfter = retryAfter;
        }

        public HttpMethod? Method { get; private set; }
        public Uri? RequestUri { get; private set; }
        public string? ApiKey { get; private set; }
        public string? Body { get; private set; }
        public string? ValidationCode { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Method = request.Method;
            RequestUri = request.RequestUri;
            ApiKey = request.Headers.GetValues("api-key").Single();
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);

            var response = new HttpResponseMessage(_statusCode)
            {
                Content = ValidationCode is null ? new StringContent("{\"messageId\":\"test\"}")
                    : new StringContent(JsonSerializer.Serialize(new { code = ValidationCode }), System.Text.Encoding.UTF8, "application/json")
            };
            if (_retryAfter is { } retryAfter)
            {
                response.Headers.RetryAfter = new RetryConditionHeaderValue(retryAfter);
            }

            return response;
        }
    }
}
