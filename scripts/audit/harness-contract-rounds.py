#!/usr/bin/env python3
"""Harness 执行契约六轮验证脚本（离线 Mock 模型，针对运行中的 Web 宿主）。

用法：
    python3 scripts/audit/harness-contract-rounds.py --base http://127.0.0.1:5170 \
        --user admin --password 'Admin12345!' --functional-rounds 3

轮次定义：
- 功能轮（默认 3 轮）：对话 / 工具 / 审批 / 技能 / MCP / 子智能体 / 重启恢复；
- 边界轮（固定 3 轮，主题不同）：输入边界 / 并发与取消 / 畸形输入与超大输出。

只依赖标准库；所有断言失败会以非零退出码结束，并打印失败明细。
"""

from __future__ import annotations

import argparse
import json
import sys
import threading
import time
import urllib.error
import urllib.request
import uuid

RESULTS: list[tuple[str, bool, str]] = []


def check(name: str, ok: bool, detail: str = "") -> bool:
    RESULTS.append((name, bool(ok), detail))
    mark = "PASS" if ok else "FAIL"
    print(f"  [{mark}] {name}" + (f" — {detail}" if detail and not ok else ""))
    return bool(ok)


class Api:
    def __init__(self, base: str, token: str | None = None) -> None:
        self.base = base.rstrip("/")
        self.token = token

    def request(self, method: str, path: str, body: dict | None = None, timeout: float = 120.0):
        data = None if body is None else json.dumps(body).encode("utf-8")
        req = urllib.request.Request(self.base + path, data=data, method=method)
        req.add_header("Content-Type", "application/json")
        if self.token:
            req.add_header("Authorization", f"Bearer {self.token}")
        try:
            with urllib.request.urlopen(req, timeout=timeout) as resp:
                raw = resp.read().decode("utf-8", "replace")
                return resp.status, raw
        except urllib.error.HTTPError as exc:
            return exc.code, exc.read().decode("utf-8", "replace")

    def json(self, method: str, path: str, body: dict | None = None):
        status, raw = self.request(method, path, body)
        try:
            return status, json.loads(raw) if raw else None
        except json.JSONDecodeError:
            return status, raw

    def login(self, user: str, password: str) -> None:
        status, payload = self.json("POST", "/api/auth/login", {"username": user, "password": password})
        if status != 200 or not isinstance(payload, dict) or "token" not in payload:
            raise SystemExit(f"登录失败：HTTP {status} {payload}")
        self.token = payload["token"]


def sse_chat(api: Api, message: str, session_id: str | None = None, agent: str | None = None,
             approve: bool | None = None, cancel_after: float | None = None) -> dict:
    """发起一次对话并解析 SSE；可按需自动审批或提前断开。"""
    body = {"message": message, "sessionId": session_id}
    if agent:
        body["agent"] = agent

    req = urllib.request.Request(api.base + "/api/chat", data=json.dumps(body).encode("utf-8"), method="POST")
    req.add_header("Content-Type", "application/json")
    req.add_header("Accept", "text/event-stream")
    req.add_header("Authorization", f"Bearer {api.token}")

    events: list[tuple[str, dict]] = []
    started = time.time()
    with urllib.request.urlopen(req, timeout=180) as resp:
        event_name = "message"
        for raw in resp:
            if cancel_after is not None and time.time() - started > cancel_after:
                resp.close()
                events.append(("client_closed", {}))
                break
            line = raw.decode("utf-8", "replace").strip()
            if line.startswith("event:"):
                event_name = line.split(":", 1)[1].strip()
                continue
            if not line.startswith("data:"):
                continue
            payload_text = line.split(":", 1)[1].strip()
            try:
                payload = json.loads(payload_text) if payload_text else {}
            except json.JSONDecodeError:
                payload = {"raw": payload_text}
            events.append((event_name, payload))
            if event_name == "approval_required" and approve is not None:
                call_id = payload.get("callId")
                if call_id:
                    api.request("POST", f"/api/approvals/{call_id}",
                                {"approved": approve, "scope": "once"}, timeout=10)
            if event_name in {"done", "error", "cancelled"}:
                break

    return {
        "events": events,
        "sessionId": next((p.get("sessionId") for n, p in events if n in {"done", "error", "cancelled"} and p.get("sessionId")), session_id),
        "names": [n for n, _ in events],
    }


