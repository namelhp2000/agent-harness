#!/usr/bin/env python3
"""web-search / 工具结果截断修复的三轮验证（HTTP + 真实查询）。

第一轮：脚本与工具链——真实 search.py 原始 JSON、http_get 大页面 spill 与回读；
第二轮：真实 web-search 端到端——mock 模型驱动 run_skill_script，检查 SSE 工具结果与最终回答；
第三轮：回归——小结果原样、取消终态、稳定前缀、spill 目录安全。

前置：服务 5170 已用最新构建 + mock 模型启动。
  python3 scripts/e2e_web_search_fix.py --round 1|2|3
"""
from __future__ import annotations

import argparse
import glob
import http.client
import json
import os
import re
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.request

BASE = "http://localhost:5170"
TOKEN = ""
ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
WORKSPACE = os.path.join(ROOT, "workspace")
SPILL_DIR = os.path.join(WORKSPACE, ".harness", "tool-results")
SEARCH = os.path.join(ROOT, "skills", "web-search", "scripts", "search.py")
RESULTS: list[tuple[str, bool, object]] = []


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


def sse(payload, on_event=None, timeout: float = 180):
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


def new_session() -> str:
    status, created = req("POST", "/api/sessions")
    session_id = (created or {}).get("sessionId") or (created or {}).get("session", {}).get("sessionId")
    if not session_id:
        raise RuntimeError(f"创建会话失败：{status} {created}")
    return session_id


def find(events, name):
    return [data for kind, data in events if kind == name]


def unwrap_skill_output(result: str) -> str:
    """run_skill_script 返回 exit_code/stdout/stderr 信封，取出 stdout 里的 JSON。"""
    match = re.search(r"--- stdout ---\r?\n([\s\S]*?)\r?\n--- stderr ---", result or "")
    return match.group(1) if match else (result or "")


def approve_once(call_id: str) -> None:
    req("POST", f"/api/approvals/{call_id}", {"approved": True, "scope": "once"}, timeout=15)


def on_approval(kind, data):
    """网络/技能脚本工具默认需要审批：验证脚本里自动批准一次。"""
    if kind == "approval_required":
        approve_once(str(data.get("callId") or ""))


def run_search(query: str, limit: int = 5) -> dict:
    completed = subprocess.run(
        [sys.executable, SEARCH, query, "--limit", str(limit)],
        capture_output=True,
        timeout=60,
        cwd=ROOT,
    )
    raw = completed.stdout.decode("utf-8", errors="replace")
    try:
        payload = json.loads(raw)
        return {"ok": True, "bytes": len(completed.stdout), "payload": payload}
    except Exception as error:  # noqa: BLE001
        return {"ok": False, "bytes": len(completed.stdout), "error": str(error), "tail": raw[-200:]}


def round_one() -> None:
    # F01 真实脚本输出：中英文查询都必须是合法 JSON，URL 完整。
    for query in ("AI news", "北京 人工智能 最新进展"):
        result = run_search(query)
        payload = result.get("payload") or {}
        results = payload.get("results") or []
        urls = [item.get("url") for item in results]
        check(
            "F01",
            f"真实查询 {query}：脚本输出可解析且 URL 完整",
            result["ok"] and len(results) >= 3 and all(isinstance(url, str) and url.startswith("http") for url in urls),
            {"bytes": result["bytes"], "items": len(results), "firstUrl": urls[0] if urls else None},
        )

    # F02 http_get 大页面：捕获全文 → spill → 预览带元数据 → 落盘可回读。
    session = new_session()
    events = sse(
        {"message": "请抓取 https://www.rfc-editor.org/rfc/rfc9110.txt", "agent": "default", "sessionId": session},
        on_event=on_approval)
    tool_ends = find(events, "tool_end")
    target = next((item for item in tool_ends if item.get("spillId")), None)
    spill_file = os.path.join(SPILL_DIR, (target or {}).get("spillId", "") + ".txt") if target else ""
    content = ""
    if target and os.path.exists(spill_file):
        content = open(spill_file, encoding="utf-8").read()
        os.remove(spill_file)
    preview = (target or {}).get("result") or ""
    check(
        "F02",
        "http_get 大页面：落盘完整内容、预览带元数据且可按 spillId 回读",
        target is not None
        and target.get("truncationReason") == "spill"
        and int(target.get("resultChars") or 0) > 300000
        and int(target.get("keptChars") or 0) < int(target.get("resultChars") or 0)
        and "完整内容已落盘" in preview
        and "Internet Engineering Task Force" in content
        and len(content) > 300000,
        {
            "spillId": (target or {}).get("spillId"),
            "resultChars": (target or {}).get("resultChars"),
            "keptChars": (target or {}).get("keptChars"),
            "fileChars": len(content),
        },
    )


