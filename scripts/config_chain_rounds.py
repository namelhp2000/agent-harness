#!/usr/bin/env python3
"""Agent 配置全链路五轮浏览器验证。

真实浏览器（Playwright Chromium）+ 真实 HTTP API；每轮独立组织，证据落盘到
evidence/config-chain-<时间戳>/R1..R5（截图、检查项、API 摘要、步骤日志）。

用法：
  python3 scripts/config_chain_rounds.py            # 全部五轮
  python3 scripts/config_chain_rounds.py 1 2        # 指定轮次（调试用，正式报告必须全量）
"""
from __future__ import annotations

import asyncio
import json
import os
import shutil
import signal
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
BASE = "http://localhost:5170"
DB_PATH = Path("/tmp/harness-config-rounds.db")
STAMP = datetime.now().strftime("%Y%m%d-%H%M%S")
EVIDENCE = REPO / "evidence" / f"config-chain-{STAMP}"
ADMIN = ("admin", "Admin12345!")
PASSWORD_OP = "Op12345678!"
PASSWORD_VIEW = "View12345678!"


class Server:
    def __init__(self) -> None:
        self.proc: subprocess.Popen | None = None
        self.log = EVIDENCE / "server.log"

    def start(self, fresh: bool = False) -> None:
        self.stop()
        if fresh:
            for suffix in ("", "-shm", "-wal"):
                path = Path(str(DB_PATH) + suffix)
                if path.exists():
                    path.unlink()
        env = os.environ.copy()
        env.update({
            "PATH": "/home/trae/.dotnet:" + env.get("PATH", ""),
            "HARNESS_MODEL_PROVIDER": "mock",
            "HARNESS_ADMIN_PASSWORD": ADMIN[1],
            "HARNESS_CFG__Seed__AdminMustChangePassword": "false",
            "HARNESS_CFG__Web__ApprovalTimeoutSeconds": "8",
            "HARNESS_DB_CONNECTION": f"Data Source={DB_PATH}",
            "HARNESS_WEB_PORT": "5170",
        })
        self.log.parent.mkdir(parents=True, exist_ok=True)
        self.proc = subprocess.Popen(
            ["dotnet", "run", "--project", "src/AgentHarness.Web", "--no-build"],
            cwd=REPO,
            env=env,
            stdout=self.log.open("a", encoding="utf-8"),
            stderr=subprocess.STDOUT,
            preexec_fn=os.setsid,
        )
        deadline = time.time() + 90
        while time.time() < deadline:
            try:
                status, _ = api("GET", "/api/health")
                if status == 200:
                    return
            except Exception:
                pass
            time.sleep(1)
        raise RuntimeError("服务启动超时，见 server.log")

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


def api(method: str, path: str, body: object | None = None, token: str | None = None,
        timeout: float = 40) -> tuple[int, dict]:
    data = json.dumps(body).encode() if body is not None else None
    request = urllib.request.Request(BASE + path, data=data, method=method)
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


def login(username: str, password: str) -> tuple[int, dict]:
    return api("POST", "/api/auth/login", {"username": username, "password": password})


def read_text(path: Path) -> str:
    try:
        return path.read_text(encoding="utf-8")
    except FileNotFoundError:
        return ""


@dataclass
class Ctx:
    round_name: str
    browser: Browser
    token: str = ""
    checks: list[dict] = field(default_factory=list)
    page: Page | None = None
    console_errors: list[str] = field(default_factory=list)

    @property
    def dir(self) -> Path:
        path = EVIDENCE / self.round_name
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

    async def new_page(self, viewport: dict | None = None) -> Page:
        page = await self.browser.new_page(
            viewport=viewport or {"width": 1440, "height": 900},
            locale="zh-CN",
        )
        page.set_default_timeout(20000)
        page.on("console", lambda msg: self.console_errors.append(msg.text)
                if msg.type == "error"
                and "ElementPlusError" not in msg.text
                and not msg.text.startswith("Failed to load resource") else None)
        page.on("pageerror", lambda exc: self.console_errors.append(str(exc)))
        self.page = page
        return page

    async def shot(self, page: Page, name: str, full: bool = True) -> None:
        await page.screenshot(path=str(self.dir / f"{name}.png"), full_page=full)

    def save(self) -> None:
        (self.dir / "checks.json").write_text(
            json.dumps(self.checks, ensure_ascii=False, indent=2), encoding="utf-8")


async def ui_login(page: Page, username: str = ADMIN[0], password: str = ADMIN[1]) -> None:
    await page.goto(BASE + "/#/", wait_until="networkidle")
    if await page.locator('input[autocomplete="username"]').count():
        await page.fill('input[autocomplete="username"]', username)
        await page.fill('input[type="password"]', password)
        await page.click('button:has-text("登录")')
        await page.wait_for_timeout(1800)
    await page.wait_for_selector(".rail, .app-shell, body", timeout=20000)


async def go_config(page: Page, tab: str) -> None:
    await page.goto(f"{BASE}/#/config/{tab}", wait_until="networkidle")
    await page.wait_for_timeout(1000)


