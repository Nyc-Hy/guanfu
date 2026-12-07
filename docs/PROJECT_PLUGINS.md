# 项目插件

在业务仓库或独立目录里编写项目专用工具。在观复的「项目 → 设置 → 插件」中填写清单路径，预览命令、参数和工具，再确认启用。仓库内的清单可以用相对于项目仓库路径的路径，独立插件可以用清单的绝对路径。每个项目单独启用或停用。约定的放置位置见下面「放在哪（约定）」。

启用后，在任务的「属性 → 插件工具」选择工具并填写参数。agent 可以先调用 `guanfu_list_plugin_tools` 获取当前项目的工具，带 `projectId` 或使用已绑定项目的会话。用 `guanfu_run_plugin_tool` 运行时，给出 `taskId`、`pluginId`、`toolId` 和 `input`。观复以任务归属确定项目，并核对会话绑定。插件 MCP 工具接受本机直连。

插件进程以运行观复的系统用户身份执行。启用前请核对插件代码和依赖。清单内容、本地路径或项目仓库路径发生变化后，需要重新预览并启用。工作区备份保留插件配置，恢复到新的数据目录后需要在当地重新确认。

**升级观复不再强制重新确认**：签名机制上线之前启用的插件记录里存的是原始指纹，只要清单、路径和启动命令都没变，观复会按当前本机凭证自动续签，不必回页面重新预览一遍；变了才需要重新确认。备份恢复到另一个数据目录（本机凭证变了）也按「未经确认」处理，要在当地重新启用。

插件不可用时，agent 调 `guanfu_list_plugin_tools` 会在 `issues` 里看到每个失效插件和原因（清单或路径已变更、需要人重新确认启用等），不再只拿到一份空清单。

## 放在哪（约定）

项目插件的**约定位置**是项目仓库里的：

```
<项目仓库>/.guanfu/plugins/<插件标识>/manifest.json
```

`<插件标识>` 与清单里的 `id` 一致。例如标识是 `release-check`：

```
<项目仓库>/.guanfu/plugins/release-check/manifest.json
<项目仓库>/.guanfu/plugins/release-check/check.py
```

**这只是约定，不是自动扫描**：观复不会去这个目录里找插件，也不会替你填路径。
「项目 → 设置 → 插件」里填的仍然是**路径** ——
仓库内的相对路径（按项目仓库路径解析，要先保存项目仓库路径，且不能跳出仓库根目录），
或独立插件的绝对路径。放在约定目录之外照样能用；放约定目录里的好处是位置统一、
跟着仓库走、备份仓库时一起带走。

## 编写插件

例如，把以下两个文件放在业务仓库的 `.guanfu/plugins/release-check/`。示例使用 Python 3，由运行观复的电脑提供。Windows 上可按本机安装情况把 `python3` 改成 `python`。

`manifest.json`

```json
{
  "schemaVersion": 1,
  "id": "release-check",
  "name": "发布检查",
  "version": "1.0.0",
  "command": "python3",
  "arguments": ["check.py"],
  "tools": [
    {
      "id": "check",
      "name": "检查发布配置",
      "description": "检查目标环境的发布配置文件是否存在",
      "parameters": [
        {
          "name": "target",
          "label": "环境",
          "description": "例如 staging",
          "type": "string",
          "required": true
        }
      ]
    }
  ]
}
```

`check.py`

```python
import json
import re
import sys
from pathlib import Path

request = json.load(sys.stdin)
target = request["input"]["target"]
repo_path = request["project"]["repoPath"]
if not repo_path or not re.fullmatch(r"[a-z0-9_-]+", target):
    print(json.dumps({"ok": False, "error": "请先绑定仓库并传入有效的环境名称。"}))
else:
    config = Path(repo_path) / "release" / f"{target}.json"
    exists = config.is_file()
    summary = f"{target} 的发布配置" + ("已找到。" if exists else "缺失。")
    print(json.dumps({
        "ok": True,
        "summary": summary,
        "data": {"configExists": exists},
        "report": {"title": f"{target} 发布检查", "content": summary}
    }))
```

标识和参数名使用小写字母开头，后续可以有小写字母、数字、下划线和连字符。参数支持 `string`、`integer`、`number`、`boolean` 四种类型，`required` 默认为 `false`。`command` 可以用 PATH 上的程序名、程序的绝对路径或相对于清单目录的可执行文件路径。相对的可执行文件用 `./` 开头。工作目录是清单所在目录，`arguments` 是固定的命令行参数，每项传为一个参数。

## 调用协议

插件从标准输入读取一个 UTF-8 JSON 对象，随后会收到 EOF。观复传入的字段如下。

| 字段 | 内容 |
| --- | --- |
| `schemaVersion` | 协议版本，目前是 `1` |
| `tool` | 清单中的工具标识 |
| `project` | 项目 `id`、`name`、`repoPath` |
| `task` | 任务 `id`、`key`、`title` |
| `input` | 通过参数校验的值 |

