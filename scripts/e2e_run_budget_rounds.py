#!/usr/bin/env python3
"""单轮运行时间预算（agent.runTimeoutSeconds）五轮验证。

背景：界面提示「本轮运行已超过时间预算 600s，已停止继续调用模型…」命中的是
`agent.runTimeoutSeconds`（单轮墙钟预算，默认 600）——不是 SSE 空闲（45s）、
不是单工具超时（120s）、不是反问超时（300s）。本轮把它改为默认 3600（1 小时），
并新增系统参数 `agent.runTimeoutSeconds` 运行期热覆盖（0 或 60-86400 秒）。

1 小时无法墙钟等满，因此真实链路用 HARNESS_RUN_TIMEOUT_SECONDS=6 缩短同一代码路径，
同时断言系统参数里的生产值仍为 3600。

用法：
  python3 scripts/e2e_run_budget_rounds.py                 # 五轮全跑
  python3 scripts/e2e_run_budget_rounds.py --round 1       # 只跑某轮（1-5）
依赖：真实后端（Debug 产物）、Playwright Chromium；全部使用临时 SQLite。
"""
from __future__ import annotations

import argparse
import json
import os
import shutil
import signal
import sqlite3
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.request
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
DOTNET = os.environ.get("DOTNET_BIN") or shutil.which("dotnet") or str(Path.home() / ".dotnet" / "dotnet")
DLL = ROOT / "src/AgentHarness.Web/bin/Debug/net11.0/AgentHarness.Web.dll"
ADMIN = "Admin123456!"
STUB_PORT = 5199
PORT_A, PORT_B, PORT_B2 = 5181, 5182, 5183
DB_A = Path("/tmp/harness-run-budget-a.db")
DB_B = Path("/tmp/harness-run-budget-b.db")
SHOTS = ROOT / "docs/screenshots"
EVID = ROOT / "docs/evidence/run-budget"
SLOW_SECONDS = 8.0
TEST_BUDGET_SECONDS = 6
PARAM_KEY = "agent.runTimeoutSeconds"

RESULTS: list[dict] = []


def check(case: str, name: str, ok: bool, detail: object = "") -> bool:
    RESULTS.append({"case": case, "name": name, "ok": bool(ok), "detail": str(detail)})
    print(("PASS " if ok else "FAIL ") + case + " " + name + ("" if ok else f" :: {detail}"), flush=True)
    return bool(ok)


# ---------------------------------------------------------------- 模型桩
class StubHandler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *args):  # noqa: D102
        pass

    def send_json(self, payload: dict, status: int = 200) -> None:
        body = json.dumps(payload).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):  # noqa: N802
        if self.path.endswith("/models"):
            self.send_json({"data": [{"id": "budget-stub", "object": "model"}]})
            return
        if self.path.startswith("/slow"):
            time.sleep(SLOW_SECONDS)
            self.send_json({"ok": True, "slept": SLOW_SECONDS})
            return
        self.send_response(404)
        self.end_headers()

    def do_POST(self):  # noqa: N802
        length = int(self.headers.get("Content-Length", "0"))
        raw = self.rfile.read(length) if length else b"{}"
        payload = json.loads(raw or b"{}")
        messages = payload.get("messages") or []
        joined = " ".join(str(item.get("content") or "") for item in messages)
        has_tool_result = any(item.get("role") == "tool" for item in messages)
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Cache-Control", "no-cache")
        self.end_headers()

        def sse(obj: dict) -> None:
            self.wfile.write(("data: " + json.dumps(obj, ensure_ascii=False) + "\n\n").encode())

        def finish_text(text: str) -> None:
            sse({"choices": [{"index": 0, "delta": {"role": "assistant", "content": text}}]})
            sse({"choices": [{"index": 0, "delta": {}, "finish_reason": "stop"}]})
            self.wfile.write(b"data: [DONE]\n\n")
            self.wfile.flush()

        def finish_tool(name: str, arguments: dict) -> None:
            sse({"choices": [{"index": 0, "delta": {"role": "assistant", "content": ""}}]})
            sse({"choices": [{"index": 0, "delta": {"tool_calls": [{
                "index": 0,
                "id": "call_" + uuid.uuid4().hex[:10],
                "type": "function",
                "function": {"name": name, "arguments": json.dumps(arguments, ensure_ascii=False)},
            }]}}]})
            sse({"choices": [{"index": 0, "delta": {}, "finish_reason": "tool_calls"}]})
            self.wfile.write(b"data: [DONE]\n\n")
            self.wfile.flush()

        if has_tool_result:
            finish_text("预算测试完成。")
            return

        if "budget-ask" in joined:
            finish_tool("ask_user", {"questions": [{
                "id": "q1",
                "question": "请选择一个方向",
                "type": "single",
                "options": [{"value": "a", "label": "A 方案"}, {"value": "b", "label": "B 方案"}],
            }]})
        elif "budget-long" in joined:
            finish_tool("run_command", {"command": "sleep 8", "timeoutSeconds": 60})
        elif "budget-approve" in joined:
            finish_tool("write_file", {"path": "budget-approval.txt", "content": "approved by budget test"})
        elif "budget-slow" in joined:
            time.sleep(SLOW_SECONDS)
            finish_tool("now", {})
        else:
            finish_text("普通回答：收到。")


