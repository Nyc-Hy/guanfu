using System.Text.Json;
using Guanfu.Application;
using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;
using Guanfu.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Guanfu.Tests;

/// <summary>
/// 项目记忆：agent 只能提议、状态由人裁决、版本不可变。
///
/// 值得记的恰恰是人的决定（「CLI 是用户主动删的」）。这里钉住的是：
/// 没人点头的记忆不进上下文；agent 改不了状态；人改过的不被候选盖掉；旧版本永远读得回。
/// </summary>
public sealed class MemoryServiceTests
{
    private static MemoryEditInput Text(string title, string body, MemoryKind kind = MemoryKind.Practice, string? scope = null) =>
        new(Title: title, Body: body, Kind: kind, Scope: scope);

    private sealed class FixedScope(MemberScope? scope) : ICurrentMemberScope
    {
        public MemberScope? Current { get; set; } = scope;
    }

    private static async Task<List<StatusEvent>> MemoryEventsAsync(GuanfuTestHost host, Guid taskId) =>
        await host.Db.StatusEvents.AsNoTracking()
            .Where(e => e.TaskId == taskId && e.EventType!.StartsWith("memory."))
            .OrderBy(e => e.CreatedAt).ThenBy(e => e.EventType).ToListAsync();

    [Fact]
    public async Task agent提议的记忆默认读不到_人确认后才进上下文()
    {
        using var host = new GuanfuTestHost();
        var memory = new MemoryService(host.Db, host.Clock);
        var project = await host.Projects.CreateAsync("观复");
        var task = await host.Tasks.CreateAsync(project.Id, "删掉命令行");
        var tasks = new TaskService(host.Db, host.Clock, host.Git, host.Reviews, memoryService: memory);

        var proposed = await memory.ProposeAsync(project.Id, "CLI 是用户主动删的",
            "只保留 Web 与 HTTP MCP 两个入口，本机文件交付已迁到 MCP。", type: "决策",
            scope: "只适用于观复这个仓库", taskId: task.Id, agentId: "codex");

        var entry = await host.Db.MemoryEntries.AsNoTracking().SingleAsync();
        Assert.Equal(MemoryStatus.Pending, entry.Status);
        Assert.Equal(MemoryKind.Decision, entry.Kind);
        Assert.Equal("codex", entry.Author);
        Assert.Equal(task.Id, entry.RelatedTaskId);
        Assert.Equal(1, proposed.Version);
        // 没给摘要：取正文的第一行，不调模型
        Assert.Equal("只保留 Web 与 HTTP MCP 两个入口，本机文件交付已迁到 MCP。", proposed.Summary);

        // 没人点头：默认的读法、上下文包都不带它；显式问「待确认」才列得出
        var (visible, visibleTotal) = await memory.ListAsync(project.Id);
        Assert.Empty(visible);
        Assert.Equal(0, visibleTotal);
        var contextBefore = await tasks.GetContextAsync(task.Id);
        Assert.NotNull(contextBefore.Memory);
        Assert.Empty(contextBefore.Memory!.Items);
        var (pending, pendingTotal) = await memory.ListAsync(project.Id, status: MemoryStatus.Pending);
        Assert.Equal(proposed.Id, Assert.Single(pending).Id);
        Assert.Equal(1, pendingTotal);

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var confirmed = await memory.ConfirmAsync(entry.Id, "lanxin");

        Assert.Equal(MemoryStatus.Active, (await host.Db.MemoryEntries.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(2, confirmed.Version);
        Assert.Equal("lanxin", confirmed.ConfirmedBy);
        Assert.Equal(proposed.Id, Assert.Single((await memory.ListAsync(project.Id)).Items).Id);

        // 上下文包里是索引：标题、摘要、取正文的入口 —— 不带正文
        var context = await tasks.GetContextAsync(task.Id);
        var item = Assert.Single(context.Memory!.Items);
        Assert.Equal(entry.Id, item.Id);
        Assert.Equal(confirmed.VersionId, item.VersionId);
        Assert.Equal("Decision", item.Kind);

        // 流水：提议、确认各一笔，按字段取得到
        var events = await MemoryEventsAsync(host, task.Id);
        Assert.Equal([TaskEventTypes.MemoryProposed, TaskEventTypes.MemoryConfirmed], events.Select(e => e.EventType));
        Assert.All(events, e =>
        {
            using var payload = JsonDocument.Parse(e.Payload!);
            Assert.Equal(entry.Id, payload.RootElement.GetProperty("memoryId").GetGuid());
        });
    }

    [Fact]
    public async Task 相同的提议重试返回原来那条()
    {
        using var host = new GuanfuTestHost();
        var memory = new MemoryService(host.Db, host.Clock);
        var project = await host.Projects.CreateAsync("观复");

        var first = await memory.ProposeAsync(project.Id, "标题", "正文", agentId: "codex");
        var again = await memory.ProposeAsync(project.Id, " 标题 ", " 正文 ", agentId: "claude-code");
        Assert.Equal(first.Id, again.Id);
        Assert.Equal(1, await host.Db.MemoryEntries.CountAsync());

        // 人确认之后 agent 才重试：拿回的是已确认的那条，不再冒出一条待确认的
        await memory.ConfirmAsync(first.Id, "lanxin");
        var retryAfterConfirm = await memory.ProposeAsync(project.Id, "标题", "正文", agentId: "codex");
        Assert.Equal(first.Id, retryAfterConfirm.Id);
        Assert.Equal("Active", retryAfterConfirm.Status);
        Assert.Equal(1, await host.Db.MemoryEntries.CountAsync());

        // 忽略过的是记住了的：原样再提，拿回的还是那条（已收起），不再打扰人
        var other = await memory.ProposeAsync(project.Id, "另一条", "另一个正文");
        await memory.RetireAsync(other.Id, "lanxin", reason: "不成立");
        var retryAfterIgnore = await memory.ProposeAsync(project.Id, "另一条", "另一个正文");
        Assert.Equal(other.Id, retryAfterIgnore.Id);
        Assert.Equal("Retired", retryAfterIgnore.Status);

        // 内容不同才是新的一条
        var different = await memory.ProposeAsync(project.Id, "标题", "正文（改过）");
        Assert.NotEqual(first.Id, different.Id);
        Assert.Equal(3, await host.Db.MemoryEntries.CountAsync());
    }

    [Fact]
    public async Task 人改了结论之后旧版本仍读得到()
    {
        using var host = new GuanfuTestHost();
        var memory = new MemoryService(host.Db, host.Clock);
        var project = await host.Projects.CreateAsync("观复");

        var created = await memory.CreateAsync(project.Id,
            Text("发布前要手工开浏览器", "服务起来后自己打开浏览器检查。"), "lanxin");
        var revised = await memory.ReviseAsync(created.Id,
            new MemoryEditInput(Body: "服务启动后自行打开界面，不用手工开。"), "lanxin", note: "规矩 72 改了");

        Assert.Equal(2, revised.Version);
        // 摘要是从正文第一行取的：正文一改它跟着重算
        Assert.Equal("服务启动后自行打开界面，不用手工开。", revised.Summary);

        // 内容没变就不造一版
        var same = await memory.ReviseAsync(created.Id,
            new MemoryEditInput(Body: "服务启动后自行打开界面，不用手工开。"), "lanxin");
        Assert.Equal(revised.VersionId, same.VersionId);
        Assert.Equal(2, await host.Db.MemoryVersions.CountAsync());

        // 旧版本读得回：旧交接引用它时看到的还是当时的文字，同时知道它现在还算不算数
        var detail = await memory.GetAsync(created.Id, versionId: created.VersionId);
        Assert.Equal("服务起来后自己打开浏览器检查。", detail.Selected.Body);
        Assert.Equal(1, detail.Selected.Number);
        Assert.Equal("服务启动后自行打开界面，不用手工开。", detail.Current.Body);
        Assert.Equal([2, 1], detail.Versions.Select(v => v.Number));
        Assert.Equal("规矩 72 改了", detail.Versions[0].Note);
        var old = await memory.ReadAsync(created.Id, versionId: created.VersionId);
        Assert.False(old.IsCurrent);
        Assert.Equal("使用中", old.CurrentStatus);
        Assert.Equal("服务起来后自己打开浏览器检查。", old.Text);

        // 看的是旧版本时不能改：有人边看边改，界面要提示刷新后比较
        var stale = await Assert.ThrowsAsync<GuanfuException>(() =>
            memory.RetireAsync(created.Id, "lanxin", expectedVersionId: created.VersionId));
        Assert.Contains("被改过", stale.Message);
    }

    [Fact]
    public async Task 重复的确认只生效一次()
    {
        using var host = new GuanfuTestHost();
        var memory = new MemoryService(host.Db, host.Clock);
        var project = await host.Projects.CreateAsync("观复");
        var pending = await memory.ProposeAsync(project.Id, "标题", "正文");

        var confirmed = await memory.ConfirmAsync(pending.Id, "lanxin");
        var again = await memory.ConfirmAsync(pending.Id, "lanxin");

        Assert.Equal(confirmed.VersionId, again.VersionId);
        Assert.Equal(2, (await memory.GetAsync(pending.Id)).Versions.Count);

        // 确认时顺手改正文：改了的内容就是这一版
        var second = await memory.ProposeAsync(project.Id, "另一条", "写错了一半");
        var corrected = await memory.ConfirmAsync(second.Id, "lanxin", edit: new MemoryEditInput(Body: "改对了"));
        Assert.Equal("改对了", corrected.Summary);
        Assert.Equal("lanxin", corrected.Author);
    }

    [Fact]
    public async Task 修订建议不改动条目_采纳后才成为新版本()
    {
        using var host = new GuanfuTestHost();
        var memory = new MemoryService(host.Db, host.Clock);
        var project = await host.Projects.CreateAsync("观复");
        var task = await host.Tasks.CreateAsync(project.Id, "改启动方式");
        var created = await memory.CreateAsync(project.Id, Text("启动", "原结论"), "lanxin", taskId: task.Id);

        var candidate = await memory.SuggestRevisionAsync(created.Id, "新结论", agentId: "codex", evidence: "实测报错");

        Assert.Equal(MemoryCandidateStatus.Pending, (await host.Db.MemoryCandidates.AsNoTracking().SingleAsync()).Status);
        var waiting = await memory.GetAsync(created.Id);
        Assert.Equal("原结论", waiting.Current.Body);
        var listed = Assert.Single(waiting.PendingCandidates);
        Assert.False(listed.Stale);
        Assert.Equal(task.Id, candidate.RelatedTaskId);

        // 同一条记忆上内容相同的候选只建一次
        var again = await memory.SuggestRevisionAsync(created.Id, "新结论", agentId: "claude-code");
        Assert.Equal(candidate.Id, again.Id);
        Assert.Equal(1, await host.Db.MemoryCandidates.CountAsync());

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        await memory.DecideCandidateAsync(candidate.Id, accept: true, who: "lanxin");

        var after = await memory.GetAsync(created.Id);
        Assert.Equal(2, after.Entry.Version);
        Assert.Equal("新结论", after.Current.Body);
        Assert.Equal("codex", after.Current.Author);
        Assert.Equal("lanxin", after.Current.ConfirmedBy);
        Assert.Equal("实测报错", after.Current.SourceExcerpt);
        Assert.Empty(after.PendingCandidates);

        // 裁决过的再裁决一次不会有变化
        var twice = await memory.DecideCandidateAsync(candidate.Id, accept: false, who: "lanxin");
        Assert.Equal("Confirmed", twice.Status);
        Assert.Equal(2, (await memory.GetAsync(created.Id)).Versions.Count);

        // 忽略：原文不变就不再打扰
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var second = await memory.SuggestRevisionAsync(created.Id, "另一种写法");
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        await memory.DecideCandidateAsync(second.Id, accept: false, who: "lanxin", note: "没必要");
        var third = await memory.SuggestRevisionAsync(created.Id, "另一种写法");
        Assert.Equal(second.Id, third.Id);
        Assert.Equal("Ignored", third.Status);
        Assert.Equal(2, await host.Db.MemoryCandidates.CountAsync());

        var events = await MemoryEventsAsync(host, task.Id);
        Assert.Equal(
            [TaskEventTypes.MemoryRevisionProposed, TaskEventTypes.MemoryRevisionDecided,
             TaskEventTypes.MemoryRevisionProposed, TaskEventTypes.MemoryRevisionDecided],
            events.Select(e => e.EventType));
        using var accepted = JsonDocument.Parse(events[1].Payload!);
        Assert.True(accepted.RootElement.GetProperty("accepted").GetBoolean());
        using var ignored = JsonDocument.Parse(events[3].Payload!);
        Assert.False(ignored.RootElement.GetProperty("accepted").GetBoolean());
        Assert.Equal(second.Id, ignored.RootElement.GetProperty("candidateId").GetGuid());
    }

    [Fact]
    public async Task 条目在候选提出之后改过_候选不采纳()
    {
        using var host = new GuanfuTestHost();
        var memory = new MemoryService(host.Db, host.Clock);
        var project = await host.Projects.CreateAsync("观复");
        var created = await memory.CreateAsync(project.Id, Text("标题", "原结论"), "lanxin");
        var candidate = await memory.SuggestRevisionAsync(created.Id, "新结论");

        await memory.ReviseAsync(created.Id, new MemoryEditInput(Body: "人先改过了"), "lanxin");

        var listed = Assert.Single((await memory.ListCandidatesAsync(project.Id)).Items);
        Assert.True(listed.Stale);
        var rejected = await Assert.ThrowsAsync<GuanfuException>(() =>
            memory.DecideCandidateAsync(candidate.Id, accept: true, who: "lanxin"));
        Assert.Contains("又改过", rejected.Message);
        Assert.Equal("人先改过了", (await memory.GetAsync(created.Id)).Current.Body);
    }

    [Fact]
    public async Task 收起不是删除_恢复后回到使用中()
    {
        using var host = new GuanfuTestHost();
        var memory = new MemoryService(host.Db, host.Clock);
        var project = await host.Projects.CreateAsync("观复");
        var created = await memory.CreateAsync(project.Id, Text("老办法", "旧结论"), "lanxin");

        var retired = await memory.RetireAsync(created.Id, "lanxin", reason: "过时了");

        Assert.Equal("Retired", retired.Status);
        Assert.Empty((await memory.ListAsync(project.Id)).Items);
        Assert.Equal(created.Id, Assert.Single((await memory.ListAsync(project.Id, status: MemoryStatus.Retired)).Items).Id);
        Assert.Equal(retired.VersionId, (await memory.RetireAsync(created.Id, "lanxin")).VersionId);
        Assert.Empty((await memory.ContextIndexAsync(project.Id)).Items);

        var restored = await memory.RestoreAsync(created.Id, "lanxin");

        Assert.Equal("Active", restored.Status);
        Assert.Equal(3, restored.Version);
        var versions = (await memory.GetAsync(created.Id)).Versions;
        Assert.Equal([3, 2, 1], versions.Select(v => v.Number));
        Assert.Equal(["Active", "Retired", "Active"], versions.Select(v => v.Status));
        Assert.Equal("过时了", versions[1].Note);
        // 列表里的版本不带正文；要看的那一版才带
        Assert.All(versions, v => Assert.Null(v.Body));
        Assert.Equal("旧结论", (await memory.ReadAsync(created.Id)).Text);
    }

    [Fact]
    public async Task 取代必须同项目_在使用中()
    {
        using var host = new GuanfuTestHost();
        var memory = new MemoryService(host.Db, host.Clock);
        var project = await host.Projects.CreateAsync("观复");
        var other = await host.Projects.CreateAsync("别的项目");
        var a = await memory.CreateAsync(project.Id, Text("A", "旧做法"), "lanxin");
        var b = await memory.CreateAsync(project.Id, Text("B", "新做法"), "lanxin");
        var pending = await memory.ProposeAsync(project.Id, "P", "待确认");
        var foreign = await memory.CreateAsync(other.Id, Text("D", "别的项目"), "lanxin");

        Assert.Contains("替代项得在使用中", (await Assert.ThrowsAsync<GuanfuException>(() =>
            memory.SupersedeAsync(a.Id, pending.Id, "lanxin"))).Message);
        Assert.Contains("同一个项目", (await Assert.ThrowsAsync<GuanfuException>(() =>
            memory.SupersedeAsync(a.Id, foreign.Id, "lanxin"))).Message);
        Assert.Contains("它自己", (await Assert.ThrowsAsync<GuanfuException>(() =>
            memory.SupersedeAsync(a.Id, a.Id, "lanxin"))).Message);

        var superseded = await memory.SupersedeAsync(a.Id, b.Id, "lanxin");

        Assert.Equal("Superseded", superseded.Status);
        Assert.Equal(b.Id, superseded.SupersededById);
        Assert.Equal("B", superseded.SupersededByTitle);
        Assert.Equal([b.Id], (await memory.ListAsync(project.Id)).Items.Select(i => i.Id));

        // 不在使用里的不能当替代项
        Assert.Contains("替代项得在使用中", (await Assert.ThrowsAsync<GuanfuException>(() =>
            memory.SupersedeAsync(b.Id, a.Id, "lanxin"))).Message);

        // 被取代的放回使用中：替代关系撤掉，反过来取代就可以
        var restored = await memory.RestoreAsync(a.Id, "lanxin");
        Assert.Equal("Active", restored.Status);
        Assert.Null(restored.SupersededById);
        var reversed = await memory.SupersedeAsync(b.Id, a.Id, "lanxin");
        Assert.Equal("Superseded", reversed.Status);
        Assert.Equal(3, await host.Db.MemoryEntries.CountAsync(e => e.ProjectId == project.Id));
    }

    [Fact]
    public async Task 归档的项目不收新提议_但照常读得到()
    {
        using var host = new GuanfuTestHost();
        var memory = new MemoryService(host.Db, host.Clock);
        var project = await host.Projects.CreateAsync("观复");
        var created = await memory.CreateAsync(project.Id, Text("标题", "正文"), "lanxin");
        await host.Projects.SetArchivedAsync(project.Id, true);

        Assert.Contains("归档", (await Assert.ThrowsAsync<GuanfuException>(() =>
            memory.ProposeAsync(project.Id, "新", "正文"))).Message);
        await Assert.ThrowsAsync<GuanfuException>(() =>
            memory.ReviseAsync(created.Id, new MemoryEditInput(Body: "改"), "lanxin"));
        await Assert.ThrowsAsync<GuanfuException>(() => memory.SuggestRevisionAsync(created.Id, "改"));
        Assert.Equal(created.Id, Assert.Single((await memory.ListAsync(project.Id)).Items).Id);
        Assert.Equal("正文", (await memory.ReadAsync(created.Id)).Text);
    }

    [Fact]
    public async Task 续读游标钉着版本_读到一半有人修订仍是原来那一版()
    {
        using var host = new GuanfuTestHost();
        var memory = new MemoryService(host.Db, host.Clock);
        var project = await host.Projects.CreateAsync("观复");

        // 表情落在第 4000 个码点上：按码点切才不会把代理对切成两半
        var body = new string('测', 3999) + "😀" + new string('尾', 10);
        var created = await memory.CreateAsync(project.Id, Text("长文", body), "lanxin");

        var first = await memory.ReadAsync(created.Id);

        Assert.Equal(new string('测', 3999) + "😀", first.Text);
        Assert.Equal(4010, first.TotalChars);
        Assert.True(first.IsCurrent);
        Assert.NotNull(first.NextCursor);

        // 读到一半有人修订：续读的仍是原来那一版
        await memory.ReviseAsync(created.Id, new MemoryEditInput(Body: "改短了"), "lanxin");
        var second = await memory.ReadAsync(created.Id, cursor: first.NextCursor);

        Assert.Equal(new string('尾', 10), second.Text);
        Assert.Equal(created.VersionId, second.VersionId);
        Assert.False(second.IsCurrent);
        Assert.Null(second.NextCursor);
        Assert.Equal(first.Text + second.Text, body);

        // 认不出的、跟别的条目对不上的、被改大的游标都要说清
        Assert.Contains("认不出来", (await Assert.ThrowsAsync<GuanfuException>(() =>
            memory.ReadAsync(created.Id, cursor: "不是游标"))).Message);
        var other = await memory.CreateAsync(project.Id, Text("另一条", "短"), "lanxin");
        Assert.Contains("对不上", (await Assert.ThrowsAsync<GuanfuException>(() =>
            memory.ReadAsync(other.Id, cursor: first.NextCursor))).Message);
        Assert.Contains("超出", (await Assert.ThrowsAsync<GuanfuException>(() =>
            memory.ReadAsync(created.Id, cursor: MemoryCursor.Encode(created.Id, created.VersionId, 100_000)))).Message);

        // 每段多大可以自己定，但封顶
        var whole = await memory.ReadAsync(created.Id, maxChars: 1_000_000);
        Assert.Equal("改短了", whole.Text);
        Assert.Null(whole.NextCursor);
    }

    [Fact]
    public async Task 分段读按码点数_表情落在前半段也不丢尾巴()
    {
        using var host = new GuanfuTestHost();
        var memory = new MemoryService(host.Db, host.Clock);
        var project = await host.Projects.CreateAsync("观复");

        // 表情在开头：每个占两个 UTF-16 码元、一个码点。
        // 「还有没有下一页」要是拿 UTF-16 下标去比码点总数，读到第三段就会以为读完了。
        var body = "😀😀😀" + new string('甲', 3000);
        var created = await memory.CreateAsync(project.Id, Text("带表情的长文", body), "lanxin");

        var pieces = new List<string>();
        string? cursor = null;
        int pages = 0;
        do
        {
            var page = await memory.ReadAsync(created.Id, cursor: cursor, maxChars: 1000);
            Assert.Equal(3003, page.TotalChars);
            Assert.True(MemoryRules.CountCodePoints(page.Text) <= 1000);
            pieces.Add(page.Text);
            cursor = page.NextCursor;
            pages++;
        } while (cursor is not null && pages < 10);

        Assert.Equal(4, pages);
        Assert.Equal(body, string.Concat(pieces));
        Assert.Equal(new[] { "😀😀😀" + new string('甲', 997), new string('甲', 1000), new string('甲', 1000), "甲甲甲" },
            pieces);
    }

    [Fact]
    public async Task 上下文索引有上限_置顶的在前_其次跟任务相关的()
    {
        using var host = new GuanfuTestHost();
        var memory = new MemoryService(host.Db, host.Clock);
        var project = await host.Projects.CreateAsync("观复");
        var task = await host.Tasks.CreateAsync(project.Id, "干活");

        var ids = new List<Guid>();
        for (var i = 0; i < 7; i++)
        {
            ids.Add((await memory.CreateAsync(project.Id, Text($"经验 {i}", $"正文 {i}"), "lanxin")).Id);
            host.Clock.Advance(TimeSpan.FromSeconds(1));
        }

        var related = await memory.CreateAsync(project.Id, Text("跟这个活相关", "在这个活里得出的"), "lanxin", taskId: task.Id);
        var pinned = ids[0];
        await memory.SetPinnedAsync(pinned, true, "lanxin");
        await memory.ProposeAsync(project.Id, "待确认", "还没点头", taskId: task.Id);

        var index = await memory.ContextIndexAsync(project.Id, task.Id);
        Assert.Equal(8, index.Total);
        Assert.True(index.Truncated);
        Assert.Equal(5, index.Items.Count);
        // 人置顶的在前，其次是跟这个活相关的；这个活显式引用过的排在两者之前（见观测那组测试）
        Assert.Equal(pinned, index.Items[0].Id);
        Assert.True(index.Items[0].Pinned);
        Assert.Equal(related.Id, index.Items[1].Id);
        Assert.DoesNotContain(index.Items, i => i.Title == "待确认");

        // 没有任务时：置顶的在前
        Assert.Equal(pinned, (await memory.ContextIndexAsync(project.Id)).Items[0].Id);

        // 摘要预算紧了就少带几条，总数照给 —— 正文按需取
        var tight = await memory.ContextIndexAsync(project.Id, maxChars: 13);
        Assert.Equal(2, tight.Items.Count);
        Assert.Equal(8, tight.Total);

        // 上下文包、交接包、工作包带的是同一份索引
        var tasks = new TaskService(host.Db, host.Clock, host.Git, host.Reviews, memoryService: memory);
        Assert.Equal(pinned, (await tasks.GetContextAsync(task.Id)).Memory!.Items[0].Id);
        Assert.Equal(related.Id, (await tasks.GetContextAsync(task.Id)).Memory!.Items[1].Id);
        var pack = await new HandoffService(tasks, host.Reviews, host.Db, host.Clock).GetAsync(task.Id);
        Assert.Equal(pinned, pack.Memory!.Items[0].Id);
        var work = await new MyWorkService(host.Db, host.Clock, new DispatchService(host.Db, host.Clock), host.Reviews, host.Specs, memory)
            .GetAsync(project.Id, "codex");
        Assert.Equal(pinned, work.Memories!.Items[0].Id);

        // 没注册记忆服务时（老的最小装配）上下文包照常出得来
        var bare = new TaskService(host.Db, host.Clock, host.Git, host.Reviews);
        Assert.NotNull((await bare.GetContextAsync(task.Id)).Task);
    }

    [Fact]
    public async Task 关联任务要真在同一个项目里()
    {
        using var host = new GuanfuTestHost();
        var memory = new MemoryService(host.Db, host.Clock);
        var project = await host.Projects.CreateAsync("观复");
        var foreign = await host.Projects.CreateAsync("别的项目");
        var foreignTask = await host.Tasks.CreateAsync(foreign.Id, "别的活");

        Assert.Contains("不在当前项目", (await Assert.ThrowsAsync<GuanfuException>(() =>
            memory.ProposeAsync(project.Id, "标题", "正文", taskId: foreignTask.Id))).Message);
    }

    [Fact]
    public async Task 提议的内容要合规()
    {
        using var host = new GuanfuTestHost();
        var memory = new MemoryService(host.Db, host.Clock);
        var project = await host.Projects.CreateAsync("观复");

        Assert.Contains("标题", (await Assert.ThrowsAsync<GuanfuException>(() =>
            memory.ProposeAsync(project.Id, " ", "正文"))).Message);
        Assert.Contains("正文", (await Assert.ThrowsAsync<GuanfuException>(() =>
            memory.ProposeAsync(project.Id, "标题", " "))).Message);
        var kind = await Assert.ThrowsAsync<GuanfuException>(() => memory.ProposeAsync(project.Id, "标题", "正文", type: "随便"));
        var createdForEdit = await memory.CreateAsync(project.Id, Text("标题", "正文"), "lanxin");
        Assert.Contains("认不出的记忆类型", kind.Message);
        Assert.Contains("做法", kind.Message);
        Assert.Contains("最多", (await Assert.ThrowsAsync<GuanfuException>(() =>
            memory.ProposeAsync(project.Id, new string('长', MemoryRules.TitleMaxLength + 1), "正文"))).Message);
        Assert.Contains("正文", (await Assert.ThrowsAsync<GuanfuException>(() =>
            memory.CreateAsync(project.Id, new MemoryEditInput(Title: "标题", Body: " "), "lanxin"))).Message);
        Assert.Contains("不能清空", (await Assert.ThrowsAsync<GuanfuException>(() =>
            memory.ReviseAsync(createdForEdit.Id, new MemoryEditInput(Body: " "), "lanxin"))).Message);
    }

    [Fact]
    public async Task 成员看不到的关联任务不露出编号_裁决只有管理员能做()
    {
        using var host = new GuanfuTestHost();
        var admin = new MemoryService(host.Db, host.Clock);
        var project = await host.Projects.CreateAsync("观复");
        var task = await host.Tasks.CreateAsync(project.Id, "别人的活");
        await host.Tasks.SetAssignmentAsync(task.Id, "别人", TaskPriority.Normal);

        var created = await admin.CreateAsync(project.Id, Text("标题", "正文"), "lanxin", taskId: task.Id);
        var pending = await admin.ProposeAsync(project.Id, "提议", "正文");

        // 条目是项目共用的，成员看得到；但它关联的那个活不是他的 —— 编号与标题不露出来
        var member = new MemoryService(host.Db, host.Clock,
            new FixedScope(new MemberScope(Guid.NewGuid(), "u1", "小张", MemberRole.Member)));
        var listed = Assert.Single((await member.ListAsync(project.Id)).Items);
        Assert.Equal(created.Id, listed.Id);
        Assert.Equal(task.Id, listed.RelatedTaskId);
        Assert.Null(listed.RelatedTaskKey);
        Assert.Null(listed.RelatedTaskTitle);
        Assert.Contains("管理员", (await Assert.ThrowsAsync<GuanfuException>(() =>
            member.ConfirmAsync(pending.Id))).Message);

        // 管理员没说自己是谁，账上记成员的名字
        var manager = new MemoryService(host.Db, host.Clock,
            new FixedScope(new MemberScope(Guid.NewGuid(), "u2", "李四", MemberRole.Admin)));
        Assert.Equal("李四", (await manager.ConfirmAsync(pending.Id)).ConfirmedBy);
    }

    [Fact]
    public async Task 只改状态不丢来源原文()
    {
        using var host = new GuanfuTestHost();
        var memory = new MemoryService(host.Db, host.Clock);
        var project = await host.Projects.CreateAsync("观复");
        var entry = await memory.ProposeAsync(project.Id, "发布前要验收", "发布前跑一遍验收脚本。",
            evidence: "报错：验收脚本红了（第 3 步）", agentId: "codex");

        // 确认、收起都只是改状态：当前那一版的「选中的来源原文」得留着
        await memory.ConfirmAsync(entry.Id, "lanxin");
        Assert.Equal("报错：验收脚本红了（第 3 步）", (await memory.GetAsync(entry.Id)).Current.SourceExcerpt);

        await memory.RetireAsync(entry.Id, "lanxin");
        Assert.Equal("报错：验收脚本红了（第 3 步）", (await memory.GetAsync(entry.Id)).Current.SourceExcerpt);

        await memory.RestoreAsync(entry.Id, "lanxin");
        Assert.Equal("报错：验收脚本红了（第 3 步）", (await memory.GetAsync(entry.Id)).Current.SourceExcerpt);

        // 人另给了证据就按新的来
        await memory.ReviseAsync(entry.Id, new MemoryEditInput(Body: "发布前跑验收脚本和端到端。", SourceExcerpt: "新的凭据"), "lanxin");
        Assert.Equal("新的凭据", (await memory.GetAsync(entry.Id)).Current.SourceExcerpt);
    }

    [Fact]
    public async Task 上下文索引里_被引用的旧条目不遮住_还有没带上的()
    {
        using var host = new GuanfuTestHost();
        var memory = new MemoryService(host.Db, host.Clock);
        var project = await host.Projects.CreateAsync("观复");
        var task = await host.Tasks.CreateAsync(project.Id, "接手的活");
        var basis = await memory.CreateAsync(project.Id, Text("当时的依据", "当时的依据。"), "lanxin");
        await memory.ReferenceAsync(task.Id, basis.Id, by: "agent-a");
        for (var number = 1; number <= 5; number++)
        {
            await memory.CreateAsync(project.Id, Text($"还在用的第 {number} 条", $"第 {number} 条的正文。"), "lanxin");
        }

        // 依据后来收起了：索引里有它（旧任务要还原），但「还有没带上的」得按实际带走的使用中条目算
        await memory.RetireAsync(basis.Id, "lanxin");
        var index = await memory.ContextIndexAsync(project.Id, task.Id, maxEntries: 5);
        Assert.Equal(5, index.Items.Count);
        Assert.Equal("已收起", index.Items[0].CurrentStatus);
        Assert.Equal(5, index.Total);
        Assert.True(index.Truncated);

        // 放得下的时候就不报「还有」
        var roomy = await memory.ContextIndexAsync(project.Id, task.Id, maxEntries: 6);
        Assert.Equal(6, roomy.Items.Count);
        Assert.False(roomy.Truncated);
    }

    [Fact]
    public async Task 保存撞上唯一索引_给的是能看懂的话_不是数据库异常()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("观复");
        var entry = await new MemoryService(host.Db, host.Clock)
            .ProposeAsync(project.Id, "发布前要验收", "发布前跑一遍验收脚本。", agentId: "codex");

        // 两个请求同时确认同一条：唯一索引（条目 + 版本号）拦下后进来的那个 —— 不能漏成 500
        var memory = new MemoryService(
            host.Db.FailSave(1, new DbUpdateException("UNIQUE constraint failed: memory_versions.EntryId, memory_versions.Number")),
            host.Clock);

        var error = await Assert.ThrowsAsync<GuanfuException>(() => memory.ConfirmAsync(entry.Id, "lanxin"));
        Assert.Contains("没存上", error.Message);
        Assert.Equal("Pending", (await new MemoryService(host.Db, host.Clock).GetAsync(entry.Id)).Entry.Status);
    }

    [Fact]
    public async Task 候选分页_总数是全量_翻页不重不漏()
    {
        using var host = new GuanfuTestHost();
        var memory = new MemoryService(host.Db, host.Clock);
        var project = await host.Projects.CreateAsync("观复");
        var entry = await memory.CreateAsync(project.Id, Text("标题", "原结论"), "lanxin");
        for (var i = 0; i < 5; i++)
        {
            await memory.SuggestRevisionAsync(entry.Id, $"新结论 {i}");
        }

        var (firstPage, total) = await memory.ListCandidatesAsync(project.Id, offset: 0, limit: 2);
        Assert.Equal(5, total);
        Assert.Equal(2, firstPage.Count);

        var (secondPage, secondTotal) = await memory.ListCandidatesAsync(project.Id, offset: 2, limit: 2);
        Assert.Equal(5, secondTotal);
        Assert.Equal(2, secondPage.Count);
        Assert.Empty(firstPage.Select(c => c.Id).Intersect(secondPage.Select(c => c.Id)));

        Assert.Single((await memory.ListCandidatesAsync(project.Id, offset: 4, limit: 2)).Items);

        // 翻过头：空页，但总数还是全量 —— 界面靠它知道「还有没处理的」，不会以为全清完了
        var (beyond, beyondTotal) = await memory.ListCandidatesAsync(project.Id, offset: 10, limit: 2);
        Assert.Empty(beyond);
        Assert.Equal(5, beyondTotal);
    }

    [Fact]
    public async Task 按标识取条目_不论状态_别的项目的取不到()
    {
        using var host = new GuanfuTestHost();
        var memory = new MemoryService(host.Db, host.Clock);
        var project = await host.Projects.CreateAsync("观复");
        var other = await host.Projects.CreateAsync("别的项目");

        var active = await memory.CreateAsync(project.Id, Text("使用中的", "正文", scope: "只在测试时"), "lanxin");
        var pending = await memory.ProposeAsync(project.Id, "待确认的", "正文", agentId: "codex");
        var retired = await memory.CreateAsync(project.Id, Text("收起来的", "正文"), "lanxin");
        await memory.RetireAsync(retired.Id, "lanxin");
        var foreign = await memory.CreateAsync(other.Id, Text("别的项目的", "正文"), "lanxin");

        var got = await memory.GetManyAsync(project.Id, [active.Id, pending.Id, retired.Id, foreign.Id, Guid.NewGuid()]);
        var byId = got.ToDictionary(e => e.Id);

        // 默认的列表只给使用中的；这里要的是「这几条现在是什么样」，待确认的、收起来的都要给
        Assert.Equal(3, got.Count);
        Assert.Equal("只在测试时", byId[active.Id].Scope);
        Assert.Equal("Pending", byId[pending.Id].Status);
        Assert.Equal("Retired", byId[retired.Id].Status);

        // 别的项目的标识给过来就当没有：界面上不跨项目取记忆
        Assert.False(byId.ContainsKey(foreign.Id));
        Assert.Empty(await memory.GetManyAsync(project.Id, []));
    }

    [Fact]
    public void 记忆的三张表没有影子外键()
    {
        using var db = new GuanfuDbContext(
            new DbContextOptionsBuilder<GuanfuDbContext>().UseSqlite("Data Source=:memory:").Options);

        // 所属关系在这里都不设导航、两侧写全 —— 少写一侧 EF 会按约定另造一条带影子外键的关系（规约表上出过）
        foreach (var type in new[] { typeof(MemoryEntry), typeof(MemoryVersion), typeof(MemoryCandidate) })
        {
            var entity = db.Model.FindEntityType(type)!;
            Assert.Empty(entity.GetProperties().Where(p => p.IsShadowProperty()));
        }

        Assert.Equal(3, db.Model.FindEntityType(typeof(MemoryEntry))!.GetForeignKeys().Count());
        Assert.Single(db.Model.FindEntityType(typeof(MemoryVersion))!.GetForeignKeys());
        Assert.Single(db.Model.FindEntityType(typeof(MemoryCandidate))!.GetForeignKeys());
        Assert.Equal("memory_entries", db.Model.FindEntityType(typeof(MemoryEntry))!.GetTableName());
    }
}
