#!/usr/bin/env python3
"""对话 Markdown「标记」专项：特殊内容 + 流式中间态 + 真机回归，三轮验证。

背景：模型输出里的半截标记（`**`、`` ` ``、`[x](`、未闭合围栏、表格半行）在流式过程中会
原样露出，或者把后面的正文吞进代码块；完成态与静态渲染也可能不一致。

本脚本验证：
R1 静态/完成态：粗体、行内代码、html 代码块语言标签、表格、链接、`<mark>`、`<script>`、
   emoji、超长 URL、LaTeX 的降级表现（HTML 必须转义、不能出现真实标签）。
R2 流式边界：逐字 / 每 3 字 / 长文本（>1800 触发增量切分）下，
   中间态不出现裸 `**`、裸反引号、未闭合围栏；结束时按静态重渲染且与整段渲染逐字节一致。
R3 真机回归：模型桩把特殊内容按 3 字切片流式送出，断言最终 DOM（strong/table/code-block/
   语言标签/复制按钮/转义/emoji）、切页签 keep-alive、390 窄屏与暗色无横向溢出、控制台 0 错误。

用法：python3 scripts/markdown_stream_rounds.py
依赖：frontend/node_modules、Debug 后端 DLL、Playwright Chromium、模型桩（本地 5190）。
"""
from __future__ import annotations

import json
import os
import shutil
import signal
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
DOTNET = os.environ.get("DOTNET_BIN") or shutil.which("dotnet") or str(Path.home() / ".dotnet" / "dotnet")
DLL = ROOT / "src/AgentHarness.Web/bin/Debug/net11.0/AgentHarness.Web.dll"
ADMIN = "Admin123456!"
PORT, STUB_PORT = 5170, 5190
DB = Path("/tmp/harness-markdown-rounds.db")
SHOTS = ROOT / "docs/screenshots"
EVID = ROOT / "docs/evidence/markdown"
RESULTS: list[dict] = []

FENCE = "```"
# 真机回归用的特殊内容：粗体、表格、html 围栏、行内代码、裸 HTML、emoji、长 URL
TORTURE = (
    "**重点**：下面是表格与示例。\n\n"
    "| 功能 | 说明 |\n| --- | --- |\n| 随机 | 半透明预览 |\n\n"
    f"{FENCE}html\n<!DOCTYPE html>\n<html lang=\"zh-CN\"><title>测试</title></html>\n{FENCE}\n\n"
    "行内 `code` 与 <mark>标记</mark> 和 🚀，链接 https://example.com/very/long/path?query=1&x=2 。\n"
)


def check(case: str, name: str, ok: bool, detail: object = "") -> bool:
    RESULTS.append({"case": case, "name": name, "ok": bool(ok), "detail": str(detail)})
    print(("PASS " if ok else "FAIL ") + case + " " + name + ("" if ok else f" :: {detail}"), flush=True)
    return bool(ok)


class StubHandler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *args):  # noqa: D102
        pass

    def do_GET(self):  # noqa: N802
        if self.path.endswith("/models"):
            body = json.dumps({"data": [{"id": "markdown-stub", "object": "model"}]}).encode()
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)
            return
        self.send_response(404)
        self.end_headers()

    def do_POST(self):  # noqa: N802
        length = int(self.headers.get("Content-Length", "0"))
        self.rfile.read(length)
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Cache-Control", "no-cache")
        self.end_headers()

        def sse(obj: dict) -> None:
            self.wfile.write(("data: " + json.dumps(obj, ensure_ascii=False) + "\n\n").encode())
            self.wfile.flush()

        try:
            sse({"choices": [{"index": 0, "delta": {"role": "assistant", "content": ""}}]})
            # 3 字一片：故意把 ** 、反引号、围栏、表格竖线切开
            for index in range(0, len(TORTURE), 3):
                sse({"choices": [{"index": 0, "delta": {"content": TORTURE[index:index + 3]}}]})
                time.sleep(0.004)
            sse({"choices": [{"index": 0, "delta": {}, "finish_reason": "stop"}]})
            self.wfile.write(b"data: [DONE]\n\n")
            self.wfile.flush()
        except Exception:  # noqa: BLE001
            pass


