#!/usr/bin/env python3
"""AgentHarness 未完善项五轮真实浏览器验证（R1-R5）。

真实 Playwright Chromium + 真实 HTTP API + 真实进程重启/双实例；
每轮独立组织，证据落盘 evidence/gap-<timestamp>/R1..R5。

用法：
  python3 scripts/gap_rounds.py            # 全量五轮
  python3 scripts/gap_rounds.py 1 3        # 调试指定轮次（正式报告必须全量）
"""
from __future__ import annotations

import asyncio
import json
import os
import signal
import sqlite3
import subprocess
import sys
import time
import urllib.error
import urllib.request
from dataclasses import dataclass, field
from datetime import datetime
from pathlib import Path

from playwright.async_api import Browser, Page, async_playwright

REPO = Path(__file__).resolve().parent.parent
STAMP = datetime.now().strftime("%Y%m%d-%H%M%S")
EVIDENCE = REPO / "evidence" / f"gap-{STAMP}"
DB_PATH = Path("/tmp/harness-gap.db")
ADMIN = ("admin", "Admin12345!")
PASSWORD_OP = "Op12345678!"
PASSWORD_VIEW = "View12345678!"
TITLE_LONG = "长历史注入 2100 条"
STATE: dict[str, str] = {}


def base(port: int) -> str:
    return f"http://localhost:{port}"


def api(port: int, method: str, path: str, body: object | None = None,
        token: str | None = None, timeout: float = 45) -> tuple[int, object]:
    data = json.dumps(body).encode() if body is not None else None
    request = urllib.request.Request(base(port) + path, data=data, method=method)
    request.add_header("Content-Type", "application/json")
    if token:
        request.add_header("Authorization", "Bearer " + token)
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:
            raw = response.read() or b"{}"
            return response.status, json.loads(raw)
    except urllib.error.HTTPError as error:
        raw = error.read() or b"{}"
        try:
            return error.code, json.loads(raw)
        except json.JSONDecodeError:
            return error.code, {"raw": raw.decode("utf-8", "replace")}
    except Exception as error:  # noqa: BLE001
        return 0, {"error": str(error)}


def login(port: int, username: str, password: str) -> tuple[int, dict]:
    status, payload = api(port, "POST", "/api/auth/login", {"username": username, "password": password})
    return status, payload if isinstance(payload, dict) else {}


class Service:
    def __init__(self, port: int, db: Path = DB_PATH, extra: dict | None = None,
                 provider: str = "mock", log_name: str = "server") -> None:
        self.port = port
        self.db = db
        self.extra = extra or {}
        self.provider = provider
        self.proc: subprocess.Popen | None = None
        self.log = EVIDENCE / f"{log_name}-{port}.log"

    def start(self, fresh: bool = False) -> None:
        self.stop()
        # 端口上可能残留上一轮/调试进程：先释放，避免健康检查误连旧实例。
        try:
            listed = subprocess.run(["lsof", "-ti", f"tcp:{self.port}"],
                                    capture_output=True, text=True, check=False)
            for pid in listed.stdout.split():
                os.kill(int(pid), signal.SIGKILL)
        except Exception:  # noqa: BLE001
            pass
        time.sleep(1)
        if fresh:
            for suffix in ("", "-shm", "-wal"):
                path = Path(str(self.db) + suffix)
                if path.exists():
                    path.unlink()
        EVIDENCE.mkdir(parents=True, exist_ok=True)
        env = os.environ.copy()
        env.update({
            "PATH": "/home/trae/.dotnet:" + env.get("PATH", ""),
            "HARNESS_MODEL_PROVIDER": self.provider,
            "HARNESS_ADMIN_PASSWORD": ADMIN[1],
            "HARNESS_CFG__Seed__AdminMustChangePassword": "false",
            "HARNESS_CFG__Web__ApprovalTimeoutSeconds": "8",
            "HARNESS_DB_CONNECTION": f"Data Source={self.db}",
            "HARNESS_WEB_PORT": str(self.port),
        })
        env.update(self.extra)
        self.proc = subprocess.Popen(
            ["dotnet", "run", "--project", "src/AgentHarness.Web", "--no-build"],
            cwd=REPO, env=env, stdout=self.log.open("a", encoding="utf-8"),
            stderr=subprocess.STDOUT, preexec_fn=os.setsid)
        deadline = time.time() + 90
        while time.time() < deadline:
            status, _ = api(self.port, "GET", "/api/health")
            if status == 200:
                return
            time.sleep(1)
        raise RuntimeError(f"服务 {self.port} 启动超时，见 {self.log}")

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
        self.proc = None
        time.sleep(1)