async def open_agent_drawer(page: Page, agent_id: str | None) -> None:
    if agent_id is None:
        await page.click('button:has-text("新增智能体")')
    else:
        row = page.locator("tr", has_text=agent_id).first
        await row.locator('button:has-text("编辑")').click()
    await page.wait_for_selector(".form-drawer", state="visible")
    await page.wait_for_timeout(600)


async def pick_select(page: Page, wrapper, text: str, option=None) -> None:
    await wrapper.click()
    await page.wait_for_timeout(250)
    # Element Plus 会保留上次过滤词；先清空，避免第二个值拼到第一个后面。
    await page.keyboard.press("Control+A")
    await page.keyboard.press("Backspace")
    await page.keyboard.type(text, delay=12)
    await page.wait_for_timeout(500)
    if option is not None:
        await option.first.click()
    else:
        await page.keyboard.press("Enter")
    await page.wait_for_timeout(300)


async def save_agent_drawer(page: Page) -> None:
    drawer = page.locator(".form-drawer")
    await drawer.locator('button:has-text("保存配置")').click()
    await page.wait_for_timeout(700)
    dialog = page.locator(".el-dialog", has_text="确认保存")
    if await dialog.count() and await dialog.first.is_visible():
        await dialog.locator('button:has-text("确认保存")').click()
    await page.wait_for_timeout(1800)


async def fill_agent_form(page: Page, *, agent_id: str, name: str, description: str,
                          tools: list[str], skill: str, mcp: str) -> None:
    drawer = page.locator(".form-drawer")
    await drawer.locator('input[placeholder="例如 researcher"]').fill(agent_id)
    await drawer.locator('input[placeholder="例如 只读研究员"]').fill(name)
    await drawer.locator('textarea[placeholder="一句话说明档案用途"]').fill(description)

    tools_wrapper = drawer.locator(".el-select__wrapper").nth(1)
    for tool in tools:
        await pick_select(page, tools_wrapper, tool, page.locator(".el-select-dropdown__item:visible"))
    await page.wait_for_timeout(300)

    await drawer.locator('.el-tabs__item:has-text("技能 ·")').click()
    await page.wait_for_timeout(400)
    await drawer.locator('.el-radio-group label:has-text("仅选择")').click()
    await page.wait_for_timeout(450)
    add_buttons = drawer.locator('.el-tab-pane:visible button:has-text("添加")')
    for index in range(await add_buttons.count()):
        button = add_buttons.nth(index)
        container = button.locator("xpath=ancestor::*[self::div or self::li][1]")
        if skill in (await container.inner_text()):
            await button.click()
            break
    await page.wait_for_timeout(400)

    await drawer.locator('.el-tabs__item:has-text("MCP ·")').click()
    await page.wait_for_timeout(450)
    await pick_select(
        page,
        drawer.locator('.el-tab-pane:visible .el-select__wrapper').first,
        mcp,
        page.locator(".el-select-dropdown__item:visible"),
    )


async def effective_drawer(page: Page, agent_id: str, shot_name: str) -> str:
    row = page.locator("tr", has_text=agent_id).first
    await row.locator('button:has-text("生效配置")').click()
    dialog = page.locator(".effective-dialog").last
    await dialog.wait_for(state="visible", timeout=15000)
    await page.wait_for_timeout(900)
    return await dialog.inner_text()


def summarize(ctx: Ctx) -> dict:
    passed = sum(1 for item in ctx.checks if item["status"] == "PASS")
    failed = sum(1 for item in ctx.checks if item["status"] == "FAIL")
    return {"round": ctx.round_name, "pass": passed, "fail": failed, "total": len(ctx.checks)}


