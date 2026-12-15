using System.Text;
using Guanfu.Application;
using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;
using Guanfu.Infrastructure;
using Guanfu.Web.Api;

namespace Guanfu.Tests;

/// <summary>
/// 迭代级「脚本导出目录」：默认落在 桌面\&lt;迭代版本号&gt;脚本，
/// 迭代上可以另配一个目录；落盘前的校验与「哪些产物算脚本」也在这里钉住。
/// </summary>
public class ScriptExportDirectoryTests : IDisposable
{
    private readonly string _root = TestDirectory.Create("wb-script-export-");

    public void Dispose()
    {
        TestDirectory.Delete(_root);
        GC.SuppressFinalize(this);
    }

    private static string Desktop()
    {
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        return string.IsNullOrWhiteSpace(desktop)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop")
            : desktop;
    }

    [Fact]
    public void 默认目录是桌面下的迭代版本号脚本文件夹()
    {
        Assert.Equal(Path.Combine(Desktop(), "v1.2.0脚本"), ScriptExportDirectory.DefaultFor("v1.2.0"));
        // 没名字的迭代也得有地方落，不能变成「桌面/脚本」
        Assert.Equal(Path.Combine(Desktop(), "未命名迭代脚本"), ScriptExportDirectory.DefaultFor("   "));
    }

    [Fact]
    public void 迭代名里的非法字符被替换不会逃出桌面()
    {
        var directory = ScriptExportDirectory.DefaultFor("v1/2:RC");

        Assert.Equal(Path.GetDirectoryName(directory), PathBoundary.Normalize(Path.GetFullPath(Desktop())));
        Assert.Equal("v1_2_RC脚本", Path.GetFileName(directory));
    }

    [Fact]
    public void 配了就用配的_没配用默认()
    {
        var configured = Path.Combine(_root, "export");
        var expected = PathBoundary.Normalize(Path.GetFullPath(configured));

        Assert.Equal(expected, ScriptExportDirectory.Effective(configured, "v1"));
        Assert.Equal(ScriptExportDirectory.DefaultFor("v1"), ScriptExportDirectory.Effective(null, "v1"));
        Assert.Equal(ScriptExportDirectory.DefaultFor("v1"), ScriptExportDirectory.Effective("   ", "v1"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void 空目录给不出来(string? directory)
    {
        var error = Assert.Throws<GuanfuException>(() => ScriptExportDirectory.NormalizeConfigured(directory));
        Assert.Contains("不能为空", error.Message);
    }

    [Fact]
    public void 相对路径要拒绝()
    {
        var error = Assert.Throws<GuanfuException>(() => ScriptExportDirectory.NormalizeConfigured("scripts/out"));

        Assert.Contains("绝对路径", error.Message);
    }

    [Fact]
    public void 文件系统根目录要拒绝()
    {
        var root = Path.GetPathRoot(Path.GetFullPath(_root))!;

        var error = Assert.Throws<GuanfuException>(() => ScriptExportDirectory.NormalizeConfigured(root));

        Assert.Contains("根目录", error.Message);
    }

    [Fact]
    public void 带结尾分隔符的目录被归一化掉()
    {
        var directory = Path.Combine(_root, "out") + Path.DirectorySeparatorChar;

        var normalized = ScriptExportDirectory.NormalizeConfigured(directory);

        Assert.Equal(PathBoundary.Normalize(Path.GetFullPath(Path.Combine(_root, "out"))), normalized);
        Assert.False(normalized.EndsWith(Path.DirectorySeparatorChar));
    }

    [Fact]
    public async Task 迭代上能设自定义导出目录也能清空()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        var milestone = await host.Milestones.CreateAsync(project.Id, "v2.0");
        var defaultDir = ScriptExportDirectory.DefaultFor("v2.0");

        Assert.Null(milestone.ScriptExportDir);
        Assert.Equal(defaultDir, milestone.DefaultScriptExportDir);
        Assert.Equal(defaultDir, milestone.EffectiveScriptExportDir);

        var custom = Path.Combine(_root, "custom");
        var updated = await host.Milestones.UpdateAsync(milestone.Id, scriptExportDir: custom);

        Assert.Equal(ScriptExportDirectory.NormalizeConfigured(custom), updated.ScriptExportDir);
        Assert.Equal(updated.ScriptExportDir, updated.EffectiveScriptExportDir);
        Assert.Equal(defaultDir, updated.DefaultScriptExportDir);

        // 取回来也带着这三样（界面属性页、产物导出面板读的是 GetAsync/ListAsync）
        var loaded = await host.Milestones.GetAsync(milestone.Id);
        Assert.Equal(updated.ScriptExportDir, loaded.ScriptExportDir);
        Assert.Equal(defaultDir, loaded.DefaultScriptExportDir);
        Assert.Equal(updated.ScriptExportDir, loaded.EffectiveScriptExportDir);

        var cleared = await host.Milestones.UpdateAsync(milestone.Id, clearScriptExportDir: true);
        Assert.Null(cleared.ScriptExportDir);
        Assert.Equal(defaultDir, cleared.EffectiveScriptExportDir);
    }

    [Fact]
    public async Task 同时设值与清空要拒绝()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        var milestone = await host.Milestones.CreateAsync(project.Id, "v2.0");

        var error = await Assert.ThrowsAsync<GuanfuException>(() => host.Milestones.UpdateAsync(
            milestone.Id,
            scriptExportDir: Path.Combine(_root, "custom"),
            clearScriptExportDir: true));

        Assert.Contains("不能同时给", error.Message);
    }

    [Fact]
    public async Task 迭代上配相对路径要拒绝()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        var milestone = await host.Milestones.CreateAsync(project.Id, "v2.0");

        await Assert.ThrowsAsync<GuanfuException>(
            () => host.Milestones.UpdateAsync(milestone.Id, scriptExportDir: "相对目录"));
    }