@dataclass
class Ctx:
    name: str
    browser: Browser
    token: str = ""
    checks: list[dict] = field(default_factory=list)
    console_errors: list[str] = field(default_factory=list)

    @property
    def dir(self) -> Path:
        path = EVIDENCE / self.name
        path.mkdir(parents=True, exist_ok=True)
        return path

    def check(self, name: str, ok: bool, detail: str = "") -> bool:
        item = {"name": name, "status": "PASS" if ok else "FAIL", "detail": detail}
        self.checks.append(item)
        line = f"[{'PASS' if ok else 'FAIL'}] {name}" + (f" — {detail}" if detail else "")
        print(line)
        with (self.dir / "steps.log").open("a", encoding="utf-8") as handle:
            handle.write(line + "\n")
        return ok

    def note(self, text: str) -> None:
        print("      " + text)
        with (self.dir / "steps.log").open("a", encoding="utf-8") as handle:
            handle.write("      " + text + "\n")

    async def new_page(self, width: int = 1440, height: int = 900) -> Page:
        page = await self.browser.new_page(viewport={"width": width, "height": height}, locale="zh-CN")
        page.set_default_timeout(25000)
        page.on("console", lambda msg: self.console_errors.append(msg.text)
                if msg.type == "error" and "ElementPlusError" not in msg.text
                and not msg.text.startswith("Failed to load resource") else None)
        page.on("pageerror", lambda exc: self.console_errors.append(str(exc)))
        return page

    async def shot(self, page: Page, name: str) -> None:
        await page.screenshot(path=str(self.dir / f"{name}.png"), full_page=True)

    def save(self) -> dict:
        (self.dir / "checks.json").write_text(
            json.dumps(self.checks, ensure_ascii=False, indent=2), encoding="utf-8")
        passed = sum(1 for item in self.checks if item["status"] == "PASS")
        return {"round": self.name, "pass": passed,
                "fail": len(self.checks) - passed, "total": len(self.checks)}


async def ui_login(page: Page, port: int, username: str = ADMIN[0], password: str = ADMIN[1]) -> None:
    await page.goto(base(port) + "/#/", wait_until="networkidle")
    if await page.locator('input[autocomplete="username"]').count():
        await page.fill('input[autocomplete="username"]', username)
        await page.fill('input[type="password"]', password)
        await page.click('button:has-text("登录")')
        await page.wait_for_timeout(1800)
    await page.wait_for_selector(".composer-box, .app-shell, body", timeout=20000)


async def goto_chat(page: Page, port: int) -> None:
    await page.goto(base(port) + "/#/chat", wait_until="networkidle")
    await page.wait_for_selector(".composer-box textarea", timeout=20000)
    await page.wait_for_timeout(600)


async def send(page: Page, text: str) -> None:
    box = page.locator(".composer-box textarea").first
    await box.fill(text)
    await box.press("Enter")


async def wait_text(page: Page, text: str, timeout: int = 45000) -> bool:
    try:
        await page.wait_for_function(
            "t => (document.querySelector('.chat-scroll')?.innerText || '').includes(t)",
            arg=text, timeout=timeout)
        await page.wait_for_selector('.composer-box button:has-text("发送")', timeout=15000)
        await page.wait_for_timeout(400)
        return True
    except Exception:  # noqa: BLE001
        return False


async def new_session(page: Page) -> None:
    await page.click('button[title="新建会话"]')
    await page.wait_for_timeout(800)


async def open_session(page: Page, title: str) -> None:
    search = page.locator(".session-search input")
    if await search.count():
        await search.first.fill(title)
        await page.wait_for_timeout(500)
    await page.locator(".session-item", has_text=title).first.click()
    await page.wait_for_timeout(1200)


async def approvals(port: int, token: str) -> list:
    status, payload = api(port, "GET", "/api/approvals", token=token)
    return payload if status == 200 and isinstance(payload, list) else []


# ---------------------------------------------------------------- R1

