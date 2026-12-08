#!/usr/bin/env python3
"""链路 D：数据库写入审批、审计、团队身份与交付门禁。"""
from __future__ import annotations

import argparse
import html
import json
import os
import re
import select
import shutil
import socket
import sys
import tempfile
import time
import urllib.error
import urllib.request

from mcp_e2e import Mcp, expect, section, rest_json, FAILURES, make_temp_repo

def create_fixture_connection(rest: str, project_id: str, server: str = "127.0.0.1,1") -> dict:
    """只在临时服务登记测试用的回环连接。"""
    return rest_json(rest, "POST", f"/api/projects/{project_id}/db-connections", {
        "name": "数据库审批测试",
        "server": server,
        "database": "guanfu_test",
        "userId": "test-user",
        "password": "test-password",
    })


def rest_status(
    rest: str,
    method: str,
    path: str,
    body: dict | None = None,
    with_token: bool = True,
) -> tuple[int, str]:
    """返回 (HTTP 状态码, 响应正文)。敏感端点没凭证时是 401 —— 这里要看得见。"""
    data = json.dumps(body).encode() if body is not None else None
    headers = {"Content-Type": "application/json"}

    token = os.environ.get("WB_HUMAN_TOKEN", "") if with_token else ""
    if token:
        headers["X-Guanfu-Human-Token"] = token

    request = urllib.request.Request(
        rest.rstrip("/") + path, data=data, headers=headers, method=method
    )
    try:
        with urllib.request.urlopen(request, timeout=30) as response:
            return response.status, response.read().decode()
    except urllib.error.HTTPError as error:
        return error.code, error.read().decode()


def rest_bytes(rest: str, path: str, cookie: str | None = None) -> tuple[int, bytes]:
    """取二进制内容（下载 zip 用 —— 按文本解会炸）。"""
    request = urllib.request.Request(rest.rstrip("/") + path, method="GET")
    if cookie:
        request.add_header("Cookie", cookie.split(";")[0])

    try:
        with urllib.request.urlopen(request, timeout=30) as response:
            return response.status, response.read()
    except urllib.error.HTTPError as error:
        return error.code, error.read()


def rest_login(rest: str, user_name: str, password: str) -> tuple[int, str, str | None]:
    """登录并拿会话 Cookie。返回 (状态码, 正文, Cookie 头)。"""
    data = json.dumps({"userName": user_name, "password": password}).encode()
    request = urllib.request.Request(
        rest.rstrip("/") + "/api/auth/login",
        data=data,
        headers={"Content-Type": "application/json"},
        method="POST",
    )

    try:
        with urllib.request.urlopen(request, timeout=30) as response:
            return response.status, response.read().decode(), response.headers.get("Set-Cookie")
    except urllib.error.HTTPError as error:
        return error.code, error.read().decode(), None


