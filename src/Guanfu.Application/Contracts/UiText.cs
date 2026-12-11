using Guanfu.Domain;

namespace Guanfu.Application.Contracts;

/// <summary>
/// 界面上的中文说法。
///
/// 规矩：**代码标识不许漏到界面上**。用户看到的是「提交代码」「开发中」，
/// 不是 `git_commit`、`InDev`。要查原始标识的人去审计记录里看原始数据，
/// 日常界面用不着。
/// </summary>
public static class UiText
{
    public static string DeliveryChange(string change) => change switch
    {
        "added" => "新增", "removed" => "移除", "modified" => "修改",
        "unchanged" => "一致", _ => "待确认"
    };

    /// <summary>
    /// 一句话说清观复是什么 —— 各页的页头都用这一句，别各写各的
    /// （以前总览和上手页一人一句，像两个产品）。
    /// </summary>
    public const string Positioning =
        "一个人带 agent 干活：活是 agent 干的，做到哪一步、产出了什么，记在这儿，不用回头翻对话去问。";

    /// <summary>任务状态。</summary>
    public static string ReviewFindingAnchor(int round, string key) =>
        $"finding-{round}-{Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(key))}";

    public static string Status(TaskStatus status) => status switch
    {
        TaskStatus.Draft => "草稿",
        TaskStatus.DocsReady => "文档就绪",
        TaskStatus.Planned => "已计划",
        TaskStatus.InDev => "开发中",
        TaskStatus.Testing => "测试中",
        TaskStatus.Review => "评审中",
        TaskStatus.Done => "已完成",
        TaskStatus.Blocked => "受阻",
        TaskStatus.Cancelled => "已取消",
        _ => status.ToString()
    };

    /// <summary>任务状态（可空）。</summary>
    public static string Status(TaskStatus? status)
        => status is null ? "—" : Status(status.Value);

    /// <summary>
    /// 任务状态的展示色（CSS 类）。
    ///
    /// 规矩跟 <see cref="Status"/> 一样：**别在页面里各写各的映射**。
    /// 同一个状态在总览、项目页、搜索结果、详情页得是同一个颜色，
    /// 否则人扫一眼表就知道「这个状态在这页是红的、在那页是黄的」，是同一件事两套说法。
    /// </summary>
    public static string StatusClass(TaskStatus status) => status switch
    {
        TaskStatus.InDev => "wb-status-active",
        TaskStatus.Testing => "wb-status-active",
        TaskStatus.Review => "wb-status-review",
        TaskStatus.Done => "wb-status-ok",
        TaskStatus.Blocked => "wb-status-danger",
        TaskStatus.Cancelled => "wb-status-muted",
        _ => "wb-status-neutral"
    };

    /// <summary>任务状态的展示色（字符串形式，认不出来就用中性色）。</summary>
    public static string StatusClass(string? status)
        => Enum.TryParse<TaskStatus>(status, out var parsed)
            ? StatusClass(parsed)
            : "wb-status-neutral";

    /// <summary>
    /// 认状态：既能认枚举名（`DocsReady`），也能认中文说法（`文档就绪`）。
    ///
    /// 人说中文，agent 用枚举名 —— 两种都得能落地，不然「界面上说中文、
    /// 接口只认英文」就变成了两套话。
    /// </summary>
    public static bool TryParseStatus(string? text, out TaskStatus status)
    {
        status = TaskStatus.Draft;

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();

        if (Enum.TryParse<TaskStatus>(trimmed, ignoreCase: true, out status))
        {
            return true;
        }

        foreach (var candidate in Enum.GetValues<TaskStatus>())
        {
            if (Status(candidate) == trimmed)
            {
                status = candidate;
                return true;
            }
        }

        return false;
    }

    /// <summary>任务优先级。</summary>
    public static string Priority(TaskPriority priority) => priority switch
    {
        TaskPriority.Low => "低",
        TaskPriority.Normal => "普通",
        TaskPriority.High => "高",
        TaskPriority.Critical => "紧急",
        _ => priority.ToString()
    };

    /// <summary>所有状态的清单（中文），给「你传错了」的错误消息用。</summary>
    public static string StatusNames()
        => string.Join("、", Enum.GetValues<TaskStatus>().Select(Status));

