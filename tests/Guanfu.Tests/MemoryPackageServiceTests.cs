using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Guanfu.Application;
using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Guanfu.Tests;

/// <summary>
/// 单项目记忆包：导出 → 预览 → 合并 → 撤销。
/// 守的是：重复导入不重复建、可快进才快进、分叉由人选、旧包不复活已收起的、标识碰撞不覆盖、
/// 坏包不产生半成品、预览之后目标变了就拒、撤销不抹掉导入之后的修改。
/// </summary>
public sealed class MemoryPackageServiceTests
{
    private const string First = "发布前跑一遍验收脚本。";
    private const string Second = "发布前跑验收脚本和端到端。";

    private static MemoryEditInput Text(string title, string body) => new(Title: title, Body: body);

    private static MemoryPackageService Packages(GuanfuTestHost host, ICurrentMemberScope? member = null) =>
        new(host.Db, host.Clock, member);

    private static MemoryService Memory(GuanfuTestHost host) => new(host.Db, host.Clock);

    [Fact]
    public async Task 导出再导回原项目_全是已存在_不重复建()
    {
        using var host = new GuanfuTestHost();
        var memory = Memory(host);
        var project = await host.Projects.CreateAsync("观复");
        var entry = await memory.CreateAsync(project.Id, Text("发布前要验收", First), "lanxin");
        await memory.RetireAsync(entry.Id, "lanxin");
        await memory.CreateAsync(project.Id, Text("还在用的", "还在用的那条。"), "lanxin");
        await memory.ProposeAsync(project.Id, "还没确认", "待确认的不进包。", agentId: "agent-a");
        var packages = Packages(host);

        var (bytes, fileName) = await packages.ExportAsync(project.Id);
        Assert.StartsWith("记忆包-观复-", fileName);
        var document = MemoryPackageFormat.Read(bytes);
        Assert.Equal(project.Id, document.Manifest.Lineage);
        // 使用中的、已收起的都带；待确认的不带
        Assert.Equal(2, document.Entries.Count);
        Assert.DoesNotContain(document.Entries, item => item.Title == "还没确认");
        Assert.Equal("Retired", Assert.Single(document.Entries, item => item.Title == "发布前要验收").Status);

        var preview = await packages.PreviewAsync(project.Id, bytes);
        Assert.True(preview.SameLineage);
        Assert.Equal(2, preview.Unchanged);
        Assert.All(preview.Items, item => Assert.Equal(MemoryImportActions.Exists, item.Action));

        var before = await host.Db.MemoryEntries.CountAsync(e => e.ProjectId == project.Id);
        var result = await packages.ImportAsync(project.Id, bytes, preview.Fingerprint);
        Assert.Empty(result.Changes);
        Assert.Equal(before, await host.Db.MemoryEntries.CountAsync(e => e.ProjectId == project.Id));
        // 同一个包、同一份选择再导一次：拿回的是原结果
        Assert.True((await packages.ImportAsync(project.Id, bytes, preview.Fingerprint)).Repeated);
        Assert.Single(await packages.ListBatchesAsync(project.Id));
    }

    [Fact]
    public async Task 合到另一个项目_新增并建立映射_重导沿用()
    {
        using var host = new GuanfuTestHost();
        var memory = Memory(host);
        var source = await host.Projects.CreateAsync("甲");
        var target = await host.Projects.CreateAsync("乙");
        var task = await host.Tasks.CreateAsync(source.Id, "得出经验的活");
        var entry = await memory.CreateAsync(source.Id, Text("发布前要验收", First), "lanxin", taskId: task.Id);
        await memory.ReviseAsync(entry.Id, new MemoryEditInput(Body: Second), "lanxin");
        var (bytes, _) = await Packages(host).ExportAsync(source.Id);
        var sourceNow = await memory.GetAsync(entry.Id);
        var sourceEntries = await host.Db.MemoryEntries.CountAsync(e => e.ProjectId == source.Id);
        var sourceVersions = await host.Db.MemoryVersions.CountAsync(v => v.ProjectId == source.Id);

        // 同一个库里，来源项目自己就占着包里的条目与版本标识：目标项目另分配本地的，来源的那条一个字不动
        var preview = await Packages(host).PreviewAsync(target.Id, bytes);
        Assert.False(preview.SameLineage);
        var item = Assert.Single(preview.Items);
        Assert.Equal(MemoryImportActions.Add, item.Action);
        var result = await Packages(host).ImportAsync(target.Id, bytes, preview.Fingerprint);

        var change = Assert.Single(result.Changes);
        Assert.Equal(MemoryImportActions.Add, change.Action);
        Assert.NotEqual(entry.Id, change.Id);
        Assert.Equal((entry.Id, Second), (sourceNow.Entry.Id, sourceNow.Current.Body));

        var imported = await memory.GetAsync(change.Id);
        Assert.Equal(Second, imported.Current.Body);
        Assert.Equal("使用中", UiText.MemoryStatusLabel(imported.Entry.Status));
        Assert.Equal([1, 2], imported.Versions.Select(version => version.Number).Order().ToList());
        Assert.All(imported.Versions, version => Assert.DoesNotContain(sourceNow.Versions, origin => origin.Id == version.Id));
        Assert.Equal(imported.Versions.Single(version => version.Number == 1).Id, imported.Current.ParentVersionId);

        // 条目与每个版本的对应关系都记着：之后判「能不能快进」靠它
        var maps = await host.Db.MemoryImportMaps.AsNoTracking().Where(map => map.ProjectId == target.Id).ToListAsync();
        Assert.Equal(3, maps.Count);
        Assert.Equal(change.Id, maps.Single(map => map.SourceId == entry.Id).LocalId);
        Assert.Equal(imported.Current.Id, maps.Single(map => map.SourceId == sourceNow.Current.Id).LocalId);
        Assert.All(maps, map => Assert.Equal(source.Id, map.SourceLineage));

        // 别的项目一样没动：条目、版本、批次都没多
        Assert.Equal((sourceEntries, sourceVersions, 0),
            (await host.Db.MemoryEntries.CountAsync(e => e.ProjectId == source.Id),
             await host.Db.MemoryVersions.CountAsync(v => v.ProjectId == source.Id),
             await host.Db.MemoryImportBatches.CountAsync(batch => batch.ProjectId == source.Id)));

        // 重导：按映射认出来，全是已存在
        var again = await Packages(host).PreviewAsync(target.Id, bytes);
        Assert.Equal(MemoryImportActions.Exists, Assert.Single(again.Items).Action);
        Assert.True((await Packages(host).ImportAsync(target.Id, bytes, again.Fingerprint)).Repeated);
    }

