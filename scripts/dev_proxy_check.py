#!/usr/bin/env python3
"""开发态 /api 代理回归：Vite(5173) → 后端(5170)，覆盖“后端未启动”这条真实故障路径。

复现的问题（Windows 终端）：
    [vite] http proxy error: /api/auth/me
    AggregateError [ECONNREFUSED]: at internalConnectMultiple ... at afterConnectMultiple
    [ELIFECYCLE] Command failed with exit code -1073740791

根因：代理目标写成 http://localhost:5170，Windows 会同时尝试 ::1 与 127.0.0.1，
后端未启动时两个连接都失败并抛 AggregateError；开发服务器随之中断，前端只剩空页面。

本脚本验证修复后的契约：
A. 后端在线：/api/health、/api/auth/login、/api/auth/me 经 5173 代理全部正常
B. 后端离线：代理返回 502 JSON（code=BACKEND_UNREACHABLE，含目标地址），连续请求不再中断、
   Vite 进程存活，终端只打印一条可执行提示，日志里不再出现 AggregateError
C. 后端重启：不重启 Vite 即可自动恢复
D. 浏览器：在线可登录进入工作台；离线时登录失败提示“后端未启动或不可达”，页面无 JS 异常
E. HARNESS_API_TARGET 覆盖：代理跟随自定义后端端口

用法：python3 scripts/dev_proxy_check.py
依赖：frontend/node_modules（pnpm install）、Debug 后端 DLL、Playwright Chromium。
"""
from __future__ import annotations

import json
import os
import shutil
import signal
import subprocess
import sys
import time
import urllib.error
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
DOTNET = os.environ.get("DOTNET_BIN") or shutil.which("dotnet") or str(Path.home() / ".dotnet" / "dotnet")
DLL = ROOT / "src/AgentHarness.Web/bin/Debug/net11.0/AgentHarness.Web.dll"
VITE_BIN = ROOT / "frontend/node_modules/vite/bin/vite.js"
ADMIN = "Admin123456!"
API_PORT = 5170
API_PORT_ALT = 5179
DEV_PORT = 5173
DEV_PORT_ALT = 5180
DB = Path("/tmp/harness-dev-proxy.db")
SHOTS = ROOT / "docs/screenshots"
EVID = ROOT / "docs/evidence/dev-proxy"
RESULTS: list[dict] = []


def check(case: str, name: str, ok: bool, detail: object = "") -> bool:
    RESULTS.append({"case": case, "name": name, "ok": bool(ok), "detail": str(detail)})
    print(("PASS " if ok else "FAIL ") + case + " " + name + ("" if ok else f" :: {detail}"), flush=True)
    return bool(ok)


def reset_db(path: Path = DB) -> None:
    for suffix in ("", "-wal", "-shm"):
        candidate = Path(str(path) + suffix)
        if candidate.exists():
            candidate.unlink()


class Process:
    """通用子进程包装：后端与 Vite 都按进程组启停，避免残留监听端口。"""

    def __init__(self, args: list[str], cwd: Path, env: dict[str, str], log_path: Path) -> None:
        self.args = args
        self.cwd = cwd
        self.env = env
        self.log_path = log_path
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


def backend_env(port: int, db: Path) -> dict[str, str]:
    env = os.environ.copy()
    env.update({
        "HARNESS_DB_CONNECTION": f"Data Source={db}",
        "HARNESS_DB_AUTO_MIGRATE": "true",
        "HARNESS_MODEL_PROVIDER": "mock",
        "HARNESS_ADMIN_PASSWORD": ADMIN,
        "PATH": f"{Path(DOTNET).parent}{os.pathsep}{env.get('PATH', '')}",
        "HARNESS_CFG__Seed__AdminMustChangePassword": "false",
        "HARNESS_CFG__Web__Port": str(port),
        "HARNESS_CFG__Web__Host": "0.0.0.0",
    })
    return env


def start_backend(port: int, db: Path) -> Process:
    process = Process([DOTNET, str(DLL)], ROOT, backend_env(port, db), Path(f"/tmp/dev-proxy-api-{port}.log"))
    process.start()
    for _ in range(90):
        if not process.alive():
            break
        try:
            with urllib.request.urlopen(f"http://127.0.0.1:{port}/api/health", timeout=2) as response:
                if response.status == 200:
                    return process
        except Exception:  # noqa: BLE001
            pass
        time.sleep(1)
    raise RuntimeError(f"后端 {port} 启动失败：\n{process.log_text()[-2000:]}")