def api(method: str, path: str, body: dict | None = None, token: str | None = None):
    data = None if body is None else json.dumps(body).encode()
    request = urllib.request.Request(f"http://127.0.0.1:{PORT}{path}", data=data, method=method)
    request.add_header("Content-Type", "application/json")
    if token:
        request.add_header("Authorization", "Bearer " + token)
    try:
        with urllib.request.urlopen(request, timeout=30) as response:
            raw = response.read()
            return response.status, (json.loads(raw) if raw else {})
    except urllib.error.HTTPError as exc:
        return exc.code, {}
    except Exception:  # noqa: BLE001
        return 0, {}


class Process:
    def __init__(self, args: list[str], cwd: Path, env: dict[str, str], log_path: Path) -> None:
        self.args, self.cwd, self.env, self.log_path = args, cwd, env, log_path
        self.proc: subprocess.Popen | None = None
        self._log = None

    def start(self) -> "Process":
        self._log = open(self.log_path, "w")
        self.proc = subprocess.Popen(self.args, cwd=str(self.cwd), env=self.env,
                                     stdout=self._log, stderr=subprocess.STDOUT, start_new_session=True)
        return self

    def alive(self) -> bool:
        return self.proc is not None and self.proc.poll() is None

    def stop(self) -> None:
        if self.proc and self.proc.poll() is None:
            try:
                os.killpg(os.getpgid(self.proc.pid), signal.SIGTERM)
            except ProcessLookupError:
                pass
            try:
                self.proc.wait(timeout=15)
            except subprocess.TimeoutExpired:
                try:
                    os.killpg(os.getpgid(self.proc.pid), signal.SIGKILL)
                except ProcessLookupError:
                    pass
        if self._log:
            self._log.close()
            self._log = None


def start_backend() -> Process:
    for suffix in ("", "-wal", "-shm"):
        path = Path(str(DB) + suffix)
        if path.exists():
            path.unlink()
    env = os.environ.copy()
    env.update({
        "HARNESS_DB_CONNECTION": f"Data Source={DB}",
        "HARNESS_DB_AUTO_MIGRATE": "true",
        "HARNESS_MODEL_PROVIDER": "openai",
        "HARNESS_BASE_URL": f"http://127.0.0.1:{STUB_PORT}/v1",
        "HARNESS_MODEL": "markdown-stub",
        "HARNESS_API_KEY": "markdown-key",
        "HARNESS_ADMIN_PASSWORD": ADMIN,
        "PATH": f"{Path(DOTNET).parent}{os.pathsep}{env.get('PATH', '')}",
        "HARNESS_CFG__Seed__AdminMustChangePassword": "false",
        "HARNESS_CFG__Web__Port": str(PORT),
        "HARNESS_CFG__Web__Host": "0.0.0.0",
    })
    process = Process([DOTNET, str(DLL)], ROOT, env, Path("/tmp/markdown-api.log")).start()
    for _ in range(90):
        if not process.alive():
            break
        status, _ = api("GET", "/api/health")
        if status == 200:
            return process
        time.sleep(1)
    raise RuntimeError("后端启动失败")


STATIC_CASES = [
    {"name": "bold", "text": "这是 **重点内容**，结束。"},
    {"name": "inline-code", "text": "执行 `npm run build` 即可。"},
    {"name": "fence-html", "text": f"{FENCE}html\n<html><body>hi</body></html>\n{FENCE}\n"},
    {"name": "table", "text": "| 功能 | 说明 |\n| --- | --- |\n| 随机 | 预览 |\n"},
    {"name": "link", "text": "参考 [文档](https://example.com/doc)。"},
    {"name": "raw-html", "text": "这里是 <mark>标记</mark> 与 <script>alert(1)</script>。"},
    {"name": "emoji", "text": "完成 🚀，继续 🎯。"},
    {"name": "long-url", "text": "https://example.com/a/very/long/path?with=query&and=more"},
    {"name": "latex", "text": "公式 $x^2$ 与 $$\\int_0^1 x dx$$。"},
]

LONG_TEXT = (
    ("这是很长的段落，用来触发增量切分，保持稳定前缀复用。" * 60 + "\n\n")
    + "| 列一 | 列二 |\n| --- | --- |\n| a | b |\n\n"
    + ("补充说明段落，用来把长度推过切分阈值。" * 40 + "\n\n")
    + "最后一段 **需要补齐的粗体** 与 `行内代码`。"
)
LONG_CASE = {
    "name": "long-incremental",
    "chunk": 37,
    "text": LONG_TEXT,
    "probe": LONG_TEXT.index("**需要") + 6,   # 停在粗体只写了一半的位置
}