    [Fact]
    public async Task 本项目停在旧版上就快进_两边各改过就分叉由人选()
    {
        using var host = new GuanfuTestHost();
        var memory = Memory(host);
        var source = await host.Projects.CreateAsync("甲");
        var target = await host.Projects.CreateAsync("乙");
        var entry = await memory.CreateAsync(source.Id, Text("发布前要验收", First), "lanxin");
        var packages = Packages(host);

        var first = (await packages.ExportAsync(source.Id)).Package;
        var initial = await packages.PreviewAsync(target.Id, first);
        var imported = Assert.Single((await packages.ImportAsync(target.Id, first, initial.Fingerprint)).Changes);

        // 甲改了结论（第 2 版）、乙没动：可快进
        await memory.ReviseAsync(entry.Id, new MemoryEditInput(Body: Second, Scope: "主分支"), "lanxin");
        var second = (await packages.ExportAsync(source.Id)).Package;
        var forward = await packages.PreviewAsync(target.Id, second);
        var item = Assert.Single(forward.Items);
        Assert.Equal(MemoryImportActions.FastForward, item.Action);
        Assert.Equal(1, item.LocalVersion);
        Assert.Equal(2, item.PackageVersion);
        Assert.Equal(First, item.LocalBody);
        Assert.Equal(Second, item.PackageBody);
        await packages.ImportAsync(target.Id, second, forward.Fingerprint);
        var fast = await memory.GetAsync(imported.Id);
        Assert.Equal(2, fast.Current.Number);
        Assert.Equal(Second, fast.Current.Body);
        Assert.Equal("主分支", fast.Current.Scope);
        Assert.Equal(fast.Versions.Single(version => version.Number == 1).Id, fast.Current.ParentVersionId);

        // 两边各改过：分叉。默认保留本项目
        await memory.ReviseAsync(imported.Id, new MemoryEditInput(Body: "乙自己的改法。"), "李四");
        await memory.ReviseAsync(entry.Id, new MemoryEditInput(Body: "甲后来的改法。"), "lanxin");
        var third = (await packages.ExportAsync(source.Id)).Package;
        var forked = await packages.PreviewAsync(target.Id, third);
        Assert.Equal(MemoryImportActions.Conflict, Assert.Single(forked.Items).Action);
        Assert.Equal(1, forked.ToChoose);
        var kept = await packages.ImportAsync(target.Id, third, forked.Fingerprint);
        Assert.Empty(kept.Changes);
        Assert.Equal("乙自己的改法。", (await memory.GetAsync(imported.Id)).Current.Body);

        // 先不合这一条：什么都不动，但记成一个批次（重试拿回同一个）
        var skipped = await packages.ImportAsync(target.Id, third, forked.Fingerprint,
            new Dictionary<Guid, string> { [entry.Id] = MemoryImportChoices.Skip });
        Assert.Empty(skipped.Changes);
        Assert.Equal("乙自己的改法。", (await memory.GetAsync(imported.Id)).Current.Body);
        Assert.True((await packages.ImportAsync(target.Id, third, forked.Fingerprint,
            new Dictionary<Guid, string> { [entry.Id] = MemoryImportChoices.Skip })).Repeated);
        Assert.Equal(4, (await packages.ListBatchesAsync(target.Id)).Count);

        // 人选取包里的：接在本项目那一支后面，两个父版本都记着
        var sourceNow = await memory.GetAsync(entry.Id);
        var taken = await packages.ImportAsync(target.Id, third, forked.Fingerprint,
            new Dictionary<Guid, string> { [entry.Id] = MemoryImportChoices.TakePackage });
        var merged = await memory.GetAsync(imported.Id);
        Assert.Equal("甲后来的改法。", merged.Current.Body);
        Assert.Equal(5, merged.Current.Number);
        Assert.Contains("合并分叉", merged.Current.Note);
        var row = await host.Db.MemoryVersions.AsNoTracking().SingleAsync(version => version.Id == merged.Current.Id);
        Assert.Equal(3, (await host.Db.MemoryVersions.AsNoTracking().SingleAsync(version => version.Id == row.ParentVersionId)).Number);
        var adopted = (await memory.GetAsync(imported.Id, Assert.IsType<Guid>(row.OtherParentVersionId))).Selected;
        Assert.NotEqual(sourceNow.Current.Id, adopted.Id);
        Assert.Equal((sourceNow.Current.Body, sourceNow.Current.Note, sourceNow.Current.CreatedAt),
            (adopted.Body, adopted.Note, adopted.CreatedAt));
    }

    [Fact]
    public async Task 旧包不复活已收起的_状态照旧()
    {
        using var host = new GuanfuTestHost();
        var memory = Memory(host);
        var source = await host.Projects.CreateAsync("甲");
        var target = await host.Projects.CreateAsync("乙");
        var entry = await memory.CreateAsync(source.Id, Text("发布前要验收", First), "lanxin");
        var packages = Packages(host);
        var first = (await packages.ExportAsync(source.Id)).Package;
        var local = Assert.Single((await packages.ImportAsync(target.Id, first,
            (await packages.PreviewAsync(target.Id, first)).Fingerprint)).Changes);
        await memory.RetireAsync(local.Id, "李四");

        // 甲那边内容还往前走了一版，乙这边已经收起：内容跟上了，状态还是收起
        await memory.ReviseAsync(entry.Id, new MemoryEditInput(Body: Second), "lanxin");
        var second = (await packages.ExportAsync(source.Id)).Package;
        var preview = await packages.PreviewAsync(target.Id, second);
        Assert.Equal(MemoryImportActions.FastForward, Assert.Single(preview.Items).Action);
        Assert.Contains("已收起", preview.Items[0].Note);
        await packages.ImportAsync(target.Id, second, preview.Fingerprint);

        var retired = await memory.GetAsync(local.Id);
        Assert.Equal("已收起", UiText.MemoryStatusLabel(retired.Entry.Status));
        Assert.Equal(Second, retired.Current.Body);
    }

