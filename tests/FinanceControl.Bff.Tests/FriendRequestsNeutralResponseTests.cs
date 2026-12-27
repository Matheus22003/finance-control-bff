using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FinanceControl.Bff.Auth;
using FinanceControl.Bff.Clients;
using FinanceControl.Bff.Clients.Debt;
using FinanceControl.Bff.Contracts.Auth;
using FinanceControl.Bff.Endpoints;
using FinanceControl.Bff.Notifications;
using FinanceControl.Bff.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FinanceControl.Bff.Tests;

// Contract: CRITERIOS-P6-FRIENDS-REQUESTS-20261227.md (P6-1..P6-9, mutations M1..M9), with the signed addendum
// ADENDA-P6-CRITERIOS-VALIDACAO-ESPACOS-20261227.md for P6-3 (surrounding spaces are normalised: " demo@test.local "
// still invites; inner spaces are invalid).
// Family A: POST /api/v1/friends/requests answers 202 Accepted with an empty body for every validly shaped email,
// whether the target exists, is the requester, or the relationship already exists. The debt-service is scripted to
// behave like FinanceControl.DebtService SocialConnectionService.CreateRequestAsync (main): accepted friendship and
// a live request in either direction are 409 conflicts with distinct details; a rejected one is replaced by a new
// request; no relation creates the request.
public sealed class FriendRequestsNeutralResponseTests
{
    private const string ClientA = "198.51.100.20";
    private const string FriendEmail = "friend@test.local";
    private const string NeutralDetail = "Expected the neutral 202 Accepted with an empty body";
    // The numbers the code declares (SocialEndpoints.FriendRequestsPermitLimit / FriendRequestsWindowSeconds),
    // pinned as literals so these tests also compile against a base that does not declare them yet.
    private const int DeclaredPermitLimit = 10;
    private const int DeclaredWindowSeconds = 60;
    private const int DeclaredAttemptsPermitLimit = 60;
    private const int DeclaredAttemptsWindowSeconds = 60;

    // P6-1 (M1: explicit 404 kept) — the existing target and a missing one produce the same status, Content-Type,
    // headers and body; only the existing target reaches the debt service.
    [Fact]
    public async Task P6_1_ExistingAndMissingTarget_ReturnTheSameObservableResponse()
    {
        using var original = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        var debt = new ScriptedSocialDebtClient();
        using var factory = WithDebtClient(original, debt);
        using var client = CreateHttpsClient(factory);
        var demoToken = await LoginAsync(client, BffApplicationFactory.DemoEmail, ClientA);
        var correlation = Guid.NewGuid();

        using var existing = await PostFriendRequestAsync(client, demoToken, FriendEmail, ClientA, correlationId: correlation);
        using var missing = await PostFriendRequestAsync(
            client, demoToken, $"nobody-{Guid.NewGuid():N}@example.com", ClientA, correlationId: correlation);

        var existingSnapshot = await CaptureAsync(existing);
        var missingSnapshot = await CaptureAsync(missing);

        Assert.Equal((int)HttpStatusCode.Accepted, existingSnapshot.Status);
        Assert.True(existingSnapshot.Body == string.Empty, $"{NeutralDetail}, got '{existingSnapshot.Body}'.");
        AssertSameObservableResponse("P6-1 existing vs missing", missingSnapshot, existingSnapshot);
        Assert.Equal(new[] { BffDatabaseInitializer.FriendUserId }, debt.CreateCalls);
    }

    // P6-2 (M2: return the target's name/email in the success body) — the success response carries no target
    // attribute: no name, email, initial, internal id or created friendship id.
    [Fact]
    public async Task P6_2_SuccessResponse_RevealsNothingAboutTheTarget()
    {
        using var original = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        var debt = new ScriptedSocialDebtClient();
        using var factory = WithDebtClient(original, debt);
        using var client = CreateHttpsClient(factory);
        var demoToken = await LoginAsync(client, BffApplicationFactory.DemoEmail, ClientA);
        var targetEmail = $"alvo-{Guid.NewGuid():N}@test.local";
        const string targetName = "Nome Sigiloso do Alvo";
        var targetId = await CreateUserAsync(factory, targetEmail, targetName);

        using var response = await PostFriendRequestAsync(client, demoToken, targetEmail, ClientA);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Single(debt.CreateCalls);
        Assert.Equal(targetId, debt.CreateCalls[0]);
        Assert.Equal(string.Empty, body);
        Assert.DoesNotContain(targetName, body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Sigiloso", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(targetEmail, body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(targetId.ToString(), body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Addressee", body, StringComparison.OrdinalIgnoreCase);
        Assert.Null(response.Content.Headers.ContentType);
        Assert.False(response.Headers.Contains("Location"));
    }

