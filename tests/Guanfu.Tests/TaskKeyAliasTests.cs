using System.Data.Common;
using Guanfu.Application;
using Guanfu.Application.Services;
using Guanfu.Domain;
using Guanfu.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Guanfu.Tests;

/// <summary>
/// 任务的旧编号别名。
///
/// 迁移 / 重排之后旧号没人认领了：PR 标题、聊天记录、文档里写的还是旧号。
/// 这里钉住三件事：
/// ① 旧号能查到任务（归一化口径与任务编号一致）；
/// ② 别名不能占用别的任务**现行**的编号，也不能一个旧号指向两条任务；
/// ③ 登记会进事件账本（带结构化 Payload）。
/// </summary>
public sealed class TaskKeyAliasTests
{
    private static TaskKeyAliasService NewService(GuanfuTestHost host) => new(host.Db, host.Clock);

    [Fact]
    public async Task 登记后按旧号能解析到任务()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("迁移项目");
        var task = await host.Tasks.CreateAsync(project.Id, "老需求");

        var alias = await NewService(host).RegisterAsync(task.Id, "OLD-001", "agent-a", "从旧库迁过来");

        Assert.Equal("OLD-001", alias.AliasKey);
        Assert.Equal(task.Id, alias.TaskId);
        Assert.Equal("agent-a", alias.CreatedBy);

        // 归一化：连字符与大小写都无所谓
        var resolved = await NewService(host).ResolveAsync(project.Id, "old001");
        var hit = Assert.Single(resolved);
        Assert.Equal(task.Id, hit.TaskId);

