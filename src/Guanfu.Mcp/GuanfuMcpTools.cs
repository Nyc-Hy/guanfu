using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Guanfu.Application;
using Guanfu.Application.Contracts;
using Guanfu.Domain;
using Guanfu.Application.Services;

namespace Guanfu.Mcp;

/// <summary>
/// 观复自身的 MCP 工具。给外部 agent（Claude Code / Codex 等）调用。
/// </summary>
[McpServerToolType]
public sealed class GuanfuMcpTools(
    IProjectService projects,
    ITaskService tasks,
    IApprovalService approvals,
    IToolAuditService audit,
    ITaskDependencyService dependencies,
    IExportService exports,
    IAppDbContext? db = null,
    IProjectScopeResolver? scopeResolver = null,
    IAgentSessionService? sessions = null,
    IAuditChainArchiveService? archive = null,
    IAgentSessionAccessor? sessionAccessor = null,
    ITaskUsageService? usage = null,
    IHandoffService? handoff = null,
    IMyWorkService? myWork = null,
    ILocalFileAccess? localFiles = null,
    IArtifactService? artifacts = null,
    ITaskKeyAliasService? keyAliases = null)
{
    /// <summary>
    /// 算出这次调用算在哪个项目上。
    ///
    /// 优先用会话绑定的项目（agent 在哪个仓库干活就落到哪个项目），
    /// 没有会话时才看调用方显式传的 projectId。两边都对不上就拒 ——
    /// 不能让 agent 拿着 A 项目的会话去改 B 项目。
    /// </summary>
    private async Task<ProjectScope> ResolveScopeAsync(
        Guid? projectId,
        CancellationToken cancellationToken)
    {
        if (scopeResolver is not null)
        {
            return await scopeResolver.ResolveAsync(projectId, cancellationToken);
        }

        if (projectId is Guid pid)
        {
            return new ProjectScope(pid, string.Empty, null, null, null);
        }

        throw new GuanfuException(
            "当前调用没有绑定项目。请显式传 projectId。");
    }

    /// <summary>
    /// 这个活属于哪个项目。
    ///
    /// 工具只给了 taskId 时用 —— 活自己知道属于哪个项目，
    /// 不必逼 agent 先绑会话才能放掉它。
    /// </summary>
    private async Task<Guid?> ResolveTaskProjectIdAsync(Guid taskId, CancellationToken cancellationToken)
    {
        if (db is null)
        {
            return null;
        }

        return await db.Tasks.AsNoTracking()
            .Where(t => t.Id == taskId)
            .Select(t => (Guid?)t.ProjectId)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// 「项目本来就可以不指定」的工具用这个：解析不出就返回 null，调用方保持不过滤。
    /// 显式传了 projectId 但跟会话冲突时仍然抛异常 —— 对账的规矩不能松。
    /// </summary>
    private async Task<Guid?> ResolveOptionalProjectIdAsync(
        Guid? projectId,
        CancellationToken cancellationToken)
    {
        if (scopeResolver is null)
        {
            return projectId;
        }

        var scope = await scopeResolver.ResolveOrNullAsync(projectId, cancellationToken);
        return scope?.ProjectId;
    }

    /// <summary>
    /// 任务 id 二选一：直接给 id，或者给编号（如 REQ-001）在会话绑定的项目里找。
    ///
    /// agent 只知道人嘴里的编号（「把 REQ-001 做了」），不知道数据库里的 GUID。
    /// 逼它先查一次再传 GUID 是白折腾 —— 编号能直接落到任务上才对。
    /// </summary>
    private async Task<Guid> ResolveTaskIdAsync(
        Guid? taskId,
        string? taskKey,
        CancellationToken cancellationToken,
        Guid? projectId = null)
    {
        if (taskId is Guid id)
        {
            return id;
        }

        if (string.IsNullOrWhiteSpace(taskKey))
        {
            throw new GuanfuException("taskId 和 taskKey 至少要给一个。");
        }

        var scope = scopeResolver is null
            ? null
            : await scopeResolver.ResolveOrNullAsync(projectId, cancellationToken);

        if (scope is null)
        {
            throw new GuanfuException(
                "只给了 taskKey，但当前调用没有绑定项目，无法确定在哪个项目里找这个编号。" +
                "请传 projectId 或直接给 taskId。");
        }

        var found = await tasks.ListAsync(
            scope.ProjectId, null, null, null, taskKey, null, cancellationToken);

        var task = found.FirstOrDefault();
        if (task is null)
        {
            throw new GuanfuException($"项目「{scope.ProjectName}」里没有编号为 {taskKey} 的任务。");
        }

        return task.Id;
    }

    [McpServerTool(Name = "guanfu_list_projects")]
    [Description("列出观复里所有项目，含进度、任务统计、停滞标记与项目配置的默认分支")]
    public async Task<IReadOnlyList<ProjectSummaryDto>> ListProjectsAsync(CancellationToken cancellationToken)
    {
        var credential = sessionAccessor?.CurrentCredential;
        var allowed = credential is { ProjectScope.Count: > 0 } ? credential.ProjectScope : null;
        return await projects.ListAsync(cancellationToken, allowed);
    }

    [McpServerTool(Name = "guanfu_get_project")]
    [Description("获取单个项目的详情与配置")]
    public async Task<ProjectSummaryDto?> GetProjectAsync(
        Guid? projectId = null,
        CancellationToken cancellationToken = default)
    {
        var scope = await ResolveScopeAsync(projectId, cancellationToken);
        return await projects.GetAsync(scope.ProjectId, cancellationToken);
    }

    [McpServerTool(Name = "guanfu_create_task")]
    [Description(
        "在项目下创建一个任务项，初始状态为 Draft。type 是类型：" +
        "requirement(需求，默认) / bug(缺陷) / optimization(优化)，" +
        "编号按类型分开分配（REQ-001 / BUG-001 / OPT-001，各类型独立计数）。" +
        "key 不给就自动分配下一个。milestoneId 把任务挂到某个迭代版本（如「12月版本」）下。" +
        "branch 可选。已绑定分支的任务进入开发、测试或评审时检查项目本地仓库的当前分支。")]
    public async Task<TaskSummaryDto> CreateTaskAsync(
        Guid? projectId = null,
        string? title = null,
        string? description = null,
        Guid? parentTaskId = null,
        Guid? milestoneId = null,
        string? type = null,
        string? key = null,
        CancellationToken cancellationToken = default,
        string? branch = null)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new GuanfuException("任务标题不能为空。");
        }

        // 不给类型就是需求；给了但认不出来要报错，不能默默当需求处理
        var parsedType = TaskType.Requirement;
        if (!string.IsNullOrWhiteSpace(type) && !TaskTypes.TryParse(type, out parsedType))
        {
            throw new GuanfuException(
                $"未知任务类型: {type}。合法值: {string.Join("、", TaskTypes.Names)}");
        }

        var scope = await ResolveScopeAsync(projectId, cancellationToken);

        return await tasks.CreateAsync(
            scope.ProjectId, title!, description, parentTaskId, milestoneId, parsedType, key, cancellationToken, branch);
    }

    [McpServerTool(Name = "guanfu_list_tasks")]
    [Description(
        "按项目 / 状态 / 关键字 / 迭代版本 / 编号 / 类型列出任务。" +
        "key 传了就是精确匹配编号，type 传了只出该类型（requirement / bug / optimization）。" +
        "limit/offset 用来分页 —— 任务多的时候一定要给 limit，" +
        "否则返回体会把 agent 的上下文撑爆。")]
    public async Task<IReadOnlyList<TaskSummaryDto>> ListTasksAsync(
        Guid? projectId = null,
        string? status = null,
        string? keyword = null,
        Guid? milestoneId = null,
        string? key = null,
        string? type = null,
        CancellationToken cancellationToken = default,
        int? limit = null,
        int? offset = null,
        bool includeArchived = false)
    {
        TaskStatus? parsed = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            if (!UiText.TryParseStatus(status, out var value))
            {
                throw new GuanfuException($"未知状态「{status}」。合法值: {string.Join(", ", Enum.GetNames<TaskStatus>())}");
            }

            parsed = value;
        }

        TaskType? parsedType = null;
        if (!string.IsNullOrWhiteSpace(type))
        {
            if (!TaskTypes.TryParse(type, out var value))
            {
                throw new GuanfuException(
                    $"未知任务类型: {type}。合法值: {string.Join("、", TaskTypes.Names)}");
            }

            parsedType = value;
        }

        // 有会话就按会话绑定的项目过滤（这正是绑定的价值）；没会话时保持「列全部」。
        var effectiveProjectId = await ResolveOptionalProjectIdAsync(projectId, cancellationToken);

        return await tasks.ListAsync(
            effectiveProjectId, parsed, keyword, milestoneId, key, parsedType, cancellationToken,
            limit, offset, includeArchived);
    }

    [McpServerTool(Name = "guanfu_list_events")]
    [Description(
        "列任务的事件流水（新到旧），带总数与分页。账本是观复的三大能力之一 —— " +
        "想看一个任务完整的时间线、或者回溯「当时用的是哪版计划」，用这个。\n" +
        "返回 ok=true 与 events（这一段）、total（流水总条数）、limit / offset（这一段取的是哪一截）、" +
        "hasMore（后面还有没有）。默认 limit=50、offset=0 —— 拿到的是**最新的一段**；" +
        "要翻到最早的记录就加大 offset，一直翻到 hasMore=false。\n" +
        "只看「有多少条、最近一条是什么」不用调这个：guanfu_get_task 里就带着 eventCount 与 lastEvent。")]
    public async Task<EventListToolResult> ListEventsAsync(
        Guid taskId,
        int limit = 50,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var slice = await tasks.ListEventSliceAsync(taskId, limit, offset, cancellationToken);
            return new EventListToolResult(
                true, slice.Events, slice.Total, slice.Limit, slice.Offset, slice.HasMore);
        }
        catch (Exception ex)
        {
            // 失败时 events 也给空数组：形状固定，调用方不用先判它是不是 null
            return new EventListToolResult(false, [], 0, 0, 0, false, ex.Message);
        }
    }

    [McpServerTool(Name = "guanfu_archive_task")]
    [Description(
        "归档 / 取消归档一个任务。归档不是删除 —— 流水、产物、评审全都留着，" +
        "只是默认不再出现在列表里。误建的任务需要个清理路径。")]
    public async Task<TaskSummaryDto> ArchiveTaskAsync(
        Guid taskId,
        bool archived = true,
        CancellationToken cancellationToken = default)
        => await tasks.SetArchivedAsync(taskId, archived, cancellationToken);

    [McpServerTool(Name = "guanfu_update_task")]
    [Description(
        "更新任务的标题、描述、绑定分支或迭代归属。taskId 和 taskKey 至少给一个；" +
        "taskKey 是编号（如 REQ-001），只在绑定了会话或传了 projectId 时可用。" +
        "title / description 传了的才改：标题不能是空的；description 传空字符串表示清空。branch 设置本地守卫的分支；" +
        "空字符串能解除绑定，但分支守卫报错时会要求先与人确认 —— 那种情况下别自己解绑。" +
        "milestoneId 指定同一项目下的迭代，传 null 移到未排期，省略则保留归属。改动写入流水。")]
    public async Task<TaskSummaryDto> UpdateTaskAsync(
        Guid? taskId = null,
        string? taskKey = null,
        string? title = null,
        string? description = null,
        Guid? projectId = null,
        [Description("谁改的。不传就按凭证 / 会话 / 请求头自动记；带 agent 凭证时以凭证为准")]
        string? actor = null,
        CancellationToken cancellationToken = default,
        string? branch = null,
        [Description("目标迭代 ID。传 null 移到未排期，省略保留当前迭代。")]
        Guid? milestoneId = null,
        RequestContext<CallToolRequestParams>? requestContext = null)
    {
        var changesMilestone = milestoneId.HasValue ||
            requestContext?.Params.Arguments?.ContainsKey("milestoneId") == true;
        if (title is null && description is null && branch is null && !changesMilestone)
        {
            throw new GuanfuException("title、description、branch、milestoneId 至少要给一个。");
        }

        var id = await ResolveTaskIdAsync(taskId, taskKey, cancellationToken, projectId);

        return await tasks.UpdateDetailsAsync(
            id, title, description,
            await ResolveActorAsync(actor, cancellationToken),
            TaskEventSource.Agent, cancellationToken, branch,
            changesMilestone ? new TaskMilestoneChange(milestoneId) : null);
    }

    [McpServerTool(Name = "guanfu_get_task")]
    [Description(
        "获取单个任务的详情。\n" +
        "除任务字段外还带着**事件摘要**：eventCount（流水总条数）与 lastEvent（最近一条流水）—— " +
        "想知道「这活有没有动静」不用再调 guanfu_list_events；要完整流水再调它（带分页）。")]
    public async Task<TaskSummaryDto?> GetTaskAsync(Guid taskId, CancellationToken cancellationToken)
        => await tasks.GetAsync(taskId, cancellationToken);

    [McpServerTool(Name = "guanfu_get_task_by_key")]
    [Description(
        "按编号找任务（如 REQ-001，或人嘴里说的 req001 —— 连字符可有可无）。" +
        "人说话是「看下 req001」，agent 得能落到具体任务上。\n" +
        "先认**现行编号**；认不到再认**旧编号别名**（迁移 / 重排之前用过的号，" +
        "用 guanfu_register_task_key_alias 登记）—— 命中别名时 matchedAlias 里带着旧号。\n" +
        "找不到时 ok=false 且 error 说明，并带回项目里现有的编号（含旧号）供纠正。")]
    public async Task<TaskLookupResult> GetTaskByKeyAsync(
        Guid? projectId = null,
        string? key = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new GuanfuException("任务编号不能为空。");
        }

        var scope = await ResolveScopeAsync(projectId, cancellationToken);

        var found = await tasks.ListAsync(scope.ProjectId, null, null, null, key, null, cancellationToken);

        if (found.Count == 0 && keyAliases is not null)
        {
            // 现行编号认不到 → 认旧号别名。旧号只能指向一条任务（唯一索引兜着），
            // 但这里仍按「可能多条」处理：数据被手工改过时不至于丢结果。
            var matched = await keyAliases.ResolveAsync(scope.ProjectId, key!, cancellationToken);
            if (matched.Count > 0)
            {
                var ids = matched.Select(a => a.TaskId).Distinct().ToList();
                var aliased = await tasks.ListAsync(
                    scope.ProjectId, null, null, null, null, null, cancellationToken,
                    taskIds: ids);
                if (aliased.Count > 0)
                {
                    return new TaskLookupResult(true, null, aliased, null, matched[0].AliasKey, matched[0].Note);
                }
            }
        }

        if (found.Count == 0)
        {
            // 把项目里现有的编号列出来，agent 能自己改对，而不是卡在这。
            // 用 SQL 粗筛（只取 Key 列 + 字母前缀 Like），不再把整个项目的任务全量加载进内存。
            var keys = await ListAvailableKeysAsync(scope.ProjectId, key!, cancellationToken);
            if (keyAliases is not null)
            {
                var aliasKeys = await keyAliases.ListProjectAliasKeysAsync(scope.ProjectId, cancellationToken);
                keys = keys.Concat(aliasKeys).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }

            return TaskLookupResult.Fail(
                $"项目里没有编号为 {key} 的任务（现行编号与旧编号别名都查过了）。", keys);
        }

        return new TaskLookupResult(true, null, found);
    }

    /// <summary>
    /// 找不到编号时，列出可供纠正的现有编号。
    /// 有 db 就走 SQL 粗筛：按编号的字母前缀（REQ / BUG / OPT）过滤，只 Select Key 列，
    /// 避免「为了列几个编号把全项目任务连同 DTO 全量 ToList」的开销。
    /// 没有 db（旧宿主）退回原来的全量列举。
    /// </summary>
    private async Task<IReadOnlyList<string>> ListAvailableKeysAsync(
        Guid projectId, string key, CancellationToken cancellationToken)
    {
        if (db is not null)
        {
            var prefix = new string(key.TakeWhile(char.IsLetter).ToArray()).ToUpperInvariant();

            var query = db.Tasks.AsNoTracking()
                .Where(t => t.ProjectId == projectId && t.Key != null);

            if (prefix.Length > 0)
            {
                query = query.Where(t => t.Key!.StartsWith(prefix));
            }

            return await query
                .Select(t => t.Key!)
                .OrderBy(k => k)
                .ToListAsync(cancellationToken);
        }

        var available = await tasks.ListAsync(projectId, null, null, null, null, null, cancellationToken);
        return available
            .Select(t => t.Key)
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Select(k => k!)
            .ToList();
    }

    
    
    [McpServerTool(Name = "guanfu_get_my_work")]
    [Description(
        "取「我现在该干什么」：跟你有关的部分一次给全 —— " +
        "**我正做的活**（租约到期时间）、**我卡着谁**（别人在等我的哪个活）、" +
        "**我放掉过的活**（为什么交出去、谁接了）、**接下来建议我做什么**（带理由）、" +
        "**生效的规约**（目标 / 完成定义 / 提交约定 / 测试命令）、" +
        "**我认领了但还没交结论的评审维度**、" +
        "**项目记忆的小份索引**（有活时跟这个活相关的在前，没活时给人置顶的；正文用 guanfu_get_memory 取）、" +
        "当前任务能去哪。agentId 不给就用当前会话的 agent；projectId 不给就用会话绑定的项目。")]
    public async Task<MyWorkToolResult> GetMyWorkAsync(
        Guid? projectId = null,
        string? agentId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (myWork is null)
            {
                return MyWorkToolResult.Fail("工作包服务没注册。");
            }

            var scope = scopeResolver is null
                ? null
                : await scopeResolver.ResolveOrNullAsync(projectId, cancellationToken);

            var resolvedProjectId = projectId ?? scope?.ProjectId;

            if (resolvedProjectId is not Guid pid)
            {
                return MyWorkToolResult.Fail("不知道是哪个项目：请传 projectId，或先绑定会话。");
            }

            var resolvedAgentId = agentId ?? scope?.AgentId;

            if (string.IsNullOrWhiteSpace(resolvedAgentId))
            {
                return MyWorkToolResult.Fail("不知道是谁在问：给 agentId，或让会话带上 agent 身份。");
            }

            var work = await myWork.GetAsync(pid, resolvedAgentId!, cancellationToken);

            return new MyWorkToolResult(true, work);
        }
        catch (Exception ex) when (ex is GuanfuException or InvalidOperationException or NotFoundException)
        {
            return MyWorkToolResult.Fail(ex.Message);
        }
    }

    [McpServerTool(Name = "guanfu_get_handoff_pack")]
    [Description(
        "取交接包：这个活现在是什么样、上一位 agent 留下了什么。" +
        "包含：任务与项目、当前分支与 HEAD、生效的规约（目标 / 完成定义 / 提交约定 / 测试命令）、" +
        "最新计划、文档清单、产物、最近一次测试、当前评审轮、" +
        "**上一个是谁 / 为什么交出来 / 什么时候交的**、最近流水、当前允许的状态迁移、" +
        "**项目记忆的小份索引**（以前为什么这样做、踩过的坑；正文用 guanfu_get_memory 取）。" +
        "接手一个别人放下的活时先调这个 —— 比自己把十个接口挨个问一遍快得多。")]
    public async Task<HandoffToolResult> GetHandoffPackAsync(
        Guid? taskId = null,
        string? taskKey = null,
        CancellationToken cancellationToken = default,
        Guid? projectId = null)
    {
        try
        {
            if (handoff is null)
            {
                return HandoffToolResult.Fail("交接包服务没注册。");
            }

            var id = await ResolveTaskIdAsync(taskId, taskKey, cancellationToken, projectId);
            var pack = await handoff.GetAsync(id, cancellationToken);

            return new HandoffToolResult(true, pack);
        }
        catch (Exception ex) when (ex is GuanfuException or InvalidOperationException or NotFoundException)
        {
            return HandoffToolResult.Fail(ex.Message);
        }
    }

    
    [McpServerTool(Name = "guanfu_claim_task")]
    [Description(
        "领取一个待认领任务，带租约。taskId 不给就用 taskKey（如 REQ-001），可用 projectId 指定项目；" +
        "agentId 不给就用当前会话的 agent。已被他人持有且租约未过期时返回 ok=false 而不是报错。" +
        "认领成功后任务自动挂到本次会话上，之后的调用都归属到这个任务。" +
        "观复不替你管工位 —— 你在哪个目录干活是你自己的事。")]
    public async Task<ClaimResult> ClaimTaskAsync(
        Guid? taskId = null,
        string? agentId = null,
        int leaseMinutes = 30,
        string? taskKey = null,
        string? note = null,
        CancellationToken cancellationToken = default,
        Guid? projectId = null)
    {
        try
        {
            var scope = scopeResolver is null
                ? null
                : await scopeResolver.ResolveOrNullAsync(projectId, cancellationToken);

            var resolvedId = await ResolveTaskIdAsync(taskId, taskKey, cancellationToken, projectId);
            if (scope?.SessionId is not null && db is not null &&
                await ResolveTaskProjectIdAsync(resolvedId, cancellationToken) != scope.ProjectId)
            {
                return new ClaimResult(false, null, "会话只能认领同一项目的任务。");
            }

            var resolvedAgentId = sessionAccessor?.CurrentCredential is { Kind: CredentialKind.Agent } credential
                ? credential.Subject
                : agentId ?? scope?.AgentId;
            if (string.IsNullOrWhiteSpace(resolvedAgentId))
            {
                throw new GuanfuException(
                    "agentId 不能为空：当前没有会话可以继承 agent 身份，请显式传 agentId。");
            }

            var outcome = await tasks.ClaimAsync(
                resolvedId, resolvedAgentId, leaseMinutes, cancellationToken, note);

            // 认领成功 → 任务挂到本次会话上。之后这个会话的所有调用都自动归属这个任务，
            // 审计与事件账本不用 agent 自己填 taskId。
            if (scope?.SessionId is Guid sessionId && sessions is not null)
            {
                await sessions.AttachTaskAsync(sessionId, outcome.Task.Id, cancellationToken);
            }

            // 协作上下文：这个活上一个是谁、为什么交出来 —— 接手的人得看得见
            return new ClaimResult(
                true,
                outcome.Task,
                null,
                outcome.Task.ClaimedBy,
                outcome.PreviousHolder,
                outcome.HandoffReason);
        }
        catch (GuanfuException ex)
        {
            var current = taskId is Guid id ? await tasks.GetAsync(id, cancellationToken) : null;
            return new ClaimResult(false, current, ex.Message, current?.ClaimedBy);
        }
    }

    [McpServerTool(Name = "guanfu_release_task")]
    [Description(
        "放掉认领（把这个活交回去）。" +
        "卡住了就该交 —— 分支不对、缺上下文、跑不动、环境有问题，都比占着强：" +
        "占着别人就接不了这个活。" +
        "reason 写清楚为什么交（下一个 agent 看得见，它能少踩一遍坑）。" +
        "agentId 不给就用当前会话的 agent。")]
    public async Task<ReleaseTaskResult> ReleaseTaskAsync(
        Guid taskId,
        string? reason = null,
        string? agentId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            // 任务自己知道属于哪个项目 —— 不必非要先绑会话
            // （agent 拿着任务 id 就要能把它交回去）
            var projectId = await ResolveTaskProjectIdAsync(taskId, cancellationToken);
            var scope = await ResolveScopeAsync(projectId, cancellationToken);
            var resolvedAgentId = agentId ?? scope.AgentId;

            if (string.IsNullOrWhiteSpace(resolvedAgentId))
            {
                throw new GuanfuException(
                    "不知道是谁要放掉这个活（给 agentId，或让会话带上 agent 身份）。");
            }

            await tasks.ReleaseAsync(taskId, resolvedAgentId!, reason, cancellationToken);

            return new ReleaseTaskResult { Ok = true };
        }
        catch (GuanfuException ex)
        {
            return new ReleaseTaskResult { Ok = false, Error = ex.Message };
        }
        catch (Exception ex)
        {
            return new ReleaseTaskResult { Ok = false, Error = ex.Message };
        }
    }

    [McpServerTool(Name = "guanfu_get_context")]
    [Description(
        "一次性取回干活所需的全部上下文：任务信息、关联文档、已有计划、产物、最近事件、当前允许的状态迁移、git 分支与 HEAD。" +
        "默认只取前 50 条产物的元数据。按 artifactOffset / artifactLimit 翻页（最多 100 条）；excludeContent=false 可含正文，大文件用 guanfu_get_artifact 分段读。" +
        "memory 是项目记忆的小份索引（跟这个活相关的、人置顶的；只带标题与摘要，正文用 guanfu_get_memory 取）——" +
        "记忆是回忆层，必须遵守的要求在 spec 里。" +
        "taskId 不给就用 taskKey（如 REQ-001），可用 projectId 指定项目。")]
    public async Task<TaskContextDto> GetContextAsync(
        Guid? taskId = null,
        int eventLimit = 20,
        string? taskKey = null,
        CancellationToken cancellationToken = default,
        Guid? projectId = null,
        bool excludeContent = true,
        int artifactOffset = 0,
        int artifactLimit = 50)
    {
        var id = await ResolveTaskIdAsync(taskId, taskKey, cancellationToken, projectId);

        return await tasks.GetContextAsync(id, eventLimit, cancellationToken,
            excludeContent: excludeContent, artifactOffset: artifactOffset, artifactLimit: artifactLimit);
    }

    [McpServerTool(Name = "guanfu_set_plan")]
    [Description(
        "回写需求理解与开发计划（由 agent 生成，观复只存不生成）。" +
        "离线补报：在观复够不着的时候就把活干完了，occurredAt 给**实际发生时间**" +
        "（ISO 8601，如 2026-11-17T06:30:00Z），账本会同时记下「什么时候发生」和「什么时候知道」；" +
        "不给就是现在。不能给未来的时间。")]
    public async Task<PlanDto> SetPlanAsync(
        Guid taskId,
        string? background = null,
        string? understanding = null,
        string? breakdown = null,
        string? acceptanceCriteria = null,
        string? risks = null,
        [Description("谁回写的。不传就按凭证 / 会话 / 请求头自动记；带 agent 凭证时以凭证为准")]
        string? author = null,
        DateTimeOffset? occurredAt = null,
        CancellationToken cancellationToken = default)
    {
        author = await ResolveActorAsync(author, cancellationToken);

        return await tasks.SetPlanAsync(
            taskId, background, understanding, breakdown, acceptanceCriteria, risks, author, occurredAt, cancellationToken);
    }

    [McpServerTool(Name = "guanfu_update_status")]
    [Description(
        "推进任务状态。非法迁移不会被执行，会返回 ok=false 与当前允许的迁移列表，" +
        "请据此重试。合法流转: Draft→DocsReady→Planned→InDev→Testing→Review→Done，" +
        "Review 可打回 InDev。任务绑定分支时，进入 InDev、Testing、Review 会实时核对项目仓库当前分支。" +
        "注意: Review→Done 还有一道评审门禁 —— 开过评审的任务必须当前轮七个维度全部通过才能结项。")]
    public async Task<StatusChangeResult> UpdateStatusAsync(
        Guid taskId,
        string status,
        string? note = null,
        [Description("谁推进的。不传就按凭证 / 会话 / 请求头自动记；带 agent 凭证时以凭证为准")]
        string? actor = null,
        string source = "Agent",
        CancellationToken cancellationToken = default)
    {
        if (!UiText.TryParseStatus(status, out var target))
        {
            return StatusChangeResult.Failed(
                $"未知状态「{status}」。合法值: {string.Join(", ", Enum.GetNames<TaskStatus>())}",
                Enum.GetNames<TaskStatus>().ToList());
        }

        var eventSource = Enum.TryParse<TaskEventSource>(source, ignoreCase: true, out var parsedSource)
            ? parsedSource
            : TaskEventSource.Agent;

        try
        {
            var who = await ResolveActorAsync(actor, cancellationToken);
            var task = await tasks.ChangeStatusAsync(taskId, target, note, eventSource, who, cancellationToken);

            return StatusChangeResult.Succeeded(task);
        }
        catch (InvalidStatusTransitionException ex)
        {
            // 不抛异常：MCP 会把异常吞成一句泛化信息，agent 就看不到「当前允许什么」了
            return StatusChangeResult.Failed(ex.Message, ex.Allowed.Select(s => s.ToString()).ToList());
        }
        catch (GuanfuException ex)
        {
            return StatusChangeResult.Failed(ex.Message);
        }
    }

    [McpServerTool(Name = "guanfu_add_artifact")]
    [Description(
        "登记开发产物。文档类的产物（Plan 计划 / DesignDoc 设计文档 / TestReport 测试报告 / Document 文档）" +
        "是「一个标题一份」的：同一任务同标题重传会更新原产物（旧版留在历史里），内容和元数据都相同时保留当前版本。" +
        "其它类型每一条都是独立的东西 —— SQL 脚本、脚本、发布记录、截图同标题也会新建一条，不会盖掉前一条；" +
        "要改旧的那条用 guanfu_update_artifact。遇到历史重名也按 artifactId 更新。" +
        "**脚本类产物用 SqlScript（SQL 脚本）或 Script（其它脚本）** —— " +
        "它们会被归档，并可随迭代版本打包交付。" +
        "调用方与观复在同一台机器上时（单人形态），文本产物可以直接给 localPath（本地文件的绝对路径）：" +
        "服务端读文件当内容，不必把整篇文本塞进 content。二进制文件（docx / pdf）走 doc_upload。" +
        "离线补报：occurredAt 给**实际发生时间**（ISO 8601），不给就是现在。")]
    public async Task<ArtifactDto> AddArtifactAsync(
        Guid taskId,
        string title,
        string type = "Other",
        string? content = null,
        string? externalPath = null,
        string? commitSha = null,
        string? branch = null,
        [Description("谁登记的。不传就按凭证 / 会话 / 请求头自动记；带 agent 凭证时以凭证为准")]
        string? author = null,
        DateTimeOffset? occurredAt = null,
        [Description("本地文本文件的绝对路径，内容当产物正文（给了就不用再给 content）。只在调用方与观复同一台机器时可用。")]
        string? localPath = null,
        CancellationToken cancellationToken = default)
    {
        if (!UiText.TryParseArtifactType(type, out var artifactType))
        {
            throw new GuanfuException(
                $"未知产物类型: {type}。合法值: {string.Join(", ", Enum.GetNames<ArtifactType>())}");
        }

        if (localPath is not null)
        {
            content = await ReadLocalTextAsync(localPath, cancellationToken);
        }

        author = await ResolveActorAsync(author, cancellationToken);

        return await tasks.AddArtifactAsync(
            taskId, artifactType, title, content, externalPath, commitSha, branch, author, occurredAt, cancellationToken,
            reviseByTitle: true);
    }

    [McpServerTool(Name = "guanfu_update_artifact")]
    [Description("按任务和产物 ID 修改标题或正文，保留版本历史。可用 localPath 提交本机文本文件。")]
    public async Task<ArtifactDto> UpdateArtifactAsync(Guid taskId, Guid artifactId, string? title = null,
        string? content = null, string? localPath = null, string? note = null, string? editor = null,
        CancellationToken cancellationToken = default)
    {
        if (localPath is not null) content = await ReadLocalTextAsync(localPath, cancellationToken);
        editor = await ResolveActorAsync(editor, cancellationToken);
        return await ArtifactService.UpdateAsync(taskId, artifactId, title, content, editor, note,
            cancellationToken, TaskEventSource.Agent);
    }

    [McpServerTool(Name = "guanfu_get_artifact")]
    [Description("读取一个产物和一段正文。offset 从 0 开始，limit 默认 8000（最多 16000 个 UTF-16 单元）。用返回的 nextOffset 接着读，null 表示读完。")]
    public async Task<ArtifactContentPage> GetArtifactAsync(Guid taskId, Guid artifactId, int offset = 0,
        int limit = 8000, CancellationToken cancellationToken = default)
    {
        var artifact = await ArtifactService.GetAsync(taskId, artifactId, cancellationToken);
        var content = artifact.Content;
        var length = content?.Length ?? 0;
        if (offset < 0 || offset > length || limit < 1 || (offset < length && char.IsLowSurrogate(content![offset])))
        {
            throw new GuanfuException("正文偏移或长度无效，请从 offset=0 开始并沿用 nextOffset。");
        }
        var end = offset + Math.Min(length - offset, Math.Min(limit, 16000));
        if (end < length && char.IsLowSurrogate(content![end])) end++;
        return new(artifact with { Content = content?[offset..end] }, length, end < length ? end : null);
    }

    [McpServerTool(Name = "guanfu_deprecate_artifact")]
    [Description(
        "把一个登记错了的产物收起来（废弃）。**不是删除**：正文与版本历史都还在，" +
        "随时用 guanfu_restore_artifact 放回来。" +
        "废弃后它不再出现在产物列表、搜索、guanfu_get_context、guanfu_get_review_pack、交付候选里；" +
        "按 artifactId 读（guanfu_get_artifact）照读得到，带着 isDeprecated=true。" +
        "登记错了、传重了、过期了都用它 —— 放着不管的话，后面的 agent 会把它当成这个活已有的产出。" +
        "reason 说明为什么废弃（建议写，人复盘时要看）。已经废弃的再废弃一次不会有变化。" +
        "返回 ok=true 与最新的产物；失败时 ok=false、error 说明原因。")]
    public Task<ArtifactDeprecateToolResult> DeprecateArtifactAsync(
        Guid taskId,
        Guid artifactId,
        string? reason = null,
        [Description("谁废弃的。不传就按凭证 / 会话 / 请求头自动记")]
        string? actor = null,
        CancellationToken cancellationToken = default)
        => SetArtifactDeprecatedAsync(taskId, artifactId, deprecated: true, reason, actor, cancellationToken);

    [McpServerTool(Name = "guanfu_restore_artifact")]
    [Description(
        "把收起来（废弃）的产物放回来。放回来之后它重新出现在产物列表、guanfu_get_context、" +
        "guanfu_get_review_pack、交付候选里。废弃不是删除，所以恢复不丢东西：正文还是废弃时的那一版，" +
        "版本历史都在。reason 可以写为什么又算数了（建议写）。" +
        "没废弃过的再恢复一次不会有变化。返回 ok=true 与最新的产物；失败时 ok=false、error 说明原因。")]
    public Task<ArtifactDeprecateToolResult> RestoreArtifactAsync(
        Guid taskId,
        Guid artifactId,
        string? reason = null,
        [Description("谁恢复的。不传就按凭证 / 会话 / 请求头自动记")]
        string? actor = null,
        CancellationToken cancellationToken = default)
        => SetArtifactDeprecatedAsync(taskId, artifactId, deprecated: false, reason, actor, cancellationToken);

    private async Task<ArtifactDeprecateToolResult> SetArtifactDeprecatedAsync(
        Guid taskId,
        Guid artifactId,
        bool deprecated,
        string? reason,
        string? actor,
        CancellationToken cancellationToken)
    {
        try
        {
            var who = await ResolveActorAsync(actor, cancellationToken);
            var artifact = await ArtifactService.SetDeprecatedAsync(
                taskId, artifactId, deprecated, who, reason, cancellationToken, TaskEventSource.Agent);

            return new ArtifactDeprecateToolResult(true, artifact);
        }
        catch (Exception ex)
        {
            // 不抛异常：MCP 会把异常吞成一句泛化信息，agent 就看不到原因了
            return new ArtifactDeprecateToolResult(false, null, ex.Message);
        }
    }

    private IArtifactService ArtifactService => artifacts ?? throw new InvalidOperationException("产物服务未注册。");

    /// <summary>
    /// 按本地路径读一篇文本当产物正文。
    ///
    /// 读不到要抛出原因（会被兜底过滤器转成 {ok:false,error}）—— 产物没有「部分成功」，
    /// 读不到就是这一次没登记上，不能悄悄记一条空内容的产物。
    /// </summary>
    private async Task<string> ReadLocalTextAsync(string localPath, CancellationToken cancellationToken)
    {
        if (localFiles is null)
        {
            throw new GuanfuException(
                "这个观复没有开启「按本地路径收文件」，把内容放进 content。");
        }

        var read = await localFiles.OpenAsync(localPath, cancellationToken);

        if (read.Stream is null)
        {
            throw new GuanfuException(read.Error ?? "读不到文件。");
        }

        await using (read.Stream)
        {
            // 与 File.ReadAllTextAsync 同口径：认 BOM，没有就按 UTF-8
            using var reader = new StreamReader(read.Stream, System.Text.Encoding.UTF8);
            return await reader.ReadToEndAsync(cancellationToken);
        }
    }

    [McpServerTool(Name = "guanfu_report_test_result")]
    [Description(
        "回写单元测试结果（总数 / 通过数 / 失败明细 / 覆盖率）。" +
        "离线补报：occurredAt 给**实际跑测试的时间**（ISO 8601），不给就是现在。")]
    public async Task<TestResultDto> ReportTestResultAsync(
        Guid taskId,
        int total,
        int passed,
        string? failures = null,
        double? coverage = null,
        [Description("谁回写的。不传就按凭证 / 会话 / 请求头自动记；带 agent 凭证时以凭证为准")]
        string? author = null,
        DateTimeOffset? occurredAt = null,
        CancellationToken cancellationToken = default)
    {
        author = await ResolveActorAsync(author, cancellationToken);

        return await tasks.ReportTestResultAsync(
            taskId, total, passed, failures, coverage, author, occurredAt, cancellationToken);
    }

    [McpServerTool(Name = "guanfu_post_event")]
    [Description(
        "往任务流水里写一条事件（不改变状态）。" +
        "离线补报：occurredAt 给**实际发生时间**（ISO 8601），流水会同时记下发生时间与记录时间。")]
    public async Task<StatusEventDto> PostEventAsync(
        Guid taskId,
        string message,
        string source = "Agent",
        [Description("谁写的。不传就按凭证 / 会话 / 请求头自动记；带 agent 凭证时以凭证为准")]
        string? actor = null,
        DateTimeOffset? occurredAt = null,
        CancellationToken cancellationToken = default)
    {
        var eventSource = Enum.TryParse<TaskEventSource>(source, ignoreCase: true, out var parsedSource)
            ? parsedSource
            : TaskEventSource.Agent;

        var who = await ResolveActorAsync(actor, cancellationToken);

        return await tasks.PostEventAsync(taskId, message, eventSource, who, occurredAt, cancellationToken);
    }

    [McpServerTool(Name = "guanfu_list_approvals")]
    [Description("查询审批请求（默认列出待审）")]
    public async Task<IReadOnlyList<ApprovalDto>> ListApprovalsAsync(
        string? status = null,
        Guid? projectId = null,
        CancellationToken cancellationToken = default)
    {
        ApprovalStatus? parsed = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            if (!Enum.TryParse<ApprovalStatus>(status, ignoreCase: true, out var value))
            {
                throw new GuanfuException($"未知审批状态: {status}。合法值: {string.Join(", ", Enum.GetNames<ApprovalStatus>())}");
            }

            parsed = value;
        }

        // projectId 本来就是可选筛选项：绑了会话就按会话的项目过滤，没会话就不过滤（全列）。
        var effectiveProjectId = await ResolveOptionalProjectIdAsync(projectId, cancellationToken);

        return await approvals.ListAsync(parsed, effectiveProjectId, cancellationToken);
    }

    [McpServerTool(Name = "guanfu_get_usage")]
    [Description(
        "查用量：工具调用次数、用到的工具种类、事件条数、租约时长 —— " +
        "全是**观复自己数**的，可验证。" +
        "（不含 token 与费用：观复不调模型，不知道用的是哪个模型、什么套餐，" +
        "那些数字只能靠自报，自报的东西在审计上站不住，所以不做。）" +
        "不给 taskId 就是整个项目的汇总（按任务、按 agent）。")]
    public async Task<UsageToolResult> GetUsageAsync(
        Guid? taskId = null,
        Guid? projectId = null,
        CancellationToken cancellationToken = default)
    {
        if (usage is null)
        {
            return UsageToolResult.Fail("当前宿主没有启用用量统计。");
        }

        try
        {
            if (taskId is Guid id)
            {
                return new UsageToolResult { Ok = true, Task = await usage.GetTaskUsageAsync(id, cancellationToken) };
            }

            var scope = await ResolveScopeAsync(projectId, cancellationToken);
            return new UsageToolResult
            {
                Ok = true,
                Project = await usage.GetProjectUsageAsync(scope.ProjectId, 20, cancellationToken)
            };
        }
        catch (Exception ex)
        {
            return UsageToolResult.Fail(ex.Message);
        }
    }

    [McpServerTool(Name = "guanfu_verify_audit_chain")]
    [Description(
        "验审计哈希链：检查工具调用审计有没有被人在数据库文件层面改过。" +
        "链是每条审计串起来的哈希 —— 改一条内容、删一条记录，链都会断，" +
        "这个工具能把断在哪一条指出来。")]
    public async Task<AuditChainResult> VerifyAuditChainAsync(
        CancellationToken cancellationToken = default)
    {
        var report = await audit.VerifyChainAsync(cancellationToken);

        return new AuditChainResult(
            true,
            report.Intact,
            report.Total,
            report.Chained,
            report.FirstBrokenId,
            report.Intact ? null : report.Reason);
    }

    [McpServerTool(Name = "guanfu_verify_audit_archive")]
    [Description(
        "把审计库跟**外部归档**对账：归档文件在观复的数据目录之外，" +
        "里面记着当初的链头。库里的记录要是被删过或被回滚过，这个工具能看出来。" +
        "没配置归档路径时返回 configured=false —— 那说明只验得了库内的链。")]
    public async Task<AuditArchiveCheckResult> VerifyAuditArchiveAsync(
        CancellationToken cancellationToken = default)
    {
        if (archive is null)
        {
            return new AuditArchiveCheckResult(false, false, false, 0, 0, 0, "当前部署没有启用审计归档服务。");
        }

        var report = await archive.VerifyAsync(cancellationToken);

        return new AuditArchiveCheckResult(
            true,
            report.Configured,
            report.Intact,
            report.ArchivedSequence,
            report.CurrentSequence,
            report.ArchivedCount,
            report.Reason);
    }

    [McpServerTool(Name = "guanfu_list_audit")]
    [Description(
        "查工具调用审计（谁在什么时候调了哪个工具、结果如何）。" +
        "审计表一直在写，但以前没有入口能查 —— 补上了。")]
    public async Task<IReadOnlyList<ToolAuditDto>> ListAuditAsync(
        string? toolName = null,
        Guid? taskId = null,
        Guid? projectId = null,
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        // projectId 本来就是可选筛选项：绑了会话就按会话的项目过滤，没会话就不过滤（全列）。
        var effectiveProjectId = await ResolveOptionalProjectIdAsync(projectId, cancellationToken);

        return await audit.ListAsync(toolName, taskId, effectiveProjectId, limit, cancellationToken);
    }

    [McpServerTool(Name = "guanfu_get_approval")]
    [Description("获取单个审批请求的详情（含 SQL 原文）")]
    public async Task<ApprovalDto?> GetApprovalAsync(Guid approvalId, CancellationToken cancellationToken)
        => await approvals.GetAsync(approvalId, cancellationToken);

    [McpServerTool(Name = "guanfu_await_approval")]
    [Description("阻塞等待人工审批结果。超时返回当前状态（仍为 Pending），可再次调用继续等待。")]
    public async Task<ApprovalDto> AwaitApprovalAsync(
        Guid approvalId,
        int timeoutSeconds = 60,
        CancellationToken cancellationToken = default)
        => await approvals.AwaitAsync(approvalId, timeoutSeconds, cancellationToken);

    [McpServerTool(Name = "guanfu_revoke_approval")]
    [Description(
        "撤销一条还没执行的审批（Pending / Approved 可撤；已 Executing / Executed 的撤不回——操作已落地）。" +
        "误批了、或情况变了不想让 agent 拿这条审批续跑时用它。reason 会记进审批的撤销原因。" +
        "返回 ok=true 与撤销后的审批；失败时 error 说明原因（审批不存在 / 已执行 / 刚被占用），据此判断下一步。" +
        "撤销人记在审计里：传了 callerId 就记它，没传就记当前会话的 agent —— 不会记成「human」。")]
    public async Task<ApprovalRevokeResult> RevokeApprovalAsync(
        Guid approvalId,
        string? reason = null,
        string? callerId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var actor = await ResolveActorAsync(callerId, cancellationToken);
            var dto = await approvals.RevokeAsync(approvalId, reason, cancellationToken, actor);
            return new ApprovalRevokeResult(true, dto);
        }
        catch (Exception ex)
        {
            // 不抛异常：MCP 会把异常吞成一句泛化信息，agent 就看不到「为什么撤不掉」了。
            return new ApprovalRevokeResult(false, null, ex.Message);
        }
    }

    /// <summary>
    /// 这次调用算在谁头上：调用方显式报的 → 会话里绑定的 agent → 请求头里的 agent。
    /// 口径只有 <see cref="McpActor"/> 那一份（文档工具也走它）。
    /// 带 agent 凭证时凭证说了算：那一层在服务层（LedgerActor）统一压过，
    /// 免得每个工具各记一遍。
    /// </summary>
    private Task<string?> ResolveActorAsync(string? reported, CancellationToken cancellationToken)
        => McpActor.ResolveAsync(sessionAccessor, reported, cancellationToken);

    [McpServerTool(Name = "guanfu_assign_task")]
    [Description(
        "给任务分派负责人 / 优先级 / 截止日 / 权重。" +
        "priority 取 low / normal / high / critical；weight 是进度权重（默认 1）。" +
        "不传的字段保持原值。")]
    public async Task<TaskSummaryDto> AssignTaskAsync(
        Guid taskId,
        string? assignee = null,
        string? priority = null,
        DateTimeOffset? dueAt = null,
        double? weight = null,
        CancellationToken cancellationToken = default)
    {
        TaskPriority? parsed = null;
        if (!string.IsNullOrWhiteSpace(priority))
        {
            if (!Enum.TryParse<TaskPriority>(priority, ignoreCase: true, out var value))
            {
                throw new GuanfuException(
                    $"未知优先级: {priority}。合法值: {string.Join("、", Enum.GetNames<TaskPriority>())}");
            }

            parsed = value;
        }

        return await tasks.SetAssignmentAsync(taskId, assignee, parsed, dueAt, weight, cancellationToken);
    }

    [McpServerTool(Name = "guanfu_list_dependencies")]
    [Description(
        "列出任务的前置依赖与它阻塞了谁。" +
        "DependsOnDone 为 false 的前置任务没做完 —— 这时候不许领取任务、也不许推进到 InDev。")]
    public async Task<IReadOnlyList<TaskDependencyDto>> ListDependenciesAsync(
        Guid taskId,
        CancellationToken cancellationToken = default)
        => await dependencies.ListAsync(taskId, cancellationToken);

    [McpServerTool(Name = "guanfu_add_task_dependency")]
    [Description(
        "加一条任务依赖：dependsOnTaskId 必须先完成，本任务才能开工。" +
        "type 传 blockedby（本任务依赖它，默认）或 blocks（本任务阻塞它）。" +
        "会检查环，A 依赖 B、B 依赖 A 这类会被拒。")]
    public async Task<TaskDependencyDto> AddDependencyAsync(
        Guid taskId,
        Guid dependsOnTaskId,
        string? type = null,
        string? note = null,
        CancellationToken cancellationToken = default)
    {
        var parsed = DependencyType.BlockedBy;
        if (!string.IsNullOrWhiteSpace(type))
        {
            if (!Enum.TryParse<DependencyType>(type, ignoreCase: true, out var value))
            {
                throw new GuanfuException(
                    $"未知依赖方向: {type}。合法值: {string.Join("、", Enum.GetNames<DependencyType>())}");
            }

            parsed = value;
        }

        return await dependencies.AddAsync(taskId, dependsOnTaskId, parsed, note, cancellationToken);
    }

    [McpServerTool(Name = "guanfu_remove_task_dependency")]
    [Description("移除一条任务依赖（两个方向都试）。返回 ok 与 removed；依赖不存在时 ok=false 且 error 给出原因。")]
    public async Task<DependencyRemoveResult> RemoveDependencyAsync(
        Guid taskId,
        Guid dependsOnTaskId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await dependencies.RemoveAsync(taskId, dependsOnTaskId, cancellationToken);
            return new DependencyRemoveResult(true, true);
        }
        catch (Exception ex)
        {
            return new DependencyRemoveResult(false, false, ex.Message);
        }
    }

    [McpServerTool(Name = "guanfu_export_events")]
    [Description(
        "导出任务的事件流水（账本）。format 传 markdown（默认）/ csv / json。" +
        "format=json 时返回结构化对象，其余返回文本。")]
    public async Task<ExportToolResult> ExportEventsAsync(
        Guid taskId,
        string format = "markdown",
        CancellationToken cancellationToken = default)
    {
        var text = await exports.ExportTaskEventsAsync(taskId, format, cancellationToken);
        return new ExportToolResult(true, format, text);
    }

    [McpServerTool(Name = "guanfu_export_review")]
    [Description(
        "导出评审报告，包含按编号合并的发现项和裁决。round 不给就是最新一轮。" +
        "format 传 markdown（默认）/ json（合并结果见 reportFindings）/ html（离线报告）。")]
    public async Task<ExportToolResult> ExportReviewAsync(
        Guid taskId,
        int? round = null,
        string format = "markdown",
        CancellationToken cancellationToken = default)
    {
        var text = await exports.ExportReviewReportAsync(taskId, round, format, cancellationToken);
        return new ExportToolResult(true, format, text, round);
    }
}

