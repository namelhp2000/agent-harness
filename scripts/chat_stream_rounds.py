#!/usr/bin/env python3
"""智能体对话长稳/中断/大输出回归：Vite(5173) 与生产(5170) 两种入口。

背景：用户在“操作智能体对话”时 Vite dev server 直接退出（Windows 退出码 -1073740791 / 0xC0000409，
终端无 JS 堆栈）。该退出码是进程级 fail-fast（abort），Linux 上无法等价复现；
本脚本用真实浏览器把对话链路上所有可复现的风险路径压一遍，并给出每次运行的
Vite 内存 / 浏览器堆 / 上游 SSE 连接数，作为“不再崩溃、也不再泄漏”的证据。

覆盖：
R1 开发态 30 轮长稳（每轮断言回复、内存采样、SSE 连接回收）
R2 中断：停止按钮 ×5、切页签继续跑、离开页面中止、刷新恢复
R3 单帧 4MB 大输出：渲染耗时、页面可交互、堆占用
R4 390 窄屏 + 亮色主题下的对话
R5 生产入口 5170：基础轮次、停止、离页中止

用法：python3 scripts/chat_stream_rounds.py [--round N]
依赖：frontend/node_modules、Debug 后端 DLL、Playwright Chromium、模型桩（本地 5191）。
"""
from __future__ import annotations

import argparse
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
VITE_BIN = ROOT / "frontend/node_modules/vite/bin/vite.js"
ADMIN = "Admin123456!"
PORT, STUB_PORT, DEV_PORT = 5170, 5191, 5173
DB = Path("/tmp/harness-chat-stream.db")
SHOTS = ROOT / "docs/screenshots"
EVID = ROOT / "docs/evidence/chat-stream"
RESULTS: list[dict] = []
METRICS: list[dict] = []

