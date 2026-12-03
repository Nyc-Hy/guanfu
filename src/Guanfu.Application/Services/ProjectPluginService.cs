using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Guanfu.Application.Contracts;
using Guanfu.Domain;
using Microsoft.EntityFrameworkCore;

namespace Guanfu.Application.Services;

public interface IPluginProcess
{
    Task<PluginOutput> RunAsync(PluginPreview plugin, string request, CancellationToken ct);
}

public sealed class PluginAuthorization(string localToken)
{
    private readonly byte[] _key = Encoding.UTF8.GetBytes(localToken);

    internal string Sign(Guid projectId, Guid activationId, string fingerprint) => Convert.ToHexString(
        HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes($"guanfu-plugin-v1/{projectId:N}/{activationId:N}/{fingerprint}")));
}

public sealed class ProjectPluginService(
    IAppDbContext db, IClock clock, IPluginProcess process, ITaskService tasks,
    ReviewService reviews, PluginAuthorization authorization, ICurrentMemberScope? member = null)
{
    private const int MaxPlugins = 20;

    public async Task<PluginPreview> PreviewAsync(Guid projectId, string path, CancellationToken ct = default)
    {
        EnsureManager();
        return await PluginManifestReader.ReadAsync(await GetProjectAsync(projectId, ct), path.Trim(), ct);
    }

    public async Task EnableAsync(Guid projectId, string path, string fingerprint, CancellationToken ct = default)
    {
        var preview = await PreviewAsync(projectId, path, ct);
        if (preview.Fingerprint != fingerprint)
        {
            throw new GuanfuException("插件清单或本地路径已变更，请重新预览后确认启用。");
        }

        await using var transaction = await db.BeginWriteTransactionAsync(ct);
        var configured = await db.ProjectPlugins.Where(p => p.ProjectId == projectId).ToListAsync(ct);
        var entry = configured.Find(p => p.PluginId == preview.Manifest.Id);
        if (entry is null)
        {
            if (configured.Any(p => PathsEqual(p.ManifestPath, preview.ManifestPath)))
            {
                throw new GuanfuException("这个清单的插件标识已变更，请先停用旧插件。");
            }

            if (configured.Count >= MaxPlugins)
            {
                throw new GuanfuException($"每个项目最多可启用 {MaxPlugins} 个插件。");
            }

            entry = new ProjectPlugin { ProjectId = projectId, PluginId = preview.Manifest.Id };
            db.ProjectPlugins.Add(entry);
        }

        entry.ManifestPath = preview.ManifestPath;
        entry.ActivationId = Guid.NewGuid();
        entry.Fingerprint = authorization.Sign(projectId, entry.ActivationId, preview.Fingerprint);
        entry.Name = preview.Manifest.Name;
        entry.Version = preview.Manifest.Version;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task DisableAsync(Guid projectId, string pluginId, CancellationToken ct = default)
    {
        EnsureManager();
        await db.ProjectPlugins.Where(p => p.ProjectId == projectId && p.PluginId == pluginId).ExecuteDeleteAsync(ct);
    }

    public async Task<IReadOnlyList<ProjectPluginStatus>> ListSettingsAsync(Guid projectId, CancellationToken ct = default)
    {
        EnsureManager();
        var project = await GetProjectAsync(projectId, ct);
        var result = new List<ProjectPluginStatus>();
        foreach (var entry in await GetEntriesAsync(projectId, ct))
        {
            string? error = null;
            try
            {
                await ReadEnabledAsync(project, entry, ct);
            }
            catch (GuanfuException ex)
            {
                error = ex.Message;
            }

            result.Add(new ProjectPluginStatus(entry.PluginId, entry.Name, entry.Version, entry.ManifestPath, error));
        }

        return result;
    }

    public async Task<IReadOnlyList<ProjectPluginTool>> ListToolsAsync(Guid projectId, CancellationToken ct = default)
    {
        var project = await db.Projects.AsNoTracking().SingleOrDefaultAsync(p => p.Id == projectId, ct)
                      ?? throw new NotFoundException("项目", projectId);
        if (project.IsArchived)
        {
            return [];
        }
        var result = new List<ProjectPluginTool>();
        foreach (var entry in await GetEntriesAsync(projectId, ct))
        {
            try
            {
                var plugin = await ReadEnabledAsync(project, entry, ct);
                result.AddRange(plugin.Manifest.Tools.Select(tool =>
                    new ProjectPluginTool(entry.PluginId, entry.Name, entry.Version, tool)));
            }
            catch (GuanfuException)
            {
                // 其它已启用的工具仍然可用。设置页会显示失效原因。
            }
        }

        return result;
    }

    public async Task<PluginRunResult> RunAsync(
        Guid projectId, Guid taskId, string pluginId, string toolId, IReadOnlyDictionary<string, JsonElement>? input,
        string actor, TaskEventSource source, CancellationToken ct = default)
    {
        var project = await GetProjectAsync(projectId, ct);
        var task = await db.Tasks.AsNoTracking().VisibleTo(member?.Current)
            .SingleOrDefaultAsync(t => t.Id == taskId && t.ProjectId == projectId, ct)
            ?? throw new GuanfuException("在当前项目中找不到此任务。");
        if (task.IsArchived)
        {
            throw new GuanfuException("请先恢复任务，再运行插件。");
        }

        var entry = await db.ProjectPlugins.AsNoTracking()
            .SingleOrDefaultAsync(p => p.ProjectId == projectId && p.PluginId == pluginId, ct)
            ?? throw new GuanfuException("该插件尚未获得当前项目的启用授权。请在项目设置中启用。");
        var plugin = await ReadEnabledAsync(project, entry, ct);
        var tool = plugin.Manifest.Tools.SingleOrDefault(t => t.Id == toolId)
                   ?? throw new GuanfuException("该插件没有此工具。请重新获取工具清单。");
        var request = GuanfuJson.Serialize(new
        {
            schemaVersion = 1,
            tool = tool.Id,
            project = new { project.Id, project.Name, project.RepoPath },
            task = new { task.Id, task.Key, task.Title },
            input = ValidateInput(tool, input)
        });

        try
        {
            var output = await process.RunAsync(plugin, request, ct);
            if (!output.Ok)
            {
                throw new GuanfuException(string.IsNullOrWhiteSpace(output.Error) ? "插件报告执行失败。" : output.Error);
            }

            if (output.Report is { } report &&
                (string.IsNullOrWhiteSpace(report.Title) || report.Title.Length > 250 ||
                 string.IsNullOrWhiteSpace(report.Content)))
            {
                throw new GuanfuException("插件报告须提供正文和标题，标题最多 250 字符。");
            }

            // 本地进程跑完后才持有 SQLite 写事务，报告与发现项一起落库。
            await using var transaction = await db.BeginWriteTransactionAsync(CancellationToken.None);
            var currentAuthorization = await (
                from enabled in db.ProjectPlugins
                join currentProject in db.Projects on enabled.ProjectId equals currentProject.Id
                where enabled.ProjectId == projectId && enabled.PluginId == pluginId &&
                      enabled.ActivationId == entry.ActivationId && !currentProject.IsArchived &&
                      currentProject.RepoPath == project.RepoPath
                select enabled).AnyAsync(CancellationToken.None);
            if (!currentAuthorization)
            {
                throw new GuanfuException("插件执行期间授权已变更或项目已归档，结果无法回写。");
            }

            if (!await db.Tasks.AsNoTracking().VisibleTo(member?.Current)
                    .AnyAsync(t => t.Id == taskId && t.ProjectId == projectId && !t.IsArchived, CancellationToken.None))
            {
                throw new GuanfuException("插件执行期间任务已归档或不可见，结果无法回写。");
            }

            if (output.Findings is { } findings)
            {
                await reviews.StageFindingsAsync(taskId, findings.Round, findings.Items, actor, source, CancellationToken.None);
            }

            var artifact = output.Report is { } document
                ? await tasks.AddArtifactAsync(taskId, ArtifactType.Document, document.Title, document.Content,
                    author: actor, cancellationToken: CancellationToken.None, source: source)
                : null;

            var result = new PluginRunResult(true, null, Shorten(output.Summary), output.Data, artifact?.Id, output.Findings?.Round);
            await RecordRunAsync(taskId, entry, tool, actor, source, result);
            await transaction.CommitAsync(CancellationToken.None);
            return result;
        }
        catch (Exception ex) when (ex is GuanfuException || ex is OperationCanceledException && ct.IsCancellationRequested)
        {
            db.ClearTracking();
            var error = ex is OperationCanceledException ? "插件调用已取消。" : Shorten(ex.Message);
            var result = new PluginRunResult(false, error);
            if (await db.Tasks.AsNoTracking().AnyAsync(t => t.Id == taskId))
            {
                await RecordRunAsync(taskId, entry, tool, actor, source, result);
            }

            return result;
        }
    }

    private async Task RecordRunAsync(
        Guid taskId, ProjectPlugin plugin, PluginTool tool, string actor, TaskEventSource source, PluginRunResult result)
    {
        db.StatusEvents.Add(new StatusEvent
        {
            TaskId = taskId,
            Source = source,
            Actor = actor,
            EventType = TaskEventTypes.PluginRun,
            Note = $"运行「{plugin.Name} · {tool.Name}」{(result.Ok ? "成功" : "失败")}。{result.Summary ?? result.Error}",
            Payload = GuanfuJson.Serialize(new
            {
                pluginId = plugin.PluginId, plugin.Version, toolId = tool.Id,
                result.Ok, result.Error, result.Summary, result.ArtifactId, result.ReviewRound
            }),
            CreatedAt = clock.UtcNow
        });
        await db.SaveChangesAsync();
    }

    private static IReadOnlyDictionary<string, JsonElement> ValidateInput(
        PluginTool tool, IReadOnlyDictionary<string, JsonElement>? input)
    {
        input ??= new Dictionary<string, JsonElement>();
        var parameters = (tool.Parameters ?? []).ToDictionary(p => p.Name, StringComparer.Ordinal);
        foreach (var (name, value) in input)
        {
            if (!parameters.TryGetValue(name, out var parameter))
            {
                throw new GuanfuException($"工具没有声明参数「{name}」。");
            }

            var valid = parameter.Type switch
            {
                "string" => value.ValueKind == JsonValueKind.String && value.GetString()!.Length <= 16_000 &&
                            (!parameter.Required || !string.IsNullOrWhiteSpace(value.GetString())),
                "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
                "number" => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number),
                _ => false
            };
            if (!valid)
            {
                throw new GuanfuException($"参数「{parameter.Label}」的值不符合 {parameter.Type} 类型或长度要求。");
            }
        }

        foreach (var parameter in parameters.Values.Where(p => p.Required))
        {
            if (!input.ContainsKey(parameter.Name))
            {
                throw new GuanfuException($"请填写必填参数「{parameter.Label}」。");
            }
        }

        return input;
    }

    private async Task<Project> GetProjectAsync(Guid id, CancellationToken ct)
    {
        var project = await db.Projects.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, ct)
                      ?? throw new NotFoundException("项目", id);
        if (project.IsArchived)
        {
            throw new GuanfuException("请先恢复项目，再使用插件。");
        }

        return project;
    }

    private Task<List<ProjectPlugin>> GetEntriesAsync(Guid projectId, CancellationToken ct) =>
        db.ProjectPlugins.AsNoTracking().Where(p => p.ProjectId == projectId)
            .OrderBy(p => p.PluginId).Take(MaxPlugins).ToListAsync(ct);

    private async Task<PluginPreview> ReadEnabledAsync(Project project, ProjectPlugin entry, CancellationToken ct)
    {
        var preview = await PluginManifestReader.ReadAsync(project, entry.ManifestPath, ct);
        if (entry.ActivationId == Guid.Empty ||
            authorization.Sign(project.Id, entry.ActivationId, preview.Fingerprint) != entry.Fingerprint ||
            preview.Manifest.Id != entry.PluginId)
        {
            throw new GuanfuException("插件在本机未经确认，或清单及本地路径已变更。请在项目设置中重新预览并启用。");
        }

        return preview;
    }

    private void EnsureManager()
    {
        if (member?.Current is { IsAdmin: false })
        {
            throw new GuanfuException("只有管理员可以管理项目插件。");
        }
    }

    private static bool PathsEqual(string left, string right) => string.Equals(left, right,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string? Shorten(string? value) => value is { Length: > 2_000 } ? value[..2_000] : value;
}
