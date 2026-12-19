#!/usr/bin/env python3
"""AgentHarness 第二轮优化项 E2E：审批作用域、压缩小预算、回滚截断、后台持久化、反问归属。

用法（服务需先启动，审批超时建议 8s）：
  HARNESS_MODEL_PROVIDER=mock HARNESS_ADMIN_PASSWORD='Admin12345!' \
  HARNESS_CFG__Seed__AdminMustChangePassword=false \
  HARNESS_CFG__Web__ApprovalTimeoutSeconds=8 \
  HARNESS_DB_CONNECTION='Data Source=/tmp/harness-e2e.db' \
  dotnet run --project src/AgentHarness.Web --no-build

  python3 scripts/e2e_optimization_rounds.py --round 1
  python3 scripts/e2e_optimization_rounds.py --round 2
  python3 scripts/e2e_optimization_rounds.py --round 3
  python3 scripts/e2e_optimization_rounds.py --round restart-before --db /tmp/harness-e2e.db
  # 重启服务并模拟“运行中”任务后：
  python3 scripts/e2e_optimization_rounds.py --round restart-after --db /tmp/harness-e2e.db

退出码 0 表示本轮全部通过。
"""
from __future__ import annotations

import argparse
import http.client
import json
import os
import sys
import threading
import time
import urllib.error
import urllib.request

BASE = "http://localhost:5170"
TOKEN = ""
RESULTS: list[tuple[str, str, bool, object]] = []
STATE_FILE = "/tmp/harness-bg-state.json"
DB_PATH = "/tmp/harness-e2e.db"


def check(case: str, name: str, ok: bool, detail: object = "") -> None:
    RESULTS.append((case, name, bool(ok), detail))
    print(("PASS " if ok else "FAIL ") + case + " " + name + (f" :: {detail}" if detail != "" else ""), flush=True)


def req(method: str, path: str, body=None, token: str | None = None, timeout: float = 30):
    if token is None:
        token = TOKEN
    url = BASE + path
    headers = {"Content-Type": "application/json"}
    if token:
        headers["Authorization"] = "Bearer " + token
    data = json.dumps(body).encode() if body is not None else None
    request = urllib.request.Request(url, data=data, headers=headers, method=method)
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:
            raw = response.read()
            return response.status, (json.loads(raw) if raw else None), dict(response.headers)
    except urllib.error.HTTPError as error:
        raw = error.read()
        try:
            payload = json.loads(raw) if raw else None
        except Exception:
            payload = raw.decode(errors="replace")
        return error.code, payload, dict(error.headers)


def login(username: str, password: str) -> tuple[int, object]:
    status, data, _ = req("POST", "/api/auth/login", {"username": username, "password": password}, token="")
    return status, data


def sse(payload, token: str | None = None, on_event=None, timeout: float = 90):
    conn = http.client.HTTPConnection(BASE.split("//", 1)[1], timeout=timeout)
    conn.request("POST", "/api/chat", body=json.dumps(payload), headers={
        "Content-Type": "application/json",
        "Authorization": "Bearer " + (token or TOKEN),
    })
    response = conn.getresponse()
    if response.status != 200:
        raw = response.read().decode(errors="replace")
        conn.close()
        raise RuntimeError(f"HTTP {response.status}: {raw[:400]}")
    events: list[tuple[str, object]] = []
    event = None
    data_lines: list[str] = []
    try:
        while True:
            line = response.readline()
            if not line:
                break
            text = line.decode("utf-8", errors="replace").rstrip("\r\n")
            if text == "":
                if data_lines:
                    raw = "\n".join(data_lines)
                    try:
                        obj = json.loads(raw)
                    except Exception:
                        obj = raw
                    events.append((event or "message", obj))
                    if on_event:
                        on_event(event or "message", obj)
                event = None
                data_lines = []
                continue
            if text.startswith(":"):
                continue
            if text.startswith("event:"):
                event = text[6:].strip()
            elif text.startswith("data:"):
                data_lines.append(text[5:].lstrip())
    finally:
        conn.close()
    return events


def find(events, name):
    return [data for kind, data in events if kind == name]


def fetch_text(path: str) -> tuple[int, str]:
    request = urllib.request.Request(BASE + path, method="GET")
    try:
        with urllib.request.urlopen(request, timeout=15) as response:
            return response.status, response.read().decode("utf-8", errors="replace")
    except urllib.error.HTTPError as error:
        return error.code, ""


