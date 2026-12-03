using System.Text.Json;
using Guanfu.Application;
using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;
using Microsoft.EntityFrameworkCore;

namespace Guanfu.Tests;

public sealed class ProjectPluginTests
{
    [Fact]
    public async Task 插件仅在显式启用的项目可见和执行()
    {
        using var fixture = new PluginFixture();
        var (project, task) = await fixture.CreateTaskAsync();
        var (otherProject, otherTask) = await fixture.CreateTaskAsync();
        await fixture.WriteManifestAsync();

        var preview = await fixture.Plugins.PreviewAsync(project.Id, fixture.ManifestPath);
        Assert.Empty(await fixture.Plugins.ListToolsAsync(project.Id));
        await Assert.ThrowsAsync<GuanfuException>(() => fixture.RunAsync(project.Id, task.Id));
        Assert.Equal(0, fixture.Process.Calls);

        await fixture.Plugins.EnableAsync(project.Id, fixture.ManifestPath, preview.Fingerprint);
        Assert.Single(await fixture.Plugins.ListToolsAsync(project.Id));
        Assert.Empty(await fixture.Plugins.ListToolsAsync(otherProject.Id));
        await Assert.ThrowsAsync<GuanfuException>(() => fixture.RunAsync(otherProject.Id, otherTask.Id));
        await Assert.ThrowsAsync<GuanfuException>(() => fixture.RunAsync(project.Id, otherTask.Id));
        await Assert.ThrowsAsync<GuanfuException>(() => fixture.Plugins.RunAsync(
            project.Id, task.Id, "release", "check", null, "tester", TaskEventSource.Agent));
        Assert.Equal(0, fixture.Process.Calls);

        Assert.True((await fixture.RunAsync(project.Id, task.Id)).Ok);
        Assert.Equal(1, fixture.Process.Calls);
        using var request = JsonDocument.Parse(fixture.Process.Request!);
        Assert.Equal(task.Id, request.RootElement.GetProperty("task").GetProperty("id").GetGuid());
        Assert.Equal("预发布", request.RootElement.GetProperty("input").GetProperty("target").GetString());

        await fixture.Plugins.DisableAsync(project.Id, "release");
        Assert.Empty(await fixture.Plugins.ListToolsAsync(project.Id));
        await Assert.ThrowsAsync<GuanfuException>(() => fixture.RunAsync(project.Id, task.Id));
        Assert.Equal(1, fixture.Process.Calls);
    }

    [Fact]
    public async Task 清单变更后必须接受新预览()
    {
        using var fixture = new PluginFixture();
        var (project, task) = await fixture.CreateTaskAsync();
        await fixture.Host.Projects.UpdateConfigAsync(project.Id, repoPath: fixture.Root.FullName);
        await fixture.WriteManifestAsync();
        var relativePath = Path.GetFileName(fixture.ManifestPath);
        var preview = await fixture.Plugins.PreviewAsync(project.Id, relativePath);
        await fixture.Plugins.EnableAsync(project.Id, relativePath, preview.Fingerprint);

        await fixture.WriteManifestAsync("2.0");
        Assert.Empty(await fixture.Plugins.ListToolsAsync(project.Id));
        Assert.Contains("已变更", Assert.Single(await fixture.Plugins.ListSettingsAsync(project.Id)).Error);
        await Assert.ThrowsAsync<GuanfuException>(() => fixture.RunAsync(project.Id, task.Id));
        await Assert.ThrowsAsync<GuanfuException>(() =>
            fixture.Plugins.EnableAsync(project.Id, relativePath, preview.Fingerprint));
        Assert.Equal(0, fixture.Process.Calls);

        var updated = await fixture.Plugins.PreviewAsync(project.Id, relativePath);
        await fixture.Plugins.EnableAsync(project.Id, relativePath, updated.Fingerprint);
        Assert.Equal("2.0", Assert.Single(await fixture.Plugins.ListToolsAsync(project.Id)).Version);
        Assert.True((await fixture.RunAsync(project.Id, task.Id)).Ok);
    }

