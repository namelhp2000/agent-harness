#!/usr/bin/env python3
"""方案 C 六轮验证：事件溯源会话 + 管理端沙箱配置（针对运行中的 Web 宿主）。

用法：
    python3 scripts/audit/harness-event-rounds.py --base http://127.0.0.1:5170 \
        --user admin --password 'Admin12345!' --functional-rounds 3

功能轮（每轮）：会话读写 + 事件契约 / SSE 兼容 / 工具与审批事件 / 压缩 / 检查点回退 /
重启回放口径 / 旧数据迁移幂等 / 沙箱配置生效与校验。
边界轮（固定 3 轮）：并发同会话写 + 重复事件 / 损坏事件 / 超大载荷与断流 + 非法沙箱限额。

只依赖标准库（sqlite3 用于注入一条损坏事件，模拟磁盘损坏）。
"""

from __future__ import annotations

import argparse
import json
import os
import sqlite3
import sys
import threading
import time
import urllib.error
import urllib.request

RESULTS: list[tuple[str, bool, str]] = []


def check(name: str, ok: bool, detail: str = "") -> bool:
    RESULTS.append((name, bool(ok), detail))
    print(f"  [{'PASS' if ok else 'FAIL'}] {name}" + (f" — {detail}" if detail and not ok else ""))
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
                return resp.status, resp.read().decode("utf-8", "replace")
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


def sse_chat(api: Api, message: str, session_id: str, agent: str | None = None,
             approve: bool | None = None, cancel_after: float | None = None) -> dict:
    body = {"message": message, "sessionId": session_id}
    if agent:
        body["agent"] = agent
    req = urllib.request.Request(api.base + "/api/chat", data=json.dumps(body).encode("utf-8"), method="POST")
    req.add_header("Content-Type", "application/json")
    req.add_header("Accept", "text/event-stream")
    req.add_header("Authorization", f"Bearer {api.token}")

    events: list[tuple[str, dict]] = []
    started = time.time()
    with urllib.request.urlopen(req, timeout=240) as resp:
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
            try:
                payload = json.loads(line.split(":", 1)[1].strip() or "{}")
            except json.JSONDecodeError:
                payload = {}
            events.append((event_name, payload))
            if event_name == "approval_required" and approve is not None and payload.get("callId"):
                api.request("POST", f"/api/approvals/{payload['callId']}",
                            {"approved": approve, "scope": "once"}, timeout=10)
            if event_name in {"done", "error", "cancelled"}:
                break

    return {"events": events, "names": [n for n, _ in events]}


def ensure_session(api: Api) -> str:
    status, payload = api.json("POST", "/api/sessions", {})
    if status != 200 or not isinstance(payload, dict):
        raise SystemExit(f"创建会话失败：HTTP {status} {payload}")
    return payload.get("sessionId") or payload.get("id")


def events_of(api: Api, session: str, limit: int = 1000) -> dict:
    status, payload = api.json("GET", f"/api/admin/session-events/{session}?limit={limit}")
    if status != 200 or not isinstance(payload, dict):
        raise SystemExit(f"读取会话事件失败：HTTP {status} {payload}")
    return payload


def tool_ends(result: dict) -> list[dict]:
    return [p for n, p in result["events"] if n == "tool_end"]


def types_of(payload: dict) -> dict:
    return (payload.get("stats") or {}).get("counts") or {}


