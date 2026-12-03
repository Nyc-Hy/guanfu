using System.Text.Json;
using Guanfu.Application;
using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;
using Guanfu.Infrastructure;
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

    [Fact]
    public async Task 换数据目录后必须重新确认插件授权()
    {
        using var fixture = new PluginFixture();
        var (project, task) = await fixture.CreateTaskAsync();
        await fixture.WriteManifestAsync();
        var preview = await fixture.Plugins.PreviewAsync(project.Id, fixture.ManifestPath);
        await fixture.Plugins.EnableAsync(project.Id, fixture.ManifestPath, preview.Fingerprint);

        var restored = fixture.CreateService("another-local-token");
        Assert.Empty(await restored.ListToolsAsync(project.Id));
        var rejected = await Assert.ThrowsAsync<GuanfuException>(() => restored.RunAsync(
            project.Id, task.Id, "release", "check", null, "tester", TaskEventSource.Agent));
        Assert.Contains("未经确认", rejected.Message);
        Assert.Equal(0, fixture.Process.Calls);

        await restored.EnableAsync(project.Id, fixture.ManifestPath, preview.Fingerprint);
        Assert.Single(await restored.ListToolsAsync(project.Id));
    }

    [Fact]
    public async Task 执行期间停用并重新启用也会阻止旧结果回写()
    {
        using var fixture = new PluginFixture();
        var (project, task) = await fixture.CreateTaskAsync();
        await fixture.WriteManifestAsync();
        var preview = await fixture.Plugins.PreviewAsync(project.Id, fixture.ManifestPath);
        await fixture.Plugins.EnableAsync(project.Id, fixture.ManifestPath, preview.Fingerprint);
        fixture.Process.BeforeReturn = async () =>
        {
            await fixture.Plugins.DisableAsync(project.Id, "release");
            fixture.Host.Db.ChangeTracker.Clear();
            await fixture.Plugins.EnableAsync(project.Id, fixture.ManifestPath, preview.Fingerprint);
        };
        fixture.Process.Result = new PluginOutput(true, null, Report: new PluginReport("配置报告", "报告正文"));

        var result = await fixture.RunAsync(project.Id, task.Id);

        Assert.False(result.Ok);
        Assert.Contains("授权已变更", result.Error);
        Assert.Empty(await fixture.Host.Db.Artifacts.Where(a => a.TaskId == task.Id).ToListAsync());
        var run = Assert.Single(await fixture.Host.Db.StatusEvents
            .Where(e => e.TaskId == task.Id && e.EventType == TaskEventTypes.PluginRun).ToListAsync());
        using var payload = JsonDocument.Parse(run.Payload!);
        Assert.Equal(result.Error, payload.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task 人工运行的报告和发现项流水保留人工来源()
    {
        using var fixture = new PluginFixture();
        var (project, task) = await fixture.CreateTaskAsync();
        await fixture.WriteManifestAsync();
        var preview = await fixture.Plugins.PreviewAsync(project.Id, fixture.ManifestPath);
        await fixture.Plugins.EnableAsync(project.Id, fixture.ManifestPath, preview.Fingerprint);
        var round = await fixture.Host.Reviews.StartAsync(task.Id, "tester");
        fixture.Process.Result = new PluginOutput(true, null,
            Report: new PluginReport("配置报告", "报告正文"),
            Findings: new PluginFindings(round.Round, [new ReviewFindingInput("F-1", "high", "缺少配置", "核对发布配置")]));

        var result = await fixture.RunAsync(project.Id, task.Id, TaskEventSource.Human);

        Assert.True(result.Ok, result.Error);
        var types = new[] { TaskEventTypes.ArtifactAdded, TaskEventTypes.ReviewFindingsImported, TaskEventTypes.PluginRun };
        var events = await fixture.Host.Db.StatusEvents.Where(e => e.TaskId == task.Id && types.Contains(e.EventType))
            .ToListAsync();
        Assert.Equal(3, events.Count);
        Assert.All(events, e => Assert.Equal(TaskEventSource.Human, e.Source));
    }

    [Fact]
    public async Task 进程宿主向插件转交标准输入并转回结果()
    {
        using var fixture = new PluginFixture(CreateLocalProcess());
        var (project, task) = await fixture.CreateTaskAsync();
        if (OperatingSystem.IsWindows())
        {
            await fixture.WriteManifestAsync(command: "powershell.exe", arguments: ["-NoProfile", "-NonInteractive",
                "-Command", "if ([Console]::In.ReadToEnd() -match 'target') { [Console]::Write('{\"ok\":true}') }"]);
        }
        else
        {
            await fixture.WriteManifestAsync(command: "/bin/sh", arguments: ["-c",
                "request=$(cat); case \"$request\" in *target*) printf '{\"ok\":true}' ;; esac"]);
        }

        var preview = await fixture.Plugins.PreviewAsync(project.Id, fixture.ManifestPath);
        await fixture.Plugins.EnableAsync(project.Id, fixture.ManifestPath, preview.Fingerprint);
        var result = await fixture.RunAsync(project.Id, task.Id);
        Assert.True(result.Ok, result.Error);
    }

    [UnixOnlyFact]
    public async Task 插件主进程退出后清理仍持有管道的后台进程()
    {
        using var fixture = new PluginFixture(CreateLocalProcess());
        var (project, task) = await fixture.CreateTaskAsync();
        await fixture.WriteManifestAsync(command: "/bin/sh", arguments: ["-c",
            "cat >/dev/null; (sleep 1; touch worker-finished) & printf '{\"ok\":true}'"]);
        var preview = await fixture.Plugins.PreviewAsync(project.Id, fixture.ManifestPath);
        await fixture.Plugins.EnableAsync(project.Id, fixture.ManifestPath, preview.Fingerprint);
        var result = await fixture.RunAsync(project.Id, task.Id);

        Assert.True(result.Ok, result.Error);
        Assert.False(File.Exists(Path.Combine(fixture.Root.FullName, "worker-finished")));
    }

    [UnixOnlyFact]
    public Task 标准输出超限保留原因并写入失败流水() =>
        AssertProcessFailureAsync("printf '%1048577s' ''; exec sleep 60", "标准输出超过 1024 KB");

    [UnixOnlyFact]
    public Task 标准错误超限保留原因并写入失败流水() =>
        AssertProcessFailureAsync("printf '%65537s' '' >&2; exec sleep 60", "标准错误超过 64 KB");

    [UnixOnlyFact]
    public Task 插件关闭标准输入保留写入错误并写入失败流水() =>
        AssertProcessFailureAsync("exec 0<&-; exec sleep 60", "写入插件标准输入失败");

    private static async Task AssertProcessFailureAsync(string script, string expectedError)
    {
        using var fixture = new PluginFixture(CreateLocalProcess());
        var (project, task) = await fixture.CreateTaskAsync();
        var parameters = new[] { "target", "extra-a", "extra-b" }
            .Select(name => new PluginParameter(name, name, "string", true)).ToArray();
        await fixture.WriteManifestAsync(command: "/bin/sh", arguments: ["-c", script], parameters: parameters);
        var preview = await fixture.Plugins.PreviewAsync(project.Id, fixture.ManifestPath);
        await fixture.Plugins.EnableAsync(project.Id, fixture.ManifestPath, preview.Fingerprint);

        // 请求大于管道缓冲区，确保子进程不读 stdin 时写入仍在进行。
        var value = JsonSerializer.SerializeToElement(new string('测', 16_000));
        var input = parameters.ToDictionary(p => p.Name, _ => value);
        var result = await fixture.Plugins.RunAsync(project.Id, task.Id, "release", "check", input,
            "tester", TaskEventSource.Agent);

        Assert.False(result.Ok);
        Assert.Contains(expectedError, result.Error);
        var run = Assert.Single(await fixture.Host.Db.StatusEvents.AsNoTracking()
            .Where(e => e.TaskId == task.Id && e.EventType == TaskEventTypes.PluginRun).ToListAsync());
        using var payload = JsonDocument.Parse(run.Payload!);
        Assert.False(payload.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(result.Error, payload.RootElement.GetProperty("error").GetString());
    }

    private static LocalPluginProcess CreateLocalProcess() => new(
        Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? Environment.ProcessPath!, typeof(Program).Assembly.Location);

    private sealed class PluginFixture : IDisposable
    {
        public DirectoryInfo Root { get; } = Directory.CreateTempSubdirectory("guanfu-plugin-test-");
        public GuanfuTestHost Host { get; } = new();
        public FakeProcess Process { get; } = new();
        public ProjectPluginService Plugins { get; }
        public string ManifestPath => Path.Combine(Root.FullName, "manifest.json");

        public PluginFixture(IPluginProcess? process = null) => Plugins = CreateService("local-token", process);

        public ProjectPluginService CreateService(string token, IPluginProcess? process = null) =>
            new(Host.Db, Host.Clock, process ?? Process, Host.Tasks, Host.Reviews, new PluginAuthorization(token));

        public async Task<(ProjectSummaryDto Project, TaskSummaryDto Task)> CreateTaskAsync()
        {
            var project = await Host.Projects.CreateAsync($"发布项目 {Guid.NewGuid():N}");
            return (project, await Host.Tasks.CreateAsync(project.Id, "检查发布配置"));
        }

        public Task WriteManifestAsync(string version = "1.0", string command = "python",
            IReadOnlyList<string>? arguments = null, IReadOnlyList<PluginParameter>? parameters = null) =>
            File.WriteAllTextAsync(ManifestPath, GuanfuJson.Serialize(new PluginManifest(1, "release", "发布插件",
                version, command, arguments ?? ["tool.py"],
                [new PluginTool("check", "检查", "检查配置",
                    parameters ?? [new PluginParameter("target", "目标", "string", true)])])));

        public Task<PluginRunResult> RunAsync(Guid projectId, Guid taskId, TaskEventSource source = TaskEventSource.Agent) => Plugins.RunAsync(
            projectId, taskId, "release", "check", new Dictionary<string, JsonElement>
            {
                ["target"] = JsonSerializer.SerializeToElement("预发布")
            }, "tester", source);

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
        public Func<Task>? BeforeReturn { get; set; }

        public async Task<PluginOutput> RunAsync(PluginPreview plugin, string request, CancellationToken ct)
        {
            Calls++;
            Request = request;
            if (BeforeReturn is not null)
            {
                await BeforeReturn();
            }

            return Result;
        }
    }
}
