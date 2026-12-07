using Microsoft.EntityFrameworkCore;
using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;

namespace Guanfu.Tests;

/// <summary>
/// 评审门禁的三处收紧：评审包字段要全、Skipped 要有理由且有上限、轮次要绑 commit。
///
/// 门禁是「不评审完不许结项」的最后一道，任何一处松了都等于没有：
/// 七个维度全标不适用就能结项、评完之后代码改了还能结项，都是真会发生的绕过。
/// </summary>
public class ReviewGateTests
{
    private static async Task<(GuanfuTestHost Host, Guid ProjectId, Guid TaskId)> SetupAsync(string? repoPath = null)
    {
        var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        if (repoPath is not null)
        {
            await host.Projects.UpdateAsync(project.Id, repoPath: repoPath);
        }

        var task = await host.Tasks.CreateAsync(project.Id, "写登录接口");
        return (host, project.Id, task.Id);
    }

    private static async Task MoveToReviewAsync(GuanfuTestHost host, Guid taskId)
    {
        await host.Tasks.ChangeStatusAsync(taskId, TaskStatus.DocsReady);
        await host.Tasks.ChangeStatusAsync(taskId, TaskStatus.Planned);
        await host.Tasks.ChangeStatusAsync(taskId, TaskStatus.InDev);
        await host.Tasks.ChangeStatusAsync(taskId, TaskStatus.Testing);
        await host.Tasks.ChangeStatusAsync(taskId, TaskStatus.Review);
    }

    private static async Task PassAllAsync(GuanfuTestHost host, Guid taskId)
    {
        foreach (var key in ReviewDimensions.Keys)
        {
            await host.Reviews.SubmitAsync(taskId, key, true, "检查过了");
        }
    }