    [Fact]
    public async Task 保存迭代偏好时就拒绝数据目录内的路径()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        var milestone = await host.Milestones.CreateAsync(project.Id, "v2.0");
        var guarded = new MilestoneService(host.Db, host.Clock, host.Specs, protectedPaths: new FixedBoundary(_root));

        var error = await Assert.ThrowsAsync<GuanfuException>(
            () => guarded.UpdateAsync(milestone.Id, scriptExportDir: Path.Combine(_root, "inside")));

        Assert.Contains("数据目录", error.Message);
        Assert.Null((await host.Milestones.GetAsync(milestone.Id)).ScriptExportDir);
    }

    private sealed class FixedBoundary(string? home) : ScriptExportDirectory.IProtectedPathBoundary
    {
        public string? HomeDirectory { get; } = home;
    }

    [Fact]
    public void 导出目录不能落在观复数据目录里()
    {
        var options = new GuanfuOptions { HomeDirectory = _root };
        var outside = Path.Combine(_root + "-sibling", "out");

        Assert.Null(ArtifactExports.ValidateDirectory(outside, options));
        Assert.NotNull(ArtifactExports.ValidateDirectory(_root, options));
        Assert.NotNull(ArtifactExports.ValidateDirectory(Path.Combine(_root, "sub"), options));
        Assert.NotNull(ArtifactExports.ValidateDirectory("相对目录", options));
    }

    [Fact]
    public async Task 落盘会建目录_同名覆盖_不留临时文件()
    {
        var directory = Path.Combine(_root, "out");

        var first = await ArtifactExports.WriteAsync(
            directory, "建表脚本.sql", Encoding.UTF8.GetBytes("SELECT 1;"), CancellationToken.None);

        Assert.Equal(PathBoundary.Normalize(Path.GetFullPath(directory)), Path.GetDirectoryName(first));
        Assert.Equal("建表脚本.sql", Path.GetFileName(first));
        Assert.Equal("SELECT 1;", await File.ReadAllTextAsync(first));

        var second = await ArtifactExports.WriteAsync(
            directory, "建表脚本.sql", Encoding.UTF8.GetBytes("SELECT 2;"), CancellationToken.None);

        Assert.Equal(first, second);
        Assert.Equal("SELECT 2;", await File.ReadAllTextAsync(second));
        Assert.Single(Directory.GetFiles(directory));
    }

    [Fact]
    public async Task 文件名里的路径分隔符不会把文件写到目录外()
    {
        var directory = Path.Combine(_root, "out");

        var saved = await ArtifactExports.WriteAsync(
            directory, "../逃出.sql", Encoding.UTF8.GetBytes("SELECT 1;"), CancellationToken.None);

        Assert.Equal(PathBoundary.Normalize(Path.GetFullPath(directory)), Path.GetDirectoryName(saved));
        Assert.Single(Directory.GetFiles(directory));
    }

    [Fact]
    public void 判断哪些产物算脚本()
    {
        Assert.True(ArtifactExports.IsScript(ArtifactType.SqlScript, Artifact("Other", "迁移脚本")));
        Assert.True(ArtifactExports.IsScript(ArtifactType.Script, Artifact("Other", "构建脚本")));
        Assert.True(ArtifactExports.IsScript(ArtifactType.Other, Artifact("Other", "发布.sh")));
        Assert.True(ArtifactExports.IsScript(ArtifactType.Other, Artifact("Document", "发布", "/tmp/run.ps1")));

        Assert.False(ArtifactExports.IsScript(ArtifactType.Other, Artifact("Document", "需求说明.md")));
        Assert.False(ArtifactExports.IsScript(ArtifactType.TestReport, Artifact("TestReport", "报告.docx")));
    }

    private static ArtifactDto Artifact(string type, string title, string? externalPath = null) =>
        new(
            Guid.NewGuid(),
            type,
            title,
            Content: null,
            ExternalPath: externalPath,
            CommitSha: null,
            Branch: null,
            Author: null,
            CreatedAt: DateTimeOffset.UtcNow);
}
