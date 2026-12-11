using System.Text.Json;
using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;
using Guanfu.Mcp;
using Microsoft.EntityFrameworkCore;

namespace Guanfu.Tests;

/// <summary>
/// 项目记忆的工具面：agent 只能读与提议，结果形状在失败时也不变。
/// </summary>
public sealed class MemoryMcpToolsTests
{
    private static readonly string SourceRoot = Path.Combine(Path.GetTempPath(), "wb-memory-mcp-source");

    [Fact]
    public async Task 同步来源_只能本机发起_只认人确认过的来源_结果只带计数()
    {
        using var host = new GuanfuTestHost();
        var files = new SourceFiles();
        files.Texts["MEMORY.md"] = "- [一条](note.md) — 说明\n";
        files.Texts["note.md"] = "验收前先备份。\n";
        var sources = new MemorySourceService(host.Db, host.Clock, files, new MemorySourceAuthorization("token"));
        var project = await host.Projects.CreateAsync("观复");
        var preview = await sources.PreviewAsync(project.Id, MemorySourceTool.Claude, SourceRoot, MemorySourceScope.None);
        var source = (await sources.ImportAsync(project.Id, MemorySourceTool.Claude, SourceRoot, MemorySourceScope.None, preview.Fingerprint,
            [preview.Fragments[0].Key], "lanxin")).Source;
        var tools = new MemoryMcpTools(new MemoryService(host.Db, host.Clock), sources: sources, localFiles: new LocalCall(true));

        // 远程调用：来源目录在运行观复的机器上，让它去读读到的是别处
        var remote = await new MemoryMcpTools(sources: sources, localFiles: new LocalCall(false)).SyncAsync(source.Id);
        Assert.False(remote.Ok);
        Assert.Contains("本机", remote.Error);
        Assert.Equal([], remote.Warnings);
        Assert.Null(remote.Sync);

        Assert.Contains("sourceId", (await tools.SyncAsync(null)).Error);
        Assert.Contains("记忆来源 未找到", (await tools.SyncAsync(Guid.NewGuid())).Error);

        var result = await tools.SyncAsync(source.Id, "codex");
        Assert.True(result.Ok);
        Assert.Equal(1, result.Sync!.Unchanged);
        Assert.Equal("codex", result.Source!.LastSync!.By);
        Assert.Equal([], result.Warnings);

        // 拿着别的项目的会话不能让这个来源去读盘
        var elsewhere = await host.Projects.CreateAsync("别处");
        var bound = new MemoryMcpTools(sources: sources, projects: new BoundResolver(elsewhere.Id), localFiles: new LocalCall(true));
        var reads = files.Reads;
        Assert.Contains("不一致", (await bound.SyncAsync(source.Id)).Error);
        Assert.Equal(reads, files.Reads);
    }

    [Fact]
    public async Task 提议失败时清单字段是空数组不是null()
    {
        using var host = new GuanfuTestHost();
        var memory = new MemoryService(host.Db, host.Clock);
        var project = await host.Projects.CreateAsync("观复");
        var tools = new MemoryMcpTools(memory);

        var failed = await tools.ProposeAsync(project.Id, title: "发布前要验收", body: "发布前跑一遍验收脚本。", type: "认不出的类型");

        Assert.False(failed.Ok);
        Assert.NotNull(failed.ConflictsWith);
        Assert.Empty(failed.ConflictsWith!);
    }

    [Fact]
    public async Task 引用记忆_挂在活上_同一条不重复记_提议时带出要比较的条目()
    {
        using var host = new GuanfuTestHost();
        var memory = new MemoryService(host.Db, host.Clock);
        var project = await host.Projects.CreateAsync("观复");
        var task = await host.Tasks.CreateAsync(project.Id, "接手的活");
        var entry = await memory.CreateAsync(project.Id, new MemoryEditInput(Title: "发布前要验收", Body: "发布前跑一遍验收脚本。"), "lanxin");
        var tools = new MemoryMcpTools(memory, projects: new BoundResolver(project.Id));

        Assert.Contains("memoryId", (await tools.ReferenceAsync(null, task.Id)).Error);
        var first = await tools.ReferenceAsync(entry.Id, task.Id, reason: "上次没验收才回滚", agentId: "codex");
        Assert.True(first.Ok);
        Assert.Equal(1, first.Reference!.Version);
        Assert.Equal("codex", first.Reference.By);
        Assert.Contains("就是当前版", first.Message);

        // 同一方重复引用不重复记
        Assert.Equal(first.Reference.Id, (await tools.ReferenceAsync(entry.Id, task.Id, agentId: "codex")).Reference!.Id);

        // 会话没挂任务、也没给 taskId：说明要给什么
        Assert.Contains("taskId", (await tools.ReferenceAsync(entry.Id)).Error);
        Assert.Equal(1, await host.Db.MemoryReferences.CountAsync());

        // 提议一条跟使用中的那条同名的：两条都留着，结果里带出要比较的
        var proposal = await tools.ProposeAsync(project.Id, title: "发布前要验收", body: "发布前不用验收。", agentId: "codex");
        Assert.True(proposal.Ok);
        var conflict = Assert.Single(proposal.ConflictsWith!);
        Assert.Equal(entry.Id, conflict.OtherId);
        Assert.Equal(MemoryService.SameTitleBasis, conflict.Basis);
        Assert.Equal("Active", (await memory.GetAsync(entry.Id)).Entry.Status);
    }

