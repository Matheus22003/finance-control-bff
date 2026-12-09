namespace FinanceControl.Bff.Persistence;

public enum ConfirmationEmailOutboxStatus
{
    Pending,
    Processing,
    Delivered,
    Skipped,
    Failed
}

public sealed class ConfirmationEmailOutboxMessage
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid UserId { get; set; }

    public ConfirmationEmailOutboxStatus Status { get; set; } = ConfirmationEmailOutboxStatus.Pending;

    public int AttemptCount { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset NextAttemptAt { get; set; }

    public DateTimeOffset? LeaseExpiresAt { get; set; }

    public Guid LeaseToken { get; set; } = Guid.NewGuid();

    public bool IsActive { get; set; } = true;

    public DateTimeOffset? DeliveredAt { get; set; }

    public string? LastErrorType { get; set; }
}