    [Fact]
    public async Task 坏包与改过的包整包拒收_目标维持原样()
    {
        using var host = new GuanfuTestHost();
        var memory = Memory(host);
        var source = await host.Projects.CreateAsync("甲");
        var target = await host.Projects.CreateAsync("乙");
        await memory.CreateAsync(source.Id, Text("发布前要验收", First), "lanxin");
        var packages = Packages(host);
        var good = (await packages.ExportAsync(source.Id)).Package;

        // 不是包、多一个文件、正文被改过（校验值对不上）
        await Assert.ThrowsAsync<GuanfuException>(() => packages.PreviewAsync(target.Id, [1, 2, 3]));
        await Assert.ThrowsAsync<GuanfuException>(() => packages.PreviewAsync(target.Id, Rewrite(good, "readme.txt", "x"u8.ToArray(), keepContent: true)));
        var tampered = await Assert.ThrowsAsync<GuanfuException>(() => packages.PreviewAsync(target.Id, Rewrite(good, "memory.json", "[]"u8.ToArray(), keepContent: false)));
        Assert.Contains("校验值", tampered.Message);
        Assert.Equal(0, await host.Db.MemoryEntries.CountAsync(e => e.ProjectId == target.Id));
        Assert.Equal(0, await host.Db.MemoryImportBatches.CountAsync(batch => batch.ProjectId == target.Id));
    }

    [Fact]
    public async Task 预览之后目标变了就拒_导入之后又改过的不被撤销抹掉()
    {
        using var host = new GuanfuTestHost();
        var memory = Memory(host);
        var source = await host.Projects.CreateAsync("甲");
        var target = await host.Projects.CreateAsync("乙");
        var entry = await memory.CreateAsync(source.Id, Text("发布前要验收", First), "lanxin");
        var packages = Packages(host);
        var first = (await packages.ExportAsync(source.Id)).Package;

        // 没预览过不给合
        await Assert.ThrowsAsync<GuanfuException>(() => packages.ImportAsync(target.Id, first, null));
        var fresh = await packages.ImportAsync(target.Id, first, (await packages.PreviewAsync(target.Id, first)).Fingerprint);

        // 预览之后本项目变了：旧的预览不给合
        await memory.ReviseAsync(entry.Id, new MemoryEditInput(Body: Second), "lanxin");
        var second = (await packages.ExportAsync(source.Id)).Package;
        var stale = await packages.PreviewAsync(target.Id, second);
        Assert.Equal(MemoryImportActions.FastForward, Assert.Single(stale.Items).Action);
        var imported = Assert.Single(fresh.Changes);
        await memory.ReviseAsync(imported.Id, new MemoryEditInput(Body: "预览之后本项目又改了。"), "李四");
        await Assert.ThrowsAsync<GuanfuException>(() => packages.ImportAsync(target.Id, second, stale.Fingerprint));
        var forked = await packages.PreviewAsync(target.Id, second);
        Assert.Equal(MemoryImportActions.Conflict, Assert.Single(forked.Items).Action);

        // 导入之后人又改了这一条：撤销时不抹掉后来的修改
        var undo = await packages.UndoAsync(target.Id, fresh.BatchId);
        Assert.Equal(0, undo.Retired);
        Assert.Equal(1, undo.Skipped);
        Assert.Contains(undo.Notes, note => note.Contains("又改过"));
        Assert.Equal("预览之后本项目又改了。", (await memory.GetAsync(imported.Id)).Current.Body);

        // 撤销过的批次不能再撤
        await Assert.ThrowsAsync<GuanfuException>(() => packages.UndoAsync(target.Id, fresh.BatchId));
        Assert.NotNull((await packages.ListBatchesAsync(target.Id))[0].UndoneAt);
    }

    [Fact]
    public async Task 撤销把新增的收起来_变更的退回旧版本()
    {
        using var host = new GuanfuTestHost();
        var memory = Memory(host);
        var source = await host.Projects.CreateAsync("甲");
        var target = await host.Projects.CreateAsync("乙");
        var entry = await memory.CreateAsync(source.Id, Text("发布前要验收", First), "lanxin");
        var packages = Packages(host);
        var first = (await packages.ExportAsync(source.Id)).Package;
        var local = Assert.Single((await packages.ImportAsync(target.Id, first,
            (await packages.PreviewAsync(target.Id, first)).Fingerprint)).Changes);

        await memory.ReviseAsync(entry.Id, new MemoryEditInput(Body: Second), "lanxin");
        var second = (await packages.ExportAsync(source.Id)).Package;
        await packages.ImportAsync(target.Id, second, (await packages.PreviewAsync(target.Id, second)).Fingerprint);
        var batch = (await packages.ListBatchesAsync(target.Id))[0];

        Assert.Equal(MemoryImportActions.FastForward, Assert.Single(batch.Changes).Action);
        var undo = await packages.UndoAsync(target.Id, batch.BatchId);
        Assert.Equal((0, 1, 0), (undo.Retired, undo.Restored, undo.Skipped));
        var restored = await memory.GetAsync(local.Id);
        Assert.Equal(First, restored.Current.Body);
        Assert.Contains("撤销导入", restored.Current.Note);

        // 撤销之后同一个包再来：那一版本项目的历史里已经有了，不会再合一遍（撤销不是白撤的）
        var again = await packages.PreviewAsync(target.Id, second);
        Assert.Equal(MemoryImportActions.Exists, Assert.Single(again.Items).Action);
        Assert.Contains("撤销过那次导入", again.Items[0].Note);

        // 新增的那个批次也能撤：条目收起来，版本都还在（撤过的批次留在清单里，标着撤过）
        var added = (await packages.ListBatchesAsync(target.Id)).Single(item => item.UndoneAt is null);
        Assert.Equal(MemoryImportActions.Add, Assert.Single(added.Changes).Action);
        Assert.Equal(1, (await packages.UndoAsync(target.Id, added.BatchId)).Retired);
        var retired = await memory.GetAsync(local.Id);
        Assert.Equal("已收起", UiText.MemoryStatusLabel(retired.Entry.Status));
        Assert.Equal([1, 2, 3, 4], retired.Versions.Select(version => version.Number).Order().ToList());
        Assert.All((await packages.ListBatchesAsync(target.Id)), item => Assert.NotNull(item.UndoneAt));
    }