def round_two() -> None:
    # F03 真实 web-search 端到端：mock 驱动 run_skill_script，SSE 结果必须是完整可解析 JSON。
    session = new_session()
    events = sse(
        {"message": "网络搜索 AI 最新资讯", "agent": "default", "sessionId": session},
        on_event=on_approval)
    tool_ends = find(events, "tool_end")
    script_end = next(
        (item for item in tool_ends if "skill" in str(item.get("name", "")).lower()),
        None,
    )
    payload = None
    parse_error = None
    if script_end:
        try:
            payload = json.loads(unwrap_skill_output(script_end.get("result") or ""))
        except Exception as error:  # noqa: BLE001
            parse_error = str(error)
    results = (payload or {}).get("results") or []
    urls = [item.get("url") for item in results]
    check(
        "F03",
        "web-search 端到端：工具结果 JSON 可解析、条目与 URL 完整",
        script_end is not None
        and payload is not None
        and len(results) >= 3
        and all(isinstance(url, str) and url.startswith("http") for url in urls),
        {"tool": (script_end or {}).get("name"), "items": len(results), "error": parse_error,
         "resultChars": (script_end or {}).get("resultChars") if script_end else None},
    )

    final_text = "".join(
        str(item.get("text") or item.get("delta") or "")
        for kind, item in events
        if kind in ("delta", "message") and isinstance(item, dict)
    )
    run_complete = find(events, "run_complete")
    check(
        "F04",
        "web-search 对话闭环：最终回答非空且运行正常收尾",
        bool(final_text.strip()) and bool(run_complete) and run_complete[0].get("terminationReason") == "completed",
        {"answerChars": len(final_text.strip()), "reason": (run_complete[0] if run_complete else {}).get("terminationReason")},
    )

    # F05 中文查询 + emoji/长 snippet 输入不破坏 JSON。
    cjk = sse(
        {"message": "网络搜索 北京 人工智能 最新进展", "agent": "default", "sessionId": new_session()},
        on_event=on_approval)
    cjk_end = next((item for item in find(cjk, "tool_end") if "query" in (item.get("result") or "")), None)
    cjk_payload = None
    try:
        cjk_payload = json.loads(unwrap_skill_output((cjk_end or {}).get("result") or ""))
    except Exception:  # noqa: BLE001
        pass
    check(
        "F05",
        "中文查询：JSON 可解析且 query 与条目完整",
        cjk_payload is not None
        and (cjk_payload.get("query") or "").startswith("北京")
        and len(cjk_payload.get("results") or []) >= 3,
        {"query": (cjk_payload or {}).get("query"), "items": len((cjk_payload or {}).get("results") or [])},
    )


def round_three() -> None:
    # B01 小结果保持原样：不落盘、无截断元数据。
    events = sse({"message": "看看工作目录文件", "agent": "default", "sessionId": new_session()})
    tool_ends = find(events, "tool_end")
    small = next((item for item in tool_ends if int(item.get("resultChars") or 0) < 1000), None)
    check(
        "B01",
        "小结果原样：无 spillId、无截断标记",
        small is not None and not small.get("spillId") and not small.get("truncated"),
        {"tool": (small or {}).get("name"), "resultChars": (small or {}).get("resultChars")},
    )

    # B02 取消终态仍可识别。
    session = new_session()
    box: list[list[tuple[str, object]]] = []
    gate = threading.Event()

    def on_event(kind, data):
        if kind == "approval_required":
            gate.set()

    def run():
        try:
            box.append(sse({"message": "帮我写个文件", "agent": "default", "sessionId": session}, on_event=on_event, timeout=60))
        except Exception as error:  # noqa: BLE001
            box.append([("client_error", str(error))])

    thread = threading.Thread(target=run)
    thread.start()
    gate.wait(10)
    req("POST", f"/api/sessions/{session}/cancel", {}, timeout=15)
    thread.join(timeout=30)
    cancelled = find(box[0], "cancelled") if box else []
    check("B02", "取消回归：SSE cancelled.reason 仍为 user_cancel",
          bool(cancelled) and cancelled[0].get("reason") == "user_cancel", (cancelled[0] if cancelled else None))

    # B03 前缀稳定回归。
    session = new_session()
    first = sse({"message": "前缀回归 1", "agent": "default", "sessionId": session})
    second = sse({"message": "前缀回归 2", "agent": "default", "sessionId": session})
    a = find(first, "system_prompt")
    b = find(second, "system_prompt")
    check("B03", "前缀稳定回归：跨轮哈希一致且第二次未变化",
          bool(a) and bool(b) and a[0].get("prefixHash") == b[0].get("prefixHash") and not b[0].get("prefixChanged"),
          {"first": a[0].get("prefixHash") if a else None, "second": b[0].get("prefixHash") if b else None})

    # B04 spill 目录路径安全（不逃逸工作区）。
    safe = True
    for path in glob.glob(os.path.join(SPILL_DIR, "*")):
        name = os.path.basename(path)
        if not name.startswith("spill-") or not name.endswith(".txt") or ".." in name:
            safe = False
        if os.path.commonpath([os.path.abspath(path), WORKSPACE]) != WORKSPACE:
            safe = False
    check("B04", "spill 目录安全：文件名合法且不逃逸工作区", safe, glob.glob(os.path.join(SPILL_DIR, "*"))[:3])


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
    print(f"\nSUMMARY {passed}/{len(RESULTS)}")
    return 0 if passed == len(RESULTS) else 1


if __name__ == "__main__":
    sys.exit(main())