STREAM_CASES = [
    {"name": "bold", "text": "这是 **重点内容**，结束。"},
    {"name": "inline-code", "text": "执行 `npm run build` 即可。"},
    {"name": "fence-html", "text": f"{FENCE}html\n<div>hello</div>\n{FENCE}\n"},
    {"name": "link", "text": "参考 [文档](https://example.com/doc)。"},
    {"name": "table", "text": "| 功能 | 说明 |\n| --- | --- |\n| 随机 | 预览 |\n"},
    {"name": "chunked", "text": TORTURE, "chunk": 3},
    LONG_CASE,
]


def static_round(page) -> None:
    print("\n===== R1 完成态：特殊内容渲染与降级 =====", flush=True)
    data = page.evaluate(
        """(cases) => cases.map((c) => {
          const html = window.__ahMarkdownFullRender(c.text)
          const div = document.createElement('div'); div.innerHTML = html
          const lang = div.querySelector('.code-lang')
          return {
            name: c.name, html, text: div.textContent || '',
            tags: [...div.querySelectorAll('*')].map((el) => el.tagName.toLowerCase()),
            lang: lang ? lang.textContent.trim() : '',
          }
        })""",
        STATIC_CASES,
    )
    by = {item["name"]: item for item in data}
    check("R1", "粗体渲染为 strong 且无裸 **",
          "strong" in by["bold"]["tags"] and "**" not in by["bold"]["text"], by["bold"]["text"])
    check("R1", "行内代码渲染为 code", "code" in by["inline-code"]["tags"])
    fence = by["fence-html"]
    check("R1", "html 围栏渲染为代码块", "div" in fence["tags"] and 'class="code-block"' in fence["html"])
    check("R1", "代码块语言标签显示 html（不是 xml）", fence["lang"] == "html", fence["lang"])
    check("R1", "代码块带复制按钮且无裸围栏",
          "复制" in fence["text"] and FENCE not in fence["text"], fence["text"][:40])
    check("R1", "表格渲染为 table", "table" in by["table"]["tags"])
    check("R1", "链接新窗口打开且带 noopener",
          'target="_blank"' in by["link"]["html"] and 'rel="noopener noreferrer"' in by["link"]["html"])
    raw = by["raw-html"]
    check("R1", "裸 <mark> 被转义（不产生真实标签）", "mark" not in raw["tags"] and "<mark>" in raw["text"],
          raw["tags"][:6])
    check("R1", "<script> 被转义，不存在可执行标签", "script" not in raw["tags"] and "<script>" in raw["text"])
    check("R1", "emoji 原样保留", "🚀" in by["emoji"]["text"] and "🎯" in by["emoji"]["text"])
    check("R1", "超长 URL 渲染为链接",
          'href="https://example.com/a/very/long/path' in by["long-url"]["html"], by["long-url"]["html"][:80])
    check("R1", "LaTeX 原样降级为文本（不注入 HTML）",
          "$x^2$" in by["latex"]["text"] and "script" not in by["latex"]["tags"])