    [Fact]
    public async Task 归档的项目与普通成员不能迁移()
    {
        using var host = new GuanfuTestHost();
        var memory = Memory(host);
        var source = await host.Projects.CreateAsync("甲");
        var archived = await host.Projects.CreateAsync("乙");
        await memory.CreateAsync(source.Id, Text("发布前要验收", First), "lanxin");
        var package = (await Packages(host).ExportAsync(source.Id)).Package;
        await host.Projects.SetArchivedAsync(archived.Id, true);

        // 看预览是读：归档的项目照样看；合进去是写：拦下
        var archivedPreview = await Packages(host).PreviewAsync(archived.Id, package);
        await Assert.ThrowsAsync<GuanfuException>(() => Packages(host).ImportAsync(archived.Id, package, archivedPreview.Fingerprint));
        var member = Packages(host, new FixedScope(new MemberScope(Guid.NewGuid(), "u1", "小张", MemberRole.Member)));
        await Assert.ThrowsAsync<GuanfuException>(() => member.ExportAsync(source.Id));
        await Assert.ThrowsAsync<GuanfuException>(() => member.PreviewAsync(source.Id, package));
    }

    [Fact]
    public async Task 替代关系跟着包走_再从乙导出给丙_甲的那条也认得出()
    {
        using var host = new GuanfuTestHost();
        var memory = Memory(host);
        var first = await host.Projects.CreateAsync("甲");
        var second = await host.Projects.CreateAsync("乙");
        var third = await host.Projects.CreateAsync("丙");
        var old = await memory.CreateAsync(first.Id, Text("旧做法", First), "lanxin");
        var replacement = await memory.CreateAsync(first.Id, Text("新做法", Second), "lanxin");
        await memory.SupersedeAsync(old.Id, replacement.Id, "lanxin");
        var packages = Packages(host);

        var fromFirst = (await packages.ExportAsync(first.Id)).Package;
        await packages.ImportAsync(second.Id, fromFirst, (await packages.PreviewAsync(second.Id, fromFirst)).Fingerprint);
        var localOld = await host.Db.MemoryEntries.AsNoTracking().SingleAsync(e => e.ProjectId == second.Id && e.Title == "旧做法");
        var localNew = await host.Db.MemoryEntries.AsNoTracking().SingleAsync(e => e.ProjectId == second.Id && e.Title == "新做法");
        Assert.Equal(localNew.Id, localOld.SupersededById);
        Assert.Equal(MemoryStatus.Superseded, localOld.Status);

        // 乙再导出：谱系成了乙，条目与版本都带着「它在甲里叫什么」
        var fromSecond = (await packages.ExportAsync(second.Id)).Package;
        var document = MemoryPackageFormat.Read(fromSecond);
        Assert.Equal(second.Id, document.Manifest.Lineage);
        var carried = Assert.Single(document.Entries, item => item.Title == "新做法");
        var aliases = carried.Aliases ?? [];
        Assert.Equal((first.Id, replacement.Id), (Assert.Single(aliases).Lineage, aliases[0].Id));
        var versionAliases = carried.Versions[0].Aliases ?? [];
        Assert.Equal((first.Id, replacement.VersionId), (Assert.Single(versionAliases).Lineage, versionAliases[0].Id));
        await packages.ImportAsync(third.Id, fromSecond, (await packages.PreviewAsync(third.Id, fromSecond)).Fingerprint);

        // 丙拿到了甲直接导出的新包：条目与版本都按别名认得出，是快进而不是分叉
        await memory.ReviseAsync(replacement.Id, new MemoryEditInput(Body: "甲又改了一次。"), "lanxin");
        var newer = (await packages.ExportAsync(first.Id)).Package;
        var preview = await packages.PreviewAsync(third.Id, newer);
        Assert.Equal(MemoryImportActions.FastForward, Assert.Single(preview.Items, item => item.Title == "新做法").Action);
        Assert.Equal(MemoryImportActions.Exists, Assert.Single(preview.Items, item => item.Title == "旧做法").Action);
        await packages.ImportAsync(third.Id, newer, preview.Fingerprint);
        var thirdNew = await host.Db.MemoryEntries.AsNoTracking()
            .SingleAsync(e => e.ProjectId == third.Id && e.Title == "新做法");
        var thirdOld = await host.Db.MemoryEntries.AsNoTracking()
            .SingleAsync(e => e.ProjectId == third.Id && e.Title == "旧做法");
        Assert.Equal("甲又改了一次。", thirdNew.Body);
        Assert.Equal(thirdNew.Id, thirdOld.SupersededById);
    }

    [Fact]
    public async Task 只导挑出来的几条_挑到待确认的或不在这个项目里的就拒()
    {
        using var host = new GuanfuTestHost();
        var memory = Memory(host);
        var project = await host.Projects.CreateAsync("观复");
        var kept = await memory.CreateAsync(project.Id, Text("要带的", First), "lanxin");
        await memory.CreateAsync(project.Id, Text("不带的", Second), "lanxin");
        var pending = await memory.ProposeAsync(project.Id, "还没确认", "待确认的不进包。", agentId: "agent-a");
        var packages = Packages(host);

        var (bytes, _) = await packages.ExportAsync(project.Id, [kept.Id]);
        Assert.Equal("要带的", Assert.Single(MemoryPackageFormat.Read(bytes).Entries).Title);

        await Assert.ThrowsAsync<GuanfuException>(() => packages.ExportAsync(project.Id, [kept.Id, pending.Id]));
        await Assert.ThrowsAsync<GuanfuException>(() => packages.ExportAsync(project.Id, [Guid.NewGuid()]));
    }

