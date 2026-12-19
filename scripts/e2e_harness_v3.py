#!/usr/bin/env python3
"""AgentHarness 第四轮 harness 优化的三轮功能 + 三轮边界回归（HTTP 侧）。

对应五项改动：
  1) persist-before-execute（单测故障注入覆盖；本脚本校验正常轮次的终态字段）
  2) 后台子任务随父取消
  3) 取消原因分类（user_cancel / disconnect，SSE 与会话事件可见）
  4) 超长工具结果 spill（预览 + spillId + 落盘文件 + 清理）
  5) 稳定 system head（system_prompt 事件的前缀哈希/是否变化）

用法（服务已启动，mock 模型，审批超时 8s）：
  python3 scripts/e2e_harness_v3.py --round 1
  python3 scripts/e2e_harness_v3.py --round 2
  python3 scripts/e2e_harness_v3.py --round 3
"""
from __future__ import annotations

import argparse
import glob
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
RESULTS: list[tuple[str, bool, object]] = []
WORKSPACE = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", "workspace"))
SPILL_DIR = os.path.join(WORKSPACE, ".harness", "tool-results")


def check(case: str, name: str, ok: bool, detail: object = "") -> None:
    RESULTS.append((case, ok, detail))
    print(("PASS " if ok else "FAIL ") + case + " " + name + (f" :: {detail}" if detail != "" else ""), flush=True)


def req(method: str, path: str, body=None, token: str | None = None, timeout: float = 60):
    headers = {"Content-Type": "application/json"}
    use = TOKEN if token is None else token
    if use:
        headers["Authorization"] = "Bearer " + use
    data = json.dumps(body).encode() if body is not None else None
    request = urllib.request.Request(BASE + path, data=data, headers=headers, method=method)
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:
            raw = response.read()
            return response.status, (json.loads(raw) if raw else None)
    except urllib.error.HTTPError as error:
        raw = error.read()
        try:
            payload = json.loads(raw) if raw else None
        except Exception:
            payload = raw.decode(errors="replace")
        return error.code, payload


def sse(payload, on_event=None, timeout: float = 120):
    conn = http.client.HTTPConnection(BASE.split("//", 1)[1], timeout=timeout)
    conn.request("POST", "/api/chat", body=json.dumps(payload), headers={
        "Content-Type": "application/json",
        "Authorization": "Bearer " + TOKEN,
    })
    response = conn.getresponse()
    if response.status != 200:
        raw = response.read().decode(errors="replace")
        conn.close()
        raise RuntimeError(f"HTTP {response.status}: {raw[:300]}")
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
                event, data_lines = None, []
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


def new_session() -> str:
    status, created = req("POST", "/api/sessions")
    session_id = (created or {}).get("sessionId") or (created or {}).get("session", {}).get("sessionId")
    if not session_id:
        raise RuntimeError(f"创建会话失败：{status} {created}")
    return session_id


def session_events(session_id: str):
    status, body = req("GET", f"/api/admin/session-events/{session_id}")
    return status, (body or {}).get("events") or []


def wait_reason(session_id: str, expected: str, timeout: float = 12):
    deadline = time.time() + timeout
    seen = []
    while time.time() < deadline:
        _, events = session_events(session_id)
        for item in events:
            if item.get("type") != "run_completed":
                continue
            try:
                payload = json.loads(item.get("payload") or "{}")
            except Exception:
                continue
            seen.append(payload.get("terminationReason"))
            if payload.get("terminationReason") == expected:
                return True, payload
        time.sleep(0.4)
    return False, seen


