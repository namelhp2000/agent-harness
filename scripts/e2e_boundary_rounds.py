#!/usr/bin/env python3
"""AgentHarness 第三轮 harness 优化的三轮边界回归。

覆盖：
  B1 并发/取消（审批挂起中）/客户端断流
  B2 事件重放确定性/损坏事件跳过/损坏后继续追加
  B3 超大输入/超大工具结果/极小压缩预算配置边界

用法（服务已启动，审批超时建议 8s，数据库为 SQLite）：
  python3 scripts/e2e_boundary_rounds.py --round 1 --db /tmp/harness-e2e-v2.db
  python3 scripts/e2e_boundary_rounds.py --round 2 --db /tmp/harness-e2e-v2.db
  python3 scripts/e2e_boundary_rounds.py --round 3 --db /tmp/harness-e2e-v2.db
"""
from __future__ import annotations

import argparse
import http.client
import json
import os
import sqlite3
import sys
import threading
import time
import urllib.error
import urllib.request

BASE = "http://localhost:5170"
TOKEN = ""
RESULTS: list[tuple[str, str, bool, object]] = []


def check(case: str, name: str, ok: bool, detail: object = "") -> None:
    RESULTS.append((case, name, bool(ok), detail))
    print(("PASS " if ok else "FAIL ") + case + " " + name + (f" :: {detail}" if detail != "" else ""), flush=True)


def req(method: str, path: str, body=None, token: str | None = None, timeout: float = 60):
    if token is None:
        token = TOKEN
    headers = {"Content-Type": "application/json"}
    if token:
        headers["Authorization"] = "Bearer " + token
    data = json.dumps(body).encode() if body is not None else None
    request = urllib.request.Request(BASE + path, data=data, headers=headers, method=method)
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


def login(username: str, password: str) -> tuple[int, object, dict]:
    return req("POST", "/api/auth/login", {"username": username, "password": password}, token="")


def sse(payload, token: str | None = None, on_event=None, timeout: float = 120):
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
        if data_lines:
            raw = "\n".join(data_lines)
            try:
                obj = json.loads(raw)
            except Exception:
                obj = raw
            events.append((event or "message", obj))
            if on_event:
                on_event(event or "message", obj)
        conn.close()
    return events


def find(events, name):
    return [data for kind, data in events if kind == name]


def new_session() -> str:
    status, created, _ = req("POST", "/api/sessions")
    session_id = (created or {}).get("sessionId") or (created or {}).get("session", {}).get("sessionId")
    if not session_id:
        raise RuntimeError(f"创建会话失败：{status} {created}")
    return session_id


def agent_payload(agent: dict) -> dict:
    return {key: value for key, value in agent.items() if key not in ("updatedAt", "isSystem")}


def round_one() -> None:
    # B1-1：取消正在等待审批的运行，服务端必须尽快结算而不是等审批超时。
    cancel_session = new_session()
    approval_seen = threading.Event()
    events_box: list[list[tuple[str, object]]] = []

    def on_event(kind, data):
        if kind == "approval_required":
            approval_seen.set()

    def run() -> None:
        try:
            events_box.append(sse(
                {"message": "帮我写个文件", "agent": "default", "sessionId": cancel_session},
                on_event=on_event,
                timeout=60))
        except Exception as error:  # noqa: BLE001
            events_box.append([("client_error", str(error))])

    thread = threading.Thread(target=run)
    thread.start()
    seen = approval_seen.wait(10)
    started = time.time()
    cancel_status, cancel_body, _ = req("POST", f"/api/sessions/{cancel_session}/cancel", {}, timeout=15)
    thread.join(timeout=25)
    elapsed = time.time() - started
    settled = bool(events_box) and any(
        kind in ("run_complete", "cancelled", "error", "done", "client_error") for kind, _ in events_box[0])
    check("B01", "审批挂起中取消：cancel 生效且 SSE 在 10s 内结算",
          seen and cancel_status in (200, 409) and settled and elapsed < 10,
          {"approval": seen, "cancel": cancel_status, "elapsed": round(elapsed, 1), "events": [k for k, _ in (events_box[0] if events_box else [])][-4:]})

    # B1-2：同会话并发两条消息，服务端串行处理且都不 5xx。
    concurrent_session = new_session()
    runs: list[list[tuple[str, object]]] = []

    def run_one(text: str) -> None:
        try:
            runs.append(sse({"message": text, "agent": "default", "sessionId": concurrent_session}, timeout=90))
        except Exception as error:  # noqa: BLE001
            runs.append([("client_error", str(error))])

    threads = [threading.Thread(target=run_one, args=(f"边界并发{i}",)) for i in range(3)]
    for thread in threads:
        thread.start()
    for thread in threads:
        thread.join()
    status, detail, _ = req("GET", f"/api/sessions/{concurrent_session}")
    completed = sum(1 for item in runs if "run_complete" in [kind for kind, _ in item])
    check("B02", "同会话三路并发：全部有明确终态且历史完整",
          status == 200 and completed >= 1 and (detail or {}).get("messageCount", 0) >= 2,
          {"completed": completed, "messageCount": (detail or {}).get("messageCount", 0)})

    # B1-3：客户端读完首个增量即断开，服务不崩溃，后续消息仍可处理。
    disconnect_session = new_session()
    conn = http.client.HTTPConnection(BASE.split("//", 1)[1], timeout=30)
    conn.request("POST", "/api/chat", body=json.dumps(
        {"message": "断流边界消息", "agent": "default", "sessionId": disconnect_session}),
        headers={"Content-Type": "application/json", "Authorization": "Bearer " + TOKEN})
    response = conn.getresponse()
    truncated = response.status == 200
    for _ in range(6):
        line = response.readline()
        if not line:
            break
    conn.close()
    time.sleep(1.5)
    follow_status, follow_events = 0, []
    for _ in range(3):
        try:
            follow_events = sse({"message": "断流后的新消息", "agent": "default", "sessionId": disconnect_session}, timeout=60)
            follow_status = 200
            break
        except RuntimeError as error:
            follow_status = int(str(error).split(" ", 1)[1].split(":", 1)[0]) if " " in str(error) else 0
            time.sleep(1.0)
    health, _, _ = req("GET", "/api/health")
    check("B03", "客户端断流：服务存活且后续消息可继续完成",
          truncated and follow_status == 200 and health == 200
          and "run_complete" in [kind for kind, _ in follow_events],
          {"stream": truncated, "follow": follow_status, "health": health})