    [Fact]
    public async Task 读正文带得出处_只有相对位置_没有本机绝对路径()
    {
        using var host = new GuanfuTestHost();
        var files = new SourceFiles();
        files.Texts["MEMORY.md"] = "- [一条](note.md) — 说明\n";
        files.Texts["note.md"] = "验收前先备份。\n";
        var sources = new MemorySourceService(host.Db, host.Clock, files, new MemorySourceAuthorization("token"));
        var project = await host.Projects.CreateAsync("观复");
        var preview = await sources.PreviewAsync(project.Id, MemorySourceTool.Claude, SourceRoot, MemorySourceScope.None);
        await sources.ImportAsync(project.Id, MemorySourceTool.Claude, SourceRoot, MemorySourceScope.None, preview.Fingerprint,
            [preview.Fragments[0].Key], "lanxin");
        var entry = await host.Db.MemoryEntries.AsNoTracking().SingleAsync(item => item.ProjectId == project.Id);
        var memory = new MemoryService(host.Db, host.Clock);
        var tools = new MemoryMcpTools(memory, projects: new BoundResolver(project.Id));

        var result = await tools.GetAsync(entry.Id);

        Assert.True(result.Ok);
        Assert.Equal("验收前先备份。", result.Page!.Text);
        var source = Assert.Single(result.Page.Sources!);
        Assert.Equal("Claude Code 记忆", source.Tool);
        Assert.Equal("note.md", source.File);
        Assert.False(string.IsNullOrWhiteSpace(result.Page.SourceExcerpt));
        // 来源根目录（本机绝对路径）不随工具出去
        Assert.DoesNotContain(Path.GetFileName(SourceRoot), JsonSerializer.Serialize(result.Page));

        // Codex 的节标题可能包含工作目录。迁移后的逻辑出处保留文件和节名，目录不会跟着带走。
        await host.Db.MemorySourceLinks.Where(link => link.EntryId == entry.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(link => link.RootKey, "")
                .SetProperty(link => link.Fragment, "/Users/test/workbench › 发布步骤"));
        var packed = await tools.GetAsync(entry.Id);
        var logicalSource = Assert.Single(packed.Page!.Sources!);
        Assert.Equal(("记忆包", "note.md"), (logicalSource.File, logicalSource.RelativePath));
        Assert.EndsWith(" › 发布步骤", logicalSource.Fragment);
        Assert.DoesNotContain("/Users/test", logicalSource.Fragment);
        await memory.ConfirmAsync(entry.Id, "lanxin");
        var package = await new MemoryPackageService(host.Db, host.Clock).ExportAsync(project.Id);
        var packaged = Assert.Single(Assert.Single(MemoryPackageFormat.Read(package.Package).Entries).Links);
        Assert.Equal(logicalSource.Fragment, packaged.Fragment);
        Assert.Equal((entry.Origin, entry.OriginAuthor), (packed.Page.Origin, packed.Page.OriginAuthor));
        Assert.Equal((await memory.GetAsync(entry.Id, packed.Page.VersionId)).Selected.SourceTime, packed.Page.SourceTime);
    }

    private sealed class LocalCall(bool isLocal) : ILocalFileAccess
    {
        public bool IsLocalCaller => isLocal;

        public Task<LocalFileRead> OpenAsync(string path, CancellationToken cancellationToken = default) =>
            Task.FromResult(LocalFileRead.Failed("测试里不读文件。"));
    }