    [Fact]
    public async Task 二十项发现可重导且保留裁决并在末项复核后只结轮一次()
    {
        var (host, projectId, taskId) = await SetupAsync();
        using var scope = host;
        var milestone = await host.Milestones.CreateAsync(projectId, "评审验收");
        await host.Milestones.AssignTaskAsync(taskId, milestone.Id);
        var taxonomy = new ReviewFindingTaxonomy([new("major", "重要")],
            [new("unread", "待看"), new("fixed", "待复核"), new("closed", "已关闭", true)], "unread");
        await host.Projects.UpdateConfigAsync(projectId, reviewFindingTaxonomy: taxonomy);
        await MoveToReviewAsync(host, taskId);
        var round = await host.Reviews.StartAsync(taskId);
        var findings = Enumerable.Range(1, 20)
            .Select(n => new ReviewFindingInput($"F-{n:00}", "major", $"发现 {n}", "来自外部报告", "Sample.cs", n))
            .ToList();

        await host.Reviews.ImportFindingsAsync(taskId, round.Round, findings.Take(12).ToList());
        for (var n = 0; n < 8; n++)
        {
            await host.Reviews.DecideFindingAsync(taskId, round.Round, findings[n].Key, "closed", "已处置");
        }

        // 同轮固定使用首次导入时的配置，项目调整后重导仍能延续原来的裁决口径。
        await host.Projects.UpdateConfigAsync(projectId, reviewFindingTaxonomy: ReviewFindingTaxonomy.Default);
        var imported = await host.Reviews.ImportFindingsAsync(taskId, round.Round, findings);
        var items = imported.FindingLedger!.Items;
        Assert.Equal(20, items.Count);
        Assert.Equal(8, items.Count(i => i.Decisions.Count == 1 && i.Status == "closed"));
        Assert.Equal(12, Assert.Single(await host.Reviews.ListPendingFindingsAsync(milestone.Id)).Ledger.Items.Count);
        var secondPage = Assert.Single(await host.Reviews.ListPendingFindingsAsync(milestone.Id, offset: 10, limit: 10));
        Assert.Equal(new[] { "F-19", "F-20" }, secondPage.Ledger.Items.Select(item => item.Finding.Key));

        await PassAllAsync(host, taskId);
        Assert.Null((await host.Reviews.GetCurrentAsync(taskId))!.FinishedAt);
        await Assert.ThrowsAsync<ReviewGateException>(() => host.Tasks.ChangeStatusAsync(taskId, TaskStatus.Done));
        await Assert.ThrowsAsync<GuanfuException>(() => host.Reviews.StartAsync(taskId));

        for (var n = 8; n < 19; n++)
        {
            await host.Reviews.DecideFindingAsync(taskId, round.Round, findings[n].Key, "closed", "已处置");
        }
        var last = findings[^1].Key;
        await host.Reviews.DecideFindingAsync(taskId, round.Round, last, "fixed", "已修复", "abc123",
            "reviewer", expectedDecisionCount: 0);
        Assert.Null((await host.Reviews.GetCurrentAsync(taskId))!.FinishedAt);
        await Assert.ThrowsAsync<GuanfuException>(() => host.Reviews.DecideFindingAsync(
            taskId, round.Round, last, "closed", "旧版本的请求", expectedDecisionCount: 0));

        var closed = await host.Reviews.DecideFindingAsync(taskId, round.Round, last, "closed", "已复核",
            "abc123", "reviewer", expectedDecisionCount: 1);
        await host.Reviews.DecideFindingAsync(taskId, round.Round, last, "closed", "已复核", "abc123", "reviewer",
            expectedDecisionCount: 1);
        var retried = await host.Reviews.ImportFindingsAsync(taskId, round.Round, findings);

        Assert.NotNull(closed.FinishedAt);
        Assert.Equal(closed.FinishedAt, retried.FinishedAt);
        Assert.Equal("Passed", retried.Verdict);
        Assert.Collection(retried.FindingLedger!.Items[^1].Decisions,
            d => Assert.Equal("fixed", d.Status),
            d =>
            {
                Assert.Equal("reviewer", d.DecidedBy);
                Assert.Equal("abc123", d.CommitHash);
                Assert.Equal("已复核", d.Reason);
            });
        Assert.Equal(1, await host.Db.StatusEvents.CountAsync(e => e.EventType == TaskEventTypes.ReviewRoundClosed));
        Assert.Empty(await host.Reviews.ListPendingFindingsAsync(milestone.Id));
        await host.Tasks.ChangeStatusAsync(taskId, TaskStatus.Done);
    }

    [Fact]
    public async Task 新轮带入全部旧项待复核且旧轮裁决保持原样()
    {
        var (host, _, taskId) = await SetupAsync();
        using var scope = host;
        await MoveToReviewAsync(host, taskId);
        var first = await host.Reviews.StartAsync(taskId);
        var findings = Enumerable.Range(1, 5).Select(n =>
            new ReviewFindingInput($"F-{n}", "high", $"问题 {n}", "待验证")).ToList();
        await host.Reviews.ImportFindingsAsync(taskId, first.Round, findings);
        foreach (var finding in findings)
            await host.Reviews.DecideFindingAsync(taskId, first.Round, finding.Key, "verified", "首轮验证");
        var next = await host.Reviews.StartAsync(taskId, "复核者");
        Assert.Equal(5, next.FindingLedger!.Items.Count(i => !next.FindingLedger.IsTerminal(i.Status)));
        Assert.All(next.FindingLedger!.Items, item =>
        {
            Assert.Equal(first.Round, item.SourceRound);
            Assert.Equal("open", item.Status);
            Assert.Empty(item.Decisions);
        });
        await host.Reviews.ImportFindingsAsync(taskId, next.Round, findings.Take(2).ToList());
        await PassAllAsync(host, taskId);
        foreach (var finding in findings.Take(2))
            await host.Reviews.DecideFindingAsync(taskId, next.Round, finding.Key, "verified", "新版本验证", "commit-2");
        var current = (await host.Reviews.GetCurrentAsync(taskId))!;
        Assert.Equal(3, current.FindingLedger!.Items.Count(i => !current.FindingLedger.IsTerminal(i.Status)));
        Assert.Contains("第 1 轮", await host.Exports.ExportReviewReportAsync(taskId));
        Assert.Contains("第 1 轮", await host.Exports.ExportReviewReportAsync(taskId, format: "html"));
        Assert.Contains("sourceRound", await host.Exports.ExportReviewReportAsync(taskId, format: "json"));
        await Assert.ThrowsAsync<ReviewGateException>(() => host.Tasks.ChangeStatusAsync(taskId, TaskStatus.Done));
        foreach (var finding in findings.Skip(2))
            await host.Reviews.DecideFindingAsync(taskId, next.Round, finding.Key, "verified", "补齐复验");
        Assert.NotNull((await host.Reviews.GetCurrentAsync(taskId))!.FinishedAt);
        var history = await host.Reviews.ListAsync(taskId);
        Assert.All(history.Single(r => r.Round == first.Round).FindingLedger!.Items,
            item => Assert.Equal("首轮验证", Assert.Single(item.Decisions).Reason));
        await host.Tasks.ChangeStatusAsync(taskId, TaskStatus.Done);
    }

