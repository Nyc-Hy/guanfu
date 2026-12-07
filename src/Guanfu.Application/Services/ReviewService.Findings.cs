using Guanfu.Application.Contracts;
using Guanfu.Domain;
using Microsoft.EntityFrameworkCore;

namespace Guanfu.Application.Services;

public sealed partial class ReviewService
{
    private const int MaxFindings = 200;

    public async Task<ReviewRoundDto> ImportFindingsAsync(
        Guid taskId, int round, IReadOnlyList<ReviewFindingInput> findings, string? actor = null,
        CancellationToken cancellationToken = default, bool historical = false)
    {
        await using var transaction = await db.BeginWriteTransactionAsync(cancellationToken);
        var current = await StageFindingsAsync(taskId, round, findings, actor, TaskEventSource.Agent, cancellationToken,
            historical);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ToDto(current);
    }

    // 调用方持有写事务，使插件报告、发现项与执行记录可以一起提交。
    internal async Task<ReviewRound> StageFindingsAsync(
        Guid taskId, int round, IReadOnlyList<ReviewFindingInput> findings, string? actor, TaskEventSource source,
        CancellationToken cancellationToken, bool historical = false)
    {
        if (findings is not { Count: >= 1 and <= MaxFindings } ||
            findings.Any(f => f is null || string.IsNullOrWhiteSpace(f.Key) || f.Key.Length > 100))
        {
            throw new GuanfuException($"每次请提供 1 至 {MaxFindings} 条发现项，每条都要有编号（最多 100 字符）。");
        }

        var current = await GetFindingRoundAsync(taskId, round, cancellationToken, historical);
        var ledger = ReadFindingLedger(current);
        if (ledger is null)
        {
            var settings = await (from task in db.Tasks
                                  join project in db.Projects on task.ProjectId equals project.Id
                                  where task.Id == taskId
                                  select project.ReviewFindingTaxonomyJson).SingleAsync(cancellationToken);
            ledger = new ReviewFindingLedger(ReviewFindingTaxonomy.Read(settings), []);
        }

        var items = ledger.Items.ToList();
        var knownKeys = items.Select(i => i.Finding.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = new List<string>();
        foreach (var input in findings)
        {
            var key = input.Key.Trim();
            if (!knownKeys.Add(key))
            {
                continue;
            }

            var status = input.Status ?? ledger.Taxonomy.InitialStatus;
            if (!ledger.Taxonomy.Severities.Any(o => o.Key == input.Severity) ||
                !ledger.Taxonomy.Statuses.Any(o => o.Key == status && !o.Terminal) ||
                string.IsNullOrWhiteSpace(input.Title) || input.Title.Length > 250 ||
                string.IsNullOrWhiteSpace(input.Description) || input.Description.Length > 4_000 ||
                input.File?.Length > 1_000 || input.Line is <= 0 ||
                (input.Line.HasValue && string.IsNullOrWhiteSpace(input.File)))
            {
                throw new GuanfuException($"发现项「{key}」的等级、初始状态、标题、描述或文件位置无效。请使用本轮配置的等级和非终态。");
            }

            added.Add(key);
            items.Add(new ReviewLedgerFinding(input with { Key = key, Status = status }, status, []));
        }

        if (added.Count == 0)
        {
            return current;
        }
        if (items.Count > MaxFindings)
        {
            throw new GuanfuException($"每轮最多可登记 {MaxFindings} 条发现项。");
        }

        var who = FindingActor(actor, source == TaskEventSource.Human ? "human" : "agent");
        WriteFindingLedger(current, ledger with { Items = items });

        // 历史补登只留痕：不重开已闭轮、不改本轮结论（结项任务的评审历史不能被改写）。
        if (!historical)
        {
            UpdateRoundConclusion(current, who, source);
        }

        AddFindingEvent(current, who, source,
            historical ? TaskEventTypes.ReviewHistoryFindingsImported : TaskEventTypes.ReviewFindingsImported,
            historical ? $"补登 {added.Count} 条历史发现项" : $"登记 {added.Count} 条发现项",
            new { round, keys = added });
        return current;
    }

    public async Task<ReviewRoundDto> DecideFindingAsync(
        Guid taskId, int round, string key, string status, string reason, string? commitHash = null,
        string? actor = null, TaskEventSource source = TaskEventSource.Agent,
        CancellationToken cancellationToken = default, int? expectedDecisionCount = null, bool historical = false)
    {
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(reason) ||
            reason.Length > 2_000 || commitHash?.Length > 200)
        {
            throw new GuanfuException("填写发现项编号和裁决理由（最多 2000 字符），提交哈希最多 200 字符。");
        }

        await using var transaction = await db.BeginWriteTransactionAsync(cancellationToken);
        var current = await GetFindingRoundAsync(taskId, round, cancellationToken, historical);
        var ledger = ReadFindingLedger(current) ?? throw new GuanfuException("本轮还没有导入发现项。");
        var items = ledger.Items.ToList();
        var index = items.FindIndex(i => string.Equals(i.Finding.Key, key.Trim(), StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            throw new GuanfuException($"本轮找不到发现项「{key}」。");
        }

        var option = ledger.Taxonomy.Statuses.FirstOrDefault(o => o.Key == status)
                     ?? throw new GuanfuException("请选择本轮配置中的发现项状态。");
        var item = items[index];
        var who = FindingActor(actor, source == TaskEventSource.Human ? "human" : "agent");
        var decision = new ReviewFindingDecision(status, who, reason.Trim(), clock.UtcNow,
            string.IsNullOrWhiteSpace(commitHash) ? null : commitHash.Trim());
        if (item.Decisions.LastOrDefault() is { } last && last == (decision with { DecidedAt = last.DecidedAt }))
        {
            return ToDto(current);
        }

        if (expectedDecisionCount.HasValue && expectedDecisionCount != item.Decisions.Count)
        {
            throw new GuanfuException("这条发现项已被更新，请重新读取当前裁决后再提交。");
        }

        items[index] = item with { Status = status, Decisions = [.. item.Decisions, decision] };
        WriteFindingLedger(current, ledger with { Items = items });
        AddFindingEvent(current, who, source,
            historical ? TaskEventTypes.ReviewHistoryFindingDecided : TaskEventTypes.ReviewFindingDecided,
            historical
                ? $"补登历史发现项「{item.Finding.Key}」为「{option.Label}」"
                : $"裁决发现项「{item.Finding.Key}」为「{option.Label}」",
            new { round, key = item.Finding.Key, decision });

        // 历史补登只留痕：不重开已闭轮、不改本轮结论。
        if (!historical)
        {
            UpdateRoundConclusion(current, who, source);
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ToDto(current);
    }

    public async Task<IReadOnlyList<PendingReviewFindings>> ListPendingFindingsAsync(
        Guid milestoneId, int offset = 0, int limit = 20, CancellationToken cancellationToken = default)
    {
        var tasks = db.Tasks.VisibleTo(currentMember?.Current).AsNoTracking()
            .Where(t => t.MilestoneId == milestoneId && !t.IsArchived &&
                        t.Status != TaskStatus.Done && t.Status != TaskStatus.Cancelled);
        var rounds = db.ReviewRounds.AsNoTracking();
        var rows = await (from round in rounds
                          join task in tasks on round.TaskId equals task.Id
                          where round.PendingFindingCount > 0 &&
                                !rounds.Any(next => next.TaskId == task.Id && next.Round > round.Round)
                          orderby task.CreatedAt, task.Id
                          select new
                          {
                              task.Id, task.Key, task.Title, round.Round,
                              RoundId = round.Id, Count = round.PendingFindingCount
                          }).ToListAsync(cancellationToken);

        // 表格按发现项分页。一轮可以跨页，只加载当前页涉及的台账正文。
        var ranges = new Dictionary<Guid, (int Offset, int Count)>();
        var skip = Math.Max(0, offset);
        var remaining = Math.Clamp(limit, 1, 101);
        foreach (var row in rows)
        {
            if (skip >= row.Count)
            {
                skip -= row.Count;
                continue;
            }

            var count = Math.Min(remaining, row.Count - skip);
            ranges.Add(row.RoundId, (skip, count));
            remaining -= count;
            skip = 0;
            if (remaining == 0)
            {
                break;
            }
        }

        if (ranges.Count == 0)
        {
            return [];
        }

        var roundIds = ranges.Keys.ToArray();
        var ledgers = await rounds.Where(row => roundIds.Contains(row.Id))
            .Select(row => new { row.Id, row.FindingLedgerJson }).ToDictionaryAsync(row => row.Id, cancellationToken);

        return rows.Where(row => ledgers.ContainsKey(row.RoundId)).Select(row =>
        {
            var stored = ledgers[row.RoundId];
            var ledger = GuanfuJson.Deserialize<ReviewFindingLedger>(stored.FindingLedgerJson!)!;
            var range = ranges[row.RoundId];
            return new PendingReviewFindings(row.Id, row.Key ?? row.Title, row.Title, row.Round,
                ledger with { Items = ledger.Items.Where(i => !ledger.IsTerminal(i.Status)).Skip(range.Offset).Take(range.Count).ToList() });
        }).Where(row => row.Ledger.Items.Count > 0).ToList();
    }

    /// <summary>
    /// 取当前轮（可带发现项操作）。
    ///
    /// <paramref name="historical"/> 为真时放宽两处：
    /// 一是允许任务已经结束（Done / Cancelled）——历史结论要能补登到已结项任务；
    /// 二是没开过轮时给出「先开一轮」的明确说法，而不是含糊的「未找到」。
    /// 轮次校验（必须是当前轮）不变。
    /// </summary>
    private async Task<ReviewRound> GetFindingRoundAsync(Guid taskId, int round, CancellationToken ct, bool historical = false)
    {
        var current = await LoadRoundAsync(taskId, null, ct);
        if (current is null)
        {
            throw historical
                ? new GuanfuException("这个任务还没有评审轮次：请先开一轮（guanfu_start_review）再补登历史发现项。")
                : new NotFoundException("评审轮次", taskId);
        }

        if (current.Round != round)
        {
            throw new GuanfuException("请在当前评审轮次更新发现项。");
        }

        if (historical)
        {
            // 历史通道只给已结项的任务用：进行中的任务走普通导入（会正常更新本轮结论），
            // 否则「跳过结论更新」会把活没干完的发现项藏起来。
            var ended = await db.Tasks.AsNoTracking().AnyAsync(
                t => t.Id == taskId && (t.Status == TaskStatus.Done || t.Status == TaskStatus.Cancelled), ct);
            if (!ended)
            {
                throw new GuanfuException(
                    "historical 只用于已结项的任务：当前任务还在进行，请用普通导入（会正常更新本轮结论）。");
            }

            return current;
        }

        var active = await db.Tasks.AsNoTracking().AnyAsync(
            t => t.Id == taskId && t.Status != TaskStatus.Done && t.Status != TaskStatus.Cancelled, ct);
        if (!active)
        {
            throw new GuanfuException("任务已经结束，请恢复任务后再更新发现项。");
        }

        return current;
    }

    private static ReviewFindingLedger? ReadFindingLedger(ReviewRound round) =>
        round.FindingLedgerJson is { } json ? GuanfuJson.Deserialize<ReviewFindingLedger>(json) : null;

    private static void WriteFindingLedger(ReviewRound round, ReviewFindingLedger ledger)
    {
        var json = GuanfuJson.Serialize(ledger);
        if (json.Length > 2_000_000)
        {
            throw new GuanfuException("本轮发现项内容过大，请把长报告或日志登记为产物并引用。");
        }
        round.FindingLedgerJson = json;
        round.PendingFindingCount = ledger.Items.Count(i => !ledger.IsTerminal(i.Status));
    }

    private string FindingActor(string? actor, string fallback) =>
        currentMember?.Current?.DisplayName ?? (string.IsNullOrWhiteSpace(actor) ? fallback : actor.Trim());

    private void AddFindingEvent(
        ReviewRound round, string? actor, TaskEventSource source, string type, string note, object payload)
    {
        db.StatusEvents.Add(new StatusEvent
        {
            TaskId = round.TaskId, Actor = actor, Source = source, EventType = type,
            Note = note, Payload = GuanfuJson.Serialize(payload), CreatedAt = clock.UtcNow
        });
    }
}