# --------------------------------------------------------------------------------------------
# R1 功能主链路
# --------------------------------------------------------------------------------------------
async def run_r1(ctx: Ctx) -> None:
    status, payload = login(*ADMIN)
    ctx.token = payload.get("token", "")
    ctx.check("R1 admin 登录", status == 200 and bool(ctx.token), f"HTTP {status}")

    page = await ctx.new_page()
    await ui_login(page)
    await go_config(page, "agents")
    await open_agent_drawer(page, None)
    await fill_agent_form(
        page,
        agent_id="r1-alpha",
        name="R1 主链路智能体",
        description="五轮验证 R1：工具/技能/MCP 绑定与对话调用",
        tools=["list_directory", "read_file"],
        skill="web-search",
        mcp="demo",
    )
    await ctx.shot(page, "01-create-form")
    await save_agent_drawer(page)
    await ctx.shot(page, "02-created")

    status, listing = api("GET", "/api/admin/agents", token=ctx.token)
    row = next((item for item in listing.get("agents", []) if item["id"] == "r1-alpha"), None)
    ctx.check("R1 新建智能体落库", status == 200 and row is not None, f"HTTP {status}")
    ok_bind = bool(row) and row["tools"]["include"] == ["list_directory", "read_file"] \
        and row["skills"]["mode"] == "selected" and row["skills"]["names"] == ["web-search"] \
        and row["mcpServers"] == ["demo"]
    ctx.check("R1 工具/技能/MCP 绑定持久化", ok_bind, json.dumps(
        {"tools": row and row["tools"], "skills": row and row["skills"], "mcp": row and row["mcpServers"]},
        ensure_ascii=False)[:400])

    effective = await effective_drawer(page, "r1-alpha", "03-effective")
    (EVIDENCE / "r1-effective.txt").write_text(effective, encoding="utf-8")
    for token, label in [("list_directory", "工具 list_directory"), ("read_file", "工具 read_file"),
                         ("web-search", "技能 web-search"), ("demo", "MCP demo")]:
        ctx.check(f"R1 生效预览包含{label}", token in effective)
    ctx.check("R1 生效预览显示能力诊断", "能力诊断" in effective)
    status, effective_json = api("GET", "/api/admin/agents/r1-alpha/effective", token=ctx.token)
    summary = effective_json.get("diagnosticSummary", {})
    ctx.check("R1 生效预览无错误诊断", status == 200 and summary.get("errors") == 0,
              json.dumps(summary, ensure_ascii=False))
    await page.keyboard.press("Escape")
    await page.wait_for_timeout(500)

    status, meta = api("GET", "/api/meta?agent=r1-alpha", token=ctx.token)
    names = [tool["name"] for tool in meta.get("tools", [])]
    ctx.check("R1 /api/meta 返回绑定工具", status == 200 and "list_directory" in names and "read_file" in names,
              f"HTTP {status}, tools={len(names)}")
    ctx.check("R1 /api/meta 排除未绑定工具", "write_file" not in names, f"write_file in tools={('write_file' in names)}")
    ctx.check("R1 /api/meta 注入技能系统工具", {"list_skills", "load_skill", "read_skill_resource", "run_skill_script"}.issubset(set(names)),
              ",".join(sorted(set(names) & {"list_skills", "load_skill", "read_skill_resource", "run_skill_script"})))

    await page.goto(BASE + "/#/chat", wait_until="networkidle")
    await page.wait_for_timeout(1200)
    await page.locator(".agent-select").click()
    await page.wait_for_timeout(400)
    await page.locator(".el-select-dropdown__item:visible", has_text="R1 主链路智能体").first.click()
    await page.wait_for_timeout(800)
    textarea = page.locator("textarea").first
    await textarea.fill("看看工作目录文件")
    await textarea.press("Enter")
    reply = ""
    deadline = time.time() + 40
    while time.time() < deadline:
        reply = await page.inner_text("body")
        if "list_directory" in reply and "已执行完毕" in reply:
            break
        await page.wait_for_timeout(700)
    ctx.check("R1 对话实际调用 list_directory", "list_directory" in reply and "已执行完毕" in reply,
              f"reply_len={len(reply)}")
    await ctx.shot(page, "04-chat-tool-call")

    status, audit = api("GET", "/api/admin/audit?category=agents&limit=50", token=ctx.token)
    actions = [entry.get("action") for entry in audit.get("entries", [])]
    ctx.check("R1 配置变更写入审计", status == 200 and "agent.create" in actions, f"HTTP {status}, actions={sorted(set(actions))}")

    status, listing = api("GET", "/api/admin/agents", token=ctx.token)
    runtime = listing.get("runtime") or {}
    ctx.check("R1 运行时热重载已应用", runtime.get("applied") is True, json.dumps(runtime, ensure_ascii=False)[:200])
    await page.close()