def start_stub() -> ThreadingHTTPServer:
    server = ThreadingHTTPServer(("127.0.0.1", STUB_PORT), StubHandler)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    return server


# ---------------------------------------------------------------- HTTP 客户端
def api(port: int, method: str, path: str, body: dict | None = None, token: str | None = None):
    data = None if body is None else json.dumps(body).encode()
    request = urllib.request.Request(f"http://127.0.0.1:{port}{path}", data=data, method=method)
    request.add_header("Content-Type", "application/json")
    if token:
        request.add_header("Authorization", "Bearer " + token)
    try:
        with urllib.request.urlopen(request, timeout=60) as response:
            raw = response.read()
            try:
                return response.status, (json.loads(raw) if raw else {})
            except json.JSONDecodeError:
                return response.status, {"raw": raw.decode("utf-8", "replace")[:400]}
    except urllib.error.HTTPError as exc:
        raw = exc.read() or b"{}"
        try:
            parsed = json.loads(raw)
        except json.JSONDecodeError:
            parsed = {"raw": raw.decode("utf-8", "replace")}
        return exc.code, parsed


def login(port: int, username: str = "admin", password: str = ADMIN) -> str | None:
    status, body = api(port, "POST", "/api/auth/login", {"username": username, "password": password})
    return body.get("token") if status == 200 else None


class ChatStream:
    """读取 /api/chat 的 SSE；支持中途关闭连接模拟真实断流。"""

    def __init__(self, port: int, token: str, message: str, session_id: str | None = None):
        self.port = port
        self.token = token
        self.message = message
        self.session_id = session_id
        self.status: int | None = None
        self.body_text = ""
        self.error: str | None = None
        self.pings = 0
        self.events: list[tuple[str | None, dict]] = []
        self.lock = threading.Lock()
        self.finished = threading.Event()
        self._resp = None
        self._thread: threading.Thread | None = None

    def start(self) -> "ChatStream":
        self._thread = threading.Thread(target=self._run, daemon=True)
        self._thread.start()
        return self

    def _run(self) -> None:
        body: dict = {"message": self.message, "agent": "default"}
        if self.session_id:
            body["sessionId"] = self.session_id
        request = urllib.request.Request(
            f"http://127.0.0.1:{self.port}/api/chat",
            data=json.dumps(body).encode(),
            method="POST",
        )
        request.add_header("Content-Type", "application/json")
        request.add_header("Accept", "text/event-stream")
        request.add_header("Authorization", "Bearer " + self.token)
        try:
            self._resp = urllib.request.urlopen(request, timeout=180)
            self.status = self._resp.status
        except urllib.error.HTTPError as exc:
            self.status = exc.code
            self.body_text = (exc.read() or b"").decode("utf-8", "replace")
            self.finished.set()
            return
        except Exception as exc:  # noqa: BLE001
            self.error = str(exc)
            self.finished.set()
            return

        name: str | None = None
        try:
            for raw in self._resp:
                line = raw.decode("utf-8", "replace").strip()
                if not line:
                    continue
                if line.startswith(":"):
                    self.pings += 1
                    continue
                if line.startswith("event:"):
                    name = line[6:].strip()
                    continue
                if line.startswith("data:"):
                    payload = line[5:].strip()
                    try:
                        data = json.loads(payload)
                    except json.JSONDecodeError:
                        data = {"raw": payload}
                    with self.lock:
                        self.events.append((name, data))
                    if name in ("done", "error", "cancelled"):
                        self.finished.set()
        except Exception as exc:  # noqa: BLE001  连接被主动关闭/服务端结束
            if self.error is None:
                self.error = str(exc)
        finally:
            self.finished.set()

    def wait_for(self, name: str, timeout: float = 30.0) -> dict | None:
        deadline = time.time() + timeout
        seen = 0
        while time.time() < deadline:
            with self.lock:
                pending = self.events[seen:]
                seen = len(self.events)
            for event_name, data in pending:
                if event_name == name:
                    return data
            time.sleep(0.1)
        return None

    def find_all(self, name: str) -> list[dict]:
        with self.lock:
            return [data for event_name, data in self.events if event_name == name]

    def names(self) -> list[str | None]:
        with self.lock:
            return [event_name for event_name, _ in self.events]

    def session(self) -> str | None:
        started = self.wait_for("run_start", timeout=30)
        return (started or {}).get("sessionId")

    def wait_done(self, timeout: float = 120.0) -> bool:
        return self.finished.wait(timeout)

    def close(self) -> None:
        if self._resp is not None:
            try:
                self._resp.close()
            except Exception:  # noqa: BLE001
                pass


