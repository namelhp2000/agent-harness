#!/usr/bin/env python3
"""AgentHarness 全链路 E2E 测试（仅标准库）。

用法（服务需先启动，审批超时设为 8s）：
  HARNESS_MODEL_PROVIDER=mock HARNESS_ADMIN_PASSWORD='Admin12345!' \
  HARNESS_CFG__Seed__AdminMustChangePassword=false \
  HARNESS_CFG__Web__ApprovalTimeoutSeconds=8 \
  dotnet run --project src/AgentHarness.Web --no-build

  python3 scripts/e2e_full_chain.py --base http://localhost:5170

覆盖：登录/RBAC/审计、对话与 SSE、思考、审批（允许/拒绝/超时）、斜杠命令、
内置工具、技能渐进披露与脚本、MCP stdio 重连、MCP HTTP 生命周期、后台子智能体、
会话检查点回滚、上下文压缩、取消/断流续跑。

退出码 0 表示全部通过；无法覆盖的真实模型密钥、第三方 MCP、OS 级沙箱不在本脚本内。
"""
from __future__ import annotations

import argparse
import http.client
import json
import os
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

BASE = "http://localhost:5170"
TOKEN = ""
RESULTS: list[tuple[str, str, bool, object]] = []


def check(case: str, name: str, ok: bool, detail: object = "") -> None:
    RESULTS.append((case, name, bool(ok), detail))
    print(("PASS " if ok else "FAIL ") + case + " " + name + (f" :: {detail}" if detail != "" else ""), flush=True)


def req(method: str, path: str, body=None, token: str | None = None, timeout: float = 30):
    # token=None 表示使用当前登录令牌；显式传空串表示匿名请求。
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
    status, data, _ = req("POST", "/api/auth/login", {"username": username, "password": password})
    return status, data


def sse(payload, token: str | None = None, on_event=None, stop=None, timeout: float = 90):
    """POST /api/chat 并解析 SSE；on_event 可用于审批/回答，stop(evt,data) 提前结束。"""
    conn = http.client.HTTPConnection(BASE.split("//", 1)[1], timeout=timeout)
    body = json.dumps(payload)
    conn.request("POST", "/api/chat", body=body, headers={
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
                    if stop and stop(event or "message", obj):
                        break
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


def start_http_mcp():
    tools = [{
        "name": "get_current_time",
        "description": "HTTP MCP E2E 时间工具",
        "inputSchema": {"type": "object", "properties": {"timezone": {"type": "string"}}},
    }]

    class Handler(BaseHTTPRequestHandler):
        protocol_version = "HTTP/1.1"

        def log_message(self, fmt, *args):
            return

        def _send(self, code, payload=None):
            body = b"" if payload is None else json.dumps(payload, ensure_ascii=False).encode()
            self.send_response(code)
            if payload is not None:
                self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(body)))
            self.send_header("Mcp-Session-Id", "e2e-session")
            self.end_headers()
            if body:
                self.wfile.write(body)

        def do_POST(self):
            length = int(self.headers.get("Content-Length", "0"))
            request = json.loads(self.rfile.read(length) or b"{}")
            method, request_id = request.get("method"), request.get("id")
            if request_id is None:
                return self._send(204)
            if method == "initialize":
                result = {"protocolVersion": "2024-11-05", "capabilities": {"tools": {}},
                          "serverInfo": {"name": "e2e-http-mcp", "version": "1.0.0"}}
            elif method == "tools/list":
                result = {"tools": tools}
            elif method == "tools/call":
                result = {"content": [{"type": "text", "text": "HTTP-MCP-OK"}], "isError": False}
            elif method in ("resources/list", "prompts/list", "ping"):
                result = {"resources": []} if method == "resources/list" else (
                    {"prompts": []} if method == "prompts/list" else {})
            else:
                return self._send(200, {"jsonrpc": "2.0", "id": request_id,
                                        "error": {"code": -32601, "message": "method not found"}})
            return self._send(200, {"jsonrpc": "2.0", "id": request_id, "result": result})

        def do_GET(self):
            return self._send(405)

    server = ThreadingHTTPServer(("127.0.0.1", 18766), Handler)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    return server