    // ---- 17. 评审包里的任务摘要字段要全 ----

    [Fact]
    public async Task 评审包带全任务的分派与依赖字段()
    {
        var (host, projectId, taskId) = await SetupAsync();
        using var scope = host;

        var dueAt = host.Clock.UtcNow.AddDays(3);
        await host.Tasks.SetAssignmentAsync(taskId, "张三", TaskPriority.High, dueAt, 2.5);

        var prerequisite = await host.Tasks.CreateAsync(projectId, "前置任务");
        await host.Dependencies.AddAsync(taskId, prerequisite.Id);

        await host.Tasks.SetPlanAsync(taskId, "背景", "理解", "拆解", "验收", "风险", "agent-1");
        await host.Tasks.AddArtifactAsync(taskId, ArtifactType.Commit, "提交", commitSha: "abc123");

        await host.Reviews.StartAsync(taskId, "reviewer-1");
        var pack = await host.Reviews.GetPackAsync(taskId);
        var summary = (await host.Tasks.GetAsync(taskId))!;

        // 老实现的评审包只传 14 个参数，这些字段全是默认值 ——
        // 评审的 agent 看不到负责人、优先级、截止日、权重，也看不到「这任务还动不了」。
        Assert.Equal("张三", pack.Task.Assignee);
        Assert.Equal(TaskPriority.High, pack.Task.Priority);
        Assert.Equal(dueAt, pack.Task.DueAt);
        Assert.Equal(2.5, pack.Task.Weight);
        Assert.Equal(1, pack.Task.PendingDependencies);
        Assert.False(pack.Task.IsArchived);
        Assert.Equal(summary.Stale, pack.Task.Stale);
        Assert.Equal(summary.Key, pack.Task.Key);

        // 映射只有一份：评审包与任务详情必须逐字段一致。
        // （例外是事件摘要 eventCount / lastEvent —— 它只在按 id 取单个任务时填，
        //   评审包自己就带着流水，不重复填一遍。）
        Assert.Equal(summary with { EventCount = null, LastEvent = null }, pack.Task);

        Assert.NotNull(pack.Plan);
        Assert.Equal(1, pack.Plan!.Version);
        Assert.Single(pack.Artifacts);
        Assert.Equal(7, pack.Dimensions.Count);
    }

    [Fact]
    public async Task 评审包如实反映归档与陈旧标记()
    {
        var (host, _, taskId) = await SetupAsync();
        using var scope = host;

        await host.Reviews.StartAsync(taskId);
        await host.Tasks.SetArchivedAsync(taskId, true);

        host.Clock.Advance(TimeSpan.FromHours(TaskService.StaleAfterHours + 1));

        var pack = await host.Reviews.GetPackAsync(taskId);
        Assert.True(pack.Task.IsArchived);
        Assert.True(pack.Task.Stale);
    }

