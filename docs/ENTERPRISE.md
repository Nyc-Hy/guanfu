# 企业验收说明

这份文档回答一个问题：**这套东西能不能在企业里用？**
答案不是「能」或「不能」，而是**逐条能力 → 落地位置 → 自动化证据**。
每一条都能用一条命令复现；不能复现的，老实写在最后一节。

一条命令跑完全部验收：

```bash
./tests/verify.sh
```

它会依次做三件事并给总账：编译（0 警告）→ 单元测试 → 端到端（七条链路）。
条数每次都在变 —— **以这次运行的输出为准**，别照抄文档里的旧数字。
端到端自己起临时观复、跑完即收，不留状态。

---

## 一、先说清楚观复是什么

**它是一个给 agent 用的项目管理工具** —— 第一公民是 agent，人也要用。
任务、里程碑、依赖、状态机是内核；MCP 工具集把这些原语喂给 agent；
审计与审批是让人敢信这个看板的底座。

这条定位落到具体，是三件事：

1. **追踪任务进度** —— 状态机 + append-only 事件账本 + 评审门禁；
2. **归档开发产物** —— agent 登记报告、脚本等内容，项管可按迭代版本打包；
3. **留下数据库调用的记录** —— SQL 原文、目标库、目标表、影响行数、审批人。

观复**不提供 AI 服务** —— 不调模型、不跑 agent、不生成需求理解与开发计划。
智能动作发生在外部 agent 进程里，它们通过 MCP 工具驱动观复的状态流转（命令行已于 2026-11-29 移除）。

数据库写入按项目表规则审批。开发机上的 Codex 使用本机工作区完成代码、测试和 Git 操作。

还有一层**归属**：agent 的对话跟哪个项目、哪个任务绑在一起，是**绑定键说了算**的 ——
项目创建时绑定本地仓库，agent 在这个目录里干活就自动落到这个项目。
审计里的项目与任务归属不靠 agent 自觉填。

---

## 二、逐条能力与证据

### A. 数据库写入审批

`db_execute` 通过 `ApprovalGate` 请求并消费审批。链路 D 验证未经批准、被撤销或改换目标的请求无法到达数据库；
`GateHardeningTests` 使用测试执行器验证批准后的实际调用次数、结果摘要和取消时的审批收尾。

**写操作能选库**（2026-12-08）：`db_execute` 与 `db_query` 认同一套 `connectionId` / `connectionName`，省略则用默认连接；
审批单、表级规则、会话级授权都绑在所选的连接上 —— 在 UAT 上批出的会话授权不跨到 SIT。
默认连接在连接管理页换（「设为默认」），与新建连接同权，REST 要人工凭证，MCP 没有这个工具。
**落地**：`DatabaseMcpTools.ResolveConnectionAsync`、`DbConnectionService.SetDefaultAsync`（AGENTS.md 规矩 4、17、80）
**自动化证据**：端到端 **D9.1**（审批单绑所选连接、换连接续跑不消费审批、选不到的连接明说、连接名误填进 callerId 被拒）、
链路 D 的「换默认连接」（没凭证 401、有凭证换得了、不指明连接的写跟着新默认走）；单测 `DbConnectionSelectionTests`（12）

### B. 审批绑定执行对象

审批绑定工具、指纹和项目。数据库写入指纹包括连接 ID、目标服务器、数据库和 SQL。
`ApprovalGateTests` 验证换 SQL、换项目、旧工具审批、重复消费和并发消费。
续跑时连接对不上（选了别的连接、默认连接被换掉）在**消费审批之前**就拒，审批还在；
等人批的这段时间里默认连接被换，执行前再拦一次（`DbConnectionSelectionTests`）。

### D. 数据保护：只读通道不许写

| 项 | 内容 |
|---|---|
| 能力 | `db_query` 只放行能确认为只读的语句；写操作和**认不出来的语句**一律拦下 |
| 落地 | `src/Guanfu.Infrastructure/SqlStatementClassifier.cs`（ScriptDom AST，不看首关键字）<br>`WITH c AS (...) SELECT` 与 `WITH c AS (...) UPDATE` 首关键字都是 WITH，`SELECT ... INTO` 会建表 —— 只有看 AST 才分得开<br>`OPENROWSET` / `OPENQUERY` / `OPENDATASOURCE` / `OPENXML` 一律判 Unknown |
| 自动化证据 | 端到端 **D8**（`UPDATE` 被拦、错误信息指引改用 `db_execute`；`EXEC` 被拦）<br>单测 `SqlStatementClassifierTests`（42） |

