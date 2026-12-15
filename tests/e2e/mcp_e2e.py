#!/usr/bin/env python3
"""观复 MCP 端到端验证。

模拟 agent 走完这句话对应的完整链路：
    「你看下 观复中的当前项目 12月版本的 req001，做一下开发」

两条链路：
  A  正向：按编号找任务 → claim → 取上下文 → 回写计划 → 推进到 Review →
           开评审轮 → 取评审包 → 逐维度回写 7 条 → 结项
  B  拦截：只评 6 个维度就结项 / 有一个维度不通过就结项 —— 两种都必须被拒

不依赖任何外部状态：项目、里程碑、任务全部现建现用，跑完即弃。

用法:
    python3 tests/e2e/mcp_e2e.py --url http://127.0.0.1:5191
"""
from __future__ import annotations

import argparse
import html
import io
import json
import os
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
import zipfile

DIMENSIONS = [
    "code_quality",
    "comments",
    "security",
    "scope_impact",
    "missing_requirement",
    "over_implementation",
    "over_operation",
]

FAILURES: list[str] = []


class Mcp:
    """极简 MCP over Streamable HTTP 客户端。"""

    def __init__(self, base_url: str, headers: dict | None = None, with_human_token: bool = True):
        self.base = base_url.rstrip("/") + "/mcp"
        # False = 一把钥匙都不带的 agent（单人形态下就该能直接调工具）
        self.with_human_token = with_human_token
        self._id = 0
        # 额外请求头。链路 F 用它模拟「桥接把 agent 的工作目录告诉观复」。
        self.headers = headers or {}
        # MCP 协议会话 id：initialize 时服务端会发，之后每次请求都要带上，
        # 否则服务端按「新建会话」处理并拒掉（400）。
        self._session_id: str = ""

    def _rpc(self, method: str, params=None, notify: bool = False):
        payload = {"jsonrpc": "2.0", "method": method}
        if params is not None:
            payload["params"] = params
        if not notify:
            self._id += 1
            payload["id"] = self._id

        headers = {
            "Content-Type": "application/json",
            "Accept": "application/json, text/event-stream",
        }
        headers.update(self.headers)

        # /mcp 的门禁：团队部署时要凭证（那把钥匙决定「谁在操作、能看到什么」）。
        # 单人形态下本机 agent 不带钥匙也放得进去 —— 这里照旧带上人工凭证，
        # 让链路走的是「带钥匙」那条路；不带的那个场景在 main 开头单独验。
        token = os.environ.get("WB_HUMAN_TOKEN", "") if self.with_human_token else ""
        if token:
            headers.setdefault("X-Guanfu-Token", token)

        if self._session_id:
            headers["Mcp-Session-Id"] = self._session_id

        request = urllib.request.Request(
            self.base,
            data=json.dumps(payload).encode(),
            headers=headers,
            method="POST",
        )
        with urllib.request.urlopen(request, timeout=60) as response:
            raw = response.read().decode()
            issued = response.headers.get("Mcp-Session-Id")
            if issued:
                self._session_id = issued

        if notify:
            return None
        for line in raw.splitlines():
            if line.startswith("data:"):
                return json.loads(line[5:].strip())
        return json.loads(raw)

    def initialize(self):
        self._rpc(
            "initialize",
            {
                "protocolVersion": "2025-06-18",
                "capabilities": {},
                "clientInfo": {"name": "guanfu-e2e", "version": "1"},
            },
        )
        self._rpc("notifications/initialized", {}, notify=True)

    def call(self, tool: str, args: dict):
        """返回工具结果。工具不抛异常，失败也有结构化的 ok/error。"""
        response = self.call_rpc(tool, args)
        if "error" in response:
            return {"ok": False, "error": f"RPC error: {response['error']}"}

        result = response.get("result", {})
        text = (result.get("content") or [{}])[0].get("text", "")
        try:
            payload = json.loads(text)
        except json.JSONDecodeError:
            return {"ok": False, "error": text or "工具没有返回 JSON"}
        if result.get("isError") and not (isinstance(payload, dict) and payload.get("ok") is False):
            return {"ok": False, "error": text}
        return payload

    def call_rpc(self, tool: str, args: dict):
        params = {"name": tool, "arguments": args}
        if version := self.headers.get("MCP-Protocol-Version"):
            params["_meta"] = {
                "io.modelcontextprotocol/protocolVersion": version,
                "io.modelcontextprotocol/clientCapabilities": {},
            }
        return self._rpc("tools/call", params)

    def list_tools(self) -> list:
        """列工具清单。新协议（无会话）的请求同样要把协议版本放进 _meta。"""
        params = {}
        if version := self.headers.get("MCP-Protocol-Version"):
            params["_meta"] = {
                "io.modelcontextprotocol/protocolVersion": version,
                "io.modelcontextprotocol/clientCapabilities": {},
            }
        return self._rpc("tools/list", params)["result"]["tools"]


def expect(condition: bool, label: str):
    print(f"  {'✓' if condition else '✗'} {label}")
    if not condition:
        FAILURES.append(label)


def section(title: str):
    print(f"\n{'=' * 60}\n{title}\n{'=' * 60}")


def make_temp_repo(branch: str) -> str | None:
    """建一个临时 git 仓库并切到指定分支。git 不可用就返回 None（跳过该场景）。"""
    repo = tempfile.mkdtemp(prefix="wb-e2e-repo-")

    def git(*args: str) -> None:
        subprocess.run(
            ["git", *args],
            cwd=repo,
            check=True,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        )

    try:
        git("init")
        git("checkout", "-b", branch)
        with open(os.path.join(repo, "README.md"), "w", encoding="utf-8") as handle:
            handle.write("# e2e\n")
        git("add", ".")
        git("-c", "user.email=e2e@example.com", "-c", "user.name=e2e", "-c", "commit.gpgsign=false", "commit", "-m", "init")
        return repo
    except Exception:
        shutil.rmtree(repo, ignore_errors=True)
        return None


def rest_json(rest: str, method: str, path: str, body: dict | None = None):
    """e2e 里「替人做的动作」走 REST：建带仓库路径的项目（MCP 的 guanfu_create_project
    刻意不接 repoPath）、改配置、验收、裁决 —— 这些要么要人工凭证，要么 MCP 刻意不暴露。"""
    data = json.dumps(body).encode() if body is not None else None
    headers = {"Content-Type": "application/json"}

    # 敏感端点（改项目配置等）要人工凭证 —— 这里扮演的是「人工操作员」，
    # 所以带上观复启动时生成的 token。agent 那条路（MCP）本来就没有这个权限。
    token = os.environ.get("WB_HUMAN_TOKEN", "")
    if token:
        headers["X-Guanfu-Human-Token"] = token

    request = urllib.request.Request(
        rest.rstrip("/") + path,
        data=data,
        headers=headers,
        method=method,
    )
    with urllib.request.urlopen(request, timeout=30) as response:
        return json.loads(response.read().decode())


def new_project(rest: str, suffix: str) -> tuple[str, str]:
    project = rest_json(rest, "POST", "/api/projects", {"name": f"e2e 项目 {suffix}"})
    milestone = rest_json(
        rest, "POST", f"/api/projects/{project['id']}/milestones", {"name": "12月版本"}
    )
    return project["id"], milestone["id"]


def check_local_branch_guard(rest: str, mcp: Mcp):
    expected = "feature/登录"
    other = "guard-other"
    repo = make_temp_repo(expected)
    if repo is None:
        raise RuntimeError("无法创建分支守卫验收用的本地 Git 仓库")
    try:
        project = rest_json(rest, "POST", "/api/projects", {"name": "分支守卫", "repoPath": repo})
        task = mcp.call("guanfu_create_task", {"projectId": project["id"], "title": "切分支验收", "branch": expected})
        task_id = task["id"]
        expect(task.get("branch") == expected, "MCP 建任务可绑定中文分支")

        def move(status):
            return mcp.call("guanfu_update_status", {"taskId": task_id, "status": status})

        def checkout(*args):
            subprocess.run(["git", "checkout", "--quiet", *args], cwd=repo, check=True)

        checkout("-b", other)
        for status in ("DocsReady", "Planned"):
            expect(move(status).get("ok"), f"分支不符仍能准备任务到 {status}")
        for target, previous in (("InDev", "Planned"), ("Testing", "InDev"), ("Review", "Testing")):
            checkout(other)
            blocked = move(target)
            message = blocked.get("error") or ""
            actual = rest_json(rest, "GET", f"/api/tasks/{task_id}")
            expect(not blocked.get("ok") and expected in message and other in message
                   and actual["status"] == previous, f"{target} 拒绝错分支并提示两支名称，保留原状态")
            checkout(expected)
            expect(move(target).get("ok"), f"切回绑定分支后立即放行 {target}")

        checkout("--detach")
        blocked = move("InDev")
        expect(not blocked.get("ok") and "游离 HEAD" in (blocked.get("error") or ""), "游离 HEAD 时打回开发也受守卫")
        cleared = rest_json(rest, "PATCH", f"/api/tasks/{task_id}", {"branch": ""})
        expect(not cleared.get("branch") and move("InDev").get("ok"), "REST 解除绑定后正常流转")
        updated = mcp.call("guanfu_update_task", {"taskId": task_id, "branch": other})
        checkout(other)
        expect(updated.get("branch") == other and move("Testing").get("ok"), "MCP 可重新绑定本地分支")
    finally:
        shutil.rmtree(repo, ignore_errors=True)


def rest_call(rest: str, method: str, path: str, body: dict | None = None, with_token: bool = True):
    """REST 调用，非 2xx 也照常返回（状态码 + 正文）—— 验证门禁（401）与业务拒绝（400）时用。
    rest_json 遇到非 2xx 会直接抛，适合「这个动作应当成功」的步骤。"""
    data = json.dumps(body).encode() if body is not None else None
    headers = {"Content-Type": "application/json"}
    token = os.environ.get("WB_HUMAN_TOKEN", "") if with_token else ""
    if token:
        headers["X-Guanfu-Human-Token"] = token
    request = urllib.request.Request(
        rest.rstrip("/") + path, data=data, headers=headers, method=method)
    try:
        with urllib.request.urlopen(request, timeout=30) as response:
            return response.status, json.loads(response.read().decode())
    except urllib.error.HTTPError as error:
        raw = error.read().decode()
        try:
            return error.code, json.loads(raw)
        except json.JSONDecodeError:
            return error.code, {"error": raw}


