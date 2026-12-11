using System.Text;
using Guanfu.Application;
using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;
using Guanfu.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Guanfu.Tests;

/// <summary>
/// 原生记忆的来源：预览不落库、收录要人确认并签下本机授权、同步不动人的结论、跨项目的片段各归各、
/// 换位置 / 换机器 / 范围变了都要重新确认。
///
/// 样本与 <see cref="MemorySourceAdaptersTests"/> 同一套：两个项目（Alpha、Beta）各自绑了仓库，Codex 的摘要目录里混着两边的内容。
/// </summary>
public class MemorySourceServiceTests
{
    // 只交给内存文件适配器，使用当前平台的盘符与分隔符。
    private static readonly string FixtureRoot = Path.Combine(Path.GetPathRoot(AppContext.BaseDirectory)!, "guanfu-memory-tests");
    private static readonly string Alpha = Path.Combine(FixtureRoot, "repos", "alpha");
    private static readonly string Beta = Path.Combine(FixtureRoot, "repos", "beta");
    private static readonly string Store = Path.Combine(FixtureRoot, "codex", "memories");
    private static readonly string ClaudeRoot = Path.Combine(FixtureRoot, "claude", "memory");

    private static MemorySourceService Service(GuanfuTestHost host, FakeFiles files, string token = "local-token", ICurrentMemberScope? member = null) =>
        new(host.Db, host.Clock, files, new MemorySourceAuthorization(token), member);

    [Fact]
    public async Task 预览不落库_默认只勾线索落在本项目的片段()
    {
        using var host = new GuanfuTestHost();
        var (alpha, _) = await BindProjectsAsync(host);
        var files = CodexStore();
        var service = Service(host, files);

        var preview = await service.PreviewAsync(alpha.Id, MemorySourceTool.Codex, Store, MemorySourceScope.None);

        Assert.True(preview.Complete);
        Assert.Equal("Summaries, Rollouts", preview.Scope);
        // 范围按工具算：Claude 才有的那一类不算
        Assert.Equal(MemorySourceScope.Summaries,
            MemorySourceService.NormalizeScope(MemorySourceTool.Codex, MemorySourceScope.Summaries | MemorySourceScope.Index));

        var mine = Assert.Single(preview.Fragments, fragment => fragment.Title == "Alpha 项目");
        Assert.True(mine.Ticked);
        Assert.Equal("像是在这个项目的仓库里得出的", mine.Note);
        var theirs = Assert.Single(preview.Fragments, fragment => fragment.Title == "Beta 项目");
        Assert.False(theirs.Ticked);
        Assert.Contains("像是「Beta」的", theirs.Note);
        var personal = Assert.Single(preview.Fragments, fragment => fragment.Title == "User Profile");
        Assert.False(personal.Ticked);
        Assert.Equal("个人 / 通用", personal.Note);

        // 预览只是看：一样都没写进库
        Assert.Equal(0, await host.Db.MemorySources.CountAsync());
        Assert.Equal(0, await host.Db.MemoryEntries.CountAsync());
        Assert.Equal(0, await host.Db.MemorySourceLinks.CountAsync());
    }

    [Fact]
    public async Task 收录_落成待确认并签下本机授权()
    {
        using var host = new GuanfuTestHost();
        var (alpha, _) = await BindProjectsAsync(host);
        var files = CodexStore();
        var service = Service(host, files);

        var preview = await service.PreviewAsync(alpha.Id, MemorySourceTool.Codex, Store, MemorySourceScope.None);
        var result = await service.ImportAsync(alpha.Id, MemorySourceTool.Codex, Store, MemorySourceScope.None,
            preview.Fingerprint, preview.Fragments.Where(fragment => fragment.Ticked).Select(fragment => fragment.Key).ToList(), "lanxin");

        Assert.Null(result.Error);
        // Alpha 那一节 + 摘要里的那一条 + rollout 的两节；Beta 与个人的都没进来
        Assert.Equal(4, result.Sync!.Added);
        Assert.Equal("Ready", result.Source.State);
        Assert.Equal("lanxin", result.Source.AuthorizedBy);
        Assert.Equal(4, result.Source.Entries);

        var entries = await host.Db.MemoryEntries.AsNoTracking().ToListAsync();
        Assert.Equal(4, entries.Count);
        Assert.All(entries, entry =>
        {
            Assert.Equal(alpha.Id, entry.ProjectId);
            Assert.Equal(MemoryStatus.Pending, entry.Status);
            Assert.Equal(MemoryRules.CodexOrigin, entry.Origin);
        });
        var version = await host.Db.MemoryVersions.AsNoTracking().SingleAsync(item => item.EntryId == entries[0].Id && item.Number == 1);
        Assert.NotNull(version.SourceExcerpt);
        Assert.Contains("Codex 记忆", version.Note);

        // 默认读法看不到待确认的；显式要待确认的才列出来，来源写明是 Codex 记忆
        var memory = new MemoryService(host.Db, host.Clock);
        Assert.Equal(0, (await memory.ListAsync(alpha.Id)).Total);
        var pending = await memory.ListAsync(alpha.Id, status: MemoryStatus.Pending);
        Assert.Equal(4, pending.Total);
        Assert.Equal("Codex 记忆", UiText.MemoryOrigin(pending.Items[0].Origin, pending.Items[0].OriginAuthor));

        // 相对路径、不存在的目录都不收，并说清原因
        Assert.Contains("绝对路径", (await Assert.ThrowsAsync<GuanfuException>(() =>
            service.PreviewAsync(alpha.Id, MemorySourceTool.Codex, "memories", MemorySourceScope.None))).Message);
        files.Missing = true;
        Assert.Contains("不存在或读不了", (await Assert.ThrowsAsync<GuanfuException>(() =>
            service.PreviewAsync(alpha.Id, MemorySourceTool.Codex, Store, MemorySourceScope.None))).Message);
        files.Missing = false;
    }

    [Fact]
    public async Task 归属证据是软链那条路_字面比不上就解析一次再比()
    {
        using var host = new GuanfuTestHost();
        var (alpha, _) = await BindProjectsAsync(host);
        var files = new FakeFiles();
        var alias = Path.Combine(FixtureRoot, "link-to-alpha", "work");
        files.Files["memory_summary.md"] =
            $"## What's in Memory\n\n### {alias} — 甲\n\n- 在软链那条路上得出的做法。\n";
        // 绑定键是解析之后的；agent 记下的目录是人进去时走的那条软链
        files.Aliases[alias] = Path.Combine(Alpha, "work");
        var service = Service(host, files);

        var preview = await service.PreviewAsync(alpha.Id, MemorySourceTool.Codex, Store, MemorySourceScope.None);

        var fragment = Assert.Single(preview.Fragments);
        Assert.True(fragment.Ticked);
        Assert.Equal("像是在这个项目的仓库里得出的", fragment.Note);
    }