    // ---- 18. Skipped 要有理由、每轮最多两个 ----

    [Fact]
    public async Task 跳过维度必须写明理由()
    {
        var (host, _, taskId) = await SetupAsync();
        using var scope = host;
        await host.Reviews.StartAsync(taskId);

        var ex = await Assert.ThrowsAsync<GuanfuException>(
            () => host.Reviews.SubmitAsync(taskId, "security", true, skipped: true));
        Assert.Contains("理由", ex.Message);

        await Assert.ThrowsAsync<GuanfuException>(
            () => host.Reviews.SubmitAsync(taskId, "security", true, findings: "   ", skipped: true));

        var item = await host.Reviews.SubmitAsync(
            taskId, "security", true, findings: "本次改动不涉及鉴权", skipped: true);
        Assert.Equal(nameof(ReviewStatus.Skipped), item.Status);
    }

    [Fact]
    public async Task 每轮最多跳过两个维度()
    {
        var (host, _, taskId) = await SetupAsync();
        using var scope = host;
        await host.Reviews.StartAsync(taskId);

        var keys = ReviewDimensions.Keys.ToList();
        await host.Reviews.SubmitAsync(taskId, keys[0], true, "不适用：没有对外接口", skipped: true);
        await host.Reviews.SubmitAsync(taskId, keys[1], true, "不适用：没有数据库改动", skipped: true);

        var ex = await Assert.ThrowsAsync<GuanfuException>(
            () => host.Reviews.SubmitAsync(taskId, keys[2], true, "不适用：懒得看", skipped: true));

        Assert.Contains($"最多跳过 {ReviewService.MaxSkippedPerRound}", ex.Message);

        // 第三个维度必须给真结论
        var item = await host.Reviews.SubmitAsync(taskId, keys[2], true, "检查过了");
        Assert.Equal(nameof(ReviewStatus.Passed), item.Status);
    }

    [Fact]
    public async Task 重复回写同一个跳过维度不占额外名额()
    {
        var (host, _, taskId) = await SetupAsync();
        using var scope = host;
        await host.Reviews.StartAsync(taskId);

        var keys = ReviewDimensions.Keys.ToList();
        await host.Reviews.SubmitAsync(taskId, keys[0], true, "不适用", skipped: true);
        await host.Reviews.SubmitAsync(taskId, keys[1], true, "不适用", skipped: true);

        // 改的是已经跳过的那一条，不该被自己占掉的名额挡住
        var again = await host.Reviews.SubmitAsync(taskId, keys[0], true, "补充理由：确认无外部入口", skipped: true);
        Assert.Equal(nameof(ReviewStatus.Skipped), again.Status);
    }

    [Fact]
    public async Task 两个跳过加五个通过仍然能结项()
    {
        var (host, _, taskId) = await SetupAsync();
        using var scope = host;
        await MoveToReviewAsync(host, taskId);
        await host.Reviews.StartAsync(taskId);

        var keys = ReviewDimensions.Keys.ToList();
        await host.Reviews.SubmitAsync(taskId, keys[0], true, "不适用：无外部接口", skipped: true);
        await host.Reviews.SubmitAsync(taskId, keys[1], true, "不适用：无库改动", skipped: true);
        foreach (var key in keys.Skip(2))
        {
            await host.Reviews.SubmitAsync(taskId, key, true, "检查过了");
        }

        var gate = await host.Reviews.GetGateAsync(taskId);
        Assert.Empty(gate.PendingDimensions);
        Assert.Empty(gate.FailedDimensions);
        Assert.Null(gate.BlockReason);

        var done = await host.Tasks.ChangeStatusAsync(taskId, TaskStatus.Done);
        Assert.Equal(TaskStatus.Done, done.Status);
    }