    // P6-3 with the addendum, §2/§3 (M3: validate only after the lookup, only on the path where the target exists)
    // — the three invalid variants get their own validation answer, equal for a real-address-based input and a
    // made-up one, never echo the input, and never reach the debt service. V1 empty, V2 malformed, V3 inner space.
    [Theory]
    [InlineData("", "", "Email is required.")]
    [InlineData("   ", "   ", "Email is required.")]
    [InlineData("friend@test", "nao-e-email", "Email must be valid.")]
    [InlineData("friend @test.local", "nobody-3f1c5a5e-6d0b-4a8e-9a0e-6f6a1b2c3d4e @test.local", "Email must be valid.")]
    // QA Release finding A2: domain labels that the registration policy refuses are refused here too, before any
    // lookup, with the same 400 for an address-based input and a made-up one (the upstream 400 is never reached).
    [InlineData("ana@-foo.com", "nobody@-foo.com", "Email must be valid.")]
    [InlineData("ana@foo-.com", "nobody@foo-.com", "Email must be valid.")]
    [InlineData("ana@sub.-foo.com", "nobody@sub.-foo.com", "Email must be valid.")]
    [InlineData("ana@foo..com", "nobody@foo..com", "Email must be valid.")]
    [InlineData("ana@foo", "nobody@foo", "Email must be valid.")]
    [InlineData("ana@-foo.test.local", "nobody@-foo.test.local", "Email must be valid.")]
    public async Task P6_3_InvalidEmail_IsRejectedTheSameWay_WhetherOrNotTheAddressExists(
        string existingBased, string missingBased, string expectedMessage)
    {
        using var original = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        var debt = new ScriptedSocialDebtClient();
        using var factory = WithDebtClient(original, debt);
        using var client = CreateHttpsClient(factory);
        var demoToken = await LoginAsync(client, BffApplicationFactory.DemoEmail, ClientA);
        var correlation = Guid.NewGuid();

        using var existingResponse = await PostFriendRequestAsync(client, demoToken, existingBased, ClientA, correlationId: correlation);
        using var missingResponse = await PostFriendRequestAsync(client, demoToken, missingBased, ClientA, correlationId: correlation);

        var existingSnapshot = await CaptureAsync(existingResponse);
        var missingSnapshot = await CaptureAsync(missingResponse);

        Assert.True(existingSnapshot.Status == (int)HttpStatusCode.BadRequest,
            $"P6-3 '{existingBased}': expected 400, got {existingSnapshot.Status}.");
        Assert.Equal("application/problem+json", existingResponse.Content.Headers.ContentType?.MediaType);
        AssertSameObservableResponse("P6-3 invalid email", missingSnapshot, existingSnapshot);
        var problem = JsonNode.Parse(existingSnapshot.Body)!.AsObject();
        Assert.Equal("One or more validation errors occurred.", problem["title"]!.GetValue<string>());
        Assert.Equal(expectedMessage, problem["errors"]!["email"]![0]!.GetValue<string>());
        // The validation message never echoes what was typed.
        if (existingBased.Trim().Length > 0)
        {
            Assert.DoesNotContain(existingBased.Trim(), existingSnapshot.Body, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Empty(debt.CreateCalls);
    }

    // P6-3 with the addendum, §3 (the case that changed) — surrounding spaces are normalised before validation:
    // " friend@test.local " is 202, identical to " nobody-{guid}@test.local ", and the request IS created for the
    // real target; the made-up address creates nothing. An implementation that validates the form before
    // normalising, or only on the missing path, answers the two differently and fails here (M3).
    [Fact]
    public async Task P6_3_SurroundingSpaces_AreNormalised_AndStillInviteTheRealTarget()
    {
        using var original = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        var debt = new ScriptedSocialDebtClient();
        using var factory = WithDebtClient(original, debt);
        using var client = CreateHttpsClient(factory);
        var demoToken = await LoginAsync(client, BffApplicationFactory.DemoEmail, ClientA);
        var correlation = Guid.NewGuid();

        using var realPadded = await PostFriendRequestAsync(
            client, demoToken, $" {FriendEmail} ", ClientA, correlationId: correlation);
        var realSnapshot = await CaptureAsync(realPadded);

        Assert.True(realSnapshot.Status == (int)HttpStatusCode.Accepted,
            $"P6-3 ' {FriendEmail} ': expected 202, got {realSnapshot.Status} ({realSnapshot.Body}).");
        Assert.True(realSnapshot.Body == string.Empty, $"{NeutralDetail}, got '{realSnapshot.Body}'.");
        Assert.Equal(new[] { BffDatabaseInitializer.FriendUserId }, debt.CreateCalls);

        using var missingPadded = await PostFriendRequestAsync(
            client, demoToken, $" nobody-{Guid.NewGuid():N}@test.local ", ClientA, correlationId: correlation);
        var missingSnapshot = await CaptureAsync(missingPadded);

        Assert.True(missingSnapshot.Status == (int)HttpStatusCode.Accepted,
            $"P6-3 ' nobody-...@test.local ': expected 202, got {missingSnapshot.Status} ({missingSnapshot.Body}).");
        AssertSameObservableResponse("P6-3 padded real vs padded missing", missingSnapshot, realSnapshot);
        // Only the real target was handed to the debt service; the made-up address created nothing.
        Assert.Equal(new[] { BffDatabaseInitializer.FriendUserId }, debt.CreateCalls);
    }

    // P6-3 (QA Release finding A2) — an account whose stored address has an invalid domain label (a form the
    // registration policy refuses, so it can only come from an import or a seed) is refused by the validator
    // before any lookup: the same 400 as a made-up address, and the upstream 400 is never reached.
    [Theory]
    [InlineData("ana@-foo.com")]
    [InlineData("ana@foo-.com")]
    public async Task P6_3_InvalidDomainLabel_IsRefusedBeforeLookup_EvenForAStoredAccount(string storedEmail)
    {
        using var original = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        var debt = new ScriptedSocialDebtClient();
        using var factory = WithDebtClient(original, debt);
        using var client = CreateHttpsClient(factory);
        var demoToken = await LoginAsync(client, BffApplicationFactory.DemoEmail, ClientA);
        await CreateUserAsync(factory, storedEmail, "Conta Legada");
        var correlation = Guid.NewGuid();

        var label = storedEmail[storedEmail.IndexOf('@')..];
        using var existingResponse = await PostFriendRequestAsync(client, demoToken, storedEmail, ClientA, correlationId: correlation);
        using var missingResponse = await PostFriendRequestAsync(
            client, demoToken, $"nobody-{Guid.NewGuid():N}{label}", ClientA, correlationId: correlation);

        var existingSnapshot = await CaptureAsync(existingResponse);
        var missingSnapshot = await CaptureAsync(missingResponse);

        Assert.True(existingSnapshot.Status == (int)HttpStatusCode.BadRequest,
            $"P6-3 A2 '{storedEmail}': expected 400, got {existingSnapshot.Status} ({existingSnapshot.Body}).");
        Assert.Equal("application/problem+json", existingResponse.Content.Headers.ContentType?.MediaType);
        AssertSameObservableResponse($"P6-3 A2 '{storedEmail}' vs made-up", missingSnapshot, existingSnapshot);
        var problem = JsonNode.Parse(existingSnapshot.Body)!.AsObject();
        Assert.Equal("Email must be valid.", problem["errors"]!["email"]![0]!.GetValue<string>());
        Assert.Empty(debt.CreateCalls);
    }

    // P6-3 (vazia) — a body without the email property ({}) or with it explicitly null ({"email": null}) is an
    // empty email, not a server error: same 400 "Email is required." as "" and "   ", identical for both, no echo,
    // nothing sent to the debt service. The base (17fee81) answered 400 here because it used
    // string.IsNullOrWhiteSpace(request.Email); trimming the raw value directly would turn it into a 500.
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"email\":null}")]
    [InlineData("{\"Email\":null}")]
    public async Task P6_3_MissingOrNullEmail_IsTheSameValidationAnswerAsEmpty(string rawBody)
    {
        using var original = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        var debt = new ScriptedSocialDebtClient();
        using var factory = WithDebtClient(original, debt);
        using var client = CreateHttpsClient(factory);
        var demoToken = await LoginAsync(client, BffApplicationFactory.DemoEmail, ClientA);
        var correlation = Guid.NewGuid();

        using var nullResponse = await PostRawFriendRequestAsync(client, demoToken, rawBody, ClientA, correlationId: correlation);
        using var emptyResponse = await PostFriendRequestAsync(client, demoToken, string.Empty, ClientA, correlationId: correlation);

        var nullSnapshot = await CaptureAsync(nullResponse);
        var emptySnapshot = await CaptureAsync(emptyResponse);

        Assert.True(nullSnapshot.Status == (int)HttpStatusCode.BadRequest,
            $"P6-3 body '{rawBody}': expected 400, got {nullSnapshot.Status} ({nullSnapshot.Body}).");
        Assert.Equal("application/problem+json", nullResponse.Content.Headers.ContentType?.MediaType);
        AssertSameObservableResponse($"P6-3 '{rawBody}' vs empty string", emptySnapshot, nullSnapshot);
        var problem = JsonNode.Parse(nullSnapshot.Body)!.AsObject();
        Assert.Equal("One or more validation errors occurred.", problem["title"]!.GetValue<string>());
        Assert.Equal("Email is required.", problem["errors"]!["email"]![0]!.GetValue<string>());
        Assert.Empty(debt.CreateCalls);
    }