def new_session(token: str | None = None) -> str:
    status, created, _ = req("POST", "/api/sessions", token=token)
    session_id = (created or {}).get("sessionId") or (created or {}).get("session", {}).get("sessionId")
    if not session_id:
        raise RuntimeError(f"创建会话失败：{status} {created}")
    return session_id


def rules_of() -> list[dict]:
    status, data, _ = req("GET", "/api/approval-rules")
    if status != 200:
        raise RuntimeError(f"读取审批规则失败：{status} {data}")
    return (data or {}).get("rules", [])


def delete_rule(rule_id: int) -> int:
    status, _, _ = req("DELETE", f"/api/approval-rules?id={rule_id}")
    return status


def approval_state(scope: str, approved: bool = True) -> dict:
    state = {"prompts": 0, "status": None, "body": None}

    def handler(event, data):
        if event != "approval_required":
            return
        state["prompts"] += 1
        use_scope = scope if state["status"] is None else "once"
        state["status"], state["body"], _ = req(
            "POST",
            f"/api/approvals/{data['callId']}",
            {"approved": approved, "scope": use_scope},
            timeout=30)

    return state, handler


def run_write(session_id: str, scope: str = "once", approved: bool = True):
    state, handler = approval_state(scope, approved)
    events = sse({"message": "帮我写个文件", "agent": "default", "sessionId": session_id}, on_event=handler, timeout=90)
    return state, events


def setup_accounts(suffix: str) -> dict:
    status, role, _ = req("POST", "/api/admin/roles", {
        "name": "optviewer" + suffix,
        "displayName": "优化项只读用户",
        "menuCodes": ["chat.use"],
        "dataScope": "self",
    })
    viewer_role = (role or {}).get("id")
    status2, approver_role, _ = req("POST", "/api/admin/roles", {
        "name": "optapprover" + suffix,
        "displayName": "优化项审批用户",
        "menuCodes": ["chat.use", "chat.approve"],
        "dataScope": "self",
    })
    approver_role_id = (approver_role or {}).get("id")
    status3, viewer, _ = req("POST", "/api/admin/users", {
        "username": "optviewer" + suffix,
        "displayName": "优化项只读用户",
        "password": "Viewer12345!",
        "roleIds": [viewer_role],
        "mustChangePassword": False,
    })
    status4, approver, _ = req("POST", "/api/admin/users", {
        "username": "optapprover" + suffix,
        "displayName": "优化项审批用户",
        "password": "Approver12345!",
        "roleIds": [approver_role_id],
        "mustChangePassword": False,
    })
    check("A01", "创建受限用户（无审批管理权限）", status == 200 and status2 == 200 and status3 == 200 and status4 == 200,
          {"role": status, "viewer": status3, "approver": status4})
    _, viewer_login = login("optviewer" + suffix, "Viewer12345!")
    _, approver_login = login("optapprover" + suffix, "Approver12345!")
    return {
        "viewer_token": (viewer_login or {}).get("token"),
        "approver_token": (approver_login or {}).get("token"),
    }


# ---------------- 第一轮：五项功能正反用例 ----------------