    [Fact]
    public async Task 老数据里超限或无理由的跳过不被新规则卡死()
    {
        var (host, _, taskId) = await SetupAsync();
        using var scope = host;
        await MoveToReviewAsync(host, taskId);
        var round = await host.Reviews.StartAsync(taskId);

        var keys = ReviewDimensions.Keys.ToList();

        // 直接改库造出「升级前写进来的」三条无理由 Skipped
        await host.Db.ReviewItems
            .Where(i => i.ReviewRoundId == round.Id && keys.Take(3).Contains(i.Dimension))
            .ExecuteUpdateAsync(s => s
                .SetProperty(i => i.Status, ReviewStatus.Skipped)
                .SetProperty(i => i.Findings, (string?)null));

        // 门禁只约束新写入：历史轮次照旧按维度状态判，不拿新规则去卡老数据
        foreach (var key in keys.Skip(3))
        {
            await host.Reviews.SubmitAsync(taskId, key, true, "检查过了");
        }

        var gate = await host.Reviews.GetGateAsync(taskId);
        Assert.Empty(gate.PendingDimensions);
        Assert.Empty(gate.FailedDimensions);

        var done = await host.Tasks.ChangeStatusAsync(taskId, TaskStatus.Done);
        Assert.Equal(TaskStatus.Done, done.Status);

        // 但**新写入**仍然受上限约束：新轮次是干净的，跳满两个之后第三个必须给真结论
        await host.Reviews.StartAsync(taskId);
        await host.Reviews.SubmitAsync(taskId, keys[0], true, "不适用：无外部接口", skipped: true);
        await host.Reviews.SubmitAsync(taskId, keys[1], true, "不适用：无库改动", skipped: true);
        await Assert.ThrowsAsync<GuanfuException>(
            () => host.Reviews.SubmitAsync(taskId, keys[2], true, "不适用", skipped: true));
    }

    // ---- 19. 轮次绑 commit ----

    [Fact]
    public async Task 开轮时记下仓库HEAD()
    {
        var (host, _, taskId) = await SetupAsync("/tmp/repo");
        using var scope = host;
        host.Git.HeadSha = "aaa111222333444555666777888999000aaabbb";

        var round = await host.Reviews.StartAsync(taskId);

        Assert.Equal(host.Git.HeadSha, round.CommitHash);
    }

    [Fact]
    public async Task 项目没配仓库时轮次不绑commit()
    {
        var (host, _, taskId) = await SetupAsync();
        using var scope = host;

        var round = await host.Reviews.StartAsync(taskId);

        Assert.Null(round.CommitHash);
    }

    [Fact]
    public async Task 评审后代码变了就不许结项()
    {
        var (host, _, taskId) = await SetupAsync("/tmp/repo");
        using var scope = host;
        host.Git.HeadSha = "aaa111";

        await MoveToReviewAsync(host, taskId);
        await host.Reviews.StartAsync(taskId);
        await PassAllAsync(host, taskId);

        // 评完之后又提交了新代码
        host.Git.HeadSha = "bbb222";

        var gate = await host.Reviews.GetGateAsync(taskId);
        Assert.NotNull(gate.BlockReason);
        Assert.Contains("评审后代码已变更", gate.BlockReason);

        var ex = await Assert.ThrowsAsync<ReviewGateException>(
            () => host.Tasks.ChangeStatusAsync(taskId, TaskStatus.Done));
        Assert.Contains("评审后代码已变更", ex.Message);

        // 开新轮评审（绑到新 HEAD）后就能结项
        await host.Reviews.StartAsync(taskId);
        await PassAllAsync(host, taskId);

        var done = await host.Tasks.ChangeStatusAsync(taskId, TaskStatus.Done);
        Assert.Equal(TaskStatus.Done, done.Status);
    }

    [Fact]
    public async Task 读不到HEAD时绑了commit的轮次也不许结项()
    {
        var (host, _, taskId) = await SetupAsync("/tmp/repo");
        using var scope = host;
        host.Git.HeadSha = "aaa111";

        await MoveToReviewAsync(host, taskId);
        await host.Reviews.StartAsync(taskId);
        await PassAllAsync(host, taskId);

        // 仓库读不到了（被移走 / git 不可用）：「不知道现在是什么代码」不等于「代码没变」
        host.Git.HeadSha = null;

        var gate = await host.Reviews.GetGateAsync(taskId);
        Assert.NotNull(gate.BlockReason);
        Assert.Contains("读不到仓库 HEAD", gate.BlockReason);

        await Assert.ThrowsAsync<ReviewGateException>(
            () => host.Tasks.ChangeStatusAsync(taskId, TaskStatus.Done));
    }