    /// <summary>任务状态（字符串形式，认不出来就原样透出）。</summary>
    public static string Status(string? status)
        => Enum.TryParse<TaskStatus>(status, out var parsed)
            ? Status(parsed)
            : string.IsNullOrWhiteSpace(status) ? "—" : status;

    /// <summary>审批状态。</summary>
    public static string ApprovalStatus(string status) => status switch
    {
        "Pending" => "待审批",
        "Approved" => "已批准",
        "Rejected" => "已驳回",
        "Revoked" => "已撤销",
        "Executing" => "执行中",
        "Executed" => "已执行",
        _ => status
    };

    /// <summary>事件来源：是谁干的。</summary>
    public static string EventSource(string? source) => source switch
    {
        "Human" => "人",
        "Agent" => "agent",
        "Ci" => "CI",
        "System" => "系统",
        null or "" => "—",
        _ => source
    };

    /// <summary>事件类型。</summary>
    public static string EventType(string? eventType) => eventType switch
    {
        "status.changed" => "状态变更",
        "plan.saved" => "回写计划",
        "artifact.added" => "登记产物",
        "artifact.updated" => "修改产物",
        "artifact.deprecated" => "废弃产物",
        "artifact.restored" => "恢复产物",
        "document.deprecated" => "废弃文档",
        "document.restored" => "恢复文档",
        "test.reported" => "回写测试",
        "dependency.added" => "加依赖",
        "dependency.removed" => "去依赖",
        "task.assigned" => "分派",
        "task.archived" => "归档",
        "task.claimed" => "认领",
        "task.released" => "释放",
        "task.type_changed" => "改类型",
        "task.details_changed" => "改标题或描述",
        "task.branch_bound" => "绑分支",
        "task.key_alias_registered" => "登记旧编号",
        "task.key_alias_removed" => "删除旧编号",
        "task.schedule_pinned" => "调整排期",
        "task.handoff" => "交接",
        "review.round_opened" => "开评审",
        "review.dimension_result" => "评审结论",
        "review.round_closed" => "评审收口",
        "review.round_reopened" => "评审重开",
        "review.findings_imported" => "导入发现项",
        "review.finding_decided" => "裁决发现项",
        "review.history_findings_imported" => "补登历史发现项",
        "review.history_finding_decided" => "裁决历史发现项",
        "review.spec_verdict" => "判定完成定义",
        "review.dimension_claimed" => "认领评审维度",
        "review.spec_claimed" => "认领完成定义",
        "agent.launched" => "启动 agent",
        "agent.exited" => "agent 退出",
        "plugin.run" => "执行插件",
        "delivery.packed" => "打包交付",
        "milestone.assigned" => "归组",
        "memory.proposed" => "提议记忆",
        "memory.referenced" => "引用记忆",
        "memory.unreferenced" => "撤销引用记忆",
        "memory.confirmed" => "确认记忆",
        "memory.revised" => "修订记忆",
        "memory.retired" => "收起记忆",
        "memory.restored" => "恢复记忆",
        "memory.superseded" => "取代记忆",
        "memory.revision_proposed" => "建议修订记忆",
        "memory.revision_decided" => "裁决记忆修订",
        "note" => "备注",
        null or "" => "动态",
        _ => eventType
    };

    /// <summary>
    /// 事件类型的展示色（CSS 类）。
    ///
    /// 颜色本身在 CSS 里（<c>wb-ev-*</c>）—— 早先页面里直接返回 <c>#2563eb</c> 这种硬编码值
    /// 内联进 style，亮色主题下那些颜色在浅底上对比度不够，而且颜色散在页面里，
    /// 换主题时根本不知道还有哪些地方要改。映射也只留这一份：
    /// 同一个事件在流水表、时间线上得是同一个颜色。
    /// </summary>
    public static string EventColorClass(string? eventType) => eventType switch
    {
        "status.changed" => "wb-ev-blue",
        "plan.saved" => "wb-ev-purple",
        "artifact.added" or "artifact.updated" => "wb-ev-cyan",
        "test.reported" => "wb-ev-green",
        "task.assigned" or "milestone.assigned" or "task.type_changed" or "task.details_changed"
            or "task.schedule_pinned" or "task.key_alias_registered" or "task.key_alias_removed"
            or "artifact.deprecated" or "artifact.restored"
            or "document.deprecated" or "document.restored" => "wb-ev-amber",
        "review.round_opened" or "review.dimension_result" or "review.round_closed" or "review.round_reopened"
            or "review.findings_imported" or "review.finding_decided" or "review.spec_verdict"
            or "review.history_findings_imported" or "review.history_finding_decided"
            or "review.dimension_claimed" or "review.spec_claimed" => "wb-ev-purple",
        "agent.launched" => "wb-ev-green",
        "task.branch_bound" or "task.claimed" or "task.released" or "task.handoff" => "wb-ev-cyan",
        "memory.confirmed" or "memory.restored" => "wb-ev-green",
        "memory.retired" or "memory.superseded" or "memory.revision_decided" => "wb-ev-amber",
        "memory.proposed" or "memory.revision_proposed" or "memory.referenced" => "wb-ev-cyan",
        "memory.unreferenced" => "wb-ev-amber",
        "memory.revised" => "wb-ev-purple",
        _ => "wb-ev-gray"
    };