        var listed = await NewService(host).ListAsync(task.Id);
        Assert.Single(listed);
    }

    [Fact]
    public async Task 登记会进事件账本并带结构化载荷()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("迁移项目");
        var task = await host.Tasks.CreateAsync(project.Id, "老需求");

        await NewService(host).RegisterAsync(task.Id, "OLD-9", "agent-a", "重排前的老号");

        var events = await host.Tasks.ListEventsAsync(task.Id);
        var registered = Assert.Single(events, e => e.EventType == TaskEventTypes.KeyAliasRegistered);
        Assert.Contains("OLD-9", registered.Note);
        Assert.NotNull(registered.Payload);
        Assert.Contains("\"aliasKey\":\"OLD-9\"", registered.Payload);
    }

    [Fact]
    public async Task 旧号不能占用别的任务现行的编号()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("迁移项目");
        var first = await host.Tasks.CreateAsync(project.Id, "第一条");
        var second = await host.Tasks.CreateAsync(project.Id, "第二条");

        // second 的现行编号是 REQ-002 —— 不能把它登记成 first 的旧号
        var error = await Assert.ThrowsAsync<GuanfuException>(
            () => NewService(host).RegisterAsync(first.Id, second.Key!));

        Assert.Contains("现行编号", error.Message);
        Assert.Contains(second.Key!, error.Message);
    }

    [Fact]
    public async Task 自己的现行编号不用登记成旧号()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("迁移项目");
        var task = await host.Tasks.CreateAsync(project.Id, "老需求");

        var error = await Assert.ThrowsAsync<GuanfuException>(
            () => NewService(host).RegisterAsync(task.Id, task.Key!));

        Assert.Contains("不用登记", error.Message);
    }

    [Fact]
    public async Task 一个旧号只能指向一条任务()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("迁移项目");
        var first = await host.Tasks.CreateAsync(project.Id, "第一条");
        var second = await host.Tasks.CreateAsync(project.Id, "第二条");

        await NewService(host).RegisterAsync(first.Id, "LEGACY-1");

        var error = await Assert.ThrowsAsync<GuanfuException>(
            () => NewService(host).RegisterAsync(second.Id, "legacy-1"));

        Assert.Contains("已经登记给另一条任务", error.Message);
    }

    [Fact]
    public async Task 同一个任务重复登记同一个旧号是幂等的()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("迁移项目");
        var task = await host.Tasks.CreateAsync(project.Id, "老需求");

        var first = await NewService(host).RegisterAsync(task.Id, "LEGACY-1");
        var again = await NewService(host).RegisterAsync(task.Id, "legacy-1");

        Assert.Equal(first.Id, again.Id);
        Assert.Single(await NewService(host).ListAsync(task.Id));
    }

    [Fact]
    public async Task 别的项目的旧号查不到()
    {
        using var host = new GuanfuTestHost();
        var mine = await host.Projects.CreateAsync("我的项目");
        var other = await host.Projects.CreateAsync("别的项目");
        var task = await host.Tasks.CreateAsync(mine.Id, "老需求");

        await NewService(host).RegisterAsync(task.Id, "LEGACY-1");

        Assert.Empty(await NewService(host).ResolveAsync(other.Id, "LEGACY-1"));
        Assert.Single(await NewService(host).ResolveAsync(mine.Id, "LEGACY-1"));
    }

    [Fact]
    public async Task 空旧号与控制字符被拒()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("迁移项目");
        var task = await host.Tasks.CreateAsync(project.Id, "老需求");

        await Assert.ThrowsAsync<GuanfuException>(() => NewService(host).RegisterAsync(task.Id, "  "));
        await Assert.ThrowsAsync<GuanfuException>(() => NewService(host).RegisterAsync(task.Id, "---"));
        await Assert.ThrowsAsync<GuanfuException>(() => NewService(host).RegisterAsync(task.Id, "A\u0001B"));
    }

    [Fact]
    public async Task 删掉别名后旧号又查不到了()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("迁移项目");
        var task = await host.Tasks.CreateAsync(project.Id, "老需求");

        var alias = await NewService(host).RegisterAsync(task.Id, "LEGACY-1");
        await NewService(host).RemoveAsync(alias.Id);

        Assert.Empty(await NewService(host).ResolveAsync(project.Id, "LEGACY-1"));
        Assert.Empty(await NewService(host).ListAsync(task.Id));
    }

    [Fact]
    public async Task 删除旧号也进账本()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("迁移项目");
        var task = await host.Tasks.CreateAsync(project.Id, "老需求");
        var alias = await NewService(host).RegisterAsync(task.Id, "LEGACY-1");

        await NewService(host).RemoveAsync(alias.Id, actor: "agent-b", source: TaskEventSource.Agent);

        var events = await host.Tasks.ListEventsAsync(task.Id);
        var removed = Assert.Single(events, e => e.EventType == TaskEventTypes.KeyAliasRemoved);
        // 删完就查不到这条旧号指过谁了 —— 账上得留得下「谁、删的哪个、当时指哪条」
        Assert.Contains("LEGACY-1", removed.Note);
        Assert.Contains(task.Key!, removed.Note);
        Assert.Equal("agent-b", removed.Actor);
        Assert.Equal(nameof(TaskEventSource.Agent), removed.Source);
        Assert.Contains("\"aliasKey\":\"LEGACY-1\"", removed.Payload);
    }

    [Fact]
    public async Task 两个请求同时删同一条旧号_账上只记一笔()
    {
        // 并发要的是「一个在读、另一个能写」：内存库只有一条连接，这里用文件库 + WAL。
        // 收摊交给 TestDirectory（清连接池 + 带重试）。
        var path = TestDirectory.Reserve("wb-alias-race-") + ".db";
        try
        {
            var clock = new GuanfuTestHost.TestClock(DateTimeOffset.UtcNow);
            Guid taskId;
            Guid aliasId;

            await using (var seed = NewFileContext(path))
            {
                await seed.Database.EnsureCreatedAsync();
                var (tasks, aliases) = NewFileServices(seed, clock);
                var project = await new ProjectService(seed, clock).CreateAsync("迁移项目");
                var task = await tasks.CreateAsync(project.Id, "老需求");
                aliasId = (await aliases.RegisterAsync(task.Id, "LEGACY-1")).Id;
                taskId = task.Id;
            }

            Assert.True(
                string.Equals("wal", JournalMode(path), StringComparison.OrdinalIgnoreCase),
                "前提没成立：库不在 WAL 模式，B 的写会被 A 的读挡住");

            // 请求 B：趁请求 A「读完了旧号、还没开始写」的那一刻，把旧号删掉并提交
            await using var rivalContext = NewFileContext(path);
            var (_, rival) = NewFileServices(rivalContext, clock);
            var rivalDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            // 请求 A：带着拦截器，那一读执行完先让 B 删，自己再接着往下走
            await using var lateContext = NewFileContext(path, new RivalDeletesAfterRead(rival, aliasId, rivalDone));
            var late = new TaskKeyAliasService(lateContext, clock);

            // A 手里的旧号已经被 B 删了：删到 0 行，报「找不到」，不记账
            var outcome = await Record.ExceptionAsync(() => late.RemoveAsync(aliasId));
            Assert.True(rivalDone.Task.IsCompleted, "前提没成立：B 没有插在 A 的读与写之间");

            // 账上只有 B 的那一笔「删除」—— A 删到 0 行，不能再记一笔
            var removed = await lateContext.StatusEvents.AsNoTracking()
                .Where(e => e.TaskId == taskId && e.EventType == TaskEventTypes.KeyAliasRemoved)
                .ToListAsync();
            Assert.True(removed.Count == 1, $"账上该只有一笔「删除」（实际 {removed.Count} 笔）");
            Assert.IsType<NotFoundException>(outcome);
        }
        finally
        {
            TestDirectory.Delete(path);
        }
    }

    /// <summary>
    /// 文件库上的一个上下文。
    ///
    /// 连接**不走连接池**（Pooling=False）：关掉就是真的关，临时库不会被池里的连接握着删不掉；
    /// WAL 由 <see cref="SqliteWalInterceptor"/> 在每条连接打开时设一遍（与生产同一个拦截器）。
    /// </summary>
    private static GuanfuDbContext NewFileContext(string path, params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<GuanfuDbContext>()
            .UseSqlite($"Filename={path};Pooling=False")
            .AddInterceptors(new SqliteWalInterceptor())
            .AddInterceptors(interceptors)
            .Options);

    private static string JournalMode(string path)
    {
        using var connection = new SqliteConnection($"Filename={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode;";
        return (string)command.ExecuteScalar()!;
    }

    /// <summary>文件库上的一套服务（与 GuanfuTestHost 同样的装配）。</summary>
    private static (TaskService Tasks, TaskKeyAliasService Aliases) NewFileServices(
        GuanfuDbContext db, IClock clock)
    {
        var git = new GuanfuTestHost.FakeGitInspector();
        var specs = new ProjectSpecService(db, clock);
        var reviews = new ReviewService(db, clock, git, specs);
        return (new TaskService(db, clock, git, reviews), new TaskKeyAliasService(db, clock));
    }

    /// <summary>
    /// 请求 A 的那一读执行完（行还没取走）时，让请求 B 把这条旧号删掉并提交 ——
    /// 复现「A 读到旧号 → B 删掉 → A 才开始写」这个交错。
    /// </summary>
    private sealed class RivalDeletesAfterRead(
        TaskKeyAliasService rival, Guid aliasId, TaskCompletionSource done) : DbCommandInterceptor
    {
        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (!done.Task.IsCompleted
                && command.CommandText.Contains("task_key_aliases", StringComparison.Ordinal))
            {
                await rival.RemoveAsync(aliasId, cancellationToken);
                done.TrySetResult();
            }

            return result;
        }
    }

    [Fact]
    public async Task MCP_里登记的旧号记成是_agent_干的()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("迁移项目");
        var task = await host.Tasks.CreateAsync(project.Id, "老需求");

        var tools = new Guanfu.Mcp.TaskKeyAliasMcpTools(NewService(host), host.Tasks);
        var result = await tools.RegisterAsync(taskId: task.Id, oldKey: "LEGACY-1");

        Assert.True(result.Ok);
        var registered = Assert.Single(
            await host.Tasks.ListEventsAsync(task.Id), e => e.EventType == TaskEventTypes.KeyAliasRegistered);
        Assert.Equal(nameof(TaskEventSource.Agent), registered.Source);

        // 界面上登记的才是「人」
        await NewService(host).RegisterAsync(task.Id, "LEGACY-2");
        var second = Assert.Single(
            await host.Tasks.ListEventsAsync(task.Id), e => e.Note is not null && e.Note.Contains("LEGACY-2"));
        Assert.Equal(nameof(TaskEventSource.Human), second.Source);
    }

    [Fact]
    public async Task MCP_登记旧编号时登记人回落到请求头里的_agent()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("迁移项目");
        var task = await host.Tasks.CreateAsync(project.Id, "老需求");

        // 取身份用真的那一个：单人本机模式下 agent 没有凭证，
        // 「是谁」只在请求头 X-Guanfu-Agent 里 —— 与别的工具回落到同一个地方
        var accessor = new Guanfu.Mcp.AgentSessionAccessor(
            new HeaderOnlyHttpContextAccessor("agent-x"), sessions: null);
        var tools = new Guanfu.Mcp.TaskKeyAliasMcpTools(NewService(host), host.Tasks, sessions: accessor);

        var result = await tools.RegisterAsync(taskId: task.Id, oldKey: "LEGACY-1");

        Assert.True(result.Ok, result.Error);
        // 以前这里是空的：界面上登记人只剩「—」，流水里的 actor 也是空的
        Assert.Equal("agent-x", result.Alias!.CreatedBy);

        var registered = Assert.Single(
            await host.Tasks.ListEventsAsync(task.Id), e => e.EventType == TaskEventTypes.KeyAliasRegistered);
        Assert.Equal("agent-x", registered.Actor);
    }

    [Fact]
    public async Task 登记过的旧号不能再给新任务当现行编号()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("迁移项目");
        var task = await host.Tasks.CreateAsync(project.Id, "老需求");
        await NewService(host).RegisterAsync(task.Id, "REQ-009");

        // 旧号不能占用现行编号、现行编号也不能占用旧号 —— 两边只拦一边，这个号就会同时指两条任务
        var error = await Assert.ThrowsAsync<GuanfuException>(
            () => host.Tasks.CreateAsync(project.Id, "新活", key: "req009"));

        Assert.Contains("旧编号", error.Message);
        Assert.Equal(1, await host.Db.Tasks.CountAsync(t => t.ProjectId == project.Id));
    }

    [Fact]
    public async Task 自动排号跳过登记过的旧号()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("迁移项目");
        var first = await host.Tasks.CreateAsync(project.Id, "第一条");
        var second = await host.Tasks.CreateAsync(project.Id, "第二条");
        Assert.Equal("REQ-002", second.Key);

        // 重排时把老三并进了老二，老三的号登记成旧号
        await NewService(host).RegisterAsync(second.Id, "REQ-003");

        var third = await host.Tasks.CreateAsync(project.Id, "第三条");
        var fourth = await host.Tasks.CreateAsync(project.Id, "第四条");

        Assert.Equal("REQ-004", third.Key);
        Assert.Equal("REQ-005", fourth.Key);
        // 老号照旧指回老二，不会被新任务抢走
        Assert.Equal(second.Id, Assert.Single(await NewService(host).ResolveAsync(project.Id, "REQ-003")).TaskId);
    }

    [Fact]
    public async Task 别的前缀的旧号不影响排号()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("迁移项目");
        var task = await host.Tasks.CreateAsync(project.Id, "第一条");
        await NewService(host).RegisterAsync(task.Id, "LEGACY-3");

        Assert.Equal("REQ-002", (await host.Tasks.CreateAsync(project.Id, "第二条")).Key);
    }

    [Fact]
    public async Task 看不见的任务的旧号解析不到()
    {
        using var host = new GuanfuTestHost();
        var members = new MemberService(host.Db, host.Clock);
        var alice = await members.CreateAsync("alice", "爱丽丝", "password-1");
        var bob = await members.CreateAsync("bob", "鲍勃", "password-2");

        var project = await host.Projects.CreateAsync("迁移项目");
        var theirs = await host.Tasks.CreateAsync(project.Id, "别人的活");
        await host.Tasks.SetAssignmentAsync(theirs.Id, "鲍勃", assigneeMemberId: bob.Id);

        await NewService(host).RegisterAsync(theirs.Id, "LEGACY-1");

        var scoped = new TaskKeyAliasService(host.Db, host.Clock,
            new FakeScope(new MemberScope(alice.Id, "alice", "爱丽丝", MemberRole.Member)));

        Assert.Empty(await scoped.ResolveAsync(project.Id, "LEGACY-1"));
        await Assert.ThrowsAsync<NotFoundException>(() => scoped.ListAsync(theirs.Id));
    }

    [Fact]
    public async Task 按编号找任务认不到现行编号时认旧号()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("迁移项目");
        var task = await host.Tasks.CreateAsync(project.Id, "老需求");
        await NewService(host).RegisterAsync(task.Id, "OLD-001", "agent-a", "从旧库迁过来");

        var tools = new Guanfu.Mcp.GuanfuMcpTools(
            host.Projects, host.Tasks, host.Approvals, host.Audit, host.Dependencies, host.Exports,
            db: host.Db, keyAliases: NewService(host));

        // 现行编号照旧能查到
        var current = await tools.GetTaskByKeyAsync(project.Id, task.Key);
        Assert.True(current.Ok);
        Assert.Null(current.MatchedAlias);

        // 旧号也能查到，并带回旧号与说明
        var aliased = await tools.GetTaskByKeyAsync(project.Id, "old001");
        Assert.True(aliased.Ok);
        Assert.Equal(task.Id, Assert.Single(aliased.Tasks!).Id);
        Assert.Equal("OLD-001", aliased.MatchedAlias);
        Assert.Equal("从旧库迁过来", aliased.MatchedAliasNote);
    }

    [Fact]
    public async Task 查不到时纠正清单里带着旧号()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("迁移项目");
        var task = await host.Tasks.CreateAsync(project.Id, "老需求");
        await NewService(host).RegisterAsync(task.Id, "OLD-001");

        var tools = new Guanfu.Mcp.GuanfuMcpTools(
            host.Projects, host.Tasks, host.Approvals, host.Audit, host.Dependencies, host.Exports,
            db: host.Db, keyAliases: NewService(host));

        var missing = await tools.GetTaskByKeyAsync(project.Id, "REQ-999");

        Assert.False(missing.Ok);
        Assert.Contains("旧编号别名都查过了", missing.Error);
        Assert.Contains("OLD-001", missing.AvailableKeys!);
        Assert.Contains(task.Key!, missing.AvailableKeys!);
    }

    /// <summary>
    /// 现行编号与旧号在两张表里，唯一索引拦不住跨表的冲突（规矩 12），
    /// 靠的是两边都进同一个项目的编号空间锁。这里钉住「两边确实都进这把锁」——
    /// 有人先占着锁时，建任务与登记旧号都得等；锁一放就照常走完。
    ///
    /// （不写成「并发跑几百轮看有没有撞上」：实测那类写法撞不进
    /// 「两个检查都通过」的窗口，拆掉互斥也照样全绿 —— 空测试比没测试更糟。）
    /// </summary>
    [Fact]
    public async Task 建任务与登记旧号都进同一个项目的编号空间锁()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("并发项目");
        var seed = await host.Tasks.CreateAsync(project.Id, "第一条");
        var aliases = NewService(host);

        // 建任务：占着锁时得等
        var held = await TaskKeySpaceLock.AcquireAsync(project.Id);
        var creating = host.Tasks.CreateAsync(project.Id, "被挡住的活", key: "REQ-900");
        await Task.Delay(200);
        Assert.False(creating.IsCompleted, "建任务没等编号空间的锁 —— 查完就写，中间能被别人插进来。");

        held.Dispose();
        Assert.Equal("REQ-900", (await creating).Key);

        // 登记旧号：同样得等
        var heldAgain = await TaskKeySpaceLock.AcquireAsync(project.Id);
        var registering = aliases.RegisterAsync(seed.Id, "OLD-900");
        await Task.Delay(200);
        Assert.False(registering.IsCompleted, "登记旧号没等编号空间的锁 —— 同上。");

        heldAgain.Dispose();
        Assert.Equal("OLD-900", (await registering).AliasKey);

        // 别的项目不受影响：编号空间是按项目分的
        var otherHeld = await TaskKeySpaceLock.AcquireAsync(project.Id);
        var other = await host.Projects.CreateAsync("别的项目");
        Assert.Equal("REQ-001", (await host.Tasks.CreateAsync(other.Id, "别的项目的活")).Key);
        otherHeld.Dispose();
    }

    private sealed class FakeScope(MemberScope? scope) : ICurrentMemberScope
    {
        public MemberScope? Current { get; set; } = scope;
    }

    /// <summary>一个只有 X-Guanfu-Agent 请求头的调用（没绑会话、没凭证）。</summary>
    private sealed class HeaderOnlyHttpContextAccessor(string agentHeader) : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; } = Create(agentHeader);

        private static HttpContext Create(string agentHeader)
        {
            var context = new DefaultHttpContext();
            context.Request.Headers["X-Guanfu-Agent"] = agentHeader;
            return context;
        }
    }
}