def rest_with_cookie(
    rest: str,
    method: str,
    path: str,
    cookie: str | None,
    body: dict | None = None,
) -> tuple[int, str]:
    """带会话 Cookie 发一个请求（不带人工凭证）。"""
    data = json.dumps(body).encode() if body is not None else None
    headers = {"Content-Type": "application/json"}

    if cookie:
        headers["Cookie"] = cookie.split(";")[0]

    request = urllib.request.Request(
        rest.rstrip("/") + path, data=data, headers=headers, method=method
    )

    try:
        with urllib.request.urlopen(request, timeout=30) as response:
            return response.status, response.read().decode()
    except urllib.error.HTTPError as error:
        return error.code, error.read().decode()


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--url", default="http://127.0.0.1:5191")
    parser.add_argument("--rest", default=None, help="REST 根地址，默认与 --url 相同")
    args = parser.parse_args()

    rest = args.rest or args.url
    # 客户端在连接头上表明自己是谁 —— 真实客户端（Claude Code 等）不会给
    # 工具显式传 callerId，审计要能从连接头认出「谁调的」。
    mcp = Mcp(args.url, headers={"X-Guanfu-Agent": "e2e-agent"})
    mcp.initialize()

    suffix = str(int(time.time()))[-6:]
    project_id = rest_json(rest, "POST", "/api/projects", {"name": f"审批门禁 e2e {suffix}"})["id"]
    other_project_id = rest_json(rest, "POST", "/api/projects", {"name": f"别的项目 {suffix}"})["id"]

    section("项目插件须由人启用")
    task_id = rest_json(rest, "POST", f"/api/projects/{project_id}/tasks", {"title": "插件启用门禁"})["id"]
    denied = mcp.call("guanfu_run_plugin_tool", {
        "taskId": task_id, "pluginId": "release-check", "toolId": "check",
    })
    expect(denied.get("ok") is False and "启用授权" in denied.get("error", ""),
           "从 MCP 调用未启用插件被拒")
    listed = mcp.call("guanfu_list_plugin_tools", {"projectId": project_id})
    expect(listed.get("ok") is True and listed.get("tools") == [], "项目工具清单只包含已启用工具")

    with socket.socket() as database:
        database.bind(("127.0.0.1", 0))
        database.listen()
        server = f"127.0.0.1,{database.getsockname()[1]}"
        connection = create_fixture_connection(rest, project_id, server)
        create_fixture_connection(rest, other_project_id, server)
        sql = "UPDATE dbo.E2EProbe SET Id = 1"

        def request_write(statement: str, **arguments) -> dict:
            return mcp.call("db_execute", {
                "projectId": project_id, "sql": statement,
                "callerId": "e2e-agent", **arguments,
            })

        print("\n-- 数据库写入须取得相应审批 --")
        rest_json(rest, "POST", f"/api/db-connections/{connection['id']}/rules", {
            "tableName": "E2EProtected", "writeForbidden": True,
        })
        denied = request_write("UPDATE dbo.E2EProtected SET Id = 1")
        expect(not denied.get("ok") and "禁止写" in (denied.get("error") or ""), "禁写表直接拒绝")
        expect(not rest_json(rest, "GET", f"/api/approvals?projectId={project_id}"), "禁写不创建审批")

        started = time.monotonic()
        pending = request_write(sql)
        expect(time.monotonic() - started < 10, "需审批的首调在客户端超时前返回")
        approval_id = pending.get("approvalId")
        expect(bool(approval_id) and pending.get("approvalStatus") == "Pending", "未批准时 SQL 只创建待审审批")
        status, _ = rest_status(rest, "POST", f"/api/approvals/{approval_id}/decide",
                                {"approve": True, "decidedBy": "e2e-human"})
        expect(status == 200, "人工可以批准数据库写入")
        modified = request_write("UPDATE dbo.E2EProbe SET Id = 2", approvalId=approval_id)
        expect(not modified.get("ok") and "不一致" in (modified.get("error") or ""), "审批不能换 SQL 使用")
        crossed = request_write(sql, projectId=other_project_id, approvalId=approval_id)
        expect(not crossed.get("ok"), "审批不能换项目使用")
        retained = mcp.call("guanfu_get_approval", {"approvalId": approval_id})
        expect(retained.get("status") == "Approved", "拒绝的请求没有消费审批")

        status, _ = rest_status(rest, "POST", f"/api/approvals/{approval_id}/revoke", {"reason": "撤销测试"})
        expect(status == 200, "人工可以撤销未执行的数据库写入审批")
        revoked = request_write(sql, approvalId=approval_id)
        expect(not revoked.get("ok") and revoked.get("approvalStatus") == "Rejected", "已撤销的审批不能执行")

        # ── D9.1 写操作可以选库 ──────────────────────────────────────────
        # 2026-12-08 外部实测：db_query 能选库，db_execute 却锁死在默认连接上 ——
        # 双库的活（SIT / UAT）第二个库完全写不了，会话级授权也只对默认库生效。
        print("\n-- D9.1 写操作可以选库，审批单绑的是所选的连接 --")
        sit = rest_json(rest, "POST", f"/api/projects/{project_id}/db-connections", {
            "name": "第二库", "server": server, "database": "sit",
            "userId": "test-user", "password": "test-password", "isDefault": False,
        })
        rows = rest_json(rest, "GET", f"/api/projects/{project_id}/db-connections")
        expect(next(r for r in rows if r["id"] == sit["id"])["isDefault"] is False,
               "第二个库登记上了，而且不是默认")

        by_name = request_write(sql, connectionName="第二库")
        expect(bool(by_name.get("approvalId")) and by_name.get("approvalStatus") == "Pending",
               "指明连接名也能发起写操作审批")
        detail = mcp.call("guanfu_get_approval", {"approvalId": by_name["approvalId"]})
        expect(sit["id"] in (detail.get("payload") or "")
               and f"/sit 执行写操作" in (detail.get("summary") or ""),
               "审批单绑的是所选的连接（摘要上写的是第二个库）")

        status, _ = rest_status(rest, "POST", f"/api/approvals/{by_name['approvalId']}/decide",
                                {"approve": True, "decidedBy": "e2e-human"})
        expect(status == 200, "可以批准指定了连接的写操作")
        wrong_target = request_write(sql, approvalId=by_name["approvalId"])
        expect(not wrong_target.get("ok") and "不是审批时绑定的连接" in (wrong_target.get("error") or ""),
               "不带连接续跑取的是默认库：与审批时绑的不是同一个，拒")
        retained = mcp.call("guanfu_get_approval", {"approvalId": by_name["approvalId"]})
        expect(retained.get("status") == "Approved", "换连接续跑不消费审批")
        status, _ = rest_status(rest, "POST", f"/api/approvals/{by_name['approvalId']}/revoke",
                                {"reason": "选库测试收尾"})
        expect(status == 200, "撤销得了指定了连接的审批")

        missing_target = request_write(sql, connectionName="没有这个库")
        expect(not missing_target.get("ok") and "找不到连接" in (missing_target.get("error") or ""),
               "选不到的连接明说，不落到默认库上")
        name_as_caller = request_write(sql, callerId="第二库")
        expect(not name_as_caller.get("ok") and "connectionName" in (name_as_caller.get("error") or ""),
               "把连接名误填进 callerId：拒，不悄悄写到默认库")

        # ── 换默认连接要人工在场 ────────────────────────────────────────
        print("\n-- 换默认数据库连接：没凭证 401，有凭证才换得了 --")
        switch_path = f"/api/projects/{project_id}/db-connections/{sit['id']}/default"
        status, _ = rest_status(rest, "POST", switch_path, {}, with_token=False)
        expect(status == 401, "换默认数据库连接没凭证是 401")
        rows = rest_json(rest, "GET", f"/api/projects/{project_id}/db-connections")
        expect(next(r for r in rows if r["id"] == sit["id"])["isDefault"] is False,
               "没凭证时默认连接没被换掉")
        status, _ = rest_status(rest, "POST", switch_path, {})
        expect(status == 200, "有凭证可以把第二个库设为默认")
        rows = rest_json(rest, "GET", f"/api/projects/{project_id}/db-connections")
        expect([r["id"] for r in rows if r["isDefault"]] == [sit["id"]], "换完之后只有一个默认，就是它")
        after = request_write(sql)
        after_detail = mcp.call("guanfu_get_approval", {"approvalId": after["approvalId"]})
        expect(sit["id"] in (after_detail.get("payload") or ""), "不指明连接的写跟着新的默认库走")
        rest_json(rest, "POST", f"/api/approvals/{after['approvalId']}/revoke", {"reason": "选库测试收尾"})
        # 换回去：后面的链路还按原来的默认连接走
        rest_json(rest, "POST", f"/api/projects/{project_id}/db-connections/{connection['id']}/default")
        rows = rest_json(rest, "GET", f"/api/projects/{project_id}/db-connections")
        expect([r["id"] for r in rows if r["isDefault"]] == [connection["id"]], "默认连接换得回去")

        # ── D17 会话级写授权 ───────────────────────────────────────────
        # 人批一次的时候勾「授权本会话」，同一个 agent 会话里的同类写
        # 就不用再来回等人点头了。换个会话照样要批。
        print("\n-- D17 人批一次，同会话的写免逐条审批 --")
        repo = make_temp_repo("grant")
        if repo is None:
            print("  ⚠ git 不可用，跳过会话级授权场景")
        else:
            grant_project = rest_json(rest, "POST", "/api/projects", {
                "name": f"会话授权 e2e {suffix}", "repoPath": repo,
            })
            grant_project_id = grant_project["id"]

            # 单独一个假库端口：授权生效的写会真的去连它，
            # 连上就说明「走了执行路径」，而不是又变成一条待审单。
            with socket.socket() as grant_database:
                grant_database.bind(("127.0.0.1", 0))
                grant_database.listen()
                grant_server = f"127.0.0.1,{grant_database.getsockname()[1]}"
                grant_connection = create_fixture_connection(rest, grant_project_id, grant_server)

                bound = Mcp(args.url)
                bound.initialize()
                bound_session = bound.call("guanfu_bind_session", {"repoPath": repo, "agentId": "grant-agent"})
                expect(bool(bound_session.get("ok")), "会话绑定成功（授权要挂在会话上）")
                session_id = (bound_session.get("session") or {}).get("id")

                def grant_write(statement: str, **arguments) -> dict:
                    return bound.call("db_execute", {
                        "sql": statement, "callerId": "grant-agent", **arguments,
                    })

                first = grant_write("UPDATE dbo.GrantProbe SET Id = 1")
                expect(
                    first.get("approvalStatus") == "Pending" and bool(first.get("approvalId")),
                    "会话里的第一次写仍要等人批",
                )
                grant_approval_id = first.get("approvalId")

                # 人批准，并且勾上「授权本会话」
                status, body = rest_status(rest, "POST", f"/api/approvals/{grant_approval_id}/decide", {
                    "approve": True, "decidedBy": "e2e-human", "grantSessionWrites": True,
                })
                expect(status == 200, "人批的时候可以勾上会话授权")
                try:
                    grant_note = json.loads(body).get("sessionGrantNote") or ""
                except Exception:
                    grant_note = ""
                expect("已授权" in grant_note, f"批准后应给出会话授权（实际：{grant_note}）")

                grants = rest_json(rest, "GET", f"/api/session-grants?projectId={grant_project_id}")
                expect(len(grants) == 1, f"应有一条会话授权（实际：{len(grants)} 条）")
                expect(
                    grants[0].get("sessionId") == session_id,
                    "授权应挂在刚才那个会话上",
                )

                # 同会话的第二条写：不再等审批，直接去执行
                second = grant_write("UPDATE dbo.GrantProbe SET Id = 2")
                expect(
                    second.get("approvalStatus") != "Pending",
                    "同会话的写有了授权就不该再等审批",
                )
                pending_after = rest_json(rest, "GET", f"/api/approvals?projectId={grant_project_id}&status=Pending")
                expect(not pending_after, "授权生效后不该再产生新的待审单")

                # 「SQL 真的落库」这条只能验到「真的去连库执行了」——
                # e2e 用的是假端口，没有真 SQL Server。
                connected, _, _ = select.select([grant_database], [], [], 2)
                expect(bool(connected), "授权下的写该真的去连库执行")

                # 界面上看得见、也收得回：勾选框写着「可撤销」，就得真有这个入口
                with urllib.request.urlopen(f"{rest}/approvals?tab=grants", timeout=10) as response:
                    grants_page = html.unescape(response.read().decode())
                grant_row = f'id="grant-{grants[0]["id"]}"'
                expect(grant_row in grants_page and "写授权" in grants_page,
                       "审批页的「写授权」页签列得出这张授权")
                with urllib.request.urlopen(
                    f"{rest}/approvals?tab=grants&grant={grants[0]['id']}", timeout=10
                ) as response:
                    focused_page = html.unescape(response.read().decode())
                # 只认「这一行带着描边类」，不认属性的先后 —— 调一下标记顺序不该让端到端变红。
                focused_row = re.search(
                    r'<tr[^>]*\bid="grant-' + re.escape(grants[0]["id"]) + r'"[^>]*>',
                    focused_page,
                )
                expect(
                    focused_row is not None and 'class="wb-approval-focus"' in focused_row.group(0),
                    "带授权号的深链落到「写授权」页签并描出那一张",
                )

                # 换个会话：照样要批（同一个仓库，但另一个 agent 会话）
                other_bound = Mcp(args.url)
                other_bound.initialize()
                other_session = other_bound.call(
                    "guanfu_bind_session", {"repoPath": repo, "agentId": "other-agent"}
                )
                expect(bool(other_session.get("ok")), "另一个会话绑定成功")
                other_write = other_bound.call("db_execute", {
                    "sql": "UPDATE dbo.GrantProbe SET Id = 3", "callerId": "other-agent",
                })
                expect(
                    other_write.get("approvalStatus") == "Pending",
                    "换会话仍然要重新审批",
                )

                # 撤销授权：立刻回到逐条审批
                revoke_status, _ = rest_status(
                    rest, "POST", f"/api/session-grants/{grants[0]['id']}/revoke", {"revokedBy": "e2e-human"}
                )
                expect(revoke_status == 200, "人可以撤销会话授权")

                after_revoke = grant_write("UPDATE dbo.GrantProbe SET Id = 4")
                expect(
                    after_revoke.get("approvalStatus") == "Pending",
                    "撤销授权后应回到逐条审批",
                )

                # 每条执行都留审计
                grant_audit = mcp.call(
                    "guanfu_list_audit", {"projectId": grant_project_id, "limit": 200}
                )
                write_rows = [a for a in (grant_audit or []) if a.get("toolName") == "db_execute"]
                expect(len(write_rows) > 0, "会话授权下的写也要留审计")

                # 账要追得到授权：按授权执行的那一次写，记的是授权号，不是来源审批
                # （人批的是另一条 SQL，挂到那条审批上就成了「一条审批执行了很多次」）
                grant_rows = [
                    a for a in write_rows
                    if (a.get("resultSummary") or "").startswith("按会话级授权执行")
                ]
                expect(len(grant_rows) == 1, f"按授权执行的写应留一条审计（实际：{len(grant_rows)} 条）")
                if grant_rows:
                    expect(
                        grant_rows[0].get("sessionWriteGrantId") == grants[0]["id"]
                        and not grant_rows[0].get("approvalId"),
                        "按授权执行的写记的是授权号而不是来源审批",
                    )

                # 数据库调用记录里也追得到
                calls = rest_json(rest, "GET", f"/api/db-calls?projectId={grant_project_id}&limit=200")
                call_rows = calls.get("rows") if isinstance(calls, dict) else calls
                granted_calls = [c for c in (call_rows or []) if c.get("sessionWriteGrantId")]
                expect(len(granted_calls) == 1, "数据库调用记录里也记着是按哪张授权执行的")

                # ── D17.1 新版协议的客户端：会话靠参数 sessionId 带 ──────────
                # 2026-07-28 起的协议没有会话头，Claude Code 这类客户端只能把 session.id 当参数带着。
                # 这条路上审批单得记着会话，人批的时候才勾得了「授权本会话」。
                print("\n-- D17.1 只带参数 sessionId 的会话，同样用得上会话授权 --")

                def stateless(tool: str) -> Mcp:
                    return Mcp(args.url, headers={
                        "MCP-Protocol-Version": "2026-07-28", "Mcp-Method": "tools/call", "Mcp-Name": tool,
                    })

                no_session = stateless("db_execute").call("db_execute", {
                    "sql": "UPDATE dbo.GrantProbe SET Id = 20", "callerId": "argument-agent",
                    "projectId": grant_project_id,
                })
                expect(no_session.get("approvalStatus") == "Pending" and bool(no_session.get("approvalId")),
                       "不带会话的写（显式传项目）照样产生待审单")
                pending_rows = rest_json(
                    rest, "GET", f"/api/approvals?projectId={grant_project_id}&status=Pending"
                )
                bare = next((a for a in pending_rows if a.get("id") == no_session.get("approvalId")), {})
                expect(bare.get("sessionId") is None and bare.get("canGrantSessionWrites") is False,
                       "没带会话的审批单给不出会话授权")

                bound_by_argument = stateless("guanfu_bind_session").call(
                    "guanfu_bind_session", {"repoPath": repo, "agentId": "argument-agent"}
                )
                argument_session = (bound_by_argument.get("session") or {}).get("id")
                expect(bound_by_argument.get("ok") is True and bool(argument_session),
                       "新版协议的客户端绑定成功，拿到 session.id")

                def write_by_argument(statement: str) -> dict:
                    # 没有会话头、不传 projectId —— 只带参数 sessionId
                    return stateless("db_execute").call("db_execute", {
                        "sql": statement, "callerId": "argument-agent", "sessionId": argument_session,
                    })

                first_by_argument = write_by_argument("UPDATE dbo.GrantProbe SET Id = 21")
                expect(first_by_argument.get("approvalStatus") == "Pending"
                       and bool(first_by_argument.get("approvalId")),
                       "只带参数 sessionId 的写仍要等人批")
                pending_rows = rest_json(
                    rest, "GET", f"/api/approvals?projectId={grant_project_id}&status=Pending"
                )
                argument_approval = next(
                    (a for a in pending_rows if a.get("id") == first_by_argument.get("approvalId")), {}
                )
                expect(argument_approval.get("sessionId") == argument_session
                       and argument_approval.get("canGrantSessionWrites") is True,
                       "审批单记着这个会话，审批页才给得出「授权本会话」")

                argument_status, argument_body = rest_status(
                    rest, "POST", f"/api/approvals/{first_by_argument['approvalId']}/decide",
                    {"approve": True, "decidedBy": "e2e-human", "grantSessionWrites": True},
                )
                try:
                    argument_note = json.loads(argument_body).get("sessionGrantNote") or ""
                except Exception:
                    argument_note = ""
                expect(argument_status == 200 and "已授权" in argument_note,
                       f"只带参数 sessionId 的会话也能给出会话授权（实际：{argument_note}）")

                second_by_argument = write_by_argument("UPDATE dbo.GrantProbe SET Id = 22")
                expect(second_by_argument.get("approvalStatus") != "Pending",
                       "带参数 sessionId 的后续写不再等审批")
                argument_grants = rest_json(
                    rest, "GET", f"/api/session-grants?projectId={grant_project_id}&includeInactive=true"
                )
                expect(
                    any(g.get("sessionId") == argument_session and g.get("isActive") for g in argument_grants),
                    "会话授权挂在带参数的那条会话上",
                )

        # ── D18 规约与验收走人签字的通道：不批就不生效 ──────────────────
        # agent 只能发起；人签字之后带同一个审批号续跑才生效。
        # 跟数据库写入同一个道理：单测测不到「真正的闸门语义」，只能在这儿守。
        print("\n-- D18 规约与验收：agent 只能发起，不批不生效 --")
        spec_args = {
            "projectId": project_id, "purpose": "审批通道 e2e",
            "definitionOfDone": ["单测全过", "有迁移说明"],
        }

        def project_spec() -> dict:
            return rest_json(rest, "GET", f"/api/projects/{project_id}/spec")

        spec_first = mcp.call("guanfu_set_project_spec", spec_args)
        spec_approval_id = spec_first.get("approvalId")
        expect(spec_first.get("ok") is False and spec_first.get("approvalStatus") == "Pending"
               and bool(spec_approval_id), "规约修改先变成待审审批")
        expect(not project_spec().get("definitionOfDone"), "没批准时规约一个字都不动")

        spec_early = mcp.call("guanfu_set_project_spec", {**spec_args, "approvalId": spec_approval_id})
        expect(spec_early.get("ok") is False, "没批准就带审批号续跑也不生效")
        expect(not project_spec().get("definitionOfDone"), "没批准的续跑同样不改动规约")

        spec_decided, _ = rest_status(rest, "POST", f"/api/approvals/{spec_approval_id}/decide",
                                      {"approve": True, "decidedBy": "e2e-human"})
        expect(spec_decided == 200, "人工可以批准规约修改")
        spec_applied = mcp.call("guanfu_set_project_spec", {**spec_args, "approvalId": spec_approval_id})
        expect(spec_applied.get("ok") is True,
               f"批准后续跑才写入规约（实际：{spec_applied.get('error')}）")
        expect(project_spec().get("definitionOfDone") == spec_args["definitionOfDone"],
               "写入的是人批的那份规约")

        # 验收单独开一个项目：没有完成定义、没有活，签字之外没有别的门槛
        accept_project_id = rest_json(rest, "POST", "/api/projects", {"name": f"验收通道 e2e {suffix}"})["id"]
        accept_milestone_id = rest_json(rest, "POST", f"/api/projects/{accept_project_id}/milestones",
                                        {"name": "验收通道 e2e"})["id"]

        def milestone_row() -> dict:
            rows = rest_json(rest, "GET", f"/api/projects/{accept_project_id}/milestones")
            return next(m for m in rows if m.get("id") == accept_milestone_id)

        accept_args = {"milestoneId": accept_milestone_id, "projectId": accept_project_id}
        accept_first = mcp.call("guanfu_accept_milestone", accept_args)
        accept_approval_id = accept_first.get("approvalId")
        expect(accept_first.get("ok") is False and accept_first.get("approvalStatus") == "Pending"
               and bool(accept_approval_id), "验收先变成待审审批")
        expect(not milestone_row().get("acceptedAt"), "没签字就不算验收")

        accept_early = mcp.call("guanfu_accept_milestone", {**accept_args, "approvalId": accept_approval_id})
        expect(accept_early.get("ok") is False and not milestone_row().get("acceptedAt"),
               "没签字就带审批号续跑也不算验收")

        accept_decided, _ = rest_status(rest, "POST", f"/api/approvals/{accept_approval_id}/decide",
                                        {"approve": True, "decidedBy": "e2e-human"})
        expect(accept_decided == 200, "人工可以批准验收")
        accept_applied = mcp.call("guanfu_accept_milestone", {**accept_args, "approvalId": accept_approval_id})
        expect(accept_applied.get("ok") is True,
               f"批准后续跑才验收（实际：{accept_applied.get('error')}）")
        expect(milestone_row().get("acceptedAt") and milestone_row().get("acceptedBy") == "e2e-human",
               "落笔的是批准的人")

        # 等审批不是出错：上面每一次「发起申请」「没批就续跑」都停在等审批 ——
        # 审计里该记成「待审批」并带得上审批号。记成「错误」的话，
        # agent 每申请一次账上就多一行红字，人反而找不到该去批的那一条。
        def audit_outcomes(audit_project_id: str, approval_id: str) -> list:
            rows = mcp.call("guanfu_list_audit", {"projectId": audit_project_id, "limit": 200}) or []
            return [a.get("outcome") for a in rows if a.get("approvalId") == approval_id]

        spec_outcomes = audit_outcomes(project_id, spec_approval_id)
        expect(len(spec_outcomes) == 2,
               f"规约申请：发起与没批的续跑各留一条带审批号的审计（实际：{len(spec_outcomes)} 条）")
        expect(all(outcome == "pending" for outcome in spec_outcomes),
               f"等审批的规约申请在审计里记成待审批，不记成出错（实际：{spec_outcomes}）")

        accept_outcomes = audit_outcomes(accept_project_id, accept_approval_id)
        expect(len(accept_outcomes) == 2,
               f"验收申请：发起与没批的续跑各留一条带审批号的审计（实际：{len(accept_outcomes)} 条）")
        expect(all(outcome == "pending" for outcome in accept_outcomes),
               f"等审批的验收申请在审计里记成待审批，不记成出错（实际：{accept_outcomes}）")

        # ── D8 只读通道不许写 ──────────────────────────────────────────
        print("\n-- D8 只读通道不许写 --")
        write_via_query = mcp.call(
            "db_query",
            {"projectId": project_id, "sql": "UPDATE dbo.Users SET Name = 'x'"},
        )
        expect(not write_via_query.get("ok"), "db_query 不该放行写语句")
        expect(
            "db_execute" in (write_via_query.get("error") or ""),
            "错误信息应指引改用 db_execute（走人工审批）",
        )

        unknown_via_query = mcp.call(
            "db_query",
            {"projectId": project_id, "sql": "EXEC sp_who"},
        )
        expect(not unknown_via_query.get("ok"), "认不出来的语句应被拦")

        # ── D9 db_execute 也要审批 ─────────────────────────────────────
        print("\n-- D9 db_execute 也要审批 --")
        db_write = mcp.call(
            "db_execute",
            {
                "projectId": project_id,
                "sql": "CREATE TABLE dbo.E2EProbe (Id INT)",
                "waitSeconds": 1,
                "callerId": "e2e-agent",
            },
        )
        expect(not db_write.get("ok"), "未批准的 db_execute 不该执行")
        expect(db_write.get("approvalStatus") == "Pending", "db_execute 也应产生待审审批")
        expect(bool(db_write.get("approvalId")), "db_execute 也应返回 approvalId")

        # ── D10 审计留痕 ───────────────────────────────────────────────
        print("\n-- D10 全程有审计留痕 --")
        audit = mcp.call(
            "guanfu_list_audit", {"projectId": project_id, "limit": 200}
        )
        write_audit = [a for a in (audit or []) if a.get("toolName") == "db_execute"]
        expect(len(write_audit) > 0, "db_execute 的调用应有审计记录")
        outcomes = {a.get("outcome") for a in write_audit}
        expect("pending" in outcomes, "待审的那次调用应记为 pending")
        expect("denied" in outcomes, "被拦下的写入应记为 denied")
        expect(
            any(a.get("approvalId") for a in write_audit),
            "审计应记下用的是哪条审批",
        )
        expect(
            any(a.get("callerId") == "e2e-agent" for a in write_audit),
            "审计应记下是谁调的",
        )
        query_audit = [
            a for a in (audit or []) if a.get("toolName") == "db_query"
        ]
        expect(
            any(a.get("outcome") == "denied" for a in query_audit),
            "被策略拦下的只读尝试也应留痕（denied）",
        )

        # ── D11 只读调用也留痕 ───────────────────────────────────────────
        print("\n-- D11 只读调用也留痕 --")
        mcp.call("guanfu_list_tasks", {"projectId": project_id})
        audit = mcp.call(
            "guanfu_list_audit", {"projectId": project_id, "limit": 200}
        )
        read_audit = [
            a for a in (audit or []) if a.get("toolName") == "guanfu_list_tasks"
        ]
        expect(
            len(read_audit) > 0,
            "只读调用也应留审计 —— 「谁访问了什么资源」要查得出来",
        )
        expect(
            any(a.get("callerId") == "e2e-agent" for a in read_audit),
            "只读调用也要记下是谁调的",
        )

        # ── D12 打包交付也要有人在场 ────────────────────────────────────
        # 交付包是要**发出去**的东西（给项管去生产环境执行）——
        # 没人工凭证就不许打，跟 workspace export 同级。
        print("\n-- D12 打包交付没凭证就是 401 --")
        delivery_project = rest_json(
            rest, "POST", "/api/projects", {"name": f"交付 e2e {suffix}"}
        )
        delivery_milestone = rest_json(
            rest,
            "POST",
            f"/api/projects/{delivery_project['id']}/milestones",
            {"name": "12月版本"},
        )
        delivery_task = rest_json(
            rest,
            "POST",
            f"/api/projects/{delivery_project['id']}/tasks",
            {"title": "写上线脚本"},
        )
        rest_json(
            rest,
            "POST",
            f"/api/tasks/{delivery_task['id']}/milestone",
            {"milestoneId": delivery_milestone["id"]},
        )
        artifact = rest_json(
            rest,
            "POST",
            f"/api/tasks/{delivery_task['id']}/artifacts",
            {
                "title": "建表.sql",
                "type": "SqlScript",
                "content": "CREATE TABLE orders(id int primary key);",
            },
        )

        no_token_status, no_token_body = rest_status(
            rest,
            "POST",
            f"/api/milestones/{delivery_milestone['id']}/delivery/packages",
            {"itemIds": [artifact["id"]]},
            with_token=False,
        )
        expect(
            no_token_status == 401,
            f"没人工凭证不该打得了交付包（实际 {no_token_status}）",
        )
        expect(".human-token" in no_token_body and "GUANFU_HOME" in no_token_body,
               "后台部署的 401 响应指明人工凭证落盘文件")

        with_token_status, body = rest_status(
            rest,
            "POST",
            f"/api/milestones/{delivery_milestone['id']}/delivery/packages",
            {"itemIds": [artifact["id"]]},
        )
        expect(
            with_token_status in (200, 201),
            f"有人在场就该打得出交付包（实际 {with_token_status}）",
        )
        expect(
            ".zip" in body,
            "交付包应带一个 zip 文件名",
        )

        # 交付的最后一公里：项管没有观复账号，他要的是一个能点的链接。
        package_id = None
        try:
            package_id = json.loads(body).get("id")
        except Exception:
            package_id = None

        if package_id:
            share_status, share_body = rest_status(
                rest,
                "POST",
                f"/api/delivery-packages/{package_id}/share",
                {},
            )
            expect(
                share_status == 200,
                f"有人在场就该签得出分享链接（实际 {share_status}）",
            )

            token = None
            try:
                token = json.loads(share_body).get("token")
            except Exception:
                token = None

            if token:
                # 拿链接的人**没有凭证**也能下载
                download_status, download_body = rest_bytes(rest, f"/delivery/{token}")
                expect(
                    download_status == 200,
                    f"拿分享链接的人该能直接下载（实际 {download_status}）",
                )
                expect(
                    download_body.startswith(b"PK"),
                    "下载到的该是 zip 文件",
                )

                # 撤销之后链接就失效了
                revoke_status, _ = rest_status(
                    rest,
                    "DELETE",
                    f"/api/delivery-packages/{package_id}/share",
                )
                expect(revoke_status in (200, 204), f"该能撤销分享链接（实际 {revoke_status}）")

                after_status, _ = rest_status(rest, "GET", f"/delivery/{token}")
                expect(
                    after_status == 404,
                    f"撤销之后链接该失效（实际 {after_status}）",
                )
            else:
                print("  ⚠ 没签发出分享链接，跳过分享下载断言")

        # ── D13 成员的账号与登录 ───────────────────────────────────────
        # 团队部署时「谁在操作必须是真的」：
        # 成员用账号密码登录，管理员会话能管成员，没会话就管不了。
        print("\n-- D13 成员登录与成员管理 --")
        member_user = f"e2e-admin-{suffix}"
        member_password = "e2e-password-1"

        create_status, admin_body = rest_status(
            rest,
            "POST",
            "/api/members",
            {
                "userName": member_user,
                "displayName": "e2e 管理员",
                "password": member_password,
                "role": "Admin",
            },
        )
        expect(
            create_status in (200, 201),
            f"owner 该能建成员（实际 {create_status}）",
        )

        login_status, _, cookie = rest_login(rest, member_user, member_password)
        expect(login_status == 200, f"成员该能登录（实际 {login_status}）")
        expect(cookie is not None, "登录后该拿到会话 Cookie")

        bad_status, _, _ = rest_login(rest, member_user, "wrong-password")
        expect(bad_status == 401, f"密码不对该是 401（实际 {bad_status}）")

        if cookie:
            members_status, members_body = rest_with_cookie(
                rest, "GET", "/api/members", cookie
            )
            expect(
                members_status == 200,
                f"管理员会话该能看成员名单（实际 {members_status}）",
            )
            expect(
                member_user in members_body,
                "成员名单里该有刚建的那个",
            )

        no_session_status, _ = rest_with_cookie(rest, "GET", "/api/members", None)
        expect(
            no_session_status == 401,
            f"没登录不该能看成员名单（实际 {no_session_status}）",
        )

        for method, path, payload in [
            ("GET", "/api/projects", None),
            ("POST", f"/api/projects/{project_id}/tasks", {"title": "未登录不能建任务"}),
            ("POST", "/_blazor/negotiate?negotiateVersion=1", {}),
            ("GET", "/api/human-token", None),
        ]:
            status, _ = rest_with_cookie(rest, method, path, None, payload)
            expect(status == 401, f"团队模式下未登录的 {method} {path} 应返回 401（实际 {status}）")

        status, login_page = rest_with_cookie(rest, "GET", "/", None)
        expect(status == 200 and 'id="wb-login"' in login_page and "blazor.web.js" not in login_page,
               "未登录访问主页应进入独立登录表单")

        # ── D14 成员的钥匙：审计里要出现「这把钥匙是谁的」 ──────────
        print("\n-- D14 成员凭证的调用要在审计里留下成员 --")
        member_user = f"e2e-key-{suffix}"
        member_password = "e2e-password-2"

        create_member_status, member_body = rest_status(
            rest,
            "POST",
            "/api/members",
            {
                "userName": member_user,
                "displayName": "钥匙主人",
                "password": member_password,
                "role": "Member",
            },
        )
        expect(create_member_status in (200, 201), f"该能建成员（实际 {create_member_status}）")

        member_id = None
        if create_member_status in (200, 201):
            try:
                member_id = json.loads(member_body).get("id")
            except Exception:
                member_id = None

        issue_status, issue_body = rest_status(
            rest,
            "POST",
            "/api/credentials",
            {
                "kind": "Agent",
                "subject": "e2e-member-agent",
                "memberId": member_id,
                "note": "e2e 成员凭证",
            },
        )
        expect(issue_status in (200, 201), f"该能签发凭证（实际 {issue_status}）")

        token = None
        if issue_status in (200, 201):
            try:
                token = json.loads(issue_body).get("token")
            except Exception:
                token = None

        if token:
            member_client = Mcp(args.url, headers={"X-Guanfu-Token": token})
            member_client.initialize()
            member_client.call("guanfu_list_projects", {})

            audit_rows = rest_json(rest, "GET", "/api/audit?limit=200")
            owned = [r for r in audit_rows if r.get("memberName") == "钥匙主人"]
            expect(
                len(owned) >= 1,
                f"审计里该出现这把钥匙背后的人（实际：{len(owned)} 条）",
            )
        else:
            print("  ⚠ 没签发出凭证，跳过成员审计断言")

        # ── D15 个人数据隔离：拿别人的任务 id 直接调接口也不行 ────
        print("\n-- D15 别人的任务 id 调不通 --")
        member_user = f"e2e-iso-{suffix}"
        member_password = "e2e-password-3"

        iso_status, iso_body = rest_status(
            rest,
            "POST",
            "/api/members",
            {
                "userName": member_user,
                "displayName": "隔离成员",
                "password": member_password,
                "role": "Member",
            },
        )
        expect(iso_status in (200, 201), f"该能建成员（实际 {iso_status}）")

        iso_login_status, _, iso_cookie = rest_login(rest, member_user, member_password)
        expect(iso_login_status == 200, f"成员该能登录（实际 {iso_login_status}）")

        # 再建一个「别人」，用来当被分派的那一方
        other_status, other_body = rest_status(
            rest,
            "POST",
            "/api/members",
            {
                "userName": f"e2e-other-{suffix}",
                "displayName": "另一位",
                "password": member_password,
                "role": "Member",
            },
        )
        other_member_id = None
        if other_status in (200, 201):
            try:
                other_member_id = json.loads(other_body).get("id")
            except Exception:
                other_member_id = None

        if iso_cookie:
            # 这个任务是 owner 建的、没分派 → 对成员是可见的（未分派谁都能看）。
            # 所以先拿一个**分派给别人**的任务来试。
            other_task = rest_json(
                rest,
                "POST",
                f"/api/projects/{project_id}/tasks",
                {"title": "e2e 隔离任务", "type": "requirement"},
            )
            rest_json(
                rest,
                "POST",
                f"/api/tasks/{other_task['id']}/assign",
                {"assignee": "别人", "assigneeMemberId": other_member_id},
            )

            status, body = rest_with_cookie(
                rest, "GET", f"/api/tasks/{other_task['id']}", iso_cookie
            )
            expect(
                status == 404,
                f"成员不该能按 id 读到别人的任务（实际 HTTP {status}）",
            )

            status, body = rest_with_cookie(
                rest, "GET", f"/api/tasks/{other_task['id']}/documents", iso_cookie
            )
            expect(
                status == 404,
                f"成员不该能按 id 读到别人的任务文档（实际 HTTP {status}）",
            )

            document = mcp.call("doc_upload", {
                "taskId": other_task["id"],
                "fileName": "private.md",
                "content": "# 另一位成员的文档",
            })["documents"][0]
            status, _ = rest_with_cookie(
                rest, "GET", f"/api/documents/{document['id']}/outline", iso_cookie
            )
            expect(status == 404, "成员直接按文档编号读别人的文档应返回 404")

            private_artifact = mcp.call("guanfu_add_artifact", {
                "taskId": other_task["id"], "title": "别人的脚本", "type": "SqlScript", "content": "SELECT 1;",
            })
            status, _ = rest_with_cookie(
                rest, "GET",
                f"/api/tasks/{other_task['id']}/artifacts/{private_artifact['id']}/download", iso_cookie,
            )
            expect(status == 404, "成员不该能按编号下载别人任务的产物")

            # 团队形态下，只登记了外部路径的产物不按路径取原件：远程 agent 能把任意路径登记成产物，
            # 照着路径读服务器上的文件就是一扇任意文件读取的门。哪怕请求是从本机发出来的。
            probe_dir = tempfile.mkdtemp(prefix="wb-e2e-path-")
            probe = os.path.join(probe_dir, "probe.txt")
            with open(probe, "w", encoding="utf-8") as handle:
                handle.write("server-local")
            by_path = mcp.call("guanfu_add_artifact", {
                "taskId": task_id, "title": "只留路径", "type": "Document", "externalPath": probe,
            })
            status, body = rest_status(
                rest, "GET", f"/api/tasks/{task_id}/artifacts/{by_path['id']}/download"
            )
            try:
                refused = json.loads(body).get("error", "")
            except Exception:
                refused = ""
            shutil.rmtree(probe_dir, ignore_errors=True)
            expect(status == 404 and "只登记了外部路径" in refused,
                   "建过成员之后，按外部路径取原件这条路关上（哪怕请求来自本机）")

            print("\n-- D16 交付包遵守成员的任务可见性 --")
            iso_member_id = json.loads(iso_body)["id"]
            delivery_id = rest_json(
                rest, "POST", f"/api/projects/{project_id}/milestones", {"name": "成员交付测试"}
            )["id"]
            own_task = rest_json(
                rest, "POST", f"/api/projects/{project_id}/tasks",
                {"title": "自己的交付任务", "milestoneId": delivery_id},
            )
            rest_json(rest, "POST", f"/api/tasks/{own_task['id']}/assign",
                      {"assigneeMemberId": iso_member_id})
            rest_json(rest, "POST", f"/api/tasks/{other_task['id']}/milestone",
                      {"milestoneId": delivery_id})
            own_item = rest_json(
                rest, "POST", f"/api/tasks/{own_task['id']}/artifacts",
                {"title": "自己的报告", "type": "TestReport", "content": "自己的交付内容"},
            )["id"]
            package_list_path = f"/api/milestones/{delivery_id}/delivery/packages"
            own_package = rest_json(rest, "POST", package_list_path, {"itemIds": [own_item]})["id"]
            mixed_package = rest_json(
                rest, "POST", package_list_path, {"itemIds": [own_item, document["id"]]}
            )["id"]
            mixed_path = f"/api/delivery-packages/{mixed_package}"

            status, visible = rest_with_cookie(rest, "GET", package_list_path, iso_cookie)
            expect(status == 200 and [p["id"] for p in json.loads(visible)] == [own_package],
                   "包列表只显示全部来源任务均可见的包")
            status, zipped = rest_bytes(rest, f"/api/delivery-packages/{own_package}/download", iso_cookie)
            expect(status == 200 and zipped.startswith(b"PK"), "成员可下载自己任务的交付包")
            status, _ = rest_with_cookie(rest, "GET", mixed_path, iso_cookie)
            expect(status == 404, "成员不能读取含他人任务的交付包清单")
            status, _ = rest_bytes(rest, mixed_path + "/download", iso_cookie)
            expect(status == 404, "成员不能下载含他人任务的交付包")
            status, _ = rest_with_cookie(rest, "POST", mixed_path + "/share", iso_cookie, {})
            expect(status == 401, "普通成员不能签发分享链接")

            share_status, shared = rest_with_cookie(rest, "POST", mixed_path + "/share", cookie, {})
            expect(share_status == 200, "管理员可为交付包签发链接")
            if share_status == 200:
                status, zipped = rest_bytes(rest, f"/delivery/{json.loads(shared)['token']}")
                expect(status == 200 and zipped.startswith(b"PK"), "团队模式下公开分享仍可凭链接下载")

            rest_json(rest, "PUT", f"/api/members/{iso_member_id}/status", {"disabled": True})
            status, _ = rest_with_cookie(rest, "GET", "/api/projects", iso_cookie)
            expect(status == 401, "成员停用后旧会话不能访问业务接口")

        if cookie:
            admin_member_id = json.loads(admin_body)["id"]
            rest_json(rest, "PUT", f"/api/members/{admin_member_id}/role", {"role": "Member"})
            status, _ = rest_with_cookie(rest, "GET", "/api/members", cookie)
            expect(status == 403, "降级后的旧会话不能继续以管理员身份管理成员")

        ready, _, _ = select.select([database], [], [], 0)
        expect(not ready, "未通过审批或只读校验的 SQL 没有连接数据库")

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