def functional_round(api: Api, agent: str, round_no: int) -> None:
    print(f"\n== 功能验证 R{round_no}：会话事件 / SSE / 工具审批 / 压缩 / 回退 / 迁移 / 沙箱 ==")
    session = ensure_session(api)

    # 1) 会话读写 + 事件契约
    result = sse_chat(api, "你好", session, agent)
    events = events_of(api, session)
    counts = types_of(events)
    seqs = [item["seq"] for item in events.get("events") or []]
    check(f"R{round_no}-会话：版本化 SSE 仍返回 done",
          "done" in result["names"] and "run_complete" in result["names"],
          f"events={sorted(set(result['names']))}")
    check(f"R{round_no}-事件：用户/助手消息事件已写入",
          counts.get("user_message", 0) >= 1 and counts.get("assistant_message", 0) >= 1,
          f"counts={counts}")
    check(f"R{round_no}-事件：序号单调且与统计一致",
          seqs == sorted(set(seqs)) and (not seqs or events["stats"]["lastSeq"] == seqs[-1]),
          f"seqs={seqs[:8]} lastSeq={events['stats'].get('lastSeq')}")
    check(f"R{round_no}-事件：快照可用于回放",
          isinstance(events.get("snapshot"), dict) and events["replay"]["messageCount"] >= 2,
          f"snapshot={events.get('snapshot')} replay={events.get('replay')}")

    # 2) 工具与审批事件
    result = sse_chat(api, "现在几点了", session, agent)
    events = events_of(api, session)
    counts = types_of(events)
    check(f"R{round_no}-工具：tool_call/tool_result 事件落库",
          counts.get("tool_call", 0) >= 1 and counts.get("tool_result", 0) >= 1,
          f"counts={counts} ends={tool_ends(result)[:2]}")

    result = sse_chat(api, "帮我写个文件", session, agent, approve=True)
    events = events_of(api, session)
    counts = types_of(events)
    check(f"R{round_no}-审批：approval 事件覆盖请求与决定",
          counts.get("approval", 0) >= 2 and "approval_required" in result["names"],
          f"counts={counts} events={sorted(set(result['names']))}")

    # 3) 压缩事件（超预算输入）
    sse_chat(api, "超长上下文压缩验证。" * 9000, session, agent)
    events = events_of(api, session)
    counts = types_of(events)
    check(f"R{round_no}-压缩：compaction/history_replaced 事件可观测",
          counts.get("compaction", 0) >= 1 or counts.get("history_replaced", 0) >= 1,
          f"counts={counts}")
    check(f"R{round_no}-压缩：压缩后回放仍可重建会话",
          events["replay"]["skipped"] == 0 and events["replay"]["messageCount"] > 0,
          f"replay={events.get('replay')}")

    # 4) 检查点回退（事件记录 restore 并可继续对话）
    sse_chat(api, "现在几点了", session, agent)
    status, cps = api.json("GET", f"/api/sessions/{session}/checkpoints")
    items = (cps or {}).get("checkpoints") or (cps or {}).get("items") or []
    check(f"R{round_no}-回退：检查点可查询", status == 200 and bool(items), f"status={status} items={len(items)}")
    if items:
        status, rolled = api.json("POST", f"/api/sessions/{session}/rollback", {})
        # SSE 的 done 事件先于会话 Gate 释放，紧接着回退可能瞬时 409；等待后重试。
        for _ in range(20):
            if status != 409:
                break
            time.sleep(0.2)
            status, rolled = api.json("POST", f"/api/sessions/{session}/rollback", {})
        events = events_of(api, session)
        check(f"R{round_no}-回退：回退成功且写入 restore 事件",
              status == 200 and types_of(events).get("restore", 0) >= 1,
              f"status={status} counts={types_of(events)}")
    else:
        check(f"R{round_no}-回退：回退成功且写入 restore 事件", False, "无检查点")

    # 5) 重启恢复口径：管理端回放与管理端投影一致
    status, detail = api.json("GET", f"/api/sessions/{session}")
    projected = (detail or {}).get("messageCount")
    events = events_of(api, session)
    check(f"R{round_no}-恢复：事件回放消息数与投影一致",
          status == 200 and isinstance(projected, int) and events["replay"]["messageCount"] == projected,
          f"detail={projected} replay={events['replay']}")

    # 6) 旧数据迁移幂等（重复执行不产生重复事件）
    before = events_of(api, session)["stats"]["eventCount"]
    status, report = api.json("POST", "/api/admin/session-events/migrate", {})
    after = events_of(api, session)["stats"]["eventCount"]
    status2, report2 = api.json("POST", "/api/admin/session-events/migrate", {})
    again = events_of(api, session)["stats"]["eventCount"]
    check(f"R{round_no}-迁移：两次回填均成功且不重复写事件",
          status == 200 and status2 == 200 and before == after == again,
          f"status={status}/{status2} before={before} after={after} again={again} report={report}")

    # 7) 沙箱配置：读取 / 保存 / 非法路径 / 危险确认 / 恢复默认
    status, sandbox = api.json("GET", "/api/admin/sandbox")
    cfg = (sandbox or {}).get("config") or {}
    check(f"R{round_no}-沙箱：读取生效配置", status == 200 and cfg.get("implementation") == "process",
          f"status={status} cfg={cfg}")

    status, _ = api.json("PUT", "/api/admin/sandbox", {
        "workspaceRoot": "/nonexistent-path-" + session, "maxStdoutChars": 200000,
        "maxStderrChars": 200000, "defaultTimeoutSeconds": 60, "maxTimeoutSeconds": 600,
    })
    check(f"R{round_no}-沙箱：非法路径被拒绝", status == 400, f"status={status}")

    status, _ = api.json("PUT", "/api/admin/sandbox", {
        "maxStdoutChars": 10, "maxStderrChars": 200000,
        "defaultTimeoutSeconds": 60, "maxTimeoutSeconds": 600,
    })
    check(f"R{round_no}-沙箱：非法限额被拒绝", status == 400, f"status={status}")

    status, payload = api.json("PUT", "/api/admin/sandbox", {
        "workspaceRoot": "/tmp", "maxStdoutChars": 200000, "maxStderrChars": 200000,
        "defaultTimeoutSeconds": 60, "maxTimeoutSeconds": 600,
    })
    check(f"R{round_no}-沙箱：仓库外路径需要二次确认",
          status == 400 and (payload or {}).get("code") in {"confirm_required", "confirm_text_required"},
          f"status={status} body={payload}")

    status, payload = api.json("PUT", "/api/admin/sandbox", {
        "workspaceRoot": "/tmp", "maxStdoutChars": 200000, "maxStderrChars": 200000,
        "defaultTimeoutSeconds": 60, "maxTimeoutSeconds": 600,
        "confirm": True, "confirmText": "SANDBOX",
    })
    check(f"R{round_no}-沙箱：危险配置二次确认后热生效", status == 200 and (payload or {}).get("updated") is True,
          f"status={status} body={payload}")
    api.json("POST", "/api/admin/sandbox/reset", {})
    status, sandbox = api.json("GET", "/api/admin/sandbox")
    check(f"R{round_no}-沙箱：恢复默认后根目录回到工作区",
          status == 200 and "/workspace" in ((sandbox or {}).get("config") or {}).get("effectiveRoot", ""),
          f"status={status} sandbox={sandbox}")