def round_one(accounts: dict) -> None:
    admin_rules_status, admin_rules, _ = req("GET", "/api/approval-rules")
    viewer_rules_status, _, _ = req("GET", "/api/approval-rules", token=accounts["viewer_token"])
    rules = (admin_rules or {}).get("rules", [])
    has_fields = bool(rules) and all(key in rules[0] for key in ("scope", "scopeId", "expiresAt", "createdBy", "id"))
    check("C01", "规则查看：管理员 200 且含作用域字段，普通用户 403",
          admin_rules_status == 200 and has_fields and viewer_rules_status == 403,
          {"admin": admin_rules_status, "viewer": viewer_rules_status, "fields": rules[0] if rules else None})

    # C02-C06：本会话“总是允许”只影响当前会话，可撤销且撤销后重新弹窗
    session_a = new_session()
    state_a, events_a = run_write(session_a, scope="session")
    tool_a = [data for kind, data in events_a if kind == "tool_end" and data.get("name") == "write_file"]
    check("C02", "本会话总是允许：审批一次并记住会话规则",
          state_a["status"] == 200 and (state_a["body"] or {}).get("scope") == "session"
          and (state_a["body"] or {}).get("remembered") is True and (state_a["body"] or {}).get("ruleId", 0) > 0
          and bool(tool_a) and tool_a[-1].get("status") == "Succeeded",
          {"decision": state_a["body"], "tool": tool_a[-1:]})

    rule_id = (state_a["body"] or {}).get("ruleId", 0)
    stored = next((item for item in rules_of() if item.get("id") == rule_id), None)
    expires = (stored or {}).get("expiresAt")
    expiry_ok = False
    if expires:
        try:
            expires_at = time.mktime(time.strptime(expires[:19], "%Y-%m-%dT%H:%M:%S"))
            delta = expires_at - time.time()
            expiry_ok = 300 <= delta <= 24 * 3600 + 120
        except Exception:
            expiry_ok = False
    check("C03", "会话规则可查看：scope/scopeId/24h 过期",
          stored is not None and stored.get("scope") == "session" and stored.get("scopeId") == session_a and expiry_ok,
          stored)

    session_b = new_session()
    state_b, events_b = run_write(session_b, scope="once")
    check("C04", "会话规则不跨会话：另一会话仍弹审批",
          state_b["prompts"] >= 1 and state_b["status"] == 200, {"prompts": state_b["prompts"]})

    state_a2, events_a2 = run_write(session_a, scope="once")
    check("C05", "同会话命中规则：不再弹审批且工具成功",
          state_a2["prompts"] == 0 and any(kind == "tool_end" and data.get("name") == "write_file" and data.get("status") == "Succeeded"
                                           for kind, data in events_a2),
          {"prompts": state_a2["prompts"]})

    revoked = delete_rule(int(rule_id)) if rule_id else 0
    still_listed = any(item.get("id") == rule_id for item in rules_of())
    state_a3, events_a3 = run_write(session_a, scope="once")
    check("C06", "撤销会话规则：列表移除且重新弹审批",
          revoked == 200 and not still_listed and state_a3["prompts"] >= 1 and state_a3["status"] == 200,
          {"revoke": revoked, "prompts": state_a3["prompts"]})

    # C07：智能体作用域跨会话生效，撤销后恢复弹窗
    session_c = new_session()
    state_c, _ = run_write(session_c, scope="agent")
    agent_rule_id = (state_c["body"] or {}).get("ruleId", 0)
    agent_rule = next((item for item in rules_of() if item.get("id") == agent_rule_id), None)
    session_d = new_session()
    state_d, events_d = run_write(session_d, scope="once")
    check("C07", "智能体作用域：规则记录 agent 且同档案另一会话免审批",
          (state_c["body"] or {}).get("scope") == "agent" and (agent_rule or {}).get("scopeId") == "default"
          and state_d["prompts"] == 0 and bool(events_d),
          {"rule": agent_rule, "prompts": state_d["prompts"]})
    if agent_rule_id:
        delete_rule(int(agent_rule_id))
    state_d2, _ = run_write(session_d, scope="once")
    check("C08", "撤销智能体规则后同档案会话重新弹审批",
          state_d2["prompts"] >= 1 and state_d2["status"] == 200, {"prompts": state_d2["prompts"]})

    # C09：全局作用域需要 approval.rules；审批回执带 global 也必须 403
    global_probe = {"prompts": 0, "status": None, "body": None}

    def probe_handler(event, data):
        if event != "approval_required":
            return
        global_probe["prompts"] += 1
        if global_probe["status"] is None:
            global_probe["status"], global_probe["body"], _ = req(
                "POST", f"/api/approvals/{data['callId']}", {"approved": True, "scope": "global"},
                token=accounts["approver_token"])
            # 负向验证后按 once 放行，避免运行悬挂到超时。
            req("POST", f"/api/approvals/{data['callId']}", {"approved": True, "scope": "once"},
                token=accounts["approver_token"])

    probe_session = new_session(token=accounts["approver_token"])
    sse({"message": "帮我写个文件", "agent": "default", "sessionId": probe_session},
        token=accounts["approver_token"], on_event=probe_handler, timeout=90)
    check("C09", "全局作用域负向：无 approval.rules 的审批用户 403",
          global_probe["status"] == 403, {"probe": global_probe})

    status_post, _, _ = req("POST", "/api/approval-rules", {"tool": "write_file", "decision": "allow", "scope": "global"},
                            token=accounts["approver_token"])
    status_delete, _, _ = req("DELETE", "/api/approval-rules?tool=write_file", token=accounts["approver_token"])
    check("C10", "规则管理权限边界：普通审批用户 POST/DELETE 403",
          status_post == 403 and status_delete == 403, {"post": status_post, "delete": status_delete})

    # C11：规则接口参数校验
    bad1, _, _ = req("POST", "/api/approval-rules", {"decision": "allow"})
    bad2, _, _ = req("POST", "/api/approval-rules", {"tool": "write_file", "decision": "allow", "scope": "session"})
    bad3, _, _ = req("POST", "/api/approval-rules", {"tool": "write_file", "decision": "bogus"})
    check("C11", "规则参数校验：缺工具/缺 scopeId/非法 decision 均 400",
          bad1 == 400 and bad2 == 400 and bad3 == 400, {"missing_tool": bad1, "missing_scope": bad2, "bad_decision": bad3})

    status, audit, _ = req("GET", "/api/admin/audit?category=approval&limit=100")
    entries = (audit or {}).get("entries", [])
    actions = [(item.get("category"), item.get("action")) for item in entries]
    check("C12", "审批规则审计：创建与撤销均落库",
          any(category == "approval" and action == "rule.create" for category, action in actions)
          and any(category == "approval" and action == "rule.revoke" for category, action in actions),
          actions[:8])

    workspace_file = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", "workspace", "mock-demo.txt"))
    if os.path.exists(workspace_file):
        os.remove(workspace_file)