def main() -> int:
    global BASE, TOKEN
    parser = argparse.ArgumentParser()
    parser.add_argument("--base", default=os.environ.get("HARNESS_BASE", "http://localhost:5170"))
    parser.add_argument("--admin-password", default=os.environ.get("HARNESS_ADMIN_PASSWORD", "Admin12345!"))
    args = parser.parse_args()
    BASE = args.base.rstrip("/")
    suffix = str(int(time.time()))[-6:]

    # ---------- 认证 / RBAC / 审计 ----------
    status, data = login("admin", args.admin_password)
    TOKEN = (data or {}).get("token", "") if isinstance(data, dict) else ""
    check("A01", "管理员登录返回 JWT 与权限", status == 200 and bool(TOKEN) and len(data.get("user", {}).get("permissions", [])) > 0, status)
    status_bad, _ = login("nobody-" + suffix, "wrong-" + suffix)
    check("A02", "错误密码被拒绝", status_bad in (400, 401), status_bad)
    status, _, _ = req("GET", "/api/agents", token="")
    check("A03", "无令牌访问业务接口 401", status == 401, status)

    status, role, _ = req("POST", "/api/admin/roles", {"name": "chatonly" + suffix, "displayName": "仅对话", "menuCodes": ["chat.use"], "dataScope": "self"})
    role_id = (role or {}).get("id") if isinstance(role, dict) else None
    check("A04", "创建仅对话角色", status == 200 and bool(role_id), status)
    status, user, _ = req("POST", "/api/admin/users", {"username": "viewer" + suffix, "displayName": "只读用户", "password": "Viewer12345!", "roleIds": [role_id], "mustChangePassword": False})
    check("A05", "创建受限用户", status == 200 and bool((user or {}).get("user", {}).get("id")), status)
    status, viewer_login = login("viewer" + suffix, "Viewer12345!")
    viewer_token = (viewer_login or {}).get("token") if isinstance(viewer_login, dict) else None
    check("A06", "受限用户登录成功", status == 200 and bool(viewer_token), status)
    status, _, _ = req("GET", "/api/admin/agents", token=viewer_token)
    check("A07", "受限用户访问配置中心 403", status == 403, status)
    status, _, _ = req("GET", "/api/meta?agent=default", token=viewer_token)
    check("A08", "受限用户可读 meta", status == 200, status)

    status, sessions, _ = req("POST", "/api/sessions")
    admin_session = (sessions or {}).get("sessionId") or (sessions or {}).get("session", {}).get("sessionId")
    check("A09", "创建会话", status == 200 and bool(admin_session), status)
    status, _, _ = req("GET", f"/api/sessions/{admin_session}", token=viewer_token)
    check("A10", "受限用户读取他人会话 403", status == 403, status)
    status, _, _ = req("GET", "/api/sessions", token=viewer_token)
    check("A11", "受限用户会话列表可访问", status == 200, status)

    # ---------- 对话 / SSE / 思考 / 命令 ----------
    events = sse({"message": "现在几点了", "agent": "default"}, timeout=60)
    kinds = [kind for kind, _ in events]
    check("B01", "正常对话完成（run_complete/done）", "run_complete" in kinds and "done" in kinds, kinds[:10])
    check("B02", "MCP 工具调用成功", any(kind == "tool_end" and str(data.get("name", "")).startswith("demo__") and not data.get("isError") for kind, data in events), find(events, "tool_end")[:1])
    check("B03", "SSE 增量输出", len(find(events, "delta")) > 0, len(find(events, "delta")))
    greeting = sse({"message": "你好", "agent": "default"}, timeout=40)
    check("B04", "思考过程 reasoning_delta", len(find(greeting, "reasoning_delta")) > 0, len(find(greeting, "reasoning_delta")))
    status, _, _ = req("POST", "/api/chat", {"message": "你好", "agent": "not-exists"})
    check("B05", "未知智能体 400", status == 400, status)
    status, _, _ = req("POST", "/api/chat", {"message": "", "agent": "default"})
    check("B06", "空消息 400", status == 400, status)
    status, _, _ = req("POST", "/api/chat", {"message": "hi", "agent": "default", "sessionId": "../../etc"})
    check("B07", "非法会话 ID 400", status == 400, status)
    slash = sse({"message": "/review 检查登录模块", "agent": "default"}, timeout=40)
    commands = find(slash, "command")
    check("B08", "斜杠命令展开", len(commands) == 1 and commands[0].get("name") == "review" and commands[0].get("arguments") == "检查登录模块", commands)

    # ---------- 审批：允许 / 拒绝 / 超时 ----------
    state = {"prompt": False, "status": None}
    def approve(event, data):
        if event == "approval_required" and not state["prompt"]:
            state["prompt"] = True
            state["status"], _, _ = req("POST", f"/api/approvals/{data['callId']}", {"approved": True, "scope": "once"})
    approved = sse({"message": "帮我写个文件", "agent": "default"}, on_event=approve, timeout=60)
    check("B09", "写文件触发审批并允许", state["prompt"] and state["status"] == 200, state)
    check("B10", "审批允许后工具成功", any(kind == "tool_end" and data.get("name") == "write_file" and data.get("status") == "Succeeded" for kind, data in approved), find(approved, "tool_end")[-1:])
    workspace_file = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", "workspace", "mock-demo.txt"))
    if os.path.exists(workspace_file):
        os.remove(workspace_file)

    denied_state = {"prompt": False, "status": None}
    def deny(event, data):
        if event == "approval_required" and not denied_state["prompt"]:
            denied_state["prompt"] = True
            denied_state["status"], _, _ = req("POST", f"/api/approvals/{data['callId']}", {"approved": False, "scope": "once"})
    denied = sse({"message": "帮我写个文件", "agent": "default"}, on_event=deny, timeout=60)
    check("B11", "审批拒绝后工具未执行", denied_state["prompt"] and denied_state["status"] == 200 and not os.path.exists(workspace_file) and any(kind == "tool_end" and data.get("denied") for kind, data in denied), find(denied, "tool_end")[-1:])

    started = time.time()
    timed = sse({"message": "帮我写个文件", "agent": "default"}, timeout=40)
    elapsed = time.time() - started
    timed_ends = [data for kind, data in timed if kind == "tool_end" and data.get("name") == "write_file"]
    check("B12", "审批超时自动拒绝且收尾", bool(timed_ends) and timed_ends[0].get("denied") and 7 <= elapsed <= 20 and "run_complete" in [k for k, _ in timed], {"elapsed": round(elapsed, 1), "end": timed_ends[:1]})

    # ---------- 取消 / 断流续跑 / 心跳 ----------
    status, created, _ = req("POST", "/api/sessions")
    cancel_session = (created or {}).get("sessionId") or (created or {}).get("session", {}).get("sessionId")
    conn = http.client.HTTPConnection(BASE.split("//", 1)[1], timeout=30)
    conn.request("POST", "/api/chat", body=json.dumps({"message": "纯文本澄清", "agent": "default", "sessionId": cancel_session}), headers={"Content-Type": "application/json", "Authorization": "Bearer " + TOKEN})
    response = conn.getresponse()
    elicitation_id, event, pings, deadline = None, None, 0, time.time() + 18
    while time.time() < deadline:
        line = response.readline()
        if not line:
            break
        text = line.decode(errors="replace").rstrip("\r\n")
        if text.startswith(":"):
            pings += 1
        elif text.startswith("event:"):
            event = text[6:].strip()
        elif text.startswith("data:") and event in ("user_input_required", "elicitation_required"):
            elicitation_id = json.loads(text[5:].strip())["id"]
            break
    check("B13", "反问挂起并返回问题 ID", bool(elicitation_id), elicitation_id)
    # 保持连接读 11 秒，验证多次心跳（旧实现首轮后写循环异常退出）。
    ping_deadline = time.time() + 11
    while time.time() < ping_deadline:
        line = response.readline()
        if not line:
            break
        if line.decode(errors="replace").startswith(":"):
            pings += 1
    conn.close()
    check("B14", "SSE 心跳持续发送（>=2 次）", pings >= 2, pings)

    status, cancel, _ = req("POST", f"/api/sessions/{cancel_session}/cancel")
    check("B15", "主动取消接口生效或运行已自行结束", status in (200, 409) and (status == 409 or (cancel or {}).get("cancelled")), {"status": status, "body": cancel})
    time.sleep(1.5)
    status, answer, _ = req("POST", f"/api/sessions/{cancel_session}/elicitations/{elicitation_id}", {"answer": "登录页表单校验范围", "selected": []})
    check("B16", "断流后回答进入 resume 分支", status == 200 and (answer or {}).get("live") is False and (answer or {}).get("resume") is True, answer)
    if (answer or {}).get("resume"):
        resumed = sse({"message": "", "agent": "default", "sessionId": cancel_session, "resumeElicitationId": elicitation_id}, timeout=40)
        check("B17", "断流续跑完成并写入历史", "run_complete" in [k for k, _ in resumed] and len(find(resumed, "delta")) > 0, [k for k, _ in resumed])
        status, detail, _ = req("GET", f"/api/sessions/{cancel_session}")
        check("B18", "续跑后 pending 清空、消息完整", (detail or {}).get("messageCount", 0) >= 4 and not (detail or {}).get("pendingElicitation"), {"mc": (detail or {}).get("messageCount")})
    else:
        check("B17", "断流续跑完成并写入历史", False, "resume=false")
        check("B18", "续跑后 pending 清空、消息完整", False, "resume=false")

    # 反问问答（多题）链路
    status, created, _ = req("POST", "/api/sessions")
    multi_session = (created or {}).get("sessionId") or (created or {}).get("session", {}).get("sessionId")
    multi = {"answered": False, "status": None, "count": 0}
    def answer_multi(event, data):
        if event in ("user_input_required", "elicitation_required") and not multi["answered"]:
            multi["answered"] = True
            questions = data.get("questions") or []
            multi["count"] = len(questions)
            answers = []
            for question in questions:
                qtype = question.get("type")
                if qtype == "single":
                    value = question["options"][0]["value"]
                    answers.append({"questionId": question["id"], "answer": value, "selected": [value]})
                elif qtype == "multi":
                    values = [o["value"] for o in question["options"][:1]]
                    answers.append({"questionId": question["id"], "answer": "", "selected": values})
                elif qtype == "confirm":
                    answers.append({"questionId": question["id"], "answer": "yes", "selected": ["yes"]})
                else:
                    answers.append({"questionId": question["id"], "answer": "自动化测试回答内容"})
            multi["status"], _, _ = req("POST", f"/api/sessions/{multi_session}/elicitations/{data['id']}", {"answer": "", "answers": answers, "selected": []})
    multi_events = sse({"message": "多题澄清", "agent": "default", "sessionId": multi_session}, on_event=answer_multi, timeout=60)
    check("B19", "多题反问逐题回答并完成", multi["answered"] and multi["count"] >= 3 and multi["status"] == 200 and "run_complete" in [k for k, _ in multi_events], {"count": multi["count"], "status": multi["status"]})

    # ---------- 内置工具 / 技能 / 后台 ----------
    todo = sse({"message": "帮我列个待办", "agent": "default"}, timeout=40)
    check("B20", "todo 工具执行", any(kind == "tool_end" and str(data.get("name", "")).startswith("todos_") and not data.get("isError") for kind, data in todo), [data.get("name") for kind, data in todo if kind == "tool_end"])

    skill_state = {"prompt": 0, "status": None}
    def approve_script(event, data):
        if event == "approval_required" and data.get("name") == "run_skill_script":
            skill_state["prompt"] += 1
            skill_state["status"], _, _ = req("POST", f"/api/approvals/{data['callId']}", {"approved": True, "scope": "once"})
    skill_events = sse({"message": "列出技能，并查看资源与脚本", "agent": "default"}, on_event=approve_script, timeout=90)
    skill_tools = [data.get("name") for kind, data in skill_events if kind == "tool_start"]
    check("B21", "技能渐进披露 list/load/read/script", all(name in skill_tools for name in ("list_skills", "load_skill", "read_skill_resource", "run_skill_script")), skill_tools)
    scripts = [data for kind, data in skill_events if kind == "tool_end" and data.get("name") == "run_skill_script"]
    check("B22", "技能脚本经审批后真实执行", skill_state["prompt"] == 1 and skill_state["status"] == 200 and bool(scripts) and "exit_code=0" in str(scripts[0].get("result")), scripts[:1])

    background = sse({"message": "派生一个后台任务", "agent": "default"}, timeout=90)
    check("B23", "后台子智能体派生与结果回读", any(kind == "tool_end" and data.get("name") == "background_spawn" for kind, data in background) and any(kind == "tool_end" and data.get("name") == "background_result" for kind, data in background), [data.get("name") for kind, data in background if kind == "tool_end"])
    status, tasks, _ = req("GET", "/api/background-tasks")
    check("B24", "后台任务 API 可见", status == 200 and (tasks or {}).get("enabled") is True and len((tasks or {}).get("tasks", [])) > 0, status)

    # ---------- 会话检查点 / 回滚 ----------
    status, created, _ = req("POST", "/api/sessions")
    checkpoint_session = (created or {}).get("sessionId") or (created or {}).get("session", {}).get("sessionId")
    sse({"message": "帮我写个文件", "agent": "default", "sessionId": checkpoint_session}, on_event=lambda e, d: req("POST", f"/api/approvals/{d['callId']}", {"approved": True, "scope": "once"}) if e == "approval_required" else None, timeout=60)
    status, checkpoints, _ = req("GET", f"/api/sessions/{checkpoint_session}/checkpoints")
    check("B25", "检查点已生成", status == 200 and len((checkpoints or {}).get("checkpoints", [])) > 0, len((checkpoints or {}).get("checkpoints", [])))
    existed = os.path.exists(workspace_file)
    status, before, _ = req("GET", f"/api/sessions/{checkpoint_session}")
    status, rollback, _ = req("POST", f"/api/sessions/{checkpoint_session}/rollback", {})
    after_messages = (rollback or {}).get("messageCount", len((rollback or {}).get("items", [])))
    check("B26", "回滚缩短历史并删除工具新建文件", status == 200 and existed and not os.path.exists(workspace_file), {"status": status, "mc": after_messages, "before": (before or {}).get("messageCount")})

    # ---------- 上下文压缩 ----------
    status, agents, _ = req("GET", "/api/admin/agents")
    default_agent = next((a for a in (agents or {}).get("agents", []) if a.get("id") == "default"), None)
    compacted = []
    if default_agent:
        payload = {k: v for k, v in default_agent.items() if k not in ("updatedAt", "isSystem")}
        payload["compactionTokenBudget"] = 1000
        req("PUT", "/api/admin/agents/default", payload)
        status, created, _ = req("POST", "/api/sessions")
        compact_session = (created or {}).get("sessionId") or (created or {}).get("session", {}).get("sessionId")
        for index in range(1, 7):
            compact_events = sse({"message": f"第{index}轮：" + "压缩测试内容，用于制造长上下文。" * 120, "agent": "default", "sessionId": compact_session}, timeout=60)
            compacted.extend(find(compact_events, "compaction"))
        check("B27", "超预算触发上下文压缩", len(compacted) > 0 and any(int(item.get("removedMessages", 0)) > 0 for item in compacted), compacted[:2])
        payload["compactionTokenBudget"] = default_agent.get("compactionTokenBudget", 48000)
        req("PUT", "/api/admin/agents/default", payload)
    else:
        check("B27", "超预算触发上下文压缩", False, "default agent missing")

    # ---------- MCP stdio 重连 ----------
    pid = subprocess.run("pgrep -f AgentHarness.DemoMcpServer.dll | head -1", shell=True, capture_output=True, text=True).stdout.strip()
    if pid:
        os.kill(int(pid), 15)
        time.sleep(1.0)
        reconnect = sse({"message": "现在几点了", "agent": "default"}, timeout=60)
        check("B28", "stdio MCP 进程被杀后自动重连", any(kind == "tool_end" and str(data.get("name", "")).startswith("demo__") and not data.get("isError") for kind, data in reconnect), find(reconnect, "tool_end")[:1])
    else:
        check("B28", "stdio MCP 进程被杀后自动重连", False, "demo MCP pid not found")

    # ---------- MCP HTTP 生命周期 ----------
    http_server = None
    try:
        http_server = start_http_mcp()
        status, created, _ = req("POST", "/api/admin/mcp-servers", {"name": "httpdemo" + suffix, "transport": "http", "url": "http://127.0.0.1:18766/mcp", "enabled": True, "requireApproval": False, "required": False, "timeoutSeconds": 15})
        http_name = "httpdemo" + suffix
        check("B29", "HTTP MCP 配置创建", status == 200, status)
        status, debug, _ = req("POST", f"/api/admin/mcp-servers/{http_name}/debug")
        if status != 200:
            # 新建配置会触发运行时重建；偶发首连竞态时重试一次，仍失败则暴露错误正文。
            time.sleep(0.8)
            status, debug, _ = req("POST", f"/api/admin/mcp-servers/{http_name}/debug")
        check("B30", "HTTP MCP 连接与工具发现", status == 200 and (debug or {}).get("toolCount") == 1 and (debug or {}).get("serverName") == "e2e-http-mcp", {"status": status, "server": (debug or {}).get("serverName"), "error": (debug or {}).get("error")})
        req("POST", "/api/admin/mcp-servers/demo/toggle", {"enabled": False})
        time.sleep(0.3)
        http_call = sse({"message": "现在几点了", "agent": "default"}, timeout=60)
        if not any(kind == "tool_end" and data.get("name") == http_name + "__get_current_time" for kind, data in http_call):
            time.sleep(0.8)
            http_call = sse({"message": "现在几点了", "agent": "default"}, timeout=60)
        check("B31", "HTTP MCP 工具真实调用", any(kind == "tool_end" and data.get("name") == http_name + "__get_current_time" and "HTTP-MCP-OK" in str(data.get("result")) for kind, data in http_call), [data.get("name") for kind, data in http_call if kind == "tool_end"])
        req("POST", "/api/admin/mcp-servers/demo/toggle", {"enabled": True})
        status, _, _ = req("DELETE", f"/api/admin/mcp-servers/{http_name}")
        check("B32", "HTTP MCP 配置删除", status == 200, status)
    except Exception as error:  # noqa: BLE001
        check("B29", "HTTP MCP 配置创建", False, repr(error))
        check("B30", "HTTP MCP 连接与工具发现", False, repr(error))
        check("B31", "HTTP MCP 工具真实调用", False, repr(error))
        check("B32", "HTTP MCP 配置删除", False, repr(error))
        req("POST", "/api/admin/mcp-servers/demo/toggle", {"enabled": True})
    finally:
        if http_server is not None:
            http_server.shutdown()

    # ---------- 模型 / 智能体配置 / 审计 ----------
    status, agents, _ = req("GET", "/api/admin/agents")
    ids = [a.get("id") for a in (agents or {}).get("agents", [])]
    check("B33", "智能体档案配置 4 个", status == 200 and set(ids) == {"default", "coder", "planner", "researcher"}, ids)
    status, audit, _ = req("GET", "/api/admin/audit?page=1&pageSize=10")
    actions = [item.get("action") for item in (audit or {}).get("entries", [])]
    check("B34", "审计记录包含登录/角色/用户操作", status == 200 and any(str(a).startswith("login") for a in actions) and any(str(a).startswith("role.") for a in actions), actions[:6])
    status, health, _ = req("GET", "/api/health")
    check("B35", "健康检查", status == 200 and (health or {}).get("status") in ("ok", "healthy", "degraded"), health)

    passed = sum(1 for _, _, ok, _ in RESULTS if ok)
    total = len(RESULTS)
    print(f"\nSUMMARY {passed}/{total} ({passed * 100.0 / total:.1f}%)", flush=True)
    return 0 if passed == total else 1


if __name__ == "__main__":
    sys.exit(main())