# ---------------------------------------------------------------- 应用进程
class App:
    def __init__(self, port: int, db: Path, extra_env: dict | None = None):
        self.port = port
        self.db = db
        self.extra_env = extra_env or {}
        self.proc: subprocess.Popen | None = None
        self.log_path = Path(f"/tmp/harness-run-budget-{port}.log")
        self._log = None

    def base_env(self) -> dict:
        env = os.environ.copy()
        for key in ("HARNESS_RUN_TIMEOUT_SECONDS", "HARNESS_CFG__Agent__RunTimeoutSeconds"):
            env.pop(key, None)
        env.update({
            "HARNESS_DB_CONNECTION": f"Data Source={self.db}",
            "HARNESS_DB_AUTO_MIGRATE": "true",
            "HARNESS_MODEL_PROVIDER": "openai",
            "HARNESS_BASE_URL": f"http://127.0.0.1:{STUB_PORT}/v1",
            "HARNESS_MODEL": "budget-stub",
            "HARNESS_API_KEY": "budget-test-key",
            "PATH": f"{Path(DOTNET).parent}{os.pathsep}{env.get('PATH', '')}",
            "HARNESS_ADMIN_PASSWORD": ADMIN,
            "HARNESS_CFG__Seed__AdminMustChangePassword": "false",
            "HARNESS_CFG__Web__Port": str(self.port),
            "HARNESS_CFG__Web__Host": "127.0.0.1",
            "HARNESS_CFG__Web__ConfigWatchSeconds": "2",
        })
        env.update(self.extra_env)
        return env

    def start(self) -> "App":
        self._log = open(self.log_path, "w")
        self.proc = subprocess.Popen(
            [DOTNET, str(DLL)],
            cwd=str(ROOT),
            env=self.base_env(),
            stdout=self._log,
            stderr=subprocess.STDOUT,
            start_new_session=True,
        )
        for _ in range(90):
            if self.proc.poll() is not None:
                break
            try:
                with urllib.request.urlopen(f"http://127.0.0.1:{self.port}/api/health", timeout=2) as response:
                    if response.status == 200:
                        return self
            except Exception:  # noqa: BLE001
                pass
            time.sleep(1)
        tail = self.log_path.read_text(encoding="utf-8", errors="replace")[-3000:] if self.log_path.exists() else ""
        raise RuntimeError(f"实例 {self.port} 启动失败\n{tail}")

    def stop(self) -> None:
        if self.proc is None:
            return
        if self.proc.poll() is None:
            try:
                os.killpg(os.getpgid(self.proc.pid), signal.SIGTERM)
            except ProcessLookupError:
                pass
            try:
                self.proc.wait(timeout=20)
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


def reset_db(path: Path) -> None:
    for suffix in ("", "-wal", "-shm"):
        candidate = Path(str(path) + suffix)
        if candidate.exists():
            candidate.unlink()


# ---------------------------------------------------------------- Playwright
def playwright_page(playwright, token: str, theme: str = "dark", viewport: dict | None = None):
    browser = playwright.chromium.launch(headless=True)
    context = browser.new_context(viewport=viewport or {"width": 1280, "height": 900})
    context.add_init_script(
        "localStorage.setItem('harness.token', %s); localStorage.setItem('ah.theme', %s);"
        % (json.dumps(token), json.dumps(theme))
    )
    return browser, context.new_page()


def shot(page, name: str) -> None:
    SHOTS.mkdir(parents=True, exist_ok=True)
    try:
        page.screenshot(path=str(SHOTS / name))
    except Exception as exc:  # noqa: BLE001
        print("shot failed", name, exc, flush=True)