    /// <summary>项目记忆的状态。</summary>
    public static string MemoryStatusLabel(MemoryStatus status) => status switch
    {
        MemoryStatus.Pending => "待确认",
        MemoryStatus.Active => "使用中",
        MemoryStatus.Superseded => "已取代",
        MemoryStatus.Retired => "已收起",
        _ => status.ToString()
    };

    /// <summary>项目记忆的状态（字符串形式，认不出来就原样透出）。</summary>
    public static string MemoryStatusLabel(string? status)
        => Enum.TryParse<MemoryStatus>(status, out var parsed)
            ? MemoryStatusLabel(parsed)
            : string.IsNullOrWhiteSpace(status) ? "—" : status;

    public static string MemoryStatusClass(MemoryStatus status) => status switch
    {
        MemoryStatus.Active => "wb-status-ok",
        MemoryStatus.Pending => "wb-status-review",
        _ => "wb-status-muted"
    };

    /// <summary>记忆状态的展示色（字符串形式，认不出来就用中性色）。</summary>
    public static string MemoryStatusClass(string? status)
        => Enum.TryParse<MemoryStatus>(status, out var parsed)
            ? MemoryStatusClass(parsed)
            : "wb-status-neutral";

    /// <summary>
    /// 认记忆状态：枚举名（<c>Superseded</c>）与中文说法（「已取代」）都认。
    /// 「全部」与 all 表示不按状态筛 —— 调用方自己处理这个值。
    /// </summary>
    public static bool TryParseMemoryStatus(string? text, out MemoryStatus status)
    {
        status = MemoryStatus.Active;

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();

        if (Enum.TryParse<MemoryStatus>(trimmed, ignoreCase: true, out status))
        {
            return true;
        }

        foreach (var candidate in Enum.GetValues<MemoryStatus>())
        {
            if (MemoryStatusLabel(candidate) == trimmed)
            {
                status = candidate;
                return true;
            }
        }

        return false;
    }

    /// <summary>记忆讲的是哪一类事。</summary>
    public static string MemoryKindLabel(MemoryKind kind) => kind switch
    {
        MemoryKind.Decision => "决策",
        MemoryKind.Pitfall => "坑",
        MemoryKind.Practice => "做法",
        MemoryKind.Preference => "偏好",
        MemoryKind.Reference => "参考",
        _ => kind.ToString()
    };

    /// <summary>记忆的类型（字符串形式，认不出来就原样透出）。</summary>
    public static string MemoryKindLabel(string? kind)
        => Enum.TryParse<MemoryKind>(kind, out var parsed)
            ? MemoryKindLabel(parsed)
            : string.IsNullOrWhiteSpace(kind) ? "—" : kind;

    /// <summary>认记忆类型：枚举名与中文说法都认。</summary>
    public static bool TryParseMemoryKind(string? text, out MemoryKind kind)
    {
        kind = MemoryKind.Practice;

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();

        if (Enum.TryParse<MemoryKind>(trimmed, ignoreCase: true, out kind))
        {
            return true;
        }

        foreach (var candidate in Enum.GetValues<MemoryKind>())
        {
            if (MemoryKindLabel(candidate) == trimmed)
            {
                kind = candidate;
                return true;
            }
        }

        return false;
    }

    /// <summary>所有类型的清单（中文），给「你传错了」的错误消息用。</summary>
    public static string MemoryKindNames()
        => string.Join("、", Enum.GetValues<MemoryKind>().Select(MemoryKindLabel));