def boundary_a(api: Api, agent: str) -> None:
    print("\n== 边界 A：并发同会话写 + 重复事件 ==")
    session = ensure_session(api)
    errors: list[str] = []

    def worker(index: int) -> None:
        try:
            sse_chat(api, f"并发写入 {index}：现在几点", session, agent)
        except Exception as exc:  # noqa: BLE001
            errors.append(str(exc))

    threads = [threading.Thread(target=worker, args=(i,)) for i in range(3)]
    for thread in threads:
        thread.start()
    for thread in threads:
        thread.join(timeout=240)

    # SSE 的 done 先于服务端 finally 保存；等最后一次事件落库后再断言序号。
    time.sleep(1.0)
    events = events_of(api, session)
    seqs = [item["seq"] for item in events.get("events") or []]
    check("A1 同会话并发写全部完成", not errors, f"errors={errors}")
    check("A2 事件序号严格递增且无重复",
          len(seqs) == len(set(seqs)) and seqs == sorted(seqs),
          f"seqs={seqs}")
    check("A3 统计 lastSeq 与最大事件序号一致",
          events["stats"]["lastSeq"] == (seqs[-1] if seqs else 0),
          f"stats={events['stats']} seqs={seqs[-3:]}")

    before = events["stats"]["eventCount"]
    api.json("POST", "/api/admin/session-events/migrate", {})
    api.json("POST", "/api/admin/session-events/migrate", {})
    after = events_of(api, session)["stats"]["eventCount"]
    check("A4 重复回填不产生重复事件", before == after, f"before={before} after={after}")