def start_dev(port: int, target: str | None) -> Process:
    env = os.environ.copy()
    if target:
        env["HARNESS_API_TARGET"] = target
    args = ["node", str(VITE_BIN), "--port", str(port), "--strictPort"]
    process = Process(args, ROOT / "frontend", env, Path(f"/tmp/dev-proxy-vite-{port}.log"))
    process.start()
    for _ in range(60):
        if not process.alive():
            break
        try:
            with urllib.request.urlopen(f"http://localhost:{port}/", timeout=2) as response:
                if response.status == 200:
                    return process
        except Exception:  # noqa: BLE001
            pass
        time.sleep(1)
    raise RuntimeError(f"Vite {port} 启动失败：\n{process.log_text()[-2000:]}")


def http(port: int, method: str, path: str, body: dict | None = None, token: str | None = None):
    data = None if body is None else json.dumps(body).encode()
    request = urllib.request.Request(f"http://localhost:{port}{path}", data=data, method=method)
    request.add_header("Content-Type", "application/json")
    if token:
        request.add_header("Authorization", "Bearer " + token)
    try:
        with urllib.request.urlopen(request, timeout=30) as response:
            raw = response.read()
            try:
                return response.status, (json.loads(raw) if raw else {})
            except json.JSONDecodeError:
                return response.status, {"raw": raw.decode("utf-8", "replace")[:300]}
    except urllib.error.HTTPError as exc:
        raw = exc.read() or b"{}"
        try:
            parsed = json.loads(raw)
        except json.JSONDecodeError:
            parsed = {"raw": raw.decode("utf-8", "replace")[:300]}
        return exc.code, parsed
    except Exception as exc:  # noqa: BLE001
        return 0, {"transport": repr(exc)}


def wait_http_down(port: int) -> None:
    for _ in range(30):
        try:
            with urllib.request.urlopen(f"http://127.0.0.1:{port}/api/health", timeout=1):
                time.sleep(0.5)
        except Exception:  # noqa: BLE001
            return