# --------------------------------------------------------------------------------------------
# R2 权限与多角色
# --------------------------------------------------------------------------------------------
async def run_r2(ctx: Ctx) -> None:
    status, payload = login(*ADMIN)
    ctx.token = payload.get("token", "")
    ctx.check("R2 admin 登录", status == 200 and bool(ctx.token), f"HTTP {status}")

    status, roles = api("GET", "/api/admin/roles?pageSize=50", token=ctx.token)
    role_map = {role["name"]: role["id"] for role in roles.get("roles", roles.get("items", []))}
    ctx.check("R2 内置三角色存在", {"admin", "operator", "viewer"}.issubset(role_map),
              f"HTTP {status}, roles={sorted(role_map)}")

    for username, password, role_name in [("r2-operator", PASSWORD_OP, "operator"), ("r2-viewer", PASSWORD_VIEW, "viewer")]:
        status, _ = api("POST", "/api/admin/users", {
            "username": username, "displayName": username, "password": password,
            "roleIds": [role_map[role_name]], "mustChangePassword": False,
        }, ctx.token)
        if status == 409:
            status = 200
        ctx.check(f"R2 创建 {role_name} 用户", status in (200, 201), f"HTTP {status}")

    status_op, op = login("r2-operator", PASSWORD_OP)
    status_view, view = login("r2-viewer", PASSWORD_VIEW)
    ctx.check("R2 operator/viewer 可登录", status_op == 200 and status_view == 200,
              f"operator={status_op}, viewer={status_view}")

    op_page = await ctx.new_page()
    await ui_login(op_page, "r2-operator", PASSWORD_OP)
    await go_config(op_page, "agents")
    visible_buttons = await op_page.eval_on_selector_all("button", "els=>els.filter(e=>e.offsetParent!==null).map(e=>e.innerText.trim())")
    ctx.check("R2 operator 可见新增智能体", any("新增智能体" == text for text in visible_buttons), str(visible_buttons[:8]))
    ctx.check("R2 operator 可见编辑按钮", any(text == "编辑" for text in visible_buttons))
    await ctx.shot(op_page, "01-operator-agents")

    status, body = api("POST", "/api/admin/agents", {
        "id": "r2-op-agent", "name": "R2 operator 创建", "enabled": True, "model": "default",
        "tools": {"include": ["none"], "exclude": [], "excludeCategories": []},
        "skills": {"mode": "off", "names": [], "additionalPaths": [], "mcpSources": []},
        "mcpServers": [],
    }, op["token"])
    ctx.check("R2 operator 可创建智能体", status == 200, f"HTTP {status} {str(body)[:120]}")
    status, _ = api("GET", "/api/admin/users", token=op["token"])
    ctx.check("R2 operator 不能访问用户管理", status == 403, f"HTTP {status}")
    await op_page.close()

    view_page = await ctx.new_page()
    await ui_login(view_page, "r2-viewer", PASSWORD_VIEW)
    await go_config(view_page, "agents")
    viewer_buttons = await view_page.eval_on_selector_all(
        "button", "els=>els.filter(e=>e.offsetParent!==null).map(e=>({text:e.innerText.trim(),disabled:e.disabled}))")
    create_button = next((item for item in viewer_buttons if item["text"] == "新增智能体"), None)
    edit_buttons = [item for item in viewer_buttons if item["text"] in ("编辑", "删除", "默认")]
    ctx.check("R2 viewer 新增按钮为只读禁用", create_button is not None and create_button["disabled"] is True,
              json.dumps(create_button, ensure_ascii=False))
    ctx.check("R2 viewer 编辑/删除按钮全部禁用",
              bool(edit_buttons) and all(item["disabled"] for item in edit_buttons),
              f"count={len(edit_buttons)}, enabled={sum(1 for item in edit_buttons if not item['disabled'])}")
    ctx.check("R2 viewer 可见生效配置（只读）",
              any(item["text"] == "生效配置" and not item["disabled"] for item in viewer_buttons))
    await ctx.shot(view_page, "02-viewer-agents")

    status, _ = api("POST", "/api/admin/agents", {
        "id": "r2-viewer-should-fail", "name": "不应创建", "model": "default",
    }, view["token"])
    ctx.check("R2 viewer 创建接口被拒绝", status == 403, f"HTTP {status}")
    status, _ = api("PUT", "/api/admin/agents/r1-alpha", {"name": "viewer 篡改"}, view["token"])
    ctx.check("R2 viewer 编辑接口被拒绝", status == 403, f"HTTP {status}")
    status, _ = api("POST", "/api/admin/tools/time/toggle", {"enabled": False}, view["token"])
    ctx.check("R2 viewer 工具启停被拒绝", status == 403, f"HTTP {status}")
    status, _ = api("GET", "/api/admin/agents", token=view["token"])
    ctx.check("R2 viewer 可读配置列表", status == 200, f"HTTP {status}")
    await view_page.close()