表级规则也在守，三档：
- `AllowRead=false` 的表不许读；
- `WriteRequiresApproval=false` 的表免审批写（免的只是「等人工点头」，审计照写）；
- `WriteForbidden=true` 的表**一律不许写** —— 连人工审批都不放行（审批是流程，禁写才是保证）。

写目标的识别走 AST（`SqlWriteTargetAnalyzer`）：别名（`UPDATE t … FROM Secret AS t` 写的是
Secret）、跨库（`OtherDb.dbo.T`）、`INSERT … EXEC` 一律判「认不出」→ 转人工审批，
免审批的判定不会认错表。单测 `SqlWriteTargetAnalyzerTests`（13）、`DbTableRuleTests`。

### D2. 项目级规约：人定规矩，agent 读得到

| 项 | 内容 |
|---|---|
| 能力 | 项目目标、完成定义（DoD 逐条）、提交信息约定、测试命令、分支命名、红线与禁忌 —— **人填、agent 读**；改规约要人工凭证 |
| 落地 | `src/Guanfu.Domain/Entities.cs`（`ProjectSpec`）<br>`src/Guanfu.Application/Services/ProjectSpecService.cs`<br>`guanfu_get_project_spec` + 上下文包 + 评审包 |
| 自动化证据 | 单测 `ProjectSpecTests`（7）<br>端到端（agent 读到 DoD 逐条、上下文包里带着规约） |

评审时它就是尺子：七个维度是通用的，规约是这个项目特有的 —— 「什么算做完」不再各说各话。

### D3. 里程碑验收与用量闸门

| 项 | 内容 |
|---|---|
| 能力 | 里程碑验收（人的签字：子树里的活做完 **且** 这个版本的完成定义逐条判过；签过之后里面的活不许回退）；每任务工具调用上限（可执行的节流阀）；用量统计（**只记观复自己数得出来的**：工具调用次数 / 工具种类 / 事件数 / 租约时长。token 与费用**刻意不记** —— 观复不知道用的哪个模型什么套餐，自报的数字在审计上站不住） |
| 落地 | `src/Guanfu.Application/Services/MilestoneService.cs`（验收 / 撤销验收）<br>`src/Guanfu.Application/Services/TaskUsageService.cs`<br>MCP 中央过滤器（`McpServiceCollectionExtensions`）里的用量闸门 |
| 自动化证据 | 单测 `MilestoneAcceptanceTests`（10）、`TaskUsageTests`（4）、`AgentHandoffTests`（5）<br>端到端 F4.2（超上限后工具调用被拦下，错误信息给出上限） |

多 agent 协作的痕迹也在：交接点（`task.handoff`，带 from / to / reason）与
**带上下文的交接**（接手的人看得见上一个是谁、为什么交）；agent 也能主动把活交回去。
还有**可解释的调度**：`IDispatchService.SuggestAsync` 给出「先干哪个」并附理由
（优先级、权重、等待时长、解锁数），agent 与人看同一份 —— 派单不再靠猜。

### E. 身份与授权：敏感操作要人工凭证

| 项 | 内容 |
|---|---|
| 能力 | 裁决审批、改项目配置、存数据库密码、启动 agent、工作区搬迁、**新建项目** —— 没凭证直接 401 |
| 落地 | `src/Guanfu.Web/HumanTokenMiddleware.cs` + `HumanTokenPolicy.IsSensitiveEndpoint`（端点级规则表）<br>token 落在数据目录的 `.human-token`（0600），启动横幅打印 |
| 自动化证据 | 端到端 **D12**（不带人工凭证打包交付 → `HTTP 401`；团队形态下未登录访问业务接口 → 401）。原先这里引的 E2（CLI 不带凭证改项目配置）属于已删除的链路 E<br>单测 `HumanTokenTests`（47）、`EndpointClassificationTests`（6） |

`EndpointClassificationTests` 会枚举所有 `/api` 写端点，断言该要人工凭证的要、读端点别误伤 ——
**新增敏感端点漏一条规则 = 开一扇门**，所以这条由测试钉住。

