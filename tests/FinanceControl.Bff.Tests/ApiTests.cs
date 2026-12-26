using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FinanceControl.Bff.Auth;
using FinanceControl.Bff.Clients;
using FinanceControl.Bff.Clients.Debt;
using FinanceControl.Bff.Clients.Finance;
using FinanceControl.Bff.Contracts.Auth;
using FinanceControl.Bff.Contracts.Ai;
using FinanceControl.Bff.Contracts.Dashboard;
using FinanceControl.Bff.Contracts.Reports;
using FinanceControl.Bff.Contracts.Users;
using FinanceControl.Bff.Email;
using FinanceControl.Bff.Notifications;
using FinanceControl.Bff.Observability;
using FinanceControl.Bff.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.WebUtilities;

namespace FinanceControl.Bff.Tests;

public sealed class ApiTests(BffApplicationFactory factory) : IClassFixture<BffApplicationFactory>
{
    private const string RegistrationMessage =
        "If a new account was created, check your email for confirmation instructions. " +
        "If you already have an account, sign in or recover access.";

    private readonly BffApplicationFactory _factory = factory;
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task Health_IsPublicAndHealthy()
    {
        var response = await _client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);

        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Healthy", payload.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Dashboard_WithoutToken_ReturnsProblemDetails()
    {
        var correlationId = Guid.Parse("202cc9fa-bf56-405a-a0f1-4961344224b8").ToString("D");
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/dashboard");
        request.Headers.Add(CorrelationIdMiddleware.HeaderName, correlationId);
        var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(correlationId, response.Headers.GetValues(CorrelationIdMiddleware.HeaderName).Single());

        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(401, payload.RootElement.GetProperty("status").GetInt32());
        Assert.True(payload.RootElement.TryGetProperty("traceId", out _));
        Assert.Equal(correlationId, payload.RootElement.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task InvalidCorrelationId_IsReplacedWithGeneratedIdentifier()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/health");
        request.Headers.TryAddWithoutValidation(CorrelationIdMiddleware.HeaderName, "not-a-valid-id");

        var response = await _client.SendAsync(request);

        response.EnsureSuccessStatusCode();
        var generatedValue = response.Headers.GetValues(CorrelationIdMiddleware.HeaderName).Single();
        Assert.True(Guid.TryParse(generatedValue, out _));
        Assert.NotEqual("not-a-valid-id", generatedValue);
    }

    [Fact]
    public async Task TransactionConversion_RequiresJwtAndReturnsConvertedRecord()
    {
        var sourceId = Guid.Parse("907888b3-81cc-44aa-805f-a6b114acfc30");
        var requestBody = new TransactionConversionRequest(
            "INCOME",
            "EXPENSE",
            "Market",
            175.90m,
            new DateOnly(2026, 7, 31),
            "FOOD");

        var unauthorized = await _client.PostAsJsonAsync(
            $"/api/v1/finance/transactions/{sourceId}/conversion",
            requestBody);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        var token = await AuthenticateAsync(_client);
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/v1/finance/transactions/{sourceId}/conversion")
        {
            Content = JsonContent.Create(requestBody)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var conversion = await response.Content.ReadFromJsonAsync<TransactionConversionResponse>();
        Assert.NotNull(conversion);
        Assert.Equal(sourceId, conversion.SourceId);
        Assert.Equal("INCOME", conversion.SourceType);
        Assert.Equal("EXPENSE", conversion.Type);
        Assert.Equal(requestBody.Category, conversion.Category);
    }

    [Fact]
    public async Task AiAnalysis_RequiresJwtAndReturnsSanitizedInsights()
    {
        var unauthorized = await _client.PostAsJsonAsync(
            "/api/v1/ai/analyze",
            new AiAnalysisRequest("2026-07"));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        var token = await AuthenticateAsync(_client);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/ai/analyze")
        {
            Content = JsonContent.Create(new AiAnalysisRequest("2026-07"))
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await _client.SendAsync(request);

        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync();
        var analysis = JsonSerializer.Deserialize<AiAnalysisResponse>(body,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(analysis);
        Assert.Equal("mock", analysis.Provider);
        Assert.Equal(420m, analysis.Metrics.TotalOwed);
        Assert.Contains(analysis.DebtInsights, insight => insight.Title == "Principal origem das dívidas");
        Assert.DoesNotContain("Private family group", body);
        Assert.DoesNotContain("Private expense description", body);
    }

    [Fact]
    public async Task AiQuestion_RequiresJwtAndAnswersFromFinancialContext()
    {
        var unauthorized = await _client.PostAsJsonAsync(
            "/api/v1/ai/ask",
            new AiQuestionRequest("De onde acumulei minhas dívidas?"));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        var token = await AuthenticateAsync(_client);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/ai/ask")
        {
            Content = JsonContent.Create(new AiQuestionRequest("De onde acumulei minhas dívidas?"))
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await _client.SendAsync(request);

        response.EnsureSuccessStatusCode();
        var answer = await response.Content.ReadFromJsonAsync<AiQuestionResponse>();
        Assert.NotNull(answer);
        Assert.Equal("deterministic", answer.Provider);
        Assert.NotEmpty(answer.Answer);
        Assert.NotEmpty(answer.SuggestedQuestions);
    }

    [Fact]
    public async Task Reports_RequireJwtAndReturnOverviewAndCsvExport()
    {
        var unauthorized = await _client.GetAsync(
            "/api/v1/reports/overview?from=2026-01&to=2026-01");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        var token = await AuthenticateAsync(_client);
        using var overviewRequest = new HttpRequestMessage(
            HttpMethod.Get,
            "/api/v1/reports/overview?from=2026-01&to=2026-01");
        overviewRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var overviewResponse = await _client.SendAsync(overviewRequest);

        overviewResponse.EnsureSuccessStatusCode();
        var overview = await overviewResponse.Content.ReadFromJsonAsync<ReportOverviewResponse>();
        Assert.NotNull(overview);
        Assert.Equal(1_200m, overview.Finance.TotalIncome);
        Assert.Equal(700m, overview.Finance.TotalExpenses);
        Assert.Equal(200m, overview.Debts.TotalOwed);
        Assert.Equal("Alimentação", overview.Highlights.HighestExpenseCategory);

        using var exportRequest = new HttpRequestMessage(
            HttpMethod.Get,
            "/api/v1/reports/export.csv?from=2026-01&to=2026-01");
        exportRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var exportResponse = await _client.SendAsync(exportRequest);

        exportResponse.EnsureSuccessStatusCode();
        Assert.Equal("text/csv", exportResponse.Content.Headers.ContentType?.MediaType);
        var bytes = await exportResponse.Content.ReadAsByteArrayAsync();
        Assert.True(bytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }));
        var csv = System.Text.Encoding.UTF8.GetString(bytes[3..]);
        Assert.Contains("\"Mensal\";\"2026-01\";1200.00;700.00;500.00;200.00;80.00;450.00", csv);
    }

    [Fact]
    public async Task NotificationHub_RequiresJwtAndAcceptsAuthenticatedNegotiation()
    {
        var unauthorized = await _client.PostAsync(
            "/api/v1/notifications/hub/negotiate?negotiateVersion=1",
            null);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        var token = await AuthenticateAsync(_client);
        var authenticated = await _client.PostAsync(
            $"/api/v1/notifications/hub/negotiate?negotiateVersion=1&access_token={token}",
            null);

        authenticated.EnsureSuccessStatusCode();
        using var payload = JsonDocument.Parse(await authenticated.Content.ReadAsStringAsync());
        Assert.True(payload.RootElement.TryGetProperty("connectionToken", out _));
        Assert.True(payload.RootElement.TryGetProperty("availableTransports", out _));
    }

    [Fact]
    public async Task NotificationHub_AcceptsPreflightFromConfiguredFrontendOrigin()
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Options,
            "/api/v1/notifications/hub/negotiate");
        request.Headers.Add("Origin", "https://finance-control-frontend-gamma.vercel.app");
        request.Headers.Add("Access-Control-Request-Method", "POST");

        var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var headers = response.Headers.Concat(response.Content.Headers).ToArray();
        Assert.True(
            headers.Any(header => header.Key == "Access-Control-Allow-Origin"),
            string.Join("; ", headers.Select(header => $"{header.Key}={string.Join(',', header.Value)}")));
        var allowedOrigins = headers
            .Single(header => header.Key == "Access-Control-Allow-Origin")
            .Value;
        Assert.Equal("https://finance-control-frontend-gamma.vercel.app", allowedOrigins.Single());
        Assert.Contains(
            "POST",
            response.Headers.GetValues("Access-Control-Allow-Methods").Single());
    }

    [Fact]
    public async Task Notifications_ArePersistentUserScopedAndCanBeMarkedAsRead()
    {
        var uniqueTitle = $"Notification {Guid.NewGuid()}";
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var notifications = scope.ServiceProvider.GetRequiredService<NotificationService>();
            await notifications.PublishAsync(
                [BffDatabaseInitializer.FriendUserId],
                NotificationType.PaymentRecorded,
                uniqueTitle,
                "A payment needs confirmation.",
                "/debts",
                CancellationToken.None);
        }

        var friendToken = await AuthenticateAsync(_client, "friend@test.local");
        using var friendRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/notifications");
        friendRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", friendToken);
        var friendResponse = await _client.SendAsync(friendRequest);
        friendResponse.EnsureSuccessStatusCode();
        var friendNotifications = await friendResponse.Content
            .ReadFromJsonAsync<IReadOnlyList<NotificationResponse>>();
        var created = Assert.Single(
            Assert.IsAssignableFrom<IReadOnlyList<NotificationResponse>>(friendNotifications),
            notification => notification.Title == uniqueTitle);
        Assert.False(created.IsRead);
        Assert.Equal("PAYMENT_RECORDED", created.Type);

        using var markReadRequest = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/v1/notifications/{created.Id}/read");
        markReadRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", friendToken);
        var markReadResponse = await _client.SendAsync(markReadRequest);
        markReadResponse.EnsureSuccessStatusCode();
        var marked = await markReadResponse.Content.ReadFromJsonAsync<NotificationResponse>();
        Assert.True(marked?.IsRead);
        Assert.NotNull(marked?.ReadAt);

        var demoToken = await AuthenticateAsync(_client);
        using var demoRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/notifications");
        demoRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", demoToken);
        var demoResponse = await _client.SendAsync(demoRequest);
        var demoNotifications = await demoResponse.Content
            .ReadFromJsonAsync<IReadOnlyList<NotificationResponse>>();
        Assert.DoesNotContain(
            Assert.IsAssignableFrom<IReadOnlyList<NotificationResponse>>(demoNotifications),
            notification => notification.Title == uniqueTitle);
    }