def check_project_memory(rest: str, mcp: Mcp, suffix: str):
    """项目记忆：agent 只能提议，算不算数由人签；改一次多一版，旧版读得回。
    用自己的项目 —— 里面的活与记忆不搅和别的链路的编号。"""
    project = rest_json(rest, "POST", "/api/projects", {"name": f"e2e 记忆项目 {suffix}"})
    project_id = project["id"]
    task = mcp.call("guanfu_create_task", {"projectId": project_id, "title": "e2e 得出经验的活"})
    task_id = task["id"]

    print("\n-- agent 只能提议 --")
    body_one = "合并前先跑一遍验收脚本，红了就别合。"
    proposal = {
        "projectId": project_id, "taskId": task_id, "title": "合并前先验收",
        "body": body_one, "type": "做法", "scope": "主分支",
        "evidence": "上次红灯合进去，回滚了一次", "agentId": "e2e-agent",
    }
    proposed = mcp.call("guanfu_propose_memory", proposal)
    memory = proposed.get("memory") or {}
    memory_id = memory.get("id")
    first_version = memory.get("versionId")
    expect(proposed.get("ok") and memory.get("status") == "Pending" and memory.get("version") == 1,
           "agent 提议：落成待确认")
    expect(memory.get("relatedTaskKey") == task.get("key"),
           "提议关联得出这条经验的活")

    again = mcp.call("guanfu_propose_memory", dict(proposal, agentId="e2e-agent-b"))
    expect(again.get("ok") and again.get("duplicate") and (again.get("memory") or {}).get("id") == memory_id,
           "相同内容重试：返回原来那条，不重复建")

    default_list = mcp.call("guanfu_list_memories", {"projectId": project_id})
    expect(default_list.get("ok") and default_list.get("total") == 0 and default_list.get("items") == [],
           "默认读法看不到待确认的")
    for status in ("pending", "待确认", "all"):
        listed = mcp.call("guanfu_list_memories", {"projectId": project_id, "status": status})
        expect(listed.get("ok") and listed.get("total") == 1 and listed["items"][0]["id"] == memory_id,
               f"显式要「{status}」才列得出待确认的那条")

    tool_names = {tool["name"] for tool in mcp.list_tools()}
    expect({"guanfu_list_memories", "guanfu_get_memory", "guanfu_propose_memory"} <= tool_names
           and not any("memory" in name and any(
               word in name for word in ("confirm", "revise", "retire", "restore", "supersede", "pin", "decide", "delete"))
               for name in tool_names),
           "MCP 里关于记忆只有读与提议，没有改状态的工具")

    print("\n-- 人的签字 --")
    status, _ = rest_call(rest, "POST", f"/api/memories/{memory_id}/confirm",
                          {"expectedVersionId": first_version}, with_token=False)
    expect(status == 401, "确认记忆是人的签字：不带人工凭证应被拒（401）")
    status, confirmed = rest_call(rest, "POST", f"/api/memories/{memory_id}/confirm",
                                  {"expectedVersionId": first_version})
    expect(status == 200 and confirmed.get("status") == "Active" and confirmed.get("version") == 2,
           "人确认之后才进使用中：确认本身是第 2 版")
    expect(confirmed.get("originAuthor") == "e2e-agent" and confirmed.get("confirmedBy") == "human",
           "来源始终记着是谁提议的，另记谁确认的")
    status, payload = rest_call(rest, "POST", f"/api/memories/{memory_id}/confirm",
                                {"expectedVersionId": first_version, "body": "拿旧版本号来改"})
    expect(status == 400 and "改过" in str(payload.get("error")),
           "看着旧版本提交的改动被拒：说明记忆在查看之后被改过")

    active = mcp.call("guanfu_list_memories", {"projectId": project_id})
    expect(active.get("total") == 1 and "body" not in active["items"][0],
           "确认后默认读法列得出；清单不带正文")
    current = mcp.call("guanfu_get_memory", {"memoryId": memory_id})
    expect(current.get("ok") and current["page"]["isCurrent"] and current["page"]["version"] == 2
           and current["page"]["text"] == body_one and current["page"].get("nextCursor") is None,
           "读正文：默认是当前版本")
    old = mcp.call("guanfu_get_memory", {"memoryId": memory_id, "versionId": first_version})
    expect(old.get("ok") and not old["page"]["isCurrent"] and old["page"]["version"] == 1
           and old["page"]["currentStatus"] == "使用中" and old["page"]["text"] == body_one,
           "指定历史版本读得回那一版，并说明它现在算不算数")

    print("\n-- 上下文包 / 交接包 / 工作包带索引 --")
    mcp.call("guanfu_claim_task", {"taskId": task_id, "agentId": "e2e-agent", "leaseMinutes": 60})
    context = mcp.call("guanfu_get_context", {"taskId": task_id})
    # 上下文包直接就是 DTO（没有 ok / error 外壳）；交接包与工作包各包了一层
    index = (context.get("memory") or {}).get("items") or []
    expect((context.get("task") or {}).get("id") == task_id and any(
        item.get("id") == memory_id and item.get("versionId") == current["page"]["versionId"] for item in index),
        "上下文包带记忆索引，指向当前版本")
    handoff = mcp.call("guanfu_get_handoff_pack", {"taskId": task_id})
    expect(handoff.get("ok") and any(
        item.get("id") == memory_id for item in ((handoff.get("pack") or {}).get("memory") or {}).get("items") or []),
        "交接包也带同一份索引")
    my_work = mcp.call("guanfu_get_my_work", {"projectId": project_id, "agentId": "e2e-agent"})
    expect(my_work.get("ok") and any(
        item.get("id") == memory_id
        for item in ((my_work.get("work") or {}).get("memories") or {}).get("items") or []),
        "工作包带记忆索引")

    print("\n-- 修订建议是候选，人的修改不被它盖掉 --")
    suggestion = {"memoryId": memory_id, "body": "合并前先跑一遍验收脚本和端到端，红了就别合。",
                  "agentId": "e2e-agent"}
    candidate = mcp.call("guanfu_propose_memory", suggestion)
    candidate_id = (candidate.get("candidate") or {}).get("id")
    expect(candidate.get("ok") and candidate["candidate"].get("status") == "Pending"
           and not candidate["candidate"].get("stale") and candidate.get("memory") is None,
           "agent 的修订落成候选")
    untouched = mcp.call("guanfu_get_memory", {"memoryId": memory_id})
    expect(untouched["page"]["version"] == 2 and untouched["page"]["text"] == body_one,
           "裁决之前条目照旧是原来的版本")

    status, revised = rest_call(rest, "POST", f"/api/memories/{memory_id}/revise",
                                {"body": "合并前先跑单测；端到端红了也别合。", "note": "口径改了"})
    expect(status == 200 and revised.get("version") == 3, "人修订：多一版")
    detail = rest_json(rest, "GET", f"/api/memories/{memory_id}")
    waiting = detail.get("pendingCandidates") or []
    expect(len(waiting) == 1 and waiting[0].get("stale") is True,
           "人改过之后，之前的建议标成「跟旧版比的」")
    status, payload = rest_call(rest, "POST", f"/api/memories/candidates/{candidate_id}/decide", {"accept": True})
    expect(status == 400 and "又改过" in str(payload.get("error")),
           "人的修改不被候选盖掉：过期的建议采纳不了")
    status, payload = rest_call(rest, "POST", f"/api/memories/candidates/{candidate_id}/decide", {"accept": False})
    expect(status == 200 and payload.get("status") == "Ignored", "过期的建议可以忽略")
    repeated = mcp.call("guanfu_propose_memory", suggestion)
    expect(repeated.get("ok") and (repeated.get("candidate") or {}).get("id") == candidate_id,
           "同一条建议重提不重复建")

    second = mcp.call("guanfu_propose_memory", {
        "memoryId": memory_id, "body": "合并前先跑单测和端到端；红了就别合。", "agentId": "e2e-agent"})
    status, payload = rest_call(rest, "POST", f"/api/memories/candidates/{second['candidate']['id']}/decide",
                                {"accept": True})
    expect(status == 200 and payload.get("status") == "Confirmed", "人采纳修订建议")
    accepted = mcp.call("guanfu_get_memory", {"memoryId": memory_id})
    expect(accepted["page"]["version"] == 4 and accepted["page"]["text"] == "合并前先跑单测和端到端；红了就别合。",
           "采纳之后条目才是建议的内容")

    print("\n-- 正文分段读 --")
    long_body = "😀" * 3 + "甲" * 3000
    rest_json(rest, "POST", f"/api/memories/{memory_id}/revise", {"body": long_body})
    args = {"memoryId": memory_id, "maxChars": 1000}
    pieces, pages = [], 0
    while pages < 10:
        result = mcp.call("guanfu_get_memory", args)
        if not result.get("ok"):
            break
        pages += 1
        pieces.append(result["page"]["text"])
        if not result["page"].get("nextCursor"):
            break
        args = {"cursor": result["page"]["nextCursor"], "maxChars": 1000}
    expect(pages == 4 and "".join(pieces) == long_body and all(len(piece) <= 1000 for piece in pieces),
           "长正文分段返回：只带游标续读，拼起来与原文一致、不切坏字符")

    print("\n-- 取代 / 收起 / 置顶 --")
    replacement = mcp.call("guanfu_propose_memory", {
        "projectId": project_id, "title": "验收脚本并进 CI 再合并", "body": "合并只看 CI 的结果。", "agentId": "e2e-agent"})
    replacement_id = replacement["memory"]["id"]
    rest_json(rest, "POST", f"/api/memories/{replacement_id}/confirm")
    status, payload = rest_call(rest, "POST", f"/api/memories/{memory_id}/supersede", {"byEntryId": replacement_id})
    expect(status == 200 and payload.get("status") == "Superseded"
           and payload.get("supersededByTitle") == "验收脚本并进 CI 再合并",
           "结论过时了：用另一条取代")
    active = mcp.call("guanfu_list_memories", {"projectId": project_id})
    expect([item["id"] for item in active["items"]] == [replacement_id], "默认读法只列还在用的")
    superseded = mcp.call("guanfu_list_memories", {"projectId": project_id, "status": "superseded"})
    expect(superseded.get("total") == 1 and superseded["items"][0]["id"] == memory_id,
           "被取代的显式要才列")

    rest_json(rest, "POST", f"/api/memories/{replacement_id}/retire", {"note": "口径又变了"})
    hidden = mcp.call("guanfu_list_memories", {"projectId": project_id})
    still = mcp.call("guanfu_get_memory", {"memoryId": replacement_id})
    expect(hidden.get("total") == 0 and still.get("ok") and still["page"]["currentStatus"] == "已收起",
           "收起来不是删除：默认不列，按 id 读得到并说明已收起")
    rest_json(rest, "POST", f"/api/memories/{replacement_id}/restore")
    restored = mcp.call("guanfu_list_memories", {"projectId": project_id})
    expect(restored.get("total") == 1, "恢复之后又回到使用中")

    events = mcp.call("guanfu_list_events", {"taskId": task_id, "limit": 50})
    types = [event.get("eventType") for event in events.get("events") or []]
    expect({"memory.proposed", "memory.confirmed", "memory.revised", "memory.revision_proposed",
            "memory.revision_decided"} <= set(types),
           "记忆的提议、确认、修订、裁决都进关联任务的流水")

    listed = rest_json(rest, "GET", f"/api/projects/{project_id}/memories")
    everything = rest_json(rest, "GET", f"/api/projects/{project_id}/memories?status=all")
    expect(listed.get("total") == 1 and everything.get("total") == 2,
           "REST 的读与 MCP 同一个口径：默认只列使用中，all 才全给")

    print("\n-- 项目归档后只读 --")
    rest_json(rest, "POST", f"/api/projects/{project_id}/archive", {"archived": True})
    into_archived = mcp.call("guanfu_propose_memory", {
        "projectId": project_id, "title": "归档后的提议", "body": "写不进来了。"})
    expect(not into_archived.get("ok") and "归档" in str(into_archived.get("error")),
           "归档后：agent 不能再往里提议，并说明原因")
    readable = mcp.call("guanfu_get_memory", {"memoryId": memory_id})
    listed = mcp.call("guanfu_list_memories", {"projectId": project_id})
    expect(readable.get("ok") and listed.get("ok") and listed.get("total") == 1,
           "归档后：记忆照常读得到")
    status, payload = rest_call(rest, "POST", f"/api/memories/{replacement_id}/retire", {"note": "归档后收起"})
    expect(status == 400 and "归档" in str(payload.get("error")),
           "归档后：人也改不了，要写先恢复项目")

    print("\n-- 审计只留长度与摘要值 --")
    rows = []
    for _ in range(20):
        rows = rest_json(rest, "GET", "/api/audit?toolName=guanfu_propose_memory&limit=200")
        if rows:
            break
        time.sleep(0.3)
    arguments = [json.loads(row.get("arguments") or "{}") for row in rows]
    expect(bool(rows) and all(
        isinstance(item.get("body"), dict) and set(item["body"]) == {"chars", "sha256"}
        for item in arguments if "body" in item),
        "提议记忆的审计：正文只留长度与摘要值")
    # 标题不是大段内容，照原样留在审计里；正文（新提议的与修订建议的）都不该出现
    dumped = json.dumps(rows, ensure_ascii=False)
    expect(body_one not in dumped and long_body not in dumped
           and "合并前先跑一遍验收脚本和端到端" not in dumped,
           "记忆正文不进审计（新提议的与修订建议的都一样）")
    searched = rest_json(rest, "GET", "/api/audit?toolName=guanfu_list_memories&limit=200")
    expect(all("query" not in json.loads(row.get("arguments") or "{}") or isinstance(
        json.loads(row["arguments"])["query"], dict) for row in searched),
        "按关键词搜记忆：搜索词同样只留长度与摘要值")


def check_memory_sources(rest: str, mcp: Mcp, suffix: str):
    """原生记忆来源（Claude Code / Codex 留在本机的记忆）：预览与收录都要人点头；
    归不归这个项目按仓库绑定给线索、由人定；同步不动人的结论，来源变了落成候选；
    目录换了地方不读文件，回来不用重新确认；agent 只能触发同步，配不了来源。
    用真实的临时目录，跑完即弃。"""
    alpha_repo = make_temp_repo("main")
    beta_repo = make_temp_repo("main")
    if alpha_repo is None or beta_repo is None:
        raise RuntimeError("无法创建记忆来源验收用的本地 Git 仓库")
    home = tempfile.mkdtemp(prefix="wb-e2e-memory-")
    try:
        alpha_name = f"e2e 记忆甲 {suffix}"
        alpha = rest_json(rest, "POST", "/api/projects", {"name": alpha_name, "repoPath": alpha_repo})["id"]
        beta = rest_json(rest, "POST", "/api/projects", {"name": f"e2e 记忆乙 {suffix}", "repoPath": beta_repo})["id"]

        # 合成的 Codex 记忆目录：摘要按项目分节，里面混着两个项目的内容和一段个人画像
        codex = os.path.join(home, "codex", "memories")
        os.makedirs(codex)

        def write_summary(extra: str = ""):
            with open(os.path.join(codex, "memory_summary.md"), "w", encoding="utf-8") as handle:
                handle.write(f"""## User Profile

一个人带 agent 干活的一线开发。

## What's in Memory

### {alpha_repo} — 甲

#### 2026-12-07

- 甲的做法: sessions, callers, approvals
  - desc: 无状态请求要带会话号。{extra}

### {beta_repo} — 乙

#### 2026-12-05

- 乙的做法。
""")

        write_summary()

        print("\n-- 预览与收录都要人点头 --")
        status, _ = rest_call(rest, "POST", f"/api/projects/{alpha}/memories/sources/preview",
                              {"tool": "Codex", "path": codex}, with_token=False)
        expect(status == 401, "不带人工凭证不能预览来源目录")

        preview = rest_json(rest, "POST", f"/api/projects/{alpha}/memories/sources/preview",
                            {"tool": "Codex", "path": codex})
        fragments = preview.get("fragments") or []
        mine = next((item for item in fragments if item.get("title") == "甲的做法"), {})
        theirs = next((item for item in fragments if item.get("title") == "乙的做法。"), {})
        personal = next((item for item in fragments if item.get("title") == "User Profile"), {})
        expect(preview.get("complete") and len(fragments) == 3 and preview.get("ticked") == 1,
               "预览按条列出摘要，默认只勾像是在这个项目里得出的")
        expect(mine.get("ticked") is True and "像是在这个项目的仓库里得出的" in (mine.get("note") or "")
               and (mine.get("excerpt") or "").startswith("- desc:"),
               "本项目的片段：依据是节标题里的仓库目录；标题是那一条经验，不是项目名")
        expect(theirs.get("ticked") is False and "乙" in (theirs.get("note") or ""),
               "别的项目的片段默认不勾，并说是哪个项目的")
        expect(personal.get("ticked") is False and personal.get("note") == "个人 / 通用",
               "个人画像不归任何项目")
        expect(codex in (preview.get("rootPath") or ""), "预览里写明读的是哪个目录")
        expect(not rest_json(rest, "GET", f"/api/projects/{alpha}/memories?status=all").get("total"),
               "预览只是看：库里一条都没有")

        status, payload = rest_call(rest, "POST", f"/api/projects/{alpha}/memories/sources",
                                    {"tool": "Codex", "path": codex,
                                     "fingerprint": "不是预览时那一个", "keys": [mine["key"]]})
        expect(status == 400 and "重新预览" in str(payload.get("error")),
               "指纹对不上（没预览过，或目录变了）不让收录")

        imported = rest_json(rest, "POST", f"/api/projects/{alpha}/memories/sources",
                             {"tool": "Codex", "path": codex, "fingerprint": preview["fingerprint"],
                              "keys": [mine["key"]], "actor": "lanxin"})
        source = imported.get("source") or {}
        expect(imported.get("error") is None and (imported.get("sync") or {}).get("added") == 1
               and source.get("state") == "Ready" and source.get("authorizedBy") == "lanxin",
               "收录：人勾的那一段落成待确认，来源记下谁确认的")
        source_id = source["id"]

        pending = mcp.call("guanfu_list_memories", {"projectId": alpha, "status": "pending", "origin": "codex"})
        expect(pending.get("total") == 1 and pending["items"][0].get("originAuthor") == "Codex 记忆",
               "按来源筛：收进来的是「待确认」，来源写明是 Codex 记忆")
        expect(mcp.call("guanfu_list_memories",
                        {"projectId": alpha, "status": "pending", "origin": "claude"}).get("total") == 0,
               "按来源筛：别的来源筛不出来")
        memory_id = pending["items"][0]["id"]
        confirmed = rest_json(rest, "POST", f"/api/memories/{memory_id}/confirm")
        expect(confirmed.get("status") == "Active" and confirmed.get("version") == 2,
               "人确认之后才进使用中")

        print("\n-- agent 只能触发同步，配不了来源 --")
        names = {tool["name"] for tool in mcp.list_tools()}
        memory_tools = {name for name in names if "memor" in name}
        expect(memory_tools == {"guanfu_list_memories", "guanfu_get_memory", "guanfu_propose_memory",
                                "guanfu_sync_memories", "guanfu_reference_memory"},
               "工具面上跟记忆有关的只有读、提议、触发同步、引用版本：配来源、选段、授权、改状态都只在人这边")
        missing = mcp.call("guanfu_sync_memories", {})
        expect(not missing.get("ok") and "sourceId" in (missing.get("error") or ""),
               "不给来源就同步不了，并说明要给什么")
        unknown = mcp.call("guanfu_sync_memories", {"sourceId": "00000000-0000-0000-0000-000000000000"})
        expect(not unknown.get("ok") and "未找到" in (unknown.get("error") or ""), "来源不存在：明说")

        print("\n-- 同步：没变不打扰，变了落成候选，人的结论不被盖掉 --")
        quiet = mcp.call("guanfu_sync_memories", {"sourceId": source_id, "agentId": "codex-agent"})
        expect(quiet.get("ok") and quiet["sync"]["changed"] == 0 and quiet["sync"]["added"] == 0
               and quiet["sync"]["unchanged"] == 1,
               "来源没变：什么都没多出来")
        before = mcp.call("guanfu_get_memory", {"memoryId": memory_id})
        sources = before["page"].get("sources") or []
        expect(len(sources) == 1 and sources[0].get("tool") == "Codex 记忆"
               and sources[0].get("file") == "memory_summary.md" and bool(sources[0].get("fragment"))
               and bool(before["page"].get("sourceExcerpt"))
               and codex not in json.dumps(sources, ensure_ascii=False),
               "读正文带得出处：哪个工具、哪个文件、哪一段，和来源的原文摘录；不带本机绝对路径")
        write_summary("审批默认返回等待。")
        changed = mcp.call("guanfu_sync_memories", {"sourceId": source_id})
        expect(changed.get("ok") and changed["sync"]["changed"] == 1, "来源改了：同步发现一处变更")
        waiting = rest_json(rest, "GET", f"/api/memories/{memory_id}").get("pendingCandidates") or []
        expect(len(waiting) == 1 and waiting[0].get("kind") == "SourceUpdate"
               and "审批默认返回等待" in (waiting[0].get("body") or ""),
               "来源的更新落成候选，带着来源现在写的")
        after = mcp.call("guanfu_get_memory", {"memoryId": memory_id})
        expect(after["page"]["version"] == before["page"]["version"]
               and after["page"]["text"] == before["page"]["text"],
               "裁决之前条目照旧是人确认过的那一版")
        mcp.call("guanfu_sync_memories", {"sourceId": source_id})
        expect(len(rest_json(rest, "GET", f"/api/memories/{memory_id}").get("pendingCandidates") or []) == 1,
               "同一处更新不重复落候选")
        rest_json(rest, "POST", f"/api/memories/candidates/{waiting[0]['id']}/decide", {"accept": True})
        adopted = mcp.call("guanfu_get_memory", {"memoryId": memory_id})
        expect(adopted["page"]["version"] == before["page"]["version"] + 1
               and "审批默认返回等待" in adopted["page"]["text"],
               "人采纳之后才是新一版")

        print("\n-- 混在一起的两个项目各归各 --")
        other = rest_json(rest, "POST", f"/api/projects/{beta}/memories/sources/preview",
                          {"tool": "Codex", "path": codex})
        taken = next((item for item in other.get("fragments") or [] if item.get("title") == "甲的做法"), {})
        expect(taken.get("ticked") is False and "已经归了" in (taken.get("note") or "")
               and alpha_name in (taken.get("note") or ""),
               "乙预览同一个目录：已经归了甲的那一段默认不勾，并说明归了谁")
        rest_json(rest, "POST", f"/api/projects/{beta}/memories/sources",
                  {"tool": "Codex", "path": codex, "fingerprint": other["fingerprint"],
                   "keys": [item["key"] for item in other["fragments"] if item["ticked"]]})
        expect(mcp.call("guanfu_list_memories", {"projectId": beta, "status": "pending"}).get("total") == 1
               and mcp.call("guanfu_list_memories", {"projectId": alpha, "status": "pending"}).get("total") == 0,
               "乙只收进自己那一段；甲的清单里不多不少")

        print("\n-- Claude Code 的主题文件 --")
        claude = os.path.join(home, "claude", "projects", "alpha", "memory")
        os.makedirs(claude)

        def write_topic(name: str, text: str):
            with open(os.path.join(claude, name), "w", encoding="utf-8") as handle:
                handle.write(text)

        write_topic("MEMORY.md", "- [提交与合并的做法](commit-flow.md) — 他说「提交合并」时的做法\n"
                                 "- 索引里单独的一条：验收前先备份\n")
        write_topic("commit-flow.md", "---\nname: commit-flow\ndescription: 用户说「提交合并」时的做法\n---\n"
                                      "开分支、按类型分提交。\n")
        write_topic("personal.md", "---\nname: personal\ntype: user\n---\n喜欢深色主题。\n")
        previewed = rest_json(rest, "POST", f"/api/projects/{alpha}/memories/sources/preview",
                              {"tool": "Claude", "path": claude})
        own = next((item for item in previewed.get("fragments") or [] if item.get("title") == "personal"), {})
        expect(previewed.get("total") == 3 and previewed.get("ticked") == 2
               and own.get("ticked") is False and "个人偏好" in (own.get("note") or ""),
               "Claude：主题文件与只写在索引里的笔记都列出来，个人偏好的默认不勾")
        # 默认勾着两段，人取消勾选了只写在索引里的那一段
        collected = rest_json(rest, "POST", f"/api/projects/{alpha}/memories/sources",
                              {"tool": "Claude", "path": claude, "fingerprint": previewed["fingerprint"],
                               "keys": [item["key"] for item in previewed["fragments"]
                                        if item["ticked"] and item["file"] == "commit-flow.md"]})
        claude_source = collected["source"]
        expect(claude_source.get("entries") == 1 and mcp.call(
            "guanfu_list_memories", {"projectId": alpha, "status": "pending", "origin": "claude"}).get("total") == 1,
            "只收人留着勾的那一段，来源写明是 Claude Code 记忆")
        expect(any("1 段你没有选" in text for text in collected.get("warnings") or []),
               "收录时默认勾着、人没选的那一段：明说同步也不会自己收")
        synced = mcp.call("guanfu_sync_memories", {"sourceId": claude_source["id"]})
        expect(synced.get("ok") and synced["sync"]["added"] == 0 and mcp.call(
            "guanfu_list_memories", {"projectId": alpha, "status": "pending", "origin": "claude"}).get("total") == 1,
            "人取消勾选的那一段：点「立即同步」也不会自己进待确认")
        again = rest_json(rest, "POST", f"/api/projects/{alpha}/memories/sources/preview",
                          {"tool": "Claude", "path": claude})
        unticked = next((item for item in again.get("fragments") or [] if item["file"] == "MEMORY.md"), {})
        expect(unticked.get("ticked") is False and "收录时你没有选它" in (unticked.get("note") or ""),
               "再预览：人没选的那一段默认不勾，并说明同步不会自己收")

        print("\n-- 目录换了地方 --")
        moved = codex + "-moved"
        os.rename(codex, moved)
        gone = mcp.call("guanfu_sync_memories", {"sourceId": source_id})
        state = next(item for item in rest_json(rest, "GET", f"/api/projects/{alpha}/memories/sources")
                     if item["id"] == source_id)
        expect(not gone.get("ok") and "不在" in (gone.get("error") or "") and state.get("state") == "Unavailable",
               "目录不在了：不读文件、同步报失败，来源标成「读不到」")
        expect(mcp.call("guanfu_get_memory", {"memoryId": memory_id}).get("ok"),
               "来源读不到不影响已经收录的记忆")
        os.rename(moved, codex)
        back = mcp.call("guanfu_sync_memories", {"sourceId": source_id})
        expect(back.get("ok") and back["source"]["state"] == "Ready",
               "目录回来之后接着同步，不用重新确认")

        print("\n-- 审计里只有来源号，没有内容 --")
        rows = []
        for _ in range(20):
            rows = rest_json(rest, "GET", "/api/audit?toolName=guanfu_sync_memories&limit=200")
            if rows:
                break
            time.sleep(0.3)
        dumped = json.dumps(rows, ensure_ascii=False)
        expect(bool(rows) and "无状态请求" not in dumped and "审批默认返回等待" not in dumped,
               "同步的审计只记来源号，不抄来源里的内容")
    finally:
        shutil.rmtree(home, ignore_errors=True)
        shutil.rmtree(alpha_repo, ignore_errors=True)
        shutil.rmtree(beta_repo, ignore_errors=True)