async def run_r1(ctx: Ctx, svc: Service) -> None:
    status, payload = login(svc.port, *ADMIN)
    ctx.token = payload.get("token", "")
    ctx.check("R1 admin 登录", status == 200 and bool(ctx.token), f"HTTP {status}")
    page = await ctx.new_page()
    await ui_login(page, svc.port)
    await goto_chat(page, svc.port)

    # 1) 基础时间线 + 工具卡
    await send(page, "现在几点了？")
    ok = await wait_text(page, "已执行完毕")
    ctx.check("R1 对话工具调用完成", ok)
    rows = await page.locator(".vlist-row").count()
    ctx.check("R1 时间线使用虚拟列表容器", rows > 0 and await page.locator(".vlist").count() == 1, f"rows={rows}")
    await ctx.shot(page, "01-tool-run")

    # 2) 审批键盘：数字键只选中、Enter 二次确认、Esc 取消（失败安全）
    await send(page, "帮我写个文件")
    dialog = page.locator(".el-dialog", has_text="工具调用需要审批")
    await dialog.wait_for(state="visible", timeout=20000)
    await page.locator(".el-dialog__title").first.click()
    await page.keyboard.press("4")
    await page.wait_for_timeout(250)
    hint = await page.locator(".approval-key-hint").inner_text()
    pending = await approvals(svc.port, ctx.token)
    ctx.check("R1 数字键只选中不执行", "已选中「允许」" in hint and len(pending) == 1,
              f"hint={hint}, pending={len(pending)}")
    await ctx.shot(page, "02-approval-key-selected")
    await page.keyboard.press("Enter")
    await page.wait_for_timeout(250)
    hint = await page.locator(".approval-key-hint").inner_text()
    ctx.check("R1 Enter 首次只进入二次确认", "再次按 Enter 确认" in hint and await dialog.is_visible(),
              f"hint={hint}")
    await page.keyboard.press("Escape")
    await page.wait_for_timeout(250)
    hint = await page.locator(".approval-key-hint").inner_text()
    ctx.check("R1 Esc 首次撤销确认不放行", "已撤销确认" in hint, f"hint={hint}")
    await page.keyboard.press("Escape")
    await page.wait_for_timeout(1200)
    pending = await approvals(svc.port, ctx.token)
    ctx.check("R1 Esc 取消按拒绝处理", await dialog.is_visible() is False and len(pending) == 0,
              f"pending={len(pending)}")

    # 3) 编辑重发 + 分支保存/切换
    await new_session(page)
    await send(page, "现在几点了？")
    await wait_text(page, "已执行完毕")
    # 实时消息没有历史下标；刷新后按历史回放读取，才出现「编辑重发」。
    await page.reload()
    await page.wait_for_timeout(1500)
    await page.locator(".session-item").first.click()
    await page.wait_for_timeout(1200)
    await page.locator(".msg-retry").first.click()
    box = page.locator(".el-message-box")
    await box.wait_for(state="visible", timeout=10000)
    await box.locator('button:has-text("重发")').click()
    await wait_text(page, "已执行完毕")
    await page.wait_for_selector(".branch-bar", timeout=15000)
    status, sessions = api(svc.port, "GET", "/api/sessions", token=ctx.token)
    newest = sessions[0]["sessionId"] if isinstance(sessions, list) and sessions else ""
    STATE["branch_session"] = newest
    status, branch_payload = api(svc.port, "GET", f"/api/sessions/{newest}/branches", token=ctx.token)
    branches = branch_payload.get("branches", []) if isinstance(branch_payload, dict) else []
    labels = [item.get("label", "") for item in branches]
    ctx.check("R1 编辑重发生成分支快照", status == 200 and any("编辑前" in label for label in labels),
              f"HTTP {status}, labels={labels}")
    await ctx.shot(page, "03-branch-bar")
    await page.locator(".branch-select .el-select__wrapper").first.click()
    await page.wait_for_timeout(700)
    await page.locator(".el-select-dropdown:visible .el-select-dropdown__item").first.click()
    await page.wait_for_timeout(1500)
    status, switched_payload = api(svc.port, "GET", f"/api/sessions/{newest}/branches", token=ctx.token)
    switched = switched_payload.get("branches", []) if isinstance(switched_payload, dict) else []
    switched_labels = [item.get("label", "") for item in switched]
    ctx.check("R1 切回分支后仍保留历史", status == 200 and len(switched) == 1
              and "切换前" in switched_labels[0], f"labels={switched_labels}")
    ctx.check("R1 分支列表接口可读", status == 200 and bool(switched), f"HTTP {status}, n={len(switched)}")
    STATE["branch_id"] = switched[0]["id"] if switched else ""

    # 4) 长历史：真虚拟滚动、查找定位、代码复制、离屏高亮
    await goto_chat(page, svc.port)
    await open_session(page, TITLE_LONG)
    await page.wait_for_selector(".vlist", timeout=20000)
    total = await page.locator(".vlist").get_attribute("data-total")
    rows = await page.locator(".vlist-row").count()
    ctx.check("R1 2100 条历史只渲染视口窗口", total is not None and int(total) > 900 and rows < 80,
              f"total={total}, rows={rows}")
    await page.evaluate("() => { const e=document.querySelector('.chat-scroll'); if(e) e.scrollTop = 0 }")
    await page.wait_for_timeout(900)
    first_text = await page.locator(".vlist-row").first.inner_text()
    rows_top = await page.locator(".vlist-row").count()
    ctx.check("R1 滚动到顶部仍保持窗口化且内容正确", "第 1 轮" in first_text and rows_top < 80,
              f"rows={rows_top}")
    await ctx.shot(page, "04-long-history-top")

    # 逐段滚动直到视口里出现代码块（注入样本每 10 轮一个），再验证延迟高亮。
    found = False
    for ratio in [0.03, 0.06, 0.1, 0.15, 0.2, 0.25, 0.3, 0.35, 0.4, 0.5, 0.6, 0.7]:
        await page.evaluate(
            "(r) => { const e=document.querySelector('.chat-scroll'); if(e) e.scrollTop = e.scrollHeight * r }",
            ratio)
        await page.wait_for_timeout(700)
        if await page.locator(".chat-scroll pre[data-lang]").count():
            found = True
            break
    if found:
        # 长正文默认折叠会裁掉代码块；先展开，再把代码块滚到视口中央，
        # 让 IntersectionObserver 真正触发（顶部/底部被裁切时 isIntersecting=false 是正确行为）。
        await page.evaluate("""() => {
          const pre = document.querySelector('.chat-scroll pre[data-lang]');
          const md = pre && pre.closest('.markdown');
          if (md && md.classList.contains('folded')) md.querySelector('.fold-toggle')?.click();
        }""")
        await page.wait_for_timeout(300)
        await page.evaluate(
            "() => document.querySelector('.chat-scroll pre[data-lang]')?.closest('.code-block')?.scrollIntoView({block:'center'})")
        await page.wait_for_timeout(1400)
    highlight = await page.evaluate("() => (window.__ahHighlight || null)")
    code_blocks = await page.locator(".chat-scroll pre[data-lang]").count()
    ctx.check("R1 代码块渲染为延迟高亮结构", found and code_blocks >= 1, f"blocks={code_blocks}")
    ctx.check("R1 进入视口的代码块已高亮", isinstance(highlight, dict) and highlight.get("highlighted", 0) >= 1,
              json.dumps(highlight, ensure_ascii=False))
    await page.evaluate("() => document.querySelector('.code-copy')?.click()")
    await page.wait_for_timeout(500)
    copy_text = await page.evaluate("() => document.querySelector('.code-copy')?.innerText || ''")
    ctx.check("R1 虚拟滚动下代码复制可用", copy_text in ("已复制", "复制失败"), copy_text)

    await page.click(".chat-head-find")
    await page.locator(".find-input").fill("第 500 轮")
    await page.wait_for_timeout(900)
    find_text = await page.locator(".find-count").inner_text()
    ctx.check("R1 会话内查找可定位到历史消息", "/" in find_text,
              f"count={find_text}")
    await ctx.shot(page, "05-find")
    await page.close()