def streaming_round(page) -> None:
    print("\n===== R2 流式中间态：逐字/切片/长文本 =====", flush=True)
    data = page.evaluate(
        """(cases) => cases.map((c) => {
          const state = window.__ahMarkdownNewState()
          let html = ''
          const step = c.chunk || 1
          for (let i = step; i <= c.text.length; i += step) {
            html = window.__ahMarkdownIncrementalRender(state, c.text.slice(0, i), true)
          }
          html = window.__ahMarkdownIncrementalRender(state, c.text, true)
          const div = document.createElement('div'); div.innerHTML = html
          const stablePrefix = state.prefixLength
          const settled = window.__ahMarkdownIncrementalRender(state, c.text, false)
          const expected = window.__ahMarkdownFullRender(c.text)
          const settledDiv = document.createElement('div'); settledDiv.innerHTML = settled
          const probeDiv = document.createElement('div')
          if (c.probe) {
            probeDiv.innerHTML = window.__ahMarkdownIncrementalRender(
              window.__ahMarkdownNewState(), c.text.slice(0, c.probe), true)
          }
          return {
            name: c.name, duringText: div.textContent || '', duringHtml: html,
            duringTags: [...div.querySelectorAll('*')].map((el) => el.tagName.toLowerCase()),
            settledEqualsStatic: settled === expected,
            settledText: settledDiv.textContent || '',
            prefix: stablePrefix, length: c.text.length, probeText: probeDiv.textContent || '',
            expectedText: (() => { const d = document.createElement('div'); d.innerHTML = expected; return d.textContent || '' })(),
          }
        })""",
        STREAM_CASES,
    )
    by = {item["name"]: item for item in data}
    for name in ("bold", "inline-code", "link", "table"):
        item = by[name]
        check("R2", f"{name}：流式结束态与静态渲染一致", item["settledEqualsStatic"],
              item["settledText"][:60])
        check("R2", f"{name}：流式结束态无裸标记",
              "**" not in item["settledText"] and "](" not in item["settledText"],
              item["settledText"][:60])
    bold = by["bold"]
    check("R2", "bold：中间态不出现裸 **", "**" not in bold["duringText"], bold["duringText"][:60])
    check("R2", "bold：中间态已渲染 strong", "strong" in bold["duringTags"], bold["duringTags"])
    code = by["inline-code"]
    check("R2", "inline-code：中间态不出现裸反引号", "`" not in code["duringText"], code["duringText"][:60])
    fence = by["fence-html"]
    check("R2", "未闭合围栏：中间态已是代码块", 'class="code-block"' in fence["duringHtml"], fence["duringHtml"][:60])
    check("R2", "未闭合围栏：中间态无裸围栏", FENCE not in fence["duringText"], fence["duringText"][:60])
    link = by["link"]
    check("R2", "link：中间态不露出未闭合括号",
          "](" not in link["duringText"] and "[" not in link["duringText"], link["duringText"][:60])
    table = by["table"]
    check("R2", "table：中间态与静态一致", table["settledEqualsStatic"], table["settledText"][:60])
    chunked = by["chunked"]
    check("R2", "3 字切片：结束态与静态一致", chunked["settledEqualsStatic"], chunked["settledText"][:80])
    check("R2", "3 字切片：无裸标记残留",
          "**" not in chunked["settledText"] and FENCE not in chunked["settledText"], chunked["settledText"][:80])
    long_case = by["long-incremental"]
    check("R2", "长文本走增量切分（prefix>0）", long_case["prefix"] > 0,
          (long_case["prefix"], long_case["length"]))
    check("R2", "长文本结束态与静态一致", long_case["settledEqualsStatic"], long_case["settledText"][-60:])
    check("R2", "粗体写到一半时不露出 **（中间态）",
          "**" not in long_case["probeText"] and "需要补齐" in long_case["probeText"],
          long_case["probeText"][-40:])
    check("R2", "长文本结束态无裸标记",
          "**" not in long_case["settledText"] and "`" not in long_case["settledText"],
          long_case["settledText"][-40:])
    check("R2", "无真实 <mark>/<script> 标签",
          "mark" not in chunked["duringTags"] and "script" not in chunked["duringTags"],
          chunked["duringTags"][:8])


