# 观复 Guanfu

[![验收](https://github.com/Nyc-Hy/guanfu/actions/workflows/verify.yml/badge.svg?branch=main)](https://github.com/Nyc-Hy/guanfu/actions/workflows/verify.yml)

**给开发 agent 用的本地项目管理工具。** 你在 Web 上建项目、建任务、看进度；agent 通过 MCP 领任务、取需求、回写计划、产出和评审。对话散落在各个会话里没关系 —— 做到哪一步、产出了什么，都记在观复里，不用回头翻对话去问。

| 入口 | 用法 |
| --- | --- |
| **Web** | 看任务进展与产出、评审和打包交付，也可以确认项目记忆、查看来源与版本。装在自己电脑上，本机打开不用登录。 |
| **MCP** | Claude Code、Codex、Cursor、ZCode 等开发 agent 通过 Streamable HTTP 读写任务、计划、产出和评审记录，也能检索和引用项目记忆。本机的 agent 直连，不用发凭证。 |

观复用 ASP.NET Core、Blazor 和 SQLite，只监听 `127.0.0.1:5177`。它自己不调模型、不碰代码：代码读写、Git、测试执行和评审判断都在你的 agent 里完成，观复保留结果、证据和操作记录。

## 快速开始

**下载发布包**：解开，跑包里的启动脚本 —— macOS / Linux 是 `./deploy/start.sh`，Windows 双击 `deploy\start.cmd`。脚本自己认包形态，两种包同一条命令。启动后自动打开界面，第一次落到上手清单；关掉那个窗口就停。不想自动开界面时加 `--no-open`，换监听地址加 `--urls http://127.0.0.1:5180`。

发布包有两种形态（包根目录的 `VERSION` 写着是哪种）：

| 变体 | 体积 | 运行前提 |
|---|---|---|
| 自包含（默认） | 大（50M 量级） | **不需要装 .NET** |
| lite（framework-dependent） | 小（15M 量级） | 本机要装 **.NET 8 运行时**（装「ASP.NET Core Runtime」就够：https://dotnet.microsoft.com/download/dotnet/8.0） |

从源码运行需要 **.NET 8 SDK** 和 Git：

```bash
git clone https://github.com/Nyc-Hy/guanfu.git
cd guanfu
dotnet run --project src/Guanfu.Web --no-launch-profile -- --urls http://127.0.0.1:5177
```

上手清单四步：建一个项目 → 建一个迭代版本 → 建第一个活 → 把观复接进你的 agent。 [打开本机上手清单](http://127.0.0.1:5177/start)

自己打发布包用 `./scripts/publish.sh`（按当前平台；也可以指定 `linux-x64`、`linux-arm64`、`osx-arm64`、`osx-x64`、`win-x64`），产物是 `dist/guanfu-<平台>-YYYYMMDD.tar.gz`。要小体积的 lite 包（framework-dependent，运行时要本机有 .NET 8 运行时）加变体参数：`./scripts/publish.sh linux-x64 lite`，产物是 `dist/guanfu-<平台>-lite-YYYYMMDD.tar.gz`。内网部署（nginx、systemd）见 [部署手册](docs/DEPLOYMENT.md)。

## 接入开发 agent

打开「接入 agent」页，选你的客户端（Claude Code / Codex / Cursor / ZCode / 其它支持 HTTP 的客户端），复制配置贴进去，重开一次客户端会话。本机单人用时 agent 直连 `http://127.0.0.1:5177/mcp`，不用凭证；建过成员或发过凭证的观复，配置里会留出凭证位。

只支持 stdio 的客户端不在支持范围内 —— 主流 agent 客户端都能直连 HTTP。

### 从领任务到提交评审

1. 用 `guanfu_get_task_by_key` 找任务，用 `guanfu_claim_task` 领取，再用 `guanfu_get_context` 读取需求、依赖和验收标准。
2. 用 `guanfu_set_plan` 回写计划。在本机开发和跑测试，用 `guanfu_report_test_result` 记录结果。
3. 报告和脚本用 `guanfu_add_artifact` 登记：观复与 agent 在同一台机器上时，直接给文件的本地路径（`localPath`），不必把整篇内容塞进参数；文档同理走 `doc_upload` 的 `localPaths`。
4. 用 `guanfu_get_review_pack` 取评审上下文，用 `guanfu_submit_review` 和 `guanfu_record_review_evidence` 提交结论及证据。
5. 用 `guanfu_export_review` 导出 HTML、Markdown 或 JSON。正式结项和版本验收会检查相应门禁。

打包、导出、审批这类操作要你点头：界面会请你粘贴人工凭证，它在服务端的启动横幅里。

## 项目记忆与换机

例如，Codex 记下了「发布前为什么要先停定时任务」。你确认后，接手的 Claude Code 可以从任务上下文找到这条决定，读到当时的原文和出处。

1. **收录经验。** 在项目的「设置 → 记忆来源」选择 Claude Code 或 Codex，填入本机记忆目录。观复只读该来源。预览并勾选属于本项目的片段，然后到「记忆 → 待确认」核对并确认。agent 也可以直接用 `guanfu_propose_memory` 提议新经验或修订。
2. **开工与交接。** `guanfu_get_context` 随任务返回记忆索引，agent 按需用 `guanfu_get_memory` 读取正文。用 `guanfu_reference_memory` 留下任务采用的版本和理由，接手的人就能还原当时的依据。
3. **查看与纠正。** 打开「记忆」中的条目，可以看到来源摘录、版本历史、哪些 MCP 调用读过它，以及哪些任务主动引用过它。原生笔记更新后，点「立即同步」或开启定时检查，再比较修订候选。确认前，当前结论继续生效。

| 换机场景 | 操作 |
| --- | --- |
| 整个工作区搬到新电脑 | 在旧机「工作区」导出备份，在新机恢复到独立的数据目录。如果仓库目录变了，在项目设置里更新路径。 |
| 把一个项目的经验带到已有数据的电脑 | 在旧机「项目 → 设置 → 迁移项目记忆」导出记忆包。在新机打开目标项目的同一面板，选包预览。两边都改过的条目可以并排比较，再决定采用哪一版。误导入可以按批次撤销。 |

新机上的 agent 连到观复 MCP 后就能读取已迁入的记忆。要继续从本机笔记同步，再到「记忆来源」确认新机上的目录。[项目记忆设计与迁移说明](docs/PROJECT_MEMORY_SPEC.md) · [工作区备份与恢复](docs/DEPLOYMENT.md#五备份)

## 从任务到发版

- **计划与进度**。按项目、版本和需求组织任务，查看依赖、可开工项、认领租约和交接记录。状态流转由服务端校验。
- **评审与验收**。按维度认领评审，记录 PRD 对照、按需求拆分的 diff、性能与兼容性、测试和复验结果。每轮评审可导出 HTML。已验收版本锁定任务范围。
- **权限与审批**。数据库操作按表级规则处理，写入可要求人工批准。批准与项目和具体操作绑定，工具调用留审计。
- **文档与产物**。上传需求、用例、报告和 SQL，管理产物修订版本。交付包可重复下载，也可以签发有期限的分享链接。

进入「迭代版本 → 打包交付」，勾选「生成发版工具包」。ZIP 中的 `index.html` 汇总版本任务、需求完成度、评审和测试，打开后可以离线查看各任务的详细报告。选中的 SQL 按确认的上线、核验和回滚顺序归档。`manifest.json` 记录评审轮次、产物版本和文件校验值。操作步骤见 [发版工具包](docs/USAGE.md#发版工具包)。

## 部署与开发

运行数据保存在 `GUANFU_HOME`，默认使用 `~/.guanfu`。数据库、文档、历史交付包和加密密钥随工作区备份保存。部署和迁移步骤见 [部署手册](docs/DEPLOYMENT.md)。

应用层负责业务规则，Web 宿主管理 SQLite，MCP 复用服务端用例。 [源码](src/) · [测试](tests/) · [部署模板](deploy/)

```bash
dotnet build Guanfu.sln
dotnet test Guanfu.sln
./tests/verify.sh
```

一键验收需要 Bash、Python 3、Git 和 .NET 8 SDK。它会启动临时服务，验证 MCP 流程、审批门禁、会话绑定、重启对账，以及团队隔离与备份恢复。产品设计与技术取舍见 [设计文档](docs/REFACTOR.md)。

欢迎通过 [Issues](https://github.com/Nyc-Hy/guanfu/issues) 报告问题，附上运行环境和复现步骤。

## 许可证

[MIT](LICENSE)。观复之名取自《老子》「万物并作，吾以观复」。