    private sealed class SourceFiles : IMemorySourceFiles
    {
        public Dictionary<string, string> Texts { get; } = new(StringComparer.Ordinal);

        public int Reads { get; private set; }

        public string? ResolveDirectory(string path) => path;

        public MemorySourceListing List(string root, int maxDepth, int maxFiles) =>
            new(Texts.Select(pair => new MemorySourceFileInfo(pair.Key, pair.Value.Length, null)).ToList(), []);

        public string ReadText(string root, string relativePath)
        {
            Reads++;
            return Texts[relativePath];
        }
    }

    /// <summary>会话绑在另一个项目上的作用域解析：显式传的项目跟会话对不上就拒。</summary>
    private sealed class BoundResolver(Guid sessionProject) : IProjectScopeResolver
    {
        public Task<ProjectScope> ResolveAsync(Guid? explicitProjectId, CancellationToken cancellationToken = default)
        {
            if (explicitProjectId is { } id && id != sessionProject)
            {
                throw new GuanfuException("本次调用指定的项目与会话绑定的项目不一致。");
            }

            return Task.FromResult(new ProjectScope(sessionProject, "会话项目", null, null, "agent"));
        }

        public async Task<ProjectScope?> ResolveOrNullAsync(
            Guid? explicitProjectId, CancellationToken cancellationToken = default) =>
            await ResolveAsync(explicitProjectId, cancellationToken);
    }

    [Fact]
    public async Task 列不出来时清单是空数组而不是null()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("观复");
        var tools = new MemoryMcpTools(new MemoryService(host.Db, host.Clock));

        var result = await tools.ListAsync(project.Id, status: "乱写");

