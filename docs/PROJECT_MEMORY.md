# 项目记忆（方案）

> 状态：**最初的方案稿，留作背景**。实施按后来的评审稿 `PROJECT_MEMORY_SPEC.md` 走（2026-12-09 ～ 12-10 四个阶段已做完），
> 本文的分节与数据模型与最终实现有出入，以评审稿、`docs/PLAN.md` 与 AGENTS.md 规矩 85 为准。
> 目标：让 Codex 与 Claude Code 积累的项目经验汇到观复一处 —— 人能看见来源、能纠正过时内容，
> 换 agent、换电脑之后新会话还能取回同一份。

## 0. 一句话

**观复按「人确认过的本机记忆源」把两种 agent 的原生记忆读进项目，人裁决条目状态，
两种 agent 通过 MCP 读同一份；观复不回写任何一方的原生记忆库，也不把记忆升级成项目规约。**

## 1. 为什么值得做（以及边界在哪）

代码能告诉新 agent「现在没有 CLI」，但不容易告诉它「CLI 是用户主动决定删的，本机文件交付已迁到 MCP」。
后一句才值得记，而且它属于**人的决定**，不是代码能推出来的事实。

官方口径恰好给这件事划了边界，两边都支持「只读入、不升规约、不回写」：

- Claude Code：自动记忆在 `~/.claude/projects/<project>/memory/`，一个 `MEMORY.md` 索引 + 每个主题一个文件；
  `<project>` 由 git 仓库推导，**同一仓库的多个 worktree 与子目录共用一份**；记忆是**本机的**，不跨机器；
  文件是普通 Markdown，人可以随时改（[官方说明](https://code.claude.com/docs/en/memory#storage-location)）。
- Codex：本地记忆**默认关闭**，启用后在后台从符合条件的旧对话生成本地记忆文件；
  官方明确「**必须遵守的规范写进 AGENTS.md 或入库文档，记忆只是回忆层**」，
  并称这些文件是「**自动生成的状态文件**」，不建议靠手改来管理
  （[官方说明](https://developers.openai.com/codex/memories)）。

第二条是本方案两条取舍的直接依据：不把记忆自动升成规约、不回写原生库。

### 已核实的仓库现状（方案建立在这些之上）

| 事实 | 位置 |
|---|---|
| 上下文包已经一次给全：任务 + 项目（含分支/HEAD）+ 计划 + 三层文档 + 产物 + 近期事件 + 允许的迁移 + 生效规约 | `src/Guanfu.Application/Services/TaskService.cs:1969` 附近，`TaskContextDto`（`Contracts/Dtos.cs:336`） |
| 规约只有人能写：MCP 只有读工具 `guanfu_get_project_spec`，写走界面 / REST 且要人工凭证 | `src/Guanfu.Mcp/PlanningMcpTools.cs:95`；AGENTS.md 规矩 36 |
| 读本机文件已有宿主实现：只认回环直连、必须绝对路径、单文件 30 MB | `src/Guanfu.Mcp/ILocalFileAccess.cs`、`src/Guanfu.Web/LocalFileAccess.cs` |
| 「人确认的本机东西」已有先例：项目插件 —— 预览 → 确认启用 → 存指纹；清单或路径变了要重新确认；MCP 调用必须是本机直连 | `src/Guanfu.Domain/ProjectPlugin.cs`、`src/Guanfu.Application/Services/ProjectPluginService.cs`、`src/Guanfu.Mcp/ProjectPluginMcpTools.cs`；AGENTS.md 规矩 79 |
| 插件配置**只有界面入口**（组件直接调应用服务 + `RequireHuman` 门禁），没有 REST 端点 | `src/Guanfu.Web/Components/ProjectPluginsPanel.razor` |
| 换机 = 整库导出 / 恢复（含库、文档原件、运行日志、交付包、密钥），且**拒绝导入到正在运行的数据目录** | `src/Guanfu.Infrastructure/WorkspaceArchiver.cs:173` 附近 |
| 仓库路径绑定分两列：`RepoPath`（人填的）+ `RepoRoot`（解软链的绑定键），换机后必须重绑 | `src/Guanfu.Application/Services/ProjectService.cs:165` 附近 |
| 单项目导出 / 合并**不存在**：`ExportService` 只有任务流水、评审报告、审计三种文本导出 | `src/Guanfu.Application/Services/ExportService.cs` |
| 审计条目只记参数、outcome、结果摘要、耗时；中央记录器**不记返回内容** | `src/Guanfu.Application/Services/ToolAuditService.cs:9`、`src/Guanfu.Mcp/ToolCallRecorder.cs` |
| 新表 / 新列不用改升级器（从 EF 模型推导） | AGENTS.md 规矩 14 |
| 路径边界统一走 `PathBoundary`（字面 + 解软链两层判定） | `src/Guanfu.Application/Services/PathBoundary.cs`；规矩 16 |

## 2. 范围

### 做

1. **记忆源**（人确认）：每个项目可以启用若干个本机记忆源目录，带指纹；路径或内容变了要重新确认。
2. **导入**：把源里的 Markdown 读成项目记忆条目 —— 保留原文、来源 agent、来源文件、来源时间、类型。
3. **人裁决**：条目状态（生效 / 已被取代 / 已退役）**只能由人改**；agent 只能提建议。
4. **共用读取**：两种 agent 通过 MCP 读同一份；上下文包带索引，正文按需取。
5. **可观测**：条目从哪来、现在算不算数、**哪次调用把哪些条目送给了哪个 agent**（送达记录）。
6. **迁移**：记忆随整库备份走；换机后重绑仓库、重配记忆源即可。

### 不做（明确写下来，避免开工时顺手扩出去）

- **不回写**任何一方的原生记忆库（Claude 的 `MEMORY.md` 由 Claude 自己写；Codex 的文件是自动生成的状态）。
- **不把记忆自动升级成项目规约**。规约只能人写（规矩 36），官方口径也是「必须遵守的写 AGENTS.md」。
- **观复不调模型、不做提炼**（AGENTS.md 的定位：不调模型、不跑 agent）。记忆正文原样存，提炼由外部 agent 做。
- **第一期不做 Codex 条目自动归因**（见 §7）。
- **不做单项目导出 / 合并**（另议；它牵连可见性、编号唯一索引与审计链，不是记忆功能该顺手带的）。
- **不做记忆的多版本历史**。记忆是「当前状态」语义，改动留痕靠事件与审计，不学产物那套 `Revision`。

## 3. 信任边界（这一节是方案的核心）

记忆里值得记的恰恰是**人的决定**（「CLI 是用户主动删的」）。所以三件事必须分开授权：

| 动作 | 谁能做 | 走哪条路 | 为什么 |
|---|---|---|---|
| 启用 / 停用 / 改记忆源目录 | **人** | 界面（`RequireHuman` 门禁），照项目插件的做法；**MCP 刻意不给工具** | 读本机目录 = 授出文件系统读面。跟「绑仓库路径只能人做」同权（规矩 17） |
| 导入 / 重新同步已启用的源 | 人 **或** 本机直连的 agent | 界面按钮；MCP `guanfu_sync_memories`（仅本机直连） | 源是人确认过的，读面已经授出；同步只是重新读 |
| 退役条目 / 标记被取代 / 确认 agent 提议的条目 | **人** | 界面（`RequireHuman`）；**MCP 不给** | 否则 agent 能把「用户决定删 CLI」悄悄标成过时 —— 用记忆推翻人的决定 |
| agent 交一条经验进来 | agent | MCP `guanfu_propose_memory` → 落地为**待人确认**，人点了才生效 | 提案说「两个 agent 都能把经验交进来」，但不能让 agent 自己造正式记忆 |
| 读条目 | 人 / agent | 界面；MCP `guanfu_list_memories` / `guanfu_get_memory` | 读是正常工作面 |

三条硬约束：

1. **MCP 工具不接受任意路径参数。** 只认「已启用的源」，不认调用方传进来的目录 —— 否则就是「agent 让观复把机器上任何文件读成项目记忆」。
2. **读源时必须过 `PathBoundary`**：绝对路径、落在已确认的源根之内（字面 + 解软链两层）、只读 `.md`、只读源根这一层（不递归）、大小与文件数有上限。越界一律拒并说清原因。
3. **状态迁移与规约同权**：agent 只能写「建议 + 理由」，不能改状态。界面上要把「这条是谁标的」写清楚。

## 4. 数据模型

独立实体，**不塞进 `Document`**。理由：`Document` 会被交付包按迭代打包（`DeliveryPackageService` 把文档与产物一起打进 zip 与清单），记忆混进去会污染交付物；而且 `Document` 没有「来源 agent / 被谁取代 / 送达记录」这些字段。

### `MemorySource`（人确认过的源）

| 字段 | 说明 |
|---|---|
| `Id` | |
| `ProjectId` | 归属项目 |
| `Agent` | `claude-code` / `codex`（枚举落库，中文说法走 `UiText`） |
| `RootPath` | 人填的绝对路径（界面上显示的就是它） |
| `RootReal` | 解软链后的规范化路径（判定与去重用；照 `RepoPath` / `RepoRoot` 的分工） |
| `Fingerprint` | 启用时算的清单指纹（路径 + 文件名 + 大小 + mtime），经本机凭证签名后保存 —— 照 `ProjectPlugin.Fingerprint` |
| `EnabledAt` / `DisabledAt` | |

唯一索引：`(ProjectId, RootReal)`。

### `MemoryEntry`（一条记忆）

| 字段 | 说明 |
|---|---|
| `Id` | |
| `ProjectId` | **必填**（见下方「为什么不做成可空」） |
| `SourceId` | 来自哪个源；agent 提议的条目为空 |
| `Agent` | 来源 agent |
| `SourcePath` | 相对源根的文件名（如 `MEMORY.md`、`feedback_testing.md`） |
| `Title` | 首行标题 / 文件名，给界面与索引用 |
| `Body` | **原文**（Markdown 原文；渲染时关原始 HTML，走 `MarkdownRenderer` + `LinkUrlPolicy`，规矩 15） |
| `Kind` | `Index`（`MEMORY.md`）/ `Topic`（主题文件）/ `Proposed`（agent 提议） |
| `Type` | Claude frontmatter 的 `type`：`user` / `feedback` / `project` / `reference`；没有就空 |
| `ContentHash` | 正文哈希，幂等与变更检测用 |
| `SourceModifiedAt` | frontmatter 的 `modified`（ISO 8601），没有就用文件 mtime |
| `ImportedAt` / `UpdatedAt` | 观复什么时候知道 |
| `Status` | `Active` / `Pending`（待人确认）/ `Superseded` / `Retired` / `SourceMissing` |
| `SupersededById` | 被哪条取代（两条都留着，各带出处） |
| `StatusReason` / `StatusBy` / `StatusAt` | 谁在什么时候因为什么改的 |

索引：`(ProjectId, SourceId, SourcePath)` 唯一（同一源同一文件只有一条）；`(ProjectId, ContentHash)` 查重；`(ProjectId, Status)`。

**为什么 `ProjectId` 必填、不提前做成可空**：Codex 的「待归属」是二期的事（§7）。可空的 `ProjectId` 会牵连可见性过滤、作用域解析、MCP 凭证项目范围核对（一堆地方都假设项目存在）。二期用独立的「收件箱」表来装未归属条目，别让主表提前付这个代价。

**幂等与变更**：同一 `(源, 文件)` 重复同步 → 哈希没变就什么都不做；哈希变了 → 就地更新正文与 `SourceModifiedAt`，记一条事件。源里文件没了 → 标 `SourceMissing`（**不自动删**：人可能还要看），由人决定退役。

### `MemoryDelivery`（送达记录）

| 字段 | 说明 |
|---|---|
| `Id` / `ProjectId` / `TaskId?` | 这次送达落在哪个项目 / 哪个活上 |
| `AgentId` | 哪个 agent（凭证优先，否则自报，规矩 54） |
| `ToolName` | `guanfu_get_context` / `guanfu_get_memory` / `guanfu_list_memories` |
| `EntryIds` | 这次返回了哪些条目（JSON 数组；照 `DeliveryPackageItemDto` 存 JSON 的先例） |
| `DeliveredAt` | |

索引 `(ProjectId, DeliveredAt)`。**只记送达，不记采纳** —— 单靠读取记录无法确认模型在某次决策里实际用了它（规矩 38 的口径：查证不了的东西不要摆成看起来可查证的）。表只增不减，要给保留上限（例如每项目最近 N 条）+ 清理策略，别让它悄悄撑爆。

## 5. 读取路径

### 上下文包：带索引，不带正文

`TaskContextDto` 末尾加一个可选字段（带默认值，位置参数不受影响）：

```csharp
IReadOnlyList<MemoryEntryDto>? Memories = null   // 索引级：标题 / 类型 / 来源 / 时间 / 状态
```

理由：`MEMORY.md`（官方上限 200 行 / 25 KB）+ 若干主题文件，全量塞进每次 `guanfu_get_context` 既贵又吵，而观复不知道哪条与当前任务相关。**索引进上下文，正文按需取**；`MEMORY.md` 那条（`Kind=Index`）优先带，因为 Claude 自己也是每次会话只自动加载它。

### MCP 工具（都归「观复组」，`guanfu_` 前缀）

| 工具 | 读写 | 说明 |
|---|---|---|
| `guanfu_list_memories` | 读 | 按项目列条目，可按关键字 / 状态筛，`limit` 有上限（规矩 31）。返回索引级 |
| `guanfu_get_memory` | 读 | 取一条正文（记送达） |
| `guanfu_propose_memory` | 写 | agent 交一条经验 → 落地为 `Pending`，等人确认 |
| `guanfu_sync_memories` | 写 | 从**已启用的源**重新读入；仅本机直连；不接受路径参数 |

不给的工具：启用 / 停用源、退役、标记取代、编辑正文 —— 那些是人的动作。

契约要求（`McpToolContractTests` 会自动管住）：
- 工具名只用下划线、不重复；
- 返回类型不能是裸字符串 / 裸 bool / `object`；自定义结果类型必须同时有 `Ok` 与 `Error`；
- 入参 / 返回值要能生成 JSON Schema —— **别给 `Guid` 位置参数加默认值**（规矩 43，服务会起不来）；
- 不在 `ToolCallRecorder.SelfAuditedTools` 里 → 中央记录器自动留痕，不用自己写审计。

### REST

**第一期不加 REST 写端点**，照项目插件的先例（配置只在界面上做，组件直接调应用服务 + `RequireHuman`）。
这样 `EndpointClassificationTests` 的开放 / 敏感清单都不用动，也不多开一扇门。

代价：端到端脚本没法驱动「启用源」这一步（e2e 起的是真服务，只能走 REST 与 MCP）。方案是：
**导入的正确性用单测覆盖**（`GuanfuTestHost` + 临时目录），**e2e 只验拒止路径**（源没启用时 `guanfu_sync_memories` 要拒、非本机要拒、`guanfu_list_memories` 在空库上形状正确）。
如果 later 确实想要脚本化配置，再加敏感端点，并**同时**补 `HumanTokenPolicy.IsSensitiveEndpoint` 与端点对账清单 —— 不要为了测试好写就先开一扇门。

## 6. 界面

- **项目页新增「记忆」页签**（`ProjectBoard.razor` 的页签跟着 URL 走，规矩 32）：一个对象一套页签，不摆右侧栏。
- **源配置放在项目页的「设置」页签里**，与 `ProjectPluginsPanel` 并排 —— 它是本机路径配置，属项目设置，不属记忆浏览。
- 列表：`.wb-table` 包在 `.wb-table-scroll` 里 + `ListPager` 分页（规矩 31）；定时刷新不拨页码。
  列：标题 / 来源（agent + 文件名）/ 类型 / 来源时间 / 状态 / 操作。长文本列给 `min-width`，路径列 `white-space: nowrap`。
- 状态与来源的中文说法一律走 `UiText`（新增 `MemoryStatus*` / `MemoryAgent*`），**界面上不许露 GUID 与枚举名**（规矩 30）。
- 正文给人看**渲染结果**（规矩 57），走 `MarkdownRenderer`（已 `DisableHtml()`）+ `LinkUrlPolicy`。
- 页面顶部写一句边界：**「必须遵守的规矩写在『规约』里，记忆只是回忆层」** —— 与官方口径一致，也防人把硬规矩只写进记忆。
- 「已被取代」的两条都要留着并各带出处，别把旧的那条藏起来。
- 人的动作（退役 / 标记取代 / 确认提议 / 启用停用源）走 `RequireHuman`，一页只亮一个门禁面板（规矩 67）。

## 7. 两种来源的接入

### Claude Code（一期，已核实）

- 源根默认在 `~/.claude/projects/<project>/memory/`，但**基目录可被改**（`autoMemoryDirectory` 设置、`CLAUDE_CONFIG_DIR`、`CLAUDE_CODE_PROJECT_DIR_NAME`），
  而且 `<project>` 目录名的编码规则没有公开文档 —— 所以**观复不猜、不硬编码**，由人把目录填进来，预览确认。
- 条目单位：**一个主题文件 = 一条记忆**；`MEMORY.md` 单独一条（`Kind=Index`）。
- frontmatter：`type`（`user` / `feedback` / `project` / `reference`）与 `modified`（ISO 8601）直接落成 `Type` / `SourceModifiedAt`；没有 frontmatter 就用文件 mtime。
- 同一仓库的多个 worktree 共用一份 → 「按项目落库」天然成立，不需要归因。
- 读取限制：只读源根这一层的 `.md`（不递归）；单文件 1 MB（`MEMORY.md` 官方加载上限才 25 KB，1 MB 足够宽松）；单源最多 500 个文件、总量 20 MB。超限要**报出来**，不静默截断。

### Codex（二期，布局未一手核实）

官方页仍写 `~/.codex/memories`；多个第三方一致报告 Codex CLI 0.165.0（2026-10-27）起新 profile 默认走 `memories_v2/`
（v1 / v2 分开存放、迁移期双写；v2 是 `memory_summary.md` + 会话摘要，v1 还有 `raw_memories.md` 与 skills 目录）。
**这些细节我没有从官方文档一手核实**，所以导入器必须**探测 + 人确认**，不能硬编码版本判断：

1. 预览时列出候选目录（`memories` / `memories_v2`）与其中的文件，让人选哪个是现行源；
2. 不自动判断「哪份是现行的」——v1 / v2 并存时猜错就是导入一份过期记忆。

**归因是真正的难点**：v2 的 `memory_summary.md` 是**跨会话的汇总**，一份里可能同时涉及多个仓库与个人偏好。三条路：

| 路 | 判断 |
|---|---|
| 按条目切分后自动归到项目 | 不可靠。切分规则无依据，错误归因比不归因更糟 |
| 读 Codex 会话记录里的工作目录当证据 | 那要读会话日志 —— 比记忆目录大得多的一扇门，**单独立项**，不进本方案 |
| 整份进「收件箱」，人在界面上挑哪些进哪个项目 | **二期先做这个**。证据不足的留给人挑，与提案一致 |

另外值得知道：Codex 0.165.0 起自己就能把 Claude Code 的记忆导入它的 store（第三方报告，唯一支持的外部来源）。
那是**一次性导入进 Codex 自己的库**，不是跨 agent 共用、可人工纠正、带送达记录的项目记忆 —— 观复这一层的价值不受影响，但别把它当竞品去重复实现。

## 8. 换电脑

现状能搭的路径：

**新电脑拉下代码 → 恢复观复数据目录 → 把原项目重新绑定到新的仓库目录 → （可选）重配记忆源 → Codex 或 Claude Code 连上观复，开工时拿到同一份项目记忆。**

要点与坑：

- 记忆条目在库里，**随整库备份走**；恢复拒绝导入到正在运行的数据目录（`WorkspaceArchiver`），所以要么停服务、要么指向新目录 —— 现有行为，不改。
- 记忆源是**本机路径**，换机后必然失效：界面要在源失效时明说「路径不存在，重新指定」，指纹不匹配要重新确认（照插件）。
  **记忆正文不依赖源还在** —— 这是把记忆存进观复的意义。
- 仓库路径同样要重绑（`RepoPath` / `RepoRoot`），且只能人做（规矩 17）。
- 审计链头归档必须在数据目录**之外**（规矩 34），新机器上归档路径不同会对账报差异。**这条不在本方案范围内，但同一条迁移路径上会撞到**，写在这里免得排查时走弯路。
- 「只把某一个项目的记忆带到另一台已有观复数据的电脑」需要**单项目导出与合并** —— 现在没有，本方案不做（§2）。
- 想让新会话知道「该去观复取记忆」，在仓库的 agent 指引里放一句开工约定（AGENTS.md / CLAUDE.md）即可；这属于仓库指引改动，不属观复功能。

## 9. 分期

### 刀 1：看得见 + 换 agent 能取回（建议先做这个）

- 实体与建表（`MemorySource` / `MemoryEntry` / `MemoryDelivery`）+ `IAppDbContext` / `GuanfuDbContext` 的 `DbSet` 与索引（升级器自动跟上，规矩 14）。
- 源：预览 → 确认启用（指纹）→ 停用；界面在「设置」页签，界面 `RequireHuman` 门禁。
- 导入：Claude Code 目录，frontmatter 解析，幂等，限额，只读一层，边界判定。
- 只读界面：项目页「记忆」页签，表格 + 分页，渲染正文。
- MCP：`guanfu_list_memories`、`guanfu_get_memory`、`guanfu_sync_memories`；上下文包带索引。
- 送达记录落地。
- 测试（见 §10）。

**验收**：在项目里启用一个 Claude Code 记忆目录 → 同步 → 界面上能看到每条的来源文件与时间 →
换一个 agent（Codex）调 `guanfu_list_memories` 拿到同一份 → 送达记录里能看到哪次调用给了谁。

### 刀 2：人裁决 + agent 交经验

- 状态迁移（退役 / 标记被取代 / 确认提议），全部人的动作；`guanfu_propose_memory` 落地为 `Pending`。
- 「已被取代」两条并存、各带出处；界面按状态筛。
- 事件类型：`memory.imported` / `memory.retired` / `memory.superseded` / `memory.proposed`（`TaskEventTypes`，带结构化 Payload，规矩 20）。

### 刀 3：Codex 源

- 候选目录探测 + 人选源；整份进收件箱，人挑归属。
- 不做自动归因。

### 刀 4（可选，另议）

- agent 在交接 / 事件里显式引用某条记忆 → 引用挂回任务（建议走 `guanfu_post_event` 的结构化 payload，不新增写工具）。
- 人工「提升为规约」动作（人点，REST / 界面要凭证；**agent 没有**）。
- 单项目导出 / 合并。

## 10. 测试清单

**单测**（`tests/Guanfu.Tests/`）：
- `MemoryImportTests`：幂等（重复同步不新增）、内容变更就地更新、frontmatter 解析（`type` / `modified`）、无 frontmatter 用 mtime、
  超限（单文件 / 文件数 / 总量）要报不截断、只读一层不递归、软链越界要拒（`PathBoundary` 两层判定）、源里文件没了标 `SourceMissing` 而不删。
- `MemorySourceTests`：预览 → 确认；指纹变了要重新确认；路径不是绝对路径要拒；非本机调用要拒。
- `MemoryStatusTests`：agent 改不了状态（只能提建议）；人改状态要留 `StatusBy` / `StatusAt` / 理由。
- `MemoryDeliveryTests`：三个读工具都记送达；`limit` 生效；空库形状正确。
- `MemoryContextTests`：上下文包带索引**不带正文**；`MEMORY.md` 那条优先。
- `ListLimitTests` 补一条：记忆列表有上限。

**契约测试**（自动覆盖，但要知道它们在管什么）：
- `McpToolContractTests`：新工具的名字、结果形状、Schema 生成 —— 加工具就会自动被扫到。
- `EventLedgerContractTests`：只要写事件，就必须有 `EventType` 与合法 JSON `Payload`。
- `EndpointClassificationTests`：第一期不加 REST 写端点 → 不用动；加了就要同时补敏感判定与清单。
- `McpToolErrorTests`：工具判出来的失败要给 `{ok:false,error}` 形状。

**端到端**（`tests/e2e/`）：`mcp_e2e.py` 加一段 —— 源没启用时 `guanfu_sync_memories` 拒、非本机直连拒、空库上 `guanfu_list_memories` 形状正确；
导入的正确性由单测覆盖（理由见 §5）。

**总账**：`./tests/verify.sh`（编译 → 单测 → 端到端）。

## 11. 风险与未决

| 风险 | 处置 |
|---|---|
| Codex 的目录布局未一手核实（v1 / v2 / 双写） | 探测 + 人确认，不硬编码；文档里标明来源与不确定 |
| Claude 的 `<project>` 目录名编码规则未公开，且基目录可被设置改掉 | 源目录由人填，观复不猜 |
| 记忆正文撑爆上下文 | 索引进上下文、正文按需取（§5） |
| 人把「必须遵守」的硬规矩只写进记忆 | 界面写明边界；刀 4 提供人工「提升为规约」 |
| agent 用记忆推翻人的决定 | 状态只能人改；agent 提议的条目要人确认（§3） |
| 送达记录只增不减 | 每项目保留上限 + 清理策略 |
| 团队形态下的可见性 | 记忆挂在项目上 = 该项目的人都看得见（与规矩 76 项目级共用文档同一口径），不新增成员级隔离 |
| 归档的项目 | 归档后不再往里导入（与建任务、挂文档同一个口径） |
| 端到端无法驱动「启用源」 | 单测覆盖导入 + e2e 只验拒止；不为测试先开 REST 门 |

## 12. 预估改动面

| 位置 | 内容 |
|---|---|
| `src/Guanfu.Domain/Entities.cs` | `MemorySource` / `MemoryEntry` / `MemoryDelivery` |
| `src/Guanfu.Application/IAppDbContext.cs`、`src/Guanfu.Infrastructure/GuanfuDbContext.cs` | `DbSet` + 索引与唯一约束（升级器自动跟上） |
| `src/Guanfu.Application/Contracts/Dtos.cs` | `MemoryEntryDto` / `MemorySourceDto` / `MemoryDeliveryDto`；`TaskContextDto` 末尾加可选 `Memories` |
| `src/Guanfu.Application/Contracts/UiText.cs` | 记忆状态、来源 agent 的中文说法 |
| `src/Guanfu.Application/Services/MemoryService.cs`（+ 接口） | 源管理、导入、状态迁移、送达记录 |
| `src/Guanfu.Application/Services/IMemorySourceReader.cs` | 读本机目录的抽象；实现放宿主（照 `ILocalFileAccess` 的分工，规矩 18：应用层不依赖 Hosting） |
| `src/Guanfu.Mcp/MemoryMcpTools.cs` | 四个工具 |
| `src/Guanfu.Web/Components/ProjectMemoryPanel.razor`、`ProjectMemorySourcePanel.razor` | 浏览与源配置 |
| `src/Guanfu.Web/Components/Pages/ProjectBoard.razor`、`ProjectSettingsPanel.razor` | 「记忆」页签；设置页挂源面板 |
| `tests/Guanfu.Tests/*` | §10 的单测 |
| `tests/e2e/mcp_e2e.py` | 拒止路径 |
| `AGENTS.md`、`docs/PLAN.md` | 补一条规矩（记忆的边界：只读入、不升规约、源由人确认、状态由人裁决）与一笔实施记录 |

## 13. 开工前要定的三件事

1. **刀 1 的源配置只走界面**（照插件先例，不加 REST 写端点）—— 同意的话，e2e 就只验拒止路径。
2. **上下文包只带索引、正文按需取** —— 同意的话，`guanfu_get_memory` 是 agent 取正文的唯一路（多一次调用，但上下文不被撑爆）。
3. **记忆不给编号**（界面上显示「来源文件 · 标题」，不套 `MEM-001` 那套）—— 记忆不需要被 PR 引用，套任务编号体系只会把两套唯一索引搅在一起。

这三条定了，刀 1 就可以直接开工。