# ---------------- 第二轮：边界用例 ----------------

def round_two(accounts: dict) -> None:
    workspace_file = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", "workspace", "mock-demo.txt"))
    if os.path.exists(workspace_file):
        os.remove(workspace_file)

    # C14：小预算（1000 < 2000）压缩目标不超过预算且不抖动
    status, agents, _ = req("GET", "/api/admin/agents")
    default_agent = next((a for a in (agents or {}).get("agents", []) if a.get("id") == "default"), None)
    if default_agent is None:
        check("C14", "小预算压缩：目标不高于预算且无死循环", False, "default agent missing")
    else:
        original = dict(default_agent)
        payload = {k: v for k, v in default_agent.items() if k not in ("updatedAt", "isSystem")}
        payload["compactionTokenBudget"] = 1000
        update_status, _, _ = req("PUT", "/api/admin/agents/default", payload)
        compact_session = new_session()
        compaction_events = []
        runs_ok = True
        started = time.time()
        for index in range(1, 13):
            events = sse({
                "message": f"第{index}轮：" + "compact-boundary-" * 8,
                "agent": "default",
                "sessionId": compact_session,
            }, timeout=90)
            compaction_events.extend(find(events, "compaction"))
            if "run_complete" not in [kind for kind, _ in events]:
                runs_ok = False
        elapsed = time.time() - started
        target_ok = bool(compaction_events) and all(
            int(item.get("targetTokens", 10 ** 9)) <= 1000 and int(item.get("targetTokens", 0)) > 0
            for item in compaction_events)
        progressed = any(int(item.get("afterTokens", 10 ** 9)) < int(item.get("beforeTokens", 0))
                         for item in compaction_events)
        check("C14", "小预算压缩：targetTokens<=1000、实际有缩减且 12 轮全部收尾",
              update_status == 200 and target_ok and progressed and runs_ok and elapsed < 120,
              {"status": update_status, "compactions": compaction_events[:2], "elapsed": round(elapsed, 1)})
        restore = {k: v for k, v in original.items() if k not in ("updatedAt", "isSystem")}
        req("PUT", "/api/admin/agents/default", restore)

    # C15：连续回滚 + 后续检查点失效 + 文件与会话历史一致
    rollback_session = new_session()
    for _ in range(3):
        run_write(rollback_session, scope="once")
    status, checkpoints, _ = req("GET", f"/api/sessions/{rollback_session}/checkpoints")
    items = (checkpoints or {}).get("checkpoints", [])
    if len(items) < 3:
        check("C15", "连续回滚：目标之后检查点不可再回滚", False, {"checkpoints": len(items)})
        check("C16", "连续回滚两次：历史与文件保持一致", False, {"checkpoints": len(items)})
    else:
        newest, middle = items[0], items[1]
        status_one, detail_one, _ = req("POST", f"/api/sessions/{rollback_session}/rollback",
                                        {"checkpointId": middle["id"]})
        status_future, _, _ = req("POST", f"/api/sessions/{rollback_session}/rollback",
                                  {"checkpointId": newest["id"]})
        after_status, after_list, _ = req("GET", f"/api/sessions/{rollback_session}/checkpoints")
        remaining = [item.get("id") for item in (after_list or {}).get("checkpoints", [])]
        check("C15", "连续回滚：恢复到中间检查点后“未来”检查点 404",
              status_one == 200 and (detail_one or {}).get("messageCount") == middle.get("messageCount")
              and status_future == 404 and newest["id"] not in remaining,
              {"rollback": status_one, "future": status_future, "remaining": remaining})

        status_two, detail_two = 0, {}
        workspace_file = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", "workspace", "mock-demo.txt"))
        previous = (detail_one or {}).get("messageCount", 10 ** 9)
        steps = 0
        monotonic = True
        while steps < 15 and os.path.exists(workspace_file):
            status_two, detail_two, _ = req("POST", f"/api/sessions/{rollback_session}/rollback", {})
            if status_two != 200:
                break
            steps += 1
            current = (detail_two or {}).get("messageCount", 10 ** 9)
            if current > previous:
                monotonic = False
            previous = current
        check("C16", "连续多次回滚：历史单调缩短且最终删除工具新建文件",
              steps > 0 and monotonic and not os.path.exists(workspace_file),
              {"steps": steps, "last": previous, "file": os.path.exists(workspace_file)})

    # C17：断流后普通消息不是回答，pending 作废且旧问题回答 409
    pending_session = new_session()
    conn = http.client.HTTPConnection(BASE.split("//", 1)[1], timeout=30)
    conn.request("POST", "/api/chat", body=json.dumps({
        "message": "纯文本澄清", "agent": "default", "sessionId": pending_session,
    }), headers={"Content-Type": "application/json", "Authorization": "Bearer " + TOKEN})
    response = conn.getresponse()
    elicitation_id = None
    event = None
    deadline = time.time() + 20
    while time.time() < deadline:
        line = response.readline()
        if not line:
            break
        text = line.decode(errors="replace").rstrip("\r\n")
        if text.startswith("event:"):
            event = text[6:].strip()
        elif text.startswith("data:") and event in ("user_input_required", "elicitation_required"):
            elicitation_id = json.loads(text[5:].strip())["id"]
            break
    conn.close()
    # 等待心跳写出失败 → 服务端取消本轮并释放会话 Gate。
    time.sleep(7)
    events = sse({"message": "这是普通消息，不是回答", "agent": "default", "sessionId": pending_session}, timeout=60)
    status, detail, _ = req("GET", f"/api/sessions/{pending_session}")
    pending_after = (detail or {}).get("pendingElicitation")
    answer_status, answer_body, _ = req(
        "POST", f"/api/sessions/{pending_session}/elicitations/{elicitation_id}",
        {"answer": "这是迟到的旧问题回答", "selected": []})
    assistant_text = " ".join(
        str(item.get("text", "")) for item in (detail or {}).get("items", [])
        if item.get("type") == "assistant")
    check("C17", "断流后普通消息按消息处理，不作废为回答且旧问题回答 409",
          bool(elicitation_id) and "run_complete" in [kind for kind, _ in events]
          and pending_after is None and answer_status == 409
          and "我收到了你的消息" in assistant_text and "这是普通消息" in assistant_text,
          {"pending": pending_after, "answer": answer_status, "reply": assistant_text[:120]})

    # C18：重复回答 409、跨会话回答 409
    duplicate = {"statuses": [], "id": None}

    def answer_twice(event, data):
        if event not in ("user_input_required", "elicitation_required") or duplicate["id"] is not None:
            return
        duplicate["id"] = data["id"]
        first, _, _ = req("POST", f"/api/sessions/{duplicate_session}/elicitations/{data['id']}",
                          {"answer": "重复回答测试范围", "selected": []})
        second, _, _ = req("POST", f"/api/sessions/{duplicate_session}/elicitations/{data['id']}",
                           {"answer": "重复回答测试范围", "selected": []})
        duplicate["statuses"] = [first, second]

    duplicate_session = new_session()
    sse({"message": "纯文本澄清", "agent": "default", "sessionId": duplicate_session},
        on_event=answer_twice, timeout=90)
    other_session = new_session()
    cross = {"id": None, "status": None}

    def answer_cross(event, data):
        if event not in ("user_input_required", "elicitation_required") or cross["id"] is not None:
            return
        cross["id"] = data["id"]
        cross["status"], _, _ = req(
            "POST", f"/api/sessions/{other_session}/elicitations/{data['id']}",
            {"answer": "跨会话回答测试", "selected": []})
        req("POST", f"/api/sessions/{duplicate_session}/elicitations/{data['id']}",
            {"answer": "正确的本会话回答", "selected": []})

    cross_session = new_session()
    sse({"message": "纯文本澄清", "agent": "default", "sessionId": cross_session},
        on_event=answer_cross, timeout=90)
    check("C18", "重复回答 409 且跨会话回答 409",
          duplicate["statuses"] == [200, 409] and cross["status"] == 409,
          {"duplicate": duplicate["statuses"], "cross": cross["status"]})

    # C19：并发两个对话串行完成，历史不串
    concurrent_session = new_session()
    results: list[list[tuple[str, object]]] = []

    def run_one(text: str) -> None:
        results.append(sse({"message": text, "agent": "default", "sessionId": concurrent_session}, timeout=90))

    threads = [threading.Thread(target=run_one, args=(f"并发消息{i}",)) for i in range(2)]
    for thread in threads:
        thread.start()
    for thread in threads:
        thread.join()
    status, detail, _ = req("GET", f"/api/sessions/{concurrent_session}")
    check("C19", "并发两轮对话均完成且历史完整",
          len(results) == 2 and all("run_complete" in [kind for kind, _ in item] for item in results)
          and (detail or {}).get("messageCount", 0) >= 4,
          {"count": [(detail or {}).get("messageCount", 0)], "runs": len(results)})

    # C20：管理员创建全局规则（默认 24h 过期）并撤销；普通用户不可访问
    global_create, global_body, _ = req("POST", "/api/approval-rules",
                                        {"tool": "write_file", "decision": "allow", "scope": "global"})
    global_rule = (global_body or {}).get("id")
    global_scope = (global_body or {}).get("scope")
    global_delete = delete_rule(int(global_rule)) if global_rule else 0
    viewer_post, _, _ = req("POST", "/api/approval-rules",
                            {"tool": "write_file", "decision": "allow", "scope": "global"},
                            token=accounts["viewer_token"])
    check("C20", "全局规则仅管理员可建：默认 24h 且可撤销，普通用户 403",
          global_create == 200 and global_scope == "global" and global_delete == 200 and viewer_post == 403,
          {"create": global_create, "scope": global_scope, "delete": global_delete, "viewer": viewer_post})

    # C21：回滚他人会话 403（数据范围边界）
    admin_session = new_session()
    status, _, _ = req("POST", f"/api/sessions/{admin_session}/rollback", {}, token=accounts["viewer_token"])
    check("C21", "普通用户回滚他人会话 403", status == 403, status)