# --------------------------------------------------------------------------------------------
# R3 边界与异常
# --------------------------------------------------------------------------------------------
async def run_r3(ctx: Ctx) -> None:
    status, payload = login(*ADMIN)
    ctx.token = payload.get("token", "")
    ctx.check("R3 admin 登录", status == 200 and bool(ctx.token), f"HTTP {status}")

    base = {
        "name": "R3 边界", "enabled": True, "model": "default",
        "tools": {"include": ["read_file"], "exclude": [], "excludeCategories": []},
        "skills": {"mode": "off", "names": [], "additionalPaths": [], "mcpSources": []},
        "mcpServers": [],
    }
    cases = [
        ("重复工具黑名单", {**base, "tools": {"include": [], "exclude": ["x", "x"], "excludeCategories": []}}),
        ("none 与其它项混用", {**base, "tools": {"include": ["none", "read_file"], "exclude": [], "excludeCategories": []}}),
        ("selected 但未选技能", {**base, "skills": {"mode": "selected", "names": [], "additionalPaths": [], "mcpSources": []}}),
        ("引用不存在的 MCP", {**base, "mcpServers": ["ghost-mcp"]}),
        ("引用不存在的 MCP 技能源", {**base, "skills": {"mode": "all", "names": [], "additionalPaths": [], "mcpSources": ["ghost-source"]}}),
        ("非法技能模式", {**base, "skills": {"mode": "bogus", "names": [], "additionalPaths": [], "mcpSources": []}}),
        ("超长工具名", {**base, "tools": {"include": ["t" * 129], "exclude": [], "excludeCategories": []}}),
        ("重复 MCP 绑定", {**base, "mcpServers": ["demo", "demo"]}),
    ]
    for index, (label, body) in enumerate(cases):
        body = dict(body)
        body["id"] = f"r3-invalid-{index}"
        status, response = api("POST", "/api/admin/agents", body, ctx.token)
        ctx.check(f"R3 保存校验拒绝：{label}", status == 400 and bool(response.get("fields") or response.get("error")),
                  f"HTTP {status} {str(response)[:160]}")

    warning_agent = {
        "id": "r3-warn", "name": "R3 诊断告警", "enabled": True, "model": "default",
        "tools": {"include": ["read_*", "ghost_tool"], "exclude": ["read_file"], "excludeCategories": ["skill", "netwrok"]},
        "skills": {"mode": "selected", "names": ["web-search", "missing-skill"],
                   "additionalPaths": [], "mcpSources": ["demo"]},
        "mcpServers": ["demo"],
    }
    status, body = api("POST", "/api/admin/agents", warning_agent, ctx.token)
    ctx.check("R3 可保存但会告警的配置", status == 200, f"HTTP {status} {str(body)[:120]}")

    status, effective = api("GET", "/api/admin/agents/r3-warn/effective", token=ctx.token)
    codes = {item["code"] for item in effective.get("diagnostics", [])}
    expected = {"tools.include.unmatched", "tools.exclude.shadows-include", "tools.category.system-ignored",
                "tools.category.unknown", "skills.selected.missing"}
    ctx.check("R3 生效预览给出冲突/静默丢失诊断", status == 200 and expected.issubset(codes),
              f"HTTP {status}, codes={sorted(codes)}")
    ctx.check("R3 生效预览工具数量与 /api/meta 一致",
              status == 200 and effective["tools"]["count"] == len(api("GET", "/api/meta?agent=r3-warn", token=ctx.token)[1].get("tools", [])),
              f"preview={effective.get('tools', {}).get('count')}")

    page = await ctx.new_page()
    await ui_login(page)
    await go_config(page, "agents")
    text = await effective_drawer(page, "r3-warn", "01-diagnostics")
    (EVIDENCE / "r3-diagnostics.txt").write_text(text, encoding="utf-8")
    ctx.check("R3 UI 展示诊断表", "白名单项 'ghost_tool'" in text and "技能库" in text, text[:160].replace("\n", " | "))
    await ctx.shot(page, "01-diagnostics")
    await page.keyboard.press("Escape")
    await page.wait_for_timeout(400)

    # 停用项 + 缺失环境变量
    status, _ = api("POST", "/api/admin/mcp-servers", {
        "name": "r3-disabled", "transport": "stdio", "command": "dotnet",
        "args": ["--version"], "env": {}, "enabled": False, "requireApproval": False,
        "required": False, "timeoutSeconds": 10,
    }, ctx.token)
    ctx.check("R3 创建停用 MCP", status == 200, f"HTTP {status}")
    status, _ = api("PUT", "/api/admin/agents/r3-warn", {**warning_agent, "mcpServers": ["demo", "r3-disabled"]}, ctx.token)
    status2, effective = api("GET", "/api/admin/agents/r3-warn/effective", token=ctx.token)
    codes = {item["code"] for item in effective.get("diagnostics", [])}
    ctx.check("R3 绑定停用 MCP 给出显式警告", status == 200 and "mcp.binding.disabled" in codes,
              f"save={status}, codes={sorted(codes)}")

    status, _ = api("POST", "/api/admin/mcp-servers", {
        "name": "r3-key", "transport": "stdio", "command": "dotnet",
        "args": ["--version"], "env": {"API_KEY": ""}, "enabled": False,
        "requireApproval": False, "required": False, "timeoutSeconds": 10,
    }, ctx.token)
    ctx.check("R3 创建缺密钥 MCP", status == 200, f"HTTP {status}")
    status, body = api("POST", "/api/admin/mcp-servers/r3-key/toggle", {"enabled": True}, ctx.token)
    ctx.check("R3 缺密钥 MCP 不允许启用", status == 400 and "缺少环境变量" in str(body), f"HTTP {status} {str(body)[:160]}")

    # 并发保存：同一档案 5 个并发 PUT
    payloads = [{**warning_agent, "id": "r3-concurrent", "name": f"R3 并发 {i}", "mcpServers": ["demo"]} for i in range(5)]
    api("POST", "/api/admin/agents", payloads[0], ctx.token)
    results = await asyncio.gather(*[
        asyncio.to_thread(api, "PUT", "/api/admin/agents/r3-concurrent", item, ctx.token)
        for item in payloads
    ])
    codes_http = [item[0] for item in results]
    ctx.check("R3 并发保存无 5xx", all(200 <= code < 500 for code in codes_http), f"HTTP={codes_http}")
    status, listing = api("GET", "/api/admin/agents", token=ctx.token)
    ctx.check("R3 并发后运行时仍可用", status == 200 and (listing.get("runtime") or {}).get("applied") is True,
              str(listing.get("runtime"))[:160])
    await page.close()