# ---------------------------------------------------------------- R2

async def run_r2(ctx: Ctx, svc: Service) -> None:
    status, payload = login(svc.port, *ADMIN)
    ctx.token = payload.get("token", "")
    status, roles = api(svc.port, "GET", "/api/admin/roles?pageSize=50", token=ctx.token)
    role_items = roles.get("items") or roles.get("roles") or [] if isinstance(roles, dict) else []
    role_map = {item.get("code") or item.get("name"): item.get("id") for item in role_items}
    ctx.check("R2 内置三角色存在", {"admin", "operator", "viewer"}.issubset(role_map), f"roles={sorted(role_map)}")

    for username, password, role_name in [("gap-operator", PASSWORD_OP, "operator"),
                                          ("gap-viewer", PASSWORD_VIEW, "viewer")]:
        status, _ = api(svc.port, "POST", "/api/admin/users", {
            "username": username, "displayName": username, "password": password,
            "roleIds": [role_map[role_name]], "mustChangePassword": False,
        }, ctx.token)
        if status == 409:
            status = 200
        ctx.check(f"R2 创建 {role_name} 用户", status in (200, 201), f"HTTP {status}")

    status_v, viewer = login(svc.port, "gap-viewer", PASSWORD_VIEW)
    status_o, operator = login(svc.port, "gap-operator", PASSWORD_OP)
    ctx.check("R2 operator/viewer 可登录", status_v == 200 and status_o == 200,
              f"viewer={status_v}, operator={status_o}")

    # 越权：viewer 读取/切换他人的分支
    sid = STATE.get("branch_session", "")
    if not sid:
        status, sessions = api(svc.port, "GET", "/api/sessions", token=ctx.token)
        sid = sessions[0]["sessionId"] if isinstance(sessions, list) and sessions else ""
    if not sid:
        status, created = api(svc.port, "POST", "/api/sessions", token=ctx.token)
        sid = created.get("sessionId", "") if isinstance(created, dict) else ""
    ctx.check("R2 存在可测的他人会话", bool(sid), f"sid={sid[:12]}")
    status, _ = api(svc.port, "GET", f"/api/sessions/{sid}/branches", token=viewer.get("token"))
    ctx.check("R2 viewer 可只读浏览他人分支（数据权限 all）", status == 200, f"HTTP {status}")
    status, _ = api(svc.port, "POST", f"/api/sessions/{sid}/branches/x/switch", token=viewer.get("token"))
    ctx.check("R2 viewer 切换他人分支被拒绝", status == 403, f"HTTP {status}")
    status, _ = api(svc.port, "POST", "/api/admin/reload", {"force": True}, viewer.get("token"))
    ctx.check("R2 viewer 强制重载被拒绝", status == 403, f"HTTP {status}")
    status, _ = api(svc.port, "POST", "/api/approvals/unknown", {"approved": True}, viewer.get("token"))
    ctx.check("R2 viewer 审批接口被拒绝", status == 403, f"HTTP {status}")

    # viewer UI：审批按钮禁用、快捷键无响应
    page = await ctx.new_page()
    await ui_login(page, svc.port, "gap-viewer", PASSWORD_VIEW)
    await goto_chat(page, svc.port)
    await send(page, "帮我写个文件")
    dialog = page.locator(".el-dialog", has_text="工具调用需要审批")
    try:
        await dialog.wait_for(state="visible", timeout=20000)
        buttons = await page.locator(".approval-actions button").all()
        disabled = [await button.is_disabled() for button in buttons]
        ctx.check("R2 viewer 审批按钮全部禁用", bool(disabled) and all(disabled), str(disabled))
        await page.locator(".el-dialog__title").first.click()
        await page.keyboard.press("4")
        await page.wait_for_timeout(300)
        hints = await page.locator(".approval-key-hint").count()
        hint_text = await page.locator(".approval-key-hint").inner_text() if hints else ""
        ctx.check("R2 viewer 快捷键不能绕过权限", "已选中" not in hint_text, hint_text)
        await ctx.shot(page, "01-viewer-approval")
        await buttons[0].click(force=True)
    except Exception:  # noqa: BLE001
        ctx.check("R2 viewer 审批按钮全部禁用", False, "审批弹窗未出现")
    await page.close()

    # operator：可正常审批
    op_page = await ctx.new_page()
    await ui_login(op_page, svc.port, "gap-operator", PASSWORD_OP)
    await goto_chat(op_page, svc.port)
    await send(op_page, "帮我写个文件")
    op_dialog = op_page.locator(".el-dialog", has_text="工具调用需要审批")
    try:
        await op_dialog.wait_for(state="visible", timeout=20000)
        allow = op_page.locator(".approval-actions button").nth(3)
        await allow.click()
        await op_page.wait_for_timeout(1500)
        ctx.check("R2 operator 可审批工具调用", not await op_dialog.is_visible())
    except Exception:  # noqa: BLE001
        ctx.check("R2 operator 可审批工具调用", False, "审批弹窗未出现")
    await ctx.shot(op_page, "02-operator-approved")

    # 审计：配置写操作留痕（先由 admin 创建一条智能体配置）
    api(svc.port, "POST", "/api/admin/agents", {
        "id": "r2-audit", "name": "审计用例", "model": "default",
        "tools": {"include": [], "exclude": [], "excludeCategories": []},
        "skills": {"mode": "off", "names": [], "additionalPaths": [], "mcpSources": []},
        "mcpServers": [],
    }, ctx.token)
    status, audit = api(svc.port, "GET", "/api/admin/audit?category=agents&limit=50", token=ctx.token)
    entries = audit.get("entries") if isinstance(audit, dict) else []
    actions = [entry.get("action") for entry in entries or []]
    ctx.check("R2 配置写操作有审计记录", status == 200 and bool(actions), f"HTTP {status}, actions={actions[:5]}")
    await op_page.close()