def main() -> int:
    if not VITE_BIN.exists():
        print("缺少 frontend/node_modules，请先在 frontend 执行 pnpm install", flush=True)
        return 1
    SHOTS.mkdir(parents=True, exist_ok=True)
    EVID.mkdir(parents=True, exist_ok=True)
    for path in (Path("/tmp/dev-proxy-api-5170.log"), Path("/tmp/dev-proxy-vite-5173.log"),
                 Path("/tmp/dev-proxy-api-5179.log"), Path("/tmp/dev-proxy-vite-5180.log")):
        if path.exists():
            path.unlink()

    print("===== A. 后端在线：代理链路 =====", flush=True)
    api = start_backend(API_PORT, DB)
    dev = start_dev(DEV_PORT, None)
    try:
        status, body = http(DEV_PORT, "GET", "/api/health")
        check("A", "经 5173 代理访问 /api/health", status == 200, (status, body))
        status, body = http(DEV_PORT, "POST", "/api/auth/login", {"username": "admin", "password": ADMIN})
        token = body.get("token") if status == 200 else None
        check("A", "经代理登录成功", status == 200 and bool(token), (status, body))
        if token:
            status, me = http(DEV_PORT, "GET", "/api/auth/me", token=token)
            check("A", "经代理读取当前用户", status == 200 and me.get("user", {}).get("username") == "admin",
                  (status, me))

        print("\n===== D1. 浏览器：在线可登录进入工作台 =====", flush=True)
        from playwright.sync_api import sync_playwright

        with sync_playwright() as playwright:
            browser = playwright.chromium.launch(headless=True)
            context = browser.new_context(viewport={"width": 1280, "height": 800})
            page = context.new_page()
            console_errors: list[str] = []
            page_errors: list[str] = []
            page.on("console", lambda msg: console_errors.append(msg.text) if msg.type == "error" else None)
            page.on("pageerror", lambda exc: page_errors.append(str(exc)))
            page.goto(f"http://localhost:{DEV_PORT}/", wait_until="networkidle")
            page.fill("input[placeholder='用户名']", "admin")
            page.fill("input[placeholder='密码']", ADMIN)
            page.keyboard.press("Enter")
            page.wait_for_timeout(2500)
            check("D1", "登录后进入工作台", page.locator(".page-slot[data-tab-key='/home']").count() > 0
                  or "工作台" in page.inner_text("body"))
            check("D1", "控制台无 error", not console_errors, console_errors[:3])
            check("D1", "无未捕获 JS 异常", not page_errors, page_errors[:3])
            page.screenshot(path=str(SHOTS / "dev-proxy-online.png"))

            print("\n===== B. 后端离线：502 兜底且开发服务器存活 =====", flush=True)
            api.stop()
            wait_http_down(API_PORT)
            bodies = []
            for index in (1, 2, 3):
                status, body = http(DEV_PORT, "GET", "/api/auth/me")
                bodies.append((status, body))
            check("B", "离线时返回 502 而不是断开连接", all(status == 502 for status, _ in bodies), bodies)
            check("B", "502 带 BACKEND_UNREACHABLE 与目标地址",
                  all(body.get("code") == "BACKEND_UNREACHABLE" and "127.0.0.1:5170" in (body.get("error") or "")
                      for _, body in bodies), bodies[0])
            check("B", "连续 3 次请求后 Vite 仍存活", dev.alive(), dev.proc.poll() if dev.proc else None)
            log = dev.log_text()
            check("B", "终端有可执行提示（含启动命令）",
                  "[vite] /api 代理失败" in log and "dotnet run --project src/AgentHarness.Web" in log, log[-400:])
            check("B", "不再出现 AggregateError/internalConnectMultiple",
                  "AggregateError" not in log and "internalConnectMultiple" not in log, log[-400:])

            print("\n===== D2. 浏览器：离线时登录给出明确提示 =====", flush=True)
            context2 = browser.new_context(viewport={"width": 1280, "height": 800})
            page2 = context2.new_page()
            errors2: list[str] = []
            page2.on("pageerror", lambda exc: errors2.append(str(exc)))
            page2.goto(f"http://localhost:{DEV_PORT}/", wait_until="networkidle")
            page2.fill("input[placeholder='用户名']", "admin")
            page2.fill("input[placeholder='密码']", ADMIN)
            page2.keyboard.press("Enter")
            page2.wait_for_timeout(1500)
            message = " ".join(page2.locator(".el-message").all_inner_texts())
            check("D2", "登录失败提示后端不可达", "后端未启动或不可达" in message, message or page2.inner_text("body")[:200])
            check("D2", "离线时页面无 JS 异常", not errors2, errors2[:3])
            page2.screenshot(path=str(SHOTS / "dev-proxy-offline.png"))
            browser.close()

        print("\n===== C. 后端重启：Vite 不重启自动恢复 =====", flush=True)
        api = start_backend(API_PORT, DB)
        status, body = http(DEV_PORT, "GET", "/api/health")
        check("C", "后端恢复后代理自动可用", status == 200, (status, body))
        status, body = http(DEV_PORT, "POST", "/api/auth/login", {"username": "admin", "password": ADMIN})
        check("C", "恢复后登录正常", status == 200 and bool(body.get("token")), (status, body))
        check("C", "Vite 进程未重启（pid 不变）", dev.alive())

        print("\n===== F. 开发态 UI 回归：页签/图标保存/SSE/主题/窄屏 =====", flush=True)
        status, body = http(API_PORT, "POST", "/api/auth/login", {"username": "admin", "password": ADMIN})
        api_token = body.get("token") if status == 200 else None
        with sync_playwright() as playwright:
            browser = playwright.chromium.launch(headless=True)
            context = browser.new_context(viewport={"width": 1280, "height": 800})
            page = context.new_page()
            ui_errors: list[str] = []
            page.on("pageerror", lambda exc: ui_errors.append(str(exc)))
            page.goto(f"http://localhost:{DEV_PORT}/", wait_until="networkidle")
            page.fill("input[placeholder='用户名']", "admin")
            page.fill("input[placeholder='密码']", ADMIN)
            page.keyboard.press("Enter")
            page.wait_for_timeout(2500)

            rail = page.locator(".menu-rail")
            rail.get_by_role("button", name="智能体", exact=True).first.click()
            page.wait_for_timeout(800)
            rail.get_by_role("button", name="用户管理", exact=True).first.click()
            page.wait_for_timeout(800)
            tab_count = page.locator(".tab").count()
            check("F", "开发态可打开多个页签", tab_count >= 3, tab_count)
            page.reload(wait_until="networkidle")
            page.wait_for_timeout(1400)
            check("F", "开发态刷新后页签恢复", page.locator(".tab").count() == tab_count,
                  (tab_count, page.locator(".tab").count()))

            page.evaluate("() => { location.hash = '#/system/menus' }")
            page.wait_for_timeout(1400)
            index = page.evaluate(
                """() => [...document.querySelectorAll('.el-table__body-wrapper tbody tr.el-table__row')]
                    .findIndex((tr) => [...tr.querySelectorAll('.menu-name > span')]
                      .some((s) => !s.classList.contains('el-tag') && s.textContent.trim() === '工作台'))""")
            row = page.locator(".el-table__body-wrapper tbody tr.el-table__row").nth(index)
            if row.get_by_role("button", name="编辑").count() == 0:
                row = page.locator(".el-table__fixed-right .el-table__row").nth(index)
            row.get_by_role("button", name="编辑").first.click()
            page.wait_for_timeout(700)
            editor = page.locator(".el-dialog:visible").last
            editor.locator(".icon-pick-trigger").click()
            page.wait_for_timeout(500)
            check("F", "开发态图标选择器可展开", page.locator(".icon-picker:visible").count() == 1)
            editor.locator(".icon-name input").fill("Warning")
            editor.get_by_role("button", name="保存").click()
            page.wait_for_timeout(1500)
            status, body = http(API_PORT, "GET", "/api/admin/menus?pageSize=200", token=api_token)
            home_icon = next((item.get("icon") for item in body.get("flat", []) if item.get("code") == "home"), "")
            check("F", "开发态保存菜单图标落库", home_icon == "Warning", (status, home_icon))
            # 还原为 Grid，避免污染后续会话
            page.wait_for_timeout(500)
            index = page.evaluate(
                """() => [...document.querySelectorAll('.el-table__body-wrapper tbody tr.el-table__row')]
                    .findIndex((tr) => [...tr.querySelectorAll('.menu-name > span')]
                      .some((s) => !s.classList.contains('el-tag') && s.textContent.trim() === '工作台'))""")
            row = page.locator(".el-table__body-wrapper tbody tr.el-table__row").nth(index)
            if row.get_by_role("button", name="编辑").count() == 0:
                row = page.locator(".el-table__fixed-right .el-table__row").nth(index)
            row.get_by_role("button", name="编辑").first.click()
            page.wait_for_timeout(700)
            editor = page.locator(".el-dialog:visible").last
            editor.locator(".icon-name input").fill("Grid")
            editor.get_by_role("button", name="保存").click()
            page.wait_for_timeout(1500)
            status, body = http(API_PORT, "GET", "/api/admin/menus?pageSize=200", token=api_token)
            home_icon = next((item.get("icon") for item in body.get("flat", []) if item.get("code") == "home"), "")
            check("F", "开发态图标已还原为 Grid", home_icon == "Grid", home_icon)

            rail.get_by_role("button", name="对话工作台", exact=True).first.click()
            page.wait_for_timeout(1200)
            page.fill(".composer textarea", "开发态 SSE 回归")
            page.keyboard.press("Enter")
            page.wait_for_timeout(3000)
            reply = page.locator(".msg.assistant").last.inner_text().strip() if page.locator(".msg.assistant").count() else ""
            check("F", "开发态对话 SSE 正常返回", bool(reply), reply[:60])

            page.click("button[aria-label^='主题']")
            page.wait_for_timeout(400)
            page.get_by_role("menuitem", name="亮色").click()
            page.wait_for_timeout(500)
            light_ok = not page.evaluate("document.documentElement.classList.contains('dark')")
            page.click("button[aria-label^='主题']")
            page.wait_for_timeout(400)
            page.get_by_role("menuitem", name="暗色").click()
            page.wait_for_timeout(500)
            dark_ok = page.evaluate("document.documentElement.classList.contains('dark')")
            check("F", "开发态亮/暗主题切换正常", light_ok and dark_ok, (light_ok, dark_ok))

            page.set_viewport_size({"width": 390, "height": 720})
            page.wait_for_timeout(800)
            check("F", "开发态 390 单页隐藏页签栏", page.locator(".tabbar").count() == 0,
                  page.locator(".tabbar").count())
            overflow = page.evaluate("document.documentElement.scrollWidth - document.documentElement.clientWidth")
            check("F", "开发态 390 无横向溢出", overflow <= 1, overflow)
            check("F", "开发态 UI 无 JS 异常", not ui_errors, ui_errors[:3])
            page.screenshot(path=str(SHOTS / "dev-proxy-regression.png"))
            browser.close()
    finally:
        dev.stop()
        api.stop()

    print("\n===== E. HARNESS_API_TARGET 覆盖 =====", flush=True)
    reset_db(Path("/tmp/harness-dev-proxy-alt.db"))
    api_alt = start_backend(API_PORT_ALT, Path("/tmp/harness-dev-proxy-alt.db"))
    dev_alt = start_dev(DEV_PORT_ALT, f"http://127.0.0.1:{API_PORT_ALT}")
    try:
        status, body = http(DEV_PORT_ALT, "GET", "/api/health")
        check("E", "自定义端口代理生效", status == 200, (status, body))
        api_alt.stop()
        wait_http_down(API_PORT_ALT)
        status, body = http(DEV_PORT_ALT, "GET", "/api/auth/me")
        check("E", "离线提示使用自定义目标", status == 502 and f"127.0.0.1:{API_PORT_ALT}" in (body.get("error") or ""),
              (status, body))
        check("E", "自定义端口场景 Vite 仍存活", dev_alt.alive())
    finally:
        dev_alt.stop()
        api_alt.stop()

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