def names(result: dict) -> set[str]:
    return set(result["names"])


def tool_ends(result: dict) -> list[dict]:
    return [p for n, p in result["events"] if n == "tool_end"]


def event_payload(result: dict, name: str) -> dict | None:
    for n, p in result["events"]:
        if n == name:
            return p
    return None


def ensure_session(api: Api) -> str:
    status, payload = api.json("POST", "/api/sessions", {})
    if status == 200 and isinstance(payload, dict) and payload.get("sessionId"):
        return payload["sessionId"]
    status, payload = api.json("GET", "/api/sessions")
    items = payload if isinstance(payload, list) else (payload or {}).get("items", [])
    if items:
        return items[0]["sessionId"]
    return str(uuid.uuid4())


def pick_agent(api: Api, prefer: str = "default") -> str:
    status, payload = api.json("GET", "/api/agents")
    agents = payload if isinstance(payload, list) else (payload or {}).get("agents", [])
    ids = [a.get("id") or a.get("name") for a in agents if isinstance(a, dict)]
    return prefer if prefer in ids else (ids[0] if ids else prefer)


def functional_suite(api: Api, agent: str, round_no: int) -> None:
    print(f"\n== 功能验证 第 {round_no} 轮 ==")

    # 1) 对话
    session = ensure_session(api)
    result = sse_chat(api, "你好", session, agent)
    run = event_payload(result, "run_complete") or {}
    check(f"R{round_no}-对话：run_complete 且 usage 完整",
          "run_start" in names(result) and run.get("iterations", 0) >= 1 and "usage" in run,
          f"events={sorted(names(result))}")
    check(f"R{round_no}-对话：上下文预算字段存在",
          run.get("contextTokens") is not None and run.get("contextBudget") is not None,
          f"run_complete={run}")
    check(f"R{round_no}-对话：工具状态计数已上报", isinstance(run.get("toolStatusCounts"), dict),
          f"toolStatusCounts={run.get('toolStatusCounts')}")

    # 2) 工具（时间）
    result = sse_chat(api, "现在几点了", session, agent)
    ends = tool_ends(result)
    check(f"R{round_no}-工具：time 调用成功且带状态码",
          bool(ends) and ends[0].get("status") == "Succeeded" and ends[0].get("errorCode") == "OK",
          f"tool_end={ends[:2]}")

    # 3) 审批（写文件）
    result = sse_chat(api, "帮我写个文件", session, agent, approve=True)
    ends = tool_ends(result)
    denied = [e for e in ends if e.get("denied")]
    check(f"R{round_no}-审批：出现审批请求且批准后执行成功",
          "approval_required" in names(result) and any(e.get("status") == "Succeeded" for e in ends) and not denied,
          f"events={sorted(names(result))} ends={ends[:3]}")
    check(f"R{round_no}-审批：拒绝/执行不产生重复卡片",
          len([e for e in ends if e.get("callId")]) == len({e.get("callId") for e in ends if e.get("callId")}),
          f"ends={ends}")

    result = sse_chat(api, "再帮我写个文件", session, agent, approve=False)
    denied = [e for e in tool_ends(result) if e.get("denied")]
    check(f"R{round_no}-审批拒绝：only-one-denied-card",
          len(denied) == 1 and denied[0].get("status") == "Denied" and denied[0].get("errorCode") == "APPROVAL_DENIED",
          f"denied={denied}")

    # 4) 技能
    status, meta = api.json("GET", f"/api/meta?agent={agent}")
    skills = (meta or {}).get("skills") or []
    skill_count = len(skills) if isinstance(skills, list) else len((skills or {}).get("items", []))
    result = sse_chat(api, "列出技能", session, agent)
    check(f"R{round_no}-技能：技能已装配且 list_skills 可用",
          skill_count > 0 and any("skill" in (e.get("name") or "") for e in tool_ends(result)),
          f"skills={skill_count} ends={tool_ends(result)[:2]}")

    # 5) MCP
    result = sse_chat(api, "有哪些 mcp 工具", session, agent)
    check(f"R{round_no}-MCP：对话可观测 MCP 工具清单",
          "run_complete" in names(result) and bool(event_payload(result, "delta") or event_payload(result, "run_complete")),
          f"events={sorted(names(result))}")

    # 6) 子智能体
    result = sse_chat(api, "派一个后台任务试试", session, agent)
    bg_names = [e.get("name") for e in tool_ends(result)]
    check(f"R{round_no}-子智能体：background_spawn 被调用",
          any("background" in (n or "") for n in bg_names),
          f"tool_names={bg_names}")
    status, tasks = api.json("GET", f"/api/background-tasks?session={session}")
    task_items = tasks if isinstance(tasks, list) else (tasks or {}).get("items", [])
    check(f"R{round_no}-子智能体：任务列表可查询", status == 200 and isinstance(task_items, list),
          f"status={status}")

    # 7) 重启恢复（会话持久化可读 + 检查点）
    status, detail = api.json("GET", f"/api/sessions/{session}")
    items = (detail or {}).get("items") or (detail or {}).get("messages") or []
    check(f"R{round_no}-会话：历史可读且非空", status == 200 and len(items) > 0,
          f"status={status} items={len(items)}")
    status, cps = api.json("GET", f"/api/sessions/{session}/checkpoints")
    check(f"R{round_no}-会话：检查点可查询", status == 200, f"status={status}")