新建项目可以同时配置仓库路径，沿用项目配置的人工凭证校验。

### F. Web 安全：跨站与 DNS rebinding

| 项 | 内容 |
|---|---|
| 能力 | `/api` 写方法的 `Origin` 必须与 `Host` 同源；`Host` 头必须在允许清单里（默认回环） |
| 落地 | `src/Guanfu.Web/OriginHostGuard.cs`（策略层是纯函数，方便单测）<br>内网部署用 `Guanfu:AllowedHosts` 显式放行 |
| 自动化证据 | 单测 `OriginHostGuardTests`（57） |

只监听回环挡不住 rebinding —— 浏览器发出来的 `Host` 就是攻击者的域名，所以必须验 Host。

### G. 可审计：谁在什么时候干了什么

| 项 | 内容 |
|---|---|
| 能力 | **每次工具调用**逐条留痕（谁调的、哪个项目、哪个任务、用的哪条审批、结果如何）；写操作与数据库访问另记 SQL 原文与结果摘要；审计表只追加不修改；链头可归档到观复的数据目录**之外** |
| 落地 | `src/Guanfu.Application/Services/ToolAuditService.cs`（append-only + 哈希链）<br>`src/Guanfu.Infrastructure/AuditChainArchiver.cs`（链头外部归档与对账）<br>写工具无论成功、失败、被策略拦下（`denied`）都记 |
| 自动化证据 | 端到端 **D10**（`pending` / `success` / `denied` 三种结果都留痕，approvalId 与 callerId 都记上）<br>单测 `AuditChainTests`（链断点定位）、`AuditChainArchiveTests`（8：归档、删过查得出、改过查得出、路径在观复里面要拒）<br>查账：`/audit` 页按工具 / 项目 / 任务筛，或 `GET /api/audit?toolName=&projectId=&taskId=&limit=`（命令行的 `guanfu audit list` 已于 2026-11-29 移除） |

### H. 事件账本：机器可读，不是自由文本

| 项 | 内容 |
|---|---|
| 能力 | 每条事件带固定 `EventType` + 结构化 JSON `Payload`；消费方按 EventType 判定，不去猜 `Note` |
| 落地 | `src/Guanfu.Domain/Entities.cs`（`StatusEvent`）、`TaskEventTypes`（固定标识表） |
| 自动化证据 | 单测 `EventLedgerContractTests`（2）<br>导出入口：MCP `guanfu_export_events`、REST `GET /api/tasks/{id}/export/events`。原先这里引的 `guanfu task events` 属于已移除的命令行（2026-11-29）；七条链路里没有专门验导出格式的断言 |

### H3. 团队部署：谁在操作必须是真的

| 项 | 内容 |
|---|---|
| 能力 | **凭证**在签发时就把身份绑上（成员名 / agent id）+ 可见范围；运行时带的只是那把钥匙。明文只显示一次，库里只存哈希。**`/mcp` 端点校验凭证**，任务、文档、产物及数据库工具按项目范围授权 |
| 落地 | `src/Guanfu.Domain/Entities.cs`（`AccessCredential`）<br>`src/Guanfu.Application/Services/CredentialService.cs`（签发 / 校验 / 吊销）<br>`src/Guanfu.Web/CredentialMiddleware.cs`（`/mcp` 门禁）<br>`src/Guanfu.Web/Components/Pages/Credentials.razor`（「访问凭证」页签）<br>可见范围在 `ProjectScopeResolver.ResolveOrNullAsync` 统一卡 —— 所有带项目的工具都从那儿过 |
| 自动化证据 | 单测 `CredentialServiceTests`（8：明文只给一次、错的换不到身份、吊销即失效、过期即失效、可见范围）<br>端到端 A：带错的凭证连不上 `/mcp` |

**例外 —— 单人形态（2026-11-29）**：没建成员、也没有生效中凭证的部署，从本机直接发出（转发前后都是回环地址）
且**不带 `Origin` 头**的 `/mcp` 请求免凭证，身份是本机这个人（全权）。四个条件缺一不可；
发一把凭证或建一个成员就回到「必须带凭证」。请求带了 token 就只认 token（配错了照样 401）。
落地在 `src/Guanfu.Web/CredentialMiddleware.cs`；端到端 A 开头验这条（不带钥匙能列工具、带错钥匙被拒），
单测 `CredentialMiddlewareTests`。