def check_memory_observation(rest: str, mcp: Mcp, suffix: str):
    """记忆的观测：agent 走工具读记忆时留下读取记录（只记实际返回的）；
    交接时显式引用一个版本，接手的人先看到它、改过会注明、旧版本读得回；
    同名不同结论的两条都留着由人比较。"""
    project = rest_json(rest, "POST", "/api/projects", {"name": f"e2e 记忆观测 {suffix}"})
    project_id = project["id"]
    task = mcp.call("guanfu_create_task", {"projectId": project_id, "title": "e2e 交接依据的活"})
    task_id = task["id"]
    # 带着 agent 标识的客户端：读取记录里要认得出是谁读的
    reader = Mcp(rest, headers={"X-Guanfu-Agent": "e2e-reader"}, with_human_token=False)
    reader.initialize()

    def memory(title: str, body: str) -> str:
        proposed = mcp.call("guanfu_propose_memory", {"projectId": project_id, "title": title, "body": body, "agentId": "e2e-agent"})
        entry_id = proposed["memory"]["id"]
        rest_json(rest, "POST", f"/api/memories/{entry_id}/confirm")
        return entry_id

    body = "合并前先跑一遍验收脚本，红了就别合。"
    basis_id = memory("合并前先验收", body)
    for index in (2, 3):
        memory(f"第 {index} 条经验", f"第 {index} 条经验的正文。")

    print("\n-- 读取记录：只记实际返回的 --")
    detail = rest_json(rest, "GET", f"/api/memories/{basis_id}")
    expect(detail.get("reads") == [] and detail.get("references") == [],
           "界面与 REST 的读不记：刚确认完还没有读取记录")

    # 置顶的排在清单最前：第一页（一条）就是它，第二页起是别的
    rest_json(rest, "POST", f"/api/memories/{basis_id}/pin", {"pinned": True})
    page = reader.call("guanfu_list_memories", {"projectId": project_id, "limit": 1})
    expect(page.get("ok") and len(page.get("items") or []) == 1 and page["items"][0].get("id") == basis_id,
           "清单第一页只有置顶的那一条")
    reader.call("guanfu_list_memories", {"projectId": project_id, "limit": 1, "offset": 1})

    def reads_of(entry_id: str):
        return rest_json(rest, "GET", f"/api/memories/{entry_id}").get("reads") or []

    listed = reads_of(basis_id)
    expect(len(listed) == 1 and listed[0].get("tool") == "guanfu_list_memories" and listed[0].get("form") == "Index"
           and listed[0].get("outcome") == "Returned" and listed[0].get("caller") == "e2e-reader"
           and listed[0].get("offset", -1) == 0,
           "翻清单只记本页里的项：第一页里的它记了一笔（起点是 0），第二页没有它就不记")
    expect(reads_of(basis_id) and all(row.get("outcome") in ("Returned", "Failed", "Cancelled") for row in reads_of(basis_id)),
           "读取记录只有已返回 / 没读成 / 中断 —— 没有「已采纳」这种观复认定不了的结果")

    first = reader.call("guanfu_get_memory", {"memoryId": basis_id, "maxChars": 10})
    second = reader.call("guanfu_get_memory", {"memoryId": basis_id, "cursor": first["page"]["nextCursor"]})
    expect(first.get("ok") and second.get("ok") and second["page"].get("nextCursor") is None
           and first["page"]["text"] + second["page"]["text"] == body,
           "正文分两段读，拼得回原文")
    bad = reader.call("guanfu_get_memory", {"memoryId": basis_id, "cursor": "不是游标"})
    expect(not bad.get("ok"), "续读位置认不出来就明说")
    pages = [row for row in reads_of(basis_id) if row.get("form") == "Body"]
    expect(len(pages) == 3
           and any(row.get("offset") == 0 and row.get("chars") == 10 and row.get("outcome") == "Returned" for row in pages)
           and any(row.get("offset") == 10 and row.get("chars") == len(body) - 10 for row in pages)
           and any(row.get("outcome") == "Failed" and row.get("chars") == 0 for row in pages),
           "正文一段一笔，记的是第几版、从第几个字起、多长；没读成的单独记成「没读成」")

    print("\n-- 交接时显式引用一个版本 --")
    missing = mcp.call("guanfu_reference_memory", {"memoryId": basis_id})
    expect(not missing.get("ok") and "taskId" in (missing.get("error") or ""), "没挂任务的会话：说明引用要挂在哪个活上")
    reference = mcp.call("guanfu_reference_memory", {"memoryId": basis_id, "taskId": task_id,
                                                      "reason": "上次没验收才回滚", "agentId": "e2e-agent"})
    expect(reference.get("ok") and reference["reference"].get("version") == 2 and reference["reference"].get("isCurrent"),
           "引用记下了：是这个活的、这一版、附一句理由")
    again = mcp.call("guanfu_reference_memory", {"memoryId": basis_id, "taskId": task_id, "agentId": "e2e-agent"})
    expect(again.get("ok") and again["reference"].get("id") == reference["reference"]["id"], "同一条重复引用不重复记")
    cross = rest_json(rest, "POST", "/api/projects", {"name": f"e2e 别的项目 {suffix}"})
    other_task = mcp.call("guanfu_create_task", {"projectId": cross["id"], "title": "别处的活"})
    refused = mcp.call("guanfu_reference_memory", {"memoryId": basis_id, "taskId": other_task["id"]})
    expect(not refused.get("ok") and "同一个项目" in (refused.get("error") or ""), "别的项目的活引用不了这个项目的记忆")
    events = mcp.call("guanfu_list_events", {"taskId": task_id, "limit": 50})
    referenced = [event for event in events.get("events") or [] if event.get("eventType") == "memory.referenced"]
    payload = referenced[0].get("payload") if referenced else None
    if isinstance(payload, str):
        payload = json.loads(payload)
    expect(len(referenced) == 1 and (payload or {}).get("version") == 2
           and (payload or {}).get("reason") == "上次没验收才回滚",
           "引用进了这个活的流水：哪一版、为什么，事后翻账本看得到")

    # 接手的人：取上下文时引用过的排在最前
    context = mcp.call("guanfu_get_context", {"taskId": task_id})
    items = (context.get("memory") or {}).get("items") or []
    expect(items and items[0].get("id") == basis_id and items[0].get("referencedVersionId")
           and not items[0].get("hasNewerVersion") and items[0].get("reason") == "上次没验收才回滚",
           "取上下文：这个活引用过的记忆排在索引最前，带着理由")
    expect(any(row.get("tool") == "guanfu_get_context" and row.get("form") == "Index" for row in reads_of(basis_id)),
           "上下文包里带出去的索引项也记一笔")
    context_reads = [row for row in reads_of(basis_id) if row.get("tool") == "guanfu_get_context"]
    expect(bool(context_reads) and all(row.get("taskId") == task_id and row.get("taskTitle") == "e2e 交接依据的活"
                                       for row in context_reads),
           "读取记录算在显式取的那个活头上（这个客户端没有会话）：看得出是哪个活的上下文带出了它")

    # 人改了结论：引用还在，注明有了新版本，当时那一版读得回
    revised = rest_json(rest, "POST", f"/api/memories/{basis_id}/revise",
                        {"body": "合并前先跑单测和端到端；红了也别合。", "note": "口径改了"})
    expect(revised.get("version") == 3, "人改正旧结论：多一版")
    handoff = mcp.call("guanfu_get_handoff_pack", {"taskId": task_id})
    top = ((handoff.get("pack") or {}).get("memory") or {}).get("items", [{}])[0]
    expect(top.get("id") == basis_id and top.get("hasNewerVersion") and top.get("versionId") == revised["versionId"]
           and top.get("referencedVersionId") != top.get("versionId"),
           "交接包：引用过的仍排在最前，并注明之后有了新版本")
    old = mcp.call("guanfu_get_memory", {"memoryId": basis_id, "versionId": reference["reference"]["versionId"]})
    expect(old.get("ok") and old["page"]["text"] == body and not old["page"]["isCurrent"]
           and old["page"].get("currentStatus") == "使用中",
           "旧交接引用的那一版读得回，并说明它现在算不算数")
    references = rest_json(rest, "GET", f"/api/memories/{basis_id}").get("references") or []
    expect(len(references) == 1 and references[0].get("taskKey") and references[0].get("isCurrent") is False
           and references[0].get("reason") == "上次没验收才回滚",
           "详情里列得出哪个任务引用过它、哪一版、为什么")

    print("\n-- 同名不同结论：两条都留着，由人比较 --")
    clash = mcp.call("guanfu_propose_memory", {"projectId": project_id, "title": "合并前先验收",
                                               "body": "合并前不用验收，直接合。", "agentId": "e2e-agent"})
    conflicts = clash.get("conflictsWith") or []
    expect(clash.get("ok") and len(conflicts) == 1 and conflicts[0].get("otherId") == basis_id
           and conflicts[0].get("basis") == "同名不同结论",
           "agent 提了一条跟使用中的那条同名的：结果里带出要跟谁比较")
    via_rest = rest_json(rest, "GET",
                         f"/api/projects/{project_id}/memories/conflicts?ids={clash['memory']['id']},{basis_id}")
    expect(any(row.get("entryId") == clash["memory"]["id"] and row.get("otherId") == basis_id
               and row.get("basis") == "同名不同结论" and row.get("otherStatus") == "Active" for row in via_rest),
           "「待确认」视图走 REST 问到同一份比较提示")
    expect(rest_json(rest, "GET", f"/api/memories/{basis_id}").get("entry").get("status") == "Active",
           "提示归提示：使用中的那条没被动")

    print("\n-- 收起了也还原得了；撤引用要人点头 --")
    rest_json(rest, "POST", f"/api/memories/{basis_id}/retire", {"note": "过时了"})
    top = mcp.call("guanfu_get_context", {"taskId": task_id})["memory"]["items"][0]
    expect(top.get("id") == basis_id and top.get("currentStatus") == "已收起",
           "被引用的记忆收起了，索引里照样给：标上现在的状态")
    rest_json(rest, "POST", f"/api/memories/{basis_id}/restore")
    status, _ = rest_call(rest, "DELETE", f"/api/memories/references/{reference['reference']['id']}", with_token=False)
    expect(status == 401, "撤引用是人的决定：不带人工凭证撤不了")
    rest_json(rest, "DELETE", f"/api/memories/references/{reference['reference']['id']}")
    expect(rest_json(rest, "GET", f"/api/memories/{basis_id}").get("references") == [],
           "撤了之后详情里不再列它；读取记录与版本不动")

    print("\n-- 审计：引用理由只留长度与摘要值 --")
    rows = []
    for _ in range(20):
        rows = rest_json(rest, "GET", "/api/audit?toolName=guanfu_reference_memory&limit=200")
        if rows:
            break
        time.sleep(0.3)
    reasons = [json.loads(row.get("arguments") or "{}").get("reason") for row in rows]
    expect(bool(rows) and all(isinstance(item, dict) and set(item) == {"chars", "sha256"} for item in reasons if item is not None),
           "引用理由在审计里只留长度与摘要值")
    expect("上次没验收才回滚" not in json.dumps(rows, ensure_ascii=False), "引用理由的原文不进审计")