    // P6-4 (M4: self-request answered differently) — asking yourself is the same observable answer as asking a
    // missing address, and nothing is created.
    [Fact]
    public async Task P6_4_RequestToSelf_IsIndistinguishableFromAMissingTarget()
    {
        using var original = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        var debt = new ScriptedSocialDebtClient();
        using var factory = WithDebtClient(original, debt);
        using var client = CreateHttpsClient(factory);
        var demoToken = await LoginAsync(client, BffApplicationFactory.DemoEmail, ClientA);
        var correlation = Guid.NewGuid();

        using var self = await PostFriendRequestAsync(client, demoToken, BffApplicationFactory.DemoEmail, ClientA, correlationId: correlation);
        using var missing = await PostFriendRequestAsync(
            client, demoToken, $"nobody-{Guid.NewGuid():N}@example.com", ClientA, correlationId: correlation);

        var selfSnapshot = await CaptureAsync(self);
        var missingSnapshot = await CaptureAsync(missing);

        Assert.Equal((int)HttpStatusCode.Accepted, selfSnapshot.Status);
        Assert.True(selfSnapshot.Body == string.Empty, $"{NeutralDetail}, got '{selfSnapshot.Body}'.");
        AssertSameObservableResponse("P6-4 self vs missing", missingSnapshot, selfSnapshot);
        Assert.Empty(debt.CreateCalls);
    }

    // P6-5 (M5: distinct 409 per relationship state) — already a friend, pending in the opposite direction, already
    // rejected and no relation give the same observable answer.
    [Fact]
    public async Task P6_5_RelationshipState_DoesNotLeak()
    {
        using var original = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        var debt = new ScriptedSocialDebtClient();
        using var factory = WithDebtClient(original, debt);
        using var client = CreateHttpsClient(factory);
        var demoToken = await LoginAsync(client, BffApplicationFactory.DemoEmail, ClientA);

        var acceptedId = await CreateUserAsync(factory, $"amigo-{Guid.NewGuid():N}@test.local", "Alvo Amigo");
        var oppositePendingId = await CreateUserAsync(factory, $"pendente-{Guid.NewGuid():N}@test.local", "Alvo Pendente");
        var rejectedId = await CreateUserAsync(factory, $"recusado-{Guid.NewGuid():N}@test.local", "Alvo Recusado");
        var noneId = await CreateUserAsync(factory, $"sem-relacao-{Guid.NewGuid():N}@test.local", "Alvo Sem Relacao");
        var emails = await EmailsOfAsync(factory, [acceptedId, oppositePendingId, rejectedId, noneId]);
        debt.SetState(acceptedId, RelationshipState.Accepted);
        debt.SetState(oppositePendingId, RelationshipState.PendingFromTarget); // the target had asked the requester
        debt.SetState(rejectedId, RelationshipState.Rejected);
        // noneId stays with no relationship at all.

        var correlation = Guid.NewGuid();
        var states = new (string Name, Guid Id)[]
        {
            ("already a friend", acceptedId),
            ("pending in the opposite direction", oppositePendingId),
            ("already rejected", rejectedId),
            ("no relation", noneId)
        };
        var snapshots = new List<(string Name, ResponseSnapshot Snapshot)>();
        foreach (var (name, id) in states)
        {
            using var response = await PostFriendRequestAsync(client, demoToken, emails[id], ClientA, correlationId: correlation);
            snapshots.Add((name, await CaptureAsync(response)));
        }

        foreach (var (name, snapshot) in snapshots)
        {
            Assert.True(snapshot.Status == (int)HttpStatusCode.Accepted, $"P6-5 {name}: expected 202, got {snapshot.Status} ({snapshot.Body}).");
            Assert.True(snapshot.Body == string.Empty, $"P6-5 {name}: expected an empty body, got '{snapshot.Body}'.");
            AssertSameObservableResponse($"P6-5 {name} vs no relation", snapshots[^1].Snapshot, snapshot);
        }
        // All four real accounts were resolved and handed to the debt service; none of them is distinguishable.
        Assert.True(states.Select(state => state.Id).OrderBy(id => id).SequenceEqual(debt.CreateCalls.OrderBy(id => id)),
            "P6-5: the four real accounts were not all handed to the debt service.");
    }

