using FinanceControl.Bff.Email;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Update;
using Npgsql;

namespace FinanceControl.Bff.Persistence;

public sealed class ConfirmationEmailOutboxQueue(
    BffDbContext dbContext,
    TimeProvider timeProvider,
    ILogger<ConfirmationEmailOutboxQueue> logger)
{
    public async Task EnqueueAsync(Guid userId, CancellationToken cancellationToken)
    {
        var hasActiveConfirmation = await dbContext.ConfirmationEmailOutbox
            .AnyAsync(message => message.UserId == userId && message.IsActive, cancellationToken);
        if (hasActiveConfirmation) return;

        var now = timeProvider.GetUtcNow();
        var message = new ConfirmationEmailOutboxMessage
        {
            UserId = userId,
            CreatedAt = now,
            NextAttemptAt = now
        };

        dbContext.ConfirmationEmailOutbox.Add(message);
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            ConfirmationEmailOutboxTelemetry.Enqueued();
            logger.LogInformation(
                "Queued account confirmation email message {OutboxMessageId}.",
                message.Id);
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            dbContext.Entry(message).State = EntityState.Detached;
            logger.LogInformation(
                "Account confirmation email was already queued for user {UserId}.",
                userId);
        }
    }

    private static bool IsUniqueViolation(DbUpdateException exception) =>
        exception.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation
        };
}
