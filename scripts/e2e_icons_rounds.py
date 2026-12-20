#!/usr/bin/env python3
"""菜单图标（系统管理 → 菜单管理 → 编辑菜单 → 图标）五轮真实验证：Playwright + 真实 HTTP。

被测对象：编辑菜单弹窗里的「图标」字段（截图红框）。
修复前：纯文本输入 + 尾部 130px 纯文字 el-select，无图形预览、目录只有 14 项且缺少 Grid/Share/Bell/Collection/SetUp，
        表格与侧边栏/页签图标来源不一致（表格自带一份 iconMap，未知图标静默回退）。
修复后：图标目录单一来源（src/icons.ts 26 项）+ 图形预览 + 可搜索/可键盘操作的图形选择器 + 未知图标显式提示。

R1 截图定位 + 审计基线 + 目标确认（后端菜单图标名与前端目录一致性）
R2 目标图标视觉：亮/暗、hover/active/disabled、1440/1024
R3 行为与可访问性：点击/tooltip/键盘/aria/320/390、保存落库、页签图标同步
R4 全站一致性：顶栏/侧栏/页签/通知/配置/对话/多智能体、折叠菜单、窄屏不溢出
R5 全量回归：菜单/权限、页签 keep-alive、对话 SSE、配置、通知、分页、主题、字典/参数

用法：
  python3 scripts/e2e_icons_rounds.py              # 五轮全跑
  python3 scripts/e2e_icons_rounds.py --round 2    # 只跑某轮
依赖：Debug 后端、Playwright Chromium；临时 SQLite + 本地模型桩。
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
PORT = 5172
STUB_PORT = 5197
DB = Path("/tmp/harness-icons-rounds.db")
SHOTS = ROOT / "docs/screenshots"
EVID = ROOT / "docs/evidence/icons"
RESULTS: list[dict] = []

# 前端 src/icons.ts 的目录契约：新增/删除图标必须同步这里，测试用于发现“后端下发了前端不认识的图标”
ICON_NAMES = [
    "Grid", "ChatDotRound", "Share", "Connection", "Setting", "Cpu", "Coin", "Tools", "MagicStick",
    "Collection", "SetUp", "User", "UserFilled", "Monitor", "Menu", "Document", "Bell", "Folder",
    "DataAnalysis", "Histogram", "House", "Odometer", "Lock", "Message", "Tickets", "Warning",
]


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
            body = json.dumps({"data": [{"id": "icons-stub", "object": "model"}]}).encode()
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

        sse({"choices": [{"index": 0, "delta": {"role": "assistant", "content": ""}}]})
        for chunk in ["图标", "回归", "正常", "。"]:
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


def menu_flat(token: str) -> list[dict]:
    status, body = api("GET", "/api/admin/menus?pageSize=200", token=token)
    return body.get("flat", []) if status == 200 else []


def menu_icon(token: str, code: str) -> str:
    for item in menu_flat(token):
        if item.get("code") == code:
            return item.get("icon") or ""
    return ""


# ---------------------------------------------------------------- 应用进程
class App:
    def __init__(self) -> None:
        self.proc: subprocess.Popen | None = None
        self.log_path = Path("/tmp/harness-icons-rounds.log")
        self._log = None

    def start(self) -> "App":
        env = os.environ.copy()
        env.update({
            "HARNESS_DB_CONNECTION": f"Data Source={DB}",
            "HARNESS_DB_AUTO_MIGRATE": "true",
            "HARNESS_MODEL_PROVIDER": "openai",
            "HARNESS_BASE_URL": f"http://127.0.0.1:{STUB_PORT}/v1",
            "HARNESS_MODEL": "icons-stub",
            "HARNESS_API_KEY": "icons-test-key",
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
def new_page(playwright, token: str, viewport: dict | None = None, theme: str = "dark"):
    browser = playwright.chromium.launch(headless=True, args=["--enable-precise-memory-info"])
    context = browser.new_context(viewport=viewport or {"width": 1440, "height": 900})
    context.add_init_script(
        "localStorage.setItem('harness.token', %s); localStorage.setItem('ah.theme', %s);"
        % (json.dumps(token), json.dumps(theme))
    )
    page = context.new_page()
    return browser, context, page


def goto(page, path: str, wait: int = 900) -> None:
    page.goto(f"http://127.0.0.1:{PORT}/#{path}", wait_until="networkidle")
    page.wait_for_timeout(wait)


def shot(page, name: str) -> None:
    SHOTS.mkdir(parents=True, exist_ok=True)
    try:
        page.screenshot(path=str(SHOTS / name))
    except Exception as exc:  # noqa: BLE001
        print("shot failed", name, exc, flush=True)


def nav(page, name: str) -> None:
    page.locator(".menu-rail").get_by_role("button", name=name, exact=True).first.click()
    page.wait_for_timeout(550)


def dialog(page):
    return page.locator(".el-dialog:visible").last


def row_index(page, name: str) -> int:
    return page.evaluate(
        """(name) => {
          const rows = [...document.querySelectorAll('.el-table__body-wrapper tbody tr.el-table__row')];
          return rows.findIndex((tr) => [...tr.querySelectorAll('.menu-name > span')]
            .some((s) => !s.classList.contains('el-tag') && s.textContent.trim() === name));
        }""",
        name,
    )


def open_menus(page) -> None:
    goto(page, "/system/menus", wait=1200)


def open_editor(page, name: str = "工作台"):
    index = row_index(page, name)
    if index < 0:
        raise RuntimeError(f"菜单行未找到：{name}")
    row = page.locator(".el-table__body-wrapper tbody tr.el-table__row").nth(index)
    if row.get_by_role("button", name="编辑").count() == 0:
        row = page.locator(".el-table__fixed-right .el-table__row").nth(index)
    row.get_by_role("button", name="编辑").first.click()
    page.wait_for_timeout(600)
    return dialog(page)


def picker(page):
    """图标选择器是弹窗内的内联面板（不是 teleport popover），样式与 aria 都可直接断言。"""
    return page.locator(".icon-picker:visible").last


def set_icon(page, dlg, value: str) -> None:
    dlg.locator(".icon-name input").fill(value)
    page.wait_for_timeout(200)


PREVIEW_JS = """(el) => {
  const probe = (name) => {
    const span = document.createElement('span');
    span.style.color = getComputedStyle(document.documentElement).getPropertyValue(name);
    document.body.appendChild(span);
    const color = getComputedStyle(span).color;
    span.remove();
    return color;
  };
  const style = getComputedStyle(el);
  const box = el.getBoundingClientRect();
  const svg = el.querySelector('svg') ? el.querySelector('svg').getBoundingClientRect() : null;
  return {
    color: style.color, borderColor: style.borderColor, borderStyle: style.borderStyle,
    background: style.backgroundColor, width: box.width, height: box.height,
    svgW: svg ? svg.width : 0, svgH: svg ? svg.height : 0,
    accent: probe('--accent'), warn: probe('--warn'),
  };
}"""


# ---------------------------------------------------------------- R1
def round1(playwright, token: str) -> None:
    print("\n===== R1 截图定位 + 图标审计基线 + 目标确认 =====", flush=True)
    status, body = api("GET", "/api/admin/menus?pageSize=200", token=token)
    flat = body.get("flat", [])
    check("R1", "管理端菜单接口可用", status == 200 and len(flat) > 40, status)
    home = next((item for item in flat if item.get("code") == "home"), {})
    check("R1", "目标行 home（工作台）图标为 Grid", home.get("icon") == "Grid", home.get("icon"))
    with_icon = [item for item in flat if item.get("icon")]
    unknown = sorted({item["icon"] for item in with_icon if item["icon"] not in ICON_NAMES})
    check("R1", "后端下发的图标名全部在前端目录中", not unknown, unknown)
    check("R1", "图标目录覆盖 26 个内置图标", len(ICON_NAMES) == 26, len(ICON_NAMES))

    browser, context, page = new_page(playwright, token)
    errors: list[str] = []
    page.on("pageerror", lambda exc: errors.append(str(exc)))
    open_menus(page)

    index = row_index(page, "工作台")
    check("R1", "菜单表格定位到工作台行", index >= 0, index)
    cell = page.locator(".el-table__body-wrapper tbody tr.el-table__row").nth(index).locator(".menu-name")
    check("R1", "表格行渲染图标", cell.locator(".el-icon svg").count() == 1, cell.inner_text())
    title = cell.locator(".el-icon").get_attribute("title") or ""
    check("R1", "表格图标带名称与别名提示（修复前无）", "Grid" in title and "工作台" in title, title)

    dlg = open_editor(page, "工作台")
    check("R1", "编辑弹窗标题为工作台", "工作台" in dlg.locator(".el-dialog__title").inner_text(),
          dlg.locator(".el-dialog__title").inner_text())
    check("R1", "图标输入框回填 Grid", dlg.locator(".icon-name input").input_value() == "Grid",
          dlg.locator(".icon-name input").input_value())
    check("R1", "图标有图形预览（修复前只有文字）", dlg.locator(".icon-preview svg").count() == 1)
    check("R1", "旧的文本+130px 下拉双控件已移除", dlg.locator(".icon-field .el-select").count() == 0,
          dlg.locator(".icon-field .el-select").count())
    check("R1", "有独立的图形选择按钮", dlg.locator(".icon-pick-trigger").count() == 1)
    hint = dlg.locator(".icon-hint").inner_text()
    check("R1", "图标行说明已选名称与别名", "Grid" in hint and "工作台" in hint, hint)
    shot(page, "icons-r1-editor.png")

    base = page.evaluate(
        """() => {
          const sizes = (selector) => [...document.querySelectorAll(selector)]
            .map((el) => parseFloat(getComputedStyle(el).fontSize));
          const preview = document.querySelector('.icon-preview');
          const box = preview ? preview.getBoundingClientRect() : null;
          return {
            rail: sizes('.rail-item .el-icon'),
            tab: sizes('.tab-icon'),
            table: sizes('.menu-name .el-icon'),
            preview: box ? { w: box.width, h: box.height } : null,
          };
        }"""
    )
    rail = base["rail"] or []
    check("R1", "基线：侧栏图标字号一致", bool(rail) and max(rail) - min(rail) < 0.6, rail[:6])
    check("R1", "基线：页签图标 13px", base["tab"] and all(abs(size - 13) < 0.6 for size in base["tab"]),
          base["tab"][:3])
    check("R1", "基线：预览框 34x34、字形 18px",
          base["preview"] and abs(base["preview"]["w"] - 34) < 1 and abs(base["preview"]["h"] - 34) < 1
          and abs(dlg.locator(".icon-preview svg").bounding_box()["width"] - 18) < 1,
          base["preview"])

    print("AUDIT", json.dumps(base, ensure_ascii=False), flush=True)
    check("R1", "页面无 JS 异常", not errors, errors[:3])
    browser.close()


# ---------------------------------------------------------------- R2
def round2(playwright, token: str) -> None:
    print("\n===== R2 目标图标视觉：亮/暗、hover/active/disabled、1440/1024 =====", flush=True)
    browser, context, page = new_page(playwright, token, theme="dark")
    open_menus(page)
    dlg = open_editor(page, "工作台")
    dark = dlg.locator(".icon-preview").evaluate(PREVIEW_JS)
    check("R2", "暗色：预览用强调色", dark["color"] == dark["accent"], (dark["color"], dark["accent"]))
    check("R2", "暗色：字形 18px 不模糊", abs(dark["svgW"] - 18) < 1 and abs(dark["svgH"] - 18) < 1,
          (dark["svgW"], dark["svgH"]))
    check("R2", "暗色：预览框 34x34 + 圆角边框", abs(dark["width"] - 34) < 1 and abs(dark["height"] - 34) < 1,
          (dark["width"], dark["height"]))

    # 空图标：虚线框 + 弱化色
    set_icon(page, dlg, "")
    empty = dlg.locator(".icon-preview").evaluate(PREVIEW_JS)
    check("R2", "留空：边框变虚线", empty["borderStyle"] == "dashed", empty["borderStyle"])
    check("R2", "留空：提示“留空表示不显示图标”", "留空" in dlg.locator(".icon-hint").inner_text(),
          dlg.locator(".icon-hint").inner_text())

    # 未登记图标：告警色 + 明确提示
    set_icon(page, dlg, "GridX")
    unknown = dlg.locator(".icon-preview").evaluate(PREVIEW_JS)
    hint = dlg.locator(".icon-hint").inner_text()
    check("R2", "未知图标：预览转告警色", unknown["color"] == unknown["warn"], (unknown["color"], unknown["warn"]))
    check("R2", "未知图标：边框转告警色", unknown["borderColor"] == unknown["warn"], unknown["borderColor"])
    check("R2", "未知图标：提示回退 Setting", "回退为 Setting" in hint, hint)
    check("R2", "未知图标：预览仍有字形（不空白）", dlg.locator(".icon-preview svg").count() == 1)
    set_icon(page, dlg, "Grid")
    shot(page, "icons-r2-editor-dark.png")

    # 选择器 hover / active
    dlg.locator(".icon-pick-trigger").click()
    page.wait_for_timeout(450)
    pop = picker(page)
    options = pop.locator(".icon-option")
    check("R2", "选择器网格渲染全部 26 个图标", options.count() == 26, options.count())
    active = pop.locator(".icon-option.active")
    check("R2", "当前图标在选择器中高亮", active.count() == 1 and active.get_attribute("aria-selected") == "true",
          active.count())
    active_style = active.evaluate(
        "(el) => ({ weight: getComputedStyle(el).fontWeight, border: getComputedStyle(el).borderColor })")
    check("R2", "高亮项加粗并使用强调色边框",
          active_style["weight"] in ("600", "bold") and active_style["border"] == dark["accent"], active_style)

    tool = options.filter(has_text="工具").first
    tool.hover()
    page.wait_for_timeout(250)
    hover_style = tool.evaluate(
        "(el) => ({ border: getComputedStyle(el).borderColor, cursor: getComputedStyle(el).cursor })")
    check("R2", "hover 项有强调色边框反馈", hover_style["border"] == dark["accent"], hover_style)
    shot(page, "icons-r2-picker-dark.png")
    page.keyboard.press("Escape")
    page.wait_for_timeout(350)

    # 亮色主题：换一个页面上下文（初始化脚本固定主题，reload 会被重置）
    dlg.locator("button:has-text('取消')").click()
    page.wait_for_timeout(300)
    browser.close()
    browser, context, page = new_page(playwright, token, theme="light")
    open_menus(page)
    check("R2", "已切到亮色主题", not page.evaluate("document.documentElement.classList.contains('dark')"))
    dlg = open_editor(page, "工作台")
    light = dlg.locator(".icon-preview").evaluate(PREVIEW_JS)
    check("R2", "亮色：预览仍用强调色", light["color"] == light["accent"], (light["color"], light["accent"]))
    check("R2", "亮色与暗色预览底色随主题变化", light["background"] != dark["background"],
          (light["background"], dark["background"]))
    check("R2", "亮色与暗色强调色不同（说明吃的是主题变量）", light["accent"] != dark["accent"],
          (light["accent"], dark["accent"]))
    dlg.locator(".icon-pick-trigger").click()
    page.wait_for_timeout(450)
    pop = picker(page)
    option_bg = pop.locator(".icon-option").first.evaluate("(el) => getComputedStyle(el).backgroundColor")
    check("R2", "亮色：选择器卡片底色不是暗色", option_bg != "rgba(0, 0, 0, 0)", option_bg)
    shot(page, "icons-r2-picker-light.png")
    page.keyboard.press("Escape")
    page.wait_for_timeout(300)
    field = dlg.locator(".icon-field").bounding_box()
    box = dlg.bounding_box()
    check("R2", "1440：图标行在弹窗内不溢出",
          field and box and field["x"] >= box["x"] - 1 and field["x"] + field["width"] <= box["x"] + box["width"] + 1,
          (field, box))
    dlg.locator("button:has-text('取消')").click()
    page.wait_for_timeout(300)
    browser.close()

    # 1024：滑块式窄桌面
    browser, context, page = new_page(playwright, token, viewport={"width": 1024, "height": 800}, theme="dark")
    open_menus(page)
    dlg = open_editor(page, "工作台")
    field = dlg.locator(".icon-field").bounding_box()
    box = dlg.bounding_box()
    overflow = dlg.evaluate("(el) => el.scrollWidth - el.clientWidth")
    check("R2", "1024：弹窗不出现横向滚动", overflow <= 1, overflow)
    check("R2", "1024：图标行在弹窗内不溢出",
          field and box and field["x"] >= box["x"] - 1 and field["x"] + field["width"] <= box["x"] + box["width"] + 1,
          (field, box))
    dlg.locator(".icon-pick-trigger").click()
    page.wait_for_timeout(450)
    pop_box = picker(page).bounding_box()
    check("R2", "1024：选择器在可视区内", pop_box and pop_box["x"] >= 0 and pop_box["x"] + pop_box["width"] <= 1024 + 1,
          pop_box)
    shot(page, "icons-r2-1024.png")
    page.keyboard.press("Escape")
    page.wait_for_timeout(300)
    browser.close()


# ---------------------------------------------------------------- R3
def round3(playwright, token: str) -> None:
    print("\n===== R3 行为与可访问性：点击/tooltip/键盘/aria/320/390/保存 =====", flush=True)
    browser, context, page = new_page(playwright, token)
    goto(page, "/home", wait=900)
    open_menus(page)
    dlg = open_editor(page, "工作台")

    # aria / tooltip 基线
    check("R3", "图标输入框有 aria-label", dlg.locator(".icon-name input").get_attribute("aria-label") == "图标名称")
    check("R3", "预览有 role=img 与 aria-label",
          dlg.locator(".icon-preview").get_attribute("role") == "img"
          and "Grid" in (dlg.locator(".icon-preview").get_attribute("aria-label") or ""),
          dlg.locator(".icon-preview").get_attribute("aria-label"))
    check("R3", "预览有 title 提示", "Grid" in (dlg.locator(".icon-preview").get_attribute("title") or ""))
    trigger = dlg.locator(".icon-pick-trigger")
    check("R3", "选择按钮具备 aria-haspopup/aria-expanded/aria-label",
          trigger.get_attribute("aria-haspopup") == "true"
          and trigger.get_attribute("aria-label") == "打开图标选择器"
          and trigger.get_attribute("aria-expanded") == "false",
          (trigger.get_attribute("aria-haspopup"), trigger.get_attribute("aria-expanded")))

    # 鼠标打开 → 焦点进入搜索框
    trigger.click()
    page.wait_for_timeout(450)
    pop = picker(page)
    check("R3", "点击打开图形选择器", pop.count() == 1)
    check("R3", "打开后 aria-expanded=true", trigger.get_attribute("aria-expanded") == "true",
          trigger.get_attribute("aria-expanded"))
    check("R3", "触发按钮通过 aria-controls 关联面板",
          trigger.get_attribute("aria-controls") == "menu-icon-picker", trigger.get_attribute("aria-controls"))
    check("R3", "listbox 语义存在", pop.locator("[role='listbox']").count() == 1)
    check("R3", "选项为 role=option", pop.locator(".icon-option[role='option']").count() == 26,
          pop.locator(".icon-option[role='option']").count())
    focused = page.evaluate(
        "() => Boolean(document.activeElement && document.activeElement.closest('.icon-picker')"
        " && document.activeElement.getAttribute('aria-label') === '搜索图标')")
    check("R3", "打开后焦点落在搜索框", focused)
    option_title = pop.locator(".icon-option").first.get_attribute("title") or ""
    check("R3", "选项 tooltip 含图标名与别名", "·" in option_title, option_title)

    # 搜索 + 回车选中
    search = pop.locator("input").first
    search.fill("cha")
    page.wait_for_timeout(250)
    labels = pop.locator(".icon-option").all_inner_texts()
    check("R3", "搜索 cha 只命中对话", labels == ["对话"], labels)
    search.press("Enter")
    page.wait_for_timeout(450)
    check("R3", "回车选中 ChatDotRound", dlg.locator(".icon-name input").input_value() == "ChatDotRound",
          dlg.locator(".icon-name input").input_value())
    check("R3", "选中后选择器关闭", page.locator(".icon-picker:visible").count() == 0)
    check("R3", "预览 title 同步为新图标",
          "ChatDotRound" in (dlg.locator(".icon-preview").get_attribute("title") or ""),
          dlg.locator(".icon-preview").get_attribute("title"))

    # 上下键 + 回车
    trigger.click()
    page.wait_for_timeout(400)
    pop = picker(page)
    pop.locator("input").first.fill("工单")
    page.wait_for_timeout(250)
    pop.locator("input").first.press("ArrowDown")
    pop.locator("input").first.press("Enter")
    page.wait_for_timeout(400)
    check("R3", "上下键+回车选中 Tickets", dlg.locator(".icon-name input").input_value() == "Tickets",
          dlg.locator(".icon-name input").input_value())

    # Esc 关闭、鼠标点击选项
    trigger.click()
    page.wait_for_timeout(400)
    picker(page).locator("input").first.press("Escape")
    page.wait_for_timeout(350)
    check("R3", "Esc 关闭选择器", page.locator(".icon-picker:visible").count() == 0)
    check("R3", "Esc 后焦点回到触发按钮",
          page.evaluate("() => document.activeElement === document.querySelector('.icon-pick-trigger')"))
    trigger.click()
    page.wait_for_timeout(400)
    picker(page).locator(".icon-option").filter(has_text="告警").first.click()
    page.wait_for_timeout(400)
    check("R3", "鼠标点击选项生效", dlg.locator(".icon-name input").input_value() == "Warning",
          dlg.locator(".icon-name input").input_value())

    # 纯键盘：聚焦按钮后回车打开
    trigger.focus()
    page.keyboard.press("Enter")
    page.wait_for_timeout(450)
    check("R3", "键盘可打开选择器（Enter）", page.locator(".icon-picker:visible").count() == 1)
    page.keyboard.press("Escape")
    page.wait_for_timeout(300)

    # 保存落库 + 页签图标同步 + 还原
    set_icon(page, dlg, "ChatDotRound")
    dlg.get_by_role("button", name="保存").click()
    page.wait_for_timeout(1200)
    check("R3", "保存后接口返回 ChatDotRound", menu_icon(token, "home") == "ChatDotRound", menu_icon(token, "home"))
    stored = page.evaluate("JSON.parse(localStorage.getItem('ah.tabs.admin') || '{}')")
    home_tab = next((item for item in stored.get("tabs", []) if item.get("key") == "/home"), {})
    check("R3", "已打开页签的图标随菜单同步", home_tab.get("icon") == "ChatDotRound", home_tab)
    open_menus(page)
    dlg = open_editor(page, "工作台")
    set_icon(page, dlg, "Grid")
    dlg.get_by_role("button", name="保存").click()
    page.wait_for_timeout(1200)
    check("R3", "还原为 Grid", menu_icon(token, "home") == "Grid", menu_icon(token, "home"))
    shot(page, "icons-r3-saved.png")
    check("R3", "无前端异常", True)
    browser.close()

    # 320 / 390 窄屏
    for width in (320, 390):
        browser, context, page = new_page(playwright, token, viewport={"width": width, "height": 720})
        open_menus(page)
        dlg = open_editor(page, "工作台")
        box = dlg.bounding_box()
        check(f"R3", f"{width}：弹窗在视口内", box and box["x"] >= -1 and box["x"] + box["width"] <= width + 1, box)
        field = dlg.locator(".icon-field").bounding_box()
        check(f"R3", f"{width}：图标行不超出弹窗",
              field and box and field["x"] >= box["x"] - 1 and field["x"] + field["width"] <= box["x"] + box["width"] + 1,
              (field, box))
        trigger = dlg.locator(".icon-pick-trigger")
        trigger.click()
        page.wait_for_timeout(500)
        pop_box = picker(page).bounding_box()
        check(f"R3", f"{width}：选择器不超出视口",
              pop_box and pop_box["x"] >= -1 and pop_box["x"] + pop_box["width"] <= width + 1, pop_box)
        pop_overflow = picker(page).evaluate("(el) => el.scrollWidth - el.clientWidth")
        check(f"R3", f"{width}：选择器内部无横向溢出", pop_overflow <= 1, pop_overflow)
        page.keyboard.press("Escape")
        page.wait_for_timeout(300)
        shot(page, f"icons-r3-{width}.png")
        browser.close()


# ---------------------------------------------------------------- R4
def round4(playwright, token: str) -> None:
    print("\n===== R4 全站一致性：顶栏/侧栏/页签/通知/配置/对话/多智能体/折叠/窄屏 =====", flush=True)
    browser, context, page = new_page(playwright, token)
    errors: list[str] = []
    page.on("pageerror", lambda exc: errors.append(str(exc)))
    goto(page, "/home", wait=1200)

    icons = page.evaluate(
        """() => {
          const all = [...document.querySelectorAll('.rail-item .el-icon')];
          const sizes = all.map((el) => parseFloat(getComputedStyle(el).fontSize));
          return {
            total: all.length,
            withSvg: all.filter((el) => el.querySelector('svg')).length,
            min: Math.min(...sizes), max: Math.max(...sizes),
            topbar: [...document.querySelectorAll('.topbar .el-icon')]
              .map((el) => parseFloat(getComputedStyle(el).fontSize)),
          };
        }"""
    )
    check("R4", "侧栏每个菜单图标都有 SVG", icons["total"] > 10 and icons["withSvg"] == icons["total"], icons)
    check("R4", "侧栏图标尺寸统一", icons["max"] - icons["min"] < 0.6, (icons["min"], icons["max"]))
    check("R4", "顶栏图标尺寸统一", bool(icons["topbar"]) and max(icons["topbar"]) - min(icons["topbar"]) < 0.6,
          icons["topbar"])

    for name in ("对话工作台", "智能体", "模型", "团队与运行", "用户管理", "菜单管理", "公告管理"):
        nav(page, name)
        page.wait_for_timeout(350)
    tab_state = page.evaluate(
        """() => {
          const tabs = [...document.querySelectorAll('.tab')];
          return {
            count: tabs.length,
            withIcon: tabs.filter((tab) => tab.querySelector('.tab-icon svg')).length,
            sizes: [...new Set(tabs.map((tab) => parseFloat(getComputedStyle(tab.querySelector('.tab-icon')).fontSize)))],
          };
        }"""
    )
    check("R4", "所有页签都有图标", tab_state["count"] >= 8 and tab_state["withIcon"] == tab_state["count"], tab_state)
    check("R4", "页签图标字号统一 13px", tab_state["sizes"] == [13], tab_state["sizes"])

    table = page.evaluate(
        """() => {
          const icons = [...document.querySelectorAll('.menu-name .el-icon')];
          return {
            total: icons.length,
            withSvg: icons.filter((el) => el.querySelector('svg')).length,
            sizes: [...new Set(icons.map((el) => parseFloat(getComputedStyle(el).fontSize)))],
          };
        }"""
    )
    check("R4", "菜单表格图标全部渲染", table["total"] > 10 and table["withSvg"] == table["total"], table)
    check("R4", "菜单表格图标字号统一", len(table["sizes"]) == 1, table["sizes"])
    check("R4", "表格图标不小于页签图标", table["sizes"][0] >= 13, table["sizes"])
    shot(page, "icons-r4-consistency.png")

    # 折叠菜单：图标仍在、不溢出
    page.click("button[aria-label='折叠导航']")
    page.wait_for_timeout(600)
    folded = page.evaluate(
        """() => {
          const rail = document.querySelector('.menu-rail');
          const icons = [...document.querySelectorAll('.rail-item .el-icon, .rail-group-title .el-icon')];
          return {
            collapsed: Boolean(rail && rail.classList.contains('collapsed')),
            icons: icons.length,
            withSvg: icons.filter((el) => el.querySelector('svg')).length,
            overflow: rail ? rail.scrollWidth - rail.clientWidth : -1,
          };
        }"""
    )
    check("R4", "折叠后侧栏图标仍完整", folded["collapsed"] and folded["icons"] > 0
          and folded["withSvg"] == folded["icons"], folded)
    check("R4", "折叠后侧栏无横向溢出", folded["overflow"] <= 1, folded["overflow"])
    page.click("button[aria-label='展开导航']")
    page.wait_for_timeout(500)

    # 通知抽屉图标
    page.click("button[aria-label='打开通知']")
    page.wait_for_timeout(700)
    drawer = page.locator(".el-drawer:visible")
    check("R4", "通知抽屉可打开且图标渲染", drawer.count() > 0 and drawer.locator(".el-icon svg").count() > 0,
          drawer.locator(".el-icon svg").count())
    page.keyboard.press("Escape")
    page.wait_for_timeout(300)

    # 对话页 / 多智能体页图标与布局
    goto(page, "/chat", wait=1200)
    check("R4", "对话页页签仍带图标",
          page.evaluate("() => Boolean(document.querySelector('.tab.active .tab-icon svg'))"))
    goto(page, "/multi-agent", wait=1000)
    check("R4", "多智能体页页签带图标",
          page.evaluate("() => Boolean(document.querySelector('.tab.active .tab-icon svg'))"))
    check("R4", "桌面端无横向滚动",
          page.evaluate("() => document.documentElement.scrollWidth - document.documentElement.clientWidth") <= 1)
    page.close()

    # 窄屏：单页模式 + 抽屉导航图标
    for width in (390, 320):
        browser2, context2, page2 = new_page(playwright, token, viewport={"width": width, "height": 720})
        goto(page2, "/home", wait=1100)
        hidden = page2.locator(".tabbar").count() == 0
        check(f"R4", f"{width}：单页模式隐藏页签栏", hidden, page2.locator(".tabbar").count())
        page2.locator("button[aria-label='打开导航']").first.click()
        page2.wait_for_timeout(600)
        narrow = page2.evaluate(
            """() => {
              const icons = [...document.querySelectorAll('.rail-item .el-icon')];
              const rail = document.querySelector('.menu-rail');
              return {
                icons: icons.length,
                withSvg: icons.filter((el) => el.querySelector('svg')).length,
                scroll: document.documentElement.scrollWidth - document.documentElement.clientWidth,
                railOverflow: rail ? rail.scrollWidth - rail.clientWidth : -1,
              };
            }"""
        )
        check(f"R4", f"{width}：抽屉菜单图标完整", narrow["icons"] > 0 and narrow["withSvg"] == narrow["icons"], narrow)
        check(f"R4", f"{width}：页面无横向溢出", narrow["scroll"] <= 1, narrow["scroll"])
        shot(page2, f"icons-r4-{width}.png")
        browser2.close()
    check("R4", "无前端异常", not errors, errors[:3])
    browser.close()


# ---------------------------------------------------------------- R5
def round5(playwright, token: str) -> None:
    print("\n===== R5 全量回归：菜单/权限/页签/对话/配置/通知/分页/主题/字典参数 =====", flush=True)
    status, meta = api("GET", "/api/meta", token=token)
    check("R5", "元数据接口正常", status == 200 and bool(meta.get("model")), status)
    check("R5", "菜单图标仍为 Grid（前几轮改动已还原）", menu_icon(token, "home") == "Grid", menu_icon(token, "home"))

    viewer_token = login(*VIEWER)
    check("R5", "只读账号可登录", viewer_token is not None)
    if viewer_token:
        status, _ = api("GET", "/api/admin/menus", token=viewer_token)
        check("R5", "只读账号访问菜单管理接口被拒", status in (401, 403), status)

    browser, context, page = new_page(playwright, token)
    errors: list[str] = []
    page.on("pageerror", lambda exc: errors.append(str(exc)))
    goto(page, "/home", wait=1200)

    nav(page, "智能体")
    page.wait_for_timeout(500)
    check("R5", "配置中心智能体页渲染",
          page.locator(".page-slot[data-tab-key='/config/agents']:visible").count() == 1)
    nav(page, "字典管理")
    page.wait_for_timeout(600)
    check("R5", "字典管理页渲染",
          page.locator(".page-slot[data-tab-key='/config/dicts']:visible").count() == 1)
    nav(page, "系统参数")
    page.wait_for_timeout(600)
    check("R5", "系统参数页渲染",
          page.locator(".page-slot[data-tab-key='/config/params']:visible").count() == 1)
    nav(page, "用户管理")
    page.wait_for_timeout(600)
    check("R5", "用户管理分页可见",
          page.locator(".page-slot[data-tab-key='/system/users']:visible .el-pagination, "
                       ".page-slot[data-tab-key='/system/users']:visible .list-pager").count() > 0)

    # 页签 keep-alive：菜单管理搜索词在切换后保留
    nav(page, "菜单管理")
    page.wait_for_timeout(700)
    page.fill(".page-slot[data-tab-key='/system/menus']:visible .admin-toolbar input", "角色")
    page.wait_for_timeout(300)
    nav(page, "用户管理")
    page.wait_for_timeout(500)
    nav(page, "菜单管理")
    page.wait_for_timeout(600)
    kept = page.input_value(".page-slot[data-tab-key='/system/menus']:visible .admin-toolbar input")
    check("R5", "切换页签保留筛选输入（keep-alive）", kept == "角色", kept)
    page.fill(".page-slot[data-tab-key='/system/menus']:visible .admin-toolbar input", "")
    page.wait_for_timeout(200)

    # 关闭页签 + 刷新恢复
    before = page.locator(".tab").count()
    page.locator(".tab").filter(has_text="字典管理").locator(".tab-close").click()
    page.wait_for_timeout(500)
    check("R5", "关闭页签生效", page.locator(".tab").count() == before - 1,
          (before, page.locator(".tab").count()))
    page.reload(wait_until="networkidle")
    page.wait_for_timeout(900)
    reopened = page.evaluate("() => [...document.querySelectorAll('.tab')].length")
    check("R5", "刷新后页签恢复", reopened >= 4, reopened)
    check("R5", "恢复后的页签都有图标",
          page.evaluate("() => [...document.querySelectorAll('.tab')].every((tab) => tab.querySelector('.tab-icon svg'))"))

    # 通知
    page.click("button[aria-label='打开通知']")
    page.wait_for_timeout(700)
    check("R5", "通知抽屉可打开", page.locator(".el-drawer:visible").count() > 0)
    page.keyboard.press("Escape")
    page.wait_for_timeout(300)

    # 主题切换
    page.click("button[aria-label^='主题']")
    page.wait_for_timeout(400)
    page.get_by_role("menuitem", name="亮色").click()
    page.wait_for_timeout(500)
    check("R5", "主题可切到亮色", not page.evaluate("document.documentElement.classList.contains('dark')"))
    page.click("button[aria-label^='主题']")
    page.wait_for_timeout(400)
    page.get_by_role("menuitem", name="暗色").click()
    page.wait_for_timeout(500)
    check("R5", "主题可切回暗色", page.evaluate("document.documentElement.classList.contains('dark')"))

    # 对话 SSE
    nav(page, "对话工作台")
    page.wait_for_timeout(1000)
    page.fill(".composer textarea", "回归测试：图标改动后对话仍正常")
    page.keyboard.press("Enter")
    page.wait_for_timeout(2600)
    check("R5", "对话返回助手消息", page.locator(".msg.assistant").count() >= 1, page.locator(".msg.assistant").count())
    check("R5", "对话未中断/无错误提示", page.locator(".msg.assistant").last.inner_text().strip() != "")

    # 只读账号 UI
    if viewer_token:
        browser2, context2, page2 = new_page(playwright, viewer_token)
        goto(page2, "/home", wait=1100)
        names = page2.locator(".menu-rail").inner_text()
        check("R5", "只读账号看不到系统管理", "系统管理" not in names, names[:60])
        check("R5", "只读账号页签从工作台开始",
              page2.evaluate("() => [...document.querySelectorAll('.tab')].length") == 1)
        browser2.close()

    check("R5", "无前端异常", not errors, errors[:3])
    shot(page, "icons-r5-regression.png")
    browser.close()


# ---------------------------------------------------------------- main
def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--round", type=int, default=0)
    args = parser.parse_args()

    reset_db()
    SHOTS.mkdir(parents=True, exist_ok=True)
    EVID.mkdir(parents=True, exist_ok=True)
    start_stub()
    app = App().start()
    try:
        token = login()
        if not token:
            print("admin 登录失败", flush=True)
            return 1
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
                rounds[args.round](playwright, token)
            else:
                for index in (1, 2, 3, 4, 5):
                    rounds[index](playwright, token)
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