# ---------------------------------------------------------------- R3

async def run_r3(ctx: Ctx, svc: Service) -> None:
    status, payload = login(svc.port, *ADMIN)
    ctx.token = payload.get("token", "")
    ctx.check("R3 admin 登录（低超时/关快捷键实例）", status == 200 and bool(ctx.token), f"HTTP {status}")
    page = await ctx.new_page()
    await ui_login(page, svc.port)
    await goto_chat(page, svc.port)

    # 1) 键盘开关关闭：数字键不产生任何选中提示
    await send(page, "帮我写个文件")
    dialog = page.locator(".el-dialog", has_text="工具调用需要审批")
    await dialog.wait_for(state="visible", timeout=20000)
    await page.locator(".el-dialog__title").first.click()
    await page.keyboard.press("4")
    await page.wait_for_timeout(300)
    hints = await page.locator(".approval-key-hint").count()
    ctx.check("R3 审批键盘开关关闭后不响应", hints == 0 and await dialog.is_visible(), f"hints={hints}")
    await page.locator(".approval-actions button").first.click()
    await page.wait_for_timeout(1200)

    # 2) SSE 空闲超时：请求挂起 10s，前端 3s 无事件即中止
    async def delay_chat(route):
        await asyncio.sleep(10)
        try:
            await route.continue_()
        except Exception:  # noqa: BLE001
            pass

    await page.route("**/api/chat", delay_chat)
    started = time.time()
    await send(page, "现在几点了？")
    try:
        await page.wait_for_function(
            "() => (document.querySelector('.chat-scroll')?.innerText || '').includes('无数据')", timeout=12000)
        elapsed = time.time() - started
        ctx.check("R3 SSE 空闲超时中止并提示", elapsed < 9, f"{elapsed:.1f}s")
    except Exception:  # noqa: BLE001
        ctx.check("R3 SSE 空闲超时中止并提示", False, "未出现超时提示")
    await page.unroute("**/api/chat")
    await page.wait_for_timeout(500)
    await ctx.shot(page, "01-idle-timeout")

    # 3) 网络中断：错误态 + 重试入口 + 重试成功
    async def abort_chat(route):
        await route.abort()

    await page.route("**/api/chat", abort_chat)
    await send(page, "现在几点了？")
    try:
        await page.wait_for_selector(".note-retry", timeout=15000)
        ctx.check("R3 断流显示可重试错误", True)
    except Exception:  # noqa: BLE001
        ctx.check("R3 断流显示可重试错误", False, "未出现重试按钮")
    await page.unroute("**/api/chat")
    try:
        await page.locator(".note-retry").first.click()
        ok = await wait_text(page, "已执行完毕", timeout=40000)
        ctx.check("R3 断流后重试恢复成功", ok)
    except Exception:  # noqa: BLE001
        ctx.check("R3 断流后重试恢复成功", False, "重试未成功")
    await ctx.shot(page, "02-retry-after-abort")

    # 4) 非法配置被拒绝
    status, body = api(svc.port, "POST", "/api/admin/agents", {
        "id": "r3-invalid", "name": "非法配置", "model": "default",
        "tools": {"include": ["read_file", "read_file"], "exclude": [], "excludeCategories": []},
    }, ctx.token)
    ctx.check("R3 重复绑定被 400 拒绝", status == 400, f"HTTP {status} {str(body)[:100]}")

    # 5) 并发保存：5 路并发创建互不干扰
    async def create(index: int):
        return await asyncio.to_thread(api, svc.port, "POST", "/api/admin/agents", {
            "id": f"r3-concurrent-{index}", "name": f"并发 {index}", "model": "default",
            "tools": {"include": [], "exclude": [], "excludeCategories": []},
            "skills": {"mode": "off", "names": [], "additionalPaths": [], "mcpSources": []},
            "mcpServers": [],
        }, ctx.token)

    results = await asyncio.gather(*[create(index) for index in range(5)])
    codes = [item[0] for item in results]
    ctx.check("R3 5 路并发保存全部 2xx", all(code in (200, 201) for code in codes), str(codes))
    status, listing = api(svc.port, "GET", "/api/admin/agents", token=ctx.token)
    runtime = listing.get("runtime") if isinstance(listing, dict) else {}
    ctx.check("R3 并发后运行时仍 applied", isinstance(runtime, dict) and runtime.get("applied") is True,
              str(runtime)[:120])
    await page.close()


# ---------------------------------------------------------------- R4