    // P6-6 (M6: 409 whenever the debt service reports an existing request, including one between a target the
    // requester never contacted) — repeating the request one has just created answers exactly like a missing target.
    [Fact]
    public async Task P6_6_RepeatedRequest_IsTheSameResponseAsAMissingTarget()
    {
        using var original = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        var debt = new ScriptedSocialDebtClient();
        using var factory = WithDebtClient(original, debt);
        using var client = CreateHttpsClient(factory);
        var demoToken = await LoginAsync(client, BffApplicationFactory.DemoEmail, ClientA);
        var targetEmail = $"alvo-{Guid.NewGuid():N}@test.local";
        var targetId = await CreateUserAsync(factory, targetEmail, "Alvo Repetido");
        var correlation = Guid.NewGuid();

        using var first = await PostFriendRequestAsync(client, demoToken, targetEmail, ClientA, correlationId: correlation);
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Single(debt.CreateCalls);

        using var repeated = await PostFriendRequestAsync(client, demoToken, targetEmail, ClientA, correlationId: correlation);
        using var missing = await PostFriendRequestAsync(
            client, demoToken, $"nobody-{Guid.NewGuid():N}@example.com", ClientA, correlationId: correlation);

        var repeatedSnapshot = await CaptureAsync(repeated);
        var missingSnapshot = await CaptureAsync(missing);

        Assert.Equal((int)HttpStatusCode.Accepted, repeatedSnapshot.Status);
        Assert.True(repeatedSnapshot.Body == string.Empty, $"{NeutralDetail}, got '{repeatedSnapshot.Body}'.");
        AssertSameObservableResponse("P6-6 repeated vs missing", missingSnapshot, repeatedSnapshot);
        // Both attempts on the real target were handed to the debt service (the second is its 409, swallowed).
        Assert.Equal(2, debt.CreateCalls.Length);
        Assert.All(debt.CreateCalls, id => Assert.Equal(targetId, id));
    }

    // P6-7 (with QA Release finding A1) — the numbers are declared in code: a wide attempts bucket (60/60 s) and
    // a narrow creations bucket (10/60 s), per authenticated account, both configurable.
    [Fact]
    public void P6_7_LimitNumbers_AreDeclaredInCode()
    {
        var type = typeof(SocialEndpoints);
        Assert.Equal(DeclaredPermitLimit, type.GetField("FriendRequestsPermitLimit")?.GetRawConstantValue());
        Assert.Equal(DeclaredWindowSeconds, type.GetField("FriendRequestsWindowSeconds")?.GetRawConstantValue());
        Assert.Equal(DeclaredAttemptsPermitLimit, type.GetField("FriendRequestsAttemptsPermitLimit")?.GetRawConstantValue());
        Assert.Equal(DeclaredAttemptsWindowSeconds, type.GetField("FriendRequestsAttemptsWindowSeconds")?.GetRawConstantValue());
        Assert.Equal("friend-requests", type.GetField("FriendRequestsRateLimitPolicy")?.GetRawConstantValue());
    }

    // P6-7 (A1, a) — many failed attempts (missing targets, nothing created) do not block creations: the wide
    // attempts bucket absorbs more failed attempts than the creations allowance (11 > 10), the narrow creations
    // bucket is untouched, and a real request still passes. Without the two buckets the eleventh attempt was
    // already 429 even though nothing had been created.
    [Fact]
    public async Task P6_7_FailedAttempts_DoNotBlockCreations()
    {
        using var original = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        var debt = new ScriptedSocialDebtClient();
        using var factory = WithDebtClient(original, debt);
        using var client = CreateHttpsClient(factory);
        var demoToken = await LoginAsync(client, BffApplicationFactory.DemoEmail, ClientA);

        for (var attempt = 1; attempt <= DeclaredPermitLimit + 1; attempt++)
        {
            using var failedAttempt = await PostFriendRequestAsync(
                client, demoToken, $"nobody-{Guid.NewGuid():N}@example.com", ClientA);
            Assert.Equal(HttpStatusCode.Accepted, failedAttempt.StatusCode);
        }
        Assert.Empty(debt.CreateCalls);

        // More failed attempts than the creations allowance, and the creation bucket was never charged.
        var targetEmail = $"alvo-{Guid.NewGuid():N}@test.local";
        var targetId = await CreateUserAsync(factory, targetEmail, "Alvo Depois Das Tentativas");
        using var real = await PostFriendRequestAsync(client, demoToken, targetEmail, ClientA);
        Assert.Equal(HttpStatusCode.Accepted, real.StatusCode);
        Assert.Equal(new[] { targetId }, debt.CreateCalls);

        // The attempts bucket itself is not unlimited: after its declared allowance it rejects, even a real target.
        for (var attempt = 1; attempt <= DeclaredAttemptsPermitLimit - (DeclaredPermitLimit + 1) - 1; attempt++)
        {
            using var failedAttempt = await PostFriendRequestAsync(
                client, demoToken, $"nobody-{Guid.NewGuid():N}@example.com", ClientA);
            Assert.Equal(HttpStatusCode.Accepted, failedAttempt.StatusCode);
        }
        using var attemptsExhausted = await PostFriendRequestAsync(client, demoToken, targetEmail, ClientA);
        await AssertFriendRequestsLimitedAsync(attemptsExhausted, DeclaredAttemptsWindowSeconds);
    }