**还差的**：凭证是自己签发的，没有接 SSO / OIDC —— 「谁签发了这把钥匙」仍然靠人自己写备注。
真要上企业，把签发那一步接到公司的身份系统上；观复这边只管「签发时绑谁」。

### H2. 时间线不说谎：补报也带实际发生时间

| 项 | 内容 |
|---|---|
| 能力 | agent 在观复够不着的时候把活干完了（网络不通 / 观复在维护 / 上一轮会话干的），报上来时给**实际发生时间**。账本上两个时间分开记：`OccurredAt`（什么时候发生）与 `CreatedAt`（观复什么时候知道的）；界面给补报的事件挂「补报」标记并摆出两个时间。**未来的时间不收**（还没发生的事不能补报），离谱的过去也拒 |
| 落地 | `src/Guanfu.Domain/Entities.cs`（`StatusEvent.OccurredAt`）<br>`src/Guanfu.Application/Services/TaskService.cs`（`ResolveOccurredAt` / `OccurredAtIfBackdated`）<br>MCP `guanfu_set_plan` / `guanfu_add_artifact` / `guanfu_report_test_result` / `guanfu_post_event` 的 `occurredAt` 参数 |
| 自动化证据 | 单测 `OfflineBackfillTests`（9：发生时间进事件与载荷、不补报时不挂标记、未来的时间被拒、离谱的过去被拒、产物与测试结果同样带发生时间）<br>端到端 A：补报带 `occurredAt` → 事件返回发生时间；给 2099 年的时间 → 被拒并说明原因 |

### H4. 本地文件按路径收：命令行上报的替代（2026-11-29）

| 项 | 内容 |
|---|---|
| 能力 | 调用方与观复在同一台机器上时，`guanfu_add_artifact` 收 `localPath`（本地文本文件的绝对路径，内容当产物正文）、`doc_upload` 收 `localPaths`（一组绝对路径，文件名取路径末尾）—— 内容不经过工具参数。相对路径拒收；单文件上限 30 MB；`doc_upload` 一个路径失败不牵连其它（进 `Failures`）。远程调用方拿不到这条路，得到明确报错，改传 `content` / `contentBase64` |
| 落地 | `src/Guanfu.Mcp/ILocalFileAccess.cs`、`src/Guanfu.Web/LocalFileAccess.cs`（「本机直连」判定与单人形态免凭证共用一条：`HumanTokenAccessor.IsDirectLoopbackRequest`）<br>`src/Guanfu.Mcp/GuanfuMcpTools.cs`、`src/Guanfu.Mcp/DocumentMcpTools.cs` |
| 自动化证据 | 端到端 **A**（单人形态下不带钥匙：`localPaths` 传文档、相对路径被拒并说清要绝对路径、`localPath` 登记产物）<br>端到端 **H**（带凭证的本机 agent 按路径上报报告；换成凭证未授权的项目被项目范围拦下）<br>单测 `LocalFileTests` |

### I. 流程控制：状态机 + 评审门禁

| 项 | 内容 |
|---|---|
| 能力 | 非法状态迁移被拒，并带回**当前允许的迁移列表**让 agent 自我纠正；结项前当前轮 7 个维度必须全过 |
| 落地 | `src/Guanfu.Domain/TaskStatusMachine.cs`、`ReviewGate`（`TaskService.ChangeStatusAsync` 在 `Review → Done` 时校验） |
| 自动化证据 | 端到端 **A**（正常走到结项）、**B**（只评 6 个维度 / 有一个不通过，两种都拦下）<br>单测 `TaskStatusMachineTests`（15）、`ReviewGateTests`（15） |

没开过评审的老流程不受影响 —— 这条兼容性刻意保留。

### J. 部署安全：观复不碰代码

