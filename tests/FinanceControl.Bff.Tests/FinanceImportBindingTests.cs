using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FinanceControl.Bff.Contracts.Auth;
using Microsoft.AspNetCore.Mvc.Testing;

namespace FinanceControl.Bff.Tests;

public sealed class FinanceImportBindingTests
{
    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    public async Task MalformedPeriodEndAndMissingKindReturnBadRequestProblemDetails(string environment)
    {
        using var factory = new BffApplicationFactory(environment);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
        using var loginResponse = await client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email = BffApplicationFactory.DemoEmail,
            password = BffApplicationFactory.DemoPassword
        });
        loginResponse.EnsureSuccessStatusCode();
        var login = await loginResponse.Content.ReadFromJsonAsync<LoginResponse>();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer", login!.AccessToken);
        using var pdf = new ByteArrayContent("%PDF-1.4 test"u8.ToArray())
        {
            Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/pdf") }
        };

        using var malformed = await client.PostAsync("/api/v1/finance/imports?kind=STATEMENT&periodEnd=2026-13-45", pdf);
        await AssertProblemAsync(malformed, environment);

        using var missingKind = await client.PostAsync("/api/v1/finance/imports?periodEnd=2026-12-22", pdf);
        await AssertProblemAsync(missingKind, environment);
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, string environment)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(400, document.RootElement.GetProperty("status").GetInt32());
        if (environment == "Development")
        {
            // Development binding failures reach the exception handler; Production already answers 400 ProblemDetails before it.
            Assert.Equal("Invalid request", document.RootElement.GetProperty("title").GetString());
            Assert.False(string.IsNullOrWhiteSpace(document.RootElement.GetProperty("detail").GetString()));
        }
        else
        {
            Assert.False(string.IsNullOrWhiteSpace(document.RootElement.GetProperty("title").GetString()));
        }
    }
}