    [Fact]
    public async Task HEAD没变时门禁不拦()
    {
        var (host, _, taskId) = await SetupAsync("/tmp/repo");
        using var scope = host;
        host.Git.HeadSha = "aaa111";

        await MoveToReviewAsync(host, taskId);
        await host.Reviews.StartAsync(taskId);
        await PassAllAsync(host, taskId);

        var gate = await host.Reviews.GetGateAsync(taskId);
        Assert.Null(gate.BlockReason);

        var done = await host.Tasks.ChangeStatusAsync(taskId, TaskStatus.Done);
        Assert.Equal(TaskStatus.Done, done.Status);
    }

    [Fact]
    public async Task 老轮次没有commit时跳过这项校验()
    {
        var (host, projectId, taskId) = await SetupAsync();
        using var scope = host;

        await MoveToReviewAsync(host, taskId);
        // 开轮时项目还没配仓库 → CommitHash 为空（老轮次）
        await host.Reviews.StartAsync(taskId);
        await PassAllAsync(host, taskId);

        // 之后才配上仓库，HEAD 也读得到 —— 但不能拿新规则去卡老轮次
        await host.Projects.UpdateAsync(projectId, repoPath: "/tmp/repo");
        host.Git.HeadSha = "ccc333";

        var gate = await host.Reviews.GetGateAsync(taskId);
        Assert.Null(gate.BlockReason);

        var done = await host.Tasks.ChangeStatusAsync(taskId, TaskStatus.Done);
        Assert.Equal(TaskStatus.Done, done.Status);
    }

    [Fact]
    public async Task 没开评审的老流程照旧能结项()
    {
        var (host, _, taskId) = await SetupAsync("/tmp/repo");
        using var scope = host;
        host.Git.HeadSha = "aaa111";

        await MoveToReviewAsync(host, taskId);

        var gate = await host.Reviews.GetGateAsync(taskId);
        Assert.False(gate.HasReview);
        Assert.Null(gate.BlockReason);

        var done = await host.Tasks.ChangeStatusAsync(taskId, TaskStatus.Done);
        Assert.Equal(TaskStatus.Done, done.Status);
    }

    [Fact]
    public async Task 评审事件带上类型与结构化载荷()
    {
        var (host, _, taskId) = await SetupAsync("/tmp/repo");
        using var scope = host;
        host.Git.HeadSha = "aaa111";

        var round = await host.Reviews.StartAsync(taskId, "reviewer-1");
        await PassAllAsync(host, taskId);

        var events = await host.Tasks.ListEventsAsync(taskId, 100);

        var opened = events.First(e => e.EventType == TaskEventTypes.ReviewRoundOpened);
        Assert.Contains("\"round\":1", opened.Payload);
        Assert.Contains("aaa111", opened.Payload);

        var results = events.Where(e => e.EventType == TaskEventTypes.ReviewDimensionResult).ToList();
        Assert.Equal(7, results.Count);
        Assert.All(results, e => Assert.Contains("\"result\":\"Passed\"", e.Payload));

        var closed = events.First(e => e.EventType == TaskEventTypes.ReviewRoundClosed);
        Assert.Contains("\"verdict\":\"Passed\"", closed.Payload);
        Assert.Contains("\"round\":1", closed.Payload);
        Assert.Equal(1, round.Round);
    }

    // ---- 历史数据迁移通道：已结项任务补登历史评审结论 ----