    [Fact]
    public async Task 同时导入同一个包_只合一次_后进来的拿回原结果()
    {
        using var host = new GuanfuTestHost();
        var memory = Memory(host);
        var source = await host.Projects.CreateAsync("甲");
        var target = await host.Projects.CreateAsync("乙");
        await memory.CreateAsync(source.Id, Text("发布前要验收", First), "lanxin");
        var package = (await Packages(host).ExportAsync(source.Id)).Package;

        // 两个请求各用各的 DbContext（与生产一致：一个请求一个 scope）
        using var scopeA = host.ScopeFactory.CreateScope();
        using var scopeB = host.ScopeFactory.CreateScope();
        var first = new MemoryPackageService(scopeA.ServiceProvider.GetRequiredService<IAppDbContext>(), host.Clock);
        var second = new MemoryPackageService(scopeB.ServiceProvider.GetRequiredService<IAppDbContext>(), host.Clock);
        var fingerprint = (await first.PreviewAsync(target.Id, package)).Fingerprint;

        // 内存连接上的命令本来就是一条一条执行的，这里钉的是契约（一次生效、一次拿回原结果）；
        // 真并发下「等前者提交再认批次」靠 MemoryImportLock。
        var results = await Task.WhenAll(
            first.ImportAsync(target.Id, package, fingerprint),
            second.ImportAsync(target.Id, package, fingerprint));

        Assert.Equal(1, results.Count(result => !result.Repeated));
        Assert.Equal(1, results.Count(result => result.Repeated));
        Assert.Equal(results[0].BatchId, results[1].BatchId);
        Assert.Equal(1, await host.Db.MemoryEntries.CountAsync(entry => entry.ProjectId == target.Id));
        Assert.Equal(1, await host.Db.MemoryVersions.CountAsync(version => version.ProjectId == target.Id));
        Assert.Single(await Packages(host).ListBatchesAsync(target.Id));
    }

    [Fact]
    public async Task 批次标识是算出来的_重试拿回同一个()
    {
        using var host = new GuanfuTestHost();
        var memory = Memory(host);
        var source = await host.Projects.CreateAsync("甲");
        var target = await host.Projects.CreateAsync("乙");
        var entry = await memory.CreateAsync(source.Id, Text("发布前要验收", First), "lanxin");
        var package = (await Packages(host).ExportAsync(source.Id)).Package;
        var fingerprint = (await Packages(host).PreviewAsync(target.Id, package)).Fingerprint;

        var result = await Packages(host).ImportAsync(target.Id, package, fingerprint);

        // 只取决于包、项目、选择：换了请求、换了 DbContext 再来一次，认的还是同一个批次
        Assert.Equal(ExpectedBatchId(MemoryPackageFormat.HashOf(package), target.Id, (entry.Id, MemoryImportChoices.TakePackage)),
            result.BatchId);
        Assert.Equal(result.BatchId, (await Packages(host).ImportAsync(target.Id, package, fingerprint)).BatchId);
    }

    [Fact]
    public async Task 合并写到一半失败_目标维持导入前的样子()
    {
        using var host = new GuanfuTestHost();
        var memory = Memory(host);
        var source = await host.Projects.CreateAsync("甲");
        var target = await host.Projects.CreateAsync("乙");
        await memory.CreateAsync(source.Id, Text("发布前要验收", First), "lanxin");
        await memory.CreateAsync(source.Id, Text("端到端各自起服务", Second), "lanxin");
        var package = (await Packages(host).ExportAsync(source.Id)).Package;

        // 保存的时候库出问题：整次合并不留痕
        using var scope = host.ScopeFactory.CreateScope();
        var real = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
        var failing = new MemoryPackageService(
            real.FailSave(1, new InvalidOperationException("模拟：保存时库出了问题")), host.Clock);
        var fingerprint = (await failing.PreviewAsync(target.Id, package)).Fingerprint;
        await Assert.ThrowsAsync<InvalidOperationException>(() => failing.ImportAsync(target.Id, package, fingerprint));

        Assert.Equal(0, await host.Db.MemoryEntries.CountAsync(entry => entry.ProjectId == target.Id));
        Assert.Equal(0, await host.Db.MemoryVersions.CountAsync(version => version.ProjectId == target.Id));
        Assert.Equal(0, await host.Db.MemorySourceLinks.CountAsync(link => link.ProjectId == target.Id));
        Assert.Equal(0, await host.Db.MemoryImportMaps.CountAsync(map => map.ProjectId == target.Id));
        Assert.Equal(0, await host.Db.MemoryImportBatches.CountAsync(batch => batch.ProjectId == target.Id));

        // 故障排除后再合：照常合进去，也不被当成「之前合过」
        var fresh = await Packages(host).PreviewAsync(target.Id, package);
        var merged = await Packages(host).ImportAsync(target.Id, package, fresh.Fingerprint);
        Assert.False(merged.Repeated);
        Assert.Equal(2, merged.Changes.Count);
        Assert.Equal(2, await host.Db.MemoryEntries.CountAsync(entry => entry.ProjectId == target.Id));
    }

    [Fact]
    public async Task 目标项目里已经有同一个标识的条目_认成同一条_不撞主键()
    {
        using var host = new GuanfuTestHost();
        var origin = await host.Projects.CreateAsync("甲");
        var target = await host.Projects.CreateAsync("乙");

        // 乙的库里已经有这一条（标识跟包里的一样），但没有任何映射记录
        var first = MemoryPackageFormatTests.Version();
        var present = MemoryPackageFormatTests.Entry(first);
        Seed(host, target.Id, present, "lanxin");
        var packages = Packages(host);

        var same = await packages.PreviewAsync(target.Id, Package(origin.Id, present));
        Assert.Equal(MemoryImportActions.Exists, Assert.Single(same.Items).Action);

        // 包里多了新一版：可快进；合进去还是那一条，不多出一条来
        var second = MemoryPackageFormatTests.Version(2, Second) with { ParentVersionId = first.Id };
        var newer = Package(origin.Id, present with { Versions = [first, second], CurrentVersionId = second.Id });
        var preview = await packages.PreviewAsync(target.Id, newer);
        Assert.Equal(MemoryImportActions.FastForward, Assert.Single(preview.Items).Action);
        var result = await packages.ImportAsync(target.Id, newer, preview.Fingerprint);

        Assert.Equal(present.Id, Assert.Single(result.Changes).Id);
        var entry = await host.Db.MemoryEntries.AsNoTracking().SingleAsync(item => item.ProjectId == target.Id);
        Assert.Equal((Second, second.Id), (entry.Body, entry.CurrentVersionId));
        Assert.Equal(2, await host.Db.MemoryVersions.CountAsync(version => version.ProjectId == target.Id));
    }