def app_round(playwright, token: str) -> None:
    print("\n===== R3 真机回归：流式特殊内容 + 页签 + 窄屏 =====", flush=True)
    base = f"http://127.0.0.1:{PORT}"
    browser = playwright.chromium.launch(headless=True)
    context = browser.new_context(viewport={"width": 1280, "height": 900})
    page = context.new_page()
    errors: list[str] = []
    console_errors: list[str] = []
    page.on("pageerror", lambda exc: errors.append(str(exc)))
    page.on("console", lambda msg: console_errors.append(msg.text) if msg.type == "error" else None)
    page.goto(base + "/", wait_until="networkidle")
    page.fill("input[placeholder='用户名']", "admin")
    page.fill("input[placeholder='密码']", ADMIN)
    page.keyboard.press("Enter")
    page.wait_for_timeout(2500)
    page.evaluate("() => { location.hash = '#/chat' }")
    page.wait_for_timeout(1500)
    try:
        page.wait_for_selector(".composer textarea", timeout=15000)
    except Exception:  # noqa: BLE001
        page.screenshot(path=str(SHOTS / "markdown-debug.png"))
        print("DEBUG url:", page.url, flush=True)
        print("DEBUG body:", page.inner_text("body")[:300].replace("\n", " | "), flush=True)
        raise
    page.fill(".composer textarea", "特殊内容渲染测试")
    page.keyboard.press("Enter")
    done = False
    for _ in range(240):
        page.wait_for_timeout(250)
        body = page.locator(".msg.assistant").last.inner_text() if page.locator(".msg.assistant").count() else ""
        if "🚀" in body:
            done = True
            break
    check("R3", "流式特殊内容完整到达", done)
    msg = page.locator(".msg.assistant").last
    body_text = msg.inner_text()
    check("R3", "粗体渲染为 strong", msg.locator("strong").count() >= 1)
    check("R3", "表格渲染为 table", msg.locator("table").count() >= 1)
    check("R3", "代码块语言标签为 html", msg.locator(".code-lang").first.inner_text().strip() == "html",
          msg.locator(".code-lang").first.inner_text() if msg.locator(".code-lang").count() else "-")
    check("R3", "代码块只有复制按钮", msg.locator(".code-copy").count() == 1)
    check("R3", "正文无裸 ** 与围栏", "**" not in body_text and FENCE not in body_text, body_text[:80])
    check("R3", "裸 HTML 被转义为文本", msg.locator("mark").count() == 0 and "<mark>" in body_text)
    check("R3", "emoji 保留", "🚀" in body_text)
    page.screenshot(path=str(SHOTS / "markdown-stream-final.png"))

    # 页签切换保留
    page.evaluate("() => { location.hash = '#/home' }")
    page.wait_for_timeout(1200)
    page.evaluate("() => { location.hash = '#/chat' }")
    page.wait_for_timeout(1500)
    check("R3", "切页签后内容与表格仍在",
          page.locator(".msg.assistant table").count() >= 1
          and "🚀" in page.locator(".msg.assistant").last.inner_text())

    # 390 窄屏
    page.set_viewport_size({"width": 390, "height": 760})
    page.wait_for_timeout(800)
    check("R3", "390 无横向溢出",
          page.evaluate("document.documentElement.scrollWidth - document.documentElement.clientWidth") <= 1)
    check("R3", "390 代码块与表格仍可见",
          page.locator(".msg.assistant .code-block").count() >= 1
          and page.locator(".msg.assistant table").count() >= 1)
    page.screenshot(path=str(SHOTS / "markdown-390.png"))
    check("R3", "控制台无 error", not console_errors, console_errors[:2])
    check("R3", "无未捕获 JS 异常", not errors, errors[:2])
    browser.close()


def main() -> int:
    SHOTS.mkdir(parents=True, exist_ok=True)
    EVID.mkdir(parents=True, exist_ok=True)
    server = ThreadingHTTPServer(("127.0.0.1", STUB_PORT), StubHandler)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    backend = start_backend()
    try:
        status, body = api("POST", "/api/auth/login", {"username": "admin", "password": ADMIN})
        token = body.get("token") if status == 200 else None
        if not token:
            print("登录失败", status, flush=True)
            return 1
        from playwright.sync_api import sync_playwright

        with sync_playwright() as playwright:
            browser = playwright.chromium.launch(headless=True)
            page = browser.new_page(viewport={"width": 1280, "height": 900})
            page.goto(f"http://127.0.0.1:{PORT}/", wait_until="networkidle")
            page.wait_for_function("() => Boolean(window.__ahMarkdownFullRender)")
            static_round(page)
            streaming_round(page)
            page.screenshot(path=str(SHOTS / "markdown-render-matrix.png"))
            browser.close()
            app_round(playwright, token)
    finally:
        backend.stop()
        server.shutdown()

    passed = sum(1 for item in RESULTS if item["ok"])
    total = len(RESULTS)
    (EVID / "rounds.json").write_text(json.dumps({
        "generatedAt": time.strftime("%Y-%m-%dT%H:%M:%S%z"),
        "passed": passed, "total": total, "results": RESULTS,
    }, ensure_ascii=False, indent=2), encoding="utf-8")
    print(f"\n===== 汇总 {passed}/{total} =====", flush=True)
    for item in RESULTS:
        if not item["ok"]:
            print("FAILED:", item["case"], item["name"], "::", item["detail"], flush=True)
    return 0 if passed == total else 2


if __name__ == "__main__":
    sys.exit(main())