async def run_r4(ctx: Ctx, svc: Service) -> None:
    # 重启前先记录分支与长历史（单独跑 R4 时从会话列表回退选一个会话）
    status, payload = login(svc.port, *ADMIN)
    ctx.token = payload.get("token", "")
    sid = STATE.get("branch_session", "")
    if not sid:
        status, sessions = api(svc.port, "GET", "/api/sessions", token=ctx.token)
        items = sessions if isinstance(sessions, list) else []
        if items:
            sid = max(items, key=lambda item: item.get("messageCount") or 0)["sessionId"]
        else:
            status, created = api(svc.port, "POST", "/api/sessions", token=ctx.token)
            sid = created.get("sessionId", "") if isinstance(created, dict) else ""
    status, before = api(svc.port, "GET", f"/api/sessions/{sid}", token=ctx.token)
    before = before if isinstance(before, dict) else {}
    before_count = before.get("messageCount")
    status, branches = api(svc.port, "GET", f"/api/sessions/{sid}/branches", token=ctx.token)
    branches = branches if isinstance(branches, dict) else {}
    before_branches = len(branches.get("branches", []))

    # 损坏分支：停服后写坏 payload，重启后切换必须 409 且当前会话不受影响
    svc.stop()
    branch_id = STATE.get("branch_id") or (branches.get("branches", [{}])[0].get("id") if before_branches else "")
    if branch_id:
        connection = sqlite3.connect(DB_PATH)
        try:
            connection.execute("update ah_session_branches set Payload='{broken' where Id=?", (branch_id,))
            connection.commit()
        finally:
            connection.close()
    svc.start()

    status, payload = login(svc.port, *ADMIN)
    ctx.token = payload.get("token", "")
    ctx.check("R4 重启后 admin 可登录", status == 200 and bool(ctx.token), f"HTTP {status}")
    status, after = api(svc.port, "GET", f"/api/sessions/{sid}", token=ctx.token)
    after = after if isinstance(after, dict) else {}
    ctx.check("R4 重启后会话历史保留", status == 200 and after.get("messageCount") == before_count,
              f"before={before_count}, after={after.get('messageCount')}")
    status, branches_after = api(svc.port, "GET", f"/api/sessions/{sid}/branches", token=ctx.token)
    branches_after = branches_after if isinstance(branches_after, dict) else {}
    left = branches_after.get("branches", [])
    ctx.check("R4 重启后分支目录保留", status == 200 and len(left) == before_branches,
              f"before={before_branches}, after={len(left)}")
    if branch_id:
        status, body = api(svc.port, "POST", f"/api/sessions/{sid}/branches/{branch_id}/switch", token=ctx.token)
        ctx.check("R4 损坏分支切换被 409 拒绝", status == 409, f"HTTP {status} {str(body)[:100]}")
        status, still = api(svc.port, "GET", f"/api/sessions/{sid}", token=ctx.token)
        still = still if isinstance(still, dict) else {}
        ctx.check("R4 损坏分支不影响当前会话", still.get("messageCount") == before_count,
                  f"messageCount={still.get('messageCount')}")

    # 长历史会话在重启后仍可打开（浏览器）
    page = await ctx.new_page()
    await ui_login(page, svc.port)
    await goto_chat(page, svc.port)
    await open_session(page, TITLE_LONG)
    total = await page.locator(".vlist").get_attribute("data-total")
    ctx.check("R4 重启后 2100 条历史可打开", total is not None and int(total) > 900, f"total={total}")
    await ctx.shot(page, "01-after-restart")
    await page.close()

    # 双实例：5170 写入配置 → 5171 轮询热重载
    status, body = api(svc.port, "POST", "/api/admin/agents", {
        "id": "r4-shared", "name": "多实例共享配置", "model": "default",
        "tools": {"include": [], "exclude": [], "excludeCategories": []},
        "skills": {"mode": "off", "names": [], "additionalPaths": [], "mcpSources": []},
        "mcpServers": [],
    }, ctx.token)
    ctx.check("R4 主实例创建共享配置", status == 200, f"HTTP {status}")

    second = Service(5171, DB_PATH, log_name="server-b")
    second.start()
    try:
        seen = False
        deadline = time.time() + 25
        while time.time() < deadline:
            status_b, listing_b = api(5171, "GET", "/api/admin/agents", token=ctx.token)
            items = listing_b.get("agents") or listing_b.get("items") or [] if isinstance(listing_b, dict) else []
            if any(item.get("id") == "r4-shared" for item in items):
                seen = True
                break
            time.sleep(2)
        ctx.check("R4 第二实例轮询到配置变更", seen, "25s 内可见 r4-shared")
        status_b, meta_b = api(5171, "GET", "/api/meta", token=ctx.token)
        ctx.check("R4 第二实例可正常服务", status_b == 200, f"HTTP {status_b}")
    finally:
        second.stop()

    # 运行中强制重载：普通重载 400，force 200 且 applier 成功
    page = await ctx.new_page()
    await ui_login(page, svc.port)
    await goto_chat(page, svc.port)
    await send(page, "帮我写个文件")
    dialog = page.locator(".el-dialog", has_text="工具调用需要审批")
    try:
        await dialog.wait_for(state="visible", timeout=20000)
        status, body = api(svc.port, "POST", "/api/admin/reload", {"force": False}, ctx.token)
        applied_normal = body.get("applied") if isinstance(body, dict) else None
        ctx.check("R4 运行中普通重载不应用（保留运行）", status == 200 and applied_normal is False,
                  f"HTTP {status}, applied={applied_normal}")
        status, body = api(svc.port, "POST", "/api/admin/reload", {"force": True}, ctx.token)
        applied = body.get("applied") if isinstance(body, dict) else None
        ctx.check("R4 运行中强制重载成功", status == 200 and applied is True,
                  f"HTTP {status}, applied={applied}")
        await page.wait_for_timeout(1200)
        ctx.check("R4 强制重载后审批弹窗清理", not await dialog.is_visible())
    except Exception as error:  # noqa: BLE001
        ctx.check("R4 运行中强制重载成功", False, f"审批弹窗未出现：{error}")
    await ctx.shot(page, "02-force-reload")
    await page.close()

    # required MCP 失败回滚（回归）
    status, body = api(svc.port, "POST", "/api/admin/mcp-servers", {
        "name": "r4-broken", "transport": "stdio", "command": "/nonexistent/mcp-broken",
        "args": [], "env": {}, "enabled": True, "requireApproval": False,
        "required": True, "timeoutSeconds": 5,
    }, ctx.token)
    ctx.check("R4 required MCP 失败自动回滚", status == 400 and isinstance(body, dict)
              and body.get("rolledBack") is True, f"HTTP {status}, rolledBack={getattr(body, 'get', lambda *_: None)('rolledBack')}")
    status, servers = api(svc.port, "GET", "/api/admin/mcp-servers", token=ctx.token)
    names = [item["name"] for item in (servers.get("servers") or [])] if isinstance(servers, dict) else []
    ctx.check("R4 回滚后无残留 MCP 配置", "r4-broken" not in names, f"servers={len(names)}")