    // P6-7 (A1, b) — the creations bucket limits at the declared number: the declared allowance of real requests
    // passes, the next real request of the same account is 429 with Retry-After equal to the declared creation
    // window, and nothing beyond the allowance reached the debt service.
    [Fact]
    public async Task P6_7_CreationLimit_AllowsTheDeclaredNumber_ThenRejectsWithRetryAfter()
    {
        using var original = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        var debt = new ScriptedSocialDebtClient();
        using var factory = WithDebtClient(original, debt);
        using var client = CreateHttpsClient(factory);
        var demoToken = await LoginAsync(client, BffApplicationFactory.DemoEmail, ClientA);
        var targetEmails = new List<string>();
        for (var index = 0; index < DeclaredPermitLimit + 1; index++)
        {
            var targetEmail = $"alvo-{index}-{Guid.NewGuid():N}@test.local";
            await CreateUserAsync(factory, targetEmail, $"Alvo {index}");
            targetEmails.Add(targetEmail);
        }

        for (var attempt = 0; attempt < DeclaredPermitLimit; attempt++)
        {
            using var allowed = await PostFriendRequestAsync(client, demoToken, targetEmails[attempt], ClientA);
            Assert.Equal(HttpStatusCode.Accepted, allowed.StatusCode);
        }
        Assert.Equal(DeclaredPermitLimit, debt.CreateCalls.Length);

        using var rejected = await PostFriendRequestAsync(client, demoToken, targetEmails[DeclaredPermitLimit], ClientA);
        await AssertFriendRequestsLimitedAsync(rejected, DeclaredWindowSeconds);
        Assert.Equal(DeclaredPermitLimit, debt.CreateCalls.Length);
    }

    // P6-7 (A1, c) — the attempts bucket also limits at its declared number, announces its own window, and its key
    // is the account: A stays rejected from another address and with a forged forwarding header, B passes.
    [Fact]
    public async Task P6_7_AttemptLimit_AllowsTheDeclaredNumber_ThenRejectsWithRetryAfter()
    {
        using var original = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        var debt = new ScriptedSocialDebtClient();
        using var factory = WithDebtClient(original, debt);
        using var client = CreateHttpsClient(factory);
        var demoToken = await LoginAsync(client, BffApplicationFactory.DemoEmail, ClientA);
        var friendToken = await LoginAsync(client, FriendEmail, ClientA);

        for (var attempt = 1; attempt <= DeclaredAttemptsPermitLimit; attempt++)
        {
            using var allowed = await PostFriendRequestAsync(
                client, demoToken, $"nobody-{Guid.NewGuid():N}@example.com", ClientA);
            Assert.Equal(HttpStatusCode.Accepted, allowed.StatusCode);
        }

        using var rejected = await PostFriendRequestAsync(client, demoToken, $"nobody-{Guid.NewGuid():N}@example.com", ClientA);
        await AssertFriendRequestsLimitedAsync(rejected, DeclaredAttemptsWindowSeconds);

        // Same account, other address and forged header: still limited. Other account, same address: passes.
        using var otherAddress = await PostFriendRequestAsync(
            client, demoToken, $"nobody-{Guid.NewGuid():N}@example.com", "203.0.113.77", forwardedFor: "203.0.113.77");
        await AssertFriendRequestsLimitedAsync(otherAddress, DeclaredAttemptsWindowSeconds);
        using var otherAccount = await PostFriendRequestAsync(
            client, friendToken, $"nobody-{Guid.NewGuid():N}@example.com", ClientA);
        Assert.Equal(HttpStatusCode.Accepted, otherAccount.StatusCode);
        Assert.Empty(debt.CreateCalls);
    }

    // P6-7 / §7 — the numbers are declared in code and overridable in configuration: both buckets honour another
    // allowance and another window, each with its own Retry-After.
    [Fact]
    public async Task P6_7_DeclaredLimit_IsConfigurable()
    {
        using var original = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        var debt = new ScriptedSocialDebtClient();
        using var factory = WithDebtClient(original, debt, new Dictionary<string, string?>
        {
            ["RateLimiting:FriendRequestsPermitLimit"] = "3",
            ["RateLimiting:FriendRequestsWindowSeconds"] = "15",
            ["RateLimiting:FriendRequestsAttemptsPermitLimit"] = "5",
            ["RateLimiting:FriendRequestsAttemptsWindowSeconds"] = "20"
        });
        using var client = CreateHttpsClient(factory);
        var demoToken = await LoginAsync(client, BffApplicationFactory.DemoEmail, ClientA);
        var friendToken = await LoginAsync(client, FriendEmail, ClientA);

        // Account demo: attempts window configured to 5/20 s.
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            using var allowed = await PostFriendRequestAsync(client, demoToken, $"nobody-{Guid.NewGuid():N}@example.com", ClientA);
            Assert.Equal(HttpStatusCode.Accepted, allowed.StatusCode);
        }
        using var attemptsRejected = await PostFriendRequestAsync(client, demoToken, $"nobody-{Guid.NewGuid():N}@example.com", ClientA);
        await AssertFriendRequestsLimitedAsync(attemptsRejected, 20);

