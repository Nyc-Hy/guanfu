using Microsoft.EntityFrameworkCore;
using Guanfu.Application.Services;
using Guanfu.Domain;

namespace Guanfu.Tests;

/// <summary>
/// 审计链的格式版本化。
///
/// **链的格式不能随便改** —— 改了就等于老记录的哈希全对不上，
/// 整条链当场报断裂。加字段时要给格式编版本：老记录按老格式算，
/// 新记录按新格式算，两代同处一条链里也验得过。
///
/// 这里钉三件事：
/// - 第 1 版的老记录照旧验得过（升级不能把老库搞坏）；
/// - 新记录带上「这把钥匙背后的人」，而且它进了哈希（改了验得出来）；
/// - 改掉成员名字 → 链报断裂（不能白改）。
/// </summary>
public sealed class AuditHashVersionTests
{
    [Fact]
    public async Task 新记录带成员且成员进了哈希()
    {
        using var host = new GuanfuTestHost();

        await host.Audit.RecordAsync(new ToolAuditEntry(
            "db_execute", "agent-a", null, null, "{}",
            RequiredApproval: true, ApprovalId: null,
            Outcome: "success", ResultSummary: "3 行",
            RowsAffected: 3, DurationMs: 12,
            MemberName: "张三"));

        var rows = await host.Audit.ListAsync();
        var row = Assert.Single(rows);

        Assert.Equal("张三", row.MemberName);

        var report = await host.Audit.VerifyChainAsync();
        Assert.True(report.Intact);
    }

    [Fact]
    public async Task 改了成员名字验链就断()
    {
        using var host = new GuanfuTestHost();

        await host.Audit.RecordAsync(new ToolAuditEntry(
            "db_execute", "agent-a", null, null, "{}",
            RequiredApproval: false, ApprovalId: null,
            Outcome: "success", ResultSummary: null,
            RowsAffected: null, DurationMs: 1,
            MemberName: "张三"));

        // 直接改库（模拟「拿到库文件的人改了内容」）
        await host.Db.Database.ExecuteSqlRawAsync(
            "UPDATE tool_call_audit SET MemberName = '李四'");

        var report = await host.Audit.VerifyChainAsync();

        Assert.False(report.Intact);
    }

    [Fact]
    public async Task 改版本号也验链就断()
    {
        using var host = new GuanfuTestHost();

        await host.Audit.RecordAsync(new ToolAuditEntry(
            "fs_list", "agent-a", null, null, "{}",
            RequiredApproval: false, ApprovalId: null,
            Outcome: "success", ResultSummary: null,
            RowsAffected: null, DurationMs: 1,
            MemberName: "张三"));

        // 版本号本身不在哈希里，但改它一样会被发现：
        // 版本对不上 → 算出来的哈希对不上。
        await host.Db.Database.ExecuteSqlRawAsync(
            "UPDATE tool_call_audit SET HashVersion = 1");

        var report = await host.Audit.VerifyChainAsync();

        Assert.False(report.Intact);
    }

    [Fact]
    public async Task 老记录按第一版格式照样验得过()
    {
        using var host = new GuanfuTestHost();

        // 手写一条「第 1 版格式」的记录（字段顺序与当年一模一样），
        // 模拟升级前就在库里的老数据。
        await host.Db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO tool_call_audit
                (Id, ToolName, CallerId, Arguments, RequiredApproval, Outcome, DurationMs, CreatedAt, Sequence, HashVersion)
            VALUES
                ('11111111-1111-1111-1111-111111111111', 'fs_list', 'agent-old', '{{}}', 0, 'success', 5, '2026-01-01 00:00:00', 1, 1)
            """);

        // 按第 1 版的算法算它的哈希 —— 算对了，说明老记录没被作废。
        var legacy = new ToolCallAudit
        {
            Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
            ToolName = "fs_list",
            CallerId = "agent-old",
            Arguments = "{}",
            RequiredApproval = false,
            Outcome = "success",
            DurationMs = 5,
            CreatedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            Sequence = 1,
            HashVersion = 1
        };

        legacy.Hash = ToolAuditService.ComputeHash(legacy, null);
        await host.Db.Database.ExecuteSqlRawAsync(
            "UPDATE tool_call_audit SET Hash = {0} WHERE Id = {1}",
            legacy.Hash,
            legacy.Id.ToString());

        var report = await host.Audit.VerifyChainAsync();

        Assert.True(report.Intact);
    }

    [Fact]
    public async Task 两代记录同处一条链也验得过()
    {
        using var host = new GuanfuTestHost();

        // 一条第 1 版的老记录
        await host.Db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO tool_call_audit
                (Id, ToolName, CallerId, Arguments, RequiredApproval, Outcome, DurationMs, CreatedAt, Sequence, HashVersion)
            VALUES
                ('22222222-2222-2222-2222-222222222222', 'fs_list', 'agent-old', '{{}}', 0, 'success', 5, '2026-01-01 00:00:00', 1, 1)
            """);

