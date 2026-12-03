namespace Guanfu.Application.Contracts;

public sealed record ReviewFindingInput(
    string Key, string Severity, string Title, string Description,
    string? File = null, int? Line = null, string? Status = null);

public sealed record ReviewFindingDecision(
    string Status, string DecidedBy, string Reason, DateTimeOffset DecidedAt, string? CommitHash);

public sealed record ReviewLedgerFinding(
    ReviewFindingInput Finding, string Status, IReadOnlyList<ReviewFindingDecision> Decisions, int? SourceRound = null);

public sealed record ReviewFindingLedger(
    ReviewFindingTaxonomy Taxonomy, IReadOnlyList<ReviewLedgerFinding> Items)
{
    public bool IsTerminal(string status) => Taxonomy.Statuses.Any(s => s.Key == status && s.Terminal);
}

public sealed record PendingReviewFindings(
    Guid TaskId, string TaskKey, string TaskTitle, int Round, ReviewFindingLedger Ledger);
