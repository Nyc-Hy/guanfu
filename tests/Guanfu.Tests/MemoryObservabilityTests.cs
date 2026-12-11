using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;
using Microsoft.EntityFrameworkCore;

namespace Guanfu.Tests;

/// <summary>
/// 记忆的观测：读取记录只记观复自己说得清的事（某次响应里带出去了哪一项 / 哪一段），
/// 任务对版本的显式引用让接手的人先看到当时的依据，两条说法相近时都留着由人比较。
/// </summary>
public sealed class MemoryObservabilityTests
{
    private const string Body = "合并前先跑一遍验收脚本，红了就别合。";

    private static MemoryEditInput Text(string title, string body) => new(Title: title, Body: body);

    [Fact]
    public async Task 读取记录_只有走工具的读才记_清单与正文都只记实际返回的()
    {
        using var host = new GuanfuTestHost();
        var plain = new MemoryService(host.Db, host.Clock);
        var project = await host.Projects.CreateAsync("观复");
        var first = await plain.CreateAsync(project.Id, Text("第一条", Body), "lanxin");
        await plain.CreateAsync(project.Id, Text("第二条", "第二条的正文。"), "lanxin");
        await plain.CreateAsync(project.Id, Text("第三条", "第三条的正文。"), "lanxin");

        // 界面 / REST 的读（没有「当前工具」）：不记
        await plain.ListAsync(project.Id);
        await plain.ReadAsync(first.Id);
        Assert.Equal(0, await host.Db.MemoryReadRecords.CountAsync());

        // agent 走工具翻清单：只记这一页里实际返回的项
        var agent = new MemoryService(
            host.Db, host.Clock, toolCall: new ToolCall("guanfu_list_memories"), agentSessions: new HeaderAgent("codex-agent"));
        var (page1, total) = await agent.ListAsync(project.Id, limit: 2);
        Assert.Equal(3, total);
        Assert.Equal(2, await host.Db.MemoryReadRecords.CountAsync());
        var (page2, _) = await agent.ListAsync(project.Id, offset: 2, limit: 2);
        Assert.Single(page2);
        var listed = await host.Db.MemoryReadRecords.AsNoTracking().ToListAsync();
        Assert.Equal(3, listed.Count);
        Assert.Equal(page1.Concat(page2).Select(item => item.Id).Order(), listed.Select(row => row.EntryId).Order());
        Assert.All(listed, row =>
        {
            Assert.Equal(MemoryReadForm.Index, row.Form);
            Assert.Equal(MemoryReadOutcome.Returned, row.Outcome);
            Assert.Equal("guanfu_list_memories", row.Tool);
            Assert.Equal("codex-agent", row.AgentId);
            Assert.Equal("codex-agent", row.CallerName);
            Assert.Equal(0, row.Chars);
            Assert.Equal(0, row.Chars);
        });

        // 位置记的是这一页的起点：翻页只记录本页结果
        Assert.Equal([0, 0, 2], listed.Select(row => row.Offset).Order().ToList());

        // 读正文：一段一笔，记的是哪一版、从第几个码点起、多长
        var reader = new MemoryService(host.Db, host.Clock, toolCall: new ToolCall("guanfu_get_memory"));
        var page = await reader.ReadAsync(first.Id, maxChars: 10);
        var record = Assert.Single(await host.Db.MemoryReadRecords.AsNoTracking().Where(row => row.Form == MemoryReadForm.Body).ToListAsync());
        Assert.Equal(page.VersionId, record.VersionId);
        Assert.Equal(1, record.Version);
        Assert.Equal(0, record.Offset);
        Assert.Equal(10, record.Chars);

        var rest = await reader.ReadAsync(first.Id, cursor: page.NextCursor);
        Assert.Null(rest.NextCursor);
        var pages = await host.Db.MemoryReadRecords.AsNoTracking().Where(row => row.Form == MemoryReadForm.Body).ToListAsync();
        Assert.Contains(pages, row => row.Offset == 10 && row.Chars == MemoryRules.CountCodePoints(rest.Text));

        // 没读成、中途断开：各记各的，不会混成「已返回」
        await Assert.ThrowsAsync<GuanfuException>(() => reader.ReadAsync(first.Id, cursor: "不是游标"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => reader.ReadAsync(first.Id, cancellationToken: new CancellationToken(canceled: true)));
        var reads = await reader.ListReadsAsync(first.Id);
        Assert.Equal(
            // 清单里带过它一次（第一页）、正文两段、没读成一次、断开一次
            new[] { "Cancelled", "Failed", "Returned", "Returned", "Returned" },
            reads.Select(item => item.Outcome).OrderBy(name => name, StringComparer.Ordinal).ToList());
        Assert.Contains(reads, item => item.Outcome == "Failed" && item.Chars == 0);
        Assert.Contains(reads, item => item.Outcome == "Cancelled" && item.Chars == 0);
        Assert.Equal(2, reads.Count(item => item.Outcome == "Returned" && item.Form == "Body"));
        // 哪个工具读的照实记：正文那几笔都是 guanfu_get_memory，清单那一笔是 guanfu_list_memories
        Assert.All(reads.Where(item => item.Form == "Body"), item => Assert.Equal("guanfu_get_memory", item.Tool));
        Assert.Equal("guanfu_list_memories", Assert.Single(reads, item => item.Form == "Index").Tool);

        // 保留期到了就清；没到的不动
        await reader.CleanupReadsAsync(host.Clock.UtcNow.AddDays(-1));
        Assert.Equal(7, await host.Db.MemoryReadRecords.CountAsync());
        await reader.CleanupReadsAsync(host.Clock.UtcNow.AddDays(1));
        Assert.Equal(0, await host.Db.MemoryReadRecords.CountAsync());
    }

    [Fact]
    public async Task 认不出是谁读的_不冒认成人或agent()
    {
        using var host = new GuanfuTestHost();
        var anonymous = new MemoryService(host.Db, host.Clock, toolCall: new ToolCall("guanfu_get_memory"));
        var project = await host.Projects.CreateAsync("观复");
        var entry = await anonymous.CreateAsync(project.Id, Text("一条", Body), "lanxin");

        await anonymous.ReadAsync(entry.Id);

        var read = Assert.Single(await anonymous.ListReadsAsync(entry.Id));
        Assert.Null(read.Caller);
        Assert.Null(read.AgentId);
        Assert.Null(read.TaskId);
    }

    [Fact]
    public async Task 单人形态下免钥匙的本机身份不当调用方_agent是谁以请求头为准()
    {
        using var host = new GuanfuTestHost();
        var local = new CredentialIdentity(CredentialKind.Member, "local", [], "local");
        var reader = new MemoryService(host.Db, host.Clock, toolCall: new ToolCall("guanfu_get_memory"),
            agentSessions: new HeaderAgent("claude-agent", local));
        var project = await host.Projects.CreateAsync("观复");
        var entry = await reader.CreateAsync(project.Id, Text("一条", Body), "lanxin");

        await reader.ReadAsync(entry.Id);

        var read = Assert.Single(await reader.ListReadsAsync(entry.Id));
        Assert.Equal("claude-agent", read.Caller);

        // 连请求头都没有：认不出就是认不出，不冒成本人
        var anonymous = new MemoryService(host.Db, host.Clock, toolCall: new ToolCall("guanfu_get_memory"),
            agentSessions: new HeaderAgent(null, local));
        await anonymous.ReadAsync(entry.Id);
        var reads = await anonymous.ListReadsAsync(entry.Id);
        Assert.Contains(reads, item => item.Caller is null && item.AgentId is null);

        // 真正的成员凭证：agent 名后面带上背后的人
        var member = new CredentialIdentity(CredentialKind.Member, "zhang", [], "fingerprint", Guid.NewGuid(), MemberRole.Member, "小张");
        var named = new MemoryService(host.Db, host.Clock, toolCall: new ToolCall("guanfu_get_memory"),
            agentSessions: new HeaderAgent("codex-agent", member));
        await named.ReadAsync(entry.Id);
        Assert.Contains(await named.ListReadsAsync(entry.Id), item => item.Caller == "codex-agent（小张）");
    }

    [Fact]
    public async Task 显式引用_接手的人先看到_改过要注明_收起了也还原得了当时那一版()
    {
        using var host = new GuanfuTestHost();
        var memory = new MemoryService(host.Db, host.Clock);
        var project = await host.Projects.CreateAsync("观复");
        var task = await host.Tasks.CreateAsync(project.Id, "接手的活");
        var entry = await memory.CreateAsync(project.Id, Text("发布前要验收", "发布前跑一遍验收脚本。"), "lanxin");
        var basis = entry.VersionId;

        var reference = await memory.ReferenceAsync(task.Id, entry.Id, reason: "上次就是没验收才回滚", by: "agent-a");
        Assert.Equal(basis, reference.VersionId);
        Assert.True(reference.IsCurrent);
        Assert.Equal("agent-a", reference.By);

        // 同一方重复引用不重复记
        Assert.Equal(reference.Id, (await memory.ReferenceAsync(task.Id, entry.Id, by: "agent-a")).Id);

        // 接手的人取上下文：引用过的排在最前，哪怕是别处置顶过的
        var pinned = await memory.CreateAsync(project.Id, Text("置顶的", "置顶的那一条。"), "lanxin");
        await memory.SetPinnedAsync(pinned.Id, true, "lanxin");
        var index = (await memory.ContextIndexAsync(project.Id, task.Id)).Items;
        Assert.Equal(entry.Id, index[0].Id);
        Assert.Equal(basis, index[0].ReferencedVersionId);
        Assert.False(index[0].HasNewerVersion);
        Assert.Equal("上次就是没验收才回滚", index[0].Reason);
        Assert.Equal(pinned.Id, index[1].Id);

        // 条目后来改了：索引注明有新版本，当时那一版仍读得回
        var revised = await memory.ReviseAsync(entry.Id, new MemoryEditInput(Body: "发布前跑验收脚本和端到端。"), "lanxin");
        var item = (await memory.ContextIndexAsync(project.Id, task.Id)).Items[0];
        Assert.Equal(revised.VersionId, item.VersionId);
        Assert.Equal(basis, item.ReferencedVersionId);
        Assert.True(item.HasNewerVersion);
        Assert.Equal("发布前跑一遍验收脚本。", (await memory.ReadAsync(entry.Id, versionId: basis)).Text);

        // 收起了也还原得了：标上现在的状态；恢复之后不再带状态
        await memory.RetireAsync(entry.Id, "lanxin");
        Assert.Equal("已收起", (await memory.ContextIndexAsync(project.Id, task.Id)).Items[0].CurrentStatus);
        await memory.RestoreAsync(entry.Id, "lanxin");
        Assert.Null((await memory.ContextIndexAsync(project.Id, task.Id)).Items[0].CurrentStatus);

        // 引用进这个活的流水；详情里列得出谁引用过
        var events = await host.Db.StatusEvents.AsNoTracking()
            .Where(e => e.TaskId == task.Id && e.EventType == TaskEventTypes.MemoryReferenced).ToListAsync();
        var logged = Assert.Single(events);
        Assert.Contains("第 1 版", logged.Note);
        Assert.Contains("上次就是没验收才回滚", logged.Payload);
        var listed = Assert.Single((await memory.GetAsync(entry.Id)).References!);
        Assert.Equal(reference.Id, listed.Id);
        Assert.False(listed.IsCurrent);

        // 记忆必须是同一个项目的；版本必须真属于这一条
        var other = await host.Projects.CreateAsync("别处");
        var elsewhere = await host.Tasks.CreateAsync(other.Id, "别处的活");
        await Assert.ThrowsAsync<GuanfuException>(() => memory.ReferenceAsync(elsewhere.Id, entry.Id, by: "agent-a"));
        await Assert.ThrowsAsync<NotFoundException>(() => memory.ReferenceAsync(task.Id, entry.Id, Guid.NewGuid(), by: "agent-a"));

        // 清读取明细不碰引用；撤引用要人点头，撤了再引用是新的一笔
        await memory.CleanupReadsAsync(DateTimeOffset.UtcNow.AddDays(365));
        Assert.Equal(1, await host.Db.MemoryReferences.CountAsync());
        var removed = await memory.UnreferenceAsync(reference.Id, "lanxin");
        Assert.Equal(reference.Id, removed.Id);
        Assert.Empty(await memory.ListReferencesAsync(entryId: entry.Id));
        var again = await memory.ReferenceAsync(task.Id, entry.Id, reason: "还要用", by: "agent-a");
        Assert.NotEqual(reference.Id, again.Id);
        Assert.Single(await host.Db.StatusEvents.AsNoTracking()
            .Where(e => e.TaskId == task.Id && e.EventType == TaskEventTypes.MemoryUnreferenced).ToListAsync());
    }

    [Fact]
    public async Task 同名不同结论与文字相近_两条都留着_只提示由人比较()
    {
        using var host = new GuanfuTestHost();
        var memory = new MemoryService(host.Db, host.Clock);
        var project = await host.Projects.CreateAsync("观复");
        var active = await memory.CreateAsync(project.Id, Text("合并前先验收", Body), "lanxin");
        var sameTitle = await memory.ProposeAsync(project.Id, "合并前先验收！", "合并前不用验收，直接合。", agentId: "agent-a");
        var near = await memory.ProposeAsync(project.Id, "合并之前的检查", "合并前先跑一遍验收脚本和端到端，红了就别合。", agentId: "agent-b");
        var same = await memory.CreateAsync(project.Id, Text("另一条一模一样的", Body), "lanxin");
        var retired = await memory.CreateAsync(project.Id, Text("合并前先验收", "合并前只跑单测。"), "lanxin");
        await memory.RetireAsync(retired.Id, "lanxin");

        var conflicts = await memory.ConflictsAsync(project.Id, [sameTitle.Id, near.Id, same.Id, retired.Id]);

        Assert.Equal(MemoryService.SameTitleBasis,
            Assert.Single(conflicts, c => c.EntryId == sameTitle.Id && c.OtherId == active.Id).Basis);
        Assert.Equal(MemoryService.SimilarTextBasis,
            Assert.Single(conflicts, c => c.EntryId == near.Id && c.OtherId == active.Id).Basis);
        // 同一份内容不算两种说法；收起来的不算「另一个说法」
        Assert.DoesNotContain(conflicts, c => c.OtherId == retired.Id);
        Assert.DoesNotContain(conflicts, c => c.EntryId == same.Id && c.OtherId == active.Id);
        Assert.Equal("Active", conflicts.First(c => c.OtherId == active.Id).OtherStatus);

        // 两条都还在：提示归提示，观复不替人判哪条对
        Assert.Equal("Pending", (await memory.GetAsync(sameTitle.Id)).Entry.Status);
        Assert.Equal("Active", (await memory.GetAsync(active.Id)).Entry.Status);
    }

    [Fact]
    public async Task 读取明细只给看得见的活_别人的不露身份()
    {
        using var host = new GuanfuTestHost();
        var memory = new MemoryService(host.Db, host.Clock);
        var project = await host.Projects.CreateAsync("观复");
        var entry = await memory.CreateAsync(project.Id, Text("一条", Body), "lanxin");
        var zhang = Guid.NewGuid();
        var li = Guid.NewGuid();
        var mine = await host.Tasks.CreateAsync(project.Id, "小张的活");
        var theirs = await host.Tasks.CreateAsync(project.Id, "李四的活");
        host.Db.Members.AddRange(
            new Member { Id = zhang, UserName = "zhang", UserNameNormalized = "zhang", DisplayName = "小张" },
            new Member { Id = li, UserName = "li", UserNameNormalized = "li", DisplayName = "李四", Role = MemberRole.Admin });
        await host.Db.SaveChangesAsync();
        foreach (var (task, owner) in new[] { (mine, zhang), (theirs, li) })
        {
            await host.Db.Tasks.Where(t => t.Id == task.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(t => t.AssigneeMemberId, owner));
        }

        var records = new[]
        {
            Read(entry, mine.Id, "agent-a", zhang),
            Read(entry, theirs.Id, "agent-b", li),
            Read(entry, null, "agent-b", li),
            Read(entry, null, "agent-a", zhang),
        };
        host.Db.MemoryReadRecords.AddRange(records);
        await host.Db.SaveChangesAsync();

        // 普通成员：看得见的活上的明细连身份一起给；看不见的活不露；不挂在活上的只给本人看身份
        var member = new MemoryService(host.Db, host.Clock,
            member: new FixedScope(new MemberScope(zhang, "zhang", "小张", MemberRole.Member)));
        var visible = await member.ListReadsAsync(entry.Id);
        Assert.Equal(3, visible.Count);
        Assert.DoesNotContain(visible, read => read.TaskId == theirs.Id);
        Assert.Equal("agent-a", Assert.Single(visible, read => read.TaskId == mine.Id).Caller);
        Assert.Equal("agent-a", Assert.Single(visible, read => read.TaskId is null && read.Caller is not null).Caller);
        Assert.All(visible.Where(read => read.TaskId is null && read.Caller is null), read => Assert.Null(read.AgentId));

        // 管理员、单人形态：全看得到
        var admin = new MemoryService(host.Db, host.Clock,
            member: new FixedScope(new MemberScope(li, "li", "李四", MemberRole.Admin)));
        Assert.Equal(4, (await admin.ListReadsAsync(entry.Id)).Count(read => read.Caller is not null));
        Assert.Equal(4, (await memory.ListReadsAsync(entry.Id)).Count(read => read.Caller is not null));
    }

    private static MemoryReadRecord Read(MemoryEntryDto entry, Guid? taskId, string agent, Guid member) => new()
    {
        ProjectId = entry.ProjectId,
        EntryId = entry.Id,
        VersionId = entry.VersionId,
        Version = entry.Version,
        TaskId = taskId,
        Form = MemoryReadForm.Index,
        Outcome = MemoryReadOutcome.Returned,
        Tool = "guanfu_list_memories",
        AgentId = agent,
        MemberId = member,
        CallerName = agent,
        At = DateTimeOffset.UtcNow,
    };

    [Fact]
    public async Task 按活取上下文_读取记录算在那个活头上_不拿会话正持有的顶替()
    {
        using var host = new GuanfuTestHost();
        var plain = new MemoryService(host.Db, host.Clock);
        var project = await host.Projects.CreateAsync("观复");
        var claimed = await host.Tasks.CreateAsync(project.Id, "会话上挂着的活");
        var asked = await host.Tasks.CreateAsync(project.Id, "来取上下文的活");
        await plain.CreateAsync(project.Id, Text("一条", Body), "lanxin");

        // 无状态客户端不带会话：显式给了活，读取记录就是那个活
        var stateless = new MemoryService(host.Db, host.Clock, toolCall: new ToolCall("guanfu_get_context"),
            agentSessions: new HeaderAgent("codex-agent"));
        await stateless.ContextIndexAsync(project.Id, asked.Id);
        Assert.Equal(asked.Id, (await host.Db.MemoryReadRecords.AsNoTracking().SingleAsync()).TaskId);

        // 会话上挂着另一个活：也不能记到它头上
        await host.Db.MemoryReadRecords.ExecuteDeleteAsync();
        var holding = new MemoryService(host.Db, host.Clock, toolCall: new ToolCall("guanfu_get_context"),
            agentSessions: new ClaimedAgent("codex-agent", project.Id, claimed.Id));
        await holding.ContextIndexAsync(project.Id, asked.Id);
        Assert.Equal(asked.Id, (await host.Db.MemoryReadRecords.AsNoTracking().SingleAsync()).TaskId);

        // 没说是为哪个活取的：才算会话正持有的那个
        await host.Db.MemoryReadRecords.ExecuteDeleteAsync();
        await holding.ContextIndexAsync(project.Id);
        Assert.Equal(claimed.Id, (await host.Db.MemoryReadRecords.AsNoTracking().SingleAsync()).TaskId);
    }

    private sealed class ToolCall(string name) : ICurrentToolCall
    {
        public string? ToolName => name;
    }

    private sealed class HeaderAgent(string? agentId, CredentialIdentity? credential = null) : IAgentSessionAccessor
    {
        public string? CurrentAgentId => agentId;

        public CredentialIdentity? CurrentCredential => credential;

        public string? CurrentMcpSessionId => null;

        public Task<AgentSessionDto?> CurrentAsync(CancellationToken cancellationToken = default) => Task.FromResult<AgentSessionDto?>(null);
    }

    /// <summary>会话上挂着任务的 agent（认领过某个活）。</summary>
    private sealed class ClaimedAgent(string agentId, Guid projectId, Guid taskId) : IAgentSessionAccessor
    {
        public string? CurrentAgentId => agentId;

        public CredentialIdentity? CurrentCredential => null;

        public string? CurrentMcpSessionId => null;

        public Task<AgentSessionDto?> CurrentAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<AgentSessionDto?>(new AgentSessionDto(
                Guid.NewGuid(), projectId, "观复", taskId, null, agentId, "/repo", null,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));
    }

    private sealed class FixedScope(MemberScope? scope) : ICurrentMemberScope
    {
        public MemberScope? Current => scope;
    }

    [Fact]
    public void 标题归一化_连续空白压成一个空格_只差空格的不算同名()
    {
        Assert.Equal(MemoryRules.NormalizeTitle("发布  前   要验收"), MemoryRules.NormalizeTitle("发布 前 要验收"));
        Assert.NotEqual(MemoryRules.NormalizeTitle("发布 前"), MemoryRules.NormalizeTitle("发布前"));
    }
}