# ---------------------------------------------------------------- R1
def round1(app_a: App) -> None:
    print("\n===== R1 截图复现 + 命中计时器 + 修复验证 =====", flush=True)
    token = login(app_a.port)
    check("R1", "admin 登录成功", token is not None)
    assert token

    status, config = api(app_a.port, "GET", "/api/config", token=token)
    agent = (config or {}).get("agent") or {}
    check("R1", "运行预算来自测试覆盖（6s）", agent.get("runTimeoutSeconds") == TEST_BUDGET_SECONDS,
          agent.get("runTimeoutSeconds"))
    check("R1", "运行预算来源标记为 env", agent.get("runTimeoutSource") == "env", agent.get("runTimeoutSource"))

    status, param = api(app_a.port, "GET", f"/api/admin/sys-params/{PARAM_KEY}", token=token)
    payload = (param or {}).get("param") or {}
    check("R1", "系统参数生产值为 3600", payload.get("value") == "3600", payload.get("value"))
    check("R1", "系统参数可编辑且为 number", payload.get("isEditable") is True and payload.get("valueType") == "number",
          f"{payload.get('isEditable')}/{payload.get('valueType')}")

    started = time.time()
    stream = ChatStream(app_a.port, token, "budget-slow 预算命中").start()
    stream.wait_done(timeout=90)
    elapsed = time.time() - started
    warnings = [item.get("message", "") for item in stream.find_all("warning")]
    check("R1", "SSE 出现时间预算提示", any("本轮运行已超过时间预算" in text for text in warnings), warnings[:2])
    check("R1", "提示文案包含可继续说明", any("可发送新消息继续" in text for text in warnings), warnings[:1])
    check("R1", "提示中的预算为本次生效值 6s", any("时间预算 6s" in text for text in warnings), warnings[:1])
    completed = stream.find_all("run_complete")
    check("R1", "run_complete.timedOut=true", bool(completed) and completed[-1].get("timedOut") is True,
          completed[-1] if completed else None)
    check("R1", "本轮未被取消或报错", not stream.find_all("cancelled") and not stream.find_all("error"),
          stream.names()[-6:])
    check("R1", "模型首次调用确实超过预算（≥8s）", elapsed >= SLOW_SECONDS, round(elapsed, 2))
    session_id = stream.session() or ""

    from playwright.sync_api import sync_playwright

    with sync_playwright() as playwright:
        browser, page = playwright_page(playwright, token)
        page.goto(f"http://127.0.0.1:{app_a.port}/#/chat", wait_until="networkidle")
        page.wait_for_timeout(800)
        page.fill(".composer textarea", "budget-slow UI 预算命中")
        page.keyboard.press("Enter")
        appeared = False
        for _ in range(120):
            if page.get_by_text("已超过时间预算").count() > 0:
                appeared = True
                break
            page.wait_for_timeout(500)
        check("R1", "界面展示时间预算提示", appeared)
        page.wait_for_timeout(1500)
        send_ready = page.locator('.composer button:has-text("发送")').count() > 0
        check("R1", "提示后输入框恢复可发送（可继续对话）", send_ready)
        shot(page, "run-budget-r1-warning.png")
        browser.close()

    # 同一会话继续发送：预算按“每次运行”重新计时。
    follow = ChatStream(app_a.port, token, "继续，普通回答", session_id=session_id or None).start()
    follow.wait_done(timeout=60)
    check("R1", "超时后同一会话可继续新的一轮",
          bool(follow.find_all("done")) and not follow.find_all("error"), follow.names()[-5:])


# ---------------------------------------------------------------- R2
def set_param(port: int, token: str, value: str):
    return api(port, "PUT", f"/api/admin/sys-params/{PARAM_KEY}", {
        "key": PARAM_KEY,
        "group": "agent",
        "name": "单轮运行时间预算（秒）",
        "valueType": "number",
        "paramValue": value,
        "description": "单轮运行的墙钟时间预算，默认 3600（1 小时）；可填 0（不限制）或 60-86400 秒。",
        "isPublic": False,
        "isEditable": True,
    }, token=token)