| 项 | 内容 |
|---|---|
| 能力 | 观复是**过程与记录中枢**，不是代码托管：它不数 agent 改了哪些文件、不校验当前分支、不管 worktree 工位。分支与目录是 agent 自己仓库里的事，观复只保留**并发上限**（节流阀） |
| 落地 | 已作废并删除：`BranchGuard`、`TaskFileChange`、工位登记与三个工位工具。<br>现存的边界是**会话绑定校验目录**（agent 绑定的目录必须落在人给项目配的仓库范围内，AGENTS.md 规矩 61）与 `PathBoundary`（路径比较统一走它）；仓库路径本身不再当权限边界 |
| 自动化证据 | 端到端 **A/B/C**（类型与编号仍守）、单测 `TaskTypeTests`（类型与编号前缀）<br>诚实说明：这一节原来写的是「分支守卫」，v0.25 已作废 —— 观复不再拦「当前在不在那个分支上」 |

### K. 密钥与文件边界

| 项 | 内容 |
|---|---|
| 能力 | 数据库密码加密存储；密钥文件 0600；并发首启不会互相覆盖密钥；路径比较带目录分隔符且解析符号链接后再判一遍 |
| 落地 | `src/Guanfu.Infrastructure/AesSecretProtector.cs`、`PathBoundary`（`Guanfu.Application.Services`） |
| 自动化证据 | 单测 `SecretProtectorTests`（3）、`FileBoundaryTests`（18） |

自己写 `StartsWith` 判路径就是在挖洞 —— `/tmp/wb-root-secrets` 不是 `/tmp/wb-root` 的子目录。

### L. 集成可靠性：契约稳定、工具不抛异常

| 项 | 内容 |
|---|---|
| 能力 | 所有 MCP 工具返回 `ok` + `error` 的统一形状；工具自己判出来的失败也给同样的形状；真抛异常时全局 `CallTool` 兜底过滤器转成 `{ok:false,error}`（`isError=true`） |
| 落地 | `src/Guanfu.Mcp/`（`WriteToolResult`、`DbQueryToolResult`、`ExportToolResult` 等）<br>`McpToolContractTests` 逐个工具检查返回类型不是裸 `object` / 裸字符串 / 裸 bool |
| 自动化证据 | 单测 `McpToolContractTests`（5）、`McpToolErrorTests`（7）、`McpToolTests`（9） |

### M. 客户端兼容：stdio 桥接（2026-11-29 已移除）

> **已移除（2026-11-29，单人形态）**：命令行（`src/Guanfu.Cli`）连同 stdio 桥接 `guanfu mcp` 整体删除。
> 替代：MCP 只走 HTTP（Streamable HTTP），支持 Claude Code / Codex / Cursor / ZCode 与通用 HTTP 客户端，
> `/connect` 页按客户端给配置；只支持 stdio 的客户端不在支持范围内。
> 原来靠命令行「把本地文件交进去」的那条路，由 MCP 的 `localPath` / `localPaths` 取代（见 H4）。

| 项 | 内容 |
|---|---|
| 能力 | ~~只支持 stdio 的 MCP 客户端通过 `guanfu mcp` 接进来；桥接的 stdout 只能是 JSON-RPC，日志一行都不许混进去~~ **已移除** —— 没有 stdio 桥接了，只支持 HTTP 客户端 |
| 落地 | ~~`src/Guanfu.Cli/McpBridge.cs`（协议逻辑抽成纯函数 `McpBridgeProtocol` 才好单测）<br>并发模型：stdin 读取循环不阻塞在 HTTP 上；通知单独信道；请求并发处理；stdout 单一消费者串行输出~~ **已随 `src/Guanfu.Cli` 删除** |
| 自动化证据 | ~~端到端 **E3**（喂 initialize 与 tools/list，回包 id 对得上、58 个工具、工具名全用下划线）<br>单测 `McpBridgeProtocolTests`（11）~~ 链路 E 与该单测一并删除。现有证据：端到端 **A** 的单人形态（不带钥匙列工具、带错钥匙被拒）、端到端 **H** 的带凭证接入；工具名全用下划线由单测 `McpToolContractTests` 守着 |

工具名一律用下划线（`guanfu_get_context`），不用点号 —— 部分 MCP 客户端不接受点号。

### N. 运维