    [Fact]
    public async Task NotificationSync_CreatesGoalAndBudgetAlertsOnlyOnce()
    {
        using var alertFactory = _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IFinanceServiceClient>();
                services.AddSingleton<IFinanceServiceClient, AlertFinanceServiceClient>();
            });
        });
        using var client = alertFactory.CreateClient();
        var token = await AuthenticateAsync(client);

        async Task<NotificationSyncResponse?> SyncAsync()
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                "/api/v1/notifications/sync");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var response = await client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<NotificationSyncResponse>();
        }

        var firstSync = await SyncAsync();
        var secondSync = await SyncAsync();

        Assert.Equal(2, firstSync?.CreatedCount);
        Assert.Equal(0, secondSync?.CreatedCount);

        using var listRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/notifications");
        listRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var listResponse = await client.SendAsync(listRequest);
        listResponse.EnsureSuccessStatusCode();
        var notifications = await listResponse.Content
            .ReadFromJsonAsync<IReadOnlyList<NotificationResponse>>();
        Assert.Single(notifications!, notification => notification.Type == "GOAL_DUE_SOON");
        var budgetAlert = Assert.Single(
            notifications!,
            notification => notification.Type == "BUDGET_WARNING");
        Assert.Contains("Assinaturas", budgetAlert.Title);
    }

    [Fact]
    public async Task NotificationPreferences_AreGranularAndControlInAppDelivery()
    {
        var friendToken = await AuthenticateAsync(_client, "friend@test.local");
        using var getRequest = new HttpRequestMessage(
            HttpMethod.Get,
            "/api/v1/notifications/preferences");
        getRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", friendToken);
        var getResponse = await _client.SendAsync(getRequest);
        getResponse.EnsureSuccessStatusCode();
        var initial = await getResponse.Content.ReadFromJsonAsync<NotificationPreferencesResponse>();
        Assert.Equal(24, initial?.Preferences.Count);
        Assert.Contains(
            initial!.Preferences,
            preference => preference.Type == "PAYMENT_RECORDED" && preference.InAppEnabled);

        using var updateRequest = new HttpRequestMessage(
            HttpMethod.Put,
            "/api/v1/notifications/preferences")
        {
            Content = JsonContent.Create(new
            {
                preferences = new[]
                {
                    new
                    {
                        type = "PAYMENT_RECORDED",
                        inAppEnabled = false,
                        pushEnabled = false,
                        emailEnabled = false
                    }
                }
            })
        };
        updateRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", friendToken);
        var updateResponse = await _client.SendAsync(updateRequest);
        updateResponse.EnsureSuccessStatusCode();
        var updated = await updateResponse.Content.ReadFromJsonAsync<NotificationPreferencesResponse>();
        Assert.Contains(
            updated!.Preferences,
            preference => preference.Type == "PAYMENT_RECORDED" &&
                          !preference.InAppEnabled &&
                          !preference.PushEnabled &&
                          !preference.EmailEnabled);

        var uniqueTitle = $"Disabled notification {Guid.NewGuid()}";
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var notifications = scope.ServiceProvider.GetRequiredService<NotificationService>();
            await notifications.PublishAsync(
                [BffDatabaseInitializer.FriendUserId],
                NotificationType.PaymentRecorded,
                uniqueTitle,
                "This notification has every channel disabled.",
                "/debts",
                CancellationToken.None);
        }

        using var listRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/notifications");
        listRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", friendToken);
        var listResponse = await _client.SendAsync(listRequest);
        listResponse.EnsureSuccessStatusCode();
        var notificationsAfterUpdate = await listResponse.Content
            .ReadFromJsonAsync<IReadOnlyList<NotificationResponse>>();
        Assert.DoesNotContain(notificationsAfterUpdate!, notification => notification.Title == uniqueTitle);
    }

    [Fact]
    public async Task PushSubscriptions_AreProtectedUserScopedAndRevocable()
    {
        var unauthorized = await _client.GetAsync("/api/v1/notifications/push/configuration");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        var token = await AuthenticateAsync(_client);
        using var configurationRequest = new HttpRequestMessage(
            HttpMethod.Get,
            "/api/v1/notifications/push/configuration");
        configurationRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var configurationResponse = await _client.SendAsync(configurationRequest);
        configurationResponse.EnsureSuccessStatusCode();
        var configuration = await configurationResponse.Content
            .ReadFromJsonAsync<PushNotificationConfigurationResponse>();
        Assert.False(configuration?.IsConfigured);
        Assert.Null(configuration?.PublicKey);

        using var createRequest = new HttpRequestMessage(
            HttpMethod.Post,
            "/api/v1/notifications/push/subscriptions")
        {
            Content = JsonContent.Create(new
            {
                endpoint = $"https://push.test.local/{Guid.NewGuid():N}",
                p256Dh = "test-p256dh",
                auth = "test-auth",
                deviceName = "Test browser"
            })
        };
        createRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var createResponse = await _client.SendAsync(createRequest);
        createResponse.EnsureSuccessStatusCode();
        var created = await createResponse.Content.ReadFromJsonAsync<PushSubscriptionResponse>();
        Assert.NotNull(created);
        Assert.Equal("Test browser", created.DeviceName);

        using var listRequest = new HttpRequestMessage(
            HttpMethod.Get,
            "/api/v1/notifications/push/subscriptions");
        listRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var listResponse = await _client.SendAsync(listRequest);
        listResponse.EnsureSuccessStatusCode();
        var subscriptions = await listResponse.Content
            .ReadFromJsonAsync<IReadOnlyList<PushSubscriptionResponse>>();
        Assert.Contains(subscriptions!, subscription => subscription.Id == created.Id);

        using var deleteRequest = new HttpRequestMessage(
            HttpMethod.Delete,
            $"/api/v1/notifications/push/subscriptions/{created.Id}");
        deleteRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var deleteResponse = await _client.SendAsync(deleteRequest);
        Assert.Equal(HttpStatusCode.NoContent, deleteResponse.StatusCode);
    }

    [Fact]
    public async Task FinanceFacade_WithoutToken_ReturnsProblemDetails()
    {
        var response = await _client.GetAsync("/api/v1/finance/categories");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task FinanceFacade_WithToken_ReturnsServiceContract()
    {
        var accessToken = await AuthenticateAsync(_client);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/finance/categories");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        var response = await _client.SendAsync(request);

        response.EnsureSuccessStatusCode();
        var categories = await response.Content
            .ReadFromJsonAsync<IReadOnlyList<FinanceCategoryResponse>>();
        Assert.Equal(["FOOD", "TRANSPORT", "OTHER"], categories?.Select(item => item.Code));
    }

    [Fact]
    public async Task Login_WithInvalidInput_ReturnsValidationProblemDetails()
    {
        var response = await _client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email = "not-an-email",
            password = ""
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(400, payload.RootElement.GetProperty("status").GetInt32());
        Assert.True(payload.RootElement.GetProperty("errors").TryGetProperty("email", out _));
        Assert.True(payload.RootElement.GetProperty("errors").TryGetProperty("password", out _));
    }

    [Fact]
    public async Task Login_WithWrongCredentials_ReturnsProblemDetails()
    {
        var response = await _client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email = BffApplicationFactory.DemoEmail,
            password = "WrongPassword123!"
        });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(401, payload.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("Invalid credentials", payload.RootElement.GetProperty("title").GetString());
        Assert.True(payload.RootElement.TryGetProperty("traceId", out _));
    }

    [Fact]
    public async Task ValidLogin_AllowsDashboardAccess()
    {
        var loginResponse = await _client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email = BffApplicationFactory.DemoEmail,
            password = BffApplicationFactory.DemoPassword
        });

        loginResponse.EnsureSuccessStatusCode();
        var login = await loginResponse.Content.ReadFromJsonAsync<LoginResponse>();
        Assert.NotNull(login);
        Assert.Equal("Bearer", login.TokenType);
        Assert.False(string.IsNullOrWhiteSpace(login.AccessToken));

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/dashboard");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", login.AccessToken);
        var dashboardResponse = await _client.SendAsync(request);

        dashboardResponse.EnsureSuccessStatusCode();
        var dashboard = await dashboardResponse.Content.ReadFromJsonAsync<DashboardResponse>();
        Assert.NotNull(dashboard);
        Assert.Equal(1_250.75m, dashboard.Balance);
        Assert.Equal(5_000.00m, dashboard.TotalIncome);
        Assert.Equal(3_749.25m, dashboard.TotalExpenses);
        Assert.Equal(420.00m, dashboard.DebtsSummary.TotalOwed);
        Assert.Equal(180.00m, dashboard.DebtsSummary.TotalToReceive);
        Assert.Equal(3, dashboard.DebtsSummary.OpenDebtsCount);
    }

    [Fact]
    public async Task Register_RequiresEmailConfirmationBeforeLogin()
    {
        var email = $"new-{Guid.NewGuid():N}@example.com";
        var response = await _client.PostAsJsonAsync("/api/v1/auth/register", new
        {
            displayName = "New user",
            email,
            password = BffApplicationFactory.DemoPassword
        });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var registration = await response.Content.ReadFromJsonAsync<RegistrationResponse>();
        Assert.Equal(email, registration?.Email);
        Assert.Equal(RegistrationMessage, registration?.Message);
        Assert.False(response.Headers.TryGetValues("Set-Cookie", out _));
        Assert.DoesNotContain(
            _factory.Services.GetRequiredService<TestEmailSender>().Messages,
            message => message.RecipientAddress == email);
        var queuedMessage = await GetConfirmationOutboxMessageAsync(email);
        Assert.Equal(ConfirmationEmailOutboxStatus.Pending, queuedMessage.Status);
        Assert.Equal(0, queuedMessage.AttemptCount);

        var blockedLogin = await _client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email,
            password = BffApplicationFactory.DemoPassword
        });
        Assert.Equal(HttpStatusCode.Forbidden, blockedLogin.StatusCode);

        var emailSender = _factory.Services.GetRequiredService<TestEmailSender>();
        Assert.DoesNotContain(emailSender.Messages, message => message.RecipientAddress == email);
        Assert.True(await _factory.ProcessNextConfirmationEmailAsync(email));
        var confirmationEmail = Assert.Single(emailSender.Messages, message =>
            message.RecipientAddress == email && message.Subject.Contains("Confirme", StringComparison.Ordinal));
        var (userId, token) = ExtractSecurityLink(confirmationEmail.HtmlBody);
        var confirmation = await _client.PostAsJsonAsync("/api/v1/auth/confirm-email", new
        {
            userId,
            token
        });
        Assert.Equal(HttpStatusCode.NoContent, confirmation.StatusCode);

        var loginResponse = await _client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email,
            password = BffApplicationFactory.DemoPassword
        });
        loginResponse.EnsureSuccessStatusCode();
        Assert.Contains("finance_control_refresh=", loginResponse.Headers.GetValues("Set-Cookie").Single());
    }

    [Fact]
    public async Task Register_ApostropheEmailMatchesForWeakAndStrongPasswordsWithoutChangingExistingAccount()
    {
        var email = $"o'hara-existing-{Guid.NewGuid():N}@example.com";
        var password = BffApplicationFactory.DemoPassword;
        var firstResponse = await _client.PostAsJsonAsync("/api/v1/auth/register", new
        {
            displayName = "Original account",
            email,
            password
        });

        Assert.Equal(HttpStatusCode.Accepted, firstResponse.StatusCode);
        Assert.Equal("application/json", firstResponse.Content.Headers.ContentType?.MediaType);
        Assert.False(firstResponse.Headers.TryGetValues("Set-Cookie", out _));
        var firstRegistration = await firstResponse.Content.ReadFromJsonAsync<RegistrationResponse>();
        Assert.NotNull(firstRegistration);
        Assert.Equal(email, firstRegistration.Email);
        Assert.Equal(RegistrationMessage, firstRegistration.Message);

        var emailSender = _factory.Services.GetRequiredService<TestEmailSender>();
        Assert.True(await _factory.ProcessNextConfirmationEmailAsync(email));
        var confirmationEmail = Assert.Single(emailSender.Messages, message =>
            message.RecipientAddress == email && message.Subject.Contains("Confirme", StringComparison.Ordinal));
        var (userId, token) = ExtractSecurityLink(confirmationEmail.HtmlBody);
        var confirmation = await _client.PostAsJsonAsync("/api/v1/auth/confirm-email", new
        {
            userId,
            token
        });
        Assert.Equal(HttpStatusCode.NoContent, confirmation.StatusCode);

        var loginResponse = await _client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email,
            password
        });
        Assert.Equal(HttpStatusCode.OK, loginResponse.StatusCode);
        Assert.Contains("finance_control_refresh=", loginResponse.Headers.GetValues("Set-Cookie").Single());

        var before = await CaptureRegistrationAccountStateAsync(email);
        Assert.Equal(email, before.User.UserName);
        Assert.Single(before.Sessions);

        const string weakPassword = "Abcdefg1";
        var weakExistingResponse = await _client.PostAsJsonAsync("/api/v1/auth/register", new
        {
            displayName = "Registration attempt",
            email,
            password = weakPassword
        });
        var weakNewEmail = $"o'hara-new-{Guid.NewGuid():N}@example.com";
        var weakNewResponse = await _client.PostAsJsonAsync("/api/v1/auth/register", new
        {
            displayName = "Registration attempt",
            email = weakNewEmail,
            password = weakPassword
        });

        Assert.Equal(HttpStatusCode.BadRequest, weakExistingResponse.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, weakNewResponse.StatusCode);
        Assert.Equal("application/problem+json", weakExistingResponse.Content.Headers.ContentType?.MediaType);
        Assert.Equal("application/problem+json", weakNewResponse.Content.Headers.ContentType?.MediaType);
        Assert.False(weakExistingResponse.Headers.TryGetValues("Set-Cookie", out _));
        Assert.False(weakNewResponse.Headers.TryGetValues("Set-Cookie", out _));
        using var weakExistingProblem = JsonDocument.Parse(
            await weakExistingResponse.Content.ReadAsStringAsync());
        using var weakNewProblem = JsonDocument.Parse(await weakNewResponse.Content.ReadAsStringAsync());
        Assert.Equal(400, weakExistingProblem.RootElement.GetProperty("status").GetInt32());
        Assert.Equal(400, weakNewProblem.RootElement.GetProperty("status").GetInt32());
        Assert.True(weakExistingProblem.RootElement.GetProperty("errors").GetProperty("password")
            .GetArrayLength() > 0);
        Assert.True(JsonNode.DeepEquals(
            ProblemDetailsWithoutRequestIds(weakExistingProblem.RootElement),
            ProblemDetailsWithoutRequestIds(weakNewProblem.RootElement)));
        Assert.False(await RegistrationUserExistsAsync(weakNewEmail));
        Assert.DoesNotContain(emailSender.Messages, message => message.RecipientAddress == weakNewEmail);

        var afterWeakAttempts = await CaptureRegistrationAccountStateAsync(email);
        Assert.Equal(before.User, afterWeakAttempts.User);
        Assert.Equal(before.Sessions, afterWeakAttempts.Sessions);

        var duplicateResponse = await _client.PostAsJsonAsync("/api/v1/auth/register", new
        {
            displayName = "Original account",
            email,
            password
        });

        Assert.Equal(firstResponse.StatusCode, duplicateResponse.StatusCode);
        Assert.Equal(firstResponse.Content.Headers.ContentType?.MediaType,
            duplicateResponse.Content.Headers.ContentType?.MediaType);
        Assert.Equal(firstResponse.Headers.Location, duplicateResponse.Headers.Location);
        Assert.False(duplicateResponse.Headers.TryGetValues("Set-Cookie", out _));
        var duplicateRegistration = await duplicateResponse.Content.ReadFromJsonAsync<RegistrationResponse>();
        Assert.Equal(firstRegistration, duplicateRegistration);

        var after = await CaptureRegistrationAccountStateAsync(email);
        Assert.Equal(before.User, after.User);
        Assert.Equal(before.Sessions, after.Sessions);
        Assert.Single(emailSender.Messages, message =>
            message.RecipientAddress == email && message.Subject.Contains("Confirme", StringComparison.Ordinal));
        Assert.True(await VerifyExistingPasswordAsync(email, password));
        Assert.False(await VerifyExistingPasswordAsync(email, "DifferentStrongPassword789!"));
    }

    [Fact]
    public void IdentityUsernameAllowlist_IsRestrictedToEmailPolicyCharacters()
    {
        var identityOptions = _factory.Services.GetRequiredService<IOptions<IdentityOptions>>().Value;
        var allowedCharacters = identityOptions.User.AllowedUserNameCharacters;

        Assert.Equal(EmailAddressPolicy.AllowedIdentityUserNameCharacters, allowedCharacters);
        Assert.True(allowedCharacters.Contains('@'));
        Assert.True(allowedCharacters.Contains('\''));
        Assert.False(allowedCharacters.Contains(' '));
        Assert.False(allowedCharacters.Contains(','));
        Assert.False(allowedCharacters.Contains('('));
        Assert.False(allowedCharacters.Contains('\\'));
        Assert.True(EmailAddressPolicy.IsValid("o'hara@example.com"));
        Assert.True(EmailAddressPolicy.IsValid("person@example.xn--p1ai"));
    }

    [Theory]
    [InlineData("person name@example.com")]
    [InlineData("person\r\n@example.com")]
    [InlineData("person@example")]
    [InlineData("person@localhost")]
    [InlineData("person@service.local")]
    [InlineData("person@example.test")]
    [InlineData("person@example..com")]
    [InlineData("person@-example.com")]
    [InlineData("person@example-.com")]
    [InlineData("person..name@example.com")]
    [InlineData("person.@example.com")]
    [InlineData("person@example.c")]
    [InlineData("person@example.123")]
    [InlineData("person@example.com.")]
    public async Task Register_RejectsMalformedAndNonRoutableEmailAddresses(string email)
    {
        var response = await _client.PostAsJsonAsync("/api/v1/auth/register", new
        {
            displayName = "Invalid address",
            email,
            password = BffApplicationFactory.DemoPassword
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.False(response.Headers.TryGetValues("Set-Cookie", out _));
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(problem.RootElement.GetProperty("errors").TryGetProperty("email", out _));
        Assert.False(await RegistrationUserExistsAsync(email));
        Assert.DoesNotContain(_factory.Services.GetRequiredService<TestEmailSender>().Messages,
            message => message.RecipientAddress == email);
    }

    [Fact]
    public async Task Register_MalformedLegacyEmailMatchesNewAddressWithoutChangingExistingAccount()
    {
        var existingEmail = $"legacy-{Guid.NewGuid():N}@localhost";
        var newEmail = $"new-{Guid.NewGuid():N}@localhost";
        using (var scope = _factory.Services.CreateScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var legacyUser = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = existingEmail,
                Email = existingEmail,
                EmailConfirmed = true,
                DisplayName = "Legacy account"
            };
            var created = await userManager.CreateAsync(legacyUser, BffApplicationFactory.DemoPassword);
            Assert.True(created.Succeeded, string.Join("; ", created.Errors.Select(error => error.Description)));
        }

        var before = await CaptureRegistrationAccountStateAsync(existingEmail);
        var existingResponse = await _client.PostAsJsonAsync("/api/v1/auth/register", new
        {
            displayName = "Registration attempt",
            email = existingEmail,
            password = BffApplicationFactory.DemoPassword
        });
        var newResponse = await _client.PostAsJsonAsync("/api/v1/auth/register", new
        {
            displayName = "Registration attempt",
            email = newEmail,
            password = BffApplicationFactory.DemoPassword
        });

        Assert.Equal(HttpStatusCode.BadRequest, existingResponse.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, newResponse.StatusCode);
        using var existingProblem = JsonDocument.Parse(await existingResponse.Content.ReadAsStringAsync());
        using var newProblem = JsonDocument.Parse(await newResponse.Content.ReadAsStringAsync());
        Assert.True(JsonNode.DeepEquals(
            ProblemDetailsWithoutRequestIds(existingProblem.RootElement),
            ProblemDetailsWithoutRequestIds(newProblem.RootElement)));
        Assert.True(await RegistrationUserExistsAsync(existingEmail));
        Assert.False(await RegistrationUserExistsAsync(newEmail));
        var after = await CaptureRegistrationAccountStateAsync(existingEmail);
        Assert.Equal(before.User, after.User);
        Assert.Equal(before.Sessions, after.Sessions);
        Assert.DoesNotContain(_factory.Services.GetRequiredService<TestEmailSender>().Messages,
            message => message.RecipientAddress == newEmail);
    }

    [Fact]
    public async Task Register_EmailSenderFailureIsRetriedFromTheOutboxAndResendIsIdempotent()
    {
        var email = $"sender-failure-{Guid.NewGuid():N}@example.com";
        var emailSender = _factory.Services.GetRequiredService<TestEmailSender>();
        emailSender.FailingRecipient = email;

        try
        {
            var firstResponse = await _client.PostAsJsonAsync("/api/v1/auth/register", new
            {
                displayName = "Sender failure",
                email,
                password = BffApplicationFactory.DemoPassword
            });
            var firstRegistration = await firstResponse.Content.ReadFromJsonAsync<RegistrationResponse>();
            Assert.Equal(HttpStatusCode.Accepted, firstResponse.StatusCode);
            Assert.Equal(RegistrationMessage, firstRegistration?.Message);
            Assert.False(firstResponse.Headers.TryGetValues("Set-Cookie", out _));
            Assert.True(await RegistrationUserExistsAsync(email));
            Assert.DoesNotContain(emailSender.Messages, message => message.RecipientAddress == email);

            var queuedMessage = await GetConfirmationOutboxMessageAsync(email);
            Assert.Equal(ConfirmationEmailOutboxStatus.Pending, queuedMessage.Status);
            Assert.Equal(0, queuedMessage.AttemptCount);
            Assert.True(await _factory.ProcessNextConfirmationEmailAsync(email));

            var failedMessage = await GetConfirmationOutboxMessageAsync(email);
            Assert.Equal(ConfirmationEmailOutboxStatus.Pending, failedMessage.Status);
            Assert.Equal(1, failedMessage.AttemptCount);
            Assert.Equal("email_provider_http_429", failedMessage.LastErrorType);
            Assert.True(failedMessage.NextAttemptAt > DateTimeOffset.UtcNow);
            Assert.DoesNotContain(emailSender.Messages, message => message.RecipientAddress == email);

            var afterCreation = await CaptureRegistrationAccountStateAsync(email);
            Assert.False(afterCreation.User.EmailConfirmed);
            Assert.Empty(afterCreation.Sessions);

            var retry = await _client.PostAsJsonAsync("/api/v1/auth/register", new
            {
                displayName = "Sender failure",
                email,
                password = BffApplicationFactory.DemoPassword
            });
            Assert.Equal(HttpStatusCode.Accepted, retry.StatusCode);
            Assert.Equal(firstRegistration,
                await retry.Content.ReadFromJsonAsync<RegistrationResponse>());
            Assert.DoesNotContain(emailSender.Messages, message => message.RecipientAddress == email);

            var failedResend = await _client.PostAsJsonAsync("/api/v1/auth/resend-confirmation", new { email });
            var missingResend = await _client.PostAsJsonAsync(
                "/api/v1/auth/resend-confirmation", new { email = $"missing-{Guid.NewGuid():N}@example.com" });
            Assert.Equal(HttpStatusCode.Accepted, failedResend.StatusCode);
            Assert.Equal(HttpStatusCode.Accepted, missingResend.StatusCode);
            Assert.Equal(await failedResend.Content.ReadAsStringAsync(),
                await missingResend.Content.ReadAsStringAsync());
            Assert.Single(await GetConfirmationOutboxMessagesAsync(email));

            emailSender.FailingRecipient = null;
            await MakeConfirmationOutboxMessageDueAsync(email);
            Assert.True(await _factory.ProcessNextConfirmationEmailAsync(email));
            Assert.Single(emailSender.Messages, message => message.RecipientAddress == email);
            var deliveredMessage = await GetConfirmationOutboxMessageAsync(email);
            Assert.Equal(ConfirmationEmailOutboxStatus.Delivered, deliveredMessage.Status);
            Assert.Equal(2, deliveredMessage.AttemptCount);
            Assert.False(deliveredMessage.IsActive);
            Assert.NotNull(deliveredMessage.DeliveredAt);
            Assert.False(await _factory.ProcessNextConfirmationEmailAsync(email));
        }
        finally
        {
            emailSender.FailingRecipient = null;
        }
    }

    [Fact]
    public async Task Register_PermanentEmailProviderFailureStopsRetryingAndCanBeResent()
    {
        var email = $"permanent-email-failure-{Guid.NewGuid():N}@example.com";
        var emailSender = _factory.Services.GetRequiredService<TestEmailSender>();
        emailSender.FailingRecipient = email;
        emailSender.FailureException = new EmailDeliveryException(
            "email_provider_http_401",
            isTransient: false);

        try
        {
            var registration = await _client.PostAsJsonAsync("/api/v1/auth/register", new
            {
                displayName = "Permanent provider failure",
                email,
                password = BffApplicationFactory.DemoPassword
            });

            Assert.Equal(HttpStatusCode.Accepted, registration.StatusCode);
            Assert.True(await _factory.ProcessNextConfirmationEmailAsync(email));

            var failedMessage = await GetConfirmationOutboxMessageAsync(email);
            Assert.Equal(ConfirmationEmailOutboxStatus.Failed, failedMessage.Status);
            Assert.Equal("email_provider_http_401", failedMessage.LastErrorType);
            Assert.Equal(1, failedMessage.AttemptCount);
            Assert.False(failedMessage.IsActive);
            Assert.False(await _factory.ProcessNextConfirmationEmailAsync(email));

            emailSender.FailingRecipient = null;
            emailSender.FailureException = null;
            var resend = await _client.PostAsJsonAsync(
                "/api/v1/auth/resend-confirmation",
                new { email });
            Assert.Equal(HttpStatusCode.Accepted, resend.StatusCode);

            var messages = await GetConfirmationOutboxMessagesAsync(email);
            Assert.Equal(2, messages.Count);
            Assert.Single(messages, message => message.IsActive);
            Assert.True(await _factory.ProcessNextConfirmationEmailAsync(email));
            Assert.Single(emailSender.Messages, message => message.RecipientAddress == email);
        }
        finally
        {
            emailSender.FailingRecipient = null;
            emailSender.FailureException = null;
        }
    }

    [Fact]
    public async Task ForgotPassword_SendsResetLinkAndNewPasswordCanBeUsed()
    {
        var email = $"reset-{Guid.NewGuid():N}@example.com";
        var register = await _client.PostAsJsonAsync("/api/v1/auth/register", new
        {
            displayName = "Reset user",
            email,
            password = BffApplicationFactory.DemoPassword
        });
        Assert.Equal(HttpStatusCode.Accepted, register.StatusCode);

        var emailSender = _factory.Services.GetRequiredService<TestEmailSender>();
        Assert.True(await _factory.ProcessNextConfirmationEmailAsync(email));
        var confirmationEmail = emailSender.Messages.Last(message =>
            message.RecipientAddress == email && message.Subject.Contains("Confirme", StringComparison.Ordinal));
        var confirmationLink = ExtractSecurityLink(confirmationEmail.HtmlBody);
        var confirmation = await _client.PostAsJsonAsync("/api/v1/auth/confirm-email", new
        {
            userId = confirmationLink.UserId,
            token = confirmationLink.Token
        });
        Assert.Equal(HttpStatusCode.NoContent, confirmation.StatusCode);

        var response = await _client.PostAsJsonAsync("/api/v1/auth/forgot-password", new
        {
            email
        });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        var resetEmail = emailSender.Messages.Last(message =>
            message.RecipientAddress == email &&
            message.Subject.Contains("Redefina", StringComparison.Ordinal));
        var (userId, token) = ExtractSecurityLink(resetEmail.HtmlBody);
        var newPassword = "NewTestPassword456!";
        var reset = await _client.PostAsJsonAsync("/api/v1/auth/reset-password", new
        {
            userId,
            token,
            newPassword
        });
        Assert.Equal(HttpStatusCode.NoContent, reset.StatusCode);

        var login = await _client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email,
            password = newPassword
        });
        login.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task ChangePassword_RevokesExistingSessions()
    {
        var email = $"change-{Guid.NewGuid():N}@example.com";
        var register = await _client.PostAsJsonAsync("/api/v1/auth/register", new
        {
            displayName = "Change password user",
            email,
            password = BffApplicationFactory.DemoPassword
        });
        Assert.Equal(HttpStatusCode.Accepted, register.StatusCode);

        var emailSender = _factory.Services.GetRequiredService<TestEmailSender>();
        Assert.True(await _factory.ProcessNextConfirmationEmailAsync(email));
        var confirmationEmail = emailSender.Messages.Last(message =>
            message.RecipientAddress == email && message.Subject.Contains("Confirme", StringComparison.Ordinal));
        var confirmationLink = ExtractSecurityLink(confirmationEmail.HtmlBody);
        var confirmation = await _client.PostAsJsonAsync("/api/v1/auth/confirm-email", new
        {
            userId = confirmationLink.UserId,
            token = confirmationLink.Token
        });
        Assert.Equal(HttpStatusCode.NoContent, confirmation.StatusCode);

        using var client = _factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            HandleCookies = false
        });
        var login = await client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email,
            password = BffApplicationFactory.DemoPassword
        });
        login.EnsureSuccessStatusCode();
        var session = await login.Content.ReadFromJsonAsync<LoginResponse>();
        var refreshCookie = login.Headers.GetValues("Set-Cookie").Single().Split(';')[0];

        using var changeRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/change-password")
        {
            Content = JsonContent.Create(new
            {
                currentPassword = BffApplicationFactory.DemoPassword,
                newPassword = "ChangedPassword789!"
            })
        };
        changeRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session!.AccessToken);
        var changed = await client.SendAsync(changeRequest);
        Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);

        using var refreshRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/refresh")
        {
            Content = JsonContent.Create(new { })
        };
        refreshRequest.Headers.Add("Cookie", refreshCookie);
        var refresh = await client.SendAsync(refreshRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, refresh.StatusCode);

        var oldPasswordLogin = await client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email,
            password = BffApplicationFactory.DemoPassword
        });
        Assert.Equal(HttpStatusCode.Unauthorized, oldPasswordLogin.StatusCode);
        var newPasswordLogin = await client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email,
            password = "ChangedPassword789!"
        });
        newPasswordLogin.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task AccountProfile_SupportsPreferencesAvatarEmailChangeAndExport()
    {
        var email = $"profile-{Guid.NewGuid():N}@example.com";
        var accessToken = await RegisterConfirmAndLoginAsync(email);
        var emailSender = _factory.Services.GetRequiredService<TestEmailSender>();
        var originalAccountState = await CaptureRegistrationAccountStateAsync(email);
        var originalEmailCount = emailSender.Messages.Count;

        using var invalidEmailChangeRequest = new HttpRequestMessage(
            HttpMethod.Post, "/api/v1/users/me/email-change")
        {
            Content = JsonContent.Create(new
            {
                newEmail = "person name@example.com",
                password = BffApplicationFactory.DemoPassword
            })
        };
        invalidEmailChangeRequest.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", accessToken);
        var invalidEmailChange = await _client.SendAsync(invalidEmailChangeRequest);
        Assert.Equal(HttpStatusCode.BadRequest, invalidEmailChange.StatusCode);
        using (var problem = JsonDocument.Parse(await invalidEmailChange.Content.ReadAsStringAsync()))
        {
            Assert.True(problem.RootElement.GetProperty("errors").TryGetProperty("newEmail", out _));
        }

        using var invalidConfirmation = await _client.PostAsJsonAsync(
            "/api/v1/auth/confirm-email-change", new
            {
                userId = originalAccountState.User.Id,
                newEmail = "person@localhost",
                token = "not-a-valid-token"
            });
        Assert.Equal(HttpStatusCode.BadRequest, invalidConfirmation.StatusCode);
        using (var problem = JsonDocument.Parse(await invalidConfirmation.Content.ReadAsStringAsync()))
        {
            Assert.True(problem.RootElement.GetProperty("errors").TryGetProperty("newEmail", out _));
        }

        var accountAfterInvalidChanges = await CaptureRegistrationAccountStateAsync(email);
        Assert.Equal(originalAccountState.User, accountAfterInvalidChanges.User);
        Assert.Equal(originalAccountState.Sessions, accountAfterInvalidChanges.Sessions);
        Assert.Equal(originalEmailCount, emailSender.Messages.Count);

        var senderFailureEmail = $"sender-failure-{Guid.NewGuid():N}@example.com";
        emailSender.FailingRecipient = senderFailureEmail;
        try
        {
            using var senderFailureRequest = new HttpRequestMessage(
                HttpMethod.Post, "/api/v1/users/me/email-change")
            {
                Content = JsonContent.Create(new
                {
                    newEmail = senderFailureEmail,
                    password = BffApplicationFactory.DemoPassword
                })
            };
            senderFailureRequest.Headers.Authorization =
                new AuthenticationHeaderValue("Bearer", accessToken);
            var senderFailureResponse = await _client.SendAsync(senderFailureRequest);
            Assert.Equal(HttpStatusCode.InternalServerError, senderFailureResponse.StatusCode);
        }
        finally
        {
            emailSender.FailingRecipient = null;
        }

        var accountAfterSenderFailure = await CaptureRegistrationAccountStateAsync(email);
        Assert.Equal(originalAccountState.User, accountAfterSenderFailure.User);
        Assert.Equal(originalAccountState.Sessions, accountAfterSenderFailure.Sessions);
        Assert.Equal(originalEmailCount, emailSender.Messages.Count);
        Assert.DoesNotContain(emailSender.Messages,
            message => message.RecipientAddress == senderFailureEmail);

        using var profileRequest = new HttpRequestMessage(HttpMethod.Put, "/api/v1/users/me/profile")
        {
            Content = JsonContent.Create(new { displayName = "Updated profile" })
        };
        profileRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var profileResponse = await _client.SendAsync(profileRequest);
        profileResponse.EnsureSuccessStatusCode();
        var profile = await profileResponse.Content.ReadFromJsonAsync<UserProfileResponse>();
        Assert.Equal("Updated profile", profile?.DisplayName);

        using var preferencesRequest = new HttpRequestMessage(HttpMethod.Put, "/api/v1/users/me/preferences")
        {
            Content = JsonContent.Create(new
            {
                theme = "dark",
                emailNotificationsEnabled = false,
                pushNotificationsEnabled = true
            })
        };
        preferencesRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var preferencesResponse = await _client.SendAsync(preferencesRequest);
        preferencesResponse.EnsureSuccessStatusCode();
        var preferences = await preferencesResponse.Content.ReadFromJsonAsync<UserProfileResponse>();
        Assert.Equal("dark", preferences?.Preferences.Theme);
        Assert.False(preferences?.Preferences.EmailNotificationsEnabled);

        using var avatarForm = new MultipartFormDataContent();
        var avatarBytes = new ByteArrayContent([0x89, 0x50, 0x4e, 0x47]);
        avatarBytes.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        avatarForm.Add(avatarBytes, "file", "avatar.png");
        using var avatarRequest = new HttpRequestMessage(HttpMethod.Put, "/api/v1/users/me/avatar")
        {
            Content = avatarForm
        };
        avatarRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var avatarResponse = await _client.SendAsync(avatarRequest);
        avatarResponse.EnsureSuccessStatusCode();

        using var getAvatarRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/users/me/avatar");
        getAvatarRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var getAvatarResponse = await _client.SendAsync(getAvatarRequest);
        getAvatarResponse.EnsureSuccessStatusCode();
        Assert.Equal("image/png", getAvatarResponse.Content.Headers.ContentType?.MediaType);
        Assert.Equal([0x89, 0x50, 0x4e, 0x47], await getAvatarResponse.Content.ReadAsByteArrayAsync());

        using var exportRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/users/me/export")
        {
            Content = JsonContent.Create(new { password = BffApplicationFactory.DemoPassword })
        };
        exportRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var exportResponse = await _client.SendAsync(exportRequest);
        exportResponse.EnsureSuccessStatusCode();
        Assert.Equal("application/json", exportResponse.Content.Headers.ContentType?.MediaType);
        Assert.NotNull(exportResponse.Content.Headers.ContentDisposition?.FileNameStar);

        var newEmail = $"o'hara-change-{Guid.NewGuid():N}@example.com";
        using var emailRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/users/me/email-change")
        {
            Content = JsonContent.Create(new
            {
                newEmail,
                password = BffApplicationFactory.DemoPassword
            })
        };
        emailRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var emailResponse = await _client.SendAsync(emailRequest);
        Assert.Equal(HttpStatusCode.Accepted, emailResponse.StatusCode);

        var changeEmail = emailSender.Messages.Last(message => message.RecipientAddress == newEmail);
        var link = ExtractSecurityLink(changeEmail.HtmlBody);
        var parsedLink = new Uri(WebUtility.HtmlDecode(
            Regex.Match(changeEmail.HtmlBody, "href=\"(?<link>[^\"]+)\"").Groups["link"].Value));
        var changeQuery = QueryHelpers.ParseQuery(parsedLink.Query);
        var confirmation = await _client.PostAsJsonAsync("/api/v1/auth/confirm-email-change", new
        {
            userId = link.UserId,
            newEmail = changeQuery["newEmail"].Single(),
            token = link.Token
        });
        Assert.Equal(HttpStatusCode.NoContent, confirmation.StatusCode);

        using (var scope = _factory.Services.CreateScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var changedUser = await userManager.FindByEmailAsync(newEmail);
            Assert.NotNull(changedUser);
            Assert.Equal(newEmail, changedUser.UserName);
        }

        var oldLogin = await _client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email,
            password = BffApplicationFactory.DemoPassword
        });
        Assert.Equal(HttpStatusCode.Unauthorized, oldLogin.StatusCode);
        var newLogin = await _client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email = newEmail,
            password = BffApplicationFactory.DemoPassword
        });
        newLogin.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task ConfirmEmailChange_InvalidOrOccupiedTokensAreGenericAndPreserveAccountState()
    {
        var sourceEmail = $"change-source-{Guid.NewGuid():N}@example.com";
        var occupiedEmail = $"change-occupied-{Guid.NewGuid():N}@example.com";
        var freeEmail = $"change-free-{Guid.NewGuid():N}@example.com";
        var sourceAccessToken = await RegisterConfirmAndLoginAsync(sourceEmail);
        await RegisterConfirmAndLoginAsync(occupiedEmail);

        var sourceBefore = await CaptureRegistrationAccountStateAsync(sourceEmail);
        var occupiedBefore = await CaptureRegistrationAccountStateAsync(occupiedEmail);
        Assert.Single(sourceBefore.Sessions);
        Assert.Single(occupiedBefore.Sessions);
        var emailCountBefore = _factory.Services.GetRequiredService<TestEmailSender>().Messages.Count;
        string validOccupiedToken;
        string validFreeToken;
        using (var scope = _factory.Services.CreateScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var sourceUser = await userManager.FindByEmailAsync(sourceEmail);
            Assert.NotNull(sourceUser);
            validOccupiedToken = EmailTokenCodec.Encode(
                await userManager.GenerateChangeEmailTokenAsync(sourceUser, occupiedEmail));
            validFreeToken = EmailTokenCodec.Encode(
                await userManager.GenerateChangeEmailTokenAsync(sourceUser, freeEmail));
        }

        using var anonymousClient = _factory.CreateClient(
            new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
            {
                HandleCookies = false
            });
        var invalidToken = EmailTokenCodec.Encode("not-a-valid-protected-token");
        var invalidFreeResponse = await anonymousClient.PostAsJsonAsync(
            "/api/v1/auth/confirm-email-change", new
            {
                userId = sourceBefore.User.Id,
                newEmail = freeEmail,
                token = invalidToken
            });
        var invalidOccupiedResponse = await anonymousClient.PostAsJsonAsync(
            "/api/v1/auth/confirm-email-change", new
            {
                userId = sourceBefore.User.Id,
                newEmail = occupiedEmail,
                token = invalidToken
            });
        var validOccupiedResponse = await anonymousClient.PostAsJsonAsync(
            "/api/v1/auth/confirm-email-change", new
            {
                userId = sourceBefore.User.Id,
                newEmail = occupiedEmail,
                token = validOccupiedToken
            });

        Assert.Equal(HttpStatusCode.BadRequest, invalidFreeResponse.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, invalidOccupiedResponse.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, validOccupiedResponse.StatusCode);
        Assert.False(invalidFreeResponse.Headers.TryGetValues("Set-Cookie", out _));
        Assert.False(invalidOccupiedResponse.Headers.TryGetValues("Set-Cookie", out _));
        Assert.False(validOccupiedResponse.Headers.TryGetValues("Set-Cookie", out _));
        using var invalidFreeProblem = JsonDocument.Parse(await invalidFreeResponse.Content.ReadAsStringAsync());
        using var invalidOccupiedProblem = JsonDocument.Parse(
            await invalidOccupiedResponse.Content.ReadAsStringAsync());
        using var validOccupiedProblem = JsonDocument.Parse(
            await validOccupiedResponse.Content.ReadAsStringAsync());
        Assert.True(JsonNode.DeepEquals(
            ProblemDetailsWithoutRequestIds(invalidFreeProblem.RootElement),
            ProblemDetailsWithoutRequestIds(invalidOccupiedProblem.RootElement)));
        Assert.True(JsonNode.DeepEquals(
            ProblemDetailsWithoutRequestIds(invalidFreeProblem.RootElement),
            ProblemDetailsWithoutRequestIds(validOccupiedProblem.RootElement)));

        var sourceAfterRejectedTokens = await CaptureRegistrationAccountStateAsync(sourceEmail);
        var occupiedAfterRejectedTokens = await CaptureRegistrationAccountStateAsync(occupiedEmail);
        Assert.Equal(sourceBefore.User, sourceAfterRejectedTokens.User);
        Assert.Equal(sourceBefore.Sessions, sourceAfterRejectedTokens.Sessions);
        Assert.Equal(occupiedBefore.User, occupiedAfterRejectedTokens.User);
        Assert.Equal(occupiedBefore.Sessions, occupiedAfterRejectedTokens.Sessions);
        Assert.False(await RegistrationUserExistsAsync(freeEmail));

        using var authenticatedChangeRequest = new HttpRequestMessage(
            HttpMethod.Post, "/api/v1/users/me/email-change")
        {
            Content = JsonContent.Create(new
            {
                newEmail = occupiedEmail,
                password = BffApplicationFactory.DemoPassword
            })
        };
        authenticatedChangeRequest.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", sourceAccessToken);
        var authenticatedConflict = await anonymousClient.SendAsync(authenticatedChangeRequest);
        Assert.Equal(HttpStatusCode.Conflict, authenticatedConflict.StatusCode);
        var sourceAfterAuthenticatedConflict = await CaptureRegistrationAccountStateAsync(sourceEmail);
        var occupiedAfterAuthenticatedConflict = await CaptureRegistrationAccountStateAsync(occupiedEmail);
        Assert.Equal(sourceBefore.User, sourceAfterAuthenticatedConflict.User);
        Assert.Equal(sourceBefore.Sessions, sourceAfterAuthenticatedConflict.Sessions);
        Assert.Equal(occupiedBefore.User, occupiedAfterAuthenticatedConflict.User);
        Assert.Equal(occupiedBefore.Sessions, occupiedAfterAuthenticatedConflict.Sessions);

        var validFreeResponse = await anonymousClient.PostAsJsonAsync(
            "/api/v1/auth/confirm-email-change", new
            {
                userId = sourceBefore.User.Id,
                newEmail = freeEmail,
                token = validFreeToken
            });
        Assert.Equal(HttpStatusCode.NoContent, validFreeResponse.StatusCode);
        Assert.False(await RegistrationUserExistsAsync(sourceEmail));
        Assert.True(await RegistrationUserExistsAsync(freeEmail));
        var sourceAfterValidChange = await CaptureRegistrationAccountStateAsync(freeEmail);
        Assert.Equal(sourceBefore.User.Id, sourceAfterValidChange.User.Id);
        Assert.Equal(freeEmail, sourceAfterValidChange.User.Email);
        Assert.Equal(freeEmail, sourceAfterValidChange.User.UserName);
        Assert.Single(sourceAfterValidChange.Sessions);
        Assert.All(sourceAfterValidChange.Sessions, session => Assert.NotNull(session.RevokedAt));
        var occupiedAfterValidChange = await CaptureRegistrationAccountStateAsync(occupiedEmail);
        Assert.Equal(occupiedBefore.User, occupiedAfterValidChange.User);
        Assert.Equal(occupiedBefore.Sessions, occupiedAfterValidChange.Sessions);
        Assert.Equal(emailCountBefore, _factory.Services.GetRequiredService<TestEmailSender>().Messages.Count);
    }

    [Fact]
    public async Task MobileSession_UsesBoundRotatingRefreshTokensWithoutCookies()
    {
        const string installationId = "7d88b32d-130b-47f0-835f-79d871867d31";
        var loginResponse = await _client.PostAsJsonAsync("/api/v1/auth/mobile/login", new
        {
            email = BffApplicationFactory.DemoEmail,
            password = BffApplicationFactory.DemoPassword,
            deviceInstallationId = installationId,
            deviceName = "Pixel 9",
            platform = "android",
            appVersion = "1.0.0"
        });

        loginResponse.EnsureSuccessStatusCode();
        Assert.False(loginResponse.Headers.TryGetValues("Set-Cookie", out _));
        using var loginJson = JsonDocument.Parse(await loginResponse.Content.ReadAsStringAsync());
        var originalRefreshToken = loginJson.RootElement.GetProperty("refreshToken").GetString();
        var originalAccessToken = loginJson.RootElement.GetProperty("accessToken").GetString();
        Assert.False(string.IsNullOrWhiteSpace(originalRefreshToken));
        Assert.False(string.IsNullOrWhiteSpace(originalAccessToken));
        Assert.Equal(installationId, loginJson.RootElement.GetProperty("deviceInstallationId").GetString());

        var wrongDeviceResponse = await _client.PostAsJsonAsync("/api/v1/auth/mobile/refresh", new
        {
            refreshToken = originalRefreshToken,
            deviceInstallationId = "1d4d32e8-0cc2-4f57-ab57-797348c8d6d1"
        });
        Assert.Equal(HttpStatusCode.Unauthorized, wrongDeviceResponse.StatusCode);

        var refreshResponse = await _client.PostAsJsonAsync("/api/v1/auth/mobile/refresh", new
        {
            refreshToken = originalRefreshToken,
            deviceInstallationId = installationId
        });
        refreshResponse.EnsureSuccessStatusCode();
        Assert.False(refreshResponse.Headers.TryGetValues("Set-Cookie", out _));
        using var refreshJson = JsonDocument.Parse(await refreshResponse.Content.ReadAsStringAsync());
        var rotatedRefreshToken = refreshJson.RootElement.GetProperty("refreshToken").GetString();
        Assert.False(string.IsNullOrWhiteSpace(rotatedRefreshToken));
        Assert.NotEqual(originalRefreshToken, rotatedRefreshToken);

        var replayResponse = await _client.PostAsJsonAsync("/api/v1/auth/mobile/refresh", new
        {
            refreshToken = originalRefreshToken,
            deviceInstallationId = installationId
        });
        Assert.Equal(HttpStatusCode.Unauthorized, replayResponse.StatusCode);

        var familyResponse = await _client.PostAsJsonAsync("/api/v1/auth/mobile/refresh", new
        {
            refreshToken = rotatedRefreshToken,
            deviceInstallationId = installationId
        });
        Assert.Equal(HttpStatusCode.Unauthorized, familyResponse.StatusCode);
    }

    [Fact]
    public async Task MobileLogout_RevokesOnlyThePresentedDeviceSession()
    {
        const string installationId = "34e05f31-dfdb-4a11-979b-78ec92d9d066";
        var loginResponse = await _client.PostAsJsonAsync("/api/v1/auth/mobile/login", new
        {
            email = BffApplicationFactory.DemoEmail,
            password = BffApplicationFactory.DemoPassword,
            deviceInstallationId = installationId,
            deviceName = "iPhone",
            platform = "ios",
            appVersion = "1.0.0"
        });
        loginResponse.EnsureSuccessStatusCode();
        using var loginJson = JsonDocument.Parse(await loginResponse.Content.ReadAsStringAsync());
        var refreshToken = loginJson.RootElement.GetProperty("refreshToken").GetString();

        var rotatedResponse = await _client.PostAsJsonAsync("/api/v1/auth/mobile/refresh", new
        {
            refreshToken,
            deviceInstallationId = installationId
        });
        rotatedResponse.EnsureSuccessStatusCode();
        using var rotatedJson = JsonDocument.Parse(await rotatedResponse.Content.ReadAsStringAsync());
        var rotatedRefreshToken = rotatedJson.RootElement.GetProperty("refreshToken").GetString();

        var logoutResponse = await _client.PostAsJsonAsync("/api/v1/auth/mobile/logout", new
        {
            refreshToken,
            deviceInstallationId = installationId
        });
        Assert.Equal(HttpStatusCode.NoContent, logoutResponse.StatusCode);

        var refreshResponse = await _client.PostAsJsonAsync("/api/v1/auth/mobile/refresh", new
        {
            refreshToken = rotatedRefreshToken,
            deviceInstallationId = installationId
        });
        Assert.Equal(HttpStatusCode.Unauthorized, refreshResponse.StatusCode);
    }

    [Fact]
    public async Task Refresh_RotatesTokenAndRejectsReusedTokenFamily()
    {
        var clock = new AdjustableTimeProvider(DateTimeOffset.UtcNow);
        using var factory = _factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(clock);
        }));
        using var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            HandleCookies = false
        });
        var loginResponse = await client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email = BffApplicationFactory.DemoEmail,
            password = BffApplicationFactory.DemoPassword
        });
        loginResponse.EnsureSuccessStatusCode();
        var originalCookie = loginResponse.Headers.GetValues("Set-Cookie").Single().Split(';')[0];

        using var refreshRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/refresh")
        {
            Content = JsonContent.Create(new { })
        };
        refreshRequest.Headers.Add("Cookie", originalCookie);
        var refreshResponse = await client.SendAsync(refreshRequest);
        refreshResponse.EnsureSuccessStatusCode();
        var rotatedCookie = refreshResponse.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        Assert.NotEqual(originalCookie, rotatedCookie);

        // UX-020: only the immediate predecessor inside the short reuse grace window is tolerated.
        clock.Advance(TimeSpan.FromSeconds(11));

        using var replayRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/refresh")
        {
            Content = JsonContent.Create(new { })
        };
        replayRequest.Headers.Add("Cookie", originalCookie);
        var replayResponse = await client.SendAsync(replayRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, replayResponse.StatusCode);

        using var familyRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/refresh")
        {
            Content = JsonContent.Create(new { })
        };
        familyRequest.Headers.Add("Cookie", rotatedCookie);
        var familyResponse = await client.SendAsync(familyRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, familyResponse.StatusCode);
    }

    [Theory]
    [InlineData(DebtServiceFailure.InvalidResponse, HttpStatusCode.BadGateway, "Invalid Debt Service response")]
    [InlineData(DebtServiceFailure.Unavailable, HttpStatusCode.ServiceUnavailable, "Debt Service unavailable")]
    [InlineData(DebtServiceFailure.Timeout, HttpStatusCode.GatewayTimeout, "Debt Service timeout")]
    public async Task Dashboard_WhenDebtServiceFails_ReturnsProblemDetails(
        DebtServiceFailure failure,
        HttpStatusCode expectedStatusCode,
        string expectedTitle)
    {
        using var failureFactory = _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IDebtServiceClient>();
                services.AddSingleton<IDebtServiceClient>(new FailingDebtServiceClient(failure));
            });
        });
        using var client = failureFactory.CreateClient();

        var loginResponse = await client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email = BffApplicationFactory.DemoEmail,
            password = BffApplicationFactory.DemoPassword
        });
        loginResponse.EnsureSuccessStatusCode();
        var login = await loginResponse.Content.ReadFromJsonAsync<LoginResponse>();
        Assert.NotNull(login);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/dashboard");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", login.AccessToken);
        var response = await client.SendAsync(request);

        Assert.Equal(expectedStatusCode, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal((int)expectedStatusCode, payload.RootElement.GetProperty("status").GetInt32());
        Assert.Equal(expectedTitle, payload.RootElement.GetProperty("title").GetString());
        Assert.True(payload.RootElement.TryGetProperty("traceId", out _));
    }

    [Fact]
    public async Task DebtFacade_WhenServiceRejectsRequest_PreservesProblemDetails()
    {
        using var failureFactory = _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IDebtServiceClient>();
                services.AddSingleton<IDebtServiceClient>(new RejectedDebtServiceClient());
            });
        });
        using var client = failureFactory.CreateClient();
        var accessToken = await AuthenticateAsync(client);
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/v1/debts/{Guid.Empty}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(404, payload.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("Debt not found", payload.RootElement.GetProperty("title").GetString());
        Assert.Equal("The requested debt does not exist.", payload.RootElement.GetProperty("detail").GetString());
        Assert.Equal($"/api/v1/debts/{Guid.Empty}", payload.RootElement.GetProperty("instance").GetString());
        Assert.True(payload.RootElement.TryGetProperty("traceId", out _));
    }

    [Fact]
    public async Task AccountDeletion_WhenEligible_DeletesUpstreamDataAndIdentity()
    {
        var debtClient = new TrackingDebtServiceClient(canDelete: true);
        var financeClient = new TrackingFinanceServiceClient();
        using var deletionFactory = _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IDebtServiceClient>();
                services.AddSingleton<IDebtServiceClient>(debtClient);
                services.RemoveAll<IFinanceServiceClient>();
                services.AddSingleton<IFinanceServiceClient>(financeClient);
            });
        });
        using var client = deletionFactory.CreateClient();
        var accessToken = await AuthenticateAsync(client);

        using var eligibilityRequest = new HttpRequestMessage(
            HttpMethod.Get,
            "/api/v1/users/me/deletion-eligibility");
        eligibilityRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var eligibilityResponse = await client.SendAsync(eligibilityRequest);
        eligibilityResponse.EnsureSuccessStatusCode();
        var eligibility = await eligibilityResponse.Content
            .ReadFromJsonAsync<FinanceControl.Bff.Contracts.Users.AccountDeletionEligibilityResponse>();
        Assert.True(eligibility?.CanDelete);

        using var deletionRequest = new HttpRequestMessage(HttpMethod.Delete, "/api/v1/users/me")
        {
            Content = JsonContent.Create(new
            {
                password = BffApplicationFactory.DemoPassword,
                confirmation = "EXCLUIR"
            })
        };
        deletionRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var deletionResponse = await client.SendAsync(deletionRequest);

        Assert.Equal(HttpStatusCode.NoContent, deletionResponse.StatusCode);
        Assert.True(debtClient.DeleteCalled);
        Assert.True(financeClient.DeleteCalled);
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            (await client.PostAsJsonAsync("/api/v1/auth/login", new
            {
                email = BffApplicationFactory.DemoEmail,
                password = BffApplicationFactory.DemoPassword
            })).StatusCode);
    }

    [Fact]
    public async Task AccountDeletion_WhenDebtHasBlockers_ReturnsConflictWithoutDeleting()
    {
        var debtClient = new TrackingDebtServiceClient(canDelete: false);
        var financeClient = new TrackingFinanceServiceClient();
        using var deletionFactory = _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IDebtServiceClient>();
                services.AddSingleton<IDebtServiceClient>(debtClient);
                services.RemoveAll<IFinanceServiceClient>();
                services.AddSingleton<IFinanceServiceClient>(financeClient);
            });
        });
        using var client = deletionFactory.CreateClient();
        var accessToken = await AuthenticateAsync(client);
        using var request = new HttpRequestMessage(HttpMethod.Delete, "/api/v1/users/me")
        {
            Content = JsonContent.Create(new
            {
                password = BffApplicationFactory.DemoPassword,
                confirmation = "EXCLUIR"
            })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Account deletion blocked", payload.RootElement.GetProperty("title").GetString());
        Assert.Equal(1, payload.RootElement.GetProperty("openDebtsCount").GetInt32());
        Assert.False(debtClient.DeleteCalled);
        Assert.False(financeClient.DeleteCalled);
    }

    private static async Task<string> AuthenticateAsync(
        HttpClient client,
        string email = BffApplicationFactory.DemoEmail)
    {
        var loginResponse = await client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email,
            password = BffApplicationFactory.DemoPassword
        });
        loginResponse.EnsureSuccessStatusCode();
        var login = await loginResponse.Content.ReadFromJsonAsync<LoginResponse>();
        return Assert.IsType<string>(login?.AccessToken);
    }

    private async Task<ConfirmationEmailOutboxMessage> GetConfirmationOutboxMessageAsync(string email)
    {
        var messages = await GetConfirmationOutboxMessagesAsync(email);
        return Assert.Single(messages);
    }

    private async Task<List<ConfirmationEmailOutboxMessage>> GetConfirmationOutboxMessagesAsync(string email)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var dbContext = scope.ServiceProvider.GetRequiredService<BffDbContext>();
        var user = await userManager.FindByEmailAsync(email);
        var userId = user?.Id ?? throw new InvalidOperationException("Expected the registered test user.");

        return await dbContext.ConfirmationEmailOutbox
            .AsNoTracking()
            .Where(message => message.UserId == userId)
            .ToListAsync();
    }

    private async Task MakeConfirmationOutboxMessageDueAsync(string email)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var dbContext = scope.ServiceProvider.GetRequiredService<BffDbContext>();
        var user = await userManager.FindByEmailAsync(email);
        var userId = user?.Id ?? throw new InvalidOperationException("Expected the registered test user.");
        var message = await dbContext.ConfirmationEmailOutbox
            .SingleAsync(candidate => candidate.UserId == userId);

        message.NextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        await dbContext.SaveChangesAsync();
    }

    private async Task<string> RegisterConfirmAndLoginAsync(string email)
    {
        var register = await _client.PostAsJsonAsync("/api/v1/auth/register", new
        {
            displayName = "Profile user",
            email,
            password = BffApplicationFactory.DemoPassword
        });
        Assert.Equal(HttpStatusCode.Accepted, register.StatusCode);
        Assert.True(await _factory.ProcessNextConfirmationEmailAsync(email));
        var emailSender = _factory.Services.GetRequiredService<TestEmailSender>();
        var confirmationEmail = emailSender.Messages.Last(message =>
            message.RecipientAddress == email && message.Subject.Contains("Confirme", StringComparison.Ordinal));
        var confirmationLink = ExtractSecurityLink(confirmationEmail.HtmlBody);
        var confirmation = await _client.PostAsJsonAsync("/api/v1/auth/confirm-email", new
        {
            userId = confirmationLink.UserId,
            token = confirmationLink.Token
        });
        Assert.Equal(HttpStatusCode.NoContent, confirmation.StatusCode);

        var login = await _client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email,
            password = BffApplicationFactory.DemoPassword
        });
        login.EnsureSuccessStatusCode();
        var session = await login.Content.ReadFromJsonAsync<LoginResponse>();
        return Assert.IsType<string>(session?.AccessToken);
    }

    private async Task<(RegistrationUserSnapshot User, RegistrationSessionSnapshot[] Sessions)>
        CaptureRegistrationAccountStateAsync(string email)
    {
        using var scope = _factory.Services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var dbContext = scope.ServiceProvider.GetRequiredService<BffDbContext>();
        var user = await userManager.FindByEmailAsync(email);
        Assert.NotNull(user);

        var matchingUsers = await dbContext.Users.AsNoTracking()
            .CountAsync(candidate => candidate.NormalizedEmail == email.ToUpperInvariant());
        Assert.Equal(1, matchingUsers);

        var sessions = await dbContext.UserSessions.AsNoTracking()
            .Where(session => session.UserId == user.Id)
            .OrderBy(session => session.Id)
            .Select(session => new RegistrationSessionSnapshot(
                session.Id,
                session.FamilyId,
                session.UserId,
                session.RefreshTokenHash,
                session.CreatedAt,
                session.LastUsedAt,
                session.ExpiresAt,
                session.RevokedAt,
                session.ReplacedBySessionId,
                session.DeviceName,
                session.DeviceInstallationId,
                session.IpAddress))
            .ToArrayAsync();

        return (new RegistrationUserSnapshot(
            user.Id,
            user.UserName,
            user.NormalizedUserName,
            user.Email,
            user.NormalizedEmail,
            user.EmailConfirmed,
            user.PasswordHash,
            user.SecurityStamp,
            user.ConcurrencyStamp,
            user.PhoneNumber,
            user.PhoneNumberConfirmed,
            user.TwoFactorEnabled,
            user.LockoutEnd,
            user.LockoutEnabled,
            user.AccessFailedCount,
            user.DisplayName,
            user.ThemePreference,
            user.EmailNotificationsEnabled,
            user.PushNotificationsEnabled,
            user.AvatarContentType,
            user.AvatarUpdatedAt), sessions);
    }

    private async Task<bool> VerifyExistingPasswordAsync(string email, string password)
    {
        using var scope = _factory.Services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await userManager.FindByEmailAsync(email);
        Assert.NotNull(user);
        return await userManager.CheckPasswordAsync(user, password);
    }

    private async Task<bool> RegistrationUserExistsAsync(string email)
    {
        using var scope = _factory.Services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await userManager.FindByEmailAsync(email);
        return user is not null;
    }

    private static JsonNode ProblemDetailsWithoutRequestIds(JsonElement problemDetails)
    {
        var body = JsonNode.Parse(problemDetails.GetRawText())?.AsObject()
            ?? throw new InvalidOperationException("The validation ProblemDetails body was empty.");
        body.Remove("traceId");
        body.Remove("correlationId");
        return body;
    }

    private static (Guid UserId, string Token) ExtractSecurityLink(string htmlBody)
    {
        var match = Regex.Match(htmlBody, "href=\"(?<link>[^\"]+)\"");
        Assert.True(match.Success);
        var link = new Uri(WebUtility.HtmlDecode(match.Groups["link"].Value));
        var query = QueryHelpers.ParseQuery(link.Query);
        return (Guid.Parse(query["userId"].Single()!), query["token"].Single()!);
    }

    private sealed record RegistrationUserSnapshot(
        Guid Id,
        string? UserName,
        string? NormalizedUserName,
        string? Email,
        string? NormalizedEmail,
        bool EmailConfirmed,
        string? PasswordHash,
        string? SecurityStamp,
        string? ConcurrencyStamp,
        string? PhoneNumber,
        bool PhoneNumberConfirmed,
        bool TwoFactorEnabled,
        DateTimeOffset? LockoutEnd,
        bool LockoutEnabled,
        int AccessFailedCount,
        string DisplayName,
        ThemePreference ThemePreference,
        bool EmailNotificationsEnabled,
        bool PushNotificationsEnabled,
        string? AvatarContentType,
        DateTimeOffset? AvatarUpdatedAt);

    private sealed record RegistrationSessionSnapshot(
        Guid Id,
        Guid FamilyId,
        Guid UserId,
        string RefreshTokenHash,
        DateTimeOffset CreatedAt,
        DateTimeOffset LastUsedAt,
        DateTimeOffset ExpiresAt,
        DateTimeOffset? RevokedAt,
        Guid? ReplacedBySessionId,
        string DeviceName,
        string? DeviceInstallationId,
        string? IpAddress);

    private sealed class FailingDebtServiceClient(DebtServiceFailure failure) : DebtServiceClientStub
    {
        public override Task<DebtSummaryResponse> GetSummaryAsync(
            CancellationToken cancellationToken)
        {
            return Task.FromException<DebtSummaryResponse>(new DebtServiceException(
                failure,
                "Debt Service test failure."));
        }
    }

    private sealed class RejectedDebtServiceClient : DebtServiceClientStub
    {
        public override Task<DebtResponse> GetDebtAsync(
            Guid id,
            CancellationToken cancellationToken)
        {
            return Task.FromException<DebtResponse>(new DebtServiceException(
                DebtServiceFailure.Rejected,
                "Debt Service returned HTTP 404.",
                upstreamStatusCode: 404,
                upstreamProblem: new UpstreamProblemDetails(
                    "Debt not found",
                    "The requested debt does not exist.",
                    new Dictionary<string, JsonElement>())));
        }
    }

    private sealed class TrackingDebtServiceClient(bool canDelete) : DebtServiceClientStub
    {
        public bool DeleteCalled { get; private set; }

        public override Task<FinanceControl.Bff.Clients.Debt.AccountDeletionEligibilityResponse>
            GetAccountDeletionEligibilityAsync(
            CancellationToken cancellationToken) =>
            Task.FromResult(canDelete
                ? new FinanceControl.Bff.Clients.Debt.AccountDeletionEligibilityResponse(
                    true, 0, 0, 0, 0, [])
                : new FinanceControl.Bff.Clients.Debt.AccountDeletionEligibilityResponse(
                    false,
                    1,
                    0,
                    0,
                    0,
                    ["Quite ou remova todas as dívidas abertas das quais você participa."]));

        public override Task DeleteAccountDataAsync(CancellationToken cancellationToken)
        {
            DeleteCalled = true;
            return Task.CompletedTask;
        }
    }

    private sealed class TrackingFinanceServiceClient : FinanceServiceClientStub
    {
        public bool DeleteCalled { get; private set; }

        public override Task DeleteAccountDataAsync(CancellationToken cancellationToken)
        {
            DeleteCalled = true;
            return Task.CompletedTask;
        }
    }

    private sealed class AlertFinanceServiceClient : FinanceServiceClientStub
    {
        public override Task<IReadOnlyList<FinancialGoalResponse>> GetFinancialGoalsAsync(
            CancellationToken cancellationToken)
        {
            var targetDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(7));
            return Task.FromResult<IReadOnlyList<FinancialGoalResponse>>([
                new FinancialGoalResponse(
                    Guid.Parse("00000000-0000-0000-0000-000000000901"),
                    "Reserva de emergência",
                    10_000m,
                    6_000m,
                    4_000m,
                    60m,
                    targetDate,
                    "ACTIVE",
                    4_000m,
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow)
            ]);
        }

        public override Task<MonthlyBudgetResponse> GetMonthlyBudgetAsync(
            string? month,
            CancellationToken cancellationToken) =>
            Task.FromResult(new MonthlyBudgetResponse(
                month ?? DateTime.UtcNow.ToString("yyyy-MM"),
                1_000m,
                850m,
                150m,
                [new BudgetCategoryResponse(
                    "CUSTOM_SUBSCRIPTIONS",
                    "Assinaturas",
                    1_000m,
                    850m,
                    150m,
                    85m)]));
    }
}