        Assert.False(result.Ok);
        Assert.Contains("认不出的状态", result.Error);
        Assert.NotNull(result.Items);
        Assert.Empty(result.Items);
        Assert.Null(result.NextOffset);
    }

    [Fact]
    public async Task 默认只列使用中_按偏移翻页()
    {
        using var host = new GuanfuTestHost();
        var memory = new MemoryService(host.Db, host.Clock);
        var project = await host.Projects.CreateAsync("观复");
        var tools = new MemoryMcpTools(memory);
        await memory.CreateAsync(project.Id, new MemoryEditInput(Title: "甲", Body: "做法甲", Kind: MemoryKind.Practice), "lanxin");
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        await memory.CreateAsync(project.Id, new MemoryEditInput(Title: "乙", Body: "坑乙", Kind: MemoryKind.Pitfall), "lanxin");
        await memory.ProposeAsync(project.Id, "丙", "待确认的");

        var all = await tools.ListAsync(project.Id);
        Assert.True(all.Ok);
        Assert.Equal(2, all.Total);
        Assert.Equal(["乙", "甲"], all.Items.Select(i => i.Title));
        Assert.Null(all.NextOffset);

        var first = await tools.ListAsync(project.Id, limit: 1);
        Assert.Equal("乙", Assert.Single(first.Items).Title);
        Assert.Equal(1, first.NextOffset);

        var rest = await tools.ListAsync(project.Id, limit: 1, offset: first.NextOffset!.Value);
        Assert.Equal("甲", Assert.Single(rest.Items).Title);
        Assert.Null(rest.NextOffset);

        // 状态认枚举名也认中文；类型同理
        Assert.Equal("丙", Assert.Single((await tools.ListAsync(project.Id, status: "待确认")).Items).Title);
        Assert.Equal("乙", Assert.Single((await tools.ListAsync(project.Id, type: "坑")).Items).Title);
        Assert.Equal(3, (await tools.ListAsync(project.Id, status: "all")).Total);
        Assert.Equal("乙", Assert.Single((await tools.ListAsync(project.Id, query: "坑乙")).Items).Title);

        var badType = await tools.ListAsync(project.Id, type: "乱写");
        Assert.False(badType.Ok);
        Assert.Contains("认不出的类型", badType.Error);
    }

    [Fact]
    public async Task 不给条目也不给游标时说清要读哪条()
    {
        using var host = new GuanfuTestHost();
        var tools = new MemoryMcpTools(new MemoryService(host.Db, host.Clock));

        var result = await tools.GetAsync();

        Assert.False(result.Ok);
        Assert.Contains("memoryId", result.Error);
        Assert.Null(result.Page);
    }

    [Fact]
    public async Task 只带游标续读也认得出是哪一条()
    {
        using var host = new GuanfuTestHost();
        var memory = new MemoryService(host.Db, host.Clock);
        var project = await host.Projects.CreateAsync("观复");
        var tools = new MemoryMcpTools(memory);
        var created = await memory.CreateAsync(project.Id,
            new MemoryEditInput(Title: "长文", Body: new string('长', MemoryService.ReadPageSize + 5)), "lanxin");

        var first = await tools.GetAsync(created.Id);
        Assert.True(first.Ok);
        Assert.Equal(MemoryService.ReadPageSize, first.Page!.Text.Length);
        Assert.NotNull(first.Page.NextCursor);

        var next = await tools.GetAsync(cursor: first.Page.NextCursor);

        Assert.True(next.Ok);
        Assert.Equal(created.Id, next.Page!.EntryId);
        Assert.Equal(new string('长', 5), next.Page.Text);
        Assert.Null(next.Page.NextCursor);
    }

    [Fact]
    public async Task 提议落成待确认_结果里说明还没生效()
    {
        using var host = new GuanfuTestHost();
        var memory = new MemoryService(host.Db, host.Clock);
        var project = await host.Projects.CreateAsync("观复");
        var tools = new MemoryMcpTools(memory);

        var result = await tools.ProposeAsync(project.Id, title: "CLI 是用户主动删的",
            body: "只保留 Web 与 HTTP MCP 两个入口。", type: "决策", agentId: "codex");

        Assert.True(result.Ok);
        Assert.False(result.Duplicate);
        Assert.Equal("Pending", result.Memory!.Status);
        Assert.Contains("待确认", result.Message);
        var again = await tools.ProposeAsync(project.Id, title: "CLI 是用户主动删的",
            body: "只保留 Web 与 HTTP MCP 两个入口。", type: "决策", agentId: "codex");
        // 还在待确认时重提也要说破是重提 —— 不然 agent 以为自己又交了一份
        Assert.Equal(result.Memory.Id, again.Memory!.Id);
        Assert.True(again.Duplicate);
        Assert.Contains("已经提过", again.Message);

        await memory.ConfirmAsync(result.Memory.Id, "lanxin");
        var retry = await tools.ProposeAsync(project.Id, title: "CLI 是用户主动删的",
            body: "只保留 Web 与 HTTP MCP 两个入口。", type: "决策", agentId: "codex");
        Assert.True(retry.Duplicate);
        Assert.Equal("Active", retry.Memory!.Status);
        Assert.Contains("使用中", retry.Message);

        var missing = await tools.ProposeAsync(project.Id, title: "只有标题");
        Assert.False(missing.Ok);
        Assert.Contains("正文", missing.Error);
    }

    [Fact]
    public async Task 给了memoryId就是建议修订那一条()
    {
        using var host = new GuanfuTestHost();
        var memory = new MemoryService(host.Db, host.Clock);
        var project = await host.Projects.CreateAsync("观复");
        var tools = new MemoryMcpTools(memory);
        var created = await memory.CreateAsync(project.Id, new MemoryEditInput(Title: "标题", Body: "原结论"), "lanxin");

        var result = await tools.ProposeAsync(memoryId: created.Id, body: "新结论", evidence: "实测", agentId: "codex");

        Assert.True(result.Ok);
        Assert.Null(result.Memory);
        Assert.Equal("原结论", (await memory.GetAsync(created.Id)).Current.Body);
        Assert.Equal("新结论", result.Candidate!.Body);
        Assert.Contains("等人裁决", result.Message);
        Assert.False(result.Duplicate);

        // 同一份建议重提：还是那一条候选，并说明是重提
        var repeated = await tools.ProposeAsync(memoryId: created.Id, body: "新结论", evidence: "实测", agentId: "codex");
        Assert.Equal(result.Candidate!.Id, repeated.Candidate!.Id);
        Assert.True(repeated.Duplicate);
        Assert.Contains("已经提过", repeated.Message);

        var mismatch = await tools.ProposeAsync(memoryId: created.Id, projectId: Guid.NewGuid(), body: "新结论");
        Assert.False(mismatch.Ok);
        Assert.Contains("对不上", mismatch.Error);
    }

    [Fact]
    public async Task 会话绑在别的项目时读不到这条记忆()
    {
        using var host = new GuanfuTestHost();
        var memory = new MemoryService(host.Db, host.Clock);
        var project = await host.Projects.CreateAsync("观复");
        var elsewhere = await host.Projects.CreateAsync("别处");
        var created = await memory.CreateAsync(project.Id, new MemoryEditInput(Title: "标题", Body: "正文"), "lanxin");
        var tools = new MemoryMcpTools(memory, new BoundResolver(elsewhere.Id));

        var read = await tools.GetAsync(created.Id);
        Assert.False(read.Ok);
        Assert.Contains("不一致", read.Error);

        var propose = await tools.ProposeAsync(memoryId: created.Id, body: "改");
        Assert.False(propose.Ok);
        Assert.Contains("不一致", propose.Error);
        Assert.Equal("正文", (await memory.GetAsync(created.Id)).Current.Body);
    }

    [Fact]
    public async Task 凭证看不见的项目里记忆也读不到()
    {
        using var host = new GuanfuTestHost();
        var memory = new MemoryService(host.Db, host.Clock);
        var project = await host.Projects.CreateAsync("观复");
        var created = await memory.CreateAsync(project.Id, new MemoryEditInput(Title: "标题", Body: "正文"), "lanxin");

        // 中央的凭证范围校验按参数名认资源：memoryId / versionId 都要能反查出它实际属于哪个项目
        var resolver = new ProjectScopeResolver(host.Db, new NarrowCredential(project.Id));
        var authorization = new McpProjectAuthorization(host.Db, new NarrowCredential(project.Id), resolver);

        await authorization.EnsureAllowedAsync("guanfu_get_memory", Args(("memoryId", created.Id)), default);
        await authorization.EnsureAllowedAsync("guanfu_get_memory", Args(("versionId", created.VersionId)), default);

        var denied = await Assert.ThrowsAsync<GuanfuException>(() =>
            authorization.EnsureAllowedAsync("guanfu_get_memory", Args(("memoryId", Guid.NewGuid())), default));
        Assert.Contains("无权访问", denied.Message);
    }

    private static Dictionary<string, JsonElement> Args(params (string Name, Guid Value)[] pairs) =>
        pairs.ToDictionary(p => p.Name, p => JsonSerializer.SerializeToElement(p.Value));

    /// <summary>只看得到一个项目的凭证（没有会话）。</summary>
    private sealed class NarrowCredential(Guid project) : IAgentSessionAccessor
    {
        public Task<AgentSessionDto?> CurrentAsync(CancellationToken cancellationToken = default) => Task.FromResult<AgentSessionDto?>(null);

        public string? CurrentAgentId => "agent";

        public CredentialIdentity CurrentCredential { get; } =
            new(CredentialKind.Agent, "agent", [project], "fingerprint");

        public string? CurrentMcpSessionId => null;
    }
}