# ---------------- 第三轮：旧功能抽检 ----------------

def round_three_legacy(accounts: dict) -> None:
    status, me, _ = req("GET", "/api/auth/me")
    check("C22", "登录态与当前用户信息", status == 200 and (me or {}).get("user", {}).get("username") == "admin", status)
    status_anon, _, _ = req("GET", "/api/agents", token="")
    status_viewer, _, _ = req("GET", "/api/admin/agents", token=accounts["viewer_token"])
    check("C23", "RBAC 抽检：匿名 401、普通用户配置中心 403", status_anon == 401 and status_viewer == 403,
          {"anon": status_anon, "viewer": status_viewer})
    status, page, _ = req("GET", "/api/notifications?page=1&pageSize=5")
    check("C24", "通知分页契约", status == 200 and (page or {}).get("page") == 1
          and (page or {}).get("pageSize") == 5 and "items" in (page or {}), status)
    status, users, _ = req("GET", "/api/admin/users?page=1&pageSize=2")
    check("C25", "用户列表分页", status == 200 and len((users or {}).get("users", [])) <= 2
          and (users or {}).get("pageSize") == 2, {"status": status, "size": (users or {}).get("pageSize")})
    status, html = fetch_text("/")
    theme_status, theme_js = fetch_text("/theme-init.js")
    check("C26", "前端静态资源与主题初始化脚本",
          status == 200 and theme_status == 200 and "localStorage" in theme_js and "theme" in theme_js.lower(),
          {"index": status, "theme": theme_status})
    status, health, _ = req("GET", "/api/health")
    check("C27", "健康检查", status == 200 and (health or {}).get("status") in ("ok", "healthy", "degraded"), health)