| 项 | 内容 |
|---|---|
| 能力 | 加字段/表/索引不用改升级器（模型变了下次启动自动跟上）；换机在「工作区」页导出 / 导入，或 REST `POST /api/workspace/export` / `import`（都走正在运行的服务，要人工凭证；导出带库+文档+密钥+运行日志，导出目录可以直接当数据目录用。原 `guanfu workspace` 命令已于 2026-11-29 移除）；待审审批不会因为进程重启丢掉 |
| 落地 | `src/Guanfu.Infrastructure/SchemaUpgrader.cs`（完全从 EF 模型推导，不维护手写清单）<br>`WorkspaceArchiver` |
| 自动化证据 | 端到端 **H**（`POST /api/workspace/export` → 备份里带交付 ZIP → 导出目录直接当数据目录起服务 → 原分享链接仍能下载同一个 ZIP、库可写；原先引的 E2.3 属于已删除的链路 E）<br>单测 `SchemaUpgraderTests`（21）、`WorkspaceArchiverTests`（14）、`WorkspaceArchiveFilesTests`（8） |

### O. 架构可控：单一数据通路

| 项 | 内容 |
|---|---|
| 能力 | `Guanfu.Web` 独占 SQLite，是唯一写者；MCP 工具集跑在 Web 宿主进程里（`/mcp` 端点），没有第二个进程碰库 |
| 落地 | `src/Guanfu.Mcp/`（`/mcp` 端点挂在 Web 宿主里）。原先并列的 `src/Guanfu.Cli/GuanfuClient.cs`（只有 HTTP 的客户端）已于 2026-11-29 随命令行移除 |
| 自动化证据 | 端到端 **A/D/F/H** 跑的都是同一个服务，MCP 与 REST 读写的是同一个库 |

这条不是靠测试钉的，是靠**结构**：库只由 Web 宿主打开；客户端一侧只剩 HTTP（原来还有一个 CLI 工程，已移除）。

---

## 三、三个问题，三个查法

企业落地时被问得最多的三件事，各给一条可复现的路。

### 1. 任务进度怎么追

| 问题 | 查法 |
|---|---|
| 现在什么在动 | 首页总览 →「正在发生的」 |
| 有哪些写操作等我批 | 首页总览 →「要你处理的」→ `/approvals` |
| 一个任务经历过什么 | 任务详情 →「流水」页签（append-only，每条带结构化 Payload） |
| 干这个活的是哪个 agent | 任务详情 →「会话」 |
| 状态是怎么流转的 | `TaskStatusMachine` 拒绝非法迁移，并带回当前允许的迁移列表 |

**落地**：`src/Guanfu.Domain/TaskStatusMachine.cs`、`src/Guanfu.Domain/Entities.cs`（`StatusEvent`）、
`src/Guanfu.Application/Services/OverviewService.cs`（首页总览）
**自动化证据**：端到端 A（正常走到结项）；单测 `TaskStatusMachineTests`（15）、`EventLedgerContractTests`（2）

### 2. 开发产物怎么查

任务详情的「产出」页签记录已上传的报告、文档或脚本。开发端可用 `guanfu_add_artifact`
上报内容；与观复在同一台机器上时直接给本地路径 `localPath`（文档走 `doc_upload` 的 `localPaths`），不必把整篇内容塞进参数。项管可在迭代版本中勾选并生成交付包。端到端链路 H 验证上传、验收、打包和恢复后下载。

登记错了的产物、过期的文档可以**收起来（废弃）**：`guanfu_deprecate_artifact` / `doc_deprecate`，或界面上那一行的「废弃」。
不是删除 —— 正文、原件与版本历史都在，随时恢复；列表、搜索、上下文包、评审包、交付候选默认不再带它，
按 id 读照读得到（结果带着 `isDeprecated`）。**不做硬删除**（真删除牵连交付包、评审证据与账本）。
**落地**：`ArtifactService.SetDeprecatedAsync`、`DocumentService.SetDeprecatedAsync`（AGENTS.md 规矩 82）
**自动化证据**：端到端 **A**（登记 → 废弃 → 默认读法都不带 → 恢复；REST 正文可不带）；单测 `DeprecationTests`（13）