    [Fact]
    public async Task 来源目录写成带波浪线的_显示与记下的都是展开后的完整路径()
    {
        using var host = new GuanfuTestHost();
        var (alpha, _) = await BindProjectsAsync(host);
        var files = new FakeFiles();
        files.Files["MEMORY.md"] = "# Task Group: 一条\n\n- 只是一句话。\n";
        var service = Service(host, files);

        var preview = await service.PreviewAsync(alpha.Id, MemorySourceTool.Codex, "~/.codex/memories", MemorySourceScope.None);

        var expanded = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "memories"));
        Assert.Equal(expanded, preview.RootPath);
        Assert.Equal(1, preview.Total);

        var result = await service.ImportAsync(alpha.Id, MemorySourceTool.Codex, "~/.codex/memories", MemorySourceScope.None,
            preview.Fingerprint, [preview.Fragments[0].Key], "lanxin");
        Assert.Equal(expanded, result.Source.RootPath);
        Assert.Equal(expanded, Assert.Single(await service.ListAsync(alpha.Id)).RootPath);
    }

    [Fact]
    public async Task 同步_来源没变不打扰_变了落成候选_人的结论不被盖掉()
    {
        using var host = new GuanfuTestHost();
        var (alpha, _) = await BindProjectsAsync(host);
        var files = CodexStore();
        var service = Service(host, files);
        var memory = new MemoryService(host.Db, host.Clock);
        var source = await ImportTickedAsync(service, alpha.Id);

        var quiet = await service.SyncAsync(source.Id, "codex");
        Assert.Equal(4, quiet.Sync!.Unchanged);
        Assert.Equal(0, quiet.Sync.Added + quiet.Sync.Changed);

        var entry = await host.Db.MemoryEntries.SingleAsync(item => item.Title == "Alpha 项目");
        await memory.ConfirmAsync(entry.Id, "lanxin");
        await memory.ReviseAsync(entry.Id, new MemoryEditInput(Body: "人改过的结论。"), "lanxin");

        // 来源没变：人的修改不被打扰
        quiet = await service.SyncAsync(source.Id);
        Assert.Equal(4, quiet.Sync!.Unchanged);
        Assert.Equal("人改过的结论。", (await memory.GetAsync(entry.Id)).Current.Body);

        // 来源变了：只落成候选，条目照旧是人改过的那一版
        files.Files["memory_summary.md"] = ReplaceSection(files.Files["memory_summary.md"], "Alpha 项目", "Alpha 的登录改版：续期挪到了网关。");
        var changed = await service.SyncAsync(source.Id);
        Assert.Equal(1, changed.Sync!.Changed);
        Assert.Equal(3, changed.Sync.Unchanged);
        Assert.Equal("人改过的结论。", (await memory.GetAsync(entry.Id)).Current.Body);

        var candidate = await host.Db.MemoryCandidates.AsNoTracking().SingleAsync();
        Assert.Equal(MemoryCandidateKind.SourceUpdate, candidate.Kind);
        Assert.Equal("Alpha 的登录改版：续期挪到了网关。", candidate.Body);
        Assert.NotNull(candidate.SourceLinkId);
        Assert.Equal("Codex 记忆", candidate.SubmittedBy);
        Assert.Equal("来源有更新", UiText.MemoryCandidateKindLabel(candidate.Kind));

        // 原文不再变：不重复提
        Assert.Equal(4, (await service.SyncAsync(source.Id)).Sync!.Unchanged);
        Assert.Equal(1, await host.Db.MemoryCandidates.CountAsync());

        // 忽略的是来源的这一版：原文还是这一版就不再打扰
        var link = await host.Db.MemorySourceLinks.SingleAsync(item => item.Id == candidate.SourceLinkId);
        await memory.DecideCandidateAsync(candidate.Id, accept: false, "lanxin");
        await host.Db.Entry(link).ReloadAsync();
        Assert.Equal(candidate.SourceHash, link.IgnoredHash);
        var ignored = await service.SyncAsync(source.Id);
        Assert.Equal(4, ignored.Sync!.Unchanged);
        Assert.Equal("人改过的结论。", (await memory.GetAsync(entry.Id)).Current.Body);
        Assert.Empty((await memory.ListCandidatesAsync(alpha.Id)).Items);
    }

    [Fact]
    public async Task 采纳来源更新_条目换成新原文_之后人的修改又不被打扰()
    {
        using var host = new GuanfuTestHost();
        var (alpha, _) = await BindProjectsAsync(host);
        var files = CodexStore();
        var service = Service(host, files);
        var memory = new MemoryService(host.Db, host.Clock);
        var source = await ImportTickedAsync(service, alpha.Id);
        var entry = await host.Db.MemoryEntries.SingleAsync(item => item.Title == "Alpha 项目");
        await memory.ConfirmAsync(entry.Id, "lanxin");

        files.Files["memory_summary.md"] = ReplaceSection(files.Files["memory_summary.md"], "Alpha 项目", "Alpha 的登录改版：续期挪到了网关。");
        await service.SyncAsync(source.Id);
        var candidate = await host.Db.MemoryCandidates.AsNoTracking().SingleAsync();

        await memory.DecideCandidateAsync(candidate.Id, accept: true, who: "lanxin");

        var detail = await memory.GetAsync(entry.Id);
        // 收录是第 1 版、确认第 2 版、采纳是第 3 版
        Assert.Equal(3, detail.Current.Number);
        Assert.Equal("Alpha 的登录改版：续期挪到了网关。", detail.Current.Body);
        Assert.Equal("Alpha 的登录改版：续期挪到了网关。", detail.Current.SourceExcerpt);
        var link = await host.Db.MemorySourceLinks.AsNoTracking().SingleAsync(item => item.Id == candidate.SourceLinkId);
        Assert.Equal(candidate.SourceHash, link.CapturedHash);
        Assert.Null(link.IgnoredHash);

        // 采纳之后人再改结论：来源没再变，就不该再提候选
        await memory.ReviseAsync(entry.Id, new MemoryEditInput(Body: "网关之外的补充说明。"), "lanxin");
        var after = await service.SyncAsync(source.Id);
        Assert.Equal(4, after.Sync!.Unchanged);
        Assert.Equal("网关之外的补充说明。", (await memory.GetAsync(entry.Id)).Current.Body);
    }

    [Fact]
    public async Task 同一段话在新旧两个目录各出现一次_只建一条_出处两条()
    {
        using var host = new GuanfuTestHost();
        var (alpha, _) = await BindProjectsAsync(host);
        var files = CodexStore();
        var service = Service(host, files);
        var source = await ImportTickedAsync(service, alpha.Id);

        // 桌面端迁移期双写：新目录里同一段话（同样的写法）又出现一遍
        var v2 = Path.Combine(FixtureRoot, "codex", "memories_v2");
        files.Files["summary.md"] = "Alpha 的登录改版：token 续期。\n";

        var preview = await service.PreviewAsync(alpha.Id, MemorySourceTool.Codex, v2, MemorySourceScope.OtherNotes);
        var again = Assert.Single(preview.Fragments);
        Assert.False(again.Ticked);
        var result = await service.ImportAsync(alpha.Id, MemorySourceTool.Codex, v2, MemorySourceScope.OtherNotes,
            preview.Fingerprint, [again.Key], "lanxin");

        Assert.Equal(1, result.Sync!.Duplicate);
        Assert.Equal(0, result.Sync.Added);
        Assert.Equal(4, await host.Db.MemoryEntries.CountAsync());
        var links = await host.Db.MemorySourceLinks.AsNoTracking().Where(item => item.SourceId == source.Id).ToListAsync();
        Assert.Equal(4, links.Count);
        Assert.Equal(5, await host.Db.MemorySourceLinks.CountAsync());
        Assert.Equal(2, await host.Db.MemorySources.CountAsync());
    }

    [Fact]
    public async Task 片段归了Alpha之后_Beta的同步跳过它_人明确要就另建一条()
    {
        using var host = new GuanfuTestHost();
        var (alpha, beta) = await BindProjectsAsync(host);
        var files = CodexStore();
        var service = Service(host, files);
        await ImportTickedAsync(service, alpha.Id);

        // Beta 的项目里看同一个目录：归了 Alpha 的那几段默认不勾，并说明原因
        var preview = await service.PreviewAsync(beta.Id, MemorySourceTool.Codex, Store, MemorySourceScope.None);
        var theirs = Assert.Single(preview.Fragments, fragment => fragment.Title == "Alpha 项目");
        Assert.False(theirs.Ticked);
        Assert.Contains("已经归了「Alpha」", theirs.Note);
        Assert.True(Assert.Single(preview.Fragments, fragment => fragment.Title == "Beta 项目").Ticked);

        var betaSource = await ImportTickedAsync(service, beta.Id);
        // Beta 那一节 + Beta 的会话摘要
        Assert.Equal(2, await host.Db.MemoryEntries.CountAsync(item => item.ProjectId == beta.Id));

        // 后来 Alpha 又多了一段：Beta 的同步不收它（线索指向 Alpha），Alpha 的同步才收
        files.Files["memory_summary.md"] += Section("What's in Memory", $"### {Alpha}/tools — Alpha 的工具", "工具脚本的坑。");
        var skipped = await service.SyncAsync(betaSource.Id);
        Assert.Equal(0, skipped.Sync!.Added);
        Assert.Equal(0, await host.Db.MemoryEntries.CountAsync(item => item.ProjectId == beta.Id && item.Title == "Alpha 的工具"));

        var alphaSource = await host.Db.MemorySources.AsNoTracking().SingleAsync(item => item.ProjectId == alpha.Id);
        var taken = await service.SyncAsync(alphaSource.Id);
        Assert.Equal(1, taken.Sync!.Added);

        // 人明确要把这一段也用在 Beta：另建一条，两边各自独立
        preview = await service.PreviewAsync(beta.Id, MemorySourceTool.Codex, Store, MemorySourceScope.None);
        var wanted = Assert.Single(preview.Fragments, fragment => fragment.Title == "Alpha 的工具");
        Assert.Contains("已经归了「Alpha」", wanted.Note);
        await service.ImportAsync(beta.Id, MemorySourceTool.Codex, Store, MemorySourceScope.None, preview.Fingerprint, [wanted.Key], "lanxin");

        Assert.Equal(1, await host.Db.MemoryEntries.CountAsync(item => item.ProjectId == beta.Id && item.Title == "Alpha 的工具"));
        Assert.Equal(1, await host.Db.MemoryEntries.CountAsync(item => item.ProjectId == alpha.Id && item.Title == "Alpha 的工具"));
    }

    [Fact]
    public async Task 目录不在了_换了位置_换了机器_范围变了_各自要重新确认()
    {
        using var host = new GuanfuTestHost();
        var (alpha, _) = await BindProjectsAsync(host);
        var files = CodexStore();
        var service = Service(host, files);
        var source = await ImportTickedAsync(service, alpha.Id);

        // 目录不在了：暂时不可用，但不算授权失效 —— 目录回来就好
        files.Missing = true;
        var gone = await service.SyncAsync(source.Id);
        Assert.Null(gone.Sync);
        Assert.Contains("不在了", gone.Error);
        Assert.Equal("Unavailable", gone.Source.State);
        files.Missing = false;
        Assert.Equal("Ready", (await service.SyncAsync(source.Id)).Source.State);

        // 根目录被软链重新指向（解析出来的真实路径变了）：要重新确认，不读文件
        files.Redirect = Path.Combine(FixtureRoot, "elsewhere", "memories");
        files.Reads = 0;
        var moved = await service.SyncAsync(source.Id);
        Assert.Equal("NeedsReauth", moved.Source.State);
        Assert.Contains("重新确认", moved.Source.StateHint);
        Assert.Equal(0, files.Reads);
        files.Redirect = null;

        // 换了机器（或重置了人工凭证）：路径字符串一样，签名对不上
        var otherMachine = Service(host, files, token: "another-machine-token");
        var foreign = await otherMachine.SyncAsync(source.Id);
        Assert.Equal("NeedsReauth", foreign.Source.State);
        Assert.Contains("这台机器", foreign.Source.StateHint);
        Assert.Equal(0, files.Reads);

        // 读取范围变了：拿旧指纹来确认不行，要重新预览
        var old = await service.PreviewAsync(alpha.Id, MemorySourceTool.Codex, Store, MemorySourceScope.None);
        await Assert.ThrowsAsync<GuanfuException>(() => service.ImportAsync(alpha.Id, MemorySourceTool.Codex, Store,
            MemorySourceScope.Summaries | MemorySourceScope.RawNotes, old.Fingerprint, ["memory_summary.md#User Profile"], "lanxin"));

        // 在新机器上重新预览并确认：授权签回这台机器
        var fresh = await otherMachine.PreviewAsync(alpha.Id, MemorySourceTool.Codex, Store,
            MemorySourceScope.Summaries | MemorySourceScope.RawNotes);
        // 收过的那几段默认不再勾；这里显式选一段（个人画像那段默认不勾），等于在新机器上重新确认这个来源。
        // 人明确选了的，不受「线索不在这个项目」的限制。
        var reconfirmed = await otherMachine.ImportAsync(alpha.Id, MemorySourceTool.Codex, Store,
            MemorySourceScope.Summaries | MemorySourceScope.RawNotes, fresh.Fingerprint,
            [fresh.Fragments[0].Key], "lanxin");
        Assert.Equal(1, reconfirmed.Sync!.Added);
        Assert.Equal("User Profile", (await host.Db.MemoryEntries.AsNoTracking().SingleAsync(item => item.Title == "User Profile")).Title);
        Assert.Equal("Ready", reconfirmed.Source.State);
        Assert.Equal("Summaries, RawNotes", reconfirmed.Source.Scope);
        Assert.Equal("Ready", (await otherMachine.SyncAsync(source.Id)).Source.State);
    }

    [Fact]
    public async Task 换了机器_重新确认只重签授权_不收片段()
    {
        using var host = new GuanfuTestHost();
        var (alpha, _) = await BindProjectsAsync(host);
        var files = CodexStore();
        var source = await ImportTickedAsync(Service(host, files), alpha.Id);
        var entries = await host.Db.MemoryEntries.CountAsync(item => item.ProjectId == alpha.Id);
        var links = await host.Db.MemorySourceLinks.CountAsync();

        // 换了机器：路径字符串一样，签名对不上
        var otherMachine = Service(host, files, token: "another-machine-token");
        Assert.Equal("NeedsReauth", (await otherMachine.SyncAsync(source.Id)).Source.State);

        // 收过的片段在预览里默认不再勾 —— 一个都不勾就没法借「收录」重新确认，所以单有一个动作
        var fresh = await otherMachine.PreviewAsync(alpha.Id, MemorySourceTool.Codex, Store, MemorySourceScope.None);
        Assert.Equal(0, fresh.Fragments.Count(fragment => fragment.Ticked));

        // 带着范围不同的预览指纹来确认：不行；普通成员也确认不了
        var narrowed = await otherMachine.PreviewAsync(alpha.Id, MemorySourceTool.Codex, Store, MemorySourceScope.Summaries);
        await Assert.ThrowsAsync<GuanfuException>(() => otherMachine.ReconfirmAsync(source.Id, Store, narrowed.Fingerprint, "lanxin"));
        var member = Service(host, files, token: "another-machine-token",
            member: new FixedScope(new MemberScope(Guid.NewGuid(), "u1", "小张", MemberRole.Member)));
        await Assert.ThrowsAsync<GuanfuException>(() => member.ReconfirmAsync(source.Id, Store, fresh.Fingerprint));

        var confirmed = await otherMachine.ReconfirmAsync(source.Id, Store, fresh.Fingerprint, "lanxin");
        Assert.Equal("Ready", confirmed.State);
        Assert.Equal("lanxin", confirmed.AuthorizedBy);
        Assert.Equal((entries, links), (await host.Db.MemoryEntries.CountAsync(item => item.ProjectId == alpha.Id),
            await host.Db.MemorySourceLinks.CountAsync()));

        var synced = await otherMachine.SyncAsync(source.Id);
        Assert.Equal((0, 0, 4), (synced.Sync!.Added, synced.Sync.Changed, synced.Sync.Unchanged));

        // 目录换了位置（软链重新指向）：确认之后出处跟着搬过去，同步还认得收过的那几段，不当成新的
        files.Redirect = Path.Combine(FixtureRoot, "elsewhere", "memories");
        Assert.Equal("NeedsReauth", (await otherMachine.SyncAsync(source.Id)).Source.State);
        var moved = await otherMachine.PreviewAsync(alpha.Id, MemorySourceTool.Codex, Store, MemorySourceScope.None);
        Assert.Equal("Ready", (await otherMachine.ReconfirmAsync(source.Id, Store, moved.Fingerprint, "lanxin")).State);
        var afterMove = await otherMachine.SyncAsync(source.Id);
        Assert.Equal((0, 0, 4), (afterMove.Sync!.Added, afterMove.Sync.Changed, afterMove.Sync.Unchanged));
        Assert.Equal((entries, links), (await host.Db.MemoryEntries.CountAsync(item => item.ProjectId == alpha.Id),
            await host.Db.MemorySourceLinks.CountAsync()));

        // 目录又回到原来的位置：同样要重新确认（位置变了就是变了，不猜）
        files.Redirect = null;
        Assert.Equal("NeedsReauth", (await otherMachine.SyncAsync(source.Id)).Source.State);
    }

    [Fact]
    public async Task 不完整扫描不把没见到的文件当成消失_完整扫描才标()
    {
        using var host = new GuanfuTestHost();
        var (alpha, _) = await BindProjectsAsync(host);
        var files = CodexStore();
        var service = Service(host, files);
        var source = await ImportTickedAsync(service, alpha.Id);

        Assert.Equal(0, source.MissingFiles);
        var removed = files.Files.Keys.First(path => path.StartsWith("rollout_summaries/") && path.Contains("b_task"));
        files.Files.Remove(removed);

        // 有目录读不了：这次列举不完整，没见到的文件不算消失
        files.ListErrors = ["locked：权限不足"];
        var partial = await service.SyncAsync(source.Id);
        Assert.False(partial.Sync!.Complete);
        Assert.Equal(0, partial.Source.MissingFiles);

        files.ListErrors = [];
        var whole = await service.SyncAsync(source.Id);
        Assert.True(whole.Sync!.Complete);
        Assert.Equal(1, whole.Source.MissingFiles);
        // 文件消失与经验过时是两件事：已收录的版本照常可读
        Assert.Equal(4, await host.Db.MemoryEntries.CountAsync());
        Assert.All(await host.Db.MemoryEntries.AsNoTracking().ToListAsync(), entry => Assert.Equal(MemoryStatus.Pending, entry.Status));

        files.Files["rollout_summaries/2026-12-05T10-00-00-bBb2-b_task.md"] = $"cwd: {Beta}\n\n# Beta 登录改版\n\ntoken 续期。\n";
        Assert.Equal(0, (await service.SyncAsync(source.Id)).Source.MissingFiles);
    }

    [Fact]
    public async Task 待确认与收起的条目_来源变了也不打扰_收起的内容不换个位置再冒出来()
    {
        using var host = new GuanfuTestHost();
        var (alpha, _) = await BindProjectsAsync(host);
        var files = CodexStore();
        var service = Service(host, files);
        var memory = new MemoryService(host.Db, host.Clock);
        var source = await ImportTickedAsync(service, alpha.Id);
        var entry = await host.Db.MemoryEntries.SingleAsync(item => item.Title == "Alpha 项目");

        // 还没确认：来源变了也不提候选（提了也采纳不了）
        files.Files["memory_summary.md"] = ReplaceSection(files.Files["memory_summary.md"], "Alpha 项目", "续期挪到了网关。");
        var pending = await service.SyncAsync(source.Id);
        Assert.Equal(0, pending.Sync!.Changed);
        Assert.Equal(0, await host.Db.MemoryCandidates.CountAsync());

        // 确认之后下一次同步才提出来；不采纳、直接把条目收起
        await memory.ConfirmAsync(entry.Id, "lanxin");
        Assert.Equal(1, (await service.SyncAsync(source.Id)).Sync!.Changed);
        await memory.RetireAsync(entry.Id, "lanxin");
        files.Files["memory_summary.md"] = ReplaceSection(files.Files["memory_summary.md"], "Alpha 项目", "续期又挪回了前端。");
        var retired = await service.SyncAsync(source.Id);
        Assert.Equal(0, retired.Sync!.Changed);
        Assert.Empty((await memory.ListCandidatesAsync(alpha.Id)).Items);

        // 收起来的那份原文换个文件再出现：不重新建一条
        files.Files["memory_summary.md"] += Section("What's in Memory", $"### {Alpha}/again — 又一遍", "Alpha 的登录改版：token 续期。");
        var again = await service.SyncAsync(source.Id);
        Assert.Equal(0, again.Sync!.Added);
        Assert.Equal(0, await host.Db.MemoryEntries.CountAsync(item => item.Title == "又一遍"));
    }

    [Fact]
    public async Task Claude单仓库目录_默认全选_个人偏好不勾_新主题文件随同步进来()
    {
        using var host = new GuanfuTestHost();
        var (alpha, _) = await BindProjectsAsync(host);
        var files = new FakeFiles();
        files.Files["MEMORY.md"] = string.Join('\n', new[]
        {
            "- [提交的做法](commit.md) — 开分支再合并",
            "- [个人口味](prefs.md) — 喜欢深色主题",
            "- 只在索引里的一条：验收前先备份",
        });
        files.Files["commit.md"] = "---\nname: commit\ndescription: 开分支再合并\nmetadata:\n  type: feedback\n---\n开分支、分提交、等 CI。\n";
        files.Files["prefs.md"] = "---\nname: prefs\ntype: user\n---\n喜欢深色主题。\n";
        var service = Service(host, files);

        var preview = await service.PreviewAsync(alpha.Id, MemorySourceTool.Claude, ClaudeRoot, MemorySourceScope.None);
        Assert.Equal("Index, Topics", preview.Scope);
        Assert.Equal(3, preview.Total);
        Assert.Equal(2, preview.Ticked);
        Assert.False(Assert.Single(preview.Fragments, fragment => fragment.File == "prefs.md").Ticked);
        var source = await ImportTickedAsync(service, alpha.Id, MemorySourceTool.Claude, ClaudeRoot);

        var entries = await host.Db.MemoryEntries.AsNoTracking().ToListAsync();
        Assert.Equal(2, entries.Count);
        Assert.All(entries, entry => Assert.Equal(MemoryRules.ClaudeOrigin, entry.Origin));
        Assert.Equal("Claude Code 记忆", UiText.MemoryOrigin(entries[0].Origin, entries[0].OriginAuthor));

        files.Files["review.md"] = "评审前先自测一遍。\n";
        var synced = await service.SyncAsync(source.Id);
        Assert.Equal(1, synced.Sync!.Added);
        Assert.Equal(2, synced.Sync.Unchanged);
        Assert.Equal(0, (await service.SyncAsync(source.Id)).Sync!.Added);

        // 待确认的条目来源变了也不提候选；确认之后才提
        files.Files["review.md"] = "评审前先自测一遍，再跑端到端。\n";
        Assert.Equal(0, (await service.SyncAsync(source.Id)).Sync!.Changed);
        var review = await host.Db.MemoryEntries.AsNoTracking().SingleAsync(item => item.Title == "review");
        await new MemoryService(host.Db, host.Clock).ConfirmAsync(review.Id, "lanxin");
        Assert.Equal(1, (await service.SyncAsync(source.Id)).Sync!.Changed);
    }

    [Fact]
    public async Task 收录时取消勾选的片段_同步不再自己收_重新勾上才收()
    {
        using var host = new GuanfuTestHost();
        var (alpha, _) = await BindProjectsAsync(host);
        var files = ClaudeStore();
        var service = Service(host, files);

        var preview = await service.PreviewAsync(alpha.Id, MemorySourceTool.Claude, ClaudeRoot, MemorySourceScope.None);
        Assert.Equal(3, preview.Ticked);
        var commit = preview.Fragments.Single(fragment => fragment.File == "commit.md");
        var result = await service.ImportAsync(alpha.Id, MemorySourceTool.Claude, ClaudeRoot, MemorySourceScope.None,
            preview.Fingerprint, [commit.Key], "lanxin");

        Assert.Equal(1, result.Sync!.Added);
        Assert.Contains(result.Warnings, warning => warning.Contains("2 段你没有选"));
        Assert.Equal(1, await host.Db.MemoryEntries.CountAsync());
        // 没选的两段各留一条「人排除的」记录；默认就不勾的个人偏好那条没有记录（人没表过态）
        var excluded = await host.Db.MemorySourceLinks.AsNoTracking()
            .Where(link => link.EntryId == null && link.ExcludedAt != null).ToListAsync();
        var excludedKeys = preview.Fragments.Where(fragment => fragment.Ticked && fragment.Key != commit.Key)
            .Select(fragment => MemoryRules.Hash(fragment.Key)).Order().ToList();
        Assert.Equal(excludedKeys, excluded.Select(link => link.Fragment).Order().ToList());
        Assert.All(excluded, link => Assert.Empty(link.RelativePath));
        Assert.All(excluded, link => Assert.Equal("lanxin", link.ExcludedBy));
        Assert.False(await host.Db.MemorySourceLinks.AnyAsync(link => link.RelativePath == "prefs.md"));

        // 点「立即同步」：人取消勾选的那两段不会自己进待确认
        var synced = await service.SyncAsync(result.Source.Id, "lanxin");
        // 跳过的三段：人排除的两段 + 个人偏好一段
        Assert.Equal((0, 3), (synced.Sync!.Added, synced.Sync.Skipped));
        Assert.Contains(synced.Warnings, warning => warning.Contains("收录时排除过的"));
        Assert.Equal(1, await host.Db.MemoryEntries.CountAsync());

        // 原文改了也不收（排除的是这一段，不是它的某一份原文）
        files.Files["deploy.md"] = "发布前先停掉定时任务，再跑迁移。\n";
        Assert.Equal(0, (await service.SyncAsync(result.Source.Id, "lanxin")).Sync!.Added);
        Assert.Equal(1, await host.Db.MemoryEntries.CountAsync());

        // 预览里看得出是人排除的，默认不勾；人重新勾上才收进来
        var again = await service.PreviewAsync(alpha.Id, MemorySourceTool.Claude, ClaudeRoot, MemorySourceScope.None);
        var deploy = again.Fragments.Single(fragment => fragment.File == "deploy.md");
        Assert.False(deploy.Ticked);
        Assert.Contains("收录时你没有选它", deploy.Note);
        await service.ImportAsync(alpha.Id, MemorySourceTool.Claude, ClaudeRoot, MemorySourceScope.None,
            again.Fingerprint, [deploy.Key], "lanxin");
        var entries = await host.Db.MemoryEntries.AsNoTracking().ToListAsync();
        Assert.Equal(2, entries.Count);
        Assert.Equal("发布前先停掉定时任务，再跑迁移。", entries.Single(entry => entry.Title == "deploy").Body);
        var taken = await host.Db.MemorySourceLinks.AsNoTracking()
            .SingleAsync(link => link.RelativePath == "deploy.md" && link.ProjectId == alpha.Id);
        Assert.NotNull(taken.EntryId);
        Assert.Null(taken.ExcludedAt);
    }

    [Fact]
    public async Task 移除来源再重新加回来_人排除过的还是不勾_同步也还是不收()
    {
        using var host = new GuanfuTestHost();
        var (alpha, _) = await BindProjectsAsync(host);
        var files = ClaudeStore();
        var service = Service(host, files);
        var first = await service.PreviewAsync(alpha.Id, MemorySourceTool.Claude, ClaudeRoot, MemorySourceScope.None);
        var source = (await service.ImportAsync(alpha.Id, MemorySourceTool.Claude, ClaudeRoot, MemorySourceScope.None,
            first.Fingerprint, [first.Fragments.Single(fragment => fragment.File == "commit.md").Key], "lanxin")).Source;

        // 移除来源只撤授权：收录过的条目留着，人排除过的那两段也还记得
        await service.RemoveAsync(source.Id, "lanxin");
        Assert.False(await host.Db.MemorySources.AnyAsync(item => item.Id == source.Id));
        var remembered = await host.Db.MemorySourceLinks.AsNoTracking()
            .Where(link => link.ProjectId == alpha.Id && link.ExcludedAt != null).ToListAsync();
        var excludedKeys = first.Fragments.Where(fragment => fragment.Ticked && fragment.File != "commit.md")
            .Select(fragment => MemoryRules.Hash(fragment.Key)).Order().ToList();
        Assert.Equal(excludedKeys, remembered.Select(link => link.Fragment).Order().ToList());
        Assert.All(remembered, link => Assert.Null(link.SourceId));

        // 重新加回来：新出现的段照常默认勾上，人排除过的还是不勾、并说明；同步也还是不收它们
        files.Files["review.md"] = "评审前先自测一遍。\n";
        var back = await ImportTickedAsync(service, alpha.Id, MemorySourceTool.Claude, ClaudeRoot);
        var repick = await service.PreviewAsync(alpha.Id, MemorySourceTool.Claude, ClaudeRoot, MemorySourceScope.None);
        var note = repick.Fragments.Single(fragment => fragment.File == "MEMORY.md");
        Assert.False(note.Ticked);
        Assert.Contains("收录时你没有选它", note.Note);
        Assert.Equal(0, (await service.SyncAsync(back.Id, "lanxin")).Sync!.Added);
        var titles = await host.Db.MemoryEntries.AsNoTracking()
            .Where(entry => entry.ProjectId == alpha.Id).Select(entry => entry.Title).ToListAsync();
        Assert.Equal(["commit", "review"], titles.Order(StringComparer.Ordinal).ToList());
    }

    [Fact]
    public async Task 好几个项目登记了同一个目录_同步只更新收过的_新的留给人选()
    {
        using var host = new GuanfuTestHost();
        var (alpha, beta) = await BindProjectsAsync(host);
        var files = ClaudeStore();
        var service = Service(host, files);
        var alphaSource = await ImportTickedAsync(service, alpha.Id, MemorySourceTool.Claude, ClaudeRoot);

        // 只有一个项目在用这个目录：新出现的段照常随同步进来
        files.Files["review.md"] = "评审前先自测一遍。\n";
        Assert.Equal(1, (await service.SyncAsync(alphaSource.Id, "lanxin")).Sync!.Added);

        // 另一个项目也登记了这个目录（前后端同仓各绑一个项目就是这样）
        files.Files["api.md"] = "接口变更先改契约，再改实现。\n";
        var betaPreview = await service.PreviewAsync(beta.Id, MemorySourceTool.Claude, ClaudeRoot, MemorySourceScope.None);
        Assert.All(betaPreview.Fragments, fragment => Assert.False(fragment.Ticked));
        var betaSource = (await service.ImportAsync(beta.Id, MemorySourceTool.Claude, ClaudeRoot, MemorySourceScope.None,
            betaPreview.Fingerprint, [betaPreview.Fragments.Single(fragment => fragment.File == "api.md").Key], "lanxin")).Source;
        Assert.Equal(1, await host.Db.MemoryEntries.CountAsync(entry => entry.ProjectId == beta.Id));

        // 目录成了两个项目共用的：新出现的段分不清是谁的，谁的同步都不自己收
        files.Files["release.md"] = "发版前先打 tag。\n";
        var alphaSync = await service.SyncAsync(alphaSource.Id, "lanxin");
        var betaSync = await service.SyncAsync(betaSource.Id, "lanxin");
        Assert.Equal((0, 0), (alphaSync.Sync!.Added, betaSync.Sync!.Added));
        Assert.False(await host.Db.MemoryEntries.AnyAsync(entry => entry.Title == "release"));

        // 已经收过的照常更新：Alpha 那条来源变了，落成候选
        files.Files["review.md"] = "评审前先自测一遍，再跑端到端。\n";
        await new MemoryService(host.Db, host.Clock).ConfirmAsync(
            (await host.Db.MemoryEntries.AsNoTracking().SingleAsync(entry => entry.Title == "review")).Id, "lanxin");
        Assert.Equal(1, (await service.SyncAsync(alphaSource.Id, "lanxin")).Sync!.Changed);

        // 新的那段留给人在预览里选
        var pick = await service.PreviewAsync(beta.Id, MemorySourceTool.Claude, ClaudeRoot, MemorySourceScope.None);
        var release = pick.Fragments.Single(fragment => fragment.File == "release.md");
        Assert.False(release.Ticked);
        var chosen = await service.ImportAsync(beta.Id, MemorySourceTool.Claude, ClaudeRoot, MemorySourceScope.None,
            pick.Fingerprint, [release.Key], "lanxin");
        Assert.Equal(1, chosen.Sync!.Added);
        Assert.Equal(beta.Id, (await host.Db.MemoryEntries.SingleAsync(entry => entry.Title == "release")).ProjectId);
    }

    [Fact]
    public async Task 收录时有一段没存上_其它段照收_这次收录的同步记录也要落库()
    {
        using var host = new GuanfuTestHost();
        var (alpha, _) = await BindProjectsAsync(host);
        var files = ClaudeStore();
        var preview = await Service(host, files).PreviewAsync(
            alpha.Id, MemorySourceTool.Claude, ClaudeRoot, MemorySourceScope.None);
        var commit = preview.Fragments.Single(fragment => fragment.File == "commit.md").Key;
        var deploy = preview.Fragments.Single(fragment => fragment.File == "deploy.md").Key;

        // 片段跟着文件走：主题文件按加入的先后，只写在索引里的排最后。所以第 1 次保存是来源本身，第 2 次是 commit 那一段 ——
        // 这一次库出问题：这一段没收进来，后面的照常
        using var scope = host.ScopeFactory.CreateScope();
        var hooked = new MemorySourceService(
            scope.ServiceProvider.GetRequiredService<IAppDbContext>().FailSave(2, new IOException("模拟：写盘出错")),
            host.Clock, files, new MemorySourceAuthorization("local-token"));
        var result = await hooked.ImportAsync(alpha.Id, MemorySourceTool.Claude, ClaudeRoot, MemorySourceScope.None,
            preview.Fingerprint, [commit, deploy], "lanxin");

        // 没存成的那段只算失败，不重复算进新增
        Assert.Equal((1, 1), (result.Sync!.Added, result.Sync.Failed));
        Assert.Contains(result.Warnings, warning => warning.Contains("没收进来"));
        var entry = await host.Db.MemoryEntries.AsNoTracking().SingleAsync(item => item.ProjectId == alpha.Id);
        Assert.Equal("发布前先停掉定时任务。", entry.Body);

        // 这次收录的记录要落库：界面上看得到「收录 · 新增 1 · 失败 1」，别显示成「还没同步过」
        var source = await host.Db.MemorySources.AsNoTracking().SingleAsync(item => item.ProjectId == alpha.Id);
        Assert.NotNull(source.LastSyncAt);
        Assert.Contains("\"failed\":1", source.LastSyncSummary);
        Assert.Equal(4, await host.Db.MemorySourceFiles.CountAsync(file => file.SourceId == source.Id));

        // 没选的（索引里单独的一条）照常记成「人排除的」；选了但没存成的那段不算排除
        var excluded = await host.Db.MemorySourceLinks.AsNoTracking()
            .Where(link => link.ProjectId == alpha.Id && link.ExcludedAt != null).ToListAsync();
        var indexKey = preview.Fragments.Single(fragment => fragment.File == "MEMORY.md").Key;
        Assert.Equal(MemoryRules.Hash(indexKey), Assert.Single(excluded).Fragment);
        Assert.False(await host.Db.MemorySourceLinks.AnyAsync(link => link.RelativePath == "commit.md"));
    }

    [Fact]
    public async Task 同步时有一段没存上_只算失败_不算新增_同步记录照常落库()
    {
        using var host = new GuanfuTestHost();
        var (alpha, _) = await BindProjectsAsync(host);
        var files = ClaudeStore();
        var service = Service(host, files);
        var source = await ImportTickedAsync(service, alpha.Id, MemorySourceTool.Claude, ClaudeRoot);

        // 目录里新出现一段。片段跟着文件走（主题文件按加入的先后，只写在索引里的排最后）：
        // 第 1～3 次保存是收过的三段，第 4 次是新的这一段 —— 这一次库出问题
        files.Files["zz-new.md"] = "发版前先打 tag。\n";
        using var scope = host.ScopeFactory.CreateScope();
        var hooked = new MemorySourceService(
            scope.ServiceProvider.GetRequiredService<IAppDbContext>().FailSave(4, new IOException("模拟：写盘出错")),
            host.Clock, files, new MemorySourceAuthorization("local-token"));
        var synced = await hooked.SyncAsync(source.Id, "lanxin");

        Assert.Equal((0, 1), (synced.Sync!.Added, synced.Sync.Failed));
        Assert.Contains(synced.Warnings, warning => warning.Contains("没处理"));
        Assert.False(await host.Db.MemoryEntries.AnyAsync(entry => entry.Title == "zz-new"));
        var stored = await host.Db.MemorySources.AsNoTracking().SingleAsync(item => item.Id == source.Id);
        Assert.Contains("\"failed\":1", stored.LastSyncSummary);

        // 库好了之后再同步：这一段照常收进来
        Assert.Equal(1, (await service.SyncAsync(source.Id, "lanxin")).Sync!.Added);
    }

    private static FakeFiles ClaudeStore()
    {
        var files = new FakeFiles();
        files.Files["MEMORY.md"] = string.Join('\n', new[]
        {
            "- [提交的做法](commit.md) — 开分支再合并",
            "- [发布的做法](deploy.md) — 先停定时任务",
            "- [个人口味](prefs.md) — 喜欢深色主题",
            "- 只在索引里的一条：验收前先备份",
        });
        files.Files["commit.md"] = "---\nname: commit\ndescription: 开分支再合并\n---\n开分支、分提交、等 CI。\n";
        files.Files["deploy.md"] = "---\nname: deploy\ndescription: 先停定时任务\n---\n发布前先停掉定时任务。\n";
        files.Files["prefs.md"] = "---\nname: prefs\ntype: user\n---\n喜欢深色主题。\n";
        return files;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task 换机后重新接入同一份笔记_挂回已有的记忆_不再建一条(bool oldPackage, bool alreadyImported)
    {
        using var host = new GuanfuTestHost();
        var (alpha, _) = await BindProjectsAsync(host);
        var gamma = await host.Projects.CreateAsync("Gamma");
        var files = ClaudeStore();
        var service = Service(host, files);
        await ImportTickedAsync(service, alpha.Id, MemorySourceTool.Claude, ClaudeRoot);

        // 人在 Alpha 确认了一条、还改过结论；带着记忆包换机，合进 Gamma
        var commit = await host.Db.MemoryEntries.AsNoTracking().SingleAsync(entry => entry.Title == "commit");
        await new MemoryService(host.Db, host.Clock).ConfirmAsync(commit.Id, "lanxin");
        await new MemoryService(host.Db, host.Clock).ReviseAsync(commit.Id, new MemoryEditInput(Body: "开分支、分提交、等 CI 三条都绿。"), "lanxin");
        var package = (await new MemoryPackageService(host.Db, host.Clock).ExportAsync(alpha.Id)).Package;
        if (oldPackage)
        {
            var original = MemoryPackageFormat.Read(package);
            package = MemoryPackageFormat.Build(original with
            {
                Entries = original.Entries.Select(item => item with
                {
                    Links = item.Links.Select(link => link with { ContentHash = null }).ToList()
                }).ToList()
            });
        }
        var imported = Assert.Single((await new MemoryPackageService(host.Db, host.Clock).ImportAsync(gamma.Id, package,
            (await new MemoryPackageService(host.Db, host.Clock).PreviewAsync(gamma.Id, package)).Fingerprint)).Changes);

        if (alreadyImported)
        {
            // 旧版本已完成导入，升级时包文件可以不在。
            await host.Db.MemorySourceLinks.Where(link => link.EntryId == imported.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(link => link.CapturedHash, (string?)null));
            host.Db.ChangeTracker.Clear();
        }

        // 在新机器上接入内容完全相同的目录：认出「这段已经收过」，只补一条出处，不建第二条，人的修改还在
        var preview = await service.PreviewAsync(gamma.Id, MemorySourceTool.Claude, ClaudeRoot, MemorySourceScope.None);
        var reconnect = await service.ImportAsync(gamma.Id, MemorySourceTool.Claude, ClaudeRoot, MemorySourceScope.None,
            preview.Fingerprint, [preview.Fragments.Single(fragment => fragment.File == "commit.md").Key], "lanxin");

        Assert.Equal((0, 1), (reconnect.Sync!.Added, reconnect.Sync.Duplicate));
        var entry = await host.Db.MemoryEntries.AsNoTracking().SingleAsync(item => item.ProjectId == gamma.Id);
        Assert.Equal(imported.Id, entry.Id);
        Assert.Equal("开分支、分提交、等 CI 三条都绿。", entry.Body);
        var links = await host.Db.MemorySourceLinks.AsNoTracking()
            .Where(link => link.ProjectId == gamma.Id && link.EntryId == imported.Id).ToListAsync();
        Assert.Equal(2, links.Count);
        Assert.All(links, link => Assert.NotNull(link.CapturedHash));
        // 之后再同步：挂上的这一条是「未变」，不会当新段再收一遍
        var synced = await service.SyncAsync(reconnect.Source.Id, "lanxin");
        Assert.Equal(0, synced.Sync!.Added);
    }

    [Fact]
    public async Task 来源更新经记忆包快进后_重新接入新原文仍挂回原条目()
    {
        using var host = new GuanfuTestHost();
        var (alpha, _) = await BindProjectsAsync(host);
        var gamma = await host.Projects.CreateAsync("新设备上的项目");
        var files = ClaudeStore();
        var sources = Service(host, files);
        var memory = new MemoryService(host.Db, host.Clock);
        var packages = new MemoryPackageService(host.Db, host.Clock);
        var native = await ImportTickedAsync(sources, alpha.Id, MemorySourceTool.Claude, ClaudeRoot);
        var commit = await host.Db.MemoryEntries.SingleAsync(entry => entry.Title == "commit");
        await memory.ConfirmAsync(commit.Id, "lanxin");
        var initial = (await packages.ExportAsync(alpha.Id)).Package;
        var local = Assert.Single((await packages.ImportAsync(gamma.Id, initial,
            (await packages.PreviewAsync(gamma.Id, initial)).Fingerprint)).Changes);

        files.Files["commit.md"] = "现在先写回归测试，再提交。";
        Assert.Equal(1, (await sources.SyncAsync(native.Id)).Sync!.Changed);
        var candidate = Assert.Single((await memory.ListCandidatesAsync(alpha.Id)).Items);
        await memory.DecideCandidateAsync(candidate.Id, true, "lanxin", edit: new MemoryEditInput(Body: "项目约定：提交前写测试。"));
        var update = (await packages.ExportAsync(alpha.Id)).Package;
        var plan = await packages.PreviewAsync(gamma.Id, update);
        Assert.Equal(1, plan.ToFastForward);
        await packages.ImportAsync(gamma.Id, update, plan.Fingerprint);

        var seen = await sources.PreviewAsync(gamma.Id, MemorySourceTool.Claude, ClaudeRoot, MemorySourceScope.None);
        var reconnect = await sources.ImportAsync(gamma.Id, MemorySourceTool.Claude, ClaudeRoot, MemorySourceScope.None,
            seen.Fingerprint, [seen.Fragments.Single(fragment => fragment.File == "commit.md").Key], "lanxin");
        Assert.Equal((0, 1), (reconnect.Sync!.Added, reconnect.Sync.Duplicate));
        Assert.Equal("项目约定：提交前写测试。", (await memory.GetAsync(local.Id)).Current.Body);
        Assert.Equal(1, await host.Db.MemoryEntries.CountAsync(entry => entry.ProjectId == gamma.Id));
    }

    [Fact]
    public async Task 归档的项目不再收录与同步_停用的来源不参与同步()
    {
        using var host = new GuanfuTestHost();
        var (alpha, _) = await BindProjectsAsync(host);
        var files = CodexStore();
        var service = Service(host, files);
        var source = await ImportTickedAsync(service, alpha.Id);

        await service.SetPausedAsync(source.Id, paused: true, who: "lanxin");
        var paused = await service.SyncAsync(source.Id);
        Assert.Null(paused.Sync);
        Assert.Contains("停用", paused.Error);
        await service.SetPausedAsync(source.Id, paused: false, who: "lanxin");
        await service.SetAutoSyncAsync(source.Id, enabled: false, who: "lanxin");
        Assert.Equal(0, await service.SyncDueAsync());
        await service.SetAutoSyncAsync(source.Id, enabled: true, who: "lanxin");
        Assert.Equal(1, await service.SyncDueAsync());

        await host.Projects.SetArchivedAsync(alpha.Id, true);
        var archived = await service.SyncAsync(source.Id);
        Assert.Null(archived.Sync);
        Assert.Contains("归档", archived.Error);
        await Assert.ThrowsAsync<GuanfuException>(() => service.ImportAsync(alpha.Id, MemorySourceTool.Codex, Store, MemorySourceScope.None,
            new string('0', 32), ["x"], "lanxin"));
    }

    [Fact]
    public async Task 移除来源_条目与出处都留着()
    {
        using var host = new GuanfuTestHost();
        var (alpha, _) = await BindProjectsAsync(host);
        var files = CodexStore();
        var service = Service(host, files);
        var source = await ImportTickedAsync(service, alpha.Id);

        await service.RemoveAsync(source.Id, "lanxin");

        Assert.Equal(0, await host.Db.MemorySources.CountAsync());
        Assert.Equal(0, await host.Db.MemorySourceFiles.CountAsync());
        Assert.Equal(4, await host.Db.MemoryEntries.CountAsync());
        var links = await host.Db.MemorySourceLinks.ToListAsync();
        Assert.Equal(4, links.Count);
        Assert.All(links, link => Assert.Null(link.SourceId));
        Assert.Empty(await service.ListAsync(alpha.Id));
        await Assert.ThrowsAsync<NotFoundException>(() => service.SyncAsync(source.Id));
    }

    [Fact]
    public async Task 同步中途取消_处理过的那几段不留在库里()
    {
        using var host = new GuanfuTestHost();
        var (alpha, _) = await BindProjectsAsync(host);
        var files = CodexStore();
        var source = await ImportTickedAsync(Service(host, files), alpha.Id);
        var syncedAt = (await host.Db.MemorySources.AsNoTracking().SingleAsync(item => item.Id == source.Id)).LastSyncAt;

        // 来源里多了两段都归这个项目的：一次同步会先后建两条，各保存一次
        files.Files["memory_summary.md"] += Section("What's in Memory", $"### {Alpha}/tools — Alpha 的工具", "工具脚本的坑。")
                                         + Section("What's in Memory", $"### {Alpha}/scripts — Alpha 的脚本", "脚本的坑。");
        using var scope = host.ScopeFactory.CreateScope();
        using var cancel = new CancellationTokenSource();
        var hooked = new MemorySourceService(
            scope.ServiceProvider.GetRequiredService<IAppDbContext>().AfterSave(call =>
            {
                if (call == 1)
                {
                    cancel.Cancel();
                }
            }),
            host.Clock, files, new MemorySourceAuthorization("local-token"));

        // 第一段处理完、第二段还没开始的时候断开
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hooked.SyncAsync(source.Id, "lanxin", cancel.Token));

        // 中断的那一次什么都没留下：第一条也没落库，扫描记录还是上一次的
        Assert.Equal(4, await host.Db.MemoryEntries.CountAsync());
        Assert.Equal(4, await host.Db.MemorySourceLinks.CountAsync());
        Assert.Equal(syncedAt, (await host.Db.MemorySources.AsNoTracking().SingleAsync(item => item.Id == source.Id)).LastSyncAt);

        // 重新同步：两段都收进来，不重复
        var again = await Service(host, files).SyncAsync(source.Id, "lanxin");
        Assert.Equal(2, again.Sync!.Added);
        Assert.Equal(6, await host.Db.MemoryEntries.CountAsync());
        Assert.Equal(6, await host.Db.MemorySourceLinks.CountAsync());
    }

    [Fact]
    public async Task 并发同步同一个来源_不重复建条目()
    {
        using var host = new GuanfuTestHost();
        var (alpha, _) = await BindProjectsAsync(host);
        var files = CodexStore();
        var service = Service(host, files);
        var source = await ImportTickedAsync(service, alpha.Id);
        files.Files["memory_summary.md"] += Section("What's in Memory", $"### {Alpha}/tools — Alpha 的工具", "工具脚本的坑。");

        // 第二路用同一个库上的另一个 context；读文件时故意慢一点，让两个同步撞在一起
        var options = new DbContextOptionsBuilder<GuanfuDbContext>().UseSqlite(host.Db.Database.GetDbConnection()).Options;
        await using var second = new GuanfuDbContext(options);
        files.OnRead = () => Thread.Sleep(15);
        var first = service.SyncAsync(source.Id, "a");
        var other = new MemorySourceService(second, host.Clock, files, new MemorySourceAuthorization("local-token")).SyncAsync(source.Id, "b");

        var results = new[] { await first, await other };

        Assert.Equal(5, await host.Db.MemoryEntries.CountAsync());
        Assert.Equal(1, await host.Db.MemoryEntries.CountAsync(item => item.Title == "Alpha 的工具"));
        Assert.Equal(5, await host.Db.MemorySourceLinks.CountAsync());
        // 两路都跑完了，加起来只多出一条：后进来的那一路发现已经有了
        Assert.Equal(1, results.Sum(result => result.Sync!.Added));
        Assert.Equal("a", results[0].Source.LastSync!.By);
    }

    [Fact]
    public async Task rollout头部的cwd是空的_预览不炸_空串不算证据()
    {
        using var host = new GuanfuTestHost();
        var (alpha, _) = await BindProjectsAsync(host);
        var files = new FakeFiles();
        files.Files["rollout_summaries/2026-12-05T10-00-00-aAa1-a_task.md"] =
            "cwd:\nupdated_at: 2026-12-05T10:00:00+00:00\n\n# Alpha 登录改版\n\ntoken 续期。\n";
        var service = Service(host, files);

        var preview = await service.PreviewAsync(alpha.Id, MemorySourceTool.Codex, Store, MemorySourceScope.None);

        var fragment = Assert.Single(preview.Fragments);
        Assert.Null(fragment.Evidence);
    }

    [Fact]
    public async Task 不是管理员只能看不能配()
    {
        using var host = new GuanfuTestHost();
        var (alpha, _) = await BindProjectsAsync(host);
        var files = CodexStore();
        var service = Service(host, files, member: new FixedScope(new MemberScope(Guid.NewGuid(), "u1", "小张", MemberRole.Member)));

        // 已经配好的来源看得见
        Assert.Empty(await service.ListAsync(alpha.Id));

        // 预览会按人给的路径读本机目录：与收录同权，非管理员不能拿它探路
        Assert.Equal("只有管理员可以配置记忆来源。", (await Assert.ThrowsAsync<GuanfuException>(() =>
            service.PreviewAsync(alpha.Id, MemorySourceTool.Codex, Store, MemorySourceScope.None))).Message);
        Assert.Equal("只有管理员可以配置记忆来源。", (await Assert.ThrowsAsync<GuanfuException>(() =>
            service.ImportAsync(alpha.Id, MemorySourceTool.Codex, Store, MemorySourceScope.None, "指纹", ["/x#y"]))).Message);
    }

    private static async Task<(ProjectSummaryDto Alpha, ProjectSummaryDto Beta)> BindProjectsAsync(GuanfuTestHost host)
    {
        var alpha = await host.Projects.CreateAsync("Alpha");
        var beta = await host.Projects.CreateAsync("Beta");
        await host.Db.Projects.Where(project => project.Id == alpha.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(project => project.RepoRoot, Alpha));
        await host.Db.Projects.Where(project => project.Id == beta.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(project => project.RepoRoot, Beta));
        return (alpha, beta);
    }

    private static async Task<MemorySourceDto> ImportTickedAsync(
        MemorySourceService service, Guid projectId, MemorySourceTool tool = MemorySourceTool.Codex, string? path = null)
    {
        path ??= Store;
        var preview = await service.PreviewAsync(projectId, tool, path, MemorySourceScope.None);
        var result = await service.ImportAsync(projectId, tool, path, MemorySourceScope.None, preview.Fingerprint,
            preview.Fragments.Where(fragment => fragment.Ticked).Select(fragment => fragment.Key).ToList(), "lanxin");
        Assert.Equal(0, result.Sync!.Failed);
        return result.Source;
    }

    private static string Section(string group, string heading, string body) => $"## {group}\n\n{heading}\n\n{body}\n";

    /// <summary>把某一节（按标题找）的正文换掉。</summary>
    private static string ReplaceSection(string text, string title, string body)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var start = Array.FindIndex(lines, line => line.Trim().EndsWith(title, StringComparison.Ordinal));
        Assert.True(start >= 0, $"没找到「{title}」那一节");
        var end = start + 1;
        while (end < lines.Length && !lines[end].StartsWith('#'))
        {
            end++;
        }

        lines = [.. lines.Take(start + 1), "", body, "", .. lines.Skip(end)];
        return string.Join('\n', lines);
    }

    private static FakeFiles CodexStore()
    {
        var files = new FakeFiles();
        files.Files["memory_summary.md"] = string.Join('\n', new[]
        {
            "## User Profile",
            "",
            "一个人带 agent 干活的一线开发。",
            "",
            "## What's in Memory",
            "",
            $"### {Alpha} — Alpha 项目",
            "",
            "Alpha 的登录改版：token 续期。",
            "",
            $"### {Beta} — Beta 项目",
            "",
            "Beta 的登录改版：token 续期。",
        });
        files.Files["MEMORY.md"] = string.Join('\n', new[]
        {
            "# Task Group: Alpha 反馈修复",
            "",
            "## Task 1: 修复反馈清单, outcome success",
            "",
            "### rollout_summary_files",
            "",
            $"- rollout_summaries/a.md (cwd={Alpha}, rollout_path=/Users/dev/.codex/sessions/rollout-1)",
            "",
            "### keywords",
            "",
            "- X-Guanfu-Session",
        });
        files.Files["rollout_summaries/2026-12-07T06-02-21-fm1X-a_task.md"] = string.Join('\n', new[]
        {
            "thread_id: 01a24f18",
            "updated_at: 2026-12-07T06:25:40+00:00",
            $"cwd: {Alpha}",
            "",
            "# 核验并修复反馈清单",
            "",
            "## Task 1: 修复已收到的反馈",
            "",
            "修会话绑定。",
            "",
            "## Task 2: 合并推送",
            "",
            "等 CI 三条过了再合并。",
        });
        files.Files["rollout_summaries/2026-12-05T10-00-00-bBb2-b_task.md"] = $"cwd: {Beta}\n\n# Beta 登录改版\n\ntoken 续期挪到了前端。\n";
        return files;
    }

    private sealed class FixedScope(MemberScope? scope) : ICurrentMemberScope
    {
        public MemberScope? Current { get; set; } = scope;
    }

    private sealed class FakeFiles : IMemorySourceFiles
    {
        public Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);

        public IReadOnlyList<string> ListErrors { get; set; } = [];

        /// <summary>目录不在了。</summary>
        public bool Missing { get; set; }

        /// <summary>根目录被软链重新指向：解析出来的真实路径变成它。</summary>
        public string? Redirect { get; set; }

        public int Reads { get; set; }

        public Action? OnRead { get; set; }

        /// <summary>字面路径 → 解析软链之后的真实路径（没写的就原样）。</summary>
        public Dictionary<string, string> Aliases { get; } = new(StringComparer.Ordinal);

        public string? ResolveDirectory(string path) => Missing ? null : Redirect ?? Aliases.GetValueOrDefault(path) ?? path;

        public MemorySourceListing List(string root, int maxDepth, int maxFiles) =>
            new(Files.Select(pair => new MemorySourceFileInfo(pair.Key, Encoding.UTF8.GetByteCount(pair.Value), null)).ToList(), ListErrors);

        public string ReadText(string root, string relativePath)
        {
            OnRead?.Invoke();
            Reads++;
            return Files[relativePath];
        }
    }
}