    /// <summary>
    /// 记忆的来源怎么说：agent 提议的带上是谁提的，人写的就写「人写的」，
    /// 从原生记忆收录的写是哪个工具的记忆。
    /// </summary>
    public static string MemoryOrigin(string? origin, string? author)
    {
        if (string.Equals(origin, MemoryRules.ProposedOrigin, StringComparison.Ordinal))
        {
            return string.IsNullOrWhiteSpace(author) ? "agent 提议" : $"{author} 提议";
        }

        if (Enum.TryParse<MemorySourceTool>(origin, ignoreCase: true, out var tool))
        {
            return MemorySourceToolLabel(tool);
        }

        return string.Equals(origin, MemoryRules.HumanOrigin, StringComparison.Ordinal) ? "人写的" : origin ?? "—";
    }

    /// <summary>
    /// 「来源」筛选认哪些写法：agent / 人 写的，或某个原生记忆工具（枚举名、中文名都认）。
    /// 认不出返回 null —— 调用方据此报错，别悄悄当成「不筛」。
    /// </summary>
    public static string? NormalizeMemoryOrigin(string? text)
    {
        var trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        if (trimmed.Equals(MemoryRules.ProposedOrigin, StringComparison.OrdinalIgnoreCase)
            || trimmed is "agent" or "提议" or "agent 提议")
        {
            return MemoryRules.ProposedOrigin;
        }

        if (trimmed.Equals(MemoryRules.HumanOrigin, StringComparison.OrdinalIgnoreCase) || trimmed is "human" or "人写的")
        {
            return MemoryRules.HumanOrigin;
        }

        if (Enum.TryParse<MemorySourceTool>(trimmed, ignoreCase: true, out var byName))
        {
            return MemoryRules.OriginOf(byName);
        }

        foreach (var tool in Enum.GetValues<MemorySourceTool>())
        {
            if (MemorySourceToolLabel(tool) == trimmed)
            {
                return MemoryRules.OriginOf(tool);
            }
        }

        return null;
    }

    /// <summary>原生记忆是哪个工具的。</summary>
    public static string MemorySourceToolLabel(MemorySourceTool tool) => tool switch
    {
        MemorySourceTool.Claude => "Claude Code 记忆",
        MemorySourceTool.Codex => "Codex 记忆",
        _ => tool.ToString()
    };

    public static bool TryParseMemorySourceTool(string? text, out MemorySourceTool tool)
    {
        tool = MemorySourceTool.Claude;
        var trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        if (Enum.TryParse<MemorySourceTool>(trimmed, ignoreCase: true, out tool))
        {
            return true;
        }

        foreach (var candidate in Enum.GetValues<MemorySourceTool>())
        {
            if (MemorySourceToolLabel(candidate) == trimmed)
            {
                tool = candidate;
                return true;
            }
        }

        return false;
    }

    /// <summary>来源范围的写法：逗号分隔的枚举名（Summaries, Rollouts）。认不出就报错。</summary>
    public static MemorySourceScope ParseMemoryScope(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return MemorySourceScope.None;
        }