def round2(app_b: App) -> None:
    print("\n===== R2 配置边界 =====\n", flush=True)
    token = login(app_b.port)
    assert token
    status, config = api(app_b.port, "GET", "/api/config", token=token)
    agent = (config or {}).get("agent") or {}
    check("R2", "无测试覆盖时默认 3600（1 小时）", agent.get("runTimeoutSeconds") == 3600, agent.get("runTimeoutSeconds"))
    check("R2", "默认来源为系统参数", agent.get("runTimeoutSource") == "system-parameter", agent.get("runTimeoutSource"))

    for value, expected in [("3599", 200), ("3600", 200), ("3601", 200), ("0", 200)]:
        code, body = set_param(app_b.port, token, value)
        ok = code == expected
        resolved = None
        if ok:
            _, cfg = api(app_b.port, "GET", "/api/config", token=token)
            resolved = ((cfg or {}).get("agent") or {}).get("runTimeoutSeconds")
        check("R2", f"保存 {value} 返回 {expected} 且生效", ok and resolved == int(value), f"{code}/{resolved}")

    for value in ("59", "-1", "86401", "abc", ""):
        code, body = set_param(app_b.port, token, value)
        message = str(body.get("error", ""))
        # 非数字在类型校验阶段就被拦下，其余非法值必须命中范围说明。
        expected_hint = "数字" if value == "abc" else "60-86400"
        check("R2", f"非法值 {value!r} 被拒绝（400 + 范围说明）",
              code == 400 and expected_hint in message, f"{code}/{message}")

    _, cfg = api(app_b.port, "GET", "/api/config", token=token)
    check("R2", "非法保存后仍保留上一条合法值 0",
          ((cfg or {}).get("agent") or {}).get("runTimeoutSeconds") == 0,
          ((cfg or {}).get("agent") or {}).get("runTimeoutSeconds"))

    code, _ = set_param(app_b.port, token, "3600")
    check("R2", "恢复生产值 3600", code == 200 and (
        ((api(app_b.port, "GET", "/api/config", token=token)[1] or {}).get("agent") or {}).get("runTimeoutSeconds") == 3600))

    code, body = api(app_b.port, "DELETE", f"/api/admin/sys-params/{PARAM_KEY}", token=token)
    check("R2", "内置参数禁止删除（避免误删导致配置丢失）", code == 400, f"{code}/{body.get('error')}")

    # 旧库兼容：参数行缺失时回退到 appsettings/档案解析值，而不是崩溃或“不限制”。
    with sqlite3.connect(DB_B, timeout=30) as conn:
        conn.execute("PRAGMA busy_timeout=30000")
        conn.execute("DELETE FROM ah_sys_params WHERE Key = ?", (PARAM_KEY,))
        conn.commit()
    # 触发缓存失效（任意参数的写入都会 Invalidate），再读生效配置。
    api(app_b.port, "PUT", "/api/admin/sys-params/notifications.pageSize.default", {
        "key": "notifications.pageSize.default",
        "group": "notifications",
        "name": "通知默认每页条数",
        "valueType": "number",
        "paramValue": "20",
        "description": "站内通知列表未显式传 pageSize 时的默认值，修改后立即生效（无需重启）",
        "isPublic": True,
        "isEditable": True,
    }, token=token)
    _, cfg = api(app_b.port, "GET", "/api/config", token=token)
    agent = (cfg or {}).get("agent") or {}
    check("R2", "参数缺失时回退到配置值", agent.get("runTimeoutSeconds") == 3600 and agent.get("runTimeoutSource") == "config",
          f"{agent.get('runTimeoutSeconds')}/{agent.get('runTimeoutSource')}")

    code, body = api(app_b.port, "POST", "/api/admin/sys-params", {
        "key": PARAM_KEY,
        "group": "agent",
        "name": "单轮运行时间预算（秒）",
        "valueType": "number",
        "paramValue": "3600",
        "description": "单轮运行的墙钟时间预算，默认 3600（1 小时）；可填 0（不限制）或 60-86400 秒。只影响模型调用之间的总时长，不影响 SSE 心跳与反问/审批等待。",
        "isPublic": False,
        "isEditable": True,
    }, token=token)
    check("R2", "重建参数并回到 3600", code == 200, f"{code}/{body.get('error')}")


# ---------------------------------------------------------------- R3
def ask_answer(port: int, token: str, session_id: str, elicitation_id: str, answer: str) -> int:
    code, _ = api(port, "POST", f"/api/sessions/{session_id}/elicitations/{elicitation_id}", {
        "answers": [{"questionId": "q1", "answer": answer, "selected": ["a"]}],
    }, token=token)
    return code