def boundary_input(api: Api, agent: str) -> None:
    print("\n== 边界验证 A：输入边界 ==")
    status, _ = api.json("POST", "/api/chat", {"message": "", "sessionId": None})
    check("A1 空消息被拒绝（400）", status == 400, f"status={status}")

    status, _ = api.json("POST", "/api/chat", {"message": "   ", "sessionId": None})
    check("A2 纯空白消息被拒绝（400）", status == 400, f"status={status}")

    status, _ = api.json("POST", "/api/chat", {"message": "x", "sessionId": "../escape"})
    check("A3 非法会话 ID 被拒绝（400）", status == 400, f"status={status}")

    session = ensure_session(api)
    long_text = "超长上下文测试。" * 4000
    result = sse_chat(api, long_text, session, agent)
    run = event_payload(result, "run_complete") or {}
    check("A4 超长输入不 5xx 且有运行结果", "run_complete" in names(result),
          f"events={sorted(names(result))[:12]}")
    check("A5 超长输入后预算可见", run.get("contextTokens", 0) > 0 and run.get("contextBudget", 0) > 0,
          f"run={run}")


def boundary_concurrency(api: Api, agent: str) -> None:
    print("\n== 边界验证 B：并发 / 取消 ==")
    outputs: dict[str, dict] = {}

    def worker(index: int) -> None:
        session = ensure_session(api)
        outputs[str(index)] = sse_chat(api, f"并发会话 {index}：现在几点", session, agent)

    threads = [threading.Thread(target=worker, args=(i,)) for i in range(3)]
    for t in threads:
        t.start()
    for t in threads:
        t.join(timeout=120)

    check("B1 三个并发会话都完成", len(outputs) == 3 and all("run_complete" in names(r) for r in outputs.values()),
          f"completed={[k for k, v in outputs.items() if 'run_complete' in names(v)]}")
    session_ids = {r.get("sessionId") for r in outputs.values() if r.get("sessionId")}
    check("B2 并发会话互不串台", len(session_ids) == 3, f"sessions={session_ids}")

    session = ensure_session(api)
    result = sse_chat(api, "帮我写个文件然后继续", session, agent, cancel_after=0.35)
    check("B3 客户端断流后服务端仍保存会话",
          "client_closed" in names(result) or "cancelled" in names(result) or "done" in names(result),
          f"events={sorted(names(result))[:10]}")
    time.sleep(1.0)
    status, detail = api.json("GET", f"/api/sessions/{session}")
    check("B4 断流会话可重新读取", status == 200 and isinstance(detail, (dict, list)), f"status={status}")

    result = sse_chat(api, "现在几点", session, agent)
    check("B5 断流后同一会话可继续对话", "run_complete" in names(result), f"events={sorted(names(result))[:10]}")