def check_memory_package(rest: str, mcp: Mcp, suffix: str):
    """迁移项目记忆：把一个项目的记忆导成一个包，合进另一个项目。
    导出 / 预览 / 合并 / 撤销都要人工凭证（包里是记忆正文，合进去是往项目里写）；
    重复导入不重复建；来源改了之后可快进；合错了按批次撤销；坏包整包拒收。"""
    token = os.environ.get("WB_HUMAN_TOKEN", "")

    def http_bytes(method: str, path: str, data: bytes | None, content_type: str, with_token: bool = True):
        headers = {"Content-Type": content_type}
        if with_token and token:
            headers["X-Guanfu-Human-Token"] = token
        request = urllib.request.Request(rest.rstrip("/") + path, data=data, headers=headers, method=method)
        try:
            with urllib.request.urlopen(request, timeout=30) as response:
                return response.status, response.read(), response.headers
        except urllib.error.HTTPError as error:
            return error.code, error.read(), error.headers

    def json_of(response):
        status, raw, _ = response
        return status, json.loads(raw.decode())

    boundary = f"----e2e-memory{suffix}"

    def upload(path: str, package: bytes, fields: dict | None = None, with_token: bool = True):
        """包用 multipart 传：file 字段是文件，其余字段（fingerprint / choices）是普通表单。"""
        parts = []
        for name, value in (fields or {}).items():
            parts.append(
                f'--{boundary}\r\nContent-Disposition: form-data; name="{name}"\r\n\r\n{value}\r\n'.encode())
        parts.append(
            f'--{boundary}\r\nContent-Disposition: form-data; name="file"; filename="memory.zip"\r\n'
            "Content-Type: application/zip\r\n\r\n".encode() + package + b"\r\n")
        parts.append(f"--{boundary}--\r\n".encode())
        return http_bytes("POST", path, b"".join(parts), f"multipart/form-data; boundary={boundary}", with_token)

    def export(project_id: str, with_token: bool = True):
        return http_bytes("POST", f"/api/projects/{project_id}/memories/export", b"{}",
                          "application/json", with_token)

    def body_of(memory_id: str) -> dict:
        page = mcp.call("guanfu_get_memory", {"memoryId": memory_id})["page"]
        return {"text": page["text"], "version": page["version"]}

    source, _ = new_project(rest, f"记忆包来源 {suffix}")
    target, _ = new_project(rest, f"记忆包目标 {suffix}")

    def confirmed(title: str, body: str) -> str:
        proposed = mcp.call("guanfu_propose_memory", {"projectId": source, "title": title, "body": body,
                                                      "agentId": "e2e-agent"})
        entry_id = proposed["memory"]["id"]
        rest_json(rest, "POST", f"/api/memories/{entry_id}/confirm")
        return entry_id

    body_one = "合并前先跑一遍验收脚本，红了就别合。"
    body_two = "端到端每条链路都要单独起服务，跑完即收。"
    first = confirmed("合并前先验收", body_one)
    confirmed("端到端各自起服务", body_two)
    mcp.call("guanfu_propose_memory", {"projectId": source, "title": "还没确认的不进包", "body": "待确认的。",
                                      "agentId": "e2e-agent"})

    print("\n-- 导出：要人工凭证，包里只有清单与正文 --")
    expect(export(source, with_token=False)[0] == 401, "导出记忆包要人工凭证：不带就是 401")
    status, raw, headers = export(source)
    expect(status == 200 and raw[:2] == b"PK", "带人工凭证导出记忆包（zip）")
    disposition = headers.get("Content-Disposition") or ""
    expect("attachment" in disposition and "记忆包" in urllib.parse.unquote(disposition),
           "下载文件名是「记忆包-项目名-时间」")
    with zipfile.ZipFile(io.BytesIO(raw)) as package:
        names = sorted(package.namelist())
        manifest = json.loads(package.read("manifest.json"))
        content = json.loads(package.read("memory.json"))
    expect(names == ["manifest.json", "memory.json"], "包里只有清单与正文两个文件")
    expect(manifest.get("format") == "guanfu-memory-package" and manifest.get("lineage") == source,
           "清单写着格式标识与来源项目")
    expect(sorted(item["title"] for item in content) == ["合并前先验收", "端到端各自起服务"],
           "使用中的两条都在包里；待确认的不进包")
    expect("/Users/" not in json.dumps(content) and "/private/" not in json.dumps(content),
           "包里不带本机路径")

    tool_names = {tool["name"] for tool in mcp.list_tools()}
    expect(not any("memory" in name and any(word in name for word in ("export", "import", "package"))
                   for name in tool_names),
           "迁移记忆包是人在界面上做的事：MCP 没有导出 / 导入的工具")

    print("\n-- 预览与合并：预览不写，合并要带预览给的指纹，重导不重复建 --")
    preview_path = f"/api/projects/{target}/memories/import/preview"
    import_path = f"/api/projects/{target}/memories/import"
    expect(upload(preview_path, raw, with_token=False)[0] == 401, "预览要人工凭证：包里是记忆正文")
    status, preview = json_of(upload(preview_path, raw))
    expect(status == 200 and preview.get("sameLineage") is False and preview.get("toAdd") == 2
           and preview.get("toChoose") == 0 and preview.get("unchanged") == 0,
           "预览：目标项目里没有，两条都是新增")
    expect(all(item["action"] == "Add" and item.get("localId") is None for item in preview.get("items") or []),
           "预览里每一条都标着「新增」")
    expect(mcp.call("guanfu_list_memories", {"projectId": target}).get("total") == 0, "预览只是看：一样都不写")
    fingerprint = preview.get("fingerprint")
    expect(bool(fingerprint), "预览给一个指纹，合并时带回来")

    status, rejected = json_of(upload(import_path, raw, {"fingerprint": ""}))
    expect(status == 400 and "预览" in json.dumps(rejected, ensure_ascii=False),
           "不带预览给的指纹不给合")
    status, rejected = json_of(upload(import_path, raw, {"fingerprint": "0" * 64}))
    expect(status == 400 and "重新预览" in json.dumps(rejected, ensure_ascii=False),
           "指纹对不上（不是这个包的预览）不给合，并让人重新预览")
    # 指纹绑住的是「这个包 + 这个项目 + 预览时的目标状态」：换个项目、换个包都不认
    status, rejected = json_of(upload(f"/api/projects/{source}/memories/import", raw, {"fingerprint": fingerprint}))
    expect(status == 400 and "重新预览" in json.dumps(rejected, ensure_ascii=False),
           "别的项目拿这个指纹合不了：指纹里绑着目标项目")
    other, _ = new_project(rest, f"记忆包另一个来源 {suffix}")
    other_id = mcp.call("guanfu_propose_memory", {"projectId": other, "title": "另一条经验",
                                                  "body": "内容不同的另一个包。", "agentId": "e2e-agent"})["memory"]["id"]
    rest_json(rest, "POST", f"/api/memories/{other_id}/confirm")
    status, other_raw, _ = export(other)
    expect(status == 200 and other_raw != raw, "另一个项目导出一个内容不同的包")
    status, rejected = json_of(upload(import_path, other_raw, {"fingerprint": fingerprint}))
    expect(status == 400 and "重新预览" in json.dumps(rejected, ensure_ascii=False),
           "旧预览的指纹合不了内容不同的新包：指纹里绑着包的摘要")
    expect(mcp.call("guanfu_list_memories", {"projectId": target}).get("total") == 0,
           "两次都被拒：目标项目里还是一条都没有")

    status, result = json_of(upload(import_path, raw, {"fingerprint": fingerprint}))
    expect(status == 200 and result.get("repeated") is False and len(result.get("changes") or []) == 2,
           "合并：两条都新增")
    local = {change["title"]: change["id"] for change in result["changes"]}
    expect(body_of(local["合并前先验收"]) == body_of(first)
           and body_of(local["端到端各自起服务"])["text"] == body_two,
           "合进来之后 agent 读得到，内容与版本号都跟来源一样")
    expect(mcp.call("guanfu_list_memories", {"projectId": target}).get("total") == 2, "目标项目里现在有两条")

    status, again = json_of(upload(import_path, raw, {"fingerprint": fingerprint}))
    expect(status == 200 and again.get("repeated") is True and again.get("batchId") == result.get("batchId"),
           "同一个包、同一份选择重导：拿回原结果")
    expect(mcp.call("guanfu_list_memories", {"projectId": target}).get("total") == 2, "重导不重复建")
    batches = rest_json(rest, "GET", f"/api/projects/{target}/memories/import-batches")
    expect(len(batches) == 1 and batches[0].get("batchId") == result.get("batchId")
           and batches[0].get("undoneAt") is None,
           "批次清单里记着这一次导入")

    print("\n-- 坏包整包拒收 --")
    tampered = io.BytesIO()
    with zipfile.ZipFile(io.BytesIO(raw)) as original, zipfile.ZipFile(tampered, "w") as rebuilt:
        for name in original.namelist():
            rebuilt.writestr(name, original.read(name))
        rebuilt.writestr("readme.txt", "x")
    status, rejected = json_of(upload(preview_path, tampered.getvalue()))
    expect(status == 400 and "不是观复的记忆包" in json.dumps(rejected, ensure_ascii=False),
           "多了一个文件的包不收")
    edited = io.BytesIO()
    with zipfile.ZipFile(io.BytesIO(raw)) as original, zipfile.ZipFile(edited, "w") as rebuilt:
        for name in original.namelist():
            rebuilt.writestr(name, original.read(name).replace(body_one.encode(), "改过的结论。".encode()))
    status, rejected = json_of(upload(preview_path, edited.getvalue()))
    expect(status == 400 and "校验值" in json.dumps(rejected, ensure_ascii=False),
           "正文被改过的包（校验值对不上）不收")
    status, rejected = json_of(upload(preview_path, b"not a zip"))
    expect(status == 400, "不是 zip 的文件不收")

    print("\n-- 导回原来的项目：都是已存在，什么都不动 --")
    status, homing = json_of(upload(f"/api/projects/{source}/memories/import/preview", raw))
    expect(status == 200 and homing.get("sameLineage") is True and homing.get("unchanged") == 2
           and homing.get("toAdd") == 0,
           "包就是从这个项目导出去的：两条都已存在")
    status, homed = json_of(upload(f"/api/projects/{source}/memories/import", raw,
                                   {"fingerprint": homing.get("fingerprint")}))
    expect(status == 200 and homed.get("changes") == [], "导回原项目：一条都不改")

    print("\n-- 来源改了之后：可快进；合错了按批次撤销 --")
    imported = body_of(local["合并前先验收"])
    body_three = "合并前跑验收脚本和端到端，红了就别合。"
    rest_json(rest, "POST", f"/api/memories/{first}/revise", {"body": body_three})
    source_now = body_of(first)
    expect(source_now["text"] == body_three and source_now["version"] == imported["version"] + 1,
           "来源改了一次：多一版")
    status, newer, _ = export(source)
    status, forward = json_of(upload(preview_path, newer))
    item = next((item for item in forward.get("items") or [] if item["title"] == "合并前先验收"), {})
    expect(status == 200 and item.get("action") == "FastForward"
           and item.get("localVersion") == imported["version"] and item.get("packageVersion") == source_now["version"]
           and item.get("localBody") == body_one and item.get("packageBody") == body_three,
           "预览：目标停在旧版上，可以快进（两边的正文都摆出来）")
    expect(next((item for item in forward.get("items") or [] if item["title"] == "端到端各自起服务"), {})
           .get("action") == "Exists",
           "没改的那条是已存在")
    status, merged = json_of(upload(import_path, newer, {"fingerprint": forward.get("fingerprint")}))
    expect(status == 200 and len(merged.get("changes") or []) == 1
           and merged["changes"][0]["action"] == "FastForward",
           "合并：只动那一条")
    expect(body_of(local["合并前先验收"]) == source_now, "快进之后读的是来源的新结论（版本号也跟得上）")

    undo_path = f"/api/projects/{target}/memories/import-batches/{merged['batchId']}/undo"
    expect(http_bytes("POST", undo_path, None, "application/json", with_token=False)[0] == 401,
           "撤销是人的决定：不带人工凭证撤不了")
    status, undone = json_of(http_bytes("POST", undo_path, None, "application/json"))
    expect(status == 200 and undone.get("restored") == 1 and undone.get("retired") == 0
           and undone.get("skipped") == 0,
           "撤销快进的那一批：一条退回导入前")
    expect(body_of(local["合并前先验收"])["text"] == body_one, "撤销之后读回导入前的那一版（新版本都留着）")
    status, rejected = json_of(http_bytes("POST", undo_path, None, "application/json"))
    expect(status == 400, "同一个批次只能撤一次")
    batches = rest_json(rest, "GET", f"/api/projects/{target}/memories/import-batches")
    expect(next((batch for batch in batches if batch.get("batchId") == merged["batchId"]), {}).get("undoneAt"),
           "批次清单里标着它撤过")

    status, undone = json_of(http_bytes(
        "POST", f"/api/projects/{target}/memories/import-batches/{result['batchId']}/undo", None, "application/json"))
    expect(status == 200 and undone.get("retired") == 2 and undone.get("skipped") == 0,
           "撤销最初新增的那一批：两条都收起来")
    expect(mcp.call("guanfu_list_memories", {"projectId": target}).get("total") == 0,
           "默认读法里不再出现（收起来不是删除）")
    expect(mcp.call("guanfu_list_memories", {"projectId": target, "status": "retired"}).get("total") == 2,
           "显式要「已收起」才列得出")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--url", default="http://127.0.0.1:5191")
    parser.add_argument("--rest", default=None, help="REST 根地址，默认与 --url 相同")
    args = parser.parse_args()

    rest = args.rest or args.url
    mcp = Mcp(args.url)
    mcp.initialize()

    # ── 单人形态：装上就能用 ──────────────────────────────────────────
    # 全新的观复没建成员、没发过凭证：本机的 agent 一把钥匙都不带也该能干活。
    # 必须排在别的链路前面 —— 只要发过一把凭证，观复就回到「要钥匙」的形态。
    section("单人形态：不带钥匙的 agent")
    bare = Mcp(args.url, with_human_token=False)
    bare.initialize()
    listed = bare._rpc("tools/list", {})
    expect(
        "result" in listed and len(listed["result"].get("tools", [])) > 0,
        "没建成员、没发凭证的观复：本机 agent 不带凭证就能列工具",
    )
    update_tool = next((tool for tool in listed.get("result", {}).get("tools", [])
                        if tool["name"] == "guanfu_update_task"), {})
    update_params = update_tool.get("inputSchema", {}).get("properties", {})
    expect("milestoneId" in update_params and "requestContext" not in update_params,
           "任务更新应向 MCP 客户端声明 milestoneId")
    # 请求头只能是 latin-1：钥匙用 ASCII，错没错看的是值对不对
    wrong_key = Mcp(args.url, headers={"X-Guanfu-Token": "wrong-key"})
    try:
        wrong_key.initialize()
        expect(False, "带了不对的钥匙照样拒（不能悄悄当成本人放进去）")
    except urllib.error.HTTPError as error:
        expect(error.code == 401, "带了不对的钥匙照样拒（不能悄悄当成本人放进去）")

    suffix = str(int(time.time()))[-6:]
    project_id, milestone_id = new_project(rest, suffix)

    print("\n-- 按本地路径收文件（观复与 agent 在同一台机器上） --")
    local_dir = tempfile.mkdtemp(prefix="wb-e2e-local-")
    local_report = os.path.join(local_dir, "本地测试报告.md")
    with open(local_report, "w", encoding="utf-8", newline="\n") as handle:
        handle.write("# 本地测试报告\n\n全部通过")
    # 单开一个项目：编号按项目计数，占了主项目的 REQ-001 会挡住后面链路自己建的任务
    local_project = rest_json(rest, "POST", "/api/projects", {"name": f"e2e 本地路径 {suffix}"})["id"]
    local_task = rest_json(rest, "POST", f"/api/projects/{local_project}/tasks", {"title": "本机报告"})["id"]
    uploaded = bare.call("doc_upload", {"taskId": local_task, "localPaths": [local_report]})
    documents = uploaded.get("documents") or []
    expect(
        uploaded.get("ok") and [d.get("fileName") for d in documents] == ["本地测试报告.md"],
        f"文档按本地路径交给观复，内容不经过工具参数（{uploaded}）",
    )
    relative = bare.call("doc_upload", {"taskId": local_task, "localPaths": ["相对路径.md"]})
    expect(
        not relative.get("ok") and "绝对路径" in (relative.get("error") or ""),
        f"相对路径要拒，并说清要绝对路径（{relative}）",
    )
    artifact = bare.call("guanfu_add_artifact", {
        "taskId": local_task, "title": local_report, "type": "TestReport", "localPath": local_report,
    })
    expect(
        artifact.get("content") == "# 本地测试报告\n\n全部通过",
        f"产物按本地路径读正文，内容不经过工具参数（{str(artifact)[:160]}）",
    )
    revised_args = {"taskId": local_task, "title": local_report, "type": "TestReport",
                    "content": "复验😀" + "报告正文" * 6000}
    revised = bare.call("guanfu_add_artifact", revised_args)
    retry = bare.call("guanfu_add_artifact", revised_args)
    expect(revised.get("id") == artifact["id"] and revised.get("revision") == 2
           and retry.get("revision") == 2, "同标题重传沿用原 ID，重复请求不新增版本")
    history = rest_json(rest, "GET", f"/api/tasks/{local_task}/artifacts/{artifact['id']}/revisions")
    expect([row["version"] for row in history] == [2, 1]
           and history[1]["content"] == artifact["content"], "重传后仍能读取上一版正文")

    # 合并只对文档类成立：脚本每一条都是独立的东西，同名也各留各的。
    # 单开一条任务：下面那条分页断言数的是 local_task 上的产物总数，别搅乱它。
    script_task = rest_json(rest, "POST", f"/api/projects/{local_project}/tasks", {"title": "脚本产物"})["id"]
    script_args = {"taskId": script_task, "title": "发布脚本", "type": "SqlScript", "content": "SELECT 1;"}
    first_script = bare.call("guanfu_add_artifact", script_args)
    second_script = bare.call("guanfu_add_artifact", dict(script_args, content="SELECT 2;"))
    expect(first_script.get("id") and second_script.get("id") and first_script["id"] != second_script["id"]
           and second_script.get("revision") == 1, "脚本类产物同标题也新建一条，不合成新版本")
    first_history = rest_json(rest, "GET", f"/api/tasks/{script_task}/artifacts/{first_script['id']}/revisions")
    second_history = rest_json(rest, "GET", f"/api/tasks/{script_task}/artifacts/{second_script['id']}/revisions")
    expect([row["version"] for row in first_history] == [1] and first_history[0]["content"] == "SELECT 1;"
           and [row["version"] for row in second_history] == [1] and second_history[0]["content"] == "SELECT 2;",
           "两条同名脚本都还在，内容各自保留")

    updated = bare.call("guanfu_update_artifact", {"taskId": local_task, "artifactId": artifact["id"],
                                                  "title": "已更新的测试报告"})
    expect(updated.get("revision") == 3, "可按产物 ID 更新并递增版本")
    bare.call("guanfu_add_artifact", {"taskId": local_task, "title": "部署 SQL", "type": "SqlScript",
                                     "content": "SELECT 1"})
    first = bare.call("guanfu_get_context", {"taskId": local_task, "artifactLimit": 1})
    second = bare.call("guanfu_get_context", {"taskId": local_task, "artifactLimit": 1, "artifactOffset": 1})
    returned = (first.get("artifacts") or []) + (second.get("artifacts") or [])
    expect(first.get("artifactTotal") == 2 and len({a["id"] for a in returned}) == 2
           and all(a.get("content") is None for a in returned), "上下文产物默认不带正文，可分页且总数准确")
    with_content = bare.call("guanfu_get_context", {"taskId": local_task, "excludeContent": False})
    expect(any(a.get("id") == artifact["id"] and a.get("content") == revised_args["content"]
               for a in with_content.get("artifacts", [])), "显式要求正文时也可从上下文读取")
    page = bare.call("guanfu_get_artifact", {"taskId": local_task, "artifactId": artifact["id"], "limit": 3})
    expect((page.get("artifact") or {}).get("content") == "复验😀" and page.get("nextOffset") == 4,
           "大产物分段读取时保留完整字符和下一段位置")
    next_page = bare.call("guanfu_get_artifact", {"taskId": local_task, "artifactId": artifact["id"],
                                                 "offset": page.get("nextOffset", 0), "limit": 4})
    expect((next_page.get("artifact") or {}).get("content") == "报告正文", "可从上一段的 nextOffset 续读产物")

    with urllib.request.urlopen(f"{rest}/tasks/{local_task}?tab=docs", timeout=10) as response:
        task_docs = html.unescape(response.read().decode())
    expect("已更新的测试报告" in task_docs, "任务文档页列出登记在产出中的报告")
    expect(f"tab=deliver&artifact={artifact['id']}" in task_docs, "任务文档页链接到具体产出原件")
    expect("部署 SQL" not in task_docs, "脚本不出现在文档列表")
    with urllib.request.urlopen(f"{rest}/tasks/{local_task}?tab=deliver&artifact={artifact['id']}", timeout=10) as response:
        opened = html.unescape(response.read().decode())
    expect("复验😀报告正文" in opened, "打开文档页链接时直接展开对应产物正文")

    def download(path: str) -> tuple[int, str, bytes]:
        """取产物下载端点的状态码、Content-Disposition 与正文（界面上「下载」背后就是它）。"""
        try:
            with urllib.request.urlopen(f"{rest}{path}", timeout=10) as response:
                return response.status, response.headers.get("Content-Disposition") or "", response.read()
        except urllib.error.HTTPError as error:
            return error.code, "", error.read()

    # ── 产物的下载：发版时要把归档脚本导成文件交给 DBA ──────────────────
    # 以前只能点开详情复制正文，或者让 agent 分段拉全文自己拼文件。
    print("\n-- 产物能下载成文件：正文落盘，单人形态下按路径取原件 --")
    original = os.path.join(local_dir, "原件.sql")
    with open(original, "w", encoding="utf-8", newline="\n") as handle:
        handle.write("SELECT '原件';")
    linked = rest_json(rest, "POST", f"/api/projects/{local_project}/tasks", {"title": "只留路径的产物"})["id"]
    path_only = bare.call("guanfu_add_artifact", {
        "taskId": linked, "title": "原件", "type": "SqlScript", "externalPath": original,
    })
    lost = bare.call("guanfu_add_artifact", {
        "taskId": linked, "title": "丢了的原件", "type": "SqlScript",
        "externalPath": os.path.join(local_dir, "不存在.sql"),
    })

    status, disposition, body = download(f"/api/tasks/{script_task}/artifacts/{first_script['id']}/download")
    expect(status == 200 and body == "SELECT 1;".encode("utf-8"),
           f"正文在观复这边的产物能下载，内容原样（HTTP {status}）")
    expect("filename*=UTF-8''" in disposition and urllib.parse.quote("发布脚本.sql") in disposition,
           f"下载的文件名 = 标题 + 按类型补的扩展名（{disposition}）")

    status, disposition, body = download(f"/api/tasks/{local_task}/artifacts/{artifact['id']}/download")
    expect(status == 200 and urllib.parse.quote("已更新的测试报告.md") in disposition
           and body == revised_args["content"].encode("utf-8"),
           "文档类产物下载成 .md，内容是当前这一版")

    status, disposition, body = download(f"/api/tasks/{linked}/artifacts/{path_only['id']}/download")
    expect(status == 200 and urllib.parse.quote("原件.sql") in disposition
           and body == "SELECT '原件';".encode("utf-8"),
           f"只登记了外部路径的：单人形态下按路径取到原件（HTTP {status}）")

    status, _, body = download(f"/api/tasks/{linked}/artifacts/{lost['id']}/download")
    try:
        lost_reason = json.loads(body.decode("utf-8")).get("error", "")
    except Exception:
        lost_reason = ""
    expect(status == 404 and "不存在" in lost_reason,
           f"原件已经不在了：说清原因，不给人一个坏文件（HTTP {status}）")

    status, _, body = download(f"/api/tasks/{script_task}/artifacts/11111111-1111-4111-8111-111111111111/download")
    expect(status == 404, "下载不存在的产物是 404")

    shutil.rmtree(local_dir, ignore_errors=True)

    def move_to_review(task_id: str):
        for status in ["DocsReady", "Planned", "InDev", "Testing", "Review"]:
            result = mcp.call(
                "guanfu_update_status",
                {"taskId": task_id, "status": status, "actor": "e2e-agent"},
            )
            if not result.get("ok"):
                raise RuntimeError(f"推进到 {status} 失败: {result}")

    # ── A 正向链路 ────────────────────────────────────────────────────
    section("链路 A：从编号到结项")

    def new_task(key: str) -> str:
        task = mcp.call(
            "guanfu_create_task",
            {
                "projectId": project_id,
                "title": f"e2e 任务 {key}",
                "milestoneId": milestone_id,
                "key": key,
            },
        )
        if not task.get("id"):
            raise RuntimeError(f"无法创建任务: {task}")
        return task["id"]

    print("\n-- 按编号找任务（人说的是 req001） --")
    task_id = new_task("REQ-001")
    rejected = mcp.call_rpc("guanfu_update_status", {"taskId": task_id, "status": "Review"}).get("result", {})
    details = json.loads(rejected["content"][0]["text"])
    expect(rejected.get("isError") is True and details.get("ok") is False
           and "DocsReady" in (details.get("allowedTransitions") or []),
           "非法流转返回 MCP isError，并保留允许迁移列表")
    for spoken in ["req001", "REQ-001", "Req-001"]:
        found = mcp.call("guanfu_get_task_by_key", {"projectId": project_id, "key": spoken})
        tasks = found.get("tasks") or []
        expect(found.get("ok") and len(tasks) == 1, f"'{spoken}' 应命中唯一任务")
        if tasks:
            expect(tasks[0]["id"] == task_id, f"'{spoken}' 应命中同一个任务")

    missing = mcp.call("guanfu_get_task_by_key", {"projectId": project_id, "key": "REQ-999"})
    expect(not missing.get("ok") and missing.get("availableKeys") is not None,
           "查不到编号时应返回现有编号清单")

    print("\n-- 改标题和描述（建完之后也能改）--")
    renamed = mcp.call(
        "guanfu_update_task",
        {
            "projectId": project_id,
            "taskKey": "REQ-001",
            "title": "e2e 任务（改过名）",
            "description": "e2e 描述：按编号改的",
        },
    )
    expect(renamed.get("id") == task_id and renamed.get("title") == "e2e 任务（改过名）",
           "按编号改标题应成功，返回的还是同一个任务")
    expect(renamed.get("description") == "e2e 描述：按编号改的", "改完的描述应随任务返回")
    expect(renamed.get("key") == "REQ-001", "改标题不改编号")

    context_with_description = mcp.call("guanfu_get_context", {"taskId": task_id})
    expect((context_with_description.get("task") or {}).get("description") == "e2e 描述：按编号改的",
           "上下文包里的任务应带着描述（以前描述只进不出）")

    empty_title = mcp.call("guanfu_update_task", {"projectId": project_id, "taskKey": "REQ-001", "title": "   "})
    expect(not empty_title.get("ok") and "标题" in str(empty_title.get("error")),
           "标题改成空的应被拒并说明原因")

    nothing = mcp.call("guanfu_update_task", {"projectId": project_id, "taskKey": "REQ-001"})
    expect(not nothing.get("ok"), "标题和描述都不传应报错")

    events_after_rename = mcp.call("guanfu_list_events", {"taskId": task_id, "limit": 5})
    expect(isinstance(events_after_rename, dict) and events_after_rename.get("ok"),
           "list_events 应返回带 ok 的分页结果")
    event_types = [e.get("eventType") for e in events_after_rename.get("events") or []]
    expect("task.details_changed" in event_types, "改标题应在流水里留一笔")
    expect(events_after_rename.get("total", 0) >= len(event_types) and "hasMore" in events_after_rename,
           "list_events 应带 total 与 hasMore")

    patched = rest_json(rest, "PATCH", f"/api/tasks/{task_id}", {"title": "e2e 任务（REST 改的）"})
    expect(patched.get("title") == "e2e 任务（REST 改的）", "REST 的 PATCH /tasks/{id} 也能改标题")

    print("\n-- 更新任务的迭代归属 --")
    destination = mcp.call("guanfu_create_milestone", {"projectId": project_id, "name": f"改归属版本 {suffix}"})
    destination_id = destination["milestone"]["id"]
    updated = mcp.call("guanfu_update_task", {
        "projectId": project_id, "taskKey": "REQ-001", "milestoneId": destination_id,
        "title": "e2e 任务（换迭代）", "actor": "e2e-agent",
    })
    expect(updated.get("milestoneId") == destination_id and updated.get("title") == "e2e 任务（换迭代）",
           "按编号更新任务应同时返回新迭代和标题")
    events = mcp.call("guanfu_list_events", {"taskId": task_id, "limit": 5})
    expect(any(e.get("eventType") == "milestone.assigned" and e.get("actor") == "e2e-agent"
               for e in (events.get("events") or [])), "改迭代应记录归属流水与操作人")
    unchanged = mcp.call("guanfu_update_task", {"taskId": task_id, "description": "迭代保持原样"})
    expect(unchanged.get("milestoneId") == destination_id, "省略 milestoneId 应保留归属")
    rejected = mcp.call("guanfu_update_task", {
        "taskId": task_id, "milestoneId": "00000000-0000-0000-0000-000000000000", "title": "不应保存",
    })
    persisted = mcp.call("guanfu_get_task", {"taskId": task_id})
    expect(not rejected.get("ok") and persisted.get("milestoneId") == destination_id and
           persisted.get("title") == "e2e 任务（换迭代）", "迭代无效时组合更新不应留下部分改动")
    cleared = mcp.call("guanfu_update_task", {"taskId": task_id, "milestoneId": None})
    expect(cleared.get("id") == task_id and cleared.get("milestoneId") is None,
           "显式传 null 应从迭代摘出")
    restored = mcp.call("guanfu_update_task", {"taskId": task_id, "milestoneId": milestone_id})
    expect(restored.get("milestoneId") == milestone_id, "单传有效 milestoneId 应归入迭代")

    print("\n-- claim / 上下文 / 计划 --")
    claim = mcp.call("guanfu_claim_task", {"taskId": task_id, "agentId": "e2e-agent", "leaseMinutes": 60})
    expect(claim.get("ok"), "claim 应成功")

    context = mcp.call("guanfu_get_context", {"taskId": task_id})
    expect("allowedTransitions" in context, "上下文应带出允许的状态迁移")

    print("\n-- 调度建议（先干哪个）--")
    # 再建一个没被领的活 —— 领掉的那个不算候选
    mcp.call(
        "guanfu_create_task",
        {"projectId": project_id, "title": f"另一个待办 e2e {suffix}", "type": "bug"},
    )

    suggestions = mcp.call("guanfu_get_dispatch_board", {"projectId": project_id})
    board = mcp.call("guanfu_suggest_tasks", {"projectId": project_id})
    expect(
        isinstance(board, dict) and "suggestions" in board,
        f"调度建议应返回带理由的列表（实际：{board}）",
    )
    items = board.get("suggestions") or []
    expect(len(items) > 0, "至少该有一条建议")
    expect(
        all(item.get("reasons") for item in items),
        "每条建议都要有理由 —— agent 得知道为什么是它",
    )

    print("\n-- 调度板（现在什么能干）--")
    board = mcp.call("guanfu_get_dispatch_board", {"projectId": project_id})
    expect(
        isinstance(board, dict) and "ready" in board and "blocked" in board,
        f"调度板应返回三个桶（实际：{board}）",
    )
    expect(
        (board.get("inProgress") or [{}])[0].get("id") == task_id,
        "刚领的活应出现在「有人在干」那一桶",
    )
    expect(
        board.get("readyCount", 0) >= 0 and board.get("blockedCount", 0) >= 0,
        "调度板应给出各桶的总数",
    )

    print("\n-- 项目级规约（人定规矩，agent 读得到）--")
    rest_json(rest, "PUT", f"/api/projects/{project_id}/spec", {
        "purpose": "12月版本要支持账号密码登录",
        "definitionOfDone": "有单测覆盖新增逻辑\n文档里的用法同步更新",
        "testCommand": "dotnet test Guanfu.sln",
    })
    spec = mcp.call("guanfu_get_project_spec", {"projectId": project_id})
    expect(
        isinstance(spec, dict) and spec.get("projectId") == project_id,
        f"agent 应能读到项目规约（实际：{spec}）",
    )
    expect(spec.get("purpose") == "12月版本要支持账号密码登录", "规约里的目标应原样带回")
    expect(
        "有单测覆盖新增逻辑" in (spec.get("definitionOfDone") or []),
        f"DoD 应逐条带给 agent（实际：{spec.get('definitionOfDone')}）",
    )
    ctx_with_spec = mcp.call("guanfu_get_context", {"taskId": task_id})
    expect(
        (ctx_with_spec.get("spec") or {}).get("testCommand") == "dotnet test Guanfu.sln",
        "上下文包里也应带着规约（agent 一次拿全，不用再调一次工具）",
    )

    plan = mcp.call(
        "guanfu_set_plan",
        {
            "taskId": task_id,
            "background": "12月版本要支持账号密码登录",
            "understanding": "新增 /api/login 端点，校验账号密码并签发 token",
            "breakdown": "1) 建 DTO 2) 写鉴权服务 3) 加端点 4) 补单测",
            "acceptanceCriteria": "错误密码返回 401；正确密码返回 token",
            "author": "e2e-agent",
        },
    )
    expect(bool(plan.get("id")), "计划应写入")

    print("\n-- 离线补报（活是过去干的，报上来时给实际发生时间）--")
    happened_at = "2026-11-16T06:30:00Z"
    backfilled = mcp.call(
        "guanfu_post_event",
        {
            "taskId": task_id,
            "message": "网络不通时把登录接口写完了",
            "occurredAt": happened_at,
        },
    )
    expect(bool(backfilled.get("id")), "补报的事件应写进去")
    expect(
        (backfilled.get("occurredAt") or "").startswith("2026-11-16"),
        f"补报要带上实际发生时间（实际：{backfilled.get('occurredAt')}）",
    )
    expect(
        (backfilled.get("createdAt") or "")[:10] != "2026-11-16"
        or (backfilled.get("createdAt") or "") > "2026-11-16T23:00:00Z",
        f"记录时间应是「现在」，不能拿发生时间冒充（实际：{backfilled.get('createdAt')}）",
    )
    future = mcp.call(
        "guanfu_post_event",
        {
            "taskId": task_id,
            "message": "还没发生的事",
            "occurredAt": "2099-01-01T00:00:00Z",
        },
    )
    expect(
        not future.get("ok") and "未来" in (future.get("error") or ""),
        f"未来的时间不该收下（实际：{future}）",
    )

    print("\n-- 交回活 + 交接链 --")
    released = mcp.call(
        "guanfu_release_task",
        {"taskId": task_id, "agentId": "e2e-agent", "reason": "先让另一位熟悉这块的接"},
    )
    expect(released.get("ok"), f"放掉认领应成功（实际：{released}）")

    chain = mcp.call("guanfu_get_handoff_pack", {"taskId": task_id}).get("pack") or {}
    steps = chain.get("handoffChain") or []
    expect(len(steps) >= 1, f"交接链应看得到转手记录（实际：{steps}）")
    expect(
        any(step.get("reason") == "先让另一位熟悉这块的接" for step in steps),
        f"交接链上要带着放手的理由（实际：{steps}）",
    )

    # 放掉之后得能再领回来
    reclaimed = mcp.call("guanfu_claim_task", {"taskId": task_id, "agentId": "e2e-agent-2"})
    expect(reclaimed.get("ok"), f"放掉之后应能再领（实际：{reclaimed}）")
    mcp.call("guanfu_release_task", {"taskId": task_id, "agentId": "e2e-agent-2", "reason": "e2e 收尾"})

    print("\n-- 工作包：我现在该干什么 --")
    # 先领上活 —— 工作包要回答的正是「我手上有什么」
    mcp.call("guanfu_claim_task", {"taskId": task_id, "agentId": "e2e-agent"})
    my_work = mcp.call("guanfu_get_my_work", {"projectId": project_id, "agentId": "e2e-agent"})
    expect(my_work.get("ok"), f"应能取到工作包（实际：{my_work}）")
    work = my_work.get("work") or {}
    expect(
        (work.get("currentTask") or {}).get("id") == task_id,
        f"工作包应带上我正做的活（实际：{work.get('currentTask')}）",
    )
    expect("suggestions" in work, "工作包应带上接下来该做什么的建议")
    expect("spec" in work, "工作包应带上生效的规约")
    print("\n-- 交接包：接手的人一次拿全 --")
    pack_result = mcp.call("guanfu_get_handoff_pack", {"taskId": task_id})
    expect(pack_result.get("ok"), "应能取到交接包")
    handoff_pack = pack_result.get("pack") or {}
    expect(
        handoff_pack.get("task", {}).get("id") == task_id,
        f"交接包应带上任务本身（实际：{handoff_pack.get('task')}）",
    )
    expect(
        (handoff_pack.get("spec") or {}).get("purpose") == "12月版本要支持账号密码登录",
        "交接包要带上生效的规约（接手的人得知道什么算做完）",
    )
    expect(
        handoff_pack.get("handoff") is not None,
        "交接包要说明上一个是谁 / 为什么交出来",
    )
    expect(
        bool(handoff_pack.get("allowedTransitions")),
        "交接包要带上「现在能去哪」（不用再问一次状态机）",
    )

    print("\n-- MCP 端点要凭证（团队部署的第一道门） --")
    no_token = Mcp(args.url, headers={"X-Guanfu-Token": "不对的钥匙"})
    try:
        no_token.initialize()
        denied = False
    except Exception:
        denied = True
    expect(denied, "带错的凭证不该能连上 MCP")

    print("\n-- 批量导入文档 --")
    batch = mcp.call(
        "doc_upload",
        {
            "taskId": task_id,
            "documents": [
                {"fileName": "PRD-需求.md", "content": "# 需求\n登录要账号密码"},
                {"fileName": "接口文档.md", "content": "# 接口\nPOST /api/login"},
                {"fileName": "坏文件.exe", "content": "x"},
            ],
        },
    )
    expect(
        len(batch.get("documents") or []) == 2,
        f"一次传多个文件，两个该进库（实际：{batch.get('documents')}）",
    )
    expect(
        len(batch.get("failures") or []) == 1
        and (batch.get("failures") or [{}])[0].get("fileName") == "坏文件.exe",
        f"不支持的文件类型要单独报出来，别把整批打回（实际：{batch.get('failures')}）",
    )
    expect(
        batch.get("error") and "坏文件.exe" in batch.get("error"),
        "失败原因要摆在明面上（agent 才知道该改哪个）",
    )
    docs = mcp.call("guanfu_get_context", {"taskId": task_id})
    uploaded = docs.get("documents") or []
    expect(
        any(d.get("fileName") == "PRD-需求.md" for d in uploaded),
        "传上去的文档应出现在上下文里（agent 开工时能看到需求）",
    )
    expect(
        all(d.get("kind") for d in uploaded if d.get("fileName") in ("PRD-需求.md", "接口文档.md")),
        "文档类别应按文件名猜出来（各入口共用一套）",
    )

    print("\n-- 推进到 Review --")
    move_to_review(task_id)

    print("\n-- 开评审轮 + 取评审包 --")
    started = mcp.call("guanfu_start_review", {"taskId": task_id, "reviewer": "e2e-agent"})
    round_dto = started.get("round") or {}
    expect(started.get("ok") and len(round_dto.get("items") or []) == 7, "应开出 7 个维度的待办")

    finding_inputs = [
        {"key": f"OBS-{i:02d}", "severity": "medium", "title": f"发现 {i}", "description": "外部报告"}
        for i in range(1, 21)
    ]
    finding_scope = {"taskId": task_id, "round": round_dto["round"]}
    imported = mcp.call("guanfu_import_review_findings", {**finding_scope, "findings": finding_inputs[:12]})
    expect(imported.get("ok") and len(imported["round"]["findingLedger"]["items"]) == 12, "MCP 能批量导入发现项")

    def decide_finding(finding):
        return mcp.call("guanfu_decide_review_finding", {
            **finding_scope, "key": finding["key"], "status": "verified",
            "reason": "已复核", "actor": "e2e-agent", "commitHash": "abc123", "expectedDecisionCount": 0,
        })

    expect(all(decide_finding(f).get("ok") for f in finding_inputs[:8]), "MCP 能逐项裁决")
    retried = mcp.call("guanfu_import_review_findings", {**finding_scope, "findings": finding_inputs})
    reimported_items = ((retried.get("round") or {}).get("findingLedger") or {}).get("items") or []
    expect(len(reimported_items) == 20 and sum(bool(i["decisions"]) for i in reimported_items) == 8,
           "中断后重导保留 8 条裁决并补齐到 20 项")

    pack = (mcp.call("guanfu_get_review_pack", {"taskId": task_id}).get("pack")) or {}
    dimensions = pack.get("dimensions") or []
    expect(len(dimensions) == 7, "评审包应有 7 个维度")
    expect(all(d.get("checklist") for d in dimensions), "每个维度都该有检查清单")
    spec_items = pack.get("specItems") or []
    expect(len(spec_items) > 0, "评审包应带上项目的完成定义（逐条判定）")
    print(f"  变更文件: {pack.get('changedFiles')}")

    print("\n-- 评审分工：维度可以被认领 --")
    claimed = mcp.call(
        "guanfu_claim_review_dimension",
        {"taskId": task_id, "dimension": "security", "agentId": "e2e-reviewer-1"},
    )
    expect(claimed.get("ok"), f"认领维度应成功（实际：{claimed}）")
    expect(
        (claimed.get("item") or {}).get("claimedBy") == "e2e-reviewer-1",
        "认领后要能看到是谁在评",
    )

    second = mcp.call(
        "guanfu_claim_review_dimension",
        {"taskId": task_id, "dimension": "security", "agentId": "e2e-reviewer-2"},
    )
    expect(
        not second.get("ok") and "e2e-reviewer-1" in (second.get("error") or ""),
        f"别人认领的维度不该被抢走（实际：{second}）",
    )

    # 持有者之外的 agent 不能替他交结论
    stolen = mcp.call(
        "guanfu_submit_review",
        {
            "taskId": task_id,
            "dimension": "security",
            "passed": True,
            "reviewer": "e2e-reviewer-2",
        },
    )
    expect(
        not stolen.get("ok") and "e2e-reviewer-1" in (stolen.get("error") or ""),
        f"别人不能替持有者交结论（实际：{stolen}）",
    )

    print("\n-- 逐维度回写（7 条全过） --")
    for dimension in dimensions:
        # 被认领的维度由持有者自己交 —— 分工就是各交各的
        reviewer = "e2e-reviewer-1" if dimension["key"] == "security" else "e2e-agent"
        result = mcp.call(
            "guanfu_submit_review",
            {
                "taskId": task_id,
                "dimension": dimension["key"],
                "passed": True,
                "findings": f"{dimension['key']}: 无问题",
                "evidence": "看了实现与对应单测",
                "reviewer": reviewer,
            },
        )
        expect(result.get("ok"), f"{dimension['key']} 回写应成功（实际：{result}）")

    # 分工的收尾：收尾的人（协调者）要一眼看出谁评了哪条、还差几条
    current = (mcp.call("guanfu_get_review", {"taskId": task_id}).get("round")) or {}
    judgements = current.get("judgements") or []
    expect(len(judgements) == 7, f"评审轮应带着 7 条分工（实际：{judgements}）")
    expect(
        any(j.get("dimension") == "security" and j.get("reviewer") == "e2e-reviewer-1"
            for j in judgements),
        f"分工里该看得见谁评了哪一条（实际：{judgements}）",
    )
    expect(current.get("pendingCount") == 0, "七条都评完了，不该还有待评")
    expect(current.get("failedCount") == 0, "七条都通过，不该有不通过")

    expect(current.get("finishedAt") is None, "七个维度已完成时，仍待处理的发现项会延迟闭轮")
    blocked = mcp.call("guanfu_update_status", {"taskId": task_id, "status": "Done"})
    expect(not blocked.get("ok") and "发现项" in (blocked.get("error") or ""), "待处理发现项拦住任务结项")
    expect(all(decide_finding(f).get("ok") for f in finding_inputs[8:]), "剩余发现项可全部裁决")
    closed = mcp.call("guanfu_get_review", {"taskId": task_id}).get("round") or {}
    expect(bool(closed.get("finishedAt")) and closed.get("verdict") == "Passed", "最后一项裁决后自动闭轮")

    print("\n-- 导出评审报告并生成发版 ZIP --")
    export_scope = {"taskId": task_id, "round": round_dto["round"]}
    exported_html = mcp.call("guanfu_export_review", {**export_scope, "format": "html"})
    exported_json = mcp.call("guanfu_export_review", {**export_scope, "format": "json"})
    exported_markdown = mcp.call("guanfu_export_review", {**export_scope, "format": "markdown"})
    review_html = html.unescape(exported_html.get("content") or "")
    review_markdown = exported_markdown.get("content") or ""
    review_findings = json.loads(exported_json.get("content") or "{}").get("reportFindings") or []
    ledger_items = (closed.get("findingLedger") or {}).get("items") or []
    expect(
        [(f["key"], f["status"]) for f in review_findings]
        == [(i["finding"]["key"], i["status"]) for i in ledger_items]
        and len(review_findings) == 20,
        "MCP JSON 导出的 20 个发现项及状态与台账一致",
    )
    expect(
        "20 个问题 · 0 个待处理" in review_html and "20 个问题 · 0 个待处理" in review_markdown
        and all(key in review_html and key in review_markdown
                for key in ["OBS-01", "OBS-20", "已复核", "abc123"]),
        "MCP HTML 和 Markdown 导出都能看到发现项与裁决",
    )

    scripts = [
        ("deploy", "ddl", "上报统计.sql", "CREATE TABLE release_sample (id int);"),
        ("rollback", "rollback", "回滚统计.sql", "DROP TABLE release_sample;"),
    ]
    steps = []
    for phase, category, title, content in scripts:
        artifact = mcp.call("guanfu_add_artifact", {
            "taskId": task_id, "type": "SqlScript", "title": title, "content": content,
        })
        steps.append({"itemId": artifact["id"], "phase": phase, "target": "验收数据库", "category": category})

    package = rest_json(rest, "POST", f"/api/milestones/{milestone_id}/delivery/packages", {
        "itemIds": [], "release": {"sqlSteps": steps},
    })
    with urllib.request.urlopen(f"{rest}/api/delivery-packages/{package['id']}/download", timeout=30) as response:
        zip_bytes = response.read()
    with zipfile.ZipFile(io.BytesIO(zip_bytes)) as archive:
        manifest = json.loads(archive.read("manifest.json"))
        index = html.unescape(archive.read("index.html").decode())
        task_report = next(t for t in manifest["release"]["tasks"] if t["taskId"] == task_id)
        report = html.unescape(archive.read(task_report["report"]).decode())
        notes = archive.read("发布说明.md").decode()
        expect(
            index.count("<td>OBS-01</td>") == 1 and "20 个问题 · 0 个待处理" in index
            and "已复核" in index and "abc123" in report and "OBS-20" in report,
            "发版总览与包内任务报告都包含台账及裁决",
        )
        release_sql = manifest["release"]["sql"]
        expect(
            [(s["phase"], s["category"]) for s in release_sql] == [(p, c) for p, c, _, _ in scripts]
            and all(s["path"] in archive.namelist() and s["path"] in notes for s in release_sql),
            "发版 ZIP 的 SQL 路径、上线与回滚清单一致",
        )

    print("\n-- 逐条判定完成定义 --")
    for item in spec_items:
        verdict = mcp.call(
            "guanfu_submit_spec_verdict",
            {
                "taskId": task_id,
                "item": item["text"],
                "satisfied": True,
                "note": "对照着看过了",
                "reviewer": "e2e-agent",
            },
        )
        expect(verdict.get("ok"), f"完成定义「{item['text']}」判定应成功（实际：{verdict.get('error')}）")

    current = (mcp.call("guanfu_get_review", {"taskId": task_id}).get("round")) or {}
    expect(current.get("verdict") == "Passed", "当前轮判定应为 Passed")

    # 规约的 DoD 也要一条一条判 —— 没判完不许结项
    spec_items = pack.get("specItems") or []
    expect(len(spec_items) > 0, "评审包应带上项目的完成定义")
    for item in spec_items:
        verdict = mcp.call(
            "guanfu_submit_spec_verdict",
            {"taskId": task_id, "item": item["text"], "satisfied": True,
             "note": "已核对", "reviewer": "e2e-agent"},
        )
        expect(verdict.get("ok"), f"规约条目「{item['text']}」判定应成功（实际：{verdict.get('error')}）")

    done = mcp.call("guanfu_update_status", {"taskId": task_id, "status": "Done", "actor": "e2e-agent"})
    expect(done.get("ok"), "评审全过（含规约逐条判定）后应能结项")

    print("\n-- 里程碑验收 × 完成定义 --")
    ms = mcp.call(
        "guanfu_create_milestone",
        {"projectId": project_id, "name": f"e2e 版本 {suffix}"},
    )
    # 另起一个名字：主线那个 milestone_id 还被 new_task 用着
    accept_milestone_id = (ms.get("milestone") or {}).get("id")
    expect(bool(accept_milestone_id), f"应能建里程碑（实际：{ms}）")

    # 用**独立的活**做这个场景：验收后里程碑里的活状态会被冻住，
    # 拿主线那个任务来验收会连累后面 B 链的用例。
    milestone_task = mcp.call(
        "guanfu_create_task",
        {"projectId": project_id, "title": f"版本里的活 {suffix}", "type": "requirement"},
    )
    milestone_task_id = milestone_task.get("id")
    mcp.call(
        "guanfu_assign_milestone",
        {"taskId": milestone_task_id, "milestoneId": accept_milestone_id},
    )

    move_to_review(milestone_task_id)
    mcp.call("guanfu_start_review", {"taskId": milestone_task_id, "reviewer": "e2e-agent"})
    for dimension in dimensions:
        mcp.call(
            "guanfu_submit_review",
            {
                "taskId": milestone_task_id,
                "dimension": dimension["key"],
                "passed": True,
                "findings": "无问题",
                "evidence": "单测通过",
                "reviewer": "e2e-agent",
            },
        )
    for item in spec_items:
        mcp.call(
            "guanfu_submit_spec_verdict",
            {
                "taskId": milestone_task_id,
                "item": item["text"],
                "satisfied": True,
                "note": "对照着看过了",
                "reviewer": "e2e-agent",
            },
        )
    mcp.call(
        "guanfu_update_status",
        {"taskId": milestone_task_id, "status": "Done", "actor": "e2e-agent"},
    )

    # 活做完了、完成定义也逐条判过了 → 验收该放行
    accepted = rest_json(rest, "POST", f"/api/milestones/{accept_milestone_id}/accept", {})
    expect(
        accepted.get("acceptedAt") is not None,
        f"里程碑验收应通过（实际：{accepted}）",
    )
    denied_move = mcp.call("guanfu_update_task", {"taskId": milestone_task_id, "milestoneId": milestone_id})
    expect(not denied_move.get("ok") and "验收" in (denied_move.get("error") or ""),
           "已验收里程碑中的任务移出时应返回门禁原因")

    history = mcp.call("guanfu_list_reviews", {"taskId": task_id}).get("rounds") or []
    expect(len(history) == 1 and len(history[0].get("items") or []) == 7, "历史应留一轮 7 条")

    # ── B 拦截链路 ────────────────────────────────────────────────────
    section("链路 B：评审没过不许结项")

    print("\n-- 只评 6 个维度就结项 --")
    partial_id = new_task(f"B-{suffix}")
    move_to_review(partial_id)
    mcp.call("guanfu_start_review", {"taskId": partial_id, "reviewer": "e2e-agent"})

    for dimension in DIMENSIONS[:6]:
        mcp.call(
            "guanfu_submit_review",
            {"taskId": partial_id, "dimension": dimension, "passed": True, "reviewer": "e2e-agent"},
        )

    blocked = mcp.call("guanfu_update_status", {"taskId": partial_id, "status": "Done", "actor": "e2e-agent"})
    expect(not blocked.get("ok"), "只评 6 个维度不该能结项")
    expect("待评审" in (blocked.get("error") or ""), "错误信息应指出还有哪个维度没评")

    after = mcp.call("guanfu_get_task", {"taskId": partial_id})
    expect(after.get("status") == "Review", "状态应仍停在 Review")

    print("\n-- 有一个维度不通过就结项 --")
    failed_id = new_task(f"C-{suffix}")
    move_to_review(failed_id)
    mcp.call("guanfu_start_review", {"taskId": failed_id, "reviewer": "e2e-agent"})

    for dimension in DIMENSIONS:
        mcp.call(
            "guanfu_submit_review",
            {
                "taskId": failed_id,
                "dimension": dimension,
                "passed": dimension != "security",
                "findings": "有注入风险" if dimension == "security" else "ok",
                "reviewer": "e2e-agent",
            },
        )

    blocked2 = mcp.call("guanfu_update_status", {"taskId": failed_id, "status": "Done", "actor": "e2e-agent"})
    expect(not blocked2.get("ok"), "有不通过维度不该能结项")
    expect("不通过" in (blocked2.get("error") or ""), "错误信息应指出有不通过的维度")

    # ── C 类型编号 ────────────────────────────────────────────────────
    section("链路 C：类型编号")

    print("\n-- 类型决定编号前缀，各类型独立计数 --")
    keys = {}
    for type_name, title in [("requirement", "需求"), ("bug", "缺陷"), ("optimization", "优化")]:
        created = mcp.call(
            "guanfu_create_task",
            {"projectId": project_id, "title": f"e2e {title}", "type": type_name},
        )
        keys[type_name] = created.get("key")
        print(f"  {type_name}: {created.get('key')}")

    expect(keys.get("requirement", "").startswith("REQ-"), "需求编号应是 REQ- 前缀")
    expect(keys.get("bug", "").startswith("BUG-"), "缺陷编号应是 BUG- 前缀")
    expect(keys.get("optimization", "").startswith("OPT-"), "优化编号应是 OPT- 前缀")

    bugs = mcp.call("guanfu_list_tasks", {"projectId": project_id, "type": "bug"})
    expect(all(t.get("type") == "Bug" for t in (bugs or [])), "按类型过滤应只出缺陷")

    # ── 项目归档：收起来但不是删除 ─────────────────────────────────────
    section("项目归档：收起来但不是删除")

    junk = rest_json(rest, "POST", "/api/projects", {"name": f"e2e 待归档的项目 {suffix}"})
    junk_task = mcp.call("guanfu_create_task", {"projectId": junk["id"], "title": "e2e 归档项目里的活"})
    expect(junk_task.get("projectId") == junk["id"], "归档前：能往项目里建任务")

    # 归档要人工凭证：不带凭证的调用应当 401（agent 没有这个工具，REST 这条路也不留给它）
    archive_url = rest.rstrip("/") + f"/api/projects/{junk['id']}/archive"
    bare_request = urllib.request.Request(
        archive_url,
        data=json.dumps({"archived": True}).encode(),
        headers={"Content-Type": "application/json"},
        method="POST",
    )
    try:
        with urllib.request.urlopen(bare_request, timeout=30) as response:
            bare_status = response.status
    except urllib.error.HTTPError as error:
        bare_status = error.code
    expect(bare_status == 401, "归档项目不带人工凭证应被拒（401）")

    rest_json(rest, "POST", f"/api/projects/{junk['id']}/archive", {"archived": True})

    listed = rest_json(rest, "GET", "/api/projects")
    expect(all(p.get("id") != junk["id"] for p in listed), "归档后：项目列表里不再出现")
    with_archived = rest_json(rest, "GET", "/api/projects?includeArchived=true")
    expect(any(p.get("id") == junk["id"] and p.get("isArchived") for p in with_archived),
           "归档后：显式要归档的才带出来，并标着已归档")
    mcp_projects = mcp.call("guanfu_list_projects", {})
    expect(all(p.get("id") != junk["id"] for p in (mcp_projects or [])), "归档后：agent 列项目也看不到它")
    junk_tasks = mcp.call("guanfu_list_tasks", {"projectId": junk["id"]})
    expect(not junk_tasks, "归档后：里面的任务默认不列出来")

    into_archived = mcp.call("guanfu_create_task", {"projectId": junk["id"], "title": "e2e 悄悄建进来的活"})
    expect(not into_archived.get("ok") and "已归档" in str(into_archived.get("error")),
           "归档后：agent 不能再往里面建任务，并说明原因")

    rest_json(rest, "POST", f"/api/projects/{junk['id']}/archive", {"archived": False})
    restored = rest_json(rest, "GET", f"/api/projects/{junk['id']}")
    expect(restored.get("isArchived") is False, "恢复后：项目又是正常状态")
    still_there = mcp.call("guanfu_get_task", {"taskId": junk_task["id"]})
    expect(still_there.get("id") == junk_task["id"], "归档再恢复：里面的任务原样还在")
    listed_again = rest_json(rest, "GET", "/api/projects")
    expect(any(p.get("id") == junk["id"] for p in listed_again), "恢复后：项目列表里又出现")

    # 收尾：这个项目用不着了，再归档一次，别让它留在后面的链路里
    rest_json(rest, "POST", f"/api/projects/{junk['id']}/archive", {"archived": True})

    # ── 文档挂在迭代版本和项目上：拆任务之前需求文档就有地方放 ──────────
    section("文档挂在迭代版本和项目上")

    shared_doc = mcp.call("doc_upload", {
        "milestoneId": milestone_id, "fileName": "12月需求.md", "content": "# 需求\n\n登录续期要做。",
    })
    expect(shared_doc.get("ok") and shared_doc["documents"][0].get("milestoneId") == milestone_id,
           "doc_upload 能把文档直接挂在迭代版本上")
    project_doc = mcp.call("doc_upload", {
        "projectId": project_id, "fileName": "项目总览.md", "content": "# 总览",
    })
    expect(project_doc.get("ok") and project_doc["documents"][0].get("projectId") == project_id,
           "doc_upload 能把文档直接挂在项目上")

    no_owner = mcp.call("doc_upload", {"fileName": "a.md", "content": "a"})
    expect(not no_owner.get("ok") and "恰好" in str(no_owner.get("error")),
           "doc_upload 归属一个都不给应报错并说明怎么给")
    two_owners = mcp.call("doc_upload", {
        "taskId": task_id, "milestoneId": milestone_id, "fileName": "a.md", "content": "a",
    })
    expect(not two_owners.get("ok"), "doc_upload 归属给了两个应报错")

    context_docs = mcp.call("guanfu_get_context", {"taskId": task_id}).get("documents") or []
    doc_names = [d.get("fileName") for d in context_docs]
    expect("12月需求.md" in doc_names and "项目总览.md" in doc_names,
           "任务上下文里带着所在迭代和项目上挂的文档")
    expect(any(d.get("milestoneId") == milestone_id for d in context_docs),
           "带出来的文档标着自己挂在哪一层")

    iteration_docs = rest_json(rest, "GET", f"/api/milestones/{milestone_id}/documents")
    expect(any(d.get("fileName") == "12月需求.md" for d in iteration_docs),
           "REST 能列出挂在迭代版本上的文档")
    project_docs = rest_json(rest, "GET", f"/api/projects/{project_id}/documents")
    expect(any(d.get("fileName") == "项目总览.md" for d in project_docs),
           "REST 能列出直接挂在项目上的文档")

    # 交付候选池：挂在迭代版本上的文档进池并带着版本名；挂在项目上的不进（不分迭代的不属于某个版本）
    pool = rest_json(rest, "GET", f"/api/milestones/{milestone_id}/delivery/candidates")
    pooled = pool.get("candidates", [])
    expect("12月需求.md" in [c.get("title") for c in pooled]
           and "项目总览.md" not in [c.get("title") for c in pooled],
           "交付候选池收挂在迭代版本上的文档，不收挂在项目上的")
    expect(any(c.get("title") == "12月需求.md" and c.get("milestoneName") == pool.get("milestoneName")
               and c.get("taskKey") == "—" for c in pooled),
           "候选池里挂在迭代版本上的文档带着版本名、不冒充哪个任务的")

    search_hits = rest_json(rest, "GET", f"/api/search?q={urllib.parse.quote('12月需求')}")
    expect(any(d.get("fileName") == "12月需求.md" for d in search_hits.get("documents", [])),
           "搜索能搜到挂在迭代版本上的文档")

    # 拆任务之前任务还不存在：agent 得有一条不靠任务就能列出文档的路
    by_milestone = mcp.call("doc_list", {"milestoneId": milestone_id})
    expect(by_milestone.get("ok") and [d.get("fileName") for d in by_milestone.get("documents", [])] == ["12月需求.md"],
           "doc_list 能按迭代版本列出拆任务前放上去的需求文档")
    by_name = mcp.call("doc_list", {"keyword": "总览"})
    expect(by_name.get("ok") and [d.get("fileName") for d in by_name.get("documents", [])] == ["项目总览.md"],
           "doc_list 不限定归属、按文件名筛时找得到挂在项目上的文档")
    bad_list = mcp.call("doc_list", {"taskId": task_id, "projectId": project_id})
    expect(not bad_list.get("ok") and "恰好" in str(bad_list.get("error")),
           "doc_list 归属给了两个应报错并说明怎么给")

    # ── 文档格式语义 + 迭代级脚本导出目录 ────────────────────────────────
    section("文档格式语义与迭代级脚本导出目录")

    marked = mcp.call("doc_upload", {
        "taskId": task_id,
        "fileName": "格式语义.md",
        "content": "# 需求\n\n正常 ~~已废弃~~ 和 ==要强调==。",
    })
    marked_doc = (marked.get("documents") or [{}])[0]
    marked_text = mcp.call("doc_get_text", {"documentId": marked_doc.get("id")}).get("text", "")
    expect(marked.get("ok") is True and "~~已废弃~~" in marked_text and "==要强调==" in marked_text,
           "doc_upload 入库即格式化：doc_get_text 立刻读到 ~~删除线~~ / ==高亮== 标记")

    with urllib.request.urlopen(f"{rest}/documents/{marked_doc.get('id')}", timeout=10) as response:
        doc_html = html.unescape(response.read().decode())
    expect('class="wb-doc wb-doc-page"' in doc_html and "<mark>" in doc_html and "<s>" in doc_html,
           "独立文档页的正文包在 .wb-doc 里，高亮与删除线按主题样式渲染（不是浏览器默认的亮黄底）")

    export_dir = tempfile.mkdtemp(prefix="wb-e2e-export-")
    custom_dir = tempfile.mkdtemp(prefix="wb-e2e-export-custom-")
    try:
        unauthenticated_status, _ = rest_call(
            rest, "PUT", f"/api/milestones/{milestone_id}/script-export-dir",
            {"scriptExportDir": export_dir}, with_token=False)
        expect(unauthenticated_status == 401,
               "改迭代脚本导出目录不带人工凭证要 401（目录是专用敏感端点）")

        updated_milestone = rest_json(rest, "PUT", f"/api/milestones/{milestone_id}/script-export-dir", {
            "scriptExportDir": export_dir,
        })
        same_dir = (os.path.normcase(os.path.normpath(updated_milestone.get("scriptExportDir") or ""))
                    == os.path.normcase(os.path.normpath(export_dir)))
        expect(same_dir and updated_milestone.get("effectiveScriptExportDir") == updated_milestone.get("scriptExportDir")
               and (updated_milestone.get("defaultScriptExportDir") or "").endswith("12月版本脚本"),
               f"迭代可配脚本导出目录，默认仍是 桌面/<版本名>脚本（{updated_milestone.get('defaultScriptExportDir')}）")

        guard_status, guard_body = rest_call(
            rest, "PUT", f"/api/milestones/{milestone_id}", {"scriptExportDir": custom_dir})
        expect(guard_status == 400 and "script-export-dir" in (guard_body.get("error") or ""),
               "开放的迭代更新接口拒绝直接改脚本导出目录，并指明专用端点")

        export_task = mcp.call("guanfu_create_task", {
            "projectId": project_id, "title": "脚本导出验收", "milestoneId": milestone_id,
        })
        export_task_id = export_task["id"]
        export_artifact = mcp.call("guanfu_add_artifact", {
            "taskId": export_task_id, "title": "发布.sql", "type": "SqlScript", "content": "SELECT 42;",
        })

        with urllib.request.urlopen(f"{rest}/tasks/{export_task_id}", timeout=10) as response:
            task_html = html.unescape(response.read().decode())
        expect(f"?milestone={milestone_id}" in task_html and "wb-crumbs" in task_html,
               "任务详情页有显式面包屑，返回链接指回来源迭代")
        with urllib.request.urlopen(
                f"{rest}/tasks/{export_task_id}?tab=deliver&artifact={export_artifact['id']}", timeout=10) as response:
            deliver_html = html.unescape(response.read().decode())
        expect("脚本导出目录" in deliver_html and "导出到该目录" in deliver_html,
               "脚本产物详情里有导出面板：显示迭代导出目录与导出按钮")

        with urllib.request.urlopen(
                f"{rest}/api/tasks/{export_task_id}/artifacts/{export_artifact['id']}/download", timeout=10) as response:
            dl_status = response.status
            dl_body = response.read()
            export_header = response.headers.get("X-Guanfu-Export-Path") or ""
        exported_path = urllib.parse.unquote(export_header)
        expect(dl_status == 200 and dl_body == b"SELECT 42;",
               "下载端点照常返回脚本原样字节")
        expect(exported_path and os.path.isfile(exported_path) and "发布.sql" in os.listdir(export_dir),
               "脚本类产物走下载端点时按迭代导出目录落盘一份，路径在 X-Guanfu-Export-Path 里")

        status, _ = rest_call(rest, "POST", f"/api/tasks/{export_task_id}/artifacts/{export_artifact['id']}/export",
                              {"directory": custom_dir}, with_token=False)
        expect(status == 401, "导出端点不带人工凭证要 401")
        exported = rest_json(rest, "POST", f"/api/tasks/{export_task_id}/artifacts/{export_artifact['id']}/export",
                             {"directory": custom_dir})
        expect(exported.get("fileName") == "发布.sql"
               and os.path.isfile(exported.get("path", ""))
               and "发布.sql" in os.listdir(custom_dir),
               "导出端点可换一个目录导出（人工凭证放行）")

        loose_task = mcp.call("guanfu_create_task", {"projectId": project_id, "title": "没归迭代的脚本"})
        loose_artifact = mcp.call("guanfu_add_artifact", {
            "taskId": loose_task["id"], "title": "散装.sql", "type": "SqlScript", "content": "SELECT 0;",
        })
        loose_status, loose_body = rest_call(
            rest, "POST", f"/api/tasks/{loose_task['id']}/artifacts/{loose_artifact['id']}/export", {})
        expect(loose_status == 400 and "迭代" in (loose_body.get("error") or ""),
               "没指定目录且任务没归迭代：导出被拒并说明原因")

        cleared_milestone = rest_json(rest, "PUT", f"/api/milestones/{milestone_id}/script-export-dir",
                                      {"clearScriptExportDir": True})
        expect(not cleared_milestone.get("scriptExportDir")
               and (cleared_milestone.get("effectiveScriptExportDir") or "").endswith("12月版本脚本"),
               "清空偏好后生效目录回到默认（桌面/<迭代名>脚本）")
    finally:
        shutil.rmtree(export_dir, ignore_errors=True)
        shutil.rmtree(custom_dir, ignore_errors=True)

    # ── 产物与文档的废弃：收起来不是删除 ─────────────────────────────────
    # 传错了的产物、过期的需求文档以前没有下架的通道 —— 不处理的话后面的 agent
    # 会把它们当成「这个活已有的产出 / 现在要做的需求」。删除又太重，所以是收起来。
    section("产物与文档的废弃：收起来不是删除")

    deprecate_task = mcp.call("guanfu_create_task", {"projectId": project_id, "title": "e2e 登记错了的活"})
    deprecate_id = deprecate_task["id"]
    wrong = mcp.call("guanfu_add_artifact", {
        "taskId": deprecate_id, "title": "传错版本的计划", "type": "Plan", "content": "# 第一版",
    })
    right = mcp.call("guanfu_add_artifact", {
        "taskId": deprecate_id, "title": "建表.sql", "type": "SqlScript", "content": "CREATE TABLE t(id int);",
    })

    gone = mcp.call("guanfu_deprecate_artifact", {
        "taskId": deprecate_id, "artifactId": wrong["id"], "reason": "传错了版本",
    })
    expect(gone.get("ok") is True and (gone.get("artifact") or {}).get("isDeprecated") is True,
           "guanfu_deprecate_artifact 把产物收起来并带回标记")
    expect((gone.get("artifact") or {}).get("deprecatedReason") == "传错了版本",
           "废弃的原因跟着产物带回来")

    def context_artifact_ids() -> list:
        return [a.get("id") for a in mcp.call("guanfu_get_context", {"taskId": deprecate_id}).get("artifacts") or []]

    expect(context_artifact_ids() == [right["id"]], "废弃后：上下文包里不再带那条产物")

    # 不是删除：按 id 照读得到，带着已废弃的标记
    fetched = mcp.call("guanfu_get_artifact", {"taskId": deprecate_id, "artifactId": wrong["id"]})
    expect(fetched.get("artifact", {}).get("isDeprecated") is True
           and "第一版" in fetched.get("artifact", {}).get("content", ""),
           "不是删除：按 id 照读得到正文，带着已废弃的标记")
    gone_status, gone_name, gone_body = download(f"/api/tasks/{deprecate_id}/artifacts/{wrong['id']}/download")
    expect(gone_status == 200 and urllib.parse.quote("传错版本的计划.md") in gone_name
           and gone_body == "# 第一版".encode("utf-8"),
           "收起来的产物照样能下载（收起来不是删）")

    # 废弃了就是「这条不算了」：同标题重传新建一条，不能悄悄改到收起来的那条上
    again = mcp.call("guanfu_add_artifact", {
        "taskId": deprecate_id, "title": "传错版本的计划", "type": "Plan", "content": "# 第二版",
    })
    expect(again.get("id") != wrong["id"], "同标题重传新建一条，不改到已废弃的那条上")
    expect("第一版" in mcp.call("guanfu_get_artifact", {"taskId": deprecate_id, "artifactId": wrong["id"]})
           .get("artifact", {}).get("content", ""),
           "已废弃的那条原样还在")

    ledger = mcp.call("guanfu_list_events", {"taskId": deprecate_id, "limit": 20})
    ledger_types = [e.get("eventType") for e in ledger.get("events") or []]
    expect("artifact.deprecated" in ledger_types, "废弃在任务流水里留一笔（事件类型固定）")

    missing_artifact = mcp.call("guanfu_deprecate_artifact", {
        "taskId": deprecate_id, "artifactId": "11111111-1111-4111-8111-111111111111",
    })
    expect(missing_artifact.get("ok") is False and missing_artifact.get("error"),
           "废弃一个不存在的产物：ok=false 并说明原因，不抛异常")

    # REST 那条路（界面上点的就是它背后的服务）：正文可以不带
    rest_json(rest, "POST", f"/api/tasks/{deprecate_id}/artifacts/{right['id']}/deprecate")
    expect(context_artifact_ids() == [again["id"]], "REST 也能把产物收起来（正文可以不带）")
    rest_json(rest, "POST", f"/api/tasks/{deprecate_id}/artifacts/{right['id']}/restore", {"reason": "又算数了"})
    expect(set(context_artifact_ids()) == {right["id"], again["id"]}, "REST 恢复之后上下文包里又带它")

    # 文档：挂在任务上的
    stale_doc = mcp.call("doc_upload", {"taskId": deprecate_id, "fileName": "旧需求.md", "content": "# 旧需求"})
    keep_doc = mcp.call("doc_upload", {"taskId": deprecate_id, "fileName": "新需求.md", "content": "# 新需求"})
    stale_doc_id = stale_doc["document"]["id"]
    gone_doc = mcp.call("doc_deprecate", {"documentId": stale_doc_id, "reason": "需求换了版本"})
    expect(gone_doc.get("ok") is True and gone_doc.get("document", {}).get("isDeprecated") is True,
           "doc_deprecate 把文档收起来并带回标记")

    def doc_names(result: dict) -> set:
        return {d.get("fileName") for d in result.get("documents") or []}

    expect(doc_names(mcp.call("doc_list", {"taskId": deprecate_id})) == {"新需求.md"},
           "doc_list 默认不带已废弃的文档")
    expect(doc_names(mcp.call("guanfu_doc_list", {"taskId": deprecate_id, "includeDeprecated": True}))
           == {"新需求.md", "旧需求.md"}, "显式要 includeDeprecated 才带，别名工具同一个口径")
    expect(doc_names(mcp.call("doc_list", {"taskId": deprecate_id, "keyword": "旧需求"})) == set(),
           "按文件名列也不带已废弃的")
    expect(not any(d.get("id") == stale_doc_id for d in mcp.call("guanfu_get_context", {"taskId": deprecate_id})
                   .get("documents") or []),
           "上下文包不带已废弃的文档")
    expect("旧需求" in mcp.call("doc_get_text", {"documentId": stale_doc_id}).get("text", ""),
           "不是删除：已废弃的文档按 id 照读得到")
    search_hits = rest_json(rest, "GET", f"/api/search?q={urllib.parse.quote('旧需求')}")
    expect(not any(d.get("fileName") == "旧需求.md" for d in search_hits.get("documents", [])),
           "全局搜索搜不到已废弃的文档")

    rest_docs = rest_json(rest, "GET", f"/api/tasks/{deprecate_id}/documents")
    expect({d.get("fileName") for d in rest_docs} == {"新需求.md"}, "REST 列文档默认不带已废弃的")
    rest_docs = rest_json(rest, "GET", f"/api/tasks/{deprecate_id}/documents?includeDeprecated=true")
    expect({d.get("fileName") for d in rest_docs} == {"新需求.md", "旧需求.md"},
           "REST 列文档显式要 includeDeprecated 才带")

    missing_doc = mcp.call("guanfu_doc_restore", {"documentId": "11111111-1111-4111-8111-111111111111"})
    expect(missing_doc.get("ok") is False and missing_doc.get("error"),
           "恢复一个不存在的文档：ok=false 并说明原因，不抛异常")

    # 文档：挂在迭代版本上的 —— 不进迭代页的文档列表，也不进交付候选池
    stale_shared = mcp.call("doc_upload", {
        "milestoneId": milestone_id, "fileName": "过期接口.md", "content": "# 旧接口",
    })
    mcp.call("doc_deprecate", {"documentId": stale_shared["document"]["id"]})
    iteration_docs = rest_json(rest, "GET", f"/api/milestones/{milestone_id}/documents")
    expect(all(d.get("fileName") != "过期接口.md" for d in iteration_docs),
           "迭代版本的文档列表不带已废弃的")
    pool = rest_json(rest, "GET", f"/api/milestones/{milestone_id}/delivery/candidates")
    expect(all(c.get("title") != "过期接口.md" for c in pool.get("candidates", [])),
           "交付候选池不带已废弃的文档")

    back_doc = rest_json(rest, "POST", f"/api/documents/{stale_doc_id}/restore")
    expect(back_doc.get("isDeprecated") is False and back_doc.get("deprecatedBy") is None,
           "REST 恢复文档：标记清掉")
    expect(doc_names(mcp.call("doc_list", {"taskId": deprecate_id})) == {"新需求.md", "旧需求.md"},
           "恢复之后 doc_list 又带着它")
    back_artifact = mcp.call("guanfu_restore_artifact", {"taskId": deprecate_id, "artifactId": wrong["id"]})
    expect(back_artifact.get("ok") is True and back_artifact["artifact"]["isDeprecated"] is False,
           "guanfu_restore_artifact 把它放回来")
    expect(set(context_artifact_ids()) == {right["id"], again["id"], wrong["id"]},
           "恢复之后上下文包里三条都在")

    section("跨轮发现项复核")
    recheck = mcp.call("guanfu_create_task", {"projectId": project_id, "title": "跨轮复核验收"})
    recheck_id = recheck["id"]
    move_to_review(recheck_id)
    first = mcp.call("guanfu_start_review", {"taskId": recheck_id})["round"]
    entries = finding_inputs[:2]
    mcp.call("guanfu_import_review_findings", {"taskId": recheck_id, "round": first["round"], "findings": entries})
    for entry in entries:
        mcp.call("guanfu_decide_review_finding", {"taskId": recheck_id, "round": first["round"],
            "key": entry["key"], "status": "verified", "reason": "首轮已检查"})
    second = mcp.call("guanfu_start_review", {"taskId": recheck_id})["round"]
    inherited = second["findingLedger"]["items"]
    expect(len(inherited) == 2 and all(i.get("sourceRound") == first["round"] and
        i["status"] == "open" and not i["decisions"] for i in inherited),
        "新轮自动带入旧发现项并逐项待复核")
    retried = mcp.call("guanfu_import_review_findings", {"taskId": recheck_id,
        "round": second["round"], "findings": entries[:1]})
    expect(len(retried["round"]["findingLedger"]["items"]) == 2,
        "新报告漏写旧问题时待复核清单仍保留它")
    report = mcp.call("guanfu_export_review", {"taskId": recheck_id, "format": "json"})
    expect(all(i.get("sourceRound") == first["round"] for i in json.loads(report["content"])["reportFindings"]),
        "MCP 导出保留跨轮来源")

    section("项目记忆：agent 提议、人裁决、版本留痕")
    check_project_memory(rest, mcp, suffix)
    check_memory_sources(rest, mcp, suffix)
    check_memory_observation(rest, mcp, suffix)
    check_memory_package(rest, mcp, suffix)

    section("本地分支守卫")
    check_local_branch_guard(rest, mcp)

    section("结果")
    if FAILURES:
        print(f"❌ 失败 {len(FAILURES)} 项:")
        for failure in FAILURES:
            print(f"  - {failure}")
        return 1

    print("✅ 全部通过")
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except Exception as error:  # noqa: BLE001
        print(f"❌ e2e 执行异常: {error}")
        sys.exit(2)