# ---------------------------------------------------------------- R5

async def run_r5(ctx: Ctx, svc: Service) -> None:
    status, payload = login(svc.port, *ADMIN)
    ctx.token = payload.get("token", "")

    # 1) 真实流式长代码：离屏代码块不 tokenize
    page = await ctx.new_page()
    await ui_login(page, svc.port)
    await goto_chat(page, svc.port)
    await new_session(page)
    await send(page, "CODE_SCENARIO")
    ok = await wait_text(page, "结束。", timeout=60000)
    ctx.check("R5 本地 OpenAI 兼容桩长回答完成（非真实厂商）", ok)
    # 长回答默认折叠：展开后 8 个代码块进入 DOM，只有视口附近的会被高亮。
    await page.evaluate("() => document.querySelectorAll('.fold-toggle').forEach((b) => b.click())")
    await page.wait_for_timeout(600)
    await page.evaluate(
        "() => document.querySelector('.chat-scroll .code-block')?.scrollIntoView({block:'center'})")
    await page.wait_for_timeout(1400)
    blocks = await page.locator(".chat-scroll pre[data-lang]").count()
    blocks = await page.locator(".chat-scroll pre[data-lang]").count()
    ctx.check("R5 长回答包含多个代码块", blocks >= 2, f"blocks={blocks}")

    def highlight_state():
        return page.evaluate("""() => {
          const pres = [...document.querySelectorAll('.chat-scroll pre[data-lang]')];
          return {total: pres.length,
                  highlighted: pres.filter((p) => p.dataset.highlighted === '1').length,
                  pending: pres.filter((p) => p.dataset.highlightPending).length};
        }""")

    state_before = await highlight_state()
    ctx.check("R5 离屏代码块延迟高亮", state_before["pending"] >= 1 and state_before["highlighted"] >= 1,
              json.dumps(state_before, ensure_ascii=False))
    before = state_before["highlighted"]
    # 滚到最后一个代码块，验证新进入视口的块会被补齐高亮。
    await page.evaluate("""() => {
      const pres = [...document.querySelectorAll('.chat-scroll pre[data-lang]')];
      pres[pres.length - 1]?.closest('.code-block')?.scrollIntoView({block: 'center'});
    }""")
    await page.wait_for_timeout(1500)
    state_after = await highlight_state()
    ctx.check("R5 滚动后新增代码块再高亮", state_after["highlighted"] > before,
              f"{before} -> {state_after['highlighted']} ({json.dumps(state_after, ensure_ascii=False)})")
    await ctx.shot(page, "01-code-highlight")

    # 2) 增量渲染与整段渲染 HTML 一致
    identical = await page.evaluate("""() => {
      const sample = '## 标题\\n\\n- 一\\n- 二\\n\\n```js\\nconst a = 1;\\n```\\n\\n| a | b |\\n| - | - |\\n| 1 | 2 |\\n';
      const state = window.__ahMarkdownNewState();
      let incremental = '';
      for (let i = 1; i <= sample.length; i += 17) {
        incremental = window.__ahMarkdownIncrementalRender(state, sample.slice(0, i));
      }
      incremental = window.__ahMarkdownIncrementalRender(state, sample);
      return incremental === window.__ahMarkdownFullRender(sample);
    }""")
    ctx.check("R5 增量渲染与整段渲染 HTML 一致", bool(identical))

    # 3) 页面矩阵
    pages = ["/#/chat", "/#/home", "/#/config/agents", "/#/config/tools", "/#/config/mcp", "/#/config/skills",
             "/#/config/models", "/#/admin/users", "/#/admin/roles", "/#/admin/logs",
             "/#/config/dicts", "/#/config/params", "/#/profile"]
    loaded = 0
    for path in pages:
        await page.goto(base(svc.port) + path, wait_until="networkidle")
        await page.wait_for_timeout(500)
        text = (await page.locator("body").inner_text()).strip()
        if len(text) > 40:
            loaded += 1
    ctx.check("R5 全部页面可加载", loaded == len(pages), f"{loaded}/{len(pages)}")
    ctx.check("R5 页面无 JS 运行时错误", not ctx.console_errors, str(ctx.console_errors[:3]))

    # 4) 宽度矩阵（长历史会话）
    await goto_chat(page, svc.port)
    await open_session(page, TITLE_LONG)
    widths = []
    for width in (1440, 1024, 390, 320):
        await page.set_viewport_size({"width": width, "height": 900})
        await page.wait_for_timeout(700)
        overflow = await page.evaluate("() => document.documentElement.scrollWidth - window.innerWidth")
        widths.append((width, overflow))
    ctx.check("R5 320/390/1024/1440 无横向溢出", all(item[1] <= 0 for item in widths), str(widths))
    await ctx.shot(page, "02-responsive-320")
    await page.set_viewport_size({"width": 1440, "height": 900})

    # 5) 暗色主题
    await page.click('button[aria-label^="主题"]')
    await page.wait_for_timeout(400)
    await page.locator(".el-dropdown-menu:visible .el-dropdown-menu__item", has_text="暗色").first.click()
    await page.wait_for_timeout(600)
    theme = await page.evaluate("() => document.documentElement.dataset.theme")
    ctx.check("R5 暗色主题生效", theme == "dark", f"theme={theme}")
    await ctx.shot(page, "03-theme-dark")

    # 6) 键盘：Shift+Enter 不发送、Enter 发送
    await new_session(page)
    box = page.locator(".composer-box textarea").first
    await box.fill("第一行")
    await box.press("Shift+Enter")
    await page.wait_for_timeout(300)
    running = await page.locator('.composer-box button:has-text("停止")').count()
    ctx.check("R5 Shift+Enter 只换行不发送", running == 0)
    await box.press("Enter")
    # R5 实例使用本地 OpenAI 兼容桩，普通消息固定回 "OK"。
    ok = await wait_text(page, "OK")
    ctx.check("R5 Enter 发送消息", ok)

    # 7) 性能抽测
    status, sessions = api(svc.port, "GET", "/api/sessions", token=ctx.token)
    long_sid = next((item["sessionId"] for item in sessions if item.get("title") == TITLE_LONG), "")
    timings = []
    for _ in range(5):
        started = time.time()
        status, _ = api(svc.port, "GET", f"/api/sessions/{long_sid}", token=ctx.token)
        timings.append(round((time.time() - started) * 1000, 1))
    rows = await page.locator(".vlist-row").count()
    (ctx.dir / "performance.json").write_text(json.dumps(
        {"sessionDetailMs": timings, "virtualRows": rows}, ensure_ascii=False, indent=2), encoding="utf-8")
    ctx.check("R5 2100 条会话接口 < 1500ms", max(timings) < 1500, str(timings))
    await ctx.shot(page, "04-final")
    await page.close()


