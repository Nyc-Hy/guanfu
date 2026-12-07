using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Guanfu.Application.Contracts;
using Guanfu.Domain;

namespace Guanfu.Application.Services;

/// <summary>
/// 导出。账本和评审结论都得能拿出来看 ——
/// 只在界面里能看的东西，出问题时没法给别人看。
/// </summary>
public interface IExportService
{
    /// <summary>
    /// 导出任务的事件流水。格式：markdown / csv / json。
    /// </summary>
    Task<string> ExportTaskEventsAsync(
        Guid taskId,
        string format = "markdown",
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 导出评审报告（某一轮）。格式：markdown / json / html。
    /// </summary>
    Task<string> ExportReviewReportAsync(
        Guid taskId,
        int? round = null,
        string format = "markdown",
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 导出审计账。格式：markdown / csv / json。
    ///
    /// 企业客户要的是「一份能交出去的账」—— 里面还得写明**这条链验过没有**：
    /// 没验过的账只是一堆日志。
    /// </summary>
    Task<string> ExportAuditAsync(
        string? toolName = null,
        Guid? taskId = null,
        Guid? projectId = null,
        int limit = 1000,
        string format = "markdown",
        CancellationToken cancellationToken = default);
}

public sealed class ExportService(
    IAppDbContext db,
    IReviewService reviews,
    IToolAuditService audit) : IExportService
{
    public async Task<string> ExportTaskEventsAsync(
        Guid taskId,
        string format = "markdown",
        CancellationToken cancellationToken = default)
    {
        var task = await db.Tasks.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == taskId, cancellationToken)
            ?? throw new NotFoundException("任务", taskId);

        var events = await db.StatusEvents
            .AsNoTracking()
            .Where(e => e.TaskId == taskId)
            .OrderBy(e => e.CreatedAt)
            .ThenBy(e => e.Id)
            .ToListAsync(cancellationToken);

        return format.ToLowerInvariant() switch
        {
            "json" => GuanfuJson.Serialize(events.Select(ToEventDto)),
            "csv" => ToCsv(events),
            _ => ToMarkdown(task, events)
        };
    }

    public async Task<string> ExportAuditAsync(
        string? toolName = null,
        Guid? taskId = null,
        Guid? projectId = null,
        int limit = 1000,
        string format = "markdown",
        CancellationToken cancellationToken = default)
    {
        var rows = await audit.ListAsync(toolName, taskId, projectId, limit, cancellationToken);

        if (rows.Count == 0)
        {
            throw new GuanfuException("这个范围里没有审计记录。");
        }

        // 账导出时必须带上**验链结论** —— 没验过的账只是一堆日志。
        var chain = await audit.VerifyChainAsync(cancellationToken);

        return format.ToLowerInvariant() switch
        {
            "json" => GuanfuJson.Serialize(new
            {
                exportedAt = DateTimeOffset.UtcNow,
                filters = new { toolName, taskId, projectId },
                chainIntact = chain.Intact,
                chainTotal = chain.Total,
                chainChained = chain.Chained,
                chainReason = chain.Reason,
                records = rows
            }),
            "csv" => ToAuditCsv(rows),
            _ => ToAuditMarkdown(rows, chain)
        };
    }

    private static string ToAuditCsv(IReadOnlyList<ToolAuditDto> rows)
    {
        var sb = new StringBuilder();

        sb.AppendLine("时间,工具,调用方,谁的人,项目,任务,结果,耗时毫秒,审批号,摘要,授权号");

        foreach (var row in rows)
        {
            sb.AppendLine(string.Join(',',
                Csv(row.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")),
                Csv(row.ToolName),
                Csv(row.CallerId ?? string.Empty),
                Csv(row.MemberName ?? string.Empty),
                Csv(row.ProjectId?.ToString() ?? string.Empty),
                Csv(row.TaskKey ?? row.TaskId?.ToString() ?? string.Empty),
                Csv(row.Outcome),
                Csv(row.DurationMs.ToString()),
                Csv(row.ApprovalId?.ToString() ?? string.Empty),
                Csv(row.ResultSummary ?? string.Empty),
                // 按会话级授权执行的写：放行它的是授权，不是逐条审批
                Csv(row.SessionWriteGrantId?.ToString() ?? string.Empty)));
        }

        return sb.ToString();
    }

    /// <summary>摘要压成一行（表格里换行会破版）。</summary>
    private static string OneLine(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "—";
        }

        var flat = value.Replace("\r", " ").Replace("\n", " ");

        return flat.Length <= 120 ? flat : flat[..120] + "…";
    }

    private static string ToAuditMarkdown(IReadOnlyList<ToolAuditDto> rows, AuditChainReport chain)
    {
        var sb = new StringBuilder();

        sb.AppendLine("# 工具调用审计");
        sb.AppendLine();
        sb.AppendLine($"- 导出时间：{DateTimeOffset.UtcNow.ToLocalTime():yyyy-MM-dd HH:mm}");
        sb.AppendLine($"- 条数：{rows.Count}");
        sb.AppendLine($"- 哈希链：{(chain.Intact ? "完整" : "**已断裂**")}"
            + $"（{chain.Chained}/{chain.Total} 条在链上）");
        if (!chain.Intact && chain.Reason is not null)
        {
            sb.AppendLine($"- 断点：{chain.Reason}");
        }
        sb.AppendLine();
        sb.AppendLine("| 时间 | 工具 | 调用方 | 谁的人 | 项目 / 任务 | 结果 | 摘要 | 耗时 | 审批 / 授权 |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|---|");

        foreach (var row in rows)
        {
            // 逐条审批放行的写记审批号；按会话级授权执行的写记授权号
            var authority = row.SessionWriteGrantId is { } grant
                ? "授权 " + grant.ToString()[..8]
                : row.ApprovalId is null ? "—" : row.ApprovalId.Value.ToString()[..8];

            sb.AppendLine($"| {row.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss} "
                + $"| {row.ToolName} "
                + $"| {row.CallerId ?? "—"} "
                + $"| {row.MemberName ?? "—"} "
                + $"| {row.TaskKey ?? row.ProjectId?.ToString() ?? "—"} "
                + $"| {row.Outcome} "
                + $"| {OneLine(row.ResultSummary)} "
                + $"| {row.DurationMs} ms "
                + $"| {authority} |");
        }

        sb.AppendLine();
        sb.AppendLine("> 本账只追加不修改。哈希链能验出「有人直接改了库文件」—— "
            + "但链头归档不在观复手里时，那份对照物得由部署方保管。");

        return sb.ToString();
    }

    public async Task<string> ExportReviewReportAsync(
        Guid taskId,
        int? round = null,
        string format = "markdown",
        CancellationToken cancellationToken = default)
    {
        var rounds = await reviews.ListAsync(taskId, cancellationToken);

        if (rounds.Count == 0)
        {
            throw new GuanfuException("这个任务还没有评审记录。");
        }

        var target = round is null
            ? rounds.OrderByDescending(r => r.Round).First()
            : rounds.FirstOrDefault(r => r.Round == round.Value)
              ?? throw new NotFoundException("评审轮次", round.Value);

        if (format.Equals("html", StringComparison.OrdinalIgnoreCase))
        {
            var task = await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == taskId, cancellationToken);
            var test = await db.TestRuns.AsNoTracking().Where(t => t.TaskId == taskId)
                .Where(t => target.FinishedAt == null || t.ReportedAt <= target.FinishedAt)
                .OrderByDescending(t => t.ReportedAt).ThenByDescending(t => t.Id)
                .FirstOrDefaultAsync(cancellationToken);
            var specItems = await reviews.GetSpecItemsAsync(taskId, target.Round, cancellationToken);
            var previous = rounds.Where(r => r.Round < target.Round).MaxBy(r => r.Round);
            return ReviewReportHtml.Task($"{task.Key} {task.Title}".Trim(), target, test, specItems, previous);
        }

        return format.ToLowerInvariant() switch
        {
            "json" => ToReviewJson(target),
            _ => ToReviewMarkdown(target)
        };
    }