    /// <summary>批次标识的算法：只取决于包、项目、选择。改了它，重试就认不出之前的批次。</summary>
    private static Guid ExpectedBatchId(string packageHash, Guid projectId, params (Guid Source, string Choice)[] choices)
    {
        var text = string.Join("\n",
        [
            "guanfu-memory-import", packageHash, projectId.ToString("N"),
            string.Join("\n", choices.OrderBy(choice => choice.Source).Select(choice => $"{choice.Source:N}:{choice.Choice}")),
        ]);
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(text)).AsSpan(0, 16));
    }

    private static byte[] Package(Guid lineage, params MemoryPackageEntryDto[] entries) =>
        MemoryPackageFormat.Build(new MemoryPackageDocumentDto(
            new MemoryPackageManifestDto(
                MemoryPackageFormat.Format, MemoryPackageFormat.CurrentVersion, DateTimeOffset.UnixEpoch, lineage, "甲",
                MemoryPackageFormat.ContentName, string.Empty),
            entries));

    /// <summary>直接往库里放一条记忆（标识由调用方定，服务层不给人指定标识的入口）。</summary>
    private static void Seed(GuanfuTestHost host, Guid projectId, MemoryPackageEntryDto entry, string actor)
    {
        var now = host.Clock.UtcNow;
        var current = entry.Versions[^1];
        host.Db.MemoryEntries.Add(new MemoryEntry
        {
            Id = entry.Id,
            ProjectId = projectId,
            Title = entry.Title,
            Summary = entry.Summary,
            Body = current.Body,
            Kind = MemoryKind.Practice,
            Scope = entry.Scope,
            Status = MemoryStatus.Active,
            Origin = MemoryRules.HumanOrigin,
            OriginAuthor = actor,
            Author = actor,
            ConfirmedBy = actor,
            CreatedAt = now,
            UpdatedAt = now,
            CurrentVersionId = current.Id
        });
        foreach (var version in entry.Versions)
        {
            host.Db.MemoryVersions.Add(new MemoryVersion
            {
                Id = version.Id,
                EntryId = entry.Id,
                ProjectId = projectId,
                Number = version.Number,
                ParentVersionId = version.ParentVersionId,
                Title = version.Title,
                Summary = version.Summary,
                Body = version.Body,
                Kind = MemoryKind.Practice,
                Scope = version.Scope,
                Status = MemoryStatus.Active,
                Author = actor,
                ConfirmedBy = actor,
                SourceTime = now,
                CreatedAt = now,
                ContentHash = version.ContentHash
            });
        }

        host.Db.SaveChanges();
    }

    [Fact]
    public async Task 本地只改了适用范围_不算没改过_由人选()
    {
        using var host = new GuanfuTestHost();
        var memory = Memory(host);
        var source = await host.Projects.CreateAsync("甲");
        var target = await host.Projects.CreateAsync("乙");
        var entry = await memory.CreateAsync(source.Id, Text("发布前要验收", First), "lanxin");
        var packages = Packages(host);

        var first = (await packages.ExportAsync(source.Id)).Package;
        var local = Assert.Single((await packages.ImportAsync(target.Id, first,
            (await packages.PreviewAsync(target.Id, first)).Fingerprint)).Changes);

        // 乙只改了适用范围（正文一个字没动），甲改了正文：快进会把乙的适用范围覆盖掉，所以得由人选
        await memory.ReviseAsync(local.Id, new MemoryEditInput(Scope: "只在主分支"), "李四");
        await memory.ReviseAsync(entry.Id, new MemoryEditInput(Body: Second), "lanxin");

        var second = (await packages.ExportAsync(source.Id)).Package;
        var preview = await packages.PreviewAsync(target.Id, second);
        Assert.Equal(MemoryImportActions.Conflict, Assert.Single(preview.Items).Action);

        await packages.ImportAsync(target.Id, second, preview.Fingerprint);
        var kept = await memory.GetAsync(local.Id);
        Assert.Equal(First, kept.Current.Body);
        Assert.Equal("只在主分支", kept.Current.Scope);
    }

    [Fact]
    public async Task 已存在的条目被包里的另一条取代_替代关系要接上_撤销退回导入前()
    {
        using var host = new GuanfuTestHost();
        var memory = Memory(host);
        var source = await host.Projects.CreateAsync("甲");
        var target = await host.Projects.CreateAsync("乙");
        var entry = await memory.CreateAsync(source.Id, Text("发布前要验收", First), "lanxin");
        var packages = Packages(host);

        var first = (await packages.ExportAsync(source.Id)).Package;
        var local = Assert.Single((await packages.ImportAsync(target.Id, first,
            (await packages.PreviewAsync(target.Id, first)).Fingerprint)).Changes);

        // 甲那边：这一条被另一条取代了
        var newer = await memory.CreateAsync(source.Id, Text("发布前要验收（新说法）", Second), "lanxin");
        await memory.SupersedeAsync(entry.Id, newer.Id, "lanxin");
        var second = (await packages.ExportAsync(source.Id)).Package;

        var preview = await packages.PreviewAsync(target.Id, second);
        var result = await packages.ImportAsync(target.Id, second, preview.Fingerprint);

        // 乙这边这一条本来就有：状态变成已取代，关系要指到这次新合进来的那一条
        var added = Assert.Single(result.Changes, change => change.Action == MemoryImportActions.Add);
        var superseded = await host.Db.MemoryEntries.AsNoTracking().SingleAsync(e => e.Id == local.Id);
        Assert.Equal(MemoryStatus.Superseded, superseded.Status);
        Assert.Equal(added.Id, superseded.SupersededById);

        // 撤销：状态与替代关系都退回导入前
        await packages.UndoAsync(target.Id, result.BatchId, "李四");
        var back = await host.Db.MemoryEntries.AsNoTracking().SingleAsync(e => e.Id == local.Id);
        Assert.Equal(MemoryStatus.Active, back.Status);
        Assert.Null(back.SupersededById);
    }

    [Fact]
    public async Task 导入之后只改了摘要_撤销不抹掉()
    {
        using var host = new GuanfuTestHost();
        var memory = Memory(host);
        var source = await host.Projects.CreateAsync("甲");
        var target = await host.Projects.CreateAsync("乙");
        var entry = await memory.CreateAsync(source.Id, Text("发布前要验收", First), "lanxin");
        var packages = Packages(host);

        var first = (await packages.ExportAsync(source.Id)).Package;
        var local = Assert.Single((await packages.ImportAsync(target.Id, first,
            (await packages.PreviewAsync(target.Id, first)).Fingerprint)).Changes);

        await memory.ReviseAsync(entry.Id, new MemoryEditInput(Body: Second), "lanxin");
        var second = (await packages.ExportAsync(source.Id)).Package;
        var imported = await packages.ImportAsync(target.Id, second, (await packages.PreviewAsync(target.Id, second)).Fingerprint);
        Assert.Single(imported.Changes);

        // 快进之后人只改了摘要：撤销要把摘要退回导入前，所以这一条得跳过
        await memory.ReviseAsync(local.Id, new MemoryEditInput(Summary: "人改过的摘要"), "李四");
        var undo = await packages.UndoAsync(target.Id, imported.BatchId, "李四");

        Assert.Equal(1, undo.Skipped);
        Assert.Contains("导入之后又改过", Assert.Single(undo.Notes));
        Assert.Equal("人改过的摘要", (await memory.GetAsync(local.Id)).Current.Summary);
    }

    [Fact]
    public async Task 库里躺着超长的条目_导不出去()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("观复");
        var now = host.Clock.UtcNow;
        var entryId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var body = new string('字', MemoryRules.BodyMaxLength + 1);
        host.Db.MemoryEntries.Add(new MemoryEntry
        {
            Id = entryId, ProjectId = project.Id, Title = "超长的一条", Body = body, Kind = MemoryKind.Practice,
            Status = MemoryStatus.Active, CurrentVersionId = versionId, Origin = "human", OriginAuthor = "lanxin",
            Author = "lanxin", CreatedAt = now, UpdatedAt = now
        });
        host.Db.MemoryVersions.Add(new MemoryVersion
        {
            Id = versionId, EntryId = entryId, ProjectId = project.Id, Number = 1, Title = "超长的一条", Body = body,
            Kind = MemoryKind.Practice, Status = MemoryStatus.Active, Author = "lanxin", SourceTime = now, CreatedAt = now,
            ContentHash = MemoryRules.Hash(body)
        });
        await host.Db.SaveChangesAsync();

        // 读端不收超长的包：导出端先按同一个口径拒，别让人下到一个自己装不回去的包
        var error = await Assert.ThrowsAsync<GuanfuException>(() => Packages(host).ExportAsync(project.Id));
        Assert.Contains("正文超过", error.Message);
    }

    [Fact]
    public async Task 预览的指纹绑住包和项目_换个包或换个项目就不认()
    {
        using var host = new GuanfuTestHost();
        var memory = Memory(host);
        var source = await host.Projects.CreateAsync("甲");
        var target = await host.Projects.CreateAsync("乙");
        var other = await host.Projects.CreateAsync("丙");
        var entry = await memory.CreateAsync(source.Id, Text("发布前要验收", First), "lanxin");
        var packages = Packages(host);

        // 在乙预览了第 1 版；随后甲改了、又导出第 2 版。拿第 2 版配第 1 版的指纹提交：不合没看过的内容
        var first = (await packages.ExportAsync(source.Id)).Package;
        var seen = (await packages.PreviewAsync(target.Id, first)).Fingerprint;
        await memory.ReviseAsync(entry.Id, new MemoryEditInput(Body: Second), "lanxin");
        var second = (await packages.ExportAsync(source.Id)).Package;
        var rejected = await Assert.ThrowsAsync<GuanfuException>(() => packages.ImportAsync(target.Id, second, seen));
        Assert.Contains("重新预览", rejected.Message);
        Assert.Equal(0, await host.Db.MemoryEntries.CountAsync(item => item.ProjectId == target.Id));

        // 两个空项目对同一个包的打算一模一样，指纹也不能一样：乙的指纹不能拿去合丙
        var forTarget = (await packages.PreviewAsync(target.Id, first)).Fingerprint;
        var forOther = (await packages.PreviewAsync(other.Id, first)).Fingerprint;
        Assert.NotEqual(forTarget, forOther);
        await Assert.ThrowsAsync<GuanfuException>(() => packages.ImportAsync(other.Id, first, forTarget));
        Assert.Equal(0, await host.Db.MemoryEntries.CountAsync(item => item.ProjectId == other.Id));

        // 已经合成功的批次照旧：同一个包、同一份选择再提交，拿回原结果
        var merged = await packages.ImportAsync(target.Id, second, (await packages.PreviewAsync(target.Id, second)).Fingerprint);
        Assert.False(merged.Repeated);
        Assert.True((await packages.ImportAsync(target.Id, second, seen)).Repeated);
        _ = entry;
    }

    [Fact]
    public async Task 导入之后每一版的修订理由各是各的()
    {
        using var host = new GuanfuTestHost();
        var memory = Memory(host);
        var source = await host.Projects.CreateAsync("甲");
        var target = await host.Projects.CreateAsync("乙");
        var entry = await memory.CreateAsync(source.Id, Text("发布前要验收", First), "lanxin", note: "第一版的理由");
        await memory.ReviseAsync(entry.Id, new MemoryEditInput(Body: Second), "lanxin", note: "第二版的理由");
        await memory.ReviseAsync(entry.Id, new MemoryEditInput(Body: "第三版的正文。"), "lanxin", note: "第三版的理由");

        var package = (await Packages(host).ExportAsync(source.Id)).Package;
        var result = await Packages(host).ImportAsync(target.Id, package,
            (await Packages(host).PreviewAsync(target.Id, package)).Fingerprint);

        var imported = await memory.GetAsync(Assert.Single(result.Changes).Id);
        var notes = imported.Versions.OrderBy(version => version.Number).Select(version => version.Note).ToList();
        Assert.Equal(3, notes.Count);
        Assert.Contains("第一版的理由", notes[0]);
        Assert.Contains("合入", notes[0]);
        Assert.Equal("第二版的理由", notes[1]);
        Assert.Equal("第三版的理由", notes[2]);
    }

    [Fact]
    public async Task 分叉合并的第二父版本跟着包走_再迁一次还追得到()
    {
        using var host = new GuanfuTestHost();
        var memory = Memory(host);
        var first = await host.Projects.CreateAsync("甲");
        var second = await host.Projects.CreateAsync("乙");
        using var fresh = new GuanfuTestHost();
        var third = await fresh.Projects.CreateAsync("新机");
        var origin = await memory.CreateAsync(first.Id, Text("发布前要验收", First), "lanxin");
        var packages = Packages(host);
        var initial = (await packages.ExportAsync(first.Id)).Package;
        var local = Assert.Single((await packages.ImportAsync(second.Id, initial,
            (await packages.PreviewAsync(second.Id, initial)).Fingerprint)).Changes);

        // 两边各改过，乙采用了甲的那一版：合并版的第二父版本是甲那一支
        await memory.ReviseAsync(local.Id, new MemoryEditInput(Body: "乙自己的改法。"), "李四");
        await memory.ReviseAsync(origin.Id, new MemoryEditInput(Body: "甲后来的改法。"), "lanxin");
        var forked = (await packages.ExportAsync(first.Id)).Package;
        await packages.ImportAsync(second.Id, forked, (await packages.PreviewAsync(second.Id, forked)).Fingerprint,
            new Dictionary<Guid, string> { [origin.Id] = MemoryImportChoices.TakePackage });
        var merge = (await memory.GetAsync(local.Id)).Current;
        var adopted = (await memory.GetAsync(local.Id, Assert.IsType<Guid>(merge.OtherParentVersionId))).Selected;
        Assert.Equal("甲后来的改法。", adopted.Body);
        Assert.Equal("乙自己的改法。", (await memory.GetAsync(local.Id, merge.ParentVersionId)).Selected.Body);

        // 独立空库只拿到乙的包。两个父版本的正文都能在丙读到，原始的修订理由、时间也保留。
        var carried = (await packages.ExportAsync(second.Id)).Package;
        var target = Packages(fresh);
        var moved = Assert.Single((await target.ImportAsync(third.Id, carried,
            (await target.PreviewAsync(third.Id, carried)).Fingerprint)).Changes);
        var migrated = (await Memory(fresh).GetAsync(moved.Id)).Current;
        var oldLocal = (await Memory(fresh).GetAsync(moved.Id, Assert.IsType<Guid>(migrated.ParentVersionId))).Selected;
        var oldRemote = (await Memory(fresh).GetAsync(moved.Id, Assert.IsType<Guid>(migrated.OtherParentVersionId))).Selected;
        Assert.Equal("乙自己的改法。", oldLocal.Body);
        Assert.Equal((adopted.Body, adopted.Note, adopted.CreatedAt), (oldRemote.Body, oldRemote.Note, oldRemote.CreatedAt));

        // 甲已拥有第二条支线；接收乙的合并版应可快进。随后甲的新版本再给丙，沿同一条目接上。
        var back = await packages.PreviewAsync(first.Id, carried);
        Assert.Equal(1, back.ToFastForward);
        await packages.ImportAsync(first.Id, carried, back.Fingerprint);
        var backMerge = (await memory.GetAsync(origin.Id)).Current;
        Assert.Equal("乙自己的改法。", (await memory.GetAsync(origin.Id, backMerge.ParentVersionId)).Selected.Body);
        Assert.Equal("甲后来的改法。", (await memory.GetAsync(origin.Id, backMerge.OtherParentVersionId)).Selected.Body);
        await memory.ReviseAsync(origin.Id, new MemoryEditInput(Body: "甲乙确认后的第三种做法。"), "lanxin");
        var update = (await packages.ExportAsync(first.Id)).Package;
        var forward = await target.PreviewAsync(third.Id, update);
        Assert.Equal(1, forward.ToFastForward);
        await target.ImportAsync(third.Id, update, forward.Fingerprint);
        Assert.Equal("甲乙确认后的第三种做法。", (await Memory(fresh).GetAsync(moved.Id)).Current.Body);
        Assert.Equal(1, (await target.PreviewAsync(third.Id, carried)).Unchanged);
    }

    /// <summary>重打包：换掉其中一个文件。<paramref name="keepContent"/> 为假时不重算清单里的校验值。</summary>
    private static byte[] Rewrite(byte[] package, string name, byte[] content, bool keepContent)
    {
        using var input = new MemoryStream(package, writable: false);
        using var zip = new ZipArchive(input, ZipArchiveMode.Read);
        using var output = new MemoryStream();
        using (var rebuilt = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var existing in zip.Entries)
            {
                if (!keepContent && existing.FullName == name)
                {
                    continue;
                }

                using var stream = existing.Open();
                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                Write(rebuilt, existing.FullName, copy.ToArray());
            }

            Write(rebuilt, name, content);
        }

        return output.ToArray();

        static void Write(ZipArchive archive, string entryName, byte[] bytes)
        {
            var entry = archive.CreateEntry(entryName);
            using var target = entry.Open();
            target.Write(bytes, 0, bytes.Length);
        }
    }

    private sealed class FixedScope(MemberScope? scope) : ICurrentMemberScope
    {
        public MemberScope? Current => scope;
    }
}