        // Account friend: creations window configured to 3/15 s.
        var targetEmails = new List<string>();
        for (var index = 0; index < 4; index++)
        {
            var targetEmail = $"alvo-cfg-{index}-{Guid.NewGuid():N}@test.local";
            await CreateUserAsync(factory, targetEmail, $"Alvo cfg {index}");
            targetEmails.Add(targetEmail);
        }
        for (var attempt = 0; attempt < 3; attempt++)
        {
            using var allowed = await PostFriendRequestAsync(client, friendToken, targetEmails[attempt], ClientA);
            Assert.Equal(HttpStatusCode.Accepted, allowed.StatusCode);
        }
        using var creationsRejected = await PostFriendRequestAsync(client, friendToken, targetEmails[3], ClientA);
        await AssertFriendRequestsLimitedAsync(creationsRejected, 15);
    }

    // P6-7 / §7 — a non-positive number fails at startup instead of disabling the limit silently.
    [Theory]
    [InlineData("FriendRequestsPermitLimit", "0")]
    [InlineData("FriendRequestsPermitLimit", "-1")]
    [InlineData("FriendRequestsWindowSeconds", "0")]
    [InlineData("FriendRequestsAttemptsPermitLimit", "0")]
    [InlineData("FriendRequestsAttemptsPermitLimit", "-1")]
    [InlineData("FriendRequestsAttemptsWindowSeconds", "0")]
    public void P6_7_InvalidLimitConfiguration_FailsAtStartup(string key, string value)
    {
        using var original = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        using var factory = original.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [$"RateLimiting:{key}"] = value
                })));

        var error = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
        Assert.Contains(key, error.Message);
    }

    // P6-8 (M8: limit keyed by IP or by a forwarding header) — the buckets follow the authenticated account:
    // A stays limited on its creations while changing address and forging the header on every request, and B
    // from the same address still passes.
    [Fact]
    public async Task P6_8_LimitFollowsTheAccount_NotTheAddressOrForwardedFor()
    {
        using var original = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        var debt = new ScriptedSocialDebtClient();
        using var factory = WithDebtClient(original, debt);
        using var client = CreateHttpsClient(factory);
        var demoToken = await LoginAsync(client, BffApplicationFactory.DemoEmail, ClientA);
        var friendToken = await LoginAsync(client, FriendEmail, ClientA);
        var targetEmails = new List<string>();
        for (var index = 0; index < DeclaredPermitLimit + 4; index++)
        {
            var targetEmail = $"alvo-{index}-{Guid.NewGuid():N}@test.local";
            await CreateUserAsync(factory, targetEmail, $"Alvo {index}");
            targetEmails.Add(targetEmail);
        }

        for (var attempt = 0; attempt < DeclaredPermitLimit; attempt++)
        {
            using var allowed = await PostFriendRequestAsync(
                client, demoToken, targetEmails[attempt], ClientA, forwardedFor: ClientA);
            Assert.Equal(HttpStatusCode.Accepted, allowed.StatusCode);
        }

        // Same account, a different address and a different forged header on every request: still limited.
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var otherAddress = $"203.0.113.{attempt}";
            using var stillRejected = await PostFriendRequestAsync(
                client, demoToken, targetEmails[DeclaredPermitLimit + attempt - 1], otherAddress, forwardedFor: otherAddress);
            await AssertFriendRequestsLimitedAsync(stillRejected, DeclaredWindowSeconds);
        }

        // Another account, same address as A started from, no header games: passes.
        using var friendAllowed = await PostFriendRequestAsync(
            client, friendToken, targetEmails[DeclaredPermitLimit + 3], ClientA);
        Assert.Equal(HttpStatusCode.Accepted, friendAllowed.StatusCode);

        // And B naming A's address in the header neither inherits A's rejection nor resets A's bucket.
        var friendSecond = $"alvo-b-{Guid.NewGuid():N}@test.local";
        await CreateUserAsync(factory, friendSecond, "Alvo B");
        using var friendForging = await PostFriendRequestAsync(
            client, friendToken, friendSecond, ClientA, forwardedFor: ClientA);
        Assert.Equal(HttpStatusCode.Accepted, friendForging.StatusCode);
        var demoExtra = $"alvo-a-extra-{Guid.NewGuid():N}@test.local";
        await CreateUserAsync(factory, demoExtra, "Alvo A extra");
        using var demoAgain = await PostFriendRequestAsync(
            client, demoToken, demoExtra, ClientA, forwardedFor: ClientA);
        await AssertFriendRequestsLimitedAsync(demoAgain, DeclaredWindowSeconds);
    }

    // P6-9 (M9: 429 only for certain targets or with a body that distinguishes them) — the 429 is the same for a
    // missing and an existing target, in both directions, whichever bucket produced it. Attempts and creations are
    // configured to the same small number and window: A exhausts the attempts bucket against missing addresses;
    // B exhausts both buckets against real targets.
    [Fact]
    public async Task P6_9_LimitResponse_IsTheSameForMissingAndExistingTargets()
    {
        using var original = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        var debt = new ScriptedSocialDebtClient();
        using var factory = WithDebtClient(original, debt, new Dictionary<string, string?>
        {
            ["RateLimiting:FriendRequestsPermitLimit"] = "3",
            ["RateLimiting:FriendRequestsWindowSeconds"] = "60",
            ["RateLimiting:FriendRequestsAttemptsPermitLimit"] = "3",
            ["RateLimiting:FriendRequestsAttemptsWindowSeconds"] = "60"
        });
        using var client = CreateHttpsClient(factory);
        var demoToken = await LoginAsync(client, BffApplicationFactory.DemoEmail, ClientA);
        var friendToken = await LoginAsync(client, FriendEmail, ClientA);
        var correlation = Guid.NewGuid();

        // A exhausts its attempts bucket hammering missing targets.
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            using var allowed = await PostFriendRequestAsync(
                client, demoToken, $"nobody-{Guid.NewGuid():N}@example.com", ClientA);
            Assert.Equal(HttpStatusCode.Accepted, allowed.StatusCode);
        }
        using var aOnRealTarget = await PostFriendRequestAsync(client, demoToken, FriendEmail, ClientA, correlationId: correlation);
        using var aOnMissingTarget = await PostFriendRequestAsync(
            client, demoToken, $"nobody-{Guid.NewGuid():N}@example.com", ClientA, correlationId: correlation);

        // B exhausts both buckets against real targets.
        var targetEmails = new List<string>();
        for (var index = 0; index < 3; index++)
        {
            var targetEmail = $"alvo-{index}-{Guid.NewGuid():N}@test.local";
            await CreateUserAsync(factory, targetEmail, $"Alvo {index}");
            targetEmails.Add(targetEmail);
        }
        for (var attempt = 0; attempt < 3; attempt++)
        {
            using var allowed = await PostFriendRequestAsync(
                client, friendToken, targetEmails[attempt], ClientA);
            Assert.Equal(HttpStatusCode.Accepted, allowed.StatusCode);
        }
        using var bOnMissingTarget = await PostFriendRequestAsync(
            client, friendToken, $"nobody-{Guid.NewGuid():N}@example.com", ClientA, correlationId: correlation);
        var extraTarget = $"alvo-extra-{Guid.NewGuid():N}@test.local";
        await CreateUserAsync(factory, extraTarget, "Alvo extra");
        using var bOnRealTarget = await PostFriendRequestAsync(
            client, friendToken, extraTarget, ClientA, correlationId: correlation);

        await AssertFriendRequestsLimitedAsync(aOnRealTarget, 60);
        var expected = await CaptureAsync(aOnRealTarget);
        foreach (var (name, response) in new (string, HttpResponseMessage)[]
                 {
                     ("A on missing target", aOnMissingTarget),
                     ("B on missing target", bOnMissingTarget),
                     ("B on real target", bOnRealTarget)
                 })
        {
            await AssertFriendRequestsLimitedAsync(response, 60);
            AssertSameObservableResponse($"P6-9 {name} vs A on real target", expected, await CaptureAsync(response));
        }
    }

    // Family A — the request really is created and the target notified only when the target exists; a missing
    // address is accepted and creates nothing.
    [Fact]
    public async Task FamilyA_RequestIsCreatedAndNotifiedOnlyForAnExistingTarget()
    {
        using var original = new BffApplicationFactory("Production", enableTestClientIpHeader: true);
        var debt = new ScriptedSocialDebtClient();
        using var factory = WithDebtClient(original, debt);
        using var client = CreateHttpsClient(factory);
        var demoToken = await LoginAsync(client, BffApplicationFactory.DemoEmail, ClientA);
        var targetEmail = $"alvo-{Guid.NewGuid():N}@test.local";
        var targetId = await CreateUserAsync(factory, targetEmail, "Alvo Notificado");

        using (var missing = await PostFriendRequestAsync(client, demoToken, $"nobody-{Guid.NewGuid():N}@example.com", ClientA))
        {
            Assert.Equal(HttpStatusCode.Accepted, missing.StatusCode);
        }
        Assert.Empty(debt.CreateCalls);
        Assert.Empty(await NotificationsForAsync(factory, targetId));

        using (var existing = await PostFriendRequestAsync(client, demoToken, targetEmail, ClientA))
        {
            Assert.Equal(HttpStatusCode.Accepted, existing.StatusCode);
        }
        Assert.Equal(new[] { targetId }, debt.CreateCalls);
        var notification = Assert.Single(await NotificationsForAsync(factory, targetId));
        Assert.Equal(NotificationType.FriendRequest, notification.Type);
    }

    private static WebApplicationFactory<Program> WithDebtClient(
        BffApplicationFactory original,
        IDebtServiceClient debtClient,
        Dictionary<string, string?>? configuration = null) =>
        original.WithWebHostBuilder(builder =>
        {
            if (configuration is not null)
            {
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(configuration));
            }
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IDebtServiceClient>();
                services.AddSingleton(debtClient);
            });
        });

    private static HttpClient CreateHttpsClient(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            HandleCookies = false,
            AllowAutoRedirect = false
        });
        client.BaseAddress = new Uri("https://localhost");
        return client;
    }

    private static async Task<string> LoginAsync(HttpClient client, string email, string clientIp)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/login")
        {
            Content = JsonContent.Create(new { email, password = BffApplicationFactory.DemoPassword })
        };
        request.Headers.Add("X-Test-Client-IP", clientIp);
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var login = await response.Content.ReadFromJsonAsync<LoginResponse>();
        return Assert.IsType<string>(login?.AccessToken);
    }

    private static Task<HttpResponseMessage> PostFriendRequestAsync(
        HttpClient client,
        string accessToken,
        string email,
        string clientIp,
        string? forwardedFor = null,
        Guid? correlationId = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/friends/requests")
        {
            Content = JsonContent.Create(new { email })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Add("X-Test-Client-IP", clientIp);
        if (forwardedFor is not null)
        {
            request.Headers.Add("X-Forwarded-For", forwardedFor);
        }
        if (correlationId is not null)
        {
            request.Headers.Add("X-Correlation-ID", correlationId.Value.ToString("D"));
        }
        return client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> PostRawFriendRequestAsync(
        HttpClient client,
        string accessToken,
        string rawJson,
        string clientIp,
        string? forwardedFor = null,
        Guid? correlationId = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/friends/requests")
        {
            Content = new StringContent(rawJson, System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Add("X-Test-Client-IP", clientIp);
        if (forwardedFor is not null)
        {
            request.Headers.Add("X-Forwarded-For", forwardedFor);
        }
        if (correlationId is not null)
        {
            request.Headers.Add("X-Correlation-ID", correlationId.Value.ToString("D"));
        }
        return client.SendAsync(request);
    }

    private static async Task<Guid> CreateUserAsync(WebApplicationFactory<Program> factory, string email, string displayName)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = email,
            Email = email,
            EmailConfirmed = true,
            DisplayName = displayName
        };
        var result = await userManager.CreateAsync(user, BffApplicationFactory.DemoPassword);
        Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(error => error.Description)));
        return user.Id;
    }

    private static async Task<Dictionary<Guid, string>> EmailsOfAsync(
        WebApplicationFactory<Program> factory, IReadOnlyList<Guid> userIds)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<BffDbContext>();
        return await dbContext.Users
            .AsNoTracking()
            .Where(user => userIds.Contains(user.Id))
            .ToDictionaryAsync(user => user.Id, user => user.Email!);
    }

    private static async Task<List<UserNotification>> NotificationsForAsync(
        WebApplicationFactory<Program> factory, Guid userId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<BffDbContext>();
        return await dbContext.Notifications
            .AsNoTracking()
            .Where(notification => notification.UserId == userId)
            .ToListAsync();
    }

    private static async Task AssertFriendRequestsLimitedAsync(HttpResponseMessage response, int expectedWindowSeconds)
    {
        var snapshot = await CaptureAsync(response);
        Assert.True(snapshot.Status == (int)HttpStatusCode.TooManyRequests, $"Expected 429, got {snapshot.Status} ({snapshot.Body}).");
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        var problem = JsonNode.Parse(snapshot.Body)!.AsObject();
        Assert.Equal(429, problem["status"]!.GetValue<int>());
        Assert.Equal("Too many requests", problem["title"]!.GetValue<string>());
        Assert.Contains("Try again shortly", problem["detail"]!.GetValue<string>());

        Assert.True(response.Headers.RetryAfter is not null, "Expected a Retry-After header on the 429.");
        Assert.Equal(TimeSpan.FromSeconds(expectedWindowSeconds), response.Headers.RetryAfter!.Delta);
    }

    private sealed record ResponseSnapshot(
        int Status,
        string? ContentType,
        IReadOnlyDictionary<string, string> Headers,
        string Body,
        string NormalizedBody);

    private static async Task<ResponseSnapshot> CaptureAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        var headers = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in response.Headers.Concat(response.Content.Headers))
        {
            headers[header.Key] = string.Join(" | ", header.Value);
        }
        return new ResponseSnapshot(
            (int)response.StatusCode,
            response.Content.Headers.ContentType?.ToString(),
            headers,
            body,
            NormalizeBody(body));
    }

    // traceId is the only per-request value a ProblemDetails body carries (it is the request's own trace
    // identifier); every other field, correlationId included (both requests send the same X-Correlation-ID), must match.
    private static string NormalizeBody(string body)
    {
        if (string.IsNullOrWhiteSpace(body) || !body.TrimStart().StartsWith('{')) return body;
        if (JsonNode.Parse(body) is not JsonObject node) return body;
        return node.Remove("traceId") ? node.ToJsonString() : body;
    }

    private static void AssertSameObservableResponse(string comparison, ResponseSnapshot expected, ResponseSnapshot actual)
    {
        Assert.True(expected.Status == actual.Status, $"{comparison}: status {expected.Status} vs {actual.Status}.");
        Assert.True(expected.ContentType == actual.ContentType,
            $"{comparison}: Content-Type '{expected.ContentType}' vs '{actual.ContentType}'.");
        Assert.True(expected.Headers.Keys.SequenceEqual(actual.Headers.Keys),
            $"{comparison}: header names differ: [{string.Join(", ", expected.Headers.Keys)}] vs [{string.Join(", ", actual.Headers.Keys)}].");
        foreach (var (name, value) in expected.Headers)
        {
            Assert.True(value == actual.Headers[name], $"{comparison}: header {name} '{value}' vs '{actual.Headers[name]}'.");
        }
        Assert.True(expected.NormalizedBody == actual.NormalizedBody,
            $"{comparison}: body '{expected.NormalizedBody}' vs '{actual.NormalizedBody}'.");
    }
}