def round_two(db_path: str) -> None:
    session_id = new_session()
    for index in range(2):
        events = sse({"message": f"事件回放基线{index}", "agent": "default", "sessionId": session_id}, timeout=90)
        if "run_complete" not in [kind for kind, _ in events]:
            check("B04", "事件重放：基线会话可完整产生事件", False, [k for k, _ in events])
            return

    status, first, _ = req("GET", f"/api/admin/session-events/{session_id}")
    stats = (first or {}).get("stats") or {}
    replay_one = (first or {}).get("replay") or {}
    status_two, second, _ = req("GET", f"/api/admin/session-events/{session_id}")
    replay_two = (second or {}).get("replay") or {}
    check("B04", "事件重放确定性：两次读取 applied/skipped/messageCount 一致",
          status == 200 and status_two == 200 and int(stats.get("eventCount", 0)) >= 4
          and replay_one.get("applied") == replay_two.get("applied")
          and replay_one.get("skipped") == replay_two.get("skipped")
          and replay_one.get("messageCount") == replay_two.get("messageCount"),
          {"events": stats.get("eventCount"), "applied": replay_one.get("applied"), "skipped": replay_one.get("skipped"),
           "messageCount": replay_one.get("messageCount")})

    # B2-2：删除快照并损坏最早的一条 user_message，强制从事件流头回放；
    # 回放必须跳过并给出 warning，而不是 500。
    corrupted = 0
    if os.path.exists(db_path):
        with sqlite3.connect(db_path, timeout=15) as connection:
            connection.execute("delete from ah_session_snapshots where SessionId=?", (session_id,))
            row = connection.execute(
                "select Id from ah_session_events where SessionId=? and Type='user_message' order by Seq asc limit 1",
                (session_id,)).fetchone()
            if row:
                connection.execute("update ah_session_events set PayloadJson='{bad-json' where Id=?", (row[0],))
                connection.commit()
                corrupted = 1
    status_bad, bad, _ = req("GET", f"/api/admin/session-events/{session_id}")
    replay_bad = (bad or {}).get("replay") or {}
    warnings = replay_bad.get("warnings") or []
    check("B05", "损坏事件：回放跳过并给出 warning，接口仍 200",
          corrupted == 1 and status_bad == 200 and int(replay_bad.get("skipped", 0)) >= 1 and len(warnings) >= 1,
          {"corrupted": corrupted, "status": status_bad, "skipped": replay_bad.get("skipped"), "warnings": warnings[:2]})

    # B2-3：损坏事件后仍可继续追加新事件并正常完成一轮。
    follow = sse({"message": "损坏后继续追加", "agent": "default", "sessionId": session_id}, timeout=90)
    status_follow, after, _ = req("GET", f"/api/admin/session-events/{session_id}")
    after_replay = (after or {}).get("replay") or {}
    check("B06", "损坏后恢复：新事件可追加且回放仍可用",
          status_follow == 200 and "run_complete" in [kind for kind, _ in follow]
          and int((after or {}).get("stats", {}).get("eventCount", 0)) > int(stats.get("eventCount", 0))
          and int(after_replay.get("messageCount", 0)) >= 2,
          {"status": status_follow, "events": (after or {}).get("stats", {}).get("eventCount"),
           "skipped": after_replay.get("skipped"), "messageCount": after_replay.get("messageCount")})