/// <summary>
/// 废弃 / 恢复产物的结果。ok=true 时 artifact 是最新的产物（带着 isDeprecated）；
/// 失败时 ok=false、error 给出原因，不抛异常（MCP 会把异常吞成一句泛化信息）。
/// </summary>
public sealed record ArtifactDeprecateToolResult(
    bool Ok,
    ArtifactDto? Artifact,
    string? Error = null);

/// <summary>
/// 事件流水的分页结果。
///
/// 以前这条工具直接返回裸数组：agent 拿到最新 50 条，既不知道总共有多少条，
/// 也没法翻到最早的记录。现在带上 total / limit / offset / hasMore。
/// </summary>
public sealed record EventListToolResult(
    bool Ok,
    IReadOnlyList<StatusEventDto>? Events = null,
    int Total = 0,
    int Limit = 0,
    int Offset = 0,
    bool HasMore = false,
    string? Error = null);

/// <summary>状态迁移结果。非法迁移不抛异常，而是带上「当前允许的迁移列表」返回，
/// 这样 agent 读得到、能自我纠正（MCP 会把异常吞成一句泛化信息）。
/// </summary>
public sealed record StatusChangeResult(
    bool Ok,
    TaskSummaryDto? Task,
    string? Error = null,
    IReadOnlyList<string>? AllowedTransitions = null)
{
    public static StatusChangeResult Succeeded(TaskSummaryDto task) => new(true, task);

    public static StatusChangeResult Failed(string error, IReadOnlyList<string>? allowed = null) =>
        new(false, null, error, allowed);
}

