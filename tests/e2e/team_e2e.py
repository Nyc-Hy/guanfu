#!/usr/bin/env python3
"""团队工作链路：远程 MCP、按本地路径收文件、项管交付、备份恢复。"""
from __future__ import annotations

import argparse
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
from tempfile import TemporaryDirectory
import urllib.error
from zipfile import ZipFile

from approval_e2e import rest_bytes, rest_login, rest_with_cookie
from mcp_e2e import FAILURES, Mcp, expect, rest_json
from restart_e2e import free_port, start_server


def stop(process: subprocess.Popen) -> None:
    process.terminate()
    try:
        process.wait(timeout=10)
    except subprocess.TimeoutExpired:
        process.kill()
        process.wait(timeout=10)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--dotnet", required=True)
    parser.add_argument("--root", required=True)
    args = parser.parse_args()

    with TemporaryDirectory(prefix="guanfu-team-e2e-") as directory:
        root = Path(directory)
        live = root / "server"
        backup = root / "backup"
        restored = root / "restored"
        checkout = root / "dev-checkout"
        checkout.mkdir()
        report = checkout / "测试报告.md"
        report.write_text("# 测试报告\n通过", encoding="utf-8", newline="\n")
        port = free_port()
        url = f"http://127.0.0.1:{port}"
        server = start_server(args.dotnet, args.root, str(live), port)

        try:
            os.environ["WB_HUMAN_TOKEN"] = (live / ".human-token").read_text().strip()
            first = rest_json(url, "POST", "/api/projects", {"name": "项目甲"})["id"]
            second = rest_json(url, "POST", "/api/projects", {"name": "项目乙"})["id"]
            release = rest_json(url, "POST", f"/api/projects/{first}/milestones", {"name": "迭代一"})["id"]
            other_release = rest_json(url, "POST", f"/api/projects/{second}/milestones", {"name": "乙的版本"})["id"]
            developer = rest_json(url, "POST", "/api/members", {
                "userName": "dev", "password": "dev-e2e-pass", "role": "Member",
            })["id"]
            rest_json(url, "POST", "/api/members", {
                "userName": "pm", "password": "pm-e2e-pass", "role": "Admin",
            })
            task = rest_json(url, "POST", f"/api/projects/{first}/tasks", {
                "title": "本机开发", "milestoneId": release,
            })
            other = rest_json(url, "POST", f"/api/projects/{second}/tasks", {"title": "乙的任务"})
            rest_json(url, "POST", f"/api/tasks/{task['id']}/assign", {"assigneeMemberId": developer})
            owner = Mcp(url)
            owner.initialize()
            doc = owner.call("doc_upload", {
                "taskId": other["id"], "fileName": "乙的文档.md", "content": "# 乙的文档",
            })["documents"][0]
            # 挂在乙项目迭代版本上的文档：不挂在任何任务上，归属照样得按实际项目核对
            milestone_doc = owner.call("doc_upload", {
                "milestoneId": other_release, "fileName": "乙的迭代文档.md", "content": "# 乙的迭代文档",
            })["documents"][0]
            other_connection = rest_json(url, "POST", f"/api/projects/{second}/db-connections", {
                "name": "乙的测试连接", "server": "test.invalid", "database": "fixture",
            })["id"]

            def issue(subject: str, project_ids: list[str]) -> str:
                return rest_json(url, "POST", "/api/credentials", {
                    "kind": "Agent", "subject": subject,
                    "memberId": developer, "projectScope": project_ids,
                })["token"]

            token = issue("agent-first", [first])
            other_token = issue("agent-second", [second])
            multi_token = issue("agent-multi", [first, second])
            agent = Mcp(url, {"X-Guanfu-Token": token})
            agent.initialize()
            other_agent = Mcp(url, {"X-Guanfu-Token": other_token})
            other_agent.initialize()
            multi_agent = Mcp(url, {"X-Guanfu-Token": multi_token})
            multi_agent.initialize()

            projects = agent.call("guanfu_list_projects", {})
            expect(isinstance(projects, list) and [project["id"] for project in projects] == [first],
                   "项目列表仅返回凭证授权的项目")
            expect(other_agent.call("guanfu_get_project", {"projectId": second}).get("id") == second,
                   "乙的凭证能访问乙项目")
            expect(other_agent.call("guanfu_get_task", {"taskId": task["id"]}).get("ok") is False,
                   "乙的凭证不能读甲的任务")
            for tool, payload in [
                ("guanfu_get_project", {"projectId": second}),
                ("guanfu_get_context", {"taskId": other["id"]}),
                ("doc_get_text", {"documentId": doc["id"]}),
                ("guanfu_add_artifact", {"taskId": other["id"], "title": "禁止写入", "content": "校验"}),
                ("guanfu_get_review_pack", {"taskId": other["id"]}),
                ("guanfu_list_audit", {"taskId": other["id"]}),
                ("db_list_rules", {"projectId": first, "connectionId": other_connection}),
                ("guanfu_update_milestone", {"milestoneId": other_release, "name": "禁止修改"}),
                ("guanfu_assign_milestone", {"taskId": task["id"], "milestoneId": other_release}),
                ("guanfu_bind_session", {"projectId": second, "repoPath": str(checkout), "agentId": "agent-first"}),
            ]:
                expect(agent.call(tool, payload).get("ok") is False, f"{tool} 拒绝甲凭证访问乙项目")
            expect(agent.call("doc_get_text", {"documentId": milestone_doc["id"]}).get("ok") is False,
                   "doc_get_text 拒绝甲凭证访问挂在乙项目迭代版本上的文档")
            # 不限定归属的「列全部」也受凭证的项目范围约束：乙项目的文档（挂任务的、挂迭代的）都不该出现
            listed_names = [item["fileName"] for item in agent.call("doc_list", {}).get("documents", [])]
            expect("乙的文档.md" not in listed_names and "乙的迭代文档.md" not in listed_names,
                   "doc_list 不限定归属时也受凭证的项目范围约束")
            expect(multi_agent.call("guanfu_list_tasks", {}).get("ok") is False,
                   "多项目凭证查询任务时须选项目")
            before = agent.call("guanfu_list_tasks", {})
            expect(isinstance(before, list) and [item["id"] for item in before] == [task["id"]],
                   "单项目凭证的任务列表自动收窄到授权项目")
            context = multi_agent.call("guanfu_get_context", {"projectId": first, "taskKey": task["key"]})
            expect(context.get("task", {}).get("id") == task["id"], "无服务器仓库时可按项目与任务编号取上下文")
            claim = agent.call("guanfu_claim_task", {"taskKey": task["key"]})
            expect(claim.get("ok") is True, "单项目凭证可直接按编号认领本机开发任务")

            # 观复与 agent 在同一台机器上：报告按本地路径交给观复，内容不经过工具参数。
            # 凭证只授权了甲项目，而任务在甲项目下 —— 换成乙的任务应当被项目范围拦下。
            uploaded = agent.call("guanfu_add_artifact", {
                "taskId": task["id"], "title": report.name, "type": "TestReport", "localPath": str(report),
            })
            expect(uploaded.get("content") == "# 测试报告\n通过",
                   f"本机 agent 按本地路径上报开发报告，内容不经过工具参数（{uploaded}）")
            expect(uploaded.get("author") == "agent-first", "带 agent 凭证不传 author，产物记的是凭证里的 agent")
            denied = agent.call("guanfu_add_artifact", {
                "taskId": other["id"], "title": report.name, "type": "TestReport", "localPath": str(report),
            })
            expect(denied.get("ok") is False, "按本地路径收文件也受凭证的项目范围约束")
            for status in ["DocsReady", "Planned", "InDev", "Testing", "Review", "Done"]:
                result = agent.call("guanfu_update_status", {"taskId": task["id"], "status": status})
                expect(result.get("task", result).get("status") == status, f"agent 回写状态 {status}")

            # 不传 actor：流水上「是谁做的」来自凭证 ——
            # 同一次调用审计说得出是谁，流水不能是空的（BUG-004）。
            def events_of(task_id: str) -> list:
                listed = agent.call("guanfu_list_events", {"taskId": task_id})
                return (listed.get("events") or []) if isinstance(listed, dict) else []

            moves = {event["to"]: event.get("actor") for event in events_of(task["id"])
                     if event.get("eventType") == "status.changed"}
            expect(all(moves.get(status) == "agent-first" for status in
                       ["DocsReady", "Planned", "InDev", "Testing", "Review", "Done"]),
                   f"带 agent 凭证不传 actor，流水上记的是凭证里的 agent（{moves}）")

            # 自报一个别的名字也冒充不了：凭证说了算
            agent.call("guanfu_post_event", {"taskId": task["id"], "message": "冒名测试", "actor": "impostor"})
            forged = [event for event in events_of(task["id"]) if event.get("note") == "冒名测试"]
            expect(len(forged) == 1 and forged[0].get("actor") == "agent-first",
                   f"带 agent 凭证时自报的 actor 冒充不了别人（{forged}）")

            login, _, cookie = rest_login(url, "pm", "pm-e2e-pass")
            expect(login == 200 and cookie is not None, "项管使用独立管理员账号登录")
            accepted, signed = rest_with_cookie(url, "POST", f"/api/milestones/{release}/accept", cookie, {})
            expect(accepted == 200 and json.loads(signed)["acceptedBy"] == "pm",
                   "项管账号验收迭代版本并留下本人签字")
            status, body = rest_with_cookie(url, "GET", f"/api/milestones/{release}/delivery/candidates", cookie)
            assert status == 200
            artifact = next(item for item in json.loads(body)["candidates"] if item["title"] == report.name)
            status, body = rest_with_cookie(url, "POST", f"/api/milestones/{release}/delivery/packages",
                                            cookie, {"itemIds": [artifact["itemId"]]})
            assert status == 201
            package = json.loads(body)
            status, body = rest_with_cookie(url, "POST", f"/api/delivery-packages/{package['id']}/share", cookie, {})
            assert status == 200
            share_path = "/delivery/" + json.loads(body)["token"]
            status, zipped = rest_bytes(url, share_path)
            with ZipFile(io.BytesIO(zipped)) as archive:
                expect(status == 200 and any(n.endswith(report.name) for n in archive.namelist()),
                       "分享链接可下载包含开发报告的 ZIP")

            status, _, dev_cookie = rest_login(url, "dev", "dev-e2e-pass")
            assert status == 200
            rest_json(url, "PUT", f"/api/members/{developer}/status", {"disabled": True})
            status, _ = rest_with_cookie(url, "GET", "/api/projects", dev_cookie)
            expect(status == 401, "停用成员立即拦下旧会话")
            try:
                agent.call("guanfu_list_projects", {})
                expect(False, "停用成员立即吊销名下 MCP 凭证")
            except urllib.error.HTTPError as error:
                expect(error.code == 401, "停用成员立即吊销名下 MCP 凭证")

            rest_json(url, "POST", "/api/workspace/export", {"targetDirectory": str(backup)})
            expect(any((backup / "packages").rglob("*.zip")), "工作区备份包含实际的交付 ZIP")
            # 导出目录本身就是一份数据目录：换机就是把它拷过去、指给观复
            shutil.copytree(backup, restored)
            expect((restored / "guanfu.db").exists(), "工作区导出目录可以直接当数据目录用")
        finally:
            stop(server)

        port = free_port()
        restored_url = f"http://127.0.0.1:{port}"
        server = start_server(args.dotnet, args.root, str(restored), port)
        try:
            status, restored_zip = rest_bytes(restored_url, share_path)
            expect(status == 200 and restored_zip == zipped, "从备份启动后原分享链接仍可下载同一 ZIP")
            os.environ["WB_HUMAN_TOKEN"] = (restored / ".human-token").read_text().strip()
            project = rest_json(restored_url, "POST", "/api/projects", {"name": "恢复后可写"})
            expect(bool(project["id"]), "从 SQLite 快照恢复后服务可写")
        finally:
            stop(server)

    if FAILURES:
        return 1
    print("✅ 全部通过")
    return 0


if __name__ == "__main__":
    sys.exit(main())