# 上游 SSE 连接计数：用来证明中断后没有悬挂的连接
STREAM = {"active": 0, "total": 0, "cancelled": 0, "peak": 0}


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
            body = json.dumps({"data": [{"id": "chat-stream-stub", "object": "model"}]}).encode()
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
        payload = json.loads(self.rfile.read(length) or b"{}")
        messages = payload.get("messages") or []
        text = " ".join(str(message.get("content") or "") for message in messages)
        # 回显本轮用户输入：虚拟列表会随滚动丢弃旧行，断言必须按内容而不是 DOM 条数
        last_user = next((str(message.get("content") or "") for message in reversed(messages)
                          if message.get("role") == "user"), "")
        marker = "⟦" + last_user[:24] + "⟧"
        slow = "slow" in text
        huge = "huge" in text
        STREAM["active"] += 1
        STREAM["total"] += 1
        STREAM["peak"] = max(STREAM["peak"], STREAM["active"])
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Cache-Control", "no-cache")
        self.end_headers()

        def sse(obj: dict) -> None:
            self.wfile.write(("data: " + json.dumps(obj, ensure_ascii=False) + "\n\n").encode())
            self.wfile.flush()

        try:
            sse({"choices": [{"index": 0, "delta": {"content": marker}}]})
            if huge:
                block = "## 大输出验证\n\n" + ("这是一段用于验证超大单帧渲染的文本。" * 120) + "\n\n"
                body = (block * (4 * 1024 * 1024 // len(block) + 1))[: 4 * 1024 * 1024]
                sse({"choices": [{"index": 0, "delta": {"content": body}}]})
                sse({"choices": [{"index": 0, "delta": {}, "finish_reason": "stop"}]})
                self.wfile.write(b"data: [DONE]\n\n")
                self.wfile.flush()
                return
            rounds = 12 if slow else 3
            for index in range(rounds):
                sse({"choices": [{"index": 0, "delta": {"content": f"片段{index}。"}}]})
                time.sleep(0.5 if slow else 0.02)
            sse({"choices": [{"index": 0, "delta": {}, "finish_reason": "stop"}]})
            self.wfile.write(b"data: [DONE]\n\n")
            self.wfile.flush()
        except Exception:  # noqa: BLE001
            # 客户端/后端断开：本轮被取消，连接随后关闭
            STREAM["cancelled"] += 1
        finally:
            STREAM["active"] -= 1


def start_stub() -> dict:
    server = ThreadingHTTPServer(("127.0.0.1", STUB_PORT), StubHandler)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    return {"server": server}


def api(method: str, path: str, body: dict | None = None, token: str | None = None, port: int = PORT):
    data = None if body is None else json.dumps(body).encode()
    request = urllib.request.Request(f"http://127.0.0.1:{port}{path}", data=data, method=method)
    request.add_header("Content-Type", "application/json")
    if token:
        request.add_header("Authorization", "Bearer " + token)
    try:
        with urllib.request.urlopen(request, timeout=30) as response:
            raw = response.read()
            return response.status, (json.loads(raw) if raw else {})
    except urllib.error.HTTPError as exc:
        raw = exc.read() or b"{}"
        try:
            parsed = json.loads(raw)
        except json.JSONDecodeError:
            parsed = {}
        return exc.code, parsed
    except Exception as exc:  # noqa: BLE001
        return 0, {"transport": repr(exc)}


class Process:
    def __init__(self, args: list[str], cwd: Path, env: dict[str, str], log_path: Path) -> None:
        self.args, self.cwd, self.env, self.log_path = args, cwd, env, log_path
        self.proc: subprocess.Popen | None = None
        self._log = None

    def start(self) -> "Process":
        self.log_path.parent.mkdir(parents=True, exist_ok=True)
        self._log = open(self.log_path, "a")
        self.proc = subprocess.Popen(
            self.args, cwd=str(self.cwd), env=self.env,
            stdout=self._log, stderr=subprocess.STDOUT, start_new_session=True,
        )
        return self

    def alive(self) -> bool:
        return self.proc is not None and self.proc.poll() is None

    def rss_mb(self) -> int:
        if not self.proc:
            return -1
        try:
            for line in Path(f"/proc/{self.proc.pid}/status").read_text().splitlines():
                if line.startswith("VmRSS:"):
                    return int(line.split()[1]) // 1024
        except Exception:  # noqa: BLE001
            pass
        return -1

    def log_text(self) -> str:
        return self.log_path.read_text(encoding="utf-8", errors="replace") if self.log_path.exists() else ""

    def stop(self) -> None:
        if self.proc is None:
            return
        if self.proc.poll() is None:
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
                self.proc.wait(timeout=10)
        if self._log is not None:
            self._log.close()
            self._log = None
        self.proc = None


def reset_db() -> None:
    for suffix in ("", "-wal", "-shm"):
        candidate = Path(str(DB) + suffix)
        if candidate.exists():
            candidate.unlink()


def start_backend() -> Process:
    env = os.environ.copy()
    env.update({
        "HARNESS_DB_CONNECTION": f"Data Source={DB}",
        "HARNESS_DB_AUTO_MIGRATE": "true",
        "HARNESS_MODEL_PROVIDER": "openai",
        "HARNESS_BASE_URL": f"http://127.0.0.1:{STUB_PORT}/v1",
        "HARNESS_MODEL": "chat-stream-stub",
        "HARNESS_API_KEY": "chat-stream-key",
        "HARNESS_ADMIN_PASSWORD": ADMIN,
        "PATH": f"{Path(DOTNET).parent}{os.pathsep}{env.get('PATH', '')}",
        "HARNESS_CFG__Seed__AdminMustChangePassword": "false",
        "HARNESS_CFG__Web__Port": str(PORT),
        "HARNESS_CFG__Web__Host": "0.0.0.0",
        # 心跳保持后端默认 5s，空闲超时保持默认 45s，验证的是真实生产语义
    })
    process = Process([DOTNET, str(DLL)], ROOT, env, Path("/tmp/chat-stream-api.log")).start()
    for _ in range(90):
        if not process.alive():
            break
        status, _ = api("GET", "/api/health")
        if status == 200:
            return process
        time.sleep(1)
    raise RuntimeError(f"后端启动失败：\n{process.log_text()[-2000:]}")


def start_dev() -> Process:
    env = os.environ.copy()
    process = Process(["node", str(VITE_BIN), "--port", str(DEV_PORT), "--strictPort"],
                      ROOT / "frontend", env, Path("/tmp/chat-stream-vite.log")).start()
    for _ in range(60):
        if not process.alive():
            break
        try:
            with urllib.request.urlopen(f"http://localhost:{DEV_PORT}/", timeout=2) as response:
                if response.status == 200:
                    return process
        except Exception:  # noqa: BLE001
            pass
        time.sleep(1)
    raise RuntimeError(f"Vite 启动失败：\n{process.log_text()[-2000:]}")


def new_page(playwright, token: str, viewport: dict | None = None, theme: str = "dark"):
    browser = playwright.chromium.launch(headless=True, args=["--enable-precise-memory-info"])
    context = browser.new_context(viewport=viewport or {"width": 1280, "height": 800})
    context.add_init_script(
        "localStorage.setItem('harness.token', %s); localStorage.setItem('ah.theme', %s);"
        % (json.dumps(token), json.dumps(theme))
    )
    return browser, context, context.new_page()


def open_chat(page, base: str) -> None:
    page.goto(base + "/", wait_until="networkidle")
    page.goto(base + "/#/chat", wait_until="networkidle")
    page.reload(wait_until="networkidle")
    page.wait_for_timeout(2200)


def assistant_count(page) -> int:
    return page.locator(".msg.assistant").count()


def assistant_text(page) -> str:
    if not page.locator(".msg.assistant").count():
        return ""
    return page.locator(".msg.assistant").last.inner_text()


def send(page, message: str) -> None:
    page.fill(".composer textarea", message)
    page.keyboard.press("Enter")


def wait_idle(page, timeout_ms: int = 20000) -> bool:
    deadline = time.time() + timeout_ms / 1000
    while time.time() < deadline:
        if page.locator(".composer button:has-text('发送')").count() > 0:
            return True
        page.wait_for_timeout(200)
    return False


def heap_mb(page) -> int:
    try:
        return int(page.evaluate(
            "() => performance.memory ? Math.round(performance.memory.usedJSHeapSize / 1048576) : -1"))
    except Exception:  # noqa: BLE001
        return -1


def metric(case: str, **values: object) -> None:
    METRICS.append({"case": case, **values})
    print("METRIC " + case + " " + json.dumps(values, ensure_ascii=False), flush=True)


# ---------------------------------------------------------------- R1
def round1(playwright, token: str, dev: Process) -> None:
    print("\n===== R1 开发态 30 轮长稳 =====", flush=True)
    browser, context, page = new_page(playwright, token)
    errors: list[str] = []
    page.on("pageerror", lambda exc: errors.append(str(exc)))
    open_chat(page, f"http://localhost:{DEV_PORT}")
    baseline_rss = dev.rss_mb()
    samples = []
    failures = 0
    for index in range(30):
        # 上一轮彻底结束后再发下一条，否则 running 期间 composer 禁用、回车被忽略
        wait_idle(page, 10000)
        marker = f"长稳第{index}轮"
        send(page, marker)
        ok = False
        for _ in range(150):
            page.wait_for_timeout(100)
            if marker in assistant_text(page):
                ok = True
                break
        if not ok:
            failures += 1
        if index % 10 == 9:
            samples.append({"round": index + 1, "viteRssMb": dev.rss_mb(), "jsHeapMb": heap_mb(page)})
        if not dev.alive():
            check("R1", f"第 {index + 1} 轮时 Vite 仍存活", False, dev.proc.poll() if dev.proc else None)
            break
    check("R1", "30 轮对话全部拿到回复", failures == 0, f"{30 - failures}/30")
    check("R1", "30 轮后 Vite 进程存活", dev.alive())
    check("R1", "30 轮后无前端 JS 异常", not errors, errors[:3])
    growth = samples[-1]["viteRssMb"] - baseline_rss if samples else 999
    check("R1", "Vite 内存增长 < 150MB", growth < 150, f"{baseline_rss}→{samples[-1]['viteRssMb'] if samples else '?'} MB")
    check("R1", "浏览器堆 < 400MB", (samples[-1]["jsHeapMb"] if samples else 0) < 400,
          samples[-1]["jsHeapMb"] if samples else "?")
    check("R1", "上游 SSE 连接全部关闭", STREAM["active"] == 0, STREAM)
    metric("R1", baselineRssMb=baseline_rss, samples=samples, stream=dict(STREAM))
    page.screenshot(path=str(SHOTS / "chat-stable-30.png"))
    browser.close()


# ---------------------------------------------------------------- R2
def round2(playwright, token: str, dev: Process) -> None:
    print("\n===== R2 中断：停止 / 切页签 / 离页 / 刷新 =====", flush=True)
    base = f"http://localhost:{DEV_PORT}"
    # 2.1 停止按钮 ×5
    browser, context, page = new_page(playwright, token)
    errors: list[str] = []
    page.on("pageerror", lambda exc: errors.append(str(exc)))
    open_chat(page, base)
    stopped_ok = 0
    for index in range(5):
        before = assistant_count(page)
        send(page, f"slow 停止第{index}轮")
        for _ in range(40):
            page.wait_for_timeout(150)
            if page.locator(".composer button:has-text('停止')").count() > 0:
                break
        page.wait_for_timeout(1500)
        stop = page.locator(".composer button:has-text('停止')")
        if stop.count():
            stop.first.click()
        if wait_idle(page, 15000):
            stopped_ok += 1
        page.wait_for_timeout(400)
    check("R2", "停止按钮 5 次都能回到可发送态", stopped_ok == 5, f"{stopped_ok}/5")
    check("R2", "停止后没有残留“本轮运行中”", page.locator(".composer-hint-live").count() == 0)
    check("R2", "停止 5 次后 Vite 存活", dev.alive())
    check("R2", "停止过程无前端异常", not errors, errors[:3])

    # 2.2 切页签：流在后台继续，切回来消息完整
    before = assistant_count(page)
    send(page, "slow 切页签")
    page.wait_for_timeout(2000)
    page.evaluate("() => { location.hash = '#/home' }")
    page.wait_for_timeout(6000)
    page.evaluate("() => { location.hash = '#/chat' }")
    page.wait_for_timeout(2500)
    text = assistant_text(page)
    check("R2", "切回后消息仍完整", "切页签" in text and "片段11" in text, text[-60:])
    check("R2", "切页签没有重复消息", assistant_count(page) <= before + 1, (before, assistant_count(page)))

    # 2.3 离开页面：上游 SSE 应被取消
    page.evaluate("() => { location.hash = '#/chat' }")
    page.wait_for_timeout(300)
    send(page, "slow 离页中止")
    page.wait_for_timeout(2500)
    active_before = STREAM["active"]
    page.goto("about:blank", wait_until="load")
    closed = False
    for _ in range(30):
        time.sleep(0.2)
        if STREAM["active"] == 0:
            closed = True
            break
    check("R2", "离开页面后上游 SSE 被关闭", active_before >= 1 and closed, (active_before, STREAM))
    check("R2", "离页中止后 Vite 存活", dev.alive())
    page.screenshot(path=str(SHOTS / "chat-abort.png"))
    browser.close()

    # 2.4 刷新恢复
    browser, context, page = new_page(playwright, token)
    errors2: list[str] = []
    page.on("pageerror", lambda exc: errors2.append(str(exc)))
    open_chat(page, base)
    before = assistant_count(page)
    send(page, "slow 刷新中断")
    page.wait_for_timeout(2500)
    page.reload(wait_until="networkidle")
    page.wait_for_timeout(2500)
    check("R2", "刷新后没有卡在运行中", page.locator(".composer-hint-live").count() == 0)
    # 刷新后默认是空白新会话，历史要从左侧会话列表恢复
    page.locator(".session-item").first.click()
    page.wait_for_timeout(2200)
    check("R2", "刷新后可从历史会话恢复对话", assistant_count(page) >= 1, assistant_count(page))
    check("R2", "刷新恢复后仍可继续对话", (send(page, "刷新后继续"), wait_idle(page, 20000))[1])
    check("R2", "刷新过程无前端异常", not errors2, errors2[:3])
    check("R2", "中断场景后 Vite 存活", dev.alive())
    metric("R2", stream=dict(STREAM))
    browser.close()


# ---------------------------------------------------------------- R3
def round3(playwright, token: str, dev: Process) -> None:
    print("\n===== R3 单帧 4MB 大输出 =====", flush=True)
    browser, context, page = new_page(playwright, token)
    crashed = {"v": False}
    page.on("crash", lambda _: crashed.__setitem__("v", True))
    errors: list[str] = []
    page.on("pageerror", lambda exc: errors.append(str(exc)))
    open_chat(page, f"http://localhost:{DEV_PORT}")
    started = time.time()
    send(page, "huge 4MB 单帧")
    rendered = 0.0
    for _ in range(240):
        page.wait_for_timeout(250)
        if len(assistant_text(page)) > 100000:
            rendered = time.time() - started
            break
    check("R3", "4MB 消息渲染完成", rendered > 0, rendered)
    check("R3", "渲染耗时 < 20s", 0 < rendered < 20, rendered)
    responsive = 99.0
    try:
        tick = time.time()
        page.evaluate("() => 1 + 1")
        responsive = time.time() - tick
    except Exception:  # noqa: BLE001
        responsive = 99.0
    check("R3", "大输出后页面可交互（<1s）", responsive < 1, responsive)
    text_len = len(assistant_text(page))
    check("R3", "超大消息按上限截断渲染", 100000 < text_len < 160000, text_len)
    check("R3", "截断有明确提示", page.locator(".markdown-clip").count() >= 1)
    check("R3", "标签页未崩溃", not crashed["v"])
    check("R3", "无前端异常", not errors, errors[:2])
    check("R3", "Vite 存活", dev.alive())
    metric("R3", renderSeconds=round(rendered, 2), responsiveSeconds=round(responsive, 3), jsHeapMb=heap_mb(page))
    page.screenshot(path=str(SHOTS / "chat-huge-frame.png"))
    browser.close()


# ---------------------------------------------------------------- R4
def round4(playwright, token: str, dev: Process) -> None:
    print("\n===== R4 390 窄屏 + 亮色主题 =====", flush=True)
    browser, context, page = new_page(playwright, token, viewport={"width": 390, "height": 720}, theme="light")
    errors: list[str] = []
    page.on("pageerror", lambda exc: errors.append(str(exc)))
    open_chat(page, f"http://localhost:{DEV_PORT}")
    check("R4", "390 单页隐藏页签栏", page.locator(".tabbar").count() == 0)
    send(page, "390 窄屏对话")
    ok = False
    for _ in range(120):
        page.wait_for_timeout(150)
        if "390 窄屏对话" in assistant_text(page):
            ok = True
            break
    check("R4", "390 窄屏可完成一轮对话", ok)
    check("R4", "390 无横向溢出",
          page.evaluate("document.documentElement.scrollWidth - document.documentElement.clientWidth") <= 1)
    check("R4", "亮色主题下对话正常", not page.evaluate("document.documentElement.classList.contains('dark')"))
    check("R4", "390/亮色无前端异常", not errors, errors[:2])
    check("R4", "Vite 存活", dev.alive())
    page.screenshot(path=str(SHOTS / "chat-390-light.png"))
    browser.close()


# ---------------------------------------------------------------- R5
def round5(playwright, token: str) -> None:
    print("\n===== R5 生产入口 5170 =====", flush=True)
    base = f"http://127.0.0.1:{PORT}"
    browser, context, page = new_page(playwright, token)
    errors: list[str] = []
    page.on("pageerror", lambda exc: errors.append(str(exc)))
    open_chat(page, base)
    failures = 0
    for index in range(3):
        send(page, f"生产第{index}轮")
        ok = False
        for _ in range(120):
            page.wait_for_timeout(150)
            if f"生产第{index}轮" in assistant_text(page):
                ok = True
                break
        failures += 0 if ok else 1
    check("R5", "生产入口 3 轮对话正常", failures == 0, f"{3 - failures}/3")

    send(page, "slow 生产停止")
    for _ in range(40):
        page.wait_for_timeout(150)
        if page.locator(".composer button:has-text('停止')").count() > 0:
            break
    page.wait_for_timeout(1500)
    if page.locator(".composer button:has-text('停止')").count():
        page.locator(".composer button:has-text('停止')").first.click()
    check("R5", "生产入口可停止本轮", wait_idle(page, 15000))
    check("R5", "生产入口无前端异常", not errors, errors[:3])
    check("R5", "离开页面后上游连接关闭",
          (send(page, "slow 生产离页"), page.wait_for_timeout(2000),
           page.goto("about:blank", wait_until="load"), time.sleep(2.5), STREAM["active"] == 0)[-1],
          STREAM)
    page.screenshot(path=str(SHOTS / "chat-prod.png"))
    browser.close()


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--round", type=int, default=0)
    args = parser.parse_args()
    if not VITE_BIN.exists():
        print("缺少 frontend/node_modules，请先在 frontend 执行 pnpm install", flush=True)
        return 1
    SHOTS.mkdir(parents=True, exist_ok=True)
    EVID.mkdir(parents=True, exist_ok=True)
    reset_db()
    start_stub()
    backend = start_backend()
    dev = start_dev()
    try:
        status, body = api("POST", "/api/auth/login", {"username": "admin", "password": ADMIN})
        token = body.get("token") if status == 200 else None
        if not token:
            print("登录失败", body, flush=True)
            return 1
        from playwright.sync_api import sync_playwright

        rounds = {1: round1, 2: round2, 3: round3, 4: round4}
        with sync_playwright() as playwright:
            if args.round:
                if args.round == 5:
                    round5(playwright, token)
                else:
                    rounds[args.round](playwright, token, dev)
            else:
                rounds[1](playwright, token, dev)
                rounds[2](playwright, token, dev)
                rounds[3](playwright, token, dev)
                rounds[4](playwright, token, dev)
                round5(playwright, token)
    finally:
        dev.stop()
        backend.stop()

    passed = sum(1 for item in RESULTS if item["ok"])
    total = len(RESULTS)
    (EVID / "rounds.json").write_text(json.dumps({
        "generatedAt": time.strftime("%Y-%m-%dT%H:%M:%S%z"),
        "passed": passed, "total": total, "results": RESULTS, "metrics": METRICS,
        "stream": STREAM,
    }, ensure_ascii=False, indent=2), encoding="utf-8")
    print(f"\n===== 汇总 {passed}/{total} =====", flush=True)
    for item in RESULTS:
        if not item["ok"]:
            print("FAILED:", item["case"], item["name"], "::", item["detail"], flush=True)
    return 0 if passed == total else 2


if __name__ == "__main__":
    sys.exit(main())