def boundary_b(api: Api, agent: str, db_path: str) -> None:
    print("\n== 边界 B：损坏事件跳过 + 告警 ==")
    session = ensure_session(api)
    sse_chat(api, "损坏事件测试", session, agent)
    events = events_of(api, session)
    last = events["stats"]["lastSeq"]

    injected = False
    try:
        with sqlite3.connect(db_path, timeout=10) as conn:
            conn.execute(
                "INSERT INTO ah_session_events (SessionId, Seq, Type, PayloadJson, IdempotencyKey, Actor, CreatedAt)"
                " VALUES (?, ?, 'assistant_message', '{corrupt-json', 'corrupt-test', 'audit', ?)",
                (session, last + 1, "2026-01-01 00:00:00"),
            )
            conn.commit()
        injected = True
    except Exception as exc:  # noqa: BLE001
        print(f"  [SKIP] 无法直接注入损坏事件：{exc}")

    events = events_of(api, session)
    detail_status, detail = api.json("GET", f"/api/sessions/{session}")
    check("B1 损坏事件被跳过且产生告警",
          injected and events["replay"]["skipped"] >= 1 and bool(events["replay"]["warnings"]),
          f"injected={injected} replay={events.get('replay')}")
    check("B2 损坏事件不阻塞会话读取",
          detail_status == 200 and bool((detail or {}).get("items") or (detail or {}).get("messages")),
          f"status={detail_status}")

    if injected:
        try:
            with sqlite3.connect(db_path, timeout=10) as conn:
                conn.execute("DELETE FROM ah_session_events WHERE SessionId=? AND IdempotencyKey='corrupt-test'", (session,))
                conn.commit()
        except Exception as exc:  # noqa: BLE001
            print(f"  [WARN] 清理损坏事件失败：{exc}")


def boundary_c(api: Api, agent: str) -> None:
    print("\n== 边界 C：超大载荷 / 断流重放 / 非法沙箱限额 ==")
    session = ensure_session(api)
    sse_chat(api, "超大载荷。" * 20000, session, agent)
    events = events_of(api, session)
    check("C1 超大载荷后事件仍可读且无损坏",
          events["stats"]["eventCount"] > 0 and events["replay"]["skipped"] == 0,
          f"stats={events.get('stats')} replay={events.get('replay')}")

    result = sse_chat(api, "断流重放：现在几点然后继续", session, agent, cancel_after=0.3)
    time.sleep(1.0)
    status, detail = api.json("GET", f"/api/sessions/{session}")
    events = events_of(api, session)
    check("C2 断流后会话可读且事件可回放",
          status == 200 and ("client_closed" in result["names"] or "done" in result["names"])
          and events["replay"]["messageCount"] > 0,
          f"events={sorted(set(result['names']))[:8]} replay={events.get('replay')}")

    for body, name in [
        ({"maxStdoutChars": 1, "maxStderrChars": 200000, "defaultTimeoutSeconds": 60, "maxTimeoutSeconds": 600}, "C3 stdout 过小被拒绝"),
        ({"maxStdoutChars": 200000, "maxStderrChars": 200000, "defaultTimeoutSeconds": 600, "maxTimeoutSeconds": 60}, "C4 最大超时小于默认被拒绝"),
        ({"implementation": "custom", "customProvider": "missing-provider"}, "C5 未注册自定义实现被拒绝"),
    ]:
        status, payload = api.json("PUT", "/api/admin/sandbox", body)
        check(name, status == 400, f"status={status} body={payload}")

    status, sandbox = api.json("GET", "/api/admin/sandbox")
    check("C6 非法配置未污染生效配置",
          status == 200 and ((sandbox or {}).get("config") or {}).get("implementation") == "process",
          f"status={status} sandbox={sandbox}")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--base", default="http://127.0.0.1:5170")
    parser.add_argument("--user", default="admin")
    parser.add_argument("--password", default="Admin12345!")
    parser.add_argument("--agent", default="default")
    parser.add_argument("--functional-rounds", type=int, default=3)
    parser.add_argument("--db", default=os.path.join(os.path.dirname(__file__), "..", "..", ".harness", "harness.db"))
    args = parser.parse_args()

    api = Api(args.base)
    api.login(args.user, args.password)
    print(f"登录成功：{args.base}，功能轮 {args.functional_rounds} 轮 + 3 轮边界")

    for round_no in range(1, args.functional_rounds + 1):
        functional_round(api, args.agent, round_no)

    boundary_a(api, args.agent)
    boundary_b(api, args.agent, os.path.abspath(args.db))
    boundary_c(api, args.agent)

    passed = sum(1 for _, ok, _ in RESULTS if ok)
    total = len(RESULTS)
    failed = [(name, detail) for name, ok, detail in RESULTS if not ok]
    print(f"\n结果：{passed}/{total} 通过")
    for name, detail in failed:
        print(f"  FAIL {name} — {detail}")
    return 0 if not failed else 1


if __name__ == "__main__":
    sys.exit(main())