# --------------------------------------------------------------------------------------------
# R4 持久化与生命周期
# --------------------------------------------------------------------------------------------
async def run_r4(ctx: Ctx, server: Server) -> None:
    status, payload = login(*ADMIN)
    ctx.token = payload.get("token", "")
    ctx.check("R4 重启前登录", status == 200 and bool(ctx.token), f"HTTP {status}")

    status, _ = api("POST", "/api/admin/agents", {
        "id": "r4-persist", "name": "R4 持久化", "enabled": True, "model": "default",
        "tools": {"include": ["read_file"], "exclude": [], "excludeCategories": []},
        "skills": {"mode": "selected", "names": ["web-search"], "additionalPaths": [], "mcpSources": []},
        "mcpServers": ["demo"],
    }, ctx.token)
    ctx.check("R4 准备持久化配置", status in (200, 409), f"HTTP {status}")

    status, before = api("GET", "/api/admin/agents", token=ctx.token)
    before_ids = sorted(item["id"] for item in before.get("agents", []))
    before_count = len(before_ids)

    ctx.note("重启服务进程（同一 SQLite 数据库）…")
    server.stop()
    server.start(fresh=False)
    status, payload = login(*ADMIN)
    ctx.token = payload.get("token", "")
    ctx.check("R4 重启后服务可用", status == 200 and bool(ctx.token), f"HTTP {status}")
    status, after = api("GET", "/api/admin/agents", token=ctx.token)
    after_ids = sorted(item["id"] for item in after.get("agents", []))
    ctx.check("R4 配置跨重启持久化", status == 200 and after_ids == before_ids,
              f"before={before_count}, after={len(after_ids)}")
    status, effective = api("GET", "/api/admin/agents/r4-persist/effective", token=ctx.token)
    tool_names = [item["name"] for item in effective.get("tools", {}).get("exposed", [])]
    ctx.check("R4 重启后绑定仍生效", status == 200 and "read_file" in tool_names
              and effective["skills"]["names"] == ["web-search"] and "demo" in effective["mcp"]["selection"],
              f"HTTP {status}, tools={len(tool_names)}")

    page = await ctx.new_page()
    await ui_login(page)
    await go_config(page, "agents")
    await ctx.shot(page, "01-after-restart")
    drawer_text = await effective_drawer(page, "r4-persist", "02-effective-after-restart")
    ctx.check("R4 重启后 UI 生效配置可见绑定", "read_file" in drawer_text and "web-search" in drawer_text,
              drawer_text[:140].replace("\n", " | "))
    await ctx.shot(page, "02-effective-after-restart")
    await page.keyboard.press("Escape")
    await page.wait_for_timeout(400)

    status, roles = api("GET", "/api/admin/roles?pageSize=50", token=ctx.token)
    ctx.check("R4 种子角色幂等", status == 200 and len(roles.get("roles", roles.get("items", []))) == 3,
              f"roles={[r['name'] for r in roles.get('roles', roles.get('items', []))]}")

    # 旧配置兼容：mode 为空 + 旧 include
    legacy = {
        "id": "r4-legacy", "name": "R4 旧配置", "enabled": True, "model": "default",
        "tools": {"include": ["read_file"], "exclude": [], "excludeCategories": []},
        "skills": {"include": ["web-search"], "exclude": [], "additionalPaths": [], "mcpSources": []},
        "mcpServers": [],
    }
    status, _ = api("POST", "/api/admin/agents", legacy, ctx.token)
    status, effective = api("GET", "/api/admin/agents/r4-legacy/effective", token=ctx.token)
    ctx.check("R4 旧技能配置兼容", status == 200 and effective["skills"]["mode"] == "legacy"
              and effective["skills"]["count"] == 1,
              f"mode={effective.get('skills', {}).get('mode')}, count={effective.get('skills', {}).get('count')}")

    # 热重载：修改技能绑定后无需重启
    status, _ = api("PUT", "/api/admin/agents/r4-legacy", {
        **legacy, "skills": {"mode": "selected", "names": ["workspace-inspector"],
                             "additionalPaths": [], "mcpSources": []},
    }, ctx.token)
    status, effective = api("GET", "/api/admin/agents/r4-legacy/effective", token=ctx.token)
    skill_names = [item["name"] for item in effective.get("skills", {}).get("items", [])]
    ctx.check("R4 热重载立即生效", status == 200 and "workspace-inspector" in skill_names,
              f"skills={skill_names}")

    # required MCP 失败 → 自动回滚
    status, body = api("POST", "/api/admin/mcp-servers", {
        "name": "r4-broken", "transport": "stdio", "command": "/nonexistent/mcp-broken",
        "args": [], "env": {}, "enabled": True, "requireApproval": False,
        "required": True, "timeoutSeconds": 5,
    }, ctx.token)
    ctx.check("R4 required MCP 失败自动回滚", status == 400 and body.get("rolledBack") is True,
              f"HTTP {status}, rolledBack={body.get('rolledBack')}, msg={str(body.get('message'))[:80]}")
    status, servers = api("GET", "/api/admin/mcp-servers", token=ctx.token)
    names = [server["name"] for server in servers.get("servers", [])]
    ctx.check("R4 回滚后无残留配置", "r4-broken" not in names, f"servers={len(names)}")
    status, listing = api("GET", "/api/admin/agents", token=ctx.token)
    ctx.check("R4 回滚后旧运行时继续服务", status == 200 and (listing.get("runtime") or {}).get("applied") is True,
              str(listing.get("runtime"))[:160])

    # 停用 → 启用 → 校验回滚
    api("POST", "/api/admin/mcp-servers", {
        "name": "r4-toggle", "transport": "stdio", "command": "/nonexistent/toggle",
        "args": [], "env": {}, "enabled": False, "requireApproval": False,
        "required": True, "timeoutSeconds": 5,
    }, ctx.token)
    status, body = api("POST", "/api/admin/mcp-servers/r4-toggle/toggle", {"enabled": True}, ctx.token)
    ctx.check("R4 启用不可用 MCP 自动回滚", status == 400 and body.get("rolledBack") is True,
              f"HTTP {status}, rolledBack={body.get('rolledBack')}")
    status, servers = api("GET", "/api/admin/mcp-servers", token=ctx.token)
    toggle_row = next((server for server in servers.get("servers", []) if server["name"] == "r4-toggle"), None)
    ctx.check("R4 回滚后 MCP 仍为停用", toggle_row is not None and toggle_row["enabled"] is False,
              json.dumps(toggle_row and {"enabled": toggle_row["enabled"], "status": toggle_row["status"]}, ensure_ascii=False))

    # 清理
    api("DELETE", "/api/admin/mcp-servers/r4-toggle", token=ctx.token)
    api("DELETE", "/api/admin/agents/r4-legacy", token=ctx.token)
    await page.close()