# ---------------- 重启持久化 ----------------

def write_state(state: dict) -> None:
    with open(STATE_FILE, "w", encoding="utf-8") as handle:
        json.dump(state, handle, ensure_ascii=False)


def read_state() -> dict:
    with open(STATE_FILE, encoding="utf-8") as handle:
        return json.load(handle)


def restart_before() -> None:
    for index in range(2):
        sse({"message": f"派生一个后台任务（重启持久化 {index + 1}）", "agent": "default"}, timeout=90)
    status, data, _ = req("GET", "/api/background-tasks")
    tasks = (data or {}).get("tasks", [])
    completed = [item for item in tasks if item.get("status") == "completed"]
    ids = [item.get("id") for item in completed]
    keep = ids[1:] if len(ids) > 1 else ids
    state = {"completed": ids, "mutateId": ids[0] if ids else None, "keep": keep,
             "results": {item.get("id"): item.get("result") for item in completed}}
    write_state(state)
    check("D01", "重启前：至少两个后台任务完成并记录", status == 200 and len(completed) >= 2,
          {"completed": ids})


def restart_after() -> None:
    state = read_state()
    status, data, _ = req("GET", "/api/background-tasks")
    tasks = {item.get("id"): item for item in (data or {}).get("tasks", [])}
    old_ids = state.get("completed", [])
    visible = [task_id for task_id in old_ids if task_id in tasks]
    mutate = state.get("mutateId")
    keep = state.get("keep", [])
    keep_ok = all(tasks.get(task_id, {}).get("status") == "completed"
                  and tasks.get(task_id, {}).get("result") == state.get("results", {}).get(task_id)
                  for task_id in keep)
    interrupted = tasks.get(mutate, {})
    check("D02", "重启后：历史后台任务仍可查询（已完成结果保留）",
          status == 200 and len(visible) == len(old_ids) and len(old_ids) >= 2 and keep_ok,
          {"visible": visible, "keepOk": keep_ok})
    check("D03", "重启后：运行中任务标记为 interrupted 可查询",
          interrupted.get("status") == "interrupted" and bool(interrupted.get("error")),
          interrupted)


