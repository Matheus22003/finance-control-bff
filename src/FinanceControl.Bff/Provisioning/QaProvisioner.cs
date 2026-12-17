using FinanceControl.Bff.Auth;
using FinanceControl.Bff.Email;
using FinanceControl.Bff.Persistence;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace FinanceControl.Bff.Provisioning;

public sealed class QaProvisioner(
    BffDbContext dbContext,
    UserManager<ApplicationUser> userManager,
    IApplicationEmailSender emailSender,
    IOptions<QaProvisioningOptions> optionsAccessor,
    IHostEnvironment hostEnvironment,
    TimeProvider timeProvider,
    ILogger<QaProvisioner> logger)
{
    internal const string InvitationProvider = "FinanceControl.QA";
    internal const string InvitationName = "SingleUseAccess";

    public async Task<QaProvisioningReceipt> ProvisionAsync(
        CancellationToken cancellationToken = default)
    {
        var options = optionsAccessor.Value;
        EnsureProvisioningIsAllowed(options);
        var publicBaseUrl = new Uri(options.PublicBaseUrl.Trim().TrimEnd('/'));

        var operationId = Guid.NewGuid().ToString("N");
        var targetEmail = options.NormalizedTargetEmail;
        if (await userManager.FindByEmailAsync(targetEmail) is not null)
        {
            logger.LogWarning(
                "QA account provisioning refused because the target already exists. Actor {Actor}; operation {OperationId}; target {TargetEmail}.",
                "host-local",
                operationId,
                targetEmail);
            throw new InvalidOperationException(
                "QA provisioning refused because the configured target account already exists.");
        }

        var now = timeProvider.GetUtcNow();
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = targetEmail,
            Email = targetEmail,
            DisplayName = options.DisplayName.Trim(),
            EmailConfirmed = false
        };
        var generatedPassword = QaPasswordGenerator.Create();
        var token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var verifier = new QaInvitationVerifier(
            operationId, HashToken(token), now.AddMinutes(QaProvisioningOptions.InvitationLifetimeMinutes));

        await using var transaction = dbContext.Database.IsRelational()
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;

        try
        {
            var createResult = await userManager.CreateAsync(user, generatedPassword);
            if (!createResult.Succeeded)
            {
                var errors = string.Join(
                    "; ",
                    createResult.Errors.Select(error => $"{error.Code}: {error.Description}"));
                throw new InvalidOperationException($"Could not create the QA account: {errors}");
            }

            var stored = await userManager.SetAuthenticationTokenAsync(
                user, InvitationProvider, InvitationName, JsonSerializer.Serialize(verifier));
            if (!stored.Succeeded)
                throw new InvalidOperationException("Could not persist the QA invitation verifier.");
            if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            logger.LogError(
                "QA account provisioning failed. Actor {Actor}; operation {OperationId}; target {TargetEmail}; error type {ErrorType}; failedAt {FailedAt}.",
                "host-local",
                operationId,
                targetEmail,
                exception.GetType().Name,
                timeProvider.GetUtcNow());
            throw new InvalidOperationException("QA provisioning failed before invitation submission; reconcile the operation before retrying.");
        }

        // Persist before submission: a transport timeout cannot prove that the message was not accepted.
        var link = $"{publicBaseUrl.GetLeftPart(UriPartial.Authority)}/api/v1/auth/qa-access" +
            $"?ngsw-bypass=true#userId={user.Id:D}&token={token}";
        try
        {
            await emailSender.SendAsync(targetEmail, user.DisplayName,
                "Acesso de teste QA do Finance Control",
                AuthEmailTemplates.QaInvitation(user.DisplayName, link,
                    QaProvisioningOptions.InvitationLifetimeMinutes), cancellationToken);
        }
        catch (Exception exception)
        {
            logger.LogWarning("QA invitation submission is uncertain. Operation {OperationId}; error type {ErrorType}.",
                operationId, exception.GetType().Name);
            throw new InvalidOperationException(
                "QA invitation submission is uncertain. Preserve the account and reconcile the mailbox before retrying.");
        }
        logger.LogInformation(
            "QA invitation submitted. Actor host-local; operation {OperationId}; target {TargetEmail}; submitted at {SubmittedAt}.",
            operationId, targetEmail, timeProvider.GetUtcNow());
        return new QaProvisioningReceipt(operationId, targetEmail, now);
    }

    public async Task<ApplicationUser?> ConsumeAsync(Guid userId, string? token)
    {
        EnsureProvisioningIsAllowed(optionsAccessor.Value);
        if (userId == Guid.Empty || token is null || token.Length != 43 ||
            token.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_'))
            return null;
        var user = await userManager.FindByIdAsync(userId.ToString());
        if (user is null || user.EmailConfirmed ||
            !string.Equals(user.Email, optionsAccessor.Value.NormalizedTargetEmail, StringComparison.Ordinal))
            return null;
        var storedToken = await dbContext.UserTokens.SingleOrDefaultAsync(candidate =>
            candidate.UserId == user.Id && candidate.LoginProvider == InvitationProvider &&
            candidate.Name == InvitationName);
        var stored = storedToken?.Value;
        if (stored is null) return null;
        var verifier = JsonSerializer.Deserialize<QaInvitationVerifier>(stored);
        if (verifier is null || verifier.ExpiresAt <= timeProvider.GetUtcNow() ||
            !CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(verifier.TokenHash), Encoding.ASCII.GetBytes(HashToken(token))))
            return null;

        user.EmailConfirmed = true;
        if (dbContext.Database.IsRelational())
        {
            var deleted = await dbContext.UserTokens
                .Where(candidate => candidate.UserId == user.Id &&
                    candidate.LoginProvider == InvitationProvider &&
                    candidate.Name == InvitationName && candidate.Value == stored)
                .ExecuteDeleteAsync();
            if (deleted != 1) return null;
            await dbContext.SaveChangesAsync();
        }
        else
        {
            dbContext.UserTokens.Remove(storedToken!);
            await dbContext.SaveChangesAsync();
        }
        logger.LogInformation("QA invitation consumed. Operation {OperationId}; consumed at {ConsumedAt}.",
            verifier.OperationId, timeProvider.GetUtcNow());
        return user;
    }

    internal static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token)));

    private void EnsureProvisioningIsAllowed(QaProvisioningOptions options)
    {
        if (!hostEnvironment.IsEnvironment("QA"))
        {
            throw new InvalidOperationException(
                "QA provisioning is only available when ASPNETCORE_ENVIRONMENT is QA.");
        }

        if (!options.Enabled)
        {
            throw new InvalidOperationException(
                "QA provisioning is disabled. Set QaProvisioning:Enabled to true for the explicit command.");
        }

        if (!options.HasValidTargetEmail)
        {
            throw new InvalidOperationException(
                "QaProvisioning:TargetEmail must satisfy the public email policy.");
        }

        if (string.IsNullOrWhiteSpace(options.DisplayName))
        {
            throw new InvalidOperationException("QaProvisioning:DisplayName must be configured.");
        }

        if (!options.HasValidPublicBaseUrl)
        {
            throw new InvalidOperationException("QaProvisioning:PublicBaseUrl must be an HTTPS URL.");
        }
    }
}

public sealed record QaProvisioningReceipt(
    string OperationId,
    string TargetEmail,
    DateTimeOffset CreatedAt);

internal sealed record QaInvitationVerifier(string OperationId, string TokenHash, DateTimeOffset ExpiresAt);
