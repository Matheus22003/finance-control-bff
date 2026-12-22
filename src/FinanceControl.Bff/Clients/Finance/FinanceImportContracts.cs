namespace FinanceControl.Bff.Clients.Finance;

public sealed record ImportEntry(
    string Kind, DateOnly TransactionDate, string Description, long AmountCents, string? Category);

public sealed record ImportMatch(Guid Id, string Source, string Reason, ImportEntry Entry);

public sealed record ImportReviewItem(
    Guid Id, ImportEntry Entry, string ReviewToken, int MatchCount, IReadOnlyList<ImportMatch> Matches);

public sealed record ImportSavedEntry(Guid ItemId, Guid TransactionId, string Kind);

public sealed record ImportReceipt(
    DateTimeOffset ConfirmedAt, IReadOnlyList<ImportSavedEntry> Saved, int SkippedCount);

public sealed record ImportDraft(
    Guid Id, string DocumentKind, string Status, DateTimeOffset? ExpiresAt, int UnparsedRows,
    IReadOnlyList<ImportReviewItem> Items, ImportReceipt? Receipt);

public sealed record ImportEditRequest(string ReviewToken, ImportEntry Entry);

public sealed record ImportChoice(Guid ItemId, string ReviewToken, string Decision);

public sealed record ImportConfirmRequest(IReadOnlyList<ImportChoice> Choices);