def round_one() -> None:
    # F01 稳定 system head：同一会话两轮，前缀哈希不变、第二次 prefixChanged=false。
    session = new_session()
    first = sse({"message": "第一轮前缀检查", "agent": "default", "sessionId": session}, timeout=90)
    second = sse({"message": "第二轮前缀检查", "agent": "default", "sessionId": session}, timeout=90)
    prompts = find(first, "system_prompt") + find(second, "system_prompt")
    hashes = [item.get("prefixHash") for item in prompts]
    first_event = find(first, "system_prompt")[0] if find(first, "system_prompt") else {}
    second_event = find(second, "system_prompt")[0] if find(second, "system_prompt") else {}
    check(
        "F01",
        "稳定 system head：前缀哈希跨轮不变、第二轮标记未变化且稳定段非空",
        # prefixChanged 是「与该 agent 实例上一次运行」比较；进程内已有同前缀运行时首轮为 false，
        # 属于预期行为，因此这里只断言跨轮哈希一致与第二轮未变化。
        len(hashes) >= 2 and hashes[0] == hashes[1]
        and not bool(second_event.get("prefixChanged"))
        and int(first_event.get("stableChars", 0)) > 0,
        {"hashes": hashes[:2], "firstChanged": first_event.get("prefixChanged"),
         "secondChanged": second_event.get("prefixChanged"), "stableChars": first_event.get("stableChars")},
    )

    # F02 超长工具结果 spill：列表输出超阈值 → tool_end 带 spillId 且落盘文件可读。
    os.makedirs(WORKSPACE, exist_ok=True)
    created: list[str] = []
    try:
        for index in range(320):
            path = os.path.join(WORKSPACE, f"v3-spill-{index:04d}-long-name-for-spill-threshold.txt")
            with open(path, "w", encoding="utf-8") as handle:
                handle.write("x")
            created.append(path)
        spill_session = new_session()
        events = sse({"message": "看看工作目录文件", "agent": "default", "sessionId": spill_session}, timeout=120)
        tool_ends = find(events, "tool_end")
        spilled = [item for item in tool_ends if item.get("spillId")]
        spill_file = None
        preview_ok = False
        if spilled:
            spill_id = spilled[0]["spillId"]
            candidate = os.path.join(SPILL_DIR, spill_id + ".txt")
            spill_file = candidate if os.path.exists(candidate) else None
            preview_ok = "spillId" in (spilled[0].get("result") or "") or "read_tool_result" in (spilled[0].get("result") or "")
            if spill_file:
                content = open(spill_file, encoding="utf-8").read()
                preview_ok = preview_ok and len(content) > 10000
                os.remove(spill_file)
        check(
            "F02",
            "超长工具结果 spill：返回 spillId、预览截断且完整内容落盘",
            "run_complete" in [kind for kind, _ in events] and bool(spilled)
            and bool(spilled[0].get("truncated")) and spill_file is not None and preview_ok,
            {"tools": len(tool_ends), "spilled": len(spilled),
             "spillId": spilled[0].get("spillId") if spilled else None,
             "resultChars": spilled[0].get("resultChars") if spilled else None,
             "file": bool(spill_file)},
        )
    finally:
        for path in created:
            try:
                os.remove(path)
            except OSError:
                pass

    # F03 取消原因：审批挂起中取消 → SSE cancelled.reason=user_cancel。
    cancel_session = new_session()
    approval_seen = threading.Event()
    events_box: list[list[tuple[str, object]]] = []

    def on_event(kind, data):
        if kind == "approval_required":
            approval_seen.set()

    def run():
        try:
            events_box.append(sse({"message": "帮我写个文件", "agent": "default", "sessionId": cancel_session},
                                  on_event=on_event, timeout=60))
        except Exception as error:  # noqa: BLE001
            events_box.append([("client_error", str(error))])

    thread = threading.Thread(target=run)
    thread.start()
    approval_seen.wait(10)
    req("POST", f"/api/sessions/{cancel_session}/cancel", {}, timeout=15)
    thread.join(timeout=30)
    cancelled = find(events_box[0], "cancelled") if events_box else []
    reason = cancelled[0].get("reason") if cancelled else None
    check("F03", "取消原因分类：SSE cancelled.reason=user_cancel",
          bool(cancelled) and reason == "user_cancel",
          {"events": [kind for kind, _ in (events_box[0] if events_box else [])][-4:], "reason": reason})


def round_two() -> None:
    # F04 断流：读到首批事件后断开，会话事件记录 terminationReason=disconnect。
    session = new_session()
    conn = http.client.HTTPConnection(BASE.split("//", 1)[1], timeout=30)
    conn.request("POST", "/api/chat", body=json.dumps(
        {"message": "断流原因检查", "agent": "default", "sessionId": session}),
        headers={"Content-Type": "application/json", "Authorization": "Bearer " + TOKEN})
    response = conn.getresponse()
    for _ in range(4):
        if not response.readline():
            break
    conn.close()
    found, payload = wait_reason(session, "disconnect", timeout=15)
    check("F04", "断流：会话事件记录 terminationReason=disconnect", found, payload)

    # F05 后台子任务随父取消：派生后等待回读期间取消父运行，任务不得残留 Running/Queued。
    bg_session = new_session()
    result_box: list[list[tuple[str, object]]] = []
    wait_result = threading.Event()

    def on_bg_event(kind, data):
        if kind == "tool_start" and "background_result" in str(data.get("name", "")).lower():
            wait_result.set()

    def run_bg():
        try:
            result_box.append(sse({"message": "派一个后台任务", "agent": "default", "sessionId": bg_session},
                                  on_event=on_bg_event, timeout=90))
        except Exception as error:  # noqa: BLE001
            result_box.append([("client_error", str(error))])

    thread = threading.Thread(target=run_bg)
    thread.start()
    seen_wait = wait_result.wait(20)
    req("POST", f"/api/sessions/{bg_session}/cancel", {}, timeout=15)
    thread.join(timeout=40)
    time.sleep(1.0)
    status, body = req("GET", f"/api/background-tasks?session={bg_session}")
    tasks = (body or {}).get("tasks") or []
    active = [task for task in tasks if str(task.get("status", "")).lower() in ("queued", "running")]
    cancelled = find(result_box[0], "cancelled") if result_box else []
    statuses = [str(task.get("status", "")).lower() for task in tasks]
    terminal = all(item in ("completed", "failed", "cancelled", "timedout") for item in statuses)
    check(
        "F05",
        "后台子任务随父取消：父运行取消后无 Running/Queued 孤儿任务",
        # 子任务可能在取消落地前就已跑完（mock 很快），这时没有 cancelled 事件但依然不算孤儿；
        # 关键断言是没有 Running/Queued 残留。
        seen_wait and status == 200 and not active and (bool(cancelled) or terminal),
        {"awaitedResult": seen_wait, "tasks": len(tasks), "active": len(active),
         "statuses": statuses,
         "reasons": [task.get("cancelReason") for task in tasks],
         "cancelledEvent": bool(cancelled)},
    )

    # F06 终态兼容：正常轮次 run_complete 同时带旧字段与新的 terminationReason/succeeded。
    ok_session = new_session()
    events = sse({"message": "终态字段兼容检查", "agent": "default", "sessionId": ok_session}, timeout=90)
    completes = find(events, "run_complete")
    payload = completes[0] if completes else {}
    check(
        "F06",
        "终态兼容：run_complete 保留旧字段并新增 terminationReason/succeeded",
        bool(completes) and payload.get("terminationReason") == "completed"
        and payload.get("succeeded") is True and "timedOut" in payload and "toolStatusCounts" in payload,
        {key: payload.get(key) for key in ("terminationReason", "succeeded", "timedOut")},
    )


