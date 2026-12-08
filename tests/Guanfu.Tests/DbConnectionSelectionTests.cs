using Guanfu.Application.Services;
using Guanfu.Domain;

namespace Guanfu.Tests;

/// <summary>
/// 默认连接建完就改不了（2026-12-08 外部实测）：双库的活只能把第二个库建成默认、把第一个挤下去。
/// 现在能在连接管理页换 —— 与新建连接同权，REST 要人工凭证。
/// </summary>
public class DbConnectionSelectionTests
{
    /// <summary>一个项目两个库：UAT 是默认，SIT 不是。</summary>
    private static async Task<(Guid ProjectId, DbConnectionConfig Uat, DbConnectionConfig Sit)> TwoDatabasesAsync(
        GuanfuTestHost host)
    {
        var project = await host.Projects.CreateAsync("双库");
        var uat = await host.DbConnections.CreateAsync(project.Id, "UAT", "srv-uat", "uat", null, null);
        var sit = await host.DbConnections.CreateAsync(project.Id, "CEP-SIT", "srv-sit", "sit", null, null, isDefault: false);

        return (project.Id, uat, sit);
    }

    // ---- 设为默认 ----

    [Fact]
    public async Task 设为默认后原来那个让位()
    {
        using var host = new GuanfuTestHost();
        var (projectId, uat, sit) = await TwoDatabasesAsync(host);

        var updated = await host.DbConnections.SetDefaultAsync(projectId, sit.Id);

        Assert.True(updated.IsDefault);
        var list = await host.DbConnections.ListAsync(projectId);
        Assert.False(list.Single(c => c.Id == uat.Id).IsDefault);
        Assert.True(list.Single(c => c.Id == sit.Id).IsDefault);
        Assert.Single(list.Where(c => c.IsDefault));

        // agent 不指定连接时取到的就是新默认
        var resolved = await host.DbConnections.GetAsync(projectId);
        Assert.Equal(sit.Id, resolved!.Id);
    }

    [Fact]
    public async Task 已经是默认的再设一次不报错_仍然只有一个默认()
    {
        using var host = new GuanfuTestHost();
        var (projectId, _, sit) = await TwoDatabasesAsync(host);
        await host.DbConnections.SetDefaultAsync(projectId, sit.Id);

        var again = await host.DbConnections.SetDefaultAsync(projectId, sit.Id);

        Assert.True(again.IsDefault);
        var list = await host.DbConnections.ListAsync(projectId);
        Assert.Single(list.Where(c => c.IsDefault));
    }

    [Fact]
    public async Task 设为默认只认本项目自己的连接()
    {
        using var host = new GuanfuTestHost();
        var (projectId, uat, _) = await TwoDatabasesAsync(host);
        var other = await host.Projects.CreateAsync("别的项目");
        var foreign = await host.DbConnections.CreateAsync(other.Id, "OTHER", "srv-other", "other", null, null);

        await Assert.ThrowsAsync<NotFoundException>(
            () => host.DbConnections.SetDefaultAsync(projectId, foreign.Id));

        // 原来的默认没动
        Assert.True((await host.DbConnections.GetAsync(projectId))!.IsDefault);
        Assert.Equal(uat.Id, (await host.DbConnections.GetAsync(projectId))!.Id);
    }
}