/// <summary>任务认领结果。</summary>
public sealed record ClaimResult(
    bool Ok,
    TaskSummaryDto? Task,
    string? Error = null,
    string? HeldBy = null,
    /// <summary>上一个持有者（这活是接手来的才有）。</summary>
    string? PreviousHolder = null,
    /// <summary>为什么交出来（上一位说的，或上一位接活时留的上下文）。</summary>
    string? HandoffReason = null);



/// <summary>agent 的工作包。失败时 error 给出原因，不抛异常。</summary>
public sealed record MyWorkToolResult(
    bool Ok,
    MyWorkDto? Work = null,
    string? Error = null)
{
    public static MyWorkToolResult Fail(string error) => new(false, null, error);
}

/// <summary>交接包。失败时 error 给出原因，不抛异常。</summary>
public sealed record HandoffToolResult(
    bool Ok,
    HandoffPackDto? Pack = null,
    string? Error = null)
{
    public static HandoffToolResult Fail(string error) => new(false, null, error);
}


/// <summary>
/// 按编号查任务的结果。找不到时不抛异常 —— MCP 会把异常吞成一句泛化信息，
/// agent 看不到「项目里到底有哪些编号」。所以把现有编号一并带回去，让它能自己纠正。
/// </summary>
public sealed record TaskLookupResult(
    bool Ok,
    string? Error = null,
    IReadOnlyList<TaskSummaryDto>? Tasks = null,
    IReadOnlyList<string>? AvailableKeys = null,
    /// <summary>命中的是**旧编号别名**时带上的旧号；现行编号命中时为空。</summary>
    string? MatchedAlias = null,
    /// <summary>登记这个旧号时留的说明。</summary>
    string? MatchedAliasNote = null)
{
    public static TaskLookupResult Fail(string error, IReadOnlyList<string>? available = null) =>
        new(false, error, null, available);
}