产物能**下载成文件**（2026-12-08）：产物详情里的「下载」把正文落成文件，文件名与交付包是同一份口径
（标题 + 扩展名，没有扩展名的按类型补：SQL 脚本 `.sql`、文档类 `.md`）。只登记了外部路径的产物，
原件不在观复里 —— 只在**单人形态**下按路径取（本机直连且没建过成员）：远程 agent 能把任意路径登记成产物，
照着路径读服务器上的文件就是一扇任意文件读取的门，所以建过成员之后这条路关上。
**落地**：`GET /tasks/{taskId}/artifacts/{artifactId}/download`、`ArtifactFileNames`（AGENTS.md 规矩 83）
**自动化证据**：端到端 **A**（正文下载逐字节一致、文件名、按路径取原件、原件不在了说清原因、收起来的照样能下）；
链路 **D**（别人的任务下不了；建过成员之后不按外部路径取）；单测 `ArtifactFileNamesTests`（16）

### 3. 数据库调用怎么查

| 问题 | 查法 |
|---|---|
| 谁对哪个库哪张表跑了什么 SQL | 「SQL 执行记录」页（`/db-calls`） |
| 这张表被哪些任务改过 | 按目标表筛 |
| 影响了几行 | 行上的「影响行数」 |
| 这次写是谁批的 | 行上的审批 id → `/approvals` |
| 接口 | `GET /api/db-calls`（按项目 / 连接 / 库 / 表 / 类型 / 时间筛，服务端真分页） |

**为什么单开一张表**：通用工具审计表是给所有工具用的，SQL 原文、目标 server/database、
目标表全埋在那行的 JSON 里 —— 查不动。这里把它们摊成独立的列。

**落地**：`src/Guanfu.Application/Services/DbCallService.cs`、
`src/Guanfu.Domain/Entities.cs`（`DbCallRecord`）
**自动化证据**：单测 `DbCallRecordTests`（6）；端到端 **D8/D9**（只读判定与审批闸门）

---

## 四、端到端七条链路是什么

`./tests/e2e/run.sh` 自起临时观复（临时数据目录），跑完即收：

| 链路 | 内容 |
|---|---|
| A/B/C | MCP 从任务认领到评审结项、单人形态免凭证与按本地路径收文件、结项门禁、任务编号 |
| D | 数据库写入审批、审计、团队身份及交付门禁 |
| ~~E~~ | ~~CLI 常用命令和 stdio 桥接~~ **2026-11-29 已移除**（`cli_smoke.py` 随命令行删除） |
| F | 项目会话（含无状态客户端只带参数 `sessionId`）、任务认领、用量、交接及审计归属 |
| G | 数据库连接中断后重启，审批标记为结果未知 |
| H | 团队协作、跨项目权限、本地路径上报、交付与备份恢复 |

---

## 五、还没做到的（诚实清单）

企业落地前要知道边界在哪。下面每一条都是**真实缺口**，不是「计划中」：

1. **身份体系只做到「自己签发的凭证」，没接 SSO / OIDC。**
   现在有三条线：一条是**共享的人工凭证**（数据目录里那个 token，= owner，全权），
   一条是**成员会话**（账号 + 密码登录，v0.23），
   一条是**按凭证签发的 agent 钥匙**（绑成员 + 可见范围，`/mcp` 认它）。
   裁决时账上同时记裁决人填的名字（`DecidedBy`）、这把钥匙的指纹（`DecidedByCredential`）
   与被代人 —— 凭证能证明「这把钥匙是谁的」，但名字那一栏仍然是人自己填的显示名。
   企业里要接 SSO / OIDC：签发那一步接公司的身份系统，裁决人换成真实登录态。
2. **没有多租户数据隔离。**
   项目之间靠 `ProjectId` 约束（审批绑项目、查询按项目过滤），但同一个库、同一个进程，
   没有行级隔离也没有租户级密钥隔离。要多租户得改存储层。
3. **单机 SQLite。**
   适合团队级 / 部门级部署，不适合多节点高并发。可用性与并发上限受单机限制。
   WAL 模式与 busy_timeout 有配（`SqlitePragmasTests`），但改不了「只有一个写进程」这件事。
4. **审计表的防篡改做到了「库外可查」，还不是「不可篡改」。**
   审计记录之间用哈希链串起来了（每条带 `prevHash` + `hash`，改动或删除都会让链断），
   「工具调用记录」页面上点「验哈希链」就能验出断在哪一条。链头还可以**归档到观复的数据目录之外**
   （配 `Guanfu:AuditArchivePath`，每 10 分钟自动归档一次，界面上也能手动归档），
   对账时能发现「记录被删过」「库被回滚过」「同一条被改过」。
   **但归档文件本身挡不住同样的人** —— 拿到库文件的人如果也能改归档文件，
   照样能把两边一起重算。归档位置必须放在观复够不着的地方
   （只读挂载、另一台机器、另一个权限域），这一步是部署方的责任。
   另外链只覆盖启用之后写入的记录。