    private static StatusEventDto ToEventDto(StatusEvent e) => new(
        e.Id,
        e.FromStatus,
        e.ToStatus,
        e.Source.ToString(),
        e.Actor,
        e.Note,
        e.CreatedAt,
        e.EventType,
        e.Payload);

    private static string ToMarkdown(TaskItem task, IReadOnlyList<StatusEvent> events)
    {
        var sb = new StringBuilder();

        sb.AppendLine($"# {task.Key ?? task.Id.ToString()} {task.Title}");
        sb.AppendLine();
        sb.AppendLine($"- 状态: {task.Status}");
        sb.AppendLine($"- 类型: {task.Type}");
        if (!string.IsNullOrWhiteSpace(task.Assignee))
        {
            sb.AppendLine($"- 负责人: {task.Assignee}");
        }

        sb.AppendLine($"- 事件数: {events.Count}");
        sb.AppendLine();
        sb.AppendLine("## 事件流水");
        sb.AppendLine();
        sb.AppendLine("| 时间 | 来源 | 事件 | 从 | 到 | 说明 |");
        sb.AppendLine("| --- | --- | --- | --- | --- | --- |");

        foreach (var e in events)
        {
            sb.AppendLine(
                $"| {e.CreatedAt:yyyy-MM-dd HH:mm:ss} | {e.Source} | {e.EventType ?? "-"} " +
                $"| {(e.FromStatus?.ToString() ?? "-")} | {(e.ToStatus?.ToString() ?? "-")} " +
                $"| {EscapeCell(e.Note)} |");
        }

        return sb.ToString();
    }