插件进程应在 30 秒内以退出码 0 结束，并在标准输出写一个结果 JSON 对象。标准输出上限 1 MB，日志写到标准错误，标准错误上限 64 KB。
插件应在返回结果前完成需要保留的子进程工作。观复会在调用结束时清理运行边界里的子进程。执行期间若插件被停用、重新启用，或项目被归档，本次结果会记录失败流水。

| 字段 | 内容 |
| --- | --- |
| `ok` | 必填布尔值，表示工具调用是否成功 |
| `error` | 失败时给出的原因 |
| `summary` | 可选，显示在执行结果及任务流水中 |
| `data` | 可选，返回给调用方的 JSON 值 |
| `report` | 可选，`title` 和 `content` 会作为当前任务的文档产物登记 |
| `findings` | 可选，`round` 指定当前评审轮次，`items` 使用 `guanfu_import_review_findings` 的发现项格式 |

报告和发现项可以同时返回。观复用现有评审规则校验发现项，并把报告、发现项和执行记录一起提交。执行结果会在任务「流水」显示插件及版本。来自 MCP 的调用也可以在审计中查询。

## Windows 上的 Python 插件：三条流都要 UTF-8

观复写给插件的标准输入是 **UTF-8 字节**，读回来的标准输出 / 标准错误也按 **UTF-8** 解。
Windows 上的 Python 默认按**控制台代码页**（中文 Windows 是 GBK）读写三条流，于是：

- 读 stdin 时中文变乱码，`request["input"]["target"]` 取到的是一串问号或乱码；
- 往 stdout 写结果时编码对不上，观复解析 JSON 直接失败（报「插件输出不是有效的结果 JSON」）；
- 插件自己起的**中转进程 / 子进程**也会踩同一个坑。

观复已经给插件进程设了 `PYTHONIOENCODING=utf-8` 和 `PYTHONUTF8=1`，
**直接跑 Python 的插件不用再操心**。下面两种情况要自己处理：

1. 插件**自己再起子进程 / 中转进程**（`subprocess`、管道转发）—— 这两个变量是 Python 认的，子进程默认会继承；
   但子进程不是 Python，或者启动时显式传了一份新的 `env`（原来继承的被整个换掉），就得在子进程里自己把三条流钉成 UTF-8；
2. 插件想**不依赖环境变量**（比如同一份脚本也在别处跑）—— 在脚本开头显式钉住三条流。

```python
import json
import sys

# 三条流都钉成 UTF-8（Python 3.7+）
for stream in (sys.stdin, sys.stdout, sys.stderr):
    stream.reconfigure(encoding="utf-8")

request = json.load(sys.stdin)
print(json.dumps({"ok": True, "summary": "检查通过"}, ensure_ascii=False))
```

起子进程时也要给编码，别用默认：

```python
import subprocess

subprocess.run(["python3", "helper.py"], check=True,
               stdin=open("in.json", "rb"), stdout=open("out.json", "wb"))
# 或者：text=True 时必须同时给 encoding="utf-8"
```

日志请写到**标准错误**（上限 64 KB），标准输出只放结果 JSON（上限 1 MB）——
标准输出里混进日志的话，观复解析结果会失败。

## 接入清单（一次看全）

接入方最容易撞的几件事，都在这儿：

| 事 | 口径 |
|---|---|
| 清单字段名 | 小写开头：`schemaVersion` / `id` / `name` / `version` / `command` / `arguments` / `tools`。大小写不敏感（`SchemaVersion` 也读得进来），但**拼错**等于没填 —— 校验报错会点名到缺的那个字段 |
| 插件 `id`、工具 `id`、参数 `name` | **全小写**：以小写字母开头，只能含小写字母、数字、下划线和连字符，长度 1–64（`[a-z][a-z0-9_-]{0,63}`）。**不支持驼峰** —— `cepMeta` 会被拒，报错里会给出改成 `cep-meta` 的建议 |
| 参数 `type` | 只能是 `string` / `integer` / `number` / `boolean` |
| 数量上限 | 工具 1–20 个，每个工具最多 20 个参数，`arguments` 最多 32 项 |
| 校验报错 | 逐条列出「哪个字段、收到什么、规则是什么」，一次说完所有问题（不再是一句笼统的「需要有效的标识、名称……」） |
| 清单大小 | 64 KB 以内的 JSON |
| 放在哪 | 约定 `<项目仓库>/.guanfu/plugins/<插件标识>/manifest.json`，但**不会自动扫描**，仍要在「项目 → 设置 → 插件」里填路径、预览、确认启用 |
| 三条流的编码 | UTF-8（见上一节） |
| 启动观复的端口 | `--urls http://127.0.0.1:5180` 直接传给可执行文件 / dll 有效；用 `dotnet run` 起要写成 `dotnet run -- --urls …`；也可以用环境变量 `ASPNETCORE_URLS`。都不给时默认 `http://127.0.0.1:5177` |
| 启动目录 | **不需要** `cd` 到可执行文件目录 —— 观复按可执行文件所在目录找 `wwwroot`；显式给了 `--contentRoot` 或环境变量 `ASPNETCORE_CONTENTROOT` 时按你给的来 |
| 停不干净 | `deploy/stop.sh`（Windows `deploy\stop.cmd`）按监听端口找到进程，确认是观复之后连整棵进程树一起收 |