5. **没有真实 SQL Server 的端到端。**
   只读判定发生在连库之前，所以 D8 不需要真库就能验；
   但 `db_execute` 真正连库执行的那一段（事务、超时、批量结果）只有单测覆盖，没有跑过真库。
6. **CI 只接了 GitHub Actions，别的平台还得自己接。**
   `verify.yml` 在 ubuntu 上每次推送与 PR 都跑 `./tests/verify.sh`
   （编译 → 单测 → 端到端）；`ci.yml` 在 macOS 和 Windows 上也是编译 → 单测 → 端到端。
   SDK 由根目录的 `global.json` 钉在 8.0 这一代。GitLab CI / Jenkins 要另写一份等价配置。
7. **审批等待是进程内轮询，重启时正在跑的那次写操作结果未知。**
   待审单在库里不会丢；但服务重启时正在执行的那次写操作**可能已经生效**
   （数据库可能提交了事务，执行方还没回写状态），系统判不出来。
   现在的做法：启动时把「上个进程崩在执行中间」的审批挑出来，
   标成**结果未知**（`OutcomeUnknown`），过期并写明「请人工确认后再重新申请」，
   审批页上带一个醒目的标记（端到端链路 G 验的就是这一段）。
   **但它只是标出来，没有「确认已生效 / 确认未生效」的裁决动作** ——
   要闭环还得给这类审批加一条人工确认路径。另外 agent 那边仍是进程内轮询，
   agent 与观复不在同一个进程里时，重启期间它拿不到通知。
8. **审计留的是「工具调用」，不是「数据访问」。**
   现在每次工具调用都留痕（谁调的、哪个项目、哪个任务、参数、花了多久），
   写操作与数据库访问另记 SQL 原文与结果摘要。
   但**观复自己的 REST 调用与界面操作不在审计表里** ——
   审计表记的是 agent 通过 MCP 干了什么，不是人点了什么。
   要看人的操作痕迹，目前只有任务的状态事件流水。
9. **`/mcp` 没有速率限制、没有租户级配额。**
   `/api` 有每分钟 300 次（按 IP）的限流，够挡「脚本无限打审批裁决接口」这种噪声；
   MCP 端点刻意不限（agent 高频调用是正常用法，只有「每任务工具调用上限」这个节流阀）。
   企业内网部署要自己给 `/mcp` 加反向代理限流。
10. **批处理脚本（`deploy\start.cmd` / `stop.cmd`）这一轮的改动没有在 Windows 上实跑。**
   2026-12-08 按外部实测的同类问题把两个脚本改稳了（切代码页提到最前、注释里去掉会被 cmd 当成重定向的字符），
   依据的是 cmd 的解析规则，不是实测：CI 的 Windows 那条走的是 Git Bash，不跑批处理；
   仓库里只有 `BatchScriptConventionTests` 守写法。要在中文 Windows 上双击确认一次才算数。

---

## 六、怎么自己验一遍

```bash
# 一键验收：编译 → 单测 → 端到端，给总账
./tests/verify.sh

# 只跑端到端（看明细）
./tests/e2e/run.sh

# 单看审批门禁那条链路
python3 tests/e2e/approval_e2e.py --url http://127.0.0.1:5199

# 单看 MCP 主链路（A/B/C，含单人形态与本地路径）
python3 tests/e2e/mcp_e2e.py --url http://127.0.0.1:5199
```

想看审批门禁在界面上怎么表现：起服务后开 `/approvals`，
会看到待审列表里每条都写着工具名、目标项目、SQL 原文，人点批准/撤销都有据可查。

CI 的 `verify.yml` 跑的就是上面第一条 `./tests/verify.sh`：
每次推送与每个 PR 都在 ubuntu 上来一遍，产出同样的总账；
`ci.yml` 另在 macOS 和 Windows 上各跑一遍编译 → 单测 → 端到端。
这几条命令在 Windows 的 Git Bash 里也能直接跑（脚本自己找 Python，`python3` 不可用时退回 `py`）。
