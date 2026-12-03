using Guanfu.Application.Contracts;

namespace Guanfu.Application.Services;

/// <summary>同一轮按编号合并，台账给出处置状态，原报告补充分类和证据。</summary>
internal sealed record ReviewReportFinding(
    string Key, string Title, string Severity, string SeverityLabel, string Status, string StatusLabel,
    bool Terminal, int SeverityOrder, string? Location, string? Description, ReviewFinding? OriginalEvidence,
    IReadOnlyList<ReportFindingDecision> Decisions, int? SourceRound = null)
{
    internal static IReadOnlyList<ReviewReportFinding> Collect(ReviewRoundDto? round)
    {
        var byKey = new Dictionary<string, ReviewReportFinding>(StringComparer.OrdinalIgnoreCase);
        foreach (var evidence in round?.ReportEvidence?.Evidence.Findings ?? [])
        {
            var key = evidence.Key.Trim();
            var (severityLabel, severityOrder) = evidence.Severity switch
            {
                "blocker" => ("阻塞", 0),
                "high" => ("高", 1),
                "medium" => ("中", 2),
                _ => ("低", 3)
            };
            var statusLabel = evidence.Status switch
            {
                "open" => "待修复",
                "fixed" => "已修复待复验",
                "verified" => "已复验",
                _ => evidence.Status
            };
            byKey[key] = new ReviewReportFinding(key, evidence.Title, evidence.Severity, severityLabel,
                evidence.Status, statusLabel, evidence.Status == "verified", severityOrder, evidence.Location,
                null, evidence, []);
        }

        if (round?.FindingLedger is { } ledger)
        {
            var severityOptions = ledger.Taxonomy.Severities.Select((option, index) => (option, index))
                .ToDictionary(pair => pair.option.Key);
            var statusOptions = ledger.Taxonomy.Statuses.ToDictionary(option => option.Key);
            foreach (var item in ledger.Items)
            {
                var finding = item.Finding;
                var key = finding.Key.Trim();
                var original = byKey.GetValueOrDefault(key)?.OriginalEvidence;
                var (severity, order) = severityOptions[finding.Severity];
                var status = statusOptions[item.Status];
                var location = finding.Line is int line ? $"{finding.File}:{line}" : finding.File;
                byKey[key] = new ReviewReportFinding(key, finding.Title, severity.Key, severity.Label,
                    status.Key, status.Label, status.Terminal, order, location ?? original?.Location,
                    finding.Description, original,
                    item.Decisions.Select(d => new ReportFindingDecision(
                        d.Status, statusOptions[d.Status].Label, d.DecidedBy, d.Reason, d.DecidedAt, d.CommitHash))
                        .ToList(), item.SourceRound);
            }
        }

        return byKey.Values.OrderBy(f => f.SeverityOrder).ThenBy(f => f.Key, StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static string Summary(IReadOnlyList<ReviewReportFinding> findings) =>
        $"{findings.Count} 个问题 · {findings.Count(f => !f.Terminal)} 个待处理";

    internal string? CategoryLabel => OriginalEvidence is { } evidence
        ? ReviewEvidenceRules.Categories.GetValueOrDefault(evidence.Category, evidence.Category)
        : null;
}

internal sealed record ReportFindingDecision(
    string Status, string StatusLabel, string DecidedBy, string Reason, DateTimeOffset DecidedAt, string? CommitHash)
{
    internal string ToDisplayText() =>
        $"{DecidedAt.ToUniversalTime():yyyy-MM-dd HH:mm:ss} UTC · {DecidedBy} · {StatusLabel}"
        + (CommitHash is null ? "" : $" · 提交 {CommitHash}") + $" · {Reason}";
}