    [Fact]
    public async Task 已结项任务普通导入仍被拒但历史通道能补登且不重开已闭轮()
    {
        var (host, _, taskId) = await SetupAsync();
        using var scope = host;
        await MoveToReviewAsync(host, taskId);
        var round = await host.Reviews.StartAsync(taskId);
        await PassAllAsync(host, taskId);

        var closed = (await host.Reviews.GetCurrentAsync(taskId))!;
        Assert.NotNull(closed.FinishedAt);
        await host.Tasks.ChangeStatusAsync(taskId, TaskStatus.Done);

        var findings = new[]
        {
            new ReviewFindingInput("H-1", "high", "历史问题一", "结项前就发现了"),
            new ReviewFindingInput("H-2", "medium", "历史问题二", "结项前就发现了")
        };

        // 普通通道对已结束的任务仍然关门 —— 放开的只有显式声明的历史通道
        var ex = await Assert.ThrowsAsync<GuanfuException>(() =>
            host.Reviews.ImportFindingsAsync(taskId, round.Round, findings));
        Assert.Contains("已经结束", ex.Message);

        // 历史通道放行，但只留痕：不重开已闭轮、不改本轮结论
        var imported = await host.Reviews.ImportFindingsAsync(taskId, round.Round, findings, historical: true);
        Assert.Equal(2, imported.FindingLedger!.Items.Count);
        Assert.Equal(closed.FinishedAt, imported.FinishedAt);
        Assert.Equal("Passed", imported.Verdict);

        // 逐项裁决也能补登，裁决历史追加
        var decided = await host.Reviews.DecideFindingAsync(
            taskId, round.Round, "H-1", "verified", "历史结论已复核", historical: true);
        Assert.Equal(closed.FinishedAt, decided.FinishedAt);
        var item = Assert.Single(decided.FindingLedger!.Items, i => i.Finding.Key == "H-1");
        Assert.Equal("verified", item.Status);
        Assert.Equal("历史结论已复核", Assert.Single(item.Decisions).Reason);

        // 重导按编号去重（大小写不敏感），旧裁决保留
        var again = await host.Reviews.ImportFindingsAsync(taskId, round.Round, new[]
        {
            new ReviewFindingInput("h-1", "high", "历史问题一", "换个大小写重导"),
            new ReviewFindingInput("H-2", "medium", "历史问题二", "原样重导")
        }, historical: true);
        Assert.Equal(2, again.FindingLedger!.Items.Count);
        Assert.Equal("历史结论已复核",
            Assert.Single(again.FindingLedger!.Items.Single(i => i.Finding.Key == "H-1").Decisions).Reason);

        // 事件：走历史专用类型，且带结构化载荷
        var events = await host.Tasks.ListEventsAsync(taskId, 100);
        Assert.DoesNotContain(events, e => e.EventType == TaskEventTypes.ReviewRoundReopened);
        Assert.DoesNotContain(events, e => e.EventType == TaskEventTypes.ReviewFindingsImported);
        Assert.DoesNotContain(events, e => e.EventType == TaskEventTypes.ReviewFindingDecided);

        var importedEvent = Assert.Single(events, e => e.EventType == TaskEventTypes.ReviewHistoryFindingsImported);
        Assert.Contains("\"round\":1", importedEvent.Payload);
        Assert.Contains("H-1", importedEvent.Payload);

        var decidedEvent = Assert.Single(events, e => e.EventType == TaskEventTypes.ReviewHistoryFindingDecided);
        Assert.Contains("\"key\":\"H-1\"", decidedEvent.Payload);
        Assert.Contains("verified", decidedEvent.Payload);
    }

    [Fact]
    public async Task 任务没开过轮时历史补登要让调用方先开一轮()
    {
        var (host, _, taskId) = await SetupAsync();
        using var scope = host;

        var ex = await Assert.ThrowsAsync<GuanfuException>(() =>
            host.Reviews.ImportFindingsAsync(taskId, 1,
                new[] { new ReviewFindingInput("H-1", "high", "历史问题", "补登") }, historical: true));
        Assert.Contains("先开一轮", ex.Message);
    }
}