/// <summary>撤销审批的结果。撤不掉时不抛异常，带上原因让 agent 能判断下一步。</summary>
public sealed record ApprovalRevokeResult(
    bool Ok,
    ApprovalDto? Approval,
    string? Error = null);

/// <summary>
/// 移除依赖的结果。
///
/// 原来这里返回裸 bool —— agent 拿到 false 分不清是「没删掉」还是「压根没有这条依赖」。
/// </summary>
public sealed record DependencyRemoveResult(
    bool Ok,
    bool Removed,
    string? Error = null);

/// <summary>导出结果。格式与内容都带回来，agent 不用再猜拿到的是哪种形态。</summary>
public sealed record ExportToolResult(
    bool Ok,
    string Format,
    string Content,
    int? Round = null,
    string? Error = null);

/// <summary>审计哈希链的校验结果。</summary>
/// <summary>审计归档对账的结果。</summary>
public sealed record AuditArchiveCheckResult(
    bool Ok,
    bool Configured,
    bool Intact,
    long ArchivedSequence,
    long CurrentSequence,
    int ArchivedCount,
    string? Error = null);

public sealed record AuditChainResult(
    bool Ok,
    bool Intact,
    int Total,
    int Chained,
    Guid? FirstBrokenId,
    string? Error = null);

/// <summary>用量查询/上报的返回形状。</summary>
public sealed record UsageToolResult
{
    public bool Ok { get; init; }

    public string? Error { get; init; }

    public TaskUsageDto? Task { get; init; }

    public ProjectUsageDto? Project { get; init; }

    public static UsageToolResult Fail(string error) => new() { Ok = false, Error = error };
}

/// <summary>放掉认领的结果。</summary>
public sealed record ReleaseTaskResult
{
    public bool Ok { get; init; }

    public string? Error { get; init; }
}
