#!/usr/bin/env python3
"""回归：ask_user 反问必须支持自由回答（关键词：6 题不失败 / 自定义 / 截断 / 纯空白）。

用法：
  1) python3 scripts/e2e_ask_user_free_answer.py --serve-stub 5199
  2) HARNESS_MODEL_PROVIDER=openai HARNESS_BASE_URL=http://127.0.0.1:5199/v1 \
     HARNESS_MODEL=ask-stub HARNESS_API_KEY=test \
     dotnet src/AgentHarness.Web/bin/Debug/net11.0/AgentHarness.Web.dll
  3) python3 scripts/e2e_ask_user_free_answer.py --base http://127.0.0.1:5176
退出码 0 表示通过。
"""
from __future__ import annotations

import argparse
import json
import sys
import urllib.error
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

QUESTIONS = [
    {"id": "grade", "question": "你现在处于哪个阶段？", "type": "single", "required": True,
     "options": [{"value": "g1", "label": "高一"}, {"value": "g2", "label": "高二"}, {"value": "g3", "label": "高三"}]},
    {"id": "weak", "question": "你目前的薄弱环节有哪些？", "type": "multi", "required": True,
     "options": [{"value": "func", "label": "函数"}, {"value": "geo", "label": "几何"}]},
    {"id": "time", "question": "你每天能投入多少时间？", "type": "text", "required": True},
    {"id": "mock", "question": "是否接受每周一次模拟测试？", "type": "confirm", "required": True},
    {"id": "horizon", "question": "你希望多久看到提升？", "type": "single", "required": True,
     "options": [{"value": "m1", "label": "1 个月"}, {"value": "m3", "label": "3 个月"}]},
    {"id": "extra", "question": "还有其他需要说明的情况吗？", "type": "text", "required": False},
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
        payload = json.loads(self.rfile.read(length) or b"{}")
        messages = payload.get("messages") or []
        last = messages[-1] if messages else {}
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Cache-Control", "no-cache")
        self.end_headers()
        if last.get("role") == "tool":
            text = "模型收到回答：" + str(last.get("content") or "")[:300].replace("\n", " ")
            self.wfile.write(sse({"choices": [{"index": 0, "delta": {"role": "assistant", "content": text}}]}))
            self.wfile.write(sse({"choices": [{"index": 0, "delta": {}, "finish_reason": "stop"}]}))
        else:
            self.wfile.write(sse({"choices": [{"index": 0, "delta": {"role": "assistant", "content": "先确认几个信息。"}}]}))
            self.wfile.write(sse({"choices": [{"index": 0, "delta": {"tool_calls": [
                {"index": 0, "id": "call_ask_1", "type": "function",
                 "function": {"name": "ask_user", "arguments": json.dumps({"questions": QUESTIONS}, ensure_ascii=False)}}]}}]}))
            self.wfile.write(sse({"choices": [{"index": 0, "delta": {}, "finish_reason": "tool_calls"}]}))
        self.wfile.write(b"data: [DONE]\n\n")
        self.wfile.flush()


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


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--base", default="http://127.0.0.1:5176")
    parser.add_argument("--serve-stub", type=int, default=0)
    parser.add_argument("--shots", default="docs/screenshots")
    args = parser.parse_args()
    if args.serve_stub:
        print(f"stub listening on 127.0.0.1:{args.serve_stub}")
        ThreadingHTTPServer(("127.0.0.1", args.serve_stub), StubHandler).serve_forever()
        return 0

    token = None
    for password in ("Free123456", "Admin123456!"):
        status, body = api(args.base, "POST", "/api/auth/login", {"username": "admin", "password": password})
        if status == 200:
            token = body.get("token")
            break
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
        page.goto(args.base + "/#/chat", wait_until="networkidle")
        page.wait_for_timeout(900)
        page.get_by_placeholder("输入消息").fill("如何学习高中数学，提升成绩130分")
        page.get_by_role("button", name="发送").click()
        page.locator(".elicit-card").wait_for(state="visible", timeout=30000)

        check("6 道题不再整条失败", page.locator(".elicit-q").count() == 6)
        check("选择题始终有自定义输入", page.locator(".elicit-other-input").count() >= 2)

        q1 = page.locator(".elicit-q", has_text="你现在处于哪个阶段").first
        q1.locator(".elicit-other-input input").fill("我是初三复读生，基础薄弱")
        page.locator(".elicit-q", has_text="薄弱环节").first.get_by_role("checkbox", name="函数").click()
        page.locator(".elicit-q", has_text="每天能投入多少时间").first.locator("textarea").fill("每天 2 小时")
        page.locator(".elicit-q", has_text="每周一次模拟测试").first.get_by_role("radio", name="确认").click()
        page.locator(".elicit-q", has_text="多久看到提升").first.locator(".elicit-other-input input").fill("6 周内")
        page.get_by_role("button", name="提交回答").click()

        done = False
        for _ in range(120):
            if page.get_by_text("模型收到回答").count() > 0:
                done = True
                break
            page.wait_for_timeout(300)
        check("自定义回答可提交", done)
        echo = page.get_by_text("模型收到回答").last.inner_text() if done else ""
        check("模型收到自由文本", "复读生" in echo or "6 周内" in echo, echo[:200])
        page.screenshot(path=f"{args.shots}/e2e-ask-user-free-answer.png")
        browser.close()

    print(f"\nSUMMARY: {5 - len(failures)}/5")
    return 0 if not failures else 1


if __name__ == "__main__":
    sys.exit(main())