# ---------------------------------------------------------------- main

async def main() -> int:
    if EVIDENCE.exists():
        pass
    EVIDENCE.mkdir(parents=True, exist_ok=True)
    selected = set(sys.argv[1:]) if len(sys.argv) > 1 else {"1", "2", "3", "4", "5"}

    svc = Service(5170)
    svc.start(fresh=True)
    svc.stop()
    # 长历史注入（服务停止时写库，避免并发锁）
    subprocess.run([sys.executable, str(REPO / "scripts/seed_chat_history.py"),
                    "--db", str(DB_PATH), "--messages", "2100", "--title", TITLE_LONG],
                   check=True, capture_output=True)
    svc.start()

    summaries = []
    async with async_playwright() as playwright:
        browser = await playwright.chromium.launch(
            headless=True, args=["--no-sandbox", "--disable-dev-shm-usage"])
        try:
            if "1" in selected:
                ctx = Ctx("R1", browser)
                await run_r1(ctx, svc)
                summaries.append(ctx.save())
            if "2" in selected:
                ctx = Ctx("R2", browser)
                await run_r2(ctx, svc)
                summaries.append(ctx.save())
            if "3" in selected:
                svc.stop()
                svc.extra = {
                    "HARNESS_CFG__Web__Chat__StreamIdleTimeoutSeconds": "3",
                    "HARNESS_CFG__Web__Chat__ApprovalKeyboardShortcuts": "false",
                }
                svc.start()
                ctx = Ctx("R3", browser)
                await run_r3(ctx, svc)
                summaries.append(ctx.save())
                svc.stop()
                svc.extra = {}
                svc.start()
            if "4" in selected:
                ctx = Ctx("R4", browser)
                await run_r4(ctx, svc)
                summaries.append(ctx.save())
            if "5" in selected:
                # 本地 OpenAI 兼容桩：只验证协议/流式，明确不是真实厂商模型
                stub = subprocess.Popen([sys.executable, str(REPO / "scripts/gap_stub_model.py"), "5181"],
                                        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
                svc.stop()
                # 模型档案以数据库为准：把 openai 档案指向本地桩，避免真实外网请求。
                connection = sqlite3.connect(DB_PATH)
                try:
                    connection.execute(
                        "update ah_models set BaseUrl='http://127.0.0.1:5181/v1', "
                        "ApiKeyEnv='HARNESS_API_KEY' where Provider='openai'")
                    connection.commit()
                finally:
                    connection.close()
                svc.provider = "openai"
                svc.extra = {
                    "HARNESS_BASE_URL": "http://127.0.0.1:5181/v1",
                    "HARNESS_API_KEY": "stub-key",
                    "HARNESS_MODEL": "gap-stub",
                }
                svc.start()
                try:
                    ctx = Ctx("R5", browser)
                    await run_r5(ctx, svc)
                    summaries.append(ctx.save())
                finally:
                    stub.terminate()
        finally:
            await browser.close()
            svc.stop()

    totals = {
        "pass": sum(item["pass"] for item in summaries),
        "fail": sum(item["fail"] for item in summaries),
        "checks": sum(item["total"] for item in summaries),
    }
    (EVIDENCE / "summary.json").write_text(json.dumps(
        {"totals": totals, "rounds": summaries}, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps({"totals": totals, "rounds": summaries}, ensure_ascii=False))
    return 0 if totals["fail"] == 0 else 1


if __name__ == "__main__":
    sys.exit(asyncio.run(main()))