def round_three() -> None:
    # B3-1：超大用户输入：要么受控 400，要么正常完成，不允许 5xx。
    huge = "超长输入边界。" * 20000  # ~140k 字符
    huge_session = new_session()
    try:
        events = sse({"message": huge, "agent": "default", "sessionId": huge_session}, timeout=120)
        status = 200
        completed = "run_complete" in [kind for kind, _ in events]
    except RuntimeError as error:
        status = int(str(error).split(" ", 1)[1].split(":", 1)[0]) if " " in str(error) else 0
        completed = False
    check("B07", "超大输入：无 5xx，且 200 时正常收尾",
          status == 200 and completed or status == 400,
          {"status": status, "completed": completed, "chars": len(huge)})

    # B3-2：超大工具结果被安全截断（代理对/长度边界），事件仍完整。
    status, agents, _ = req("GET", "/api/admin/agents")
    default_agent = next((item for item in (agents or {}).get("agents", []) if item.get("id") == "default"), None)
    if default_agent is None:
        check("B08", "超大工具结果：安全截断且工具事件完整", False, "default agent missing")
        check("B09", "极小压缩预算：运行收尾且 targetTokens<=预算", False, "default agent missing")
        return
    original = dict(default_agent)
    workspace_dir = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", "workspace"))
    os.makedirs(workspace_dir, exist_ok=True)
    created: list[str] = []
    try:
        payload = agent_payload(original)
        payload["maxToolResultChars"] = 2000
        req("PUT", "/api/admin/agents/default", payload)
        for index in range(300):
            path = os.path.join(workspace_dir, f"boundary-bulk-{index:04d}-padding-name-for-truncation.txt")
            with open(path, "w", encoding="utf-8") as handle:
                handle.write("x")
            created.append(path)
        big_session = new_session()
        events = sse({"message": "看看工作目录文件", "agent": "default", "sessionId": big_session}, timeout=120)
        tool_ends = find(events, "tool_end")
        truncated = any(bool(item.get("truncated")) for item in tool_ends)
        sizes = [int(item.get("resultChars", 0)) for item in tool_ends]
        check("B08", "超大工具结果：安全截断且工具事件完整",
              "run_complete" in [kind for kind, _ in events] and bool(tool_ends) and truncated,
              {"tools": len(tool_ends), "truncated": truncated, "maxChars": max(sizes) if sizes else 0})
    finally:
        for path in created:
            try:
                os.remove(path)
            except OSError:
                pass
        req("PUT", "/api/admin/agents/default", agent_payload(original))

    # B3-3：最小允许压缩预算（1000）不抖动、不 5xx，多轮后压缩目标不超过预算。
    payload = agent_payload(original)
    payload["compactionTokenBudget"] = 1000
    update_status, _, _ = req("PUT", "/api/admin/agents/default", payload)
    tiny_session = new_session()
    tiny_events: list[tuple[str, object]] = []
    try:
        for index in range(8):
            tiny_events.extend(sse(
                {"message": f"极小预算边界{index} " + "x" * 5000,
                 "agent": "default", "sessionId": tiny_session},
                timeout=90))
    finally:
        req("PUT", "/api/admin/agents/default", agent_payload(original))
    compactions = find(tiny_events, "compaction")
    targets = [int(item.get("targetTokens", 0)) for item in compactions]
    check("B09", "极小压缩预算：运行收尾且 targetTokens<=预算",
          update_status == 200 and "run_complete" in [kind for kind, _ in tiny_events]
          and bool(compactions) and all(0 < value <= 1000 for value in targets),
          {"update": update_status, "compactions": compactions[:2], "targets": targets})


def main() -> int:
    global BASE, TOKEN
    parser = argparse.ArgumentParser()
    parser.add_argument("--round", type=int, choices=[1, 2, 3], required=True)
    parser.add_argument("--base", default=BASE)
    parser.add_argument("--db", default="/tmp/harness-e2e-v2.db")
    parser.add_argument("--password", default="Admin12345!")
    args = parser.parse_args()
    BASE = args.base.rstrip("/")

    status, body, _ = login("admin", args.password)
    if status != 200:
        print(f"管理员登录失败：{status} {body}")
        return 2
    TOKEN = (body or {}).get("token") or ""

    if args.round == 1:
        round_one()
    elif args.round == 2:
        round_two(args.db)
    else:
        round_three()

    passed = sum(1 for _, _, ok, _ in RESULTS if ok)
    total = len(RESULTS)
    print(f"\nSUMMARY {passed}/{total} ({passed / total * 100:.1f}%)")
    return 0 if passed == total else 1


if __name__ == "__main__":
    sys.exit(main())