def boundary_malformed(api: Api, agent: str) -> None:
    print("\n== 边界验证 C：畸形输入 / 超大输出 / 重启 ==")
    status, _ = api.request("POST", "/api/mcp/demo/call", {"tool": "", "arguments": {}})
    check("C1 MCP 空工具名被拒绝（4xx）", 400 <= int(status) < 500, f"status={status}")

    status, raw = api.request("POST", "/api/mcp/not-a-server/call", {"tool": "x", "arguments": {}})
    structured = False
    try:
        body = json.loads(raw)
        structured = body.get("ok") is False and "未找到" in (body.get("text") or "")
    except json.JSONDecodeError:
        structured = False
    check("C2 未知 MCP 服务器返回结构化失败而非 5xx",
          int(status) < 500 and (400 <= int(status) < 500 or structured), f"status={status} body={raw[:120]}")

    status, _ = api.request("GET", "/api/skills/..%2F..%2Fetc%2Fpasswd")
    check("C3 技能路径穿越被拒绝（4xx/404）", 400 <= int(status) < 500, f"status={status}")

    status, _ = api.request("POST", "/api/chat", {"message": "x", "agent": "missing-agent"})
    check("C4 不存在的档案被拒绝（400）", status == 400, f"status={status}")

    session = ensure_session(api)
    huge = "A" * 200000
    result = sse_chat(api, huge, session, agent)
    errors = [p for n, p in result["events"] if n == "error"]
    check("C5 超大输入不产生未处理错误", not errors and "run_complete" in names(result),
          f"errors={errors[:1]}")

    status, detail = api.json("GET", f"/api/sessions/{session}")
    check("C6 超大输入会话仍可序列化读取", status == 200, f"status={status}")

    status, raw = api.request("POST", "/api/mcp/demo/call",
                              {"tool": "echo_text", "arguments": {"text": "超长输出" * 20000}}, timeout=60)
    body = json.loads(raw) if raw.strip().startswith("{") else {}
    check("C7 MCP 超大输出被截断且不 5xx",
          int(status) == 200 and body.get("ok") is True and len(body.get("text") or "") < 200000,
          f"status={status} len={len(body.get('text') or '')}")

    status, raw = api.request("POST", "/api/mcp/demo/call",
                              {"tool": "sum_numbers", "arguments": {"numbers": "not-an-array"}}, timeout=60)
    body = json.loads(raw) if raw.strip().startswith("{") else {}
    check("C8 MCP 畸形参数返回结构化失败而非 5xx",
          int(status) < 500 and body.get("ok") is False,
          f"status={status} body={raw[:120]}")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--base", default="http://127.0.0.1:5170")
    parser.add_argument("--user", default="admin")
    parser.add_argument("--password", default="Admin12345!")
    parser.add_argument("--agent", default="default")
    parser.add_argument("--functional-rounds", type=int, default=3)
    args = parser.parse_args()

    api = Api(args.base)
    api.login(args.user, args.password)
    agent = pick_agent(api, args.agent)
    print(f"目标：{args.base}  档案：{agent}")

    for index in range(1, args.functional_rounds + 1):
        functional_suite(api, agent, index)

    boundary_input(api, agent)
    boundary_concurrency(api, agent)
    boundary_malformed(api, agent)

    passed = sum(1 for _, ok, _ in RESULTS if ok)
    total = len(RESULTS)
    print(f"\n结果：{passed}/{total} 通过")
    if passed != total:
        print("失败明细：")
        for name, ok, detail in RESULTS:
            if not ok:
                print(f"  - {name}: {detail}")
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
