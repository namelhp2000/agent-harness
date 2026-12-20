#!/usr/bin/env python3
"""浏览器式页签（Tab）五轮真实验证：Playwright + 真实 HTTP/SSE。

覆盖：
R1 打开/切换/关闭/重复点击/深链/刷新恢复/权限过滤
R2 keep-alive 表单、筛选、滚动、query、拖拽、固定、右键、关闭激活左侧
R3 登录/退出/换用户隔离、401/403、前进后退、聊天 SSE 切换不重复订阅
R4 320/390 单页、1024/1440 多页签、亮暗、键盘、溢出滚动、20 页签性能
R5 全量回归：菜单/权限、对话、配置中心、多智能体、通知、分页、主题、字典/参数

用法：
  python3 scripts/e2e_tabs_rounds.py              # 五轮全跑
  python3 scripts/e2e_tabs_rounds.py --round 4    # 只跑某轮
依赖：Debug 后端、Playwright Chromium；全部使用临时 SQLite 与本地模型桩。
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
ADMIN = "Admin123456!"
VIEWER = ("viewer1", "Viewer123456!")
PORT = 5171
STUB_PORT = 5198
DB = Path("/tmp/harness-tabs-rounds.db")
SHOTS = ROOT / "docs/screenshots"
EVID = ROOT / "docs/evidence/tabs"
RESULTS: list[dict] = []
CUSTOM_ROUTES = ["/perf/p1", "/perf/p2", "/perf/p3"]
ADMIN_ROLE_ID = ""
ADMIN_ROLE_BASE: list[str] = []


def check(case: str, name: str, ok: bool, detail: object = "") -> bool:
    RESULTS.append({"case": case, "name": name, "ok": bool(ok), "detail": str(detail)})
    print(("PASS " if ok else "FAIL ") + case + " " + name + ("" if ok else f" :: {detail}"), flush=True)
    return bool(ok)


# ---------------------------------------------------------------- 模型桩
class StubHandler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *args):  # noqa: D102
        pass

    def do_GET(self):  # noqa: N802
        if self.path.endswith("/models"):
            body = json.dumps({"data": [{"id": "tabs-stub", "object": "model"}]}).encode()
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
        text = " ".join(str(item.get("content") or "") for item in payload.get("messages") or [])
        slow = "tabs-slow" in text
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Cache-Control", "no-cache")
        self.end_headers()

        def sse(obj: dict) -> None:
            self.wfile.write(("data: " + json.dumps(obj, ensure_ascii=False) + "\n\n").encode())
            self.wfile.flush()

        chunks = ["慢速", "流式", "输出", "第", "一", "段", "。"] if slow else ["收到", "，", "这是", "测试", "回答", "。"]
        sse({"choices": [{"index": 0, "delta": {"role": "assistant", "content": ""}}]})
        for chunk in chunks:
            if slow:
                time.sleep(0.8)
            sse({"choices": [{"index": 0, "delta": {"content": chunk}}]})
        sse({"choices": [{"index": 0, "delta": {}, "finish_reason": "stop"}]})
        self.wfile.write(b"data: [DONE]\n\n")
        self.wfile.flush()


def start_stub() -> ThreadingHTTPServer:
    server = ThreadingHTTPServer(("127.0.0.1", STUB_PORT), StubHandler)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    return server


# ---------------------------------------------------------------- HTTP
def api(method: str, path: str, body: dict | None = None, token: str | None = None):
    data = None if body is None else json.dumps(body).encode()
    request = urllib.request.Request(f"http://127.0.0.1:{PORT}{path}", data=data, method=method)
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


def login(username: str = "admin", password: str = ADMIN) -> str | None:
    status, body = api("POST", "/api/auth/login", {"username": username, "password": password})
    return body.get("token") if status == 200 else None


# ---------------------------------------------------------------- 应用进程
class App:
    def __init__(self) -> None:
        self.proc: subprocess.Popen | None = None
        self.log_path = Path("/tmp/harness-tabs-rounds.log")
        self._log = None

    def start(self) -> "App":
        env = os.environ.copy()
        env.update({
            "HARNESS_DB_CONNECTION": f"Data Source={DB}",
            "HARNESS_DB_AUTO_MIGRATE": "true",
            "HARNESS_MODEL_PROVIDER": "openai",
            "HARNESS_BASE_URL": f"http://127.0.0.1:{STUB_PORT}/v1",
            "HARNESS_MODEL": "tabs-stub",
            "HARNESS_API_KEY": "tabs-test-key",
            "PATH": f"{Path(DOTNET).parent}{os.pathsep}{env.get('PATH', '')}",
            "HARNESS_ADMIN_PASSWORD": ADMIN,
            "HARNESS_CFG__Seed__AdminMustChangePassword": "false",
            "HARNESS_CFG__Web__Port": str(PORT),
            "HARNESS_CFG__Web__Host": "127.0.0.1",
            "HARNESS_CFG__Web__ConfigWatchSeconds": "2",
        })
        self._log = open(self.log_path, "w")
        self.proc = subprocess.Popen(
            [DOTNET, str(DLL)], cwd=str(ROOT), env=env,
            stdout=self._log, stderr=subprocess.STDOUT, start_new_session=True,
        )
        for _ in range(90):
            if self.proc.poll() is not None:
                break
            try:
                with urllib.request.urlopen(f"http://127.0.0.1:{PORT}/api/health", timeout=2) as response:
                    if response.status == 200:
                        return self
            except Exception:  # noqa: BLE001
                pass
            time.sleep(1)
        tail = self.log_path.read_text(encoding="utf-8", errors="replace")[-3000:] if self.log_path.exists() else ""
        raise RuntimeError(f"实例启动失败\n{tail}")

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


def reset_db() -> None:
    for suffix in ("", "-wal", "-shm"):
        candidate = Path(str(DB) + suffix)
        if candidate.exists():
            candidate.unlink()


# ---------------------------------------------------------------- Playwright
TAB_JS = ("els=>els.map(e=>e.innerText.trim()+(e.classList.contains('active')?'*':'')"
          "+(e.classList.contains('pinned')?'[pin]':''))")


def new_page(playwright, token: str, viewport: dict | None = None, theme: str = "dark"):
    browser = playwright.chromium.launch(headless=True, args=["--enable-precise-memory-info"])
    context = browser.new_context(viewport=viewport or {"width": 1440, "height": 900})
    context.add_init_script(
        "localStorage.setItem('harness.token', %s); localStorage.setItem('ah.theme', %s);"
        % (json.dumps(token), json.dumps(theme))
    )
    page = context.new_page()
    return browser, context, page


def goto(page, path: str, wait: int = 700) -> None:
    page.goto(f"http://127.0.0.1:{PORT}/#{path}", wait_until="networkidle")
    page.wait_for_timeout(wait)


def shot(page, name: str) -> None:
    SHOTS.mkdir(parents=True, exist_ok=True)
    try:
        page.screenshot(path=str(SHOTS / name))
    except Exception as exc:  # noqa: BLE001
        print("shot failed", name, exc, flush=True)


def tabs(page) -> list[str]:
    return page.eval_on_selector_all(".tab", TAB_JS)


def active_tab(page) -> str:
    items = [item for item in tabs(page) if item.endswith("*")]
    return items[0][:-1] if items else ""


def nav(page, name: str) -> None:
    page.locator(".menu-rail").get_by_role("button", name=name, exact=True).first.click()
    page.wait_for_timeout(550)


def open_by_hash(page, path: str) -> None:
    page.evaluate("(p) => { location.hash = '#' + p }", path)
    page.wait_for_timeout(500)


def tab_by_name(page, name: str):
    return page.locator(".tab").filter(has_text=name).first


def seed_tabs(page, user: str, keys: list[str], active: str) -> None:
    payload = {
        "tabs": [{"key": key, "path": key, "title": "", "icon": "", "pinned": False, "closable": True} for key in keys],
        "activeKey": active,
    }
    page.evaluate(
        "([k, v]) => localStorage.setItem(k, JSON.stringify(v))",
        [f"ah.tabs.{user}", payload],
    )


# ---------------------------------------------------------------- R1
def round1(playwright, token: str) -> None:
    print("\n===== R1 打开/切换/关闭/重复点击/深链/刷新恢复/权限过滤 =====", flush=True)
    browser, context, page = new_page(playwright, token)
    errors: list[str] = []
    page.on("pageerror", lambda exc: errors.append(str(exc)))
    goto(page, "/home")
    check("R1", "初始只有工作台一个页签", tabs(page) == ["工作台*"], tabs(page))
    nav(page, "模型")
    check("R1", "打开模型新增页签并激活", tabs(page) == ["工作台", "模型*"], tabs(page))
    check("R1", "地址栏与激活页签一致", page.evaluate("location.hash") == "#/config/models", page.evaluate("location.hash"))
    nav(page, "工具")
    check("R1", "继续打开工具", tabs(page) == ["工作台", "模型", "工具*"], tabs(page))
    nav(page, "模型")
    check("R1", "同一路由重复点击只激活不新开", tabs(page) == ["工作台", "模型*", "工具"], tabs(page))
    page.click(".tab:has-text('工作台')")
    page.wait_for_timeout(400)
    check("R1", "点击页签可切回", active_tab(page) == "工作台" and page.evaluate("location.hash") == "#/home",
          (active_tab(page), page.evaluate("location.hash")))
    page.reload(wait_until="networkidle")
    page.wait_for_timeout(900)
    check("R1", "刷新后恢复页签与激活项", tabs(page) == ["工作台*", "模型", "工具"], tabs(page))
    goto(page, "/system/users")
    check("R1", "深链打开新页签", "用户管理*" in tabs(page) and len(tabs(page)) == 4, tabs(page))
    page.locator(".tab").filter(has_text="工具").locator(".tab-close").click()
    page.wait_for_timeout(500)
    check("R1", "关闭非激活页签不影响当前页", tabs(page) == ["工作台", "用户管理*", "模型"], tabs(page))
    stored = page.evaluate("JSON.parse(localStorage.getItem('ah.tabs.admin') || '{}')")
    check("R1", "页签状态按用户写入 localStorage",
          [item["key"] for item in stored.get("tabs", [])] == ["/home", "/system/users", "/config/models"],
          stored.get("tabs"))
    page.reload(wait_until="networkidle")
    page.wait_for_timeout(800)
    check("R1", "二次刷新仍恢复 3 个页签", tabs(page) == ["工作台", "用户管理*", "模型"], tabs(page))

    # 权限过滤：viewer 只有配置中心/对话/工作台等，没有系统管理。
    viewer_token = login(*VIEWER)
    check("R1", "只读账号登录成功", viewer_token is not None)
    if viewer_token:
        browser2, context2, page2 = new_page(playwright, viewer_token)
        goto(page2, "/home")
        seed_tabs(page2, "viewer1", ["/config/models", "/system/users", "/system/logs", "/home"], "/system/users")
        page2.goto(f"http://127.0.0.1:{PORT}/#/home", wait_until="networkidle")
        page2.wait_for_timeout(900)
        labels = tabs(page2)
        check("R1", "恢复时丢弃无权限页签", not any("用户管理" in item or "日志中心" in item for item in labels), labels)
        check("R1", "无权限激活项回退到可用页", active_tab(page2) in ("工作台", "模型"), labels)
        open_by_hash(page2, "/system/logs")
        page2.wait_for_timeout(600)
        labels = tabs(page2)
        check("R1", "无权限深链被拒绝且不新开页签",
              not any("日志中心" in item for item in labels) and page2.evaluate("location.hash") != "#/system/logs", labels)
        warnings = page2.locator(".el-message").all_inner_texts()
        check("R1", "无权限深链给出提示", any("没有访问" in text for text in warnings), warnings[:2])
        shot(page2, "tabs-r1-permission.png")
        browser2.close()
    check("R1", "页面无 JS 异常", not errors, errors[:3])
    shot(page, "tabs-r1-desktop.png")
    browser.close()


# ---------------------------------------------------------------- R2
def round2(playwright, token: str) -> None:
    print("\n===== R2 keep-alive 表单/筛选/滚动/query/拖拽/固定/右键/关闭 =====", flush=True)
    browser, context, page = new_page(playwright, token)
    goto(page, "/home")
    for name in ("模型", "工具", "用户管理"):
        nav(page, name)
    page.click(".tab:has-text('模型')")
    page.wait_for_timeout(400)
    keyword_input = ".page-slot[data-tab-key='/config/models'] input[placeholder='搜索名称、模型或说明']"
    page.fill(keyword_input, "deepseek")
    page.wait_for_timeout(700)
    filtered_rows = page.locator(".page-slot[data-tab-key='/config/models'] .el-table__body tbody tr").count()
    page.evaluate("document.querySelector('.page-area').insertAdjacentHTML('beforeend', '<div id=\"scroll-probe\" style=\"height:2400px\"></div>')")
    page.evaluate("document.querySelector('.page-area').scrollTop = 640")
    page.wait_for_timeout(300)
    check("R2", "长页面可滚动到 640", page.evaluate("document.querySelector('.page-area').scrollTop") >= 600,
          page.evaluate("document.querySelector('.page-area').scrollTop"))
    page.click(".tab:has-text('工具')")
    page.wait_for_timeout(500)
    check("R2", "切换后目标页可见", page.is_visible(".page-slot[data-tab-key='/config/tools']"))
    page.evaluate("document.querySelector('.page-area').scrollTop = 0")
    page.wait_for_timeout(200)
    page.click(".tab:has-text('模型')")
    page.wait_for_timeout(600)
    check("R2", "切回后搜索关键字保留", page.input_value(keyword_input) == "deepseek", page.input_value(keyword_input))
    check("R2", "切回后筛选结果保留",
          page.locator(".page-slot[data-tab-key='/config/models'] .el-table__body tbody tr").count() == filtered_rows,
          filtered_rows)
    check("R2", "切回后滚动位置恢复", page.evaluate("document.querySelector('.page-area').scrollTop") >= 600,
          page.evaluate("document.querySelector('.page-area').scrollTop"))

    open_by_hash(page, "/config/models?keyword=deepseek")
    page.wait_for_timeout(600)
    check("R2", "query 变化不新开页签", len(tabs(page)) == 4, tabs(page))
    stored = page.evaluate("JSON.parse(localStorage.getItem('ah.tabs.admin') || '{}')")
    model_tab = next((item for item in stored.get("tabs", []) if item["key"] == "/config/models"), {})
    check("R2", "页签 path 保留 query", model_tab.get("path") == "/config/models?keyword=deepseek", model_tab)
    page.reload(wait_until="networkidle")
    page.wait_for_timeout(900)
    check("R2", "刷新后 query 仍在地址栏", page.evaluate("location.hash") == "#/config/models?keyword=deepseek",
          page.evaluate("location.hash"))

    # 拖拽：用户管理拖到工作台之前
    page.drag_and_drop(".tab:has-text('用户管理')", ".tab:has-text('工作台')", target_position={"x": 5, "y": 16})
    page.wait_for_timeout(500)
    order = [item.rstrip("*").replace("[pin]", "") for item in tabs(page)]
    check("R2", "拖拽调整页签顺序", order == ["用户管理", "工作台", "模型", "工具"], order)

    # 右键固定
    page.locator(".tab").filter(has_text="模型").click(button="right")
    page.wait_for_timeout(300)
    menu_items = page.eval_on_selector_all(".tab-context button", "els=>els.map(e=>e.innerText.trim())")
    check("R2", "右键菜单包含全部操作",
          all(text in menu_items for text in ["刷新", "固定页签", "关闭", "关闭左侧", "关闭右侧", "关闭其他", "全部关闭"]),
          menu_items)
    page.click(".tab-context button:has-text('固定页签')")
    page.wait_for_timeout(400)
    labels = tabs(page)
    check("R2", "固定页签移动到最前", labels[0].startswith("模型"), labels)
    check("R2", "固定页签无关闭按钮且显示固定标记",
          labels[0].endswith("[pin]") and page.locator(".tab.pinned .tab-close").count() == 0, labels[0])
    page.locator(".tab.pinned").click(button="right")
    page.wait_for_timeout(300)
    check("R2", "固定页签右键关闭被禁用",
          page.locator(".tab-context button").filter(has_text="关闭").first.is_disabled())
    page.click(".tab-context button:has-text('取消固定')")
    page.wait_for_timeout(400)
    check("R2", "取消固定后回到普通区", not any(item.endswith("[pin]") for item in tabs(page)), tabs(page))

    # 关闭左侧 / 右侧 / 其他 / 全部
    page.locator(".tab").filter(has_text="工具").click(button="right")
    page.wait_for_timeout(300)
    page.click(".tab-context button:has-text('关闭左侧')")
    page.wait_for_timeout(500)
    left_labels = [item.rstrip("*") for item in tabs(page)]
    check("R2", "关闭左侧只保留目标及其右侧", left_labels == ["工具", "用户管理"] or left_labels == ["工具"],
          left_labels)
    page.locator(".tab").filter(has_text="工具").click(button="right")
    page.wait_for_timeout(300)
    if "用户管理" in left_labels:
        page.click(".tab-context button:has-text('关闭右侧')")
        page.wait_for_timeout(500)
        check("R2", "关闭右侧只保留目标", [item.rstrip("*") for item in tabs(page)] == ["工具"], tabs(page))
    else:
        check("R2", "没有右侧页签时关闭右侧被禁用",
              page.locator(".tab-context button").filter(has_text="关闭右侧").first.is_disabled())
        page.keyboard.press("Escape")
        page.wait_for_timeout(300)

    for name in ("模型", "用户管理"):
        nav(page, name)
    page.locator(".tab").filter(has_text="用户管理").click(button="right")
    page.wait_for_timeout(300)
    page.click(".tab-context button:has-text('关闭其他')")
    page.wait_for_timeout(500)
    check("R2", "关闭其他只保留右键页签", [item.rstrip("*") for item in tabs(page)] == ["用户管理"], tabs(page))
    page.locator(".tab").filter(has_text="用户管理").click(button="right")
    page.wait_for_timeout(300)
    page.click(".tab-context button:has-text('全部关闭')")
    page.wait_for_timeout(700)
    check("R2", "全部关闭后回到首页页签", tabs(page) == ["工作台*"], tabs(page))
    check("R2", "全部关闭后地址回退到首页", page.evaluate("location.hash") == "#/home", page.evaluate("location.hash"))

    # 关闭当前激活 → 激活左侧；中键关闭；双击刷新
    nav(page, "模型")
    nav(page, "工具")
    page.click(".tab:has-text('模型')")
    page.wait_for_timeout(400)
    page.click(".tab.active .tab-close")
    page.wait_for_timeout(500)
    check("R2", "关闭当前后激活左侧页签", active_tab(page) == "工作台", tabs(page))
    nav(page, "模型")
    page.wait_for_timeout(300)
    page.locator(".tab").filter(has_text="模型").click(button="middle")
    page.wait_for_timeout(500)
    check("R2", "中键关闭页签", not any("模型" in item for item in tabs(page)), tabs(page))
    nav(page, "模型")
    page.wait_for_timeout(300)
    page.fill(keyword_input, "临时关键字")
    page.locator(".tab").filter(has_text="模型").dblclick()
    page.wait_for_timeout(900)
    check("R2", "双击刷新重建页面（输入被清空）", page.input_value(keyword_input) == "", page.input_value(keyword_input))
    shot(page, "tabs-r2-keepalive.png")
    browser.close()


# ---------------------------------------------------------------- R3
def round3(playwright, token: str) -> None:
    print("\n===== R3 登录/退出/用户隔离/401/403/前进后退/聊天 SSE =====", flush=True)
    viewer_token = login(*VIEWER)
    browser, context, page = new_page(playwright, token)
    goto(page, "/home")
    nav(page, "模型")
    nav(page, "工具")
    page.go_back()
    page.wait_for_timeout(700)
    check("R3", "浏览器后退激活上一页签", active_tab(page) == "模型", (tabs(page), page.evaluate("location.hash")))
    page.go_forward()
    page.wait_for_timeout(700)
    check("R3", "浏览器前进回到下一页签", active_tab(page) == "工具", (tabs(page), page.evaluate("location.hash")))

    # 用户隔离：viewer 自己的存储键独立
    if viewer_token:
        browser2, context2, page2 = new_page(playwright, viewer_token)
        goto(page2, "/home")
        viewer_tabs = tabs(page2)
        check("R3", "换用户不继承管理员页签", viewer_tabs == ["工作台*"], viewer_tabs)
        nav(page2, "模型")
        keys = page2.evaluate("Object.keys(localStorage).filter(k => k.startsWith('ah.tabs.'))")
        check("R3", "页签按用户分键存储", keys == ["ah.tabs.viewer1"], keys)
        browser2.close()

    # 401：伪造令牌 → 回到登录页，不保留页签渲染
    browser3, context3, page3 = new_page(playwright, "invalid-token")
    page3.goto(f"http://127.0.0.1:{PORT}/#/home", wait_until="networkidle")
    page3.wait_for_timeout(1200)
    check("R3", "无效令牌回到登录页", page3.is_visible(".login-panel") or page3.locator("input[type='password']").count() > 0,
          page3.locator("body").inner_text()[:80])
    browser3.close()

    # 403：viewer 调用管理接口
    if viewer_token:
        status, body = api("GET", "/api/admin/users", token=viewer_token)
        check("R3", "只读账号访问管理接口返回 403", status == 403, (status, body))

    # 退出登录清除页签
    goto(page, "/home")
    nav(page, "模型")
    page.get_by_role("button", name="账号菜单：系统管理员").click()
    page.wait_for_timeout(300)
    page.get_by_role("menuitem", name="退出登录").click()
    page.wait_for_timeout(1200)
    exists = page.evaluate("localStorage.getItem('ah.tabs.admin')")
    check("R3", "显式退出后清除页签记忆", exists is None, exists)
    check("R3", "退出后回到登录页", page.locator("input[type='password']").count() > 0)
    browser.close()

    # 聊天 SSE：切换页签不重复订阅、不丢流（退出会撤销旧令牌，重新登录）
    token = login() or token
    browser4, context4, page4 = new_page(playwright, token)
    chats: list[str] = []
    page4.on("request", lambda req: chats.append(req.url) if req.url.endswith("/api/chat") else None)
    goto(page4, "/chat", wait=1400)
    page4.fill(".composer textarea", "tabs-slow 请慢慢说")
    page4.keyboard.press("Enter")
    page4.wait_for_timeout(1800)
    nav(page4, "模型")
    page4.wait_for_timeout(1200)
    check("R3", "切到其他页签后对话页隐藏", not page4.is_visible(".chat-panel"))
    page4.click(".tab:has-text('对话工作台')")
    page4.wait_for_timeout(4500)
    text = page4.inner_text(".chat-scroll")
    check("R3", "切回后流式内容完整", "慢速流式输出第一段。" in text.replace("\n", ""), text[-80:])
    check("R3", "整个切换过程只发起一次聊天请求", len(chats) == 1, chats)
    page4.fill(".composer textarea", "普通消息")
    page4.keyboard.press("Enter")
    page4.wait_for_timeout(2500)
    check("R3", "再次发送不会重复订阅", len(chats) == 2, len(chats))
    check("R3", "两轮回答各一条", page4.locator(".msg.assistant").count() == 2, page4.locator(".msg.assistant").count())
    shot(page4, "tabs-r3-chat.png")
    browser4.close()


# ---------------------------------------------------------------- R4
def open_twenty(page, token: str) -> None:
    for path in ["/home", "/chat", "/multi-agent", "/config/agents", "/config/models", "/config/tools", "/config/mcp",
                 "/config/skills", "/config/dicts", "/config/params", "/system/users", "/system/menus",
                 "/system/roles", "/system/maintenance", "/system/logs", "/system/notices", "/profile",
                 *CUSTOM_ROUTES]:
        open_by_hash(page, path)
        page.wait_for_timeout(220)


def round4(playwright, token: str) -> None:
    print("\n===== R4 320/390 单页、1024/1440、亮暗、键盘、溢出、20 页签性能 =====", flush=True)
    browser, context, page = new_page(playwright, token)
    goto(page, "/home")
    nav(page, "模型")
    nav(page, "工具")
    check("R4", "1440 宽度显示页签栏", page.is_visible(".tabbar"))
    page.set_viewport_size({"width": 1024, "height": 800})
    page.wait_for_timeout(600)
    check("R4", "1024 宽度仍显示页签栏", page.is_visible(".tabbar"))
    check("R4", "1024 宽度页签齐全", len(tabs(page)) == 3, tabs(page))
    page.set_viewport_size({"width": 390, "height": 844})
    page.wait_for_timeout(600)
    check("R4", "390 宽度隐藏页签栏", page.locator(".tabbar").count() == 0 or not page.is_visible(".tabbar"))
    check("R4", "390 宽度单页展示", page.locator(".page-slot:visible").count() == 1, page.locator(".page-slot:visible").count())
    check("R4", "390 宽度无横向滚动", page.evaluate("document.documentElement.scrollWidth <= window.innerWidth + 1"),
          page.evaluate("[document.documentElement.scrollWidth, window.innerWidth]"))
    page.set_viewport_size({"width": 320, "height": 720})
    page.wait_for_timeout(500)
    check("R4", "320 宽度无横向滚动", page.evaluate("document.documentElement.scrollWidth <= window.innerWidth + 1"),
          page.evaluate("[document.documentElement.scrollWidth, window.innerWidth]"))
    check("R4", "320 宽度页签栏隐藏且单页", not page.is_visible(".tabbar") and page.locator(".page-slot:visible").count() == 1)
    shot(page, "tabs-r4-390.png")
    page.set_viewport_size({"width": 1440, "height": 900})
    page.wait_for_timeout(600)
    check("R4", "放大回桌面后页签状态不丢", len(tabs(page)) == 3 and page.is_visible(".tabbar"), tabs(page))

    # 亮暗主题
    dark_before = page.evaluate("document.documentElement.classList.contains('dark')")
    page.click("button[aria-label^='主题']")
    page.wait_for_timeout(300)
    page.locator(".el-dropdown-menu__item").filter(has_text="亮色").first.click()
    page.wait_for_timeout(500)
    check("R4", "亮色主题生效", page.evaluate("document.documentElement.classList.contains('dark')") is False)
    shot(page, "tabs-r4-theme-light.png")
    page.click("button[aria-label^='主题']")
    page.wait_for_timeout(300)
    page.locator(".el-dropdown-menu__item").filter(has_text="暗色").first.click()
    page.wait_for_timeout(500)
    check("R4", "暗色主题生效且页签栏可见",
          page.evaluate("document.documentElement.classList.contains('dark')") is True and page.is_visible(".tabbar"),
          dark_before)
    shot(page, "tabs-r4-theme-dark.png")

    # 键盘
    page.focus(".tab.active")
    page.keyboard.press("ArrowLeft")
    page.wait_for_timeout(400)
    check("R4", "键盘左右键切换页签", active_tab(page) == "模型", tabs(page))
    page.focus(".tab.active")
    page.keyboard.press("Alt+ArrowRight")
    page.wait_for_timeout(400)
    order = [item.rstrip("*").replace("[pin]", "") for item in tabs(page)]
    check("R4", "Alt+方向键调整页签顺序", order.index("模型") > 0, order)
    page.focus(".tab.active")
    page.keyboard.press("Delete")
    page.wait_for_timeout(500)
    check("R4", "Delete 关闭当前页签", len(tabs(page)) == 2, tabs(page))

    # 溢出滚动：先开满内置页面
    for path in ["/config/agents", "/config/mcp", "/config/skills", "/config/dicts", "/system/users",
                 "/system/roles", "/system/logs", "/profile"]:
        open_by_hash(page, path)
    page.set_viewport_size({"width": 1024, "height": 700})
    page.wait_for_timeout(600)
    metrics = page.evaluate("(() => { const el = document.querySelector('.tabbar-scroll'); return [el.scrollWidth, el.clientWidth, el.scrollLeft]; })()")
    check("R4", "页签横向溢出时可滚动", metrics[0] > metrics[1], metrics)
    box = page.locator(".tabbar-scroll").bounding_box()
    page.mouse.move(box["x"] + box["width"] / 2, box["y"] + box["height"] / 2)
    page.mouse.wheel(0, 260)
    page.wait_for_timeout(400)
    moved = page.evaluate("document.querySelector('.tabbar-scroll').scrollLeft")
    check("R4", "滚轮可横向滚动页签栏", moved > 0, moved)

    # 20 页签性能
    open_twenty(page, token)
    labels = tabs(page)
    check("R4", "可同时打开 20 个页签", len(labels) == 20, len(labels))
    heap_before = page.evaluate("performance.memory ? performance.memory.usedJSHeapSize : 0")
    timings: list[float] = []
    for index in range(min(20, len(labels))):
        label = labels[index].rstrip("*").replace("[pin]", "")
        start = time.time()
        page.locator(".tab").nth(index).click()
        page.wait_for_function(
            "([i]) => document.querySelectorAll('.tab')[i].classList.contains('active')", arg=[index], timeout=3000)
        timings.append((time.time() - start) * 1000)
    heap_after = page.evaluate("performance.memory ? performance.memory.usedJSHeapSize : 0")
    timings_sorted = sorted(timings)
    median = timings_sorted[len(timings_sorted) // 2]
    check("R4", "20 页签切换中位耗时 < 300ms", median < 300, round(median, 1))
    check("R4", "20 页签切换最慢 < 800ms", max(timings) < 800, round(max(timings), 1))
    check("R4", "20 页签堆内存增长可控", heap_after - heap_before < 200 * 1024 * 1024,
          f"{(heap_after - heap_before) / 1024 / 1024:.1f}MB")
    shot(page, "tabs-r4-20tabs.png")
    browser.close()


# ---------------------------------------------------------------- R5
def round5(playwright, token: str) -> None:
    print("\n===== R5 全量回归 =====", flush=True)
    status, meta = api("GET", "/api/meta", token=token)
    check("R5", "健康检查与元数据接口正常", status == 200 and bool(meta.get("model")), status)
    viewer_token = login(*VIEWER)
    browser, context, page = new_page(playwright, token)
    errors: list[str] = []
    page.on("pageerror", lambda exc: errors.append(str(exc)))
    goto(page, "/home", wait=1200)
    check("R5", "工作台渲染快捷入口", page.locator(".home-view, .home-page, .page-slot[data-tab-key='/home']").count() > 0)
    rail_buttons = page.locator(".menu-rail .rail-item").count()
    check("R5", "侧边栏菜单完整", rail_buttons >= 10, rail_buttons)
    page.click("button[aria-label='折叠导航']")
    page.wait_for_timeout(500)
    check("R5", "菜单可折叠", page.locator(".menu-rail.collapsed").count() == 1)
    page.reload(wait_until="networkidle")
    page.wait_for_timeout(800)
    check("R5", "折叠状态刷新后保留", page.locator(".menu-rail.collapsed").count() == 1)
    page.click("button[aria-label='展开导航']")
    page.wait_for_timeout(500)
    check("R5", "菜单可展开", page.locator(".menu-rail.collapsed").count() == 0)

    for name, path in [("智能体", "/config/agents"), ("模型", "/config/models"), ("工具", "/config/tools"),
                       ("MCP", "/config/mcp"), ("技能", "/config/skills"), ("字典管理", "/config/dicts"),
                       ("系统参数", "/config/params")]:
        nav(page, name)
        page.wait_for_timeout(450)
        slot = page.locator(f".page-slot[data-tab-key='{path}']:visible")
        text_length = len(slot.inner_text()) if slot.count() else 0
        check(f"R5", f"配置中心 {name} 正常渲染", slot.count() == 1 and text_length > 20, text_length)
    nav(page, "团队与运行")
    page.wait_for_timeout(700)
    check("R5", "多智能体页面渲染", page.locator(".page-slot[data-tab-key='/multi-agent']").is_visible())
    nav(page, "用户管理")
    page.wait_for_timeout(500)
    check("R5", "用户管理分页可见", page.locator(".page-slot[data-tab-key='/system/users'] .list-pager, .page-slot[data-tab-key='/system/users'] .el-pagination").count() > 0)
    page.click("button[aria-label='打开通知']")
    page.wait_for_timeout(600)
    check("R5", "通知抽屉可打开", page.locator(".el-drawer:visible").count() > 0)
    page.keyboard.press("Escape")
    page.wait_for_timeout(300)

    nav(page, "对话工作台")
    page.wait_for_timeout(900)
    check("R5", "对话页可切换并保留输入区", page.is_visible(".composer textarea"))
    page.fill(".composer textarea", "回归测试")
    page.keyboard.press("Enter")
    page.wait_for_timeout(2600)
    check("R5", "对话正常返回", page.locator(".msg.assistant").count() >= 1, page.locator(".msg.assistant").count())
    check("R5", "页签仍完整", len(tabs(page)) >= 10, len(tabs(page)))
    check("R5", "无前端异常", not errors, errors[:3])
    shot(page, "tabs-r5-regression.png")

    if viewer_token:
        browser2, context2, page2 = new_page(playwright, viewer_token)
        goto(page2, "/home")
        names = page2.locator(".menu-rail").inner_text()
        check("R5", "只读账号菜单不含系统管理", "系统管理" not in names, names[:60])
        check("R5", "只读账号页签从工作台开始", tabs(page2) == ["工作台*"], tabs(page2))
        browser2.close()
    browser.close()


# ---------------------------------------------------------------- 自定义页面（20 页签）
def setup_custom_menus(token: str) -> tuple[str, str] | None:
    """为 20 页签性能测试补 3 个自定义页面。

    内置 admin 角色的权限由系统维护（不允许改），因此复制一份 admin 权限到
    临时角色 `tabsperf`，再创建同名账号；测试结束删除自定义菜单即可。
    """
    global ADMIN_ROLE_ID, ADMIN_ROLE_BASE
    status, roles = api("GET", "/api/admin/roles", token=token)
    admin = next((role for role in roles.get("roles", []) if role.get("name") == "admin"), None)
    if not admin:
        return None
    ADMIN_ROLE_ID = admin["id"]
    ADMIN_ROLE_BASE = admin["menuCodes"]
    custom_codes = [f"perf.p{index}" for index in range(1, len(CUSTOM_ROUTES) + 1)]
    for index, route in enumerate(CUSTOM_ROUTES, start=1):
        code, detail = api("POST", "/api/admin/menus", {
            "code": f"perf.p{index}", "name": f"性能页{index}", "type": "page",
            "parentCode": None, "route": route, "component": "config", "icon": "Setting",
            "sort": 200 + index, "description": "页签性能测试页", "visible": True, "enabled": True,
        }, token)
        if code != 200:
            print("create menu failed", detail, flush=True)
    codes = ADMIN_ROLE_BASE + custom_codes
    status, created = api("POST", "/api/admin/roles", {
        "name": "tabsperf", "displayName": "页签性能账号", "description": "临时角色",
        "menuCodes": codes, "permissions": codes, "dataScope": "all",
    }, token)
    role_id = (created or {}).get("id")
    if status != 200 or not role_id:
        print("create role failed", status, created, flush=True)
        return None
    username, password = "tabsperf", "TabsPerf123456!"
    status, detail = api("POST", "/api/admin/users", {
        "username": username, "displayName": "页签性能账号", "password": password,
        "roleIds": [role_id], "mustChangePassword": False,
    }, token)
    if status not in (200, 409):
        print("create user failed", status, detail, flush=True)
        return None
    return username, password


def cleanup_custom_menus(token: str) -> None:
    """清理临时角色引用后再删自定义菜单，避免“菜单仍被角色引用”残留。"""
    status, roles = api("GET", "/api/admin/roles", token=token)
    perf = next((role for role in (roles or {}).get("roles", []) if role.get("name") == "tabsperf"), None)
    if perf:
        codes = [code for code in perf.get("menuCodes", []) if not code.startswith("perf.")]
        api("PUT", f"/api/admin/roles/{perf['id']}", {
            "name": "tabsperf", "displayName": perf.get("displayName") or "页签性能账号",
            "description": perf.get("description"), "menuCodes": codes, "permissions": codes,
            "parentRoleIds": perf.get("parentRoleIds") or [], "dataScope": perf.get("dataScope") or "all",
        }, token)
    for index in range(1, len(CUSTOM_ROUTES) + 1):
        status, detail = api("DELETE", f"/api/admin/menus/perf.p{index}", token=token)
        if status != 200:
            print("cleanup menu failed", index, status, detail, flush=True)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--round", type=int, default=0)
    args = parser.parse_args()

    reset_db()
    (SHOTS).mkdir(parents=True, exist_ok=True)
    EVID.mkdir(parents=True, exist_ok=True)
    start_stub()
    app = App().start()
    try:
        token = login()
        if not token:
            print("admin 登录失败", flush=True)
            return 1
        # 只读账号（幂等）
        status, roles = api("GET", "/api/admin/roles", token=token)
        viewer = next((role for role in roles.get("roles", []) if role.get("name") == "viewer"), None)
        if viewer:
            api("POST", "/api/admin/users", {
                "username": VIEWER[0], "displayName": "只读测试", "password": VIEWER[1],
                "roleIds": [viewer["id"]], "mustChangePassword": False,
            }, token)

        from playwright.sync_api import sync_playwright

        rounds = {1: round1, 2: round2, 3: round3, 4: round4, 5: round5}
        with sync_playwright() as playwright:
            if args.round:
                if args.round == 4:
                    creds = setup_custom_menus(token)
                    token = (login(*creds) if creds else None) or token
                rounds[args.round](playwright, token)
            else:
                for index in (1, 2, 3):
                    rounds[index](playwright, token)
                    # R3 会通过界面退出登录并撤销当前令牌，轮次之间重新登录。
                    token = login() or token
                creds = setup_custom_menus(token)
                token = (login(*creds) if creds else None) or token
                rounds[4](playwright, token)
                cleanup_custom_menus(token)
                token = login() or token
                rounds[5](playwright, token)
    finally:
        app.stop()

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
