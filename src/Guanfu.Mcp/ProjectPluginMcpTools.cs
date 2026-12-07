using System.ComponentModel;
using System.Text.Json;
using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;
using ModelContextProtocol.Server;

namespace Guanfu.Mcp;

[McpServerToolType]
public sealed class ProjectPluginMcpTools(
    ProjectPluginService plugins, IProjectScopeResolver scope, IAgentSessionAccessor sessions, ITaskService tasks,
    ILocalFileAccess? local = null)
{
    [McpServerTool(Name = "guanfu_list_plugin_tools")]
    [Description("列出项目已启用的本机插件工具、版本和参数。projectId 可从会话绑定取得。" +
                 "已启用但当前不可用的插件会列在 issues 里并带原因（清单或路径变了、需要人重新确认启用等）——" +
                 "issues 非空时工具清单为空是正常的，先看原因。")]
    public async Task<PluginToolList> ListAsync(Guid? projectId = null, CancellationToken cancellationToken = default)
    {
        EnsureLocal();
        var project = await scope.ResolveAsync(projectId, cancellationToken);
        var list = await plugins.ListToolsWithIssuesAsync(project.ProjectId, cancellationToken);
        return new PluginToolList(true, null, list.Tools, list.Issues);
    }

    [McpServerTool(Name = "guanfu_run_plugin_tool")]
    [Description("对指定任务运行项目已启用的本机插件工具。先调用 guanfu_list_plugin_tools 获取 pluginId、toolId 和参数定义。插件工具由人通过项目设置启用后才可执行。")]
    public async Task<PluginRunResult> RunAsync(
        Guid taskId, string pluginId, string toolId, Dictionary<string, JsonElement>? input = null,
        CancellationToken cancellationToken = default)
    {
        EnsureLocal();
        var task = await tasks.GetAsync(taskId, cancellationToken)
                   ?? throw new NotFoundException("任务", taskId);
        var context = await scope.ResolveAsync(task.ProjectId, cancellationToken);
        var credential = sessions.CurrentCredential;
        var actor = credential?.Kind == CredentialKind.Agent ? credential.Subject :
            context.AgentId ?? sessions.CurrentAgentId ?? credential?.MemberName ?? credential?.Subject ?? "本机 agent";
        var result = await plugins.RunAsync(context.ProjectId, taskId, pluginId, toolId, input, actor,
            TaskEventSource.Agent, cancellationToken);
        return result.Ok ? result : throw new GuanfuException(result.Error ?? "插件执行失败。");
    }

    private void EnsureLocal()
    {
        if (local?.IsLocalCaller != true)
        {
            throw new GuanfuException("项目插件仅支持从运行观复的电脑直连调用。");
        }
    }
}