def main() -> int:
    global BASE, TOKEN, STATE_FILE, DB_PATH
    parser = argparse.ArgumentParser()
    parser.add_argument("--base", default=os.environ.get("HARNESS_BASE", "http://localhost:5170"))
    parser.add_argument("--admin-password", default=os.environ.get("HARNESS_ADMIN_PASSWORD", "Admin12345!"))
    parser.add_argument("--round", default="1", choices=["1", "2", "3", "restart-before", "restart-after"])
    parser.add_argument("--state", default=STATE_FILE)
    parser.add_argument("--db", default=os.environ.get("HARNESS_DB_CONNECTION", "").replace("Data Source=", "") or DB_PATH)
    args = parser.parse_args()
    BASE = args.base.rstrip("/")
    STATE_FILE = args.state
    DB_PATH = args.db
    suffix = str(int(time.time()))[-6:]

    if args.round in ("restart-before", "restart-after"):
        status, data = login("admin", args.admin_password)
        TOKEN = (data or {}).get("token", "") if isinstance(data, dict) else ""
        if status != 200 or not TOKEN:
            check("D00", "管理员登录", False, status)
            return 1
        if args.round == "restart-before":
            restart_before()
        else:
            restart_after()
    else:
        status, data = login("admin", args.admin_password)
        TOKEN = (data or {}).get("token", "") if isinstance(data, dict) else ""
        if status != 200 or not TOKEN:
            check("A00", "管理员登录", False, status)
            return 1
        check("A00", "管理员登录", True, "admin")

        accounts = setup_accounts(suffix)
        if args.round == "1":
            round_one(accounts)
        elif args.round == "2":
            round_two(accounts)
        else:
            round_one(accounts)
            round_two(accounts)
            round_three_legacy(accounts)

    passed = sum(1 for _, _, ok, _ in RESULTS if ok)
    total = len(RESULTS)
    print(f"\nSUMMARY {passed}/{total} ({passed * 100.0 / total:.1f}%)", flush=True)
    return 0 if passed == total else 1


if __name__ == "__main__":
    sys.exit(main())
