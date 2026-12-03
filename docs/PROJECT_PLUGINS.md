# 项目插件

在业务仓库或独立目录里编写项目专用工具。在观复的「项目 → 设置 → 插件」中填写清单路径，预览命令、参数和工具，再确认启用。仓库内的清单可以用相对于项目仓库路径的路径，独立插件可以用清单的绝对路径。每个项目单独启用或停用。

启用后，在任务的「属性 → 插件工具」选择工具并填写参数。agent 可以先调用 `guanfu_list_plugin_tools` 获取当前项目的工具，带 `projectId` 或使用已绑定项目的会话。用 `guanfu_run_plugin_tool` 运行时，给出 `taskId`、`pluginId`、`toolId` 和 `input`。观复以任务归属确定项目，并核对会话绑定。插件 MCP 工具接受本机直连。

插件进程以运行观复的系统用户身份执行。启用前请核对插件代码和依赖。清单内容、本地路径或项目仓库路径发生变化后，需要重新预览并启用。工作区备份保留插件配置，恢复到新的数据目录后需要在当地重新确认。升级前启用过的插件也需要重新确认一次。

## 编写插件

例如，把以下两个文件放在业务仓库的 `.guanfu/release-check/`。示例使用 Python 3，由运行观复的电脑提供。Windows 上可按本机安装情况把 `python3` 改成 `python`。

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