/// <summary>审计里的记忆正文：只留长度与摘要值。</summary>
public sealed class MemoryAuditTests
{
    private static Dictionary<string, JsonElement> Args(params (string Name, string Value)[] pairs) =>
        pairs.ToDictionary(p => p.Name, p => JsonSerializer.SerializeToElement(p.Value));

    [Fact]
    public void 记忆的正文证据搜索词只留长度与摘要值()
    {
        var arguments = Args(
            ("title", "CLI 是用户主动删的"),
            ("body", "只保留 Web 与 HTTP MCP 两个入口。"),
            ("evidence", "/Users/someone/私密项目/报错.txt"),
            ("summary", "一句话摘要"),
            ("scope", "只适用于本仓库"),
            ("taskId", Guid.NewGuid().ToString()));

        var json = ToolCallRecorder.Redact("guanfu_propose_memory", arguments);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal("CLI 是用户主动删的", root.GetProperty("title").GetString());
        foreach (var name in new[] { "body", "evidence", "summary", "scope" })
        {
            var trimmed = root.GetProperty(name);
            Assert.Equal(JsonValueKind.Object, trimmed.ValueKind);
            Assert.Equal(arguments[name].GetString()!.Length, trimmed.GetProperty("chars").GetInt32());
            Assert.Equal(MemoryRules.Hash(arguments[name].GetString()!)[..16], trimmed.GetProperty("sha256").GetString());
        }

        // 原文一个字都不在审计里
        Assert.DoesNotContain("HTTP MCP", json);
        Assert.DoesNotContain("私密项目", json);

        // 别的工具同名参数照旧原样记；搜索词同理只留摘要值
        var elsewhere = ToolCallRecorder.Redact("guanfu_update_artifact", Args(("body", "原样记")));
        Assert.Contains("原样记", elsewhere);
        var search = ToolCallRecorder.Redact("guanfu_list_memories", Args(("query", "客户甲的密钥")));
        Assert.DoesNotContain("客户甲", search);
        Assert.Contains("sha256", search);
    }
}