    private static string ToCsv(IReadOnlyList<StatusEvent> events)
    {
        var sb = new StringBuilder();

        sb.AppendLine("id,createdAt,source,actor,eventType,from,to,note");

        foreach (var e in events)
        {
            sb.AppendLine(string.Join(",",
                e.Id,
                e.CreatedAt.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                Csv(e.Source.ToString()),
                Csv(e.Actor),
                Csv(e.EventType),
                Csv(e.FromStatus?.ToString()),
                Csv(e.ToStatus?.ToString()),
                Csv(e.Note)));
        }

        return sb.ToString();
    }

    private static string ToReviewJson(ReviewRoundDto round)
    {
        var document = JsonSerializer.SerializeToNode(round, GuanfuJson.Options)!.AsObject();
        document["reportFindings"] = JsonSerializer.SerializeToNode(ReviewReportFinding.Collect(round), GuanfuJson.Options);
        return GuanfuJson.Serialize(document);
    }

    private static string ToReviewMarkdown(ReviewRoundDto round)
    {
        var sb = new StringBuilder();

        sb.AppendLine($"# 评审报告 · 第 {round.Round} 轮");
        sb.AppendLine();
        sb.AppendLine($"- 结论: {round.Verdict}");
        if (!string.IsNullOrWhiteSpace(round.Reviewer))
        {
            sb.AppendLine($"- 评审人: {round.Reviewer}");
        }

        sb.AppendLine($"- 开始: {round.StartedAt:yyyy-MM-dd HH:mm:ss}");
        if (round.FinishedAt is not null)
        {
            sb.AppendLine($"- 结束: {round.FinishedAt:yyyy-MM-dd HH:mm:ss}");
        }

        sb.AppendLine();

        if (!string.IsNullOrWhiteSpace(round.Summary))
        {
            sb.AppendLine("## 总体说明");
            sb.AppendLine();
            sb.AppendLine(round.Summary);
            sb.AppendLine();
        }

        var findings = ReviewReportFinding.Collect(round);
        if (findings.Count > 0)
        {
            sb.AppendLine("## 评审发现项");
            sb.AppendLine();
            sb.AppendLine(ReviewReportFinding.Summary(findings));
            sb.AppendLine();
            sb.AppendLine("| 编号 | 分类 | 等级 | 状态 | 问题 | 位置 | 说明 | 报告证据 | 报告复验 | 来源轮次 |");
            sb.AppendLine("|---|---|---|---|---|---|---|---|---|---|");
            foreach (var finding in findings)
            {
                string?[] cells =
                [
                    finding.Key, finding.CategoryLabel, finding.SeverityLabel, finding.StatusLabel, finding.Title,
                    finding.Location, finding.Description, finding.OriginalEvidence?.Evidence, finding.OriginalEvidence?.Verification,
                    finding.SourceRound is int sourceRound ? $"第 {sourceRound} 轮" : "本轮登记"
                ];
                sb.AppendLine($"| {string.Join(" | ", cells.Select(EscapeFindingCell))} |");
            }
            sb.AppendLine();

            foreach (var finding in findings.Where(f => f.Decisions.Count > 0))
            {
                sb.AppendLine($"### 裁决记录 · {EscapeFindingCell(finding.Key)}");
                sb.AppendLine();
                foreach (var decision in finding.Decisions)
                {
                    sb.AppendLine($"- {EscapeFindingCell(decision.ToDisplayText())}");
                }
                sb.AppendLine();
            }
        }

        sb.AppendLine("## 维度结论");
        sb.AppendLine();

        foreach (var item in round.Items)
        {
            sb.AppendLine($"### {item.Order}. {item.DimensionName} ({item.Dimension})");
            sb.AppendLine();
            sb.AppendLine($"- 状态: {item.Status}");
            if (!string.IsNullOrWhiteSpace(item.Findings))
            {
                sb.AppendLine($"- 发现: {item.Findings}");
            }

            if (!string.IsNullOrWhiteSpace(item.Evidence))
            {
                sb.AppendLine($"- 证据: {item.Evidence}");
            }

            if (!string.IsNullOrWhiteSpace(item.Recommendation))
            {
                sb.AppendLine($"- 建议: {item.Recommendation}");
            }

            if (!string.IsNullOrWhiteSpace(item.Reviewer))
            {
                sb.AppendLine($"- 评审人: {item.Reviewer}");
            }

            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static string EscapeFindingCell(string? text) =>
        EscapeCell(text?
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("[", "\\[", StringComparison.Ordinal)
            .Replace("]", "\\]", StringComparison.Ordinal)
            .Replace("`", "\\`", StringComparison.Ordinal)
            .Replace("*", "\\*", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal));

    private static string EscapeCell(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }

        // Markdown 表格里的竖线和换行会破坏表格结构
        return text.Replace("|", "\\|", StringComparison.Ordinal)
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal);
    }

    /// <summary>
    /// CSV 单元格转义 + **公式注入防护**。
    ///
    /// Excel / LibreOffice 会把 =、+、-、@（以及制表符、回车）开头的单元格当公式执行：
    /// 任务备注这种用户可控文本写成 `=HYPERLINK("http://evil","点我")` 甚至 DDE 命令，
    /// 导出的人一打开就中招。加引号只解决分隔符，解决不了这个 ——
    /// 必须在前面补一个单引号，让表格软件按纯文本处理（单引号本身不显示）。
    /// 代价是负数（-5）也会带上单引号变成文本，这是 OWASP 推荐的取舍。
    /// </summary>
    internal static string Csv(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }

        var safe = IsFormulaStart(value) ? "'" + value : value;

        // 含逗号/引号/换行就得加引号；引号本身翻倍
        if (safe.Contains(',') || safe.Contains('"') || safe.Contains('\n') || safe.Contains('\r'))
        {
            return $"\"{safe.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
        }

        return safe;
    }

    /// <summary>首字符是否会触发表格软件的公式解释。</summary>
    private static bool IsFormulaStart(string value) =>
        value[0] is '=' or '+' or '-' or '@' or '\t' or '\r';
}