internal enum RelationshipState
{
    None,
    Accepted,
    PendingFromRequester,
    PendingFromTarget,
    Rejected
}

// Scripted stand-in for the debt-service friendship store, faithful to SocialConnectionService.CreateRequestAsync
// (finance-control-debt-service main): the pair key is unordered, so a live request in either direction and an
// accepted friendship both conflict with 409; the detail says "already friends" for an accepted friendship and
// "a request already exists" for either pending direction; a rejected request is removed and re-created; no
// relationship creates a new pending request from the requester to the target.
internal sealed class ScriptedSocialDebtClient : DebtServiceClientStub
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, RelationshipState> _states = [];
    private readonly List<Guid> _createCalls = [];

    public Guid[] CreateCalls
    {
        get
        {
            lock (_gate)
            {
                return _createCalls.ToArray();
            }
        }
    }

    public void SetState(Guid targetUserId, RelationshipState state)
    {
        lock (_gate)
        {
            _states[targetUserId] = state;
        }
    }

    public override Task<FriendshipResponse> CreateFriendRequestAsync(
        CreateFriendRequest request,
        CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _createCalls.Add(request.TargetUserId);
            _states.TryGetValue(request.TargetUserId, out var state);
            if (state == RelationshipState.Accepted)
            {
                throw Conflict("These users are already friends.");
            }
            if (state is RelationshipState.PendingFromRequester or RelationshipState.PendingFromTarget)
            {
                throw Conflict("A friendship request already exists between these users.");
            }

            _states[request.TargetUserId] = RelationshipState.PendingFromRequester;
            var now = DateTimeOffset.UtcNow;
            return Task.FromResult(new FriendshipResponse(
                Guid.NewGuid(),
                BffDatabaseInitializer.DemoUserId,
                request.RequesterDisplayName,
                request.RequesterEmail,
                request.TargetUserId,
                request.TargetDisplayName,
                request.TargetEmail,
                "Pending",
                now,
                now));
        }
    }

    private static DebtServiceException Conflict(string detail) =>
        new(DebtServiceFailure.Rejected,
            "Debt Service returned HTTP 409.",
            upstreamStatusCode: (int)HttpStatusCode.Conflict,
            upstreamProblem: new UpstreamProblemDetails("Operation conflict", detail, new Dictionary<string, JsonElement>()));
}