def round3(app_a: App) -> None:
    print("\n===== R3 反问 / 审批 / 长工具 / 慢模型 / 断流 =====\n", flush=True)
    token = login(app_a.port)
    assert token

    # 3.1 反问等待 9s（>6s 预算）：等待用户不计入预算，不应触发提示或被断流。
    ask = ChatStream(app_a.port, token, "budget-ask 先问我").start()
    required = ask.wait_for("user_input_required", timeout=40)
    check("R3", "反问卡片事件到达", required is not None)
    session_id = ask.session() or ""
    ask.wait_for("delta", timeout=5)
    time.sleep(9)
    check("R3", "等待 9s 未触发预算提示", not any("时间预算" in (item.get("message") or "") for item in ask.find_all("warning")),
          ask.find_all("warning")[:1])
    check("R3", "等待期间心跳继续（SSE 未断）", ask.pings >= 1, f"pings={ask.pings}")
    if required:
        code = ask_answer(app_a.port, token, session_id, required.get("id", ""), "A 方案")
        check("R3", "回答被接受", code == 200, code)
    ask.wait_done(timeout=60)
    check("R3", "回答后正常完成且未被预算打断",
          bool(ask.find_all("done")) and not any("时间预算" in (item.get("message") or "") for item in ask.find_all("warning")),
          ask.find_all("warning")[:1])

    # 3.2 审批等待 9s 后允许写文件：审批等待不计预算，工具执行后本轮正常结束（无预算提示）。
    approve = ChatStream(app_a.port, token, "budget-approve 写个文件").start()
    approval = approve.wait_for("approval_required", timeout=40)
    check("R3", "审批请求到达", approval is not None)
    time.sleep(9)
    check("R3", "审批等待 9s 未触发预算提示", not any("时间预算" in (item.get("message") or "") for item in approve.find_all("warning")),
          approve.find_all("warning")[:1])
    if approval:
        code, _ = api(app_a.port, "POST", f"/api/approvals/{approval.get('callId')}", {"approved": True}, token=token)
        check("R3", "允许审批被接受", code == 200, code)
    approve.wait_done(timeout=90)
    check("R3", "审批通过后本轮完成且无预算提示",
          bool(approve.find_all("done")) and not any("时间预算" in (item.get("message") or "") for item in approve.find_all("warning")),
          approve.find_all("warning")[:1])

    # 3.3 长工具（run_command sleep 8s）：审批等待不计，工具本身耗时计入预算 → 工具完成后协作式收尾。
    longtool = ChatStream(app_a.port, token, "budget-long 跑个慢命令").start()
    approval2 = longtool.wait_for("approval_required", timeout=40)
    if approval2:
        api(app_a.port, "POST", f"/api/approvals/{approval2.get('callId')}", {"approved": True}, token=token)
    longtool.wait_done(timeout=120)
    tool_ends = longtool.find_all("tool_end")
    warnings = [item.get("message", "") for item in longtool.find_all("warning")]
    check("R3", "长工具未被预算中断（有 tool_end 且无取消）",
          bool(tool_ends) and not tool_ends[-1].get("denied", False) and not longtool.find_all("cancelled"),
          tool_ends[-1] if tool_ends else None)
    check("R3", "工具耗时超过预算后协作式收尾", any("时间预算" in text for text in warnings), warnings[:2])
    completed = longtool.find_all("run_complete")
    check("R3", "长工具场景 run_complete.timedOut=true", bool(completed) and completed[-1].get("timedOut") is True,
          completed[-1] if completed else None)

    # 3.4 真实断流：关闭 SSE 后服务端应按 disconnect 取消，会话可再次使用。
    cut = ChatStream(app_a.port, token, "budget-ask 断流用例").start()
    required3 = cut.wait_for("user_input_required", timeout=40)
    cut_session = cut.session() or ""
    time.sleep(1)
    cut.close()
    time.sleep(4)
    code, body = api(app_a.port, "POST", f"/api/sessions/{cut_session}/cancel", token=token)
    check("R3", "断流后运行已结束（取消接口返回 409）", code == 409, f"{code}/{body.get('error')}")
    after = ChatStream(app_a.port, token, "断流后继续", session_id=cut_session or None).start()
    after.wait_done(timeout=60)
    check("R3", "断流后同一会话可继续对话", bool(after.find_all("done")), after.names()[-5:])
    check("R3", "断流用例确实收到过反问事件", required3 is not None)


# ---------------------------------------------------------------- R4
def round4(app_a: App, app_b: App) -> None:
    print("\n===== R4 重启 / 热生效 / 多实例 / 并发 / 权限 =====\n", flush=True)
    token_b = login(app_b.port)
    token_a = login(app_a.port)
    assert token_b and token_a

    app_b2 = App(PORT_B2, DB_B).start()
    try:
        time.sleep(3)
        token_b2 = login(app_b2.port)
        check("R4", "第二实例启动并登录", token_b2 is not None)
        _, cfg = api(app_b2.port, "GET", "/api/config", token=token_b2)
        agent = (cfg or {}).get("agent") or {}
        check("R4", "第二实例初始读取到 3600", agent.get("runTimeoutSeconds") == 3600, agent.get("runTimeoutSeconds"))

        code, _ = set_param(app_b.port, token_b, "120")
        check("R4", "实例 B 修改为 120", code == 200, code)
        hot = None
        for _ in range(20):
            _, cfg2 = api(app_b2.port, "GET", "/api/config", token=token_b2)
            if ((cfg2 or {}).get("agent") or {}).get("runTimeoutSeconds") == 120:
                hot = cfg2
                break
            time.sleep(1)
        check("R4", "实例 B2 无需重启热生效（跨实例 <10s）", hot is not None,
              ((hot or {}).get("agent") or {}).get("runTimeoutSeconds"))

        # 测试覆盖只在进程内生效：A=env 6，B=系统参数 120。
        _, cfg_a = api(app_a.port, "GET", "/api/config", token=token_a)
        a_agent = (cfg_a or {}).get("agent") or {}
        check("R4", "多实例预算来源互不串扰（A=env/6，B=system-parameter/120）",
              a_agent.get("runTimeoutSeconds") == TEST_BUDGET_SECONDS and a_agent.get("runTimeoutSource") == "env"
              and ((hot or {}).get("agent") or {}).get("runTimeoutSource") == "system-parameter",
              f"{a_agent.get('runTimeoutSeconds')}/{a_agent.get('runTimeoutSource')}")

        # 同会话并发（跨实例）：先建会话再发起长跑，持租约的实例在跑，另一实例必须 409。
        _, created = api(app_b.port, "POST", "/api/sessions", None, token=token_b)
        session_id = (created or {}).get("sessionId") or ""
        owner = ChatStream(app_b.port, token_b, "budget-ask 并发用例", session_id=session_id or None).start()
        required = owner.wait_for("user_input_required", timeout=40)
        code, body = api(app_b2.port, "POST", "/api/chat", {"message": "并发", "agent": "default", "sessionId": session_id}, token=token_b2)
        check("R4", "同一会话跨实例并发返回 409", code == 409, f"{code}/{body.get('error') or body.get('raw')}")
        if required:
            ask_answer(app_b.port, token_b, session_id, required.get("id", ""), "B 方案")
        owner.wait_done(timeout=60)
        check("R4", "并发用例收尾正常", bool(owner.find_all("done")), owner.names()[-5:])

        # 权限：未登录 401；低权限用户 403。
        code_anon, _ = api(app_b.port, "GET", "/api/admin/sys-params")
        check("R4", "未登录读取系统参数返回 401", code_anon == 401, code_anon)
        code_anon2, _ = api(app_b.port, "PUT", f"/api/admin/sys-params/{PARAM_KEY}", {"paramValue": "3600"})
        check("R4", "未登录修改系统参数返回 401", code_anon2 == 401, code_anon2)
        status, roles = api(app_b.port, "GET", "/api/admin/roles?page=1&pageSize=50", token=token_b)
        role_items = (roles or {}).get("roles") or []
        target = next((item for item in role_items if (item.get("name") or "").lower() == "viewer"), None)
        if target:
            username = "budget_viewer"
            api(app_b.port, "POST", "/api/admin/users", {
                "username": username,
                "displayName": "预算只读用户",
                "password": "Viewer123456!",
                "roleIds": [target.get("id")],
                "mustChangePassword": False,
            }, token=token_b)
            viewer = login(app_b.port, username, "Viewer123456!")
            if viewer:
                code_viewer, body_viewer = set_param(app_b.port, viewer, "3600")
                check("R4", "低权限用户修改系统参数返回 403", code_viewer == 403, f"{code_viewer}/{body_viewer.get('error')}")
            else:
                check("R4", "低权限用户登录（用于 403 校验）", False, "登录失败")
        else:
            check("R4", "低权限角色存在（用于 403 校验）", False, [item.get("name") for item in role_items][:6])

        # 重启后持久化
        app_b.stop()
        time.sleep(1)
        app_b.start()
        token_b = login(app_b.port)
        _, cfg = api(app_b.port, "GET", "/api/config", token=token_b)
        agent = (cfg or {}).get("agent") or {}
        check("R4", "重启后仍为 120（持久化）", agent.get("runTimeoutSeconds") == 120, agent.get("runTimeoutSeconds"))
        set_param(app_b.port, token_b, "3600")
    finally:
        app_b2.stop()