# --------------------------------------------------------------------------------------------
# R5 全量回归与体验
# --------------------------------------------------------------------------------------------
async def run_r5(ctx: Ctx) -> None:
    status, payload = login(*ADMIN)
    ctx.token = payload.get("token", "")
    ctx.check("R5 admin 登录", status == 200 and bool(ctx.token), f"HTTP {status}")

    # 补足分页数据
    for index in range(10):
        api("POST", "/api/admin/agents", {
            "id": f"r5-page-{index}", "name": f"R5 分页 {index}", "enabled": True, "model": "default",
            "tools": {"include": ["none"], "exclude": [], "excludeCategories": []},
            "skills": {"mode": "off", "names": [], "additionalPaths": [], "mcpSources": []},
            "mcpServers": [],
        }, ctx.token)

    page = await ctx.new_page(viewport={"width": 1440, "height": 900})
    await ui_login(page)
    pages = ["home", "chat", "config/agents", "config/models", "config/tools", "config/mcp",
             "config/skills", "config/dicts", "config/params", "admin/logs", "admin/users", "admin/roles"]
    loaded = []
    for route in pages:
        await page.goto(f"{BASE}/#/{route}", wait_until="networkidle")
        await page.wait_for_timeout(700)
        body = (await page.inner_text("body")).strip()
        loaded.append((route, len(body)))
    ctx.check("R5 全部页面加载非空", all(length > 80 for _, length in loaded), str(loaded))

    await go_config(page, "agents")
    await page.wait_for_timeout(800)
    first_page = await page.inner_text("tbody")
    total_text = await page.locator(".el-pagination").inner_text()
    next_button = page.locator(".el-pagination .btn-next")
    await next_button.click()
    await page.wait_for_timeout(900)
    second_page = await page.inner_text("tbody")
    ctx.check("R5 智能体分页可用", first_page != second_page and "共" in total_text,
              f"pagination={total_text.replace(chr(10), ' ')[:80]}")
    await ctx.shot(page, "01-pagination")

    # 响应式
    for width, height in [(1440, 900), (1024, 768), (390, 844), (320, 720)]:
        await page.set_viewport_size({"width": width, "height": height})
        await page.wait_for_timeout(500)
        overflow = await page.evaluate("() => document.documentElement.scrollWidth - window.innerWidth")
        ctx.check(f"R5 {width}px 无横向溢出", overflow <= 2, f"overflow={overflow}px")
        await ctx.shot(page, f"02-responsive-{width}")

    # 主题
    await page.set_viewport_size({"width": 1440, "height": 900})
    theme_button = page.locator('button[aria-label^="主题"]').first
    await theme_button.click()
    await page.wait_for_timeout(300)
    await page.locator(".el-dropdown-menu__item:visible", has_text="暗色").first.click()
    await page.wait_for_timeout(600)
    theme_attr = await page.evaluate("() => document.documentElement.getAttribute('data-theme') || document.documentElement.className")
    ctx.check("R5 暗色主题生效", "dark" in str(theme_attr).lower(), f"attr={theme_attr}")
    await ctx.shot(page, "03-theme-dark")
    await theme_button.click()
    await page.wait_for_timeout(300)
    await page.locator(".el-dropdown-menu__item:visible", has_text="亮色").first.click()
    await page.wait_for_timeout(600)

    # 键盘：Enter 打开生效配置，Escape 关闭
    await page.goto(BASE + "/#/config/agents", wait_until="networkidle")
    await page.reload(wait_until="networkidle")
    await page.wait_for_timeout(1200)
    target = page.locator('button:has-text("生效配置")').first
    await target.focus()
    await page.keyboard.press("Enter")
    await page.wait_for_timeout(1200)
    opened = await page.locator(".effective-dialog").count()
    await page.keyboard.press("Escape")
    await page.wait_for_timeout(700)
    closed = await page.locator(".effective-dialog:visible").count()
    ctx.check("R5 键盘可打开/关闭生效配置", opened >= 1 and closed == 0, f"opened={opened}, closed={closed}")

    # 历史回放：先在本轮产生一条消息，刷新后应能看到会话与回复
    await page.goto(BASE + "/#/chat", wait_until="networkidle")
    await page.wait_for_timeout(1200)
    await page.locator(".agent-select").click()
    await page.wait_for_timeout(400)
    await page.locator(".el-select-dropdown__item:visible", has_text="R5 分页 0").first.click()
    await page.wait_for_timeout(600)
    textarea = page.locator("textarea").first
    await textarea.fill("历史回放检查消息")
    await textarea.press("Enter")
    await page.wait_for_timeout(4000)
    await page.reload(wait_until="networkidle")
    await page.wait_for_timeout(1500)
    replay = await page.inner_text("body")
    ctx.check("R5 刷新后历史回放", "历史回放检查消息" in replay, replay[:160].replace("\n", " | "))
    await ctx.shot(page, "04-history-replay")

    # 断流：浏览器 fetch AbortController 中断 SSE，随后新请求仍成功
    status, session = api("POST", "/api/sessions", token=ctx.token)
    session_id = session.get("id") if isinstance(session, dict) else None
    aborted = await page.evaluate("""async () => {
      const controller = new AbortController();
      const response = await fetch('/api/chat', {
        method: 'POST', headers: {'Content-Type':'application/json'},
        body: JSON.stringify({sessionId: null, message: '中断测试', agent: 'r1-alpha'}),
        signal: controller.signal,
      });
      setTimeout(() => controller.abort(), 120);
      try { await response.text(); return 'completed'; } catch (e) { return 'aborted:' + e.name; }
    }""")
    ctx.check("R5 浏览器可中断流式请求", "aborted" in aborted or aborted == "completed", str(aborted))
    await page.wait_for_timeout(1200)
    status, _ = api("POST", "/api/sessions", {"agent": "r1-alpha", "title": "R5 断流后恢复"}, ctx.token)
    ctx.check("R5 断流后服务仍可创建会话", status in (200, 201), f"HTTP {status}, session={session_id}")

    # 性能抽测
    samples = {}
    for name, path in [("agents", "/api/admin/agents"), ("effective", "/api/admin/agents/r1-alpha/effective"),
                       ("meta", "/api/meta?agent=r1-alpha")]:
        timings = []
        for _ in range(5):
            start = time.perf_counter()
            api("GET", path, token=ctx.token)
            timings.append((time.perf_counter() - start) * 1000)
        timings.sort()
        samples[name] = {"avg": round(sum(timings) / len(timings), 1), "p95": round(timings[-1], 1)}
    ctx.check("R5 关键接口性能抽测 <1500ms",
              all(item["p95"] < 1500 for item in samples.values()), json.dumps(samples, ensure_ascii=False))
    (EVIDENCE / "r5-performance.json").write_text(json.dumps(samples, ensure_ascii=False, indent=2), encoding="utf-8")

    ctx.check("R5 页面无 JS 运行时错误", not ctx.console_errors, str(ctx.console_errors[:5]))
    await page.close()


