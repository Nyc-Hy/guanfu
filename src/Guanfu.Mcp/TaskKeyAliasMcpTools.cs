using System.ComponentModel;
using ModelContextProtocol.Server;
using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;

namespace Guanfu.Mcp;

/// <summary>登记旧编号的结果。</summary>
public sealed record TaskKeyAliasToolResult(
    bool Ok,
    TaskKeyAliasDto? Alias = null,
    string? Error = null);

/// <summary>列旧编号的结果。</summary>
public sealed record TaskKeyAliasListToolResult(
    bool Ok,
    IReadOnlyList<TaskKeyAliasDto>? Aliases = null,
    string? Error = null);

/// <summary>
/// 任务的旧编号别名。
///
/// 迁移 / 重排之后旧号没人认领了：PR 标题、聊天记录、文档里写的还是旧号。
/// 登记一次之后，<c>guanfu_get_task_by_key</c> 认不到现行编号就会去认旧号。
/// </summary>
[McpServerToolType]
public sealed class TaskKeyAliasMcpTools(
    ITaskKeyAliasService aliases,
    ITaskService tasks,
    IProjectScopeResolver? scopeResolver = null,
    IAgentSessionAccessor? sessions = null)
{
    [McpServerTool(Name = "guanfu_register_task_key_alias")]
    [Description(
        "给任务登记一个**旧编号**别名 —— 迁移 / 重排之后，旧号（PR 标题、聊天记录、文档里写的那个）" +
        "仍能用 guanfu_get_task_by_key 查到这条任务。\n" +
        "taskId 与 taskKey 至少给一个（taskKey 是现行编号，如 REQ-007）；oldKey 是旧号。\n" +
        "口径：同一个项目里旧号唯一（req-001 与 REQ-001 算同一个）；旧号不能占用某条任务**现行**的编号；" +
        "同一个任务重复登记同一个旧号是幂等的，不会报错。\n" +
        "返回 ok=true 与别名；失败时 error 给出原因（旧号已被别的任务占用、就是现行编号、任务找不到）。")]
    public async Task<TaskKeyAliasToolResult> RegisterAsync(
        Guid? taskId = null,
        string? taskKey = null,
        string? oldKey = null,
        string? note = null,
        Guid? projectId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var id = await ResolveTaskIdAsync(taskId, taskKey, projectId, cancellationToken);
            // 登记人与别的工具同一个口径（TaskService.ResolveActor）：agent 凭证说了算，
            // 没有凭证时回落到会话 / 请求头里的 agent。只认凭证的话，单人本机模式下
            // agent 没有凭证，登记人永远是空的，界面上只剩一个「—」，流水里的 actor 也是空的。
            var actor = sessions?.CurrentAgentId;
            // 走工具登记的是 agent 干的 —— 账本上的来源别记成「人」
            var alias = await aliases.RegisterAsync(
                id, oldKey ?? string.Empty, actor, note, cancellationToken, TaskEventSource.Agent);
            return new TaskKeyAliasToolResult(true, alias);
        }
        catch (Exception ex)
        {
            return new TaskKeyAliasToolResult(false, null, ex.Message);
        }
    }

    [McpServerTool(Name = "guanfu_list_task_key_aliases")]
    [Description(
        "列这条任务登记过的**旧编号**别名（oldKey / note / 谁登记的 / 什么时候）。" +
        "taskId 与 taskKey 至少给一个。返回 ok=true 与 aliases（没登记过就是空数组）。")]
    public async Task<TaskKeyAliasListToolResult> ListAsync(
        Guid? taskId = null,
        string? taskKey = null,
        Guid? projectId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var id = await ResolveTaskIdAsync(taskId, taskKey, projectId, cancellationToken);
            return new TaskKeyAliasListToolResult(true, await aliases.ListAsync(id, cancellationToken));
        }
        catch (Exception ex)
        {
            return new TaskKeyAliasListToolResult(false, null, ex.Message);
        }
    }

    /// <summary>taskId 优先；只给了现行编号就按编号找（要绑会话或传 projectId）。</summary>
    private async Task<Guid> ResolveTaskIdAsync(
        Guid? taskId, string? taskKey, Guid? projectId, CancellationToken cancellationToken)
    {
        if (taskId is Guid id)
        {
            return id;
        }

        if (string.IsNullOrWhiteSpace(taskKey))
        {
            throw new GuanfuException("taskId 与 taskKey 至少要给一个。");
        }

        var scope = scopeResolver is not null
            ? await scopeResolver.ResolveAsync(projectId, cancellationToken)
            : projectId is Guid pid
                ? new ProjectScope(pid, string.Empty, null, null, null)
                : throw new GuanfuException("按编号找任务要绑会话或显式传 projectId。");

        var found = await tasks.ListAsync(scope.ProjectId, null, null, null, taskKey, null, cancellationToken);
        if (found.Count == 0)
        {
            throw new GuanfuException($"项目里没有编号为 {taskKey} 的任务。");
        }

        return found[0].Id;
    }
}