# ---------------------------------------------------------------- R5
def round5(app_b: App) -> None:
    print("\n===== R5 UI 配置项 / 亮暗 / 响应式 / 回归 =====\n", flush=True)
    token = login(app_b.port)
    assert token
    from playwright.sync_api import sync_playwright

    with sync_playwright() as playwright:
        browser, page = playwright_page(playwright, token, theme="dark")
        base = f"http://127.0.0.1:{app_b.port}"
        page.goto(base + "/#/config/params", wait_until="networkidle")
        page.wait_for_timeout(1200)
        search = page.get_by_placeholder("搜索键 / 名称 / 说明")
        if search.count():
            search.fill("runTimeout")
            page.wait_for_timeout(900)
        row = page.locator("tr", has_text=PARAM_KEY).first
        check("R5", "系统参数页可见运行预算配置", row.count() > 0)
        row_text = row.inner_text() if row.count() else ""
        check("R5", "页面展示当前值 3600", "3600" in row_text, row_text.replace("\n", " ")[:80])
        shot(page, "run-budget-r5-param-dark.png")

        # 改为 1800 再改回 3600，验证“管理端可见可改 + 热生效”。
        if row.count():
            row.get_by_role("button", name="编辑").click()
            page.wait_for_timeout(600)
            dialog = page.locator(".el-dialog:visible").first
            value_input = dialog.locator(".el-form-item", has_text="参数值").locator("input").first
            value_input.fill("1800")
            dialog.get_by_role("button", name="保存").click()
            page.wait_for_timeout(1500)
            _, cfg = api(app_b.port, "GET", "/api/config", token=token)
            check("R5", "UI 保存 1800 后接口热生效",
                  ((cfg or {}).get("agent") or {}).get("runTimeoutSeconds") == 1800,
                  ((cfg or {}).get("agent") or {}).get("runTimeoutSeconds"))
            page.goto(base + "/#/config/params", wait_until="networkidle")
            page.wait_for_timeout(900)
            if page.get_by_placeholder("搜索键 / 名称 / 说明").count():
                page.get_by_placeholder("搜索键 / 名称 / 说明").fill("runTimeout")
                page.wait_for_timeout(900)
            row = page.locator("tr", has_text=PARAM_KEY).first
            row.get_by_role("button", name="编辑").click()
            page.wait_for_timeout(600)
            dialog = page.locator(".el-dialog:visible").first
            value_input = dialog.locator(".el-form-item", has_text="参数值").locator("input").first
            value_input.fill("3600")
            dialog.get_by_role("button", name="保存").click()
            page.wait_for_timeout(1500)
            _, cfg = api(app_b.port, "GET", "/api/config", token=token)
            check("R5", "UI 改回 3600 生效",
                  ((cfg or {}).get("agent") or {}).get("runTimeoutSeconds") == 3600,
                  ((cfg or {}).get("agent") or {}).get("runTimeoutSeconds"))

        check("R5", "参数页分页组件存在", page.locator(".el-pagination").count() > 0)

        # 亮色主题（通过界面切换，验证 ThemeToggle 本身可用）
        page.locator('button[aria-label^="主题"]').first.click()
        page.wait_for_timeout(300)
        page.get_by_text("亮色", exact=True).click()
        page.wait_for_timeout(700)
        check("R5", "亮色主题生效", page.evaluate("document.documentElement.classList.contains('dark')") is False)
        shot(page, "run-budget-r5-param-light.png")

        # 响应式 320/390/1024/1440
        for width in (320, 390, 1024, 1440):
            page.set_viewport_size({"width": width, "height": 900})
            page.wait_for_timeout(500)
            overflow = page.evaluate("document.documentElement.scrollWidth - window.innerWidth")
            check("R5", f"{width}px 无横向溢出", overflow <= 2, overflow)
            shot(page, f"run-budget-r5-param-{width}.png")

        # 旧功能回归：会话列表、工具页、技能页、MCP 页、通知接口、对话发送
        page.set_viewport_size({"width": 1280, "height": 900})
        page.goto(base + "/#/chat", wait_until="networkidle")
        page.wait_for_timeout(1200)
        check("R5", "对话页加载并显示历史会话", page.locator(".chat-panel").count() > 0)
        page.fill(".composer textarea", "普通回归消息")
        page.keyboard.press("Enter")
        replied = False
        for _ in range(60):
            if page.get_by_text("普通回答：收到。").count() > 0:
                replied = True
                break
            page.wait_for_timeout(500)
        check("R5", "普通对话正常回复", replied)

        for route, marker in (("/#/config/tools", "工具"), ("/#/config/skills", "技能"), ("/#/config/mcp", "MCP")):
            page.goto(base + route, wait_until="networkidle")
            page.wait_for_timeout(900)
            body = page.locator("body").inner_text()
            check("R5", f"{route} 页面可打开", marker in body and len(body) > 100)

        code, notices = api(app_b.port, "GET", "/api/notifications?page=1&pageSize=10", token=token)
        check("R5", "通知接口可用", code in (200, 404), code)
        browser.close()


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--round", default="all", choices=["all", "1", "2", "3", "4", "5"])
    args = parser.parse_args()

    if not Path(DLL).exists():
        print(f"缺少构建产物：{DLL}，请先 dotnet build src/AgentHarness.Web", flush=True)
        return 2

    EVID.mkdir(parents=True, exist_ok=True)
    SHOTS.mkdir(parents=True, exist_ok=True)
    reset_db(DB_A)
    reset_db(DB_B)
    start_stub()

    app_a = App(PORT_A, DB_A, {
        "HARNESS_RUN_TIMEOUT_SECONDS": str(TEST_BUDGET_SECONDS),
        # 长工具用例需要命令工具；只开在测试实例上，生产默认仍关闭。
        "HARNESS_ENABLE_SHELL": "1",
    })
    app_b = App(PORT_B, DB_B)
    started = time.time()
    try:
        app_a.start()
        app_b.start()
        rounds = ["1", "2", "3", "4", "5"] if args.round == "all" else [args.round]
        for round_no in rounds:
            if round_no == "1":
                round1(app_a)
            elif round_no == "2":
                round2(app_b)
            elif round_no == "3":
                round3(app_a)
            elif round_no == "4":
                round4(app_a, app_b)
            elif round_no == "5":
                round5(app_b)
            if any(item["ok"] is False for item in RESULTS):
                print("\n检测到失败项，按约定需修复后整体重跑五轮。", flush=True)
    finally:
        app_a.stop()
        app_b.stop()

    failures = [item for item in RESULTS if not item["ok"]]
    summary = {
        "generatedAt": time.strftime("%Y-%m-%dT%H:%M:%S"),
        "durationSeconds": round(time.time() - started, 1),
        "total": len(RESULTS),
        "passed": len(RESULTS) - len(failures),
        "failed": len(failures),
        "results": RESULTS,
    }
    (EVID / "rounds.json").write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding="utf-8")
    print(f"\nSUMMARY: {summary['passed']}/{summary['total']} 通过，失败 {len(failures)} 项", flush=True)
    for item in failures:
        print(" - " + item["case"] + " " + item["name"] + " :: " + item["detail"], flush=True)
    return 0 if not failures else 1


if __name__ == "__main__":
    raise SystemExit(main())
