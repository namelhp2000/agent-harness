#!/usr/bin/env python3
"""回归：SSE 心跳存活时，等待用户反问超过空闲超时（默认 45s）不得被取消。

背景：服务端每 5s 发 `: ping` 心跳（SseWriter），但前端此前只在解析到 `event:` 数据帧时
才重置空闲计时，导致 ask_user/审批等待超过 45s 时前端主动 abort → 服务端按断流取消本轮，
界面出现“连接中断，本轮已在服务端结束（cancelled）”。本脚本锁定该行为不再回归。

用法（需先启动服务，并让模型返回 ask_user 反问）：
  1) python3 scripts/e2e_chat_idle_heartbeat.py --serve-stub 5199   # 终端 A：内置桩（返回 ask_user）
  2) HARNESS_MODEL_PROVIDER=openai HARNESS_BASE_URL=http://127.0.0.1:5199/v1 \
     HARNESS_MODEL=ask-stub dotnet src/AgentHarness.Web/bin/Debug/net11.0/AgentHarness.Web.dll
  3) python3 scripts/e2e_chat_idle_heartbeat.py --base http://127.0.0.1:5174 --wait 55
退出码 0 表示通过；仅依赖 Playwright（python -m playwright install chromium）。
"""
from __future__ import annotations

import argparse
import json
import threading
import time
import urllib.error
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

ADMIN = ("admin", "Admin123456!")
NEW_PASSWORD = "IdleHeartbeat123!"

QUESTIONS = [
    {"id": "grade", "question": "你现在处于哪个阶段？", "type": "single",
     "options": [{"value": "g1", "label": "高一"}, {"value": "g2", "label": "高二"}, {"value": "g3", "label": "高三"}]},
    {"id": "score", "question": "最近一次数学考试大概多少分（满分 150）？", "type": "single",
     "options": [{"value": "s1", "label": "90 分以下"}, {"value": "s2", "label": "90-110 分"}, {"value": "s3", "label": "110 分以上"}]},
]


def sse(obj: dict) -> bytes:
    return ("data: " + json.dumps(obj, ensure_ascii=False) + "\n\n").encode()


class StubHandler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *args):
        pass

    def do_GET(self):
        if self.path.endswith("/models"):
            body = json.dumps({"data": [{"id": "ask-stub", "object": "model"}]}).encode()
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)
            return
        self.send_response(404)
        self.end_headers()

    def do_POST(self):
        length = int(self.headers.get("Content-Length", "0"))
        raw = self.rfile.read(length) if length else b"{}"
        payload = json.loads(raw or b"{}")
        messages = payload.get("messages") or []
        last = messages[-1] if messages else {}
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Cache-Control", "no-cache")
        self.end_headers()
        if last.get("role") == "tool":
            self.wfile.write(sse({"choices": [{"index": 0, "delta": {"role": "assistant", "content": "已根据你的回答制定计划。"}}]}))
            self.wfile.write(sse({"choices": [{"index": 0, "delta": {}, "finish_reason": "stop"}]}))
        else:
            self.wfile.write(sse({"choices": [{"index": 0, "delta": {"role": "assistant", "content": "先确认几个信息。"}}]}))
            self.wfile.write(sse({"choices": [{"index": 0, "delta": {"tool_calls": [
                {"index": 0, "id": "call_ask_1", "type": "function",
                 "function": {"name": "ask_user", "arguments": json.dumps({"questions": QUESTIONS}, ensure_ascii=False)}}]}}]}))
            self.wfile.write(sse({"choices": [{"index": 0, "delta": {}, "finish_reason": "tool_calls"}]}))
        self.wfile.write(b"data: [DONE]\n\n")
        self.wfile.flush()


def serve_stub(port: int):
    ThreadingHTTPServer(("127.0.0.1", port), StubHandler).serve_forever()


def api(base: str, method: str, path: str, body=None, token=None):
    data = json.dumps(body).encode() if body is not None else None
    request = urllib.request.Request(base + path, data=data, method=method)
    request.add_header("Content-Type", "application/json")
    if token:
        request.add_header("Authorization", "Bearer " + token)
    try:
        with urllib.request.urlopen(request, timeout=30) as resp:
            return resp.status, json.loads(resp.read().decode() or "{}")
    except urllib.error.HTTPError as exc:
        return exc.code, {}


def login(base: str, password: str):
    status, body = api(base, "POST", "/api/auth/login", {"username": "admin", "password": password})
    return body.get("token") if status == 200 else None


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--base", default="http://127.0.0.1:5174")
    parser.add_argument("--wait", type=float, default=55)
    parser.add_argument("--serve-stub", type=int, default=0)
    parser.add_argument("--shots", default="docs/screenshots")
    args = parser.parse_args()

    if args.serve_stub:
        print(f"stub listening on 127.0.0.1:{args.serve_stub}")
        serve_stub(args.serve_stub)
        return 0

    token = login(args.base, ADMIN[1])
    if token:
        status, _ = api(args.base, "POST", "/api/auth/change-password",
                        {"currentPassword": ADMIN[1], "newPassword": NEW_PASSWORD}, token)
        if status == 200:
            token = login(args.base, NEW_PASSWORD)
    else:
        token = login(args.base, NEW_PASSWORD)
    if not token:
        print("FAIL 无法登录 admin")
        return 1

    from playwright.sync_api import sync_playwright

    failures = []

    def check(name: str, ok: bool, detail: str = ""):
        print(("PASS " if ok else "FAIL ") + name + ("" if ok else f" :: {detail}"))
        if not ok:
            failures.append(name)

    with sync_playwright() as playwright:
        browser = playwright.chromium.launch(headless=True)
        context = browser.new_context(viewport={"width": 1280, "height": 900})
        context.add_init_script("localStorage.setItem('harness.token','%s')" % token)
        page = context.new_page()
        aborted = []
        page.on("requestfailed", lambda r: aborted.append(r.url) if "/api/chat" in r.url else None)
        page.goto(args.base + "/#/chat", wait_until="networkidle")
        page.wait_for_timeout(1000)
        page.get_by_placeholder("输入消息").fill("如何学习高中数学，提升成绩130分，给出详细计划")
        page.get_by_role("button", name="发送").click()

        appeared = False
        for _ in range(120):
            if page.get_by_text("你现在处于哪个阶段").count() > 0:
                appeared = True
                break
            page.wait_for_timeout(500)
        check("反问卡片出现", appeared)

        page.wait_for_timeout(int(args.wait * 1000))
        check(f"等待 {args.wait:.0f}s 后未被断流取消", page.get_by_text("连接中断").count() == 0)
        check("反问卡片仍在等待", page.get_by_text("你现在处于哪个阶段").count() > 0)
        check("期间 /api/chat 未被中断", not aborted, aborted[-2:])

        options = page.locator(".elicit-option")
        options.nth(0).click()
        options.nth(3).click()
        page.get_by_role("button", name="提交回答").click()

        done = False
        for _ in range(240):
            if page.get_by_text("已根据你的回答制定计划").count() > 0:
                done = True
                break
            page.wait_for_timeout(500)
        check("回答后正常完成", done)
        page.screenshot(path=f"{args.shots}/e2e-chat-idle-heartbeat.png")
        browser.close()

    print(f"\nSUMMARY: {5 - len(failures)}/5")
    return 0 if not failures else 1


if __name__ == "__main__":
    raise SystemExit(main())