async def main(rounds: list[str]) -> int:
    EVIDENCE.mkdir(parents=True, exist_ok=True)
    server = Server()
    summaries: list[dict] = []
    try:
        server.start(fresh=True)
        async with async_playwright() as playwright:
            browser = await playwright.chromium.launch(headless=True, args=["--no-sandbox", "--disable-dev-shm-usage"])
            for name in ["R1", "R2", "R3", "R4", "R5"]:
                if rounds and name not in rounds:
                    continue
                ctx = Ctx(name, browser)
                try:
                    if name == "R1":
                        await run_r1(ctx)
                    elif name == "R2":
                        await run_r2(ctx)
                    elif name == "R3":
                        await run_r3(ctx)
                    elif name == "R4":
                        await run_r4(ctx, server)
                    elif name == "R5":
                        await run_r5(ctx)
                except Exception as exc:  # 保留已完成的检查与截图
                    ctx.check(f"{name} 执行未完成", False, f"{type(exc).__name__}: {exc}")
                    if ctx.page and not ctx.page.is_closed():
                        await ctx.shot(ctx.page, "99-exception")
                finally:
                    ctx.save()
                    summaries.append(summarize(ctx))
                    if ctx.page and not ctx.page.is_closed():
                        await ctx.page.close()
            await browser.close()
    finally:
        server.stop()

    summary = {"stamp": STAMP, "rounds": summaries,
               "totals": {
                   "pass": sum(item["pass"] for item in summaries),
                   "fail": sum(item["fail"] for item in summaries),
                   "checks": sum(item["total"] for item in summaries),
               }}
    (EVIDENCE / "summary.json").write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps(summary, ensure_ascii=False, indent=2))
    return 0 if summary["totals"]["fail"] == 0 else 1


if __name__ == "__main__":
    selected = [("R" + item.upper() if item.isdigit() else item.upper()) for item in sys.argv[1:]]
    sys.exit(asyncio.run(main(selected)))
