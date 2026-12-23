namespace FinanceControl.Bff.Clients.Finance;

/// <summary>Header names of the offline sync contract shared by the public endpoints and the Finance Service.</summary>
public static class LedgerHeaders
{
    public const string IdempotencyKey = "Idempotency-Key";
    public const string ExpectedUpdatedAt = "X-Expected-Updated-At";
    public const string IdempotentReplayed = "Idempotent-Replayed";
    public const string IdempotencyKeyReused = "IDEMPOTENCY_KEY_REUSED";
    public const string IdempotencyInProgress = "IDEMPOTENCY_IN_PROGRESS";
    public const string StaleVersion = "STALE_VERSION";
}

/// <summary>A created ledger entry and whether the Finance Service returned an earlier creation for the same key.</summary>
public sealed record LedgerCreateResult<T>(T Value, bool Replayed);
