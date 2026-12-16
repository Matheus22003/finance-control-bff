using System.Diagnostics;
using FinanceControl.Bff.Auth;
using FinanceControl.Bff.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace FinanceControl.Bff.Email;

public sealed class ConfirmationEmailOutboxProcessor(
    BffDbContext dbContext,
    UserManager<ApplicationUser> userManager,
    IApplicationEmailSender emailSender,
    EmailDispatchController dispatchController,
    EmailLinkFactory linkFactory,
    TimeProvider timeProvider,
    ILogger<ConfirmationEmailOutboxProcessor> logger)
{
    private const int MaximumAttempts = 8;
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(5);

    public async Task<bool> ProcessNextAsync(
        CancellationToken cancellationToken,
        Guid? onlyUserId = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var operation = dispatchController.TryBegin("outbox");
        if (operation is null) return false;
        var now = timeProvider.GetUtcNow();
        var message = await TryClaimNextAsync(now, cancellationToken, onlyUserId);
        if (message is null)
        {
            operation.Complete();
            return false;
        }
        operation.SetOutboxReference(message.Id);
        var processingStartedAt = timeProvider.GetTimestamp();
        var accepted = false;

        try
        {
            var user = await userManager.FindByIdAsync(message.UserId.ToString());
            if (user is null || user.EmailConfirmed)
            {
                message.Status = ConfirmationEmailOutboxStatus.Skipped;
                message.IsActive = false;
                message.LeaseExpiresAt = null;
                await dbContext.SaveChangesAsync(cancellationToken);
                operation.Complete();
                return true;
            }

            var rawToken = await userManager.GenerateEmailConfirmationTokenAsync(user);
            var token = EmailTokenCodec.Encode(rawToken);
            var link = linkFactory.CreateConfirmationLink(user.Id, token);
            await emailSender.SendAsync(
                user.Email!,
                user.DisplayName,
                "Confirme seu e-mail | Finance Control",
                AuthEmailTemplates.Confirmation(user.DisplayName, link),
                cancellationToken);
            accepted = true;

            message.Status = ConfirmationEmailOutboxStatus.Delivered;
            message.IsActive = false;
            message.DeliveredAt = timeProvider.GetUtcNow();
            message.LeaseExpiresAt = null;
            message.LastErrorType = null;
            await dbContext.SaveChangesAsync(cancellationToken);
            ConfirmationEmailOutboxTelemetry.Delivered(
                timeProvider.GetElapsedTime(processingStartedAt));
            logger.LogInformation(
                "Delivered account confirmation email message {OutboxMessageId} after {AttemptCount} attempt(s).",
                message.Id,
                message.AttemptCount);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (EmailDeliveryUncertainException)
        {
            // Keep Processing + the durable journal. Lease expiry does not
            // authorize another claim while this uncertainty is unresolved.
            throw;
        }
        catch (Exception exception) when (accepted)
        {
            // Provider accepted, but the database may not have recorded it.
            // Never turn that into an automatic delivery retry.
            throw new EmailDeliveryUncertainException(exception);
        }
        catch (DbUpdateConcurrencyException)
        {
            logger.LogWarning(
                "Account confirmation email message {OutboxMessageId} lost its lease before completion.",
                message.Id);
            throw;
        }
        catch (Exception exception)
        {
            await RecordFailureAsync(
                message,
                exception,
                timeProvider.GetUtcNow(),
                timeProvider.GetElapsedTime(processingStartedAt));
        }

        operation.Complete();
        return true;
    }

    private async Task<ConfirmationEmailOutboxMessage?> TryClaimNextAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken,
        Guid? onlyUserId)
    {
        var message = await dbContext.ConfirmationEmailOutbox
            .Where(candidate =>
                candidate.IsActive &&
                (!onlyUserId.HasValue || candidate.UserId == onlyUserId.Value) &&
                ((candidate.Status == ConfirmationEmailOutboxStatus.Pending &&
                  candidate.NextAttemptAt <= now) ||
                 (candidate.Status == ConfirmationEmailOutboxStatus.Processing &&
                  candidate.LeaseExpiresAt <= now)))
            .OrderBy(candidate => candidate.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (message is null) return null;

        message.Status = ConfirmationEmailOutboxStatus.Processing;
        message.AttemptCount++;
        message.LeaseExpiresAt = now.Add(LeaseDuration);
        message.LeaseToken = Guid.NewGuid();

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return message;
        }
        catch (DbUpdateConcurrencyException)
        {
            dbContext.ChangeTracker.Clear();
            return null;
        }
    }

    private async Task RecordFailureAsync(
        ConfirmationEmailOutboxMessage message,
        Exception exception,
        DateTimeOffset now,
        TimeSpan processingDuration)
    {
        var deliveryException = exception as EmailDeliveryException;
        var failureCode = deliveryException?.FailureCode ?? exception.GetType().Name;
        var retry = (deliveryException?.IsTransient ?? true) &&
                    message.AttemptCount < MaximumAttempts;
        message.Status = retry
            ? ConfirmationEmailOutboxStatus.Pending
            : ConfirmationEmailOutboxStatus.Failed;
        message.IsActive = retry;
        message.LeaseExpiresAt = null;
        message.LastErrorType = failureCode;
        if (retry)
        {
            message.NextAttemptAt = now.Add(GetRetryDelay(
                message.AttemptCount,
                deliveryException?.RetryDelay));
        }

        await dbContext.SaveChangesAsync(CancellationToken.None);

        if (retry)
        {
            ConfirmationEmailOutboxTelemetry.Retried(failureCode, processingDuration);
            logger.LogWarning(
                "Account confirmation email delivery failed for outbox message {OutboxMessageId} on attempt {AttemptCount} ({FailureCode}). Retry scheduled at {NextAttemptAt}.",
                message.Id,
                message.AttemptCount,
                failureCode,
                message.NextAttemptAt);
        }
        else
        {
            ConfirmationEmailOutboxTelemetry.Failed(failureCode, processingDuration);
            logger.LogError(
                "Account confirmation email delivery stopped for outbox message {OutboxMessageId} after {AttemptCount} attempt(s) ({FailureCode}).",
                message.Id,
                message.AttemptCount,
                failureCode);
        }
    }

    private static TimeSpan GetRetryDelay(int attemptCount, TimeSpan? providerDelay)
    {
        var baseMinutes = Math.Min(60, 1 << Math.Min(attemptCount - 1, 6));
        var jitterMultiplier = 0.5 + Random.Shared.NextDouble();
        var backoff = TimeSpan.FromMinutes(baseMinutes * jitterMultiplier);
        return providerDelay is { } requestedDelay && requestedDelay > backoff
            ? requestedDelay
            : backoff;
    }
}