        var scope = MemorySourceScope.None;
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Enum.TryParse<MemorySourceScope>(part, ignoreCase: true, out var flag))
            {
                throw new GuanfuException($"认不出的读取范围「{part}」。可用：{string.Join("、", Enum.GetValues<MemorySourceScope>().Where(value => value != MemorySourceScope.None))}。");
            }

            scope |= flag;
        }

        return scope;
    }

    public static string MemorySourceToolLabel(string? tool)
        => Enum.TryParse<MemorySourceTool>(tool, out var parsed) ? MemorySourceToolLabel(parsed) : tool ?? "—";

    /// <summary>来源现在能不能读。</summary>
    public static string MemorySourceStateLabel(MemorySourceState state) => state switch
    {
        MemorySourceState.Ready => "可读取",
        MemorySourceState.NeedsReauth => "需重新确认",
        MemorySourceState.Unavailable => "目录不可用",
        MemorySourceState.Paused => "已停用",
        _ => state.ToString()
    };

    public static string MemorySourceStateClass(string? state)
        => Enum.TryParse<MemorySourceState>(state, out var parsed) ? MemorySourceStateClass(parsed) : "wb-status-muted";

    public static string MemorySourceStateLabel(string? state)
        => Enum.TryParse<MemorySourceState>(state, out var parsed) ? MemorySourceStateLabel(parsed) : state ?? "—";

    public static string MemorySourceStateClass(MemorySourceState state) => state switch
    {
        MemorySourceState.Ready => "wb-status-ok",
        MemorySourceState.NeedsReauth => "wb-status-review",
        _ => "wb-status-muted"
    };

    /// <summary>读来源里的哪几类文件。</summary>
    public static string MemoryScopeLabel(MemorySourceScope scope)
    {
        var parts = new List<string>();
        if (scope.HasFlag(MemorySourceScope.Index)) parts.Add("索引里单独的笔记");
        if (scope.HasFlag(MemorySourceScope.Topics)) parts.Add("主题文件");
        if (scope.HasFlag(MemorySourceScope.Summaries)) parts.Add("摘要文件");
        if (scope.HasFlag(MemorySourceScope.Rollouts)) parts.Add("会话摘要");
        if (scope.HasFlag(MemorySourceScope.RawNotes)) parts.Add("原始笔记");
        if (scope.HasFlag(MemorySourceScope.OtherNotes)) parts.Add("其它笔记");
        return parts.Count == 0 ? "（无）" : string.Join("、", parts);
    }

    public static string MemoryScopeLabel(string? scope)
        => Enum.TryParse<MemorySourceScope>(scope, out var parsed) ? MemoryScopeLabel(parsed) : scope ?? "—";

    /// <summary>候选是哪一种。</summary>
    public static string MemoryCandidateKindLabel(MemoryCandidateKind kind) => kind switch
    {
        MemoryCandidateKind.Revision => "修订建议",
        MemoryCandidateKind.SourceUpdate => "来源有更新",
        MemoryCandidateKind.Conflict => "两处说法不同",
        _ => kind.ToString()
    };

    public static string MemoryCandidateKindLabel(string? kind)
        => Enum.TryParse<MemoryCandidateKind>(kind, out var parsed) ? MemoryCandidateKindLabel(parsed) : kind ?? "—";

    /// <summary>
    /// 读取记录的结果。只说观复自己说得清的：在一次成功的响应里带出去了、没读成、调用方中途断开 ——
    /// 没有「已采纳」那种话（客户端用没用，服务端认定不了）。
    /// </summary>
    public static string MemoryReadOutcomeLabel(string? outcome) => outcome switch
    {
        "Returned" => "已返回",
        "Failed" => "没读成",
        "Cancelled" => "中断",
        _ => string.IsNullOrWhiteSpace(outcome) ? "—" : outcome
    };

    public static string MemoryReadOutcomeClass(string? outcome) => outcome switch
    {
        "Returned" => "wb-chip-ok",
        "Cancelled" => "wb-chip-muted",
        "Failed" => "wb-chip-warn",
        _ => "wb-chip-muted"
    };

    /// <summary>哪个工具读的：读取记录里用短说法，别处没登记过的工具退回通用的中文说法。</summary>
    public static string MemoryReadToolLabel(string? tool) => tool switch
    {
        "guanfu_get_memory" => "读正文",
        "guanfu_list_memories" => "列记忆",
        "guanfu_get_context" => "取上下文",
        "guanfu_get_handoff_pack" => "取交接包",
        "guanfu_get_my_work" => "取工作包",
        _ => Tool(tool)
    };

    /// <summary>读到的是什么：索引里的一项，还是正文的第几个字到第几个字（按 Unicode 码点数）。</summary>
    public static string MemoryReadFormLabel(string? form, int offset, int chars) => form == "Body"
        ? chars > 0 ? $"正文第 {offset + 1}–{offset + chars} 字" : "正文"
        : "索引里的一项";

    /// <summary>导入预览里这一条打算怎么处理。</summary>
    public static string MemoryImportActionLabel(string? action) => action switch
    {
        "Add" => "新增",
        "FastForward" => "可快进",
        "Conflict" => "分叉，要你选",
        "Exists" => "不动",
        _ => string.IsNullOrWhiteSpace(action) ? "—" : action
    };

    public static string MemoryImportActionClass(string? action) => action switch
    {
        "Add" => "wb-chip-ok",
        "FastForward" => "wb-chip-agent",
        "Conflict" => "wb-chip-warn",
        _ => "wb-chip-muted"
    };

    /// <summary>修订候选的裁决结果。</summary>
    public static string MemoryCandidateStatusLabel(MemoryCandidateStatus status) => status switch
    {
        MemoryCandidateStatus.Pending => "待裁决",
        MemoryCandidateStatus.Confirmed => "已采纳",
        MemoryCandidateStatus.Ignored => "已忽略",
        _ => status.ToString()
    };

    /// <summary>
    /// 工具名 → 人话。
    ///
    /// 认不出来的原样透出（而不是编一个）—— 宁可显示一个陌生名字，
    /// 也不要显示一个错误的名字。
    /// </summary>
    public static string Tool(string? tool) => tool switch
    {
        null or "" => "—",

        // 文件与 git
        "fs_list" => "查看仓库目录",
        "fs_read" => "读取文件",
        "git_commit" => "提交代码",
        "git_push" => "推送代码",
        "shell_run" => "执行命令",

        // 数据库
        "db_query" => "查询数据库",
        "db_execute" => "执行 SQL",
        "db_schema" => "查看表结构",
        "db_list_connections" => "查看数据库连接",
        "db_list_rules" => "查看表级规则",
        "db_test_connection" => "测试数据库连接",
        // 同一批工具的 guanfu_ 前缀别名（新名字，旧名照旧可用）
        "guanfu_db_query" => "查询数据库",
        "guanfu_db_execute" => "执行 SQL",
        "guanfu_db_schema" => "查看表结构",
        "guanfu_db_list_connections" => "查看数据库连接",
        "guanfu_db_list_rules" => "查看表级规则",
        "guanfu_db_test_connection" => "测试数据库连接",

        // 审批
        "guanfu_revoke_approval" => "撤销审批",

        // 文档
        "doc_parse" => "解析文档",
        "doc_upload" => "上传文档",
        "doc_get_outline" => "查看文档大纲",
        "doc_get_text" => "读取文档正文",
        "doc_get_revisions" => "查看文档修订",
        "doc_list_struck" => "查看删除线内容",
        "doc_search" => "检索文档",
        "doc_list" => "列出文档",
        "doc_list_formats" => "查看文档格式",
        "doc_deprecate" => "废弃文档",
        "doc_restore" => "恢复文档",
        // 同一批工具的 guanfu_ 前缀别名（新名字，旧名照旧可用）
        "guanfu_doc_parse" => "解析文档",
        "guanfu_doc_upload" => "上传文档",
        "guanfu_doc_get_outline" => "查看文档大纲",
        "guanfu_doc_get_text" => "读取文档正文",
        "guanfu_doc_get_revisions" => "查看文档修订",
        "guanfu_doc_list_struck" => "查看删除线内容",
        "guanfu_doc_search" => "检索文档",
        "guanfu_doc_list" => "列出文档",
        "guanfu_doc_list_formats" => "查看文档格式",
        "guanfu_doc_deprecate" => "废弃文档",
        "guanfu_doc_restore" => "恢复文档",

        // 观复
        "guanfu_list_projects" => "查看项目列表",
        "guanfu_list_plugin_tools" => "查看项目插件工具",
        "guanfu_run_plugin_tool" => "运行项目插件工具",
        "guanfu_get_project" => "查看项目",
        "guanfu_create_task" => "新建任务",
        "guanfu_update_task" => "修改任务属性",
        "guanfu_list_tasks" => "查看任务列表",
        "guanfu_get_task" => "查看任务",
        "guanfu_get_task_by_key" => "按编号找任务",
        "guanfu_register_task_key_alias" => "登记旧编号",
        "guanfu_list_task_key_aliases" => "查看旧编号",
        "guanfu_claim_task" => "认领任务",
        "guanfu_get_context" => "读取任务上下文",
        "guanfu_set_plan" => "回写开发计划",
        "guanfu_update_status" => "推进状态",
        "guanfu_add_artifact" => "登记产物",
        "guanfu_update_artifact" => "更新产物",
        "guanfu_get_artifact" => "读取产物",
        "guanfu_deprecate_artifact" => "废弃产物",
        "guanfu_restore_artifact" => "恢复产物",
        "guanfu_report_test_result" => "回写测试结果",
        "guanfu_post_event" => "写一条动态",
        "guanfu_list_events" => "查看事件流水",
        "guanfu_archive_task" => "归档任务",
        "guanfu_assign_task" => "分派任务",
        "guanfu_list_dependencies" => "查看依赖",
        "guanfu_add_task_dependency" => "加依赖",
        "guanfu_remove_task_dependency" => "去依赖",
        "guanfu_list_approvals" => "查看审批",
        "guanfu_get_approval" => "查看审批详情",
        "guanfu_await_approval" => "等待审批",
        "guanfu_list_audit" => "查看审计",
        "guanfu_verify_audit_chain" => "验审计哈希链",
        "guanfu_bind_session" => "绑定会话",
        "guanfu_get_session" => "查看会话",
        "guanfu_start_review" => "开评审轮",
        "guanfu_get_review_pack" => "取评审包",
        "guanfu_submit_review" => "回写评审结论",
        "guanfu_import_review_findings" => "导入评审发现项",
        "guanfu_decide_review_finding" => "裁决评审发现项",
        "guanfu_record_review_evidence" => "登记评审报告证据",
        "guanfu_list_reviews" => "查看评审历史",
        "guanfu_get_review" => "查看评审汇总",
        "guanfu_export_events" => "导出事件流水",
        "guanfu_export_review" => "导出评审报告",
        "guanfu_list_milestones" => "查看里程碑",
        "guanfu_get_metrics" => "查看度量",
        "guanfu_get_project_config" => "查看项目配置",
        "guanfu_get_project_spec" => "查看项目规约",
        // 要人签字的两条通道：agent 发起，人批准后才生效
        "guanfu_set_project_spec" => "改项目规约（要人批准）",
        "guanfu_check_milestone_acceptance" => "检查能否验收",
        "guanfu_accept_milestone" => "验收里程碑（要人批准）",
        // 项目记忆：agent 只能提议，状态由人裁决
        "guanfu_list_memories" => "查看项目记忆",
        "guanfu_get_memory" => "读取记忆正文",
        "guanfu_propose_memory" => "提议项目记忆",
        "guanfu_sync_memories" => "同步记忆来源",
        "guanfu_reference_memory" => "引用记忆版本",

        // 项目 / 里程碑
        "guanfu_create_project" => "新建项目",
        "guanfu_create_milestone" => "新建里程碑",
        "guanfu_update_milestone" => "改里程碑",
        "guanfu_delete_milestone" => "删里程碑",
        "guanfu_assign_milestone" => "归组里程碑",

        _ => tool
    };

    /// <summary>
    /// 任务怎么称呼人。没有编号就用标题，两个都没有就说明「未关联任务」。
    /// 界面上不该出现一串 GUID —— 人认不出那是哪个任务。
    /// </summary>
    public static string TaskRef(string? key, string? title = null)
    {
        if (!string.IsNullOrWhiteSpace(key))
        {
            if (string.IsNullOrWhiteSpace(title))
            {
                return key;
            }

            // 标题里已经带了编号就别再前面加一遍 ——
            // 「REQ-001 REQ-001 订单列表要分页」看着像出了两次同样的东西。
            return title.TrimStart().StartsWith(key, StringComparison.OrdinalIgnoreCase)
                ? title
                : $"{key} {title}";
        }

        return string.IsNullOrWhiteSpace(title) ? "未关联任务" : title;
    }

    /// <summary>
    /// MCP 工具分组 → URL 短码。
    ///
    /// 分组名是中文，直接塞进 URL 会变成一串百分号编码（?cat=%E5%B7%A5%E4%BD%9C...），
    /// 没法发给人看。短码放这里，页面不各写各的。
    /// </summary>
    public static string ToolGroupSlug(string? group) => group switch
    {
        "观复组" => "guanfu",
        "文档组" => "docs",
        "数据库组" => "db",
        "通用组" => "general",
        _ => "other"
    };

    /// <summary>URL 短码 → MCP 工具分组名。认不出来就回「通用组」。</summary>
    public static string ToolGroupOf(string? slug) => slug switch
    {
        "guanfu" => "观复组",
        "docs" => "文档组",
        "db" => "数据库组",
        "general" => "通用组",
        _ => "通用组"
    };

    /// <summary>
    /// 产物类型的中文说法。
    ///
    /// 界面上不许露枚举名（`SqlScript` 不是人话）；
    /// 认不出来就原样透出，别硬凑一个像样的中文。
    /// </summary>
    public static string ArtifactTypeLabel(ArtifactType type) => type switch
    {
        ArtifactType.Plan => "计划",
        ArtifactType.DesignDoc => "设计文档",
        ArtifactType.CodeChange => "代码改动",
        ArtifactType.TestReport => "测试报告",
        ArtifactType.DeployRecord => "发布记录",
        ArtifactType.Screenshot => "截图",
        ArtifactType.Commit => "提交",
        ArtifactType.Document => "文档",
        ArtifactType.SqlScript => "SQL 脚本",
        ArtifactType.Script => "脚本",
        ArtifactType.Other => "其它",
        _ => type.ToString()
    };

    /// <summary>
    /// 认产物类型：枚举名（<c>SqlScript</c>）与中文说法（「SQL 脚本」）都认。
    ///
    /// 人敲命令用中文，agent 用枚举名 —— 两种都得能落地。
    /// </summary>
    public static bool TryParseArtifactType(string? text, out ArtifactType type)
    {
        type = ArtifactType.Other;

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();

        if (Enum.TryParse<ArtifactType>(trimmed, ignoreCase: true, out type))
        {
            return true;
        }

        foreach (var candidate in Enum.GetValues<ArtifactType>())
        {
            if (ArtifactTypeLabel(candidate) == trimmed)
            {
                type = candidate;
                return true;
            }
        }

        return false;
    }

    /// <summary>所有产物类型的中文说法，给「你传错了」的错误消息用。</summary>
    public static string ArtifactTypeNames()
        => string.Join("、", Enum.GetValues<ArtifactType>().Select(ArtifactTypeLabel));

    /// <summary>文档类别的中文说法。</summary>
    public static string DocumentKind(string? kind) => kind switch
    {
        DocumentKinds.Prd => "需求文档",
        DocumentKinds.TestCase => "测试用例",
        DocumentKinds.ApiDoc => "接口文档",
        DocumentKinds.Delivery => "交付文件",
        DocumentKinds.Other => "其它",
        null or "" => "其它",
        _ => kind
    };

    /// <summary>
    /// 交付清单上「来源」那一格：任务自己的写任务编号；直接挂在迭代版本上的文档没有任务，
    /// 写「迭代版本 · 名称」—— 它不属于哪个活，但得说清是哪个版本的。都不是就是「—」。
    /// </summary>
    public static string DeliverySource(string? taskKey, string? milestoneName)
    {
        if (!string.IsNullOrWhiteSpace(milestoneName))
        {
            return $"迭代版本 · {milestoneName}";
        }

        return string.IsNullOrWhiteSpace(taskKey) ? "—" : taskKey;
    }

    /// <summary>成员角色的中文说法。</summary>
    public static string MemberRole(string? role) => role switch
    {
        "Admin" => "管理员",
        "Member" => "成员",
        null or "" => "成员",
        _ => role
    };

    /// <summary>
    /// 绝对时间：鼠标停上去看的那种。
    ///
    /// 相对时间（「3 天前」「刚刚」）看不出是哪天哪一秒，所以相对时间后面
    /// 要跟一个悬浮提示给绝对时间。格式只在这里定一份 ——
    /// 各页各写各的，就会出现有的带日期有的不带。
    /// 默认到分钟；流水这种同一分钟里挤着好几条的地方要带秒。
    /// </summary>
    public static string AbsoluteTime(DateTimeOffset time, bool withSeconds = false)
        => time.ToLocalTime().ToString(withSeconds ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd HH:mm");
}

/// <summary>
/// 文档类别。
///
/// 类别是给人看的标签，界面、REST、MCP 共用这一份 ——
///
/// 各处自己写一套就会互相打架（同一个文件在两处显示不同的类别）。
/// </summary>
public static class DocumentKinds
{
    public const string Prd = "prd";
    public const string TestCase = "testcase";
    public const string ApiDoc = "apidoc";

    /// <summary>交付文件：要随版本发出去的东西（脚本、配置、说明书…）。</summary>
    public const string Delivery = "delivery";

    public const string Other = "other";

    /// <summary>全部类别（界面下拉用）。</summary>
    public static IReadOnlyList<string> All { get; } =
        [Prd, TestCase, ApiDoc, Delivery, Other];
}
