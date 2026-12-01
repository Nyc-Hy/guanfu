using Microsoft.EntityFrameworkCore;
using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;
using Guanfu.Infrastructure;

namespace Guanfu.Tests;

/// <summary>
/// 三个规约表（项目 / 迭代版本 / 工作区）各自只挂一条到所属对象的关系。
///
/// 以前关系配置里只写了所属对象那一侧的导航，规约自己那个导航（spec.Project 等）没被配进去，
/// EF 按约定又给它造了一条关系 —— 外键是一列永远为空的影子列（ProjectId1 等）：
/// 启动日志里三条警告，库里三张表各多一列。更要紧的是规约的导航从此指向那条空关系，
/// 读 spec.Milestone 永远是 null：里程碑规约的返回里 ProjectId 因此一直是空的 GUID。
/// </summary>
public class SpecRelationshipTests
{
    [Fact]
    public void 规约表各只有一条关系_没有影子外键()
    {
        using var db = NewDb();

        AssertSingleRelationship(db, typeof(ProjectSpec), nameof(ProjectSpec.Project), "ProjectId");
        AssertSingleRelationship(db, typeof(MilestoneSpec), nameof(MilestoneSpec.Milestone), "MilestoneId");
        AssertSingleRelationship(db, typeof(WorkspaceSpec), nameof(WorkspaceSpec.Workspace), "WorkspaceId");
    }

    [Fact]
    public void 文档的三条归属关系各只有一条_没有影子外键()
    {
        using var db = NewDb();

        // 文档挂在任务 / 迭代版本 / 项目三者之一上：三条一对一所属关系（对下属一对多），
        // 每条两侧的导航都配全了 —— 少写一侧就会多出一条带影子外键的关系
        var entity = db.Model.FindEntityType(typeof(Document))!;
        var foreignKeys = entity.GetForeignKeys().ToList();

        Assert.Equal(3, foreignKeys.Count);

        Assert.Equal(
            ["Milestone", "Project", "Task"],
            foreignKeys.Select(k => k.DependentToPrincipal!.Name).OrderBy(name => name, StringComparer.Ordinal));

        Assert.All(foreignKeys, relationship => Assert.NotNull(relationship.PrincipalToDependent));
        Assert.Empty(entity.GetProperties().Where(p => p.IsShadowProperty()));
    }

    [Fact]
    public async Task 里程碑规约的返回里带着正确的项目()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var milestone = await host.Milestones.CreateAsync(project.Id, "12月版本");
        var specs = new ProjectSpecService(host.Db, host.Clock);

        await specs.UpdateForMilestoneAsync(project.Id, milestone.Id, new ProjectSpecInput(
            DefinitionOfDone: ["额外写迁移说明"]));

        var loaded = await specs.GetForMilestoneAsync(project.Id, milestone.Id);

        // 以前这里是空的 GUID：映射时读 spec.Milestone，而那个导航挂在一条永远空着的关系上
        Assert.Equal(project.Id, loaded.ProjectId);
        Assert.NotEqual(Guid.Empty, loaded.ProjectId);
    }

    private static GuanfuDbContext NewDb() => new(
        new DbContextOptionsBuilder<GuanfuDbContext>().UseSqlite("Data Source=:memory:").Options);

    private static void AssertSingleRelationship(GuanfuDbContext db, Type type, string navigation, string foreignKey)
    {
        var entity = db.Model.FindEntityType(type)!;
        var foreignKeys = entity.GetForeignKeys().ToList();

        Assert.True(foreignKeys.Count == 1,
            $"{type.Name} 有 {foreignKeys.Count} 条关系（应为 1）：" +
            string.Join("；", foreignKeys.Select(k => string.Join(",", k.Properties.Select(p => p.Name)))));

        var relationship = foreignKeys[0];
        Assert.Equal(foreignKey, Assert.Single(relationship.Properties).Name);
        Assert.Equal(navigation, relationship.DependentToPrincipal?.Name);

        var shadowColumns = entity.GetProperties().Where(p => p.IsShadowProperty()).Select(p => p.Name).ToList();
        Assert.Empty(shadowColumns);
    }
}
