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
        var now = timeProvider.GetUtcNow();
        var approval = hostEnvironment.IsProduction() ? QaProductionGate.Read(options, now) : null;
        var operation = approval?.OperationId ?? Guid.NewGuid();
        var operationId = operation.ToString("N");
        if (hostEnvironment.IsProduction())
        {
            if (approval is null || !dbContext.Database.IsRelational() ||
                !QaProductionGate.Mark(options, operation, "spent"))
            {
                Audit(operationId, "host-local", "issuance-refused");
                throw new InvalidOperationException("QA issuance refused: authorization absent, closed, or spent.");
            }
        }
        else EnsureProvisioningIsAllowed(options);
        Audit(operationId, "host-local", "issuance-started");
        var publicBaseUrl = new Uri(options.PublicBaseUrl.Trim().TrimEnd('/'));

        var targetEmail = options.NormalizedTargetEmail;
        var user = new ApplicationUser
        {
            Id = operation,
            UserName = targetEmail,
            Email = targetEmail,
            DisplayName = options.DisplayName.Trim(),
            EmailConfirmed = false
        };
        var generatedPassword = QaPasswordGenerator.Create();
        var token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var expires = approval?.ExpiresAt ?? now.AddMinutes(QaProvisioningOptions.InvitationLifetimeMinutes);
        var verifier = new QaInvitationVerifier(operationId, HashToken(token), expires);

        try
        {
            if ((approval is not null && QaProductionGate.Read(options, timeProvider.GetUtcNow()) != approval) ||
                await userManager.FindByEmailAsync(targetEmail) is not null)
                throw new InvalidOperationException();
            await using var transaction = dbContext.Database.IsRelational()
                ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
                : null;
            var createResult = await userManager.CreateAsync(user, generatedPassword);
            if (!createResult.Succeeded)
                throw new InvalidOperationException();

            var stored = await userManager.SetAuthenticationTokenAsync(
                user, InvitationProvider, InvitationName, JsonSerializer.Serialize(verifier));
            if (!stored.Succeeded)
                throw new InvalidOperationException("Could not persist the QA invitation verifier.");
            if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        }
        catch (Exception)
        {
            Audit(operationId, "host-local", "issuance-failed-before-submission");
            throw new InvalidOperationException("QA provisioning stopped before invitation submission; reconcile the operation.");
        }

        // Persist before submission: a transport timeout cannot prove that the message was not accepted.
        var link = $"{publicBaseUrl.GetLeftPart(UriPartial.Authority)}/api/v1/auth/qa-access" +
            $"?ngsw-bypass=true#userId={user.Id:D}&token={token}";
        try
        {
            if (approval is not null && QaProductionGate.Read(options, timeProvider.GetUtcNow()) != approval)
                throw new InvalidOperationException();
            const string subject = "Acesso de teste QA do Finance Control";
            var html = AuthEmailTemplates.QaInvitation(user.DisplayName, link,
                Math.Max(1, (int)Math.Ceiling((expires - timeProvider.GetUtcNow()).TotalMinutes)));
            if (approval is not null)
            {
                if (emailSender is not IQaInvitationSender sender) throw new InvalidOperationException();
                await sender.SendInvitationAsync(operation, options.AuthorizationDirectory, targetEmail, user.DisplayName, subject, html, cancellationToken);
            }
            else await emailSender.SendAsync(targetEmail, user.DisplayName, subject, html, cancellationToken);
            if (approval is not null && (QaProductionGate.Read(options, timeProvider.GetUtcNow()) != approval ||
                !QaProductionGate.Mark(options, operation, "ready", approval)))
                throw new InvalidOperationException();
        }
        catch (QaSubmissionRejectedException)
        {
            Audit(operationId, "host-local", "submission-rejected");
            throw new InvalidOperationException("QA invitation was rejected by the transport; do not resend.");
        }
        catch (Exception)
        {
            if (approval is not null) QaProductionGate.Mark(options, operation, "revoked");
            Audit(operationId, "host-local", "submission-uncertain-or-closed");
            throw new InvalidOperationException(
                "QA invitation submission is uncertain or closed. Reconcile the operation; do not resend.");
        }
        Audit(operationId, "host-local", "submitted");
        return new QaProvisioningReceipt(operationId, now);
    }

    public async Task<ApplicationUser?> ConsumeAsync(Guid userId, string? token)
    {
        if (!CanClaim(userId)) return null;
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
        return user;
    }

    internal static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token)));

    internal bool CanClaim(Guid userId)
    {
        var options = optionsAccessor.Value;
        if (hostEnvironment.IsEnvironment("QA") && options.Enabled) return true;
        var approval = hostEnvironment.IsProduction() ? QaProductionGate.Read(options, timeProvider.GetUtcNow()) : null;
        return approval is not null && approval.OperationId == userId && dbContext.Database.IsRelational() &&
            QaProductionGate.IsReady(options, approval);
    }

    internal async Task<bool> CanLandAsync(CancellationToken cancellationToken)
    {
        var options = optionsAccessor.Value;
        if (hostEnvironment.IsEnvironment("QA") && options.Enabled) return true;
        var approval = hostEnvironment.IsProduction() ? QaProductionGate.Read(options, timeProvider.GetUtcNow()) : null;
        if (approval is null || !dbContext.Database.IsRelational()) return false;
        if (QaProductionGate.IsUnspent(options, approval.OperationId)) return true;
        if (!QaProductionGate.IsReady(options, approval)) return false;
        return await dbContext.Users.AnyAsync(user => user.Id == approval.OperationId && !user.EmailConfirmed,
            cancellationToken);
    }

    internal void Audit(string operationId, string actor, string outcome) => logger.LogInformation(
        "QA invitation operation {OperationId}; actor {Actor}; outcome {Outcome}; UTC {Timestamp}.",
        operationId, actor, outcome, timeProvider.GetUtcNow());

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
    DateTimeOffset CreatedAt);

internal sealed record QaInvitationVerifier(string OperationId, string TokenHash, DateTimeOffset ExpiresAt);