def round_three() -> None:
    # B10 前缀抖动：两个不同会话（动态上下文不同）前缀哈希仍一致。
    hashes = []
    for index in range(2):
        session = new_session()
        events = sse({"message": f"跨会话前缀抖动 {index}", "agent": "default", "sessionId": session}, timeout=90)
        prompts = find(events, "system_prompt")
        hashes.append(prompts[0].get("prefixHash") if prompts else None)
    check("B10", "跨会话前缀稳定：动态上下文不同但前缀哈希一致",
          len(hashes) == 2 and hashes[0] is not None and hashes[0] == hashes[1], hashes)

    # B11 spill 目录安全：目录内文件均为合法标识别名，且不逃逸工作区。
    safe = True
    detail: list[str] = []
    for path in glob.glob(os.path.join(SPILL_DIR, "*")):
        name = os.path.basename(path)
        if not name.startswith("spill-") or not name.endswith(".txt") or "/" in name or ".." in name:
            safe = False
            detail.append(name)
        if os.path.commonpath([os.path.abspath(path), WORKSPACE]) != WORKSPACE:
            safe = False
            detail.append("escape:" + path)
    check("B11", "spill 路径安全：目录内只有合法 spill 文件且不逃逸工作区", safe, detail)

    # B12 并发取消：三路并发中取消一路，其余仍完成且有明确终态。
    sessions = [new_session() for _ in range(3)]
    boxes: list[list[tuple[str, object]]] = []

    def run(session_id: str):
        try:
            boxes.append(sse({"message": "并发取消边界", "agent": "default", "sessionId": session_id}, timeout=90))
        except Exception as error:  # noqa: BLE001
            boxes.append([("client_error", str(error))])

    threads = [threading.Thread(target=run, args=(session_id,)) for session_id in sessions]
    for thread in threads:
        thread.start()
    time.sleep(0.5)
    req("POST", f"/api/sessions/{sessions[0]}/cancel", {}, timeout=15)
    for thread in threads:
        thread.join(timeout=60)
    finals = sum(1 for box in boxes if any(
        kind in ("run_complete", "cancelled", "error", "done") for kind, _ in box))
    completed = sum(1 for box in boxes if "run_complete" in [kind for kind, _ in box])
    check("B12", "并发取消：三路均有明确终态且至少两路正常完成",
          len(boxes) == 3 and finals == 3 and completed >= 2,
          {"finals": finals, "completed": completed})


def main() -> int:
    global BASE, TOKEN
    parser = argparse.ArgumentParser()
    parser.add_argument("--round", type=int, choices=[1, 2, 3], required=True)
    parser.add_argument("--base", default=BASE)
    parser.add_argument("--password", default="Admin12345!")
    args = parser.parse_args()
    BASE = args.base.rstrip("/")

    status, body = req("POST", "/api/auth/login", {"username": "admin", "password": args.password}, token="")
    if status != 200:
        print(f"管理员登录失败：{status} {body}")
        return 2
    TOKEN = (body or {}).get("token") or ""

    if args.round == 1:
        round_one()
    elif args.round == 2:
        round_two()
    else:
        round_three()

    passed = sum(1 for _, ok, _ in RESULTS if ok)
    total = len(RESULTS)
    print(f"\nSUMMARY {passed}/{total} ({passed / total * 100:.1f}%)")
    return 0 if passed == total else 1


if __name__ == "__main__":
    sys.exit(main())