    [Fact]
    public async Task 报告和发现项一同入库且写入结构化流水()
    {
        using var fixture = new PluginFixture();
        var (project, task) = await fixture.CreateTaskAsync();
        await fixture.WriteManifestAsync();
        var preview = await fixture.Plugins.PreviewAsync(project.Id, fixture.ManifestPath);
        await fixture.Plugins.EnableAsync(project.Id, fixture.ManifestPath, preview.Fingerprint);

        var round = await fixture.Host.Reviews.StartAsync(task.Id, "tester");
        var finding = new ReviewFindingInput("F-1", "high", "缺少配置项", "检查预发布配置");
        fixture.Process.Result = new PluginOutput(true, null, "发现一条问题",
            Report: new PluginReport("配置报告", "报告正文"),
            Findings: new PluginFindings(round.Round + 1, [finding]));

        var failed = await fixture.RunAsync(project.Id, task.Id);
        Assert.False(failed.Ok);
        Assert.Empty(await fixture.Host.Db.Artifacts.Where(a => a.TaskId == task.Id).ToListAsync());

        fixture.Process.Result = fixture.Process.Result with { Findings = new PluginFindings(round.Round, [finding]) };
        var result = await fixture.RunAsync(project.Id, task.Id);

        Assert.True(result.Ok, result.Error);
        var artifact = Assert.Single(await fixture.Host.Db.Artifacts.Where(a => a.TaskId == task.Id).ToListAsync());
        Assert.Equal(artifact.Id, result.ArtifactId);
        Assert.Equal("报告正文", artifact.Content);
        var updatedRound = await fixture.Host.Reviews.GetCurrentAsync(task.Id);
        Assert.Equal("F-1", Assert.Single(updatedRound!.FindingLedger!.Items).Finding.Key);
        var events = await fixture.Host.Db.StatusEvents.Where(e => e.TaskId == task.Id && e.EventType == TaskEventTypes.PluginRun)
            .OrderBy(e => e.CreatedAt).ToListAsync();
        Assert.Equal(2, events.Count);
        Assert.All(events, e =>
        {
            using var payload = JsonDocument.Parse(e.Payload!);
            Assert.Equal("release", payload.RootElement.GetProperty("pluginId").GetString());
            Assert.Equal("1.0", payload.RootElement.GetProperty("version").GetString());
            Assert.Equal("check", payload.RootElement.GetProperty("toolId").GetString());
        });
        Assert.Contains(events, e => e.Payload!.Contains(artifact.Id.ToString(), StringComparison.Ordinal));
    }

    private sealed class PluginFixture : IDisposable
    {
        public DirectoryInfo Root { get; } = Directory.CreateTempSubdirectory("guanfu-plugin-test-");
        public GuanfuTestHost Host { get; } = new();
        public FakeProcess Process { get; } = new();
        public ProjectPluginService Plugins { get; }
        public string ManifestPath => Path.Combine(Root.FullName, "manifest.json");

        public PluginFixture() => Plugins = new(Host.Db, Host.Clock, Process, Host.Tasks, Host.Reviews);

        public async Task<(ProjectSummaryDto Project, TaskSummaryDto Task)> CreateTaskAsync()
        {
            var project = await Host.Projects.CreateAsync($"发布项目 {Guid.NewGuid():N}");
            return (project, await Host.Tasks.CreateAsync(project.Id, "检查发布配置"));
        }

        public Task WriteManifestAsync(string version = "1.0") => File.WriteAllTextAsync(ManifestPath,
            GuanfuJson.Serialize(new PluginManifest(1, "release", "发布插件", version, "python", ["tool.py"],
                [new PluginTool("check", "检查", "检查配置", [new PluginParameter("target", "目标", "string", true)])])));

        public Task<PluginRunResult> RunAsync(Guid projectId, Guid taskId) => Plugins.RunAsync(
            projectId, taskId, "release", "check", new Dictionary<string, JsonElement>
            {
                ["target"] = JsonSerializer.SerializeToElement("预发布")
            }, "tester", TaskEventSource.Agent);

        public void Dispose()
        {
            Host.Dispose();
            Root.Delete(recursive: true);
        }
    }

    private sealed class FakeProcess : IPluginProcess
    {
        public int Calls { get; private set; }
        public string? Request { get; private set; }
        public PluginOutput Result { get; set; } = new(true, null, "检查通过");

        public Task<PluginOutput> RunAsync(PluginPreview plugin, string request, CancellationToken ct)
        {
            Calls++;
            Request = request;
            return Task.FromResult(Result);
        }
    }
}