        var legacy = new ToolCallAudit
        {
            Id = Guid.Parse("22222222-2222-2222-2222-222222222222"),
            ToolName = "fs_list",
            CallerId = "agent-old",
            Arguments = "{}",
            Outcome = "success",
            DurationMs = 5,
            CreatedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            Sequence = 1,
            HashVersion = 1
        };

        legacy.Hash = ToolAuditService.ComputeHash(legacy, null);
        await host.Db.Database.ExecuteSqlRawAsync(
            "UPDATE tool_call_audit SET Hash = {0} WHERE Id = {1}",
            legacy.Hash,
            legacy.Id.ToString());

        // 后面接一条按当前版格式（第 3 版）写的新记录（它要链在老记录后面）
        await host.Audit.RecordAsync(new ToolAuditEntry(
            "db_execute", "agent-new", null, null, "{}",
            RequiredApproval: false, ApprovalId: null,
            Outcome: "success", ResultSummary: null,
            RowsAffected: null, DurationMs: 1,
            MemberName: "张三"));

        var report = await host.Audit.VerifyChainAsync();

        Assert.True(report.Intact);
        Assert.Equal(2, report.Chained);
    }

    // ---- 第 3 版：比第 2 版多算了「按哪张会话级写授权执行」 ----

    /// <summary>一条各列都有值的记录：三个版本拿同一条算，差的那一列才看得出来。</summary>
    private static ToolCallAudit Sample(int version) => new()
    {
        ToolName = "db_execute",
        CallerId = "agent-v",
        ProjectId = Guid.Parse("33333333-3333-3333-3333-333333333333"),
        TaskId = Guid.Parse("44444444-4444-4444-4444-444444444444"),
        Arguments = "{\"sql\":\"UPDATE dbo.T SET a = 1\"}",
        RequiredApproval = true,
        ApprovalId = Guid.Parse("55555555-5555-5555-5555-555555555555"),
        Outcome = "success",
        ResultSummary = "影响 3 行",
        RowsAffected = 3,
        DurationMs = 42,
        CreatedAt = new DateTimeOffset(2026, 6, 1, 12, 30, 0, TimeSpan.FromHours(8)),
        Sequence = 7,
        HashVersion = version,
        MemberName = "张三",
        SessionWriteGrantId = Guid.Parse("66666666-6666-6666-6666-666666666666")
    };

    [Fact]
    public void 老版本的哈希值一个字都没变()
    {
        // 升到第 3 版时第 1、2 版的算法一个字都不能动 —— 变了就是全用户的库当场「坏了」。
        // 这三个值不是拿现在的代码算出来再贴回去的，是按各版的字段定义独立算的
        // （逐字段用 U+001F 拼起来再做 SHA-256）：实现对不对，拿它们对。
        Assert.Equal(
            "f271b5783f24df1698b81dae2f8da2f342cb946e69fb5e0e166c0e9ab4f82111",
            ToolAuditService.ComputeHash(Sample(1), "prev"));
        Assert.Equal(
            "e335a80531117cab5e99bb56939fa7cc0635e9f2a99a7c1377bf31ab6e6adbaf",
            ToolAuditService.ComputeHash(Sample(2), "prev"));
        Assert.Equal(
            "35e7cd0a2fad5d743047c382dc10eb0c31f267b18424a03007e77b3ebc0f8e42",
            ToolAuditService.ComputeHash(Sample(3), "prev"));
    }

    [Fact]
    public void 授权号没进第2版的哈希_进了第3版的()
    {
        var withGrant = Sample(3);
        var withoutGrant = Sample(3);
        withoutGrant.SessionWriteGrantId = null;

        // 第 3 版：授权号变了哈希就变（改了验得出来）
        Assert.NotEqual(
            ToolAuditService.ComputeHash(withGrant, "prev"),
            ToolAuditService.ComputeHash(withoutGrant, "prev"));

        // 第 2 版：根本不算这一列
        withGrant.HashVersion = 2;
        withoutGrant.HashVersion = 2;
        Assert.Equal(
            ToolAuditService.ComputeHash(withGrant, "prev"),
            ToolAuditService.ComputeHash(withoutGrant, "prev"));
    }

    [Fact]
    public async Task 三代记录同处一条链也验得过_改授权号链就断()
    {
        using var host = new GuanfuTestHost();

        // 第 1 版：链启用后最早的那批
        await host.Db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO tool_call_audit
                (Id, ToolName, CallerId, Arguments, RequiredApproval, Outcome, DurationMs, CreatedAt, Sequence, HashVersion)
            VALUES
                ('77777777-7777-7777-7777-777777777777', 'fs_list', 'agent-old', '{{}}', 0, 'success', 5, '2026-01-01 00:00:00', 1, 1)
            """);

        var legacy = new ToolCallAudit
        {
            Id = Guid.Parse("77777777-7777-7777-7777-777777777777"),
            ToolName = "fs_list",
            CallerId = "agent-old",
            Arguments = "{}",
            Outcome = "success",
            DurationMs = 5,
            CreatedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            Sequence = 1,
            HashVersion = 1
        };

        legacy.Hash = ToolAuditService.ComputeHash(legacy, null);
        await host.Db.Database.ExecuteSqlRawAsync(
            "UPDATE tool_call_audit SET Hash = {0} WHERE Id = {1}",
            legacy.Hash,
            legacy.Id.ToString());

        // 第 2 版：加了成员那一列之后、这次升级之前写进去的
        await host.Db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO tool_call_audit
                (Id, ToolName, CallerId, Arguments, RequiredApproval, Outcome, DurationMs, CreatedAt, Sequence, HashVersion, MemberName)
            VALUES
                ('88888888-8888-8888-8888-888888888888', 'db_query', 'agent-v2', '{{}}', 0, 'success', 9, '2026-01-02 00:00:00', 2, 2, '张三')
            """);

        var second = new ToolCallAudit
        {
            Id = Guid.Parse("88888888-8888-8888-8888-888888888888"),
            ToolName = "db_query",
            CallerId = "agent-v2",
            Arguments = "{}",
            Outcome = "success",
            DurationMs = 9,
            CreatedAt = new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero),
            Sequence = 2,
            HashVersion = 2,
            MemberName = "张三"
        };

        second.Hash = ToolAuditService.ComputeHash(second, legacy.Hash);
        await host.Db.Database.ExecuteSqlRawAsync(
            "UPDATE tool_call_audit SET PrevHash = {0}, Hash = {1} WHERE Id = {2}",
            legacy.Hash,
            second.Hash,
            second.Id.ToString());

        // 第 3 版：现在写的新记录，带着授权号
        await host.Audit.RecordAsync(new ToolAuditEntry(
            "db_execute", "agent-new", null, null, "{}",
            RequiredApproval: true, ApprovalId: null,
            Outcome: "success", ResultSummary: "按会话级授权执行",
            RowsAffected: 1, DurationMs: 1,
            MemberName: "张三",
            SessionWriteGrantId: Guid.Parse("66666666-6666-6666-6666-666666666666")));

        var report = await host.Audit.VerifyChainAsync();
        Assert.True(report.Intact);
        Assert.Equal(3, report.Chained);

        // 拿到库文件的人想把「按哪张授权执行」改成别的：链报断裂
        await host.Db.Database.ExecuteSqlRawAsync(
            "UPDATE tool_call_audit SET SessionWriteGrantId = '99999999-9999-9999-9999-999999999999' WHERE HashVersion = 3");

        Assert.False((await host.Audit.VerifyChainAsync()).Intact);
    }
}
