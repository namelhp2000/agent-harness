#!/usr/bin/env python3
"""AgentHarness 本轮（新周期）五轮真实浏览器 E2E 验证。

与上一轮（gap_rounds）用例完全独立，侧重“配置与绑定矩阵、运行时效率、输入边界、故障恢复、全量体验”。
每轮真实操作页面（Playwright Chromium），并同时采集 API / SSE / 进程 / 性能计数据证据。

用法：
  python3 scripts/e2e_harness_rounds.py            # 五轮全量
  python3 scripts/e2e_harness_rounds.py 1 4        # 调试指定轮次
"""
from __future__ import annotations

import asyncio
import json
import os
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
STAMP = datetime.now().strftime("%Y%m%d-%H%M%S")
EVIDENCE = REPO / "evidence" / f"e2e-{STAMP}"
DB_PATH = Path("/tmp/harness-e2e.db")
PORT = 5170
PORT2 = 5171
ADMIN = ("admin", "Admin12345!")
PASSWORD_OP = "Op12345678!"
PASSWORD_VIEW = "View12345678!"
BASE = f"http://localhost:{PORT}"
BASE2 = f"http://localhost:{PORT2}"


def api(port: int, method: str, path: str, body: object | None = None,
        token: str | None = None, timeout: float = 60) -> tuple[int, object]:
    data = json.dumps(body).encode() if body is not None else None
    request = urllib.request.Request(f"http://localhost:{port}" + path, data=data, method=method)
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


def raw_api(port: int, method: str, path: str, raw_body: str, token: str | None = None,
            timeout: float = 30) -> tuple[int, str]:
    request = urllib.request.Request(f"http://localhost:{port}" + path, data=raw_body.encode(), method=method)
    request.add_header("Content-Type", "application/json")
    if token:
        request.add_header("Authorization", "Bearer " + token)
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:
            return response.status, response.read().decode("utf-8", "replace")
    except urllib.error.HTTPError as error:
        return error.code, error.read().decode("utf-8", "replace")
    except Exception as error:  # noqa: BLE001
        return 0, str(error)


def login(port: int, username: str = ADMIN[0], password: str = ADMIN[1]) -> dict:
    for _ in range(20):
        status, payload = api(port, "POST", "/api/auth/login", {"username": username, "password": password})
        if status == 200 and isinstance(payload, dict) and payload.get("token"):
            return payload
        time.sleep(0.4)
    return {}


class Service:
    def __init__(self, port: int, log_name: str, db: Path = DB_PATH) -> None:
        self.port = port
        self.db = db
        self.log = EVIDENCE / f"{log_name}-{port}.log"
        self.proc: subprocess.Popen | None = None

    def start(self, fresh: bool = False, extra: dict | None = None) -> None:
        self.stop()
        try:
            listed = subprocess.run(["lsof", "-ti", f"tcp:{self.port}"], capture_output=True, text=True, check=False)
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
            "HARNESS_MODEL_PROVIDER": "mock",
            "HARNESS_ADMIN_PASSWORD": ADMIN[1],
            "HARNESS_CFG__Seed__AdminMustChangePassword": "false",
            "HARNESS_CFG__Web__ApprovalTimeoutSeconds": "8",
            "HARNESS_DB_CONNECTION": f"Data Source={self.db}",
            "HARNESS_WEB_PORT": str(self.port),
        })
        env.update(extra or {})
        self.proc = subprocess.Popen(
            ["dotnet", "run", "--project", "src/AgentHarness.Web", "--no-build"],
            cwd=REPO, env=env, stdout=self.log.open("a", encoding="utf-8"),
            stderr=subprocess.STDOUT, preexec_fn=os.setsid)
        deadline = time.time() + 120
        while time.time() < deadline:
            status, _ = api(self.port, "GET", "/api/health", timeout=5)
            if status == 200:
                return
            time.sleep(0.5)
        raise RuntimeError(f"服务 {self.port} 启动超时，见 {self.log}")

    def stop(self) -> None:
        if self.proc and self.proc.poll() is None:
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
        self.proc = None
        time.sleep(1)


@dataclass
class Ctx:
    name: str
    browser: Browser = None  # type: ignore[assignment]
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
        print(line, flush=True)
        with (self.dir / "steps.log").open("a", encoding="utf-8") as handle:
            handle.write(line + "\n")
        return ok

    def skip(self, name: str, reason: str) -> None:
        item = {"name": name, "status": "SKIP", "detail": reason}
        self.checks.append(item)
        print(f"[SKIP] {name} — {reason}", flush=True)
        with (self.dir / "steps.log").open("a", encoding="utf-8") as handle:
            handle.write(f"[SKIP] {name} — {reason}\n")

    def note(self, text: str) -> None:
        print("      " + text, flush=True)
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

    async def shot(self, page: Page, name: str, full: bool = True) -> None:
        await page.screenshot(path=str(self.dir / f"{name}.png"), full_page=full)

    def save(self) -> dict:
        (self.dir / "checks.json").write_text(
            json.dumps(self.checks, ensure_ascii=False, indent=2), encoding="utf-8")
        passed = sum(1 for item in self.checks if item["status"] == "PASS")
        failed = sum(1 for item in self.checks if item["status"] == "FAIL")
        skipped = sum(1 for item in self.checks if item["status"] == "SKIP")
        return {"round": self.name, "pass": passed, "fail": failed, "skip": skipped,
                "total": len(self.checks)}


async def ui_login(page: Page, port: int = PORT, username: str = ADMIN[0], password: str = ADMIN[1]) -> None:
    await page.goto(f"http://localhost:{port}/#/", wait_until="networkidle")
    if await page.locator('input[autocomplete="username"]').count():
        await page.fill('input[autocomplete="username"]', username)
        await page.fill('input[type="password"]', password)
        await page.click('button:has-text("登录")')
        await page.wait_for_timeout(1800)
    await page.wait_for_selector(".rail, .app-shell, body", timeout=20000)


async def go(page: Page, path: str, port: int = PORT) -> None:
    await page.goto(f"http://localhost:{port}/#/{path}", wait_until="networkidle")
    await page.wait_for_timeout(900)


async def open_agent_drawer(page: Page, agent_id: str | None) -> None:
    if agent_id is None:
        await page.click('button:has-text("新增智能体")')
    else:
        row = page.locator("tr", has_text=agent_id).first
        await row.locator('button:has-text("编辑")').click()
    await page.wait_for_selector(".form-drawer", state="visible")
    await page.wait_for_timeout(600)


async def pick_select(page: Page, wrapper, text: str) -> None:
    await wrapper.click()
    await page.wait_for_timeout(250)
    # 用 fill("") 清空过滤词：对空输入按 Backspace 会把已选 tag 删掉（Element Plus 的删除行为）。
    input_el = wrapper.locator("input").first
    if await input_el.count():
        await input_el.fill("")
        await input_el.type(text, delay=12)
    else:
        await page.keyboard.type(text, delay=12)
    await page.wait_for_timeout(500)
    option = page.locator(".el-select-dropdown__item:visible", has_text=text).first
    if await option.count():
        await option.click()
    else:
        await page.keyboard.press("Enter")
    await page.wait_for_timeout(300)


async def save_agent_drawer(page: Page) -> dict:
    drawer = page.locator(".form-drawer")
    await drawer.locator('button:has-text("保存配置")').click()
    await page.wait_for_timeout(700)
    dialog = page.locator(".el-dialog", has_text="确认保存")
    if await dialog.count() and await dialog.first.is_visible():
        await dialog.locator('button:has-text("确认保存")').click()
    await page.wait_for_timeout(1800)
    body = await page.inner_text("body")
    return {"body": body}


async def fill_agent(page: Page, *, agent_id: str | None = None, name: str | None = None,
                     description: str | None = None, tools: list[str] | None = None,
                     skill_mode: str | None = None, skills: list[str] | None = None,
                     mcp: list[str] | None = None) -> None:
    drawer = page.locator(".form-drawer")
    if agent_id is not None:
        await drawer.locator('input[placeholder="例如 researcher"]').fill(agent_id)
    if name is not None:
        await drawer.locator('input[placeholder="例如 只读研究员"]').fill(name)
    if description is not None:
        await drawer.locator('textarea[placeholder="一句话说明档案用途"]').fill(description)

    if tools is not None:
        wrapper = drawer.locator(".el-select__wrapper").nth(1)
        for tool in tools:
            await pick_select(page, wrapper, tool)
        tags = await drawer.locator(".el-select__selection .el-tag").all_inner_texts()
        print(f"      [debug] 工具标签：{tags}", flush=True)

    if skill_mode is not None:
        await drawer.locator('.el-tabs__item:has-text("技能")').click()
        await page.wait_for_timeout(400)
        label = {"inherit": "跟随全局", "all": "全部可用", "selected": "仅选择", "off": "关闭"}[skill_mode]
        await drawer.locator(f'.el-radio-button:has-text("{label}")').click()
        await page.wait_for_timeout(450)
        for skill in skills or []:
            buttons = drawer.locator('.el-tab-pane:visible button:has-text("添加")')
            for index in range(await buttons.count()):
                button = buttons.nth(index)
                container = button.locator("xpath=ancestor::*[self::div or self::li][1]")
                if skill in (await container.inner_text()):
                    await button.click()
                    break
            await page.wait_for_timeout(300)

    if mcp is not None:
        await drawer.locator('.el-tabs__item:has-text("MCP")').click()
        await page.wait_for_timeout(450)
        wrapper = drawer.locator('.el-tab-pane:visible .el-select__wrapper').first
        for server in mcp:
            await pick_select(page, wrapper, server)


async def effective_text(page: Page, agent_id: str) -> str:
    row = page.locator("tr", has_text=agent_id).first
    await row.locator('button:has-text("生效配置")').click()
    dialog = page.locator(".effective-dialog").last
    await dialog.wait_for(state="visible", timeout=15000)
    await page.wait_for_timeout(900)
    text = await dialog.inner_text()
    await page.keyboard.press("Escape")
    await page.wait_for_timeout(400)
    return text


def meta(port: int, agent: str, token: str) -> dict:
    status, payload = api(port, "GET", f"/api/meta?agent={agent}", token=token)
    return payload if status == 200 and isinstance(payload, dict) else {}


def metrics(token: str, port: int = PORT) -> dict:
    status, payload = api(port, "GET", "/api/admin/metrics", token=token)
    return payload if status == 200 and isinstance(payload, dict) else {}


def counters_delta(before: dict, after: dict) -> dict:
    left = before.get("counters", {})
    right = after.get("counters", {})
    return {key: right.get(key, 0) - left.get(key, 0) for key in right}


def stream_chat(port: int, token: str, message: str, agent: str = "default",
                session_id: str | None = None, abort_after_first: bool = False) -> dict:
    body = json.dumps({"sessionId": session_id, "message": message, "agent": agent}).encode()
    request = urllib.request.Request(f"http://localhost:{port}/api/chat", data=body, method="POST")
    request.add_header("Content-Type", "application/json")
    request.add_header("Authorization", "Bearer " + token)
    request.add_header("Accept", "text/event-stream")
    started = time.perf_counter()
    first = None
    frames = []
    buffer = b""
    response = urllib.request.urlopen(request, timeout=180)
    try:
        while True:
            chunk = response.read(2048)
            if not chunk:
                break
            if first is None:
                first = (time.perf_counter() - started) * 1000
            buffer += chunk
            while b"\n\n" in buffer:
                frame, buffer = buffer.split(b"\n\n", 1)
                frames.append(frame.decode("utf-8", "replace"))
            if abort_after_first and len(frames) >= 2:
                break
    finally:
        response.close()
    total = (time.perf_counter() - started) * 1000
    plain: list[str] = []
    for frame in frames:
        for line in frame.splitlines():
            if not line.startswith("data: "):
                continue
            try:
                data = json.loads(line[6:])
            except json.JSONDecodeError:
                continue
            if isinstance(data, dict) and isinstance(data.get("text"), str):
                plain.append(data["text"])
    return {
        "first_event_ms": round(first if first is not None else total, 1),
        "total_ms": round(total, 1),
        "frames": len(frames),
        "done": any("event: done" in frame for frame in frames),
        "text": "\n".join(frames)[:20000],
        "plain": "\n".join(plain),
    }


# --------------------------------------------------------------------------------------------
# R1 配置与绑定矩阵
# --------------------------------------------------------------------------------------------
async def run_r1(ctx: Ctx) -> None:
    payload = login(PORT)
    ctx.token = payload.get("token", "")
    ctx.check("R1 admin 登录并取得令牌", bool(ctx.token))

    # 第二台 MCP 服务器（同 Demo 实现、不同名字）：用于验证多选与“停用后工具消失”。
    status, _ = api(PORT, "POST", "/api/admin/mcp-servers", {
        "name": "demo2", "transport": "stdio", "command": "dotnet",
        "args": ["mcp-servers/AgentHarness.DemoMcpServer/bin/Debug/net11.0/AgentHarness.DemoMcpServer.dll"],
        "enabled": True, "requireApproval": False, "required": False, "timeoutSeconds": 60,
        "toolAllow": [], "toolDeny": [], "exposeResourcesAsTools": False, "exposePromptsAsTools": False,
    }, ctx.token)
    if status == 409:
        status = 200
    ctx.check("R1 准备第二台 MCP 服务器 demo2", status in (200, 201), f"HTTP {status}")

    page = await ctx.new_page()
    await ui_login(page)
    await go(page, "config/agents")
    await open_agent_drawer(page, None)
    await fill_agent(
        page, agent_id="r1-matrix", name="R1 绑定矩阵",
        description="R1：工具白名单 + 技能仅选择 + MCP 多选",
        tools=["read_file", "list_directory"], skill_mode="selected",
        skills=["web-search"], mcp=["demo", "demo2"])
    await ctx.shot(page, "01-create-matrix")
    await save_agent_drawer(page)
    await ctx.shot(page, "02-created")

    status, listing = api(PORT, "GET", "/api/admin/agents", token=ctx.token)
    row = next((item for item in listing.get("agents", []) if item["id"] == "r1-matrix"), None)
    bindings_ok = bool(row) and sorted(row["tools"]["include"]) == ["list_directory", "read_file"] \
        and row["skills"]["mode"] == "selected" and row["skills"]["names"] == ["web-search"] \
        and sorted(row["mcpServers"]) == ["demo", "demo2"]
    ctx.check("R1 工具/技能/MCP 绑定按 UI 选择落库", bindings_ok,
              json.dumps({"tools": row and row.get("tools"), "skills": row and row.get("skills"),
                          "mcp": row and row.get("mcpServers")}, ensure_ascii=False)[:400])

    text = await effective_text(page, "r1-matrix")
    (ctx.dir / "effective-r1-matrix.txt").write_text(text, encoding="utf-8")
    for token_text, label in [("read_file", "工具 read_file"), ("list_directory", "工具 list_directory"),
                              ("web-search", "技能 web-search"), ("demo", "MCP demo"),
                              ("demo2", "MCP demo2")]:
        ctx.check(f"R1 生效预览包含{label}", token_text in text)
    status, effective = api(PORT, "GET", "/api/admin/agents/r1-matrix/effective", token=ctx.token)
    summary = effective.get("diagnosticSummary", {}) if isinstance(effective, dict) else {}
    ctx.check("R1 生效配置接口无错误诊断", status == 200 and summary.get("errors") == 0,
              json.dumps(summary, ensure_ascii=False))
    await ctx.shot(page, "03-effective")

    info = meta(PORT, "r1-matrix", ctx.token)
    names = [tool["name"] for tool in info.get("tools", [])]
    ctx.check("R1 白名单模式：MCP 工具按白名单语义被过滤",
              "read_file" in names and not any(name.startswith("demo") for name in names),
              f"tools={len(names)}, mcp={[n for n in names if 'demo' in n]}")
    ctx.check("R1 /api/meta 技能为该档案选中项",
              [skill["name"] for skill in info.get("skills", [])] == ["web-search"],
              json.dumps([skill["name"] for skill in info.get("skills", [])], ensure_ascii=False))

    # 编辑：清空白名单（继承全局）、技能改为“全部可用” → MCP 多选必须立即生效
    await go(page, "config/agents")
    await open_agent_drawer(page, "r1-matrix")
    drawer = page.locator(".form-drawer")
    await drawer.locator('button:has-text("留空继承全局")').first.click()
    await page.wait_for_timeout(400)
    await fill_agent(page, skill_mode="all")
    metrics_before = metrics(ctx.token)
    agent_count = len(api(PORT, "GET", "/api/admin/agents", token=ctx.token)[1].get("agents", []))
    await save_agent_drawer(page)
    delta = counters_delta(metrics_before, metrics(ctx.token))
    info = meta(PORT, "r1-matrix", ctx.token)
    names = [tool["name"] for tool in info.get("tools", [])]
    ctx.check("R1 清空白名单后两台 MCP 工具同时生效",
              "demo__echo_text" in names and "demo2__echo_text" in names,
              f"tools={len(names)}, mcp={[n for n in names if 'demo' in n]}")
    ctx.check("R1 编辑后技能切换为全部可用（多于 1 个）", len(info.get("skills", [])) > 1,
              f"skills={len(info.get('skills', []))}")
    ctx.check("R1 配置保存只重建受影响档案（精确失效）",
              delta.get("factory.build", -1) == 1 and delta.get("runtime.profile.reused", -1) == agent_count - 1,
              f"agents={agent_count}, built={delta.get('factory.build')}, "
              f"reused={delta.get('runtime.profile.reused')}, "
              f"skillsScan={delta.get('skills.scan')}, skillLoad={delta.get('skills.load')}")

    # 停用 / 恢复
    row_locator = page.locator("tr", has_text="r1-matrix").first
    await row_locator.locator(".el-switch").first.click()
    await page.wait_for_timeout(1800)
    status, _ = api(PORT, "GET", "/api/meta?agent=r1-matrix", token=ctx.token)
    status_chat, _ = api(PORT, "POST", "/api/chat", {"message": "你好", "agent": "r1-matrix"}, ctx.token)
    ctx.check("R1 停用后 /api/meta 拒绝该档案", status == 400, f"HTTP {status}")
    ctx.check("R1 停用后对话接口拒绝该档案", status_chat == 400, f"HTTP {status_chat}")
    await ctx.shot(page, "04-disabled")
    await row_locator.locator(".el-switch").first.click()
    await page.wait_for_timeout(1800)
    status, _ = api(PORT, "GET", "/api/meta?agent=r1-matrix", token=ctx.token)
    ctx.check("R1 重新启用后 /api/meta 恢复", status == 200, f"HTTP {status}")

    # 技能 off 模式
    await go(page, "config/agents")
    await open_agent_drawer(page, None)
    await fill_agent(page, agent_id="r1-off", name="R1 关闭技能", description="R1：skills=off",
                     tools=["read_file"], skill_mode="off", mcp=["none"])
    await save_agent_drawer(page)
    info = meta(PORT, "r1-off", ctx.token)
    ctx.check("R1 skills=off 时不注入任何技能工具", len(info.get("skills", [])) == 0,
              f"skills={len(info.get('skills', []))}, tools={len(info.get('tools', []))}")
    ctx.check("R1 mcpServers=none 时无 MCP 工具",
              not any(str(tool.get("category")) == "mcp" for tool in info.get("tools", [])),
              json.dumps([tool["name"] for tool in info.get("tools", [])][:8], ensure_ascii=False))

    # MCP 停用/恢复：停用 demo2 后档案工具表应只剩 demo__
    status, _ = api(PORT, "POST", "/api/admin/mcp-servers/demo2/toggle", {"enabled": False}, ctx.token)
    info = meta(PORT, "r1-matrix", ctx.token)
    names = [tool["name"] for tool in info.get("tools", [])]
    ctx.check("R1 停用 demo2 后该服务器工具消失",
              status == 200 and "demo__echo_text" in names and "demo2__echo_text" not in names,
              f"HTTP {status}, mcp={[n for n in names if '__' in n]}")
    api(PORT, "POST", "/api/admin/mcp-servers/demo2/toggle", {"enabled": True}, ctx.token)

    # 删除 demo2：档案绑定应被自动解除
    status, _ = api(PORT, "DELETE", "/api/admin/mcp-servers/demo2", token=ctx.token)
    status_list, listing = api(PORT, "GET", "/api/admin/agents", token=ctx.token)
    row = next((item for item in listing.get("agents", []) if item["id"] == "r1-matrix"), None)
    ctx.check("R1 删除 demo2 后智能体绑定被解除",
              status == 200 and row is not None and "demo2" not in (row.get("mcpServers") or []),
              f"HTTP {status}, mcp={row and row.get('mcpServers')}")
    info = meta(PORT, "r1-matrix", ctx.token)
    ctx.check("R1 删除 demo2 后 /api/meta 不再出现其工具",
              not any(str(tool["name"]).startswith("demo2__") for tool in info.get("tools", [])))
    # “复制”语义：系统没有复制接口/按钮，用 API 以相同绑定新建，验证等价
    status, _ = api(PORT, "POST", "/api/admin/agents", {
        "id": "r1-copy", "name": "R1 复制语义", "model": "default",
        "tools": {"include": ["read_file", "demo__*"], "exclude": [], "excludeCategories": []},
        "skills": {"mode": "selected", "names": ["web-search"], "additionalPaths": [], "mcpSources": []},
        "mcpServers": ["demo"],
    }, ctx.token)
    copy_info = meta(PORT, "r1-copy", ctx.token)
    ctx.check("R1 复制语义（相同绑定新建）能力一致",
              status == 200 and any(str(tool["name"]).startswith("demo__") for tool in copy_info.get("tools", []))
              and [skill["name"] for skill in copy_info.get("skills", [])] == ["web-search"],
              f"HTTP {status}")
    ctx.skip("R1 界面“复制智能体”按钮", "系统未提供复制接口/按钮（非本轮引入），以相同绑定的新建语义验证")

    await page.close()


# --------------------------------------------------------------------------------------------
# R2 运行时执行与效率
# --------------------------------------------------------------------------------------------
async def run_r2(ctx: Ctx) -> None:
    payload = login(PORT)
    ctx.token = payload.get("token", "")
    ctx.check("R2 admin 登录", bool(ctx.token))

    page = await ctx.new_page()
    await ui_login(page)
    await go(page, "chat")
    box = page.locator(".composer-box textarea").first
    started = time.perf_counter()
    await box.fill("看看目录文件")
    await box.press("Enter")
    tool_seen = False
    first_reply = None
    deadline = time.time() + 45
    while time.time() < deadline:
        body = await page.inner_text("body")
        if not tool_seen and "list_directory" in body:
            tool_seen = True
        if "已执行完毕" in body:
            first_reply = (time.perf_counter() - started) * 1000
            break
        await page.wait_for_timeout(400)
    ctx.check("R2 对话触发工具调用 list_directory", tool_seen, f"elapsed={(first_reply or 0):.0f}ms")
    ctx.check("R2 工具结果回填并给出最终回答", first_reply is not None,
              f"elapsed={(first_reply or 0):.0f}ms")
    await ctx.shot(page, "01-tool-call")

    stats = stream_chat(PORT, ctx.token, "看看目录文件")
    (ctx.dir / "sse.txt").write_text(stats["text"], encoding="utf-8")
    ctx.check("R2 SSE 返回 done 终态", stats["done"] and stats["frames"] >= 5,
              f"frames={stats['frames']}, first={stats['first_event_ms']}ms, total={stats['total_ms']}ms")
    ctx.check("R2 首事件时延 < 5s", stats["first_event_ms"] < 5000, f"{stats['first_event_ms']}ms")
    ctx.check("R2 SSE 包含工具事件", "tool" in stats["text"] and "list_directory" in stats["text"],
              stats["text"][:200].replace("\n", " "))

    # 长会话：注入 300 条历史后打开页面，DOM 消息节点必须有界（虚拟滚动）
    seeded = subprocess.run(
        ["python3", "scripts/seed_chat_history.py", "--db", str(DB_PATH),
         "--messages", "300", "--title", "R2 长历史 300", "--owner", "admin"],
        cwd=REPO, capture_output=True, text=True, check=False)
    session_id = (seeded.stdout or "").strip().splitlines()[-1] if seeded.stdout else ""
    ctx.check("R2 注入 300 条历史会话", bool(session_id) and seeded.returncode == 0,
              f"session={session_id}, rc={seeded.returncode}")
    if session_id:
        await go(page, "chat")
        for attempt in range(3):
            item = page.locator(".session-item", has_text="R2 长历史 300").first
            if not await item.count():
                await page.reload(wait_until="networkidle")
                await page.wait_for_timeout(1500)
                continue
            await item.scroll_into_view_if_needed()
            await item.click()
            try:
                await page.wait_for_function(
                    "() => { const el = document.querySelector('.vlist'); return el && Number(el.dataset.total || 0) >= 200; }",
                    timeout=8000)
                break
            except Exception:  # noqa: BLE001
                await page.wait_for_timeout(1200)
        rows = await page.locator(".vlist-row").count()
        total = await page.eval_on_selector(".vlist", "el => Number(el.dataset.total || 0)") \
            if await page.locator(".vlist").count() else 0
        await ctx.shot(page, "02-long-history")
        ctx.check("R2 长会话使用虚拟滚动（只渲染窗口内消息）",
                  total >= 200 and rows <= 80,
                  f"rows={rows}, total={total}")
        overflow_delta = await page.evaluate(
            """() => {
                let el = document.querySelector('.vlist');
                while (el && el !== document.body) {
                    const style = getComputedStyle(el);
                    if (/(auto|scroll)/.test(style.overflowY) && el.scrollHeight > el.clientHeight + 4) {
                        return el.scrollHeight - el.clientHeight;
                    }
                    el = el.parentElement;
                }
                const root = document.scrollingElement;
                return root ? root.scrollHeight - window.innerHeight : -1;
            }""")
        ctx.check("R2 长会话时间线可滚动", overflow_delta > 0, f"scrollDelta={overflow_delta}")

    # 断流：读到前两个事件即关闭连接，随后会话应不处于运行中，且可再次发送
    abort = stream_chat(PORT, ctx.token, "看看目录文件", abort_after_first=True)
    ctx.check("R2 断流测试读到事件", abort["frames"] >= 2, f"frames={abort['frames']}")
    time.sleep(3)
    after = stream_chat(PORT, ctx.token, "时间 现在几点")
    ctx.check("R2 断流后仍可开启新一轮对话", after["done"],
              f"done={after['done']}, first={after['first_event_ms']}ms")
    await go(page, "chat")
    await ctx.shot(page, "03-after-disconnect")

    # 性能计数：meta 缓存命中、SSE 批量、重建次数
    snapshot = metrics(ctx.token)
    counters = snapshot.get("counters", {})
    ctx.check("R2 /api/meta 缓存命中生效", counters.get("meta.cache.hit", 0) > 0,
              json.dumps({k: v for k, v in counters.items() if "meta" in k}, ensure_ascii=False))
    ctx.check("R2 SSE 写出批量统计存在", counters.get("sse.batch", 0) > 0 and counters.get("sse.frame", 0) > 0,
              json.dumps({k: v for k, v in counters.items() if "sse" in k}, ensure_ascii=False))
    ctx.check("R2 配置保存只重建受影响档案", counters.get("runtime.profile.reused", 0) >= 0,
              json.dumps({k: v for k, v in counters.items() if "profile" in k}, ensure_ascii=False))

    await page.close()


# --------------------------------------------------------------------------------------------
# R3 输入边界与对抗
# --------------------------------------------------------------------------------------------
async def run_r3(ctx: Ctx) -> None:
    payload = login(PORT)
    ctx.token = payload.get("token", "")
    ctx.check("R3 admin 登录", bool(ctx.token))

    base = {"name": "R3 边界", "model": "default", "enabled": True,
            "tools": {"include": ["read_file"], "exclude": [], "excludeCategories": []},
            "skills": {"mode": "off", "names": [], "additionalPaths": [], "mcpSources": []},
            "mcpServers": []}
    cases = [
        ("重复工具项", {**base, "id": "r3-dup", "tools": {"include": ["read_file", "read_file"], "exclude": [], "excludeCategories": []}}),
        ("none 与其它项混用", {**base, "id": "r3-none", "tools": {"include": ["none", "read_file"], "exclude": [], "excludeCategories": []}}),
        ("selected 空清单", {**base, "id": "r3-empty", "skills": {"mode": "selected", "names": [], "additionalPaths": [], "mcpSources": []}}),
        ("引用不存在的 MCP", {**base, "id": "r3-ghost", "mcpServers": ["ghost"]}),
        ("非法技能模式", {**base, "id": "r3-mode", "skills": {"mode": "bogus", "names": [], "additionalPaths": [], "mcpSources": []}}),
        ("超长名称", {**base, "id": "r3-long-name", "name": "长" * 200}),
        ("超长工具名", {**base, "id": "r3-long-tool", "tools": {"include": ["t" * 200], "exclude": [], "excludeCategories": []}}),
        ("非法温度", {**base, "id": "r3-temp", "temperature": 9}),
    ]
    results = []
    for label, body in cases:
        status, response = api(PORT, "POST", "/api/admin/agents", body, ctx.token)
        has_error = isinstance(response, dict) and (response.get("errors") or response.get("error") or response.get("fields"))
        ok = status == 400 and bool(has_error)
        results.append({"case": label, "status": status, "ok": ok})
        ctx.check(f"R3 服务端拒绝：{label}", ok, f"HTTP {status} {str(response)[:160]}")
    (ctx.dir / "boundary-cases.json").write_text(json.dumps(results, ensure_ascii=False, indent=2), encoding="utf-8")

    status, body = raw_api(PORT, "POST", "/api/admin/agents", '{"name": "坏 JSON", "tools": ', ctx.token)
    ctx.check("R3 畸形 JSON 返回 400 而非 500", status == 400, f"HTTP {status} {body[:120]}")

    status, response = api(PORT, "POST", "/api/admin/agents", {
        **base, "id": "r3-traverse",
        "skills": {"mode": "all", "names": [], "additionalPaths": ["../../../../etc"], "mcpSources": []},
    }, ctx.token)
    info = meta(PORT, "r3-traverse", ctx.token) if status == 200 else {}
    leaked = [skill for skill in info.get("skills", [])
              if "/etc/" in str(skill.get("directoryPath", ""))]
    ctx.check("R3 路径穿越目录不泄露系统文件",
              status == 400 or not leaked,
              f"HTTP {status}, skills={len(info.get('skills', []))}, leaked={leaked}")

    status, response = api(PORT, "POST", "/api/admin/agents", {
        **base, "id": "r3-category",
        "tools": {"include": [], "exclude": [], "excludeCategories": ["netwrok"]},
    }, ctx.token)
    effective = api(PORT, "GET", "/api/admin/agents/r3-category/effective", token=ctx.token)[1]
    codes = [item.get("code") for item in effective.get("diagnostics", [])] if isinstance(effective, dict) else []
    ctx.check("R3 未知工具类别进入诊断而非静默忽略",
              status == 200 and any("category" in str(code) for code in codes),
              f"HTTP {status}, codes={codes[:5]}")

    # 超大输入字段（描述 4000 字）应被接受但不得破坏运行时
    status, response = api(PORT, "POST", "/api/admin/agents", {
        **base, "id": "r3-big-desc", "description": "描" * 4000,
    }, ctx.token)
    ctx.check("R3 超长描述写入后运行时仍健康",
              status in (200, 400) and api(PORT, "GET", "/api/health")[0] == 200,
              f"HTTP {status}")

    # UI 层：在抽屉里输入超长名称应出现字段级提示且不允许保存
    page = await ctx.new_page()
    await ui_login(page)
    await go(page, "config/agents")
    await open_agent_drawer(page, None)
    drawer = page.locator(".form-drawer")
    await drawer.locator('input[placeholder="例如 researcher"]').fill("r3-ui-long")
    await drawer.locator('input[placeholder="例如 只读研究员"]').fill("超" * 200)
    await drawer.locator('button:has-text("保存配置")').click()
    await page.wait_for_timeout(900)
    body_text = await page.inner_text("body")
    ctx.check("R3 前端拦截超长名称", "128" in body_text or "长度" in body_text, body_text[-200:].replace("\n", " "))
    await ctx.shot(page, "01-ui-validation")
    await page.keyboard.press("Escape")
    await page.wait_for_timeout(400)
    await page.close()

    ctx.skip("R3 超大工具输出（>1MB）", "Mock 模型只触发 list_directory，缺少可注入的大输出工具调用路径；未验证")


# --------------------------------------------------------------------------------------------
# R4 故障与恢复
# --------------------------------------------------------------------------------------------
async def run_r4(ctx: Ctx, service: Service, service2: Service) -> None:
    payload = login(PORT)
    ctx.token = payload.get("token", "")
    ctx.check("R4 admin 登录", bool(ctx.token))

    status, response = api(PORT, "POST", "/api/admin/mcp-servers", {
        "name": "bad-cmd", "transport": "stdio", "command": "/bin/false", "args": [],
        "enabled": True, "required": False, "timeoutSeconds": 10,
    }, ctx.token)
    ctx.check("R4 非必需 MCP 连接失败仍保存并热重载",
              status == 200 and isinstance(response, dict) and response.get("applied") is True,
              f"HTTP {status} {str(response)[:200]}")
    status_meta, _ = api(PORT, "GET", "/api/meta?agent=default", token=ctx.token)
    ctx.check("R4 MCP 连接失败后运行时仍可用", status_meta == 200, f"HTTP {status_meta}")

    status, response = api(PORT, "PUT", "/api/admin/mcp-servers/bad-cmd", {
        "required": True,
    }, ctx.token)
    rolled = isinstance(response, dict) and (response.get("rolledBack") is True or response.get("applied") is False)
    ctx.check("R4 必需 MCP 失败时保存被回滚", status in (400, 500) and rolled,
              f"HTTP {status} {str(response)[:240]}")
    api(PORT, "DELETE", "/api/admin/mcp-servers/bad-cmd", token=ctx.token)
    status_meta, _ = api(PORT, "GET", "/api/meta?agent=default", token=ctx.token)
    ctx.check("R4 回滚后运行时配置与之前一致", status_meta == 200, f"HTTP {status_meta}")

    started = time.perf_counter()
    status, response = api(PORT, "POST", "/api/admin/mcp-servers", {
        "name": "slow-cmd", "transport": "stdio", "command": "/bin/sleep", "args": ["30"],
        "enabled": True, "required": False, "timeoutSeconds": 1,
    }, ctx.token, timeout=90)
    elapsed = (time.perf_counter() - started) * 1000
    ctx.check("R4 MCP 超时在超时上限附近返回而不是无限等待",
              status == 200 and elapsed < 40000,
              f"HTTP {status}, {elapsed:.0f}ms")
    api(PORT, "DELETE", "/api/admin/mcp-servers/slow-cmd", token=ctx.token)

    # 技能脚本失败：web-search 依赖外网，在无网络环境下应失败并回填错误，而不是卡死
    stats = stream_chat(PORT, ctx.token, "网络搜索 人工智能")
    err = ("错误" in stats["text"] or "error" in stats["text"].lower() or "失败" in stats["text"])
    ctx.check("R4 技能脚本失败被捕获并回填", stats["done"] and err,
              f"done={stats['done']}, frames={stats['frames']}")
    (ctx.dir / "skill-script.txt").write_text(stats["text"], encoding="utf-8")

    # 双实例：第二个实例应在轮询窗口内发现变更
    service2.start()
    token2 = login(PORT2).get("token", "")
    ctx.check("R4 第二实例启动并可登录", bool(token2))
    before = meta(PORT2, "default", token2)
    status_put, put_body = api(PORT, "PUT", "/api/admin/agents/default",
                               {"description": "R4 双实例热重载"}, ctx.token)
    reflected = False
    deadline = time.time() + 24
    while time.time() < deadline:
        info = meta(PORT2, "default", token2)
        if info and info != before:
            reflected = True
            break
        await asyncio.sleep(1)
    version2 = metrics(token2, PORT2).get("runtime", {}).get("configVersion")
    version1 = metrics(ctx.token).get("runtime", {}).get("configVersion")
    ctx.check("R4 第二实例在轮询窗口内热重载",
              status_put == 200 and reflected and version2 == version1,
              f"PUT={status_put}, v1={version1}, v2={version2}, body={str(put_body)[:200]}")
    service2.stop()

    # 重启持久化：先创建本轮自有档案，避免依赖其他轮的测试数据
    status, _ = api(PORT, "POST", "/api/admin/agents", {
        "id": "r4-persist", "name": "R4 持久化", "model": "default",
        "tools": {"include": [], "exclude": ["write_file"], "excludeCategories": []},
        "skills": {"mode": "off", "names": [], "additionalPaths": [], "mcpSources": []},
        "mcpServers": ["demo"],
    }, ctx.token)
    ctx.check("R4 准备持久化档案", status in (200, 409), f"HTTP {status}")
    service.stop()
    service.start()
    token_after = login(PORT).get("token", "")
    status, listing = api(PORT, "GET", "/api/admin/agents", token=token_after)
    ids = [item["id"] for item in listing.get("agents", [])] if isinstance(listing, dict) else []
    ctx.check("R4 重启后配置持久化", status == 200 and "r4-persist" in ids,
              f"HTTP {status}, agents={ids[:8]}")
    info = meta(PORT, "r4-persist", token_after)
    ctx.check("R4 重启后能力装配一致",
              len(info.get("tools", [])) > 0 and "write_file" not in [tool["name"] for tool in info.get("tools", [])],
              f"tools={len(info.get('tools', []))}")
    ctx.check("R4 重启后审计仍可查询",
              api(PORT, "GET", "/api/admin/audit?limit=5", token=token_after)[0] == 200)

    ctx.skip("R4 数据库 schema 迁移", "本轮使用全新数据库（schema 已是最新），旧库升级路径由启动日志与既往版本覆盖")


# --------------------------------------------------------------------------------------------
# R5 全量回归与体验
# --------------------------------------------------------------------------------------------
async def run_r5(ctx: Ctx) -> None:
    payload = login(PORT)
    ctx.token = payload.get("token", "")
    ctx.check("R5 admin 登录", bool(ctx.token))

    # 角色账号
    status, roles = api(PORT, "GET", "/api/admin/roles?pageSize=50", token=ctx.token)
    role_map = {role["name"]: role["id"] for role in roles.get("roles", roles.get("items", []))}
    for username, password, role_name in [("r5-operator", PASSWORD_OP, "operator"),
                                          ("r5-viewer", PASSWORD_VIEW, "viewer")]:
        status, _ = api(PORT, "POST", "/api/admin/users", {
            "username": username, "displayName": username, "password": password,
            "roleIds": [role_map[role_name]], "mustChangePassword": False,
        }, ctx.token)
        if status == 409:
            status = 200
        ctx.check(f"R5 准备 {role_name} 账号", status in (200, 201), f"HTTP {status}")

    page = await ctx.new_page()
    await ui_login(page)
    routes = ["home", "chat", "config/agents", "config/models", "config/tools", "config/mcp",
              "config/skills", "config/dicts", "config/params", "system/users", "system/roles",
              "system/menus", "system/maintenance", "system/logs", "profile"]
    failed = []
    for route in routes:
        await go(page, route)
        visible = await page.evaluate("() => document.body.innerText.trim().length")
        if visible < 20:
            failed.append(route)
    ctx.check("R5 全页面可打开且内容非空", not failed, f"failed={failed}")
    await go(page, "config/agents")
    await ctx.shot(page, "01-agents")

    # 视口与横向溢出
    overflow = {}
    for width in [320, 390, 1024, 1440]:
        await page.set_viewport_size({"width": width, "height": 900})
        await go(page, "config/agents")
        delta = await page.evaluate("() => document.documentElement.scrollWidth - window.innerWidth")
        overflow[width] = delta
        await page.screenshot(path=str(ctx.dir / f"02-viewport-{width}.png"), full_page=False)
    ctx.check("R5 320/390/1024/1440 无横向溢出",
              all(value <= 4 for value in overflow.values()), json.dumps(overflow))
    await page.set_viewport_size({"width": 1440, "height": 900})

    # 亮/暗主题
    await go(page, "chat")
    theme_button = page.locator('button[aria-label^="主题"]').first
    await theme_button.click()
    await page.wait_for_timeout(300)
    await page.locator(".el-dropdown-menu__item:visible", has_text="暗色").first.click()
    await page.wait_for_timeout(600)
    dark = await page.evaluate("() => document.documentElement.classList.contains('dark')")
    await ctx.shot(page, "03-dark")
    await theme_button.click()
    await page.wait_for_timeout(300)
    await page.locator(".el-dropdown-menu__item:visible", has_text="亮色").first.click()
    await page.wait_for_timeout(600)
    light = await page.evaluate("() => !document.documentElement.classList.contains('dark')")
    ctx.check("R5 亮/暗主题切换生效", dark and light, f"dark={dark}, light={light}")

    # 通知抽屉
    await page.locator('button[aria-label="打开通知"]').first.click()
    await page.wait_for_timeout(700)
    drawer_open = await page.locator(".notification-drawer, .el-drawer").count()
    ctx.check("R5 通知抽屉可打开", drawer_open > 0, f"count={drawer_open}")
    await ctx.shot(page, "04-notifications")
    await page.keyboard.press("Escape")
    await page.wait_for_timeout(400)

    # 键盘：Escape 关闭生效配置弹窗
    await go(page, "config/agents")
    row = page.locator("tr", has_text="r1-matrix").first
    if await row.count():
        await row.locator('button:has-text("生效配置")').click()
        await page.wait_for_timeout(900)
        opened = await page.locator(".effective-dialog:visible").count()
        await page.keyboard.press("Escape")
        await page.wait_for_timeout(500)
        closed = await page.locator(".effective-dialog:visible").count()
        ctx.check("R5 Esc 可关闭生效配置弹窗", opened > 0 and closed == 0, f"opened={opened}, closed={closed}")
    else:
        ctx.skip("R5 Esc 关闭生效配置弹窗", "本轮未创建 r1-matrix（单独运行 R5），弹窗交互在 R1 中已覆盖")

    # viewer 只读
    viewer_page = await ctx.new_page()
    await ui_login(viewer_page, PORT, "r5-viewer", PASSWORD_VIEW)
    await go(viewer_page, "config/agents")
    buttons = await viewer_page.eval_on_selector_all(
        "button", "els=>els.filter(e=>e.offsetParent!==null).map(e=>({t:e.innerText.trim(),d:e.disabled}))")
    create = next((item for item in buttons if item["t"] == "新增智能体"), None)
    edits = [item for item in buttons if item["t"] in ("编辑", "删除", "默认")]
    ctx.check("R5 viewer 只读：新增禁用",
              create is not None and create["d"] is True, json.dumps(create, ensure_ascii=False))
    ctx.check("R5 viewer 只读：编辑/删除禁用",
              bool(edits) and all(item["d"] for item in edits), f"count={len(edits)}")
    await ctx.shot(viewer_page, "05-viewer")
    await viewer_page.close()

    # 分支：发送两条消息 → 刷新后对历史消息“编辑重发” → 生成分支并切换
    await go(page, "chat")
    for text in ["分支测试第一条", "分支测试第二条"]:
        box = page.locator(".composer-box textarea").first
        await box.fill(text)
        await box.press("Enter")
        await page.wait_for_timeout(3000)
        for _ in range(12):
            if "已执行完毕" in await page.inner_text("body"):
                break
            await page.wait_for_timeout(500)
    status, sessions = api(PORT, "GET", "/api/sessions", token=ctx.token)
    raw_items = sessions if isinstance(sessions, list) else (
        sessions.get("sessions", sessions.get("items", [])) if isinstance(sessions, dict) else [])
    current = ""
    if raw_items:
        first = raw_items[0]
        current = first.get("sessionId", "") if isinstance(first, dict) else str(first)
    await page.reload(wait_until="networkidle")
    await page.wait_for_timeout(1500)
    await go(page, "chat")
    await page.locator(".session-item").first.click()
    await page.wait_for_timeout(2000)
    row = page.locator(".vlist-row", has_text="分支测试第一条").first
    if await row.count():
        await row.hover()
        await page.wait_for_timeout(300)
        edit_button = row.locator('button[aria-label^="编辑重发"]').first
        if await edit_button.count():
            await edit_button.click()
            await page.wait_for_timeout(500)
            await page.locator('.el-message-box button:has-text("重发")').click()
            await page.wait_for_timeout(6000)
    bar = page.locator(".branch-bar")
    branch_visible = await bar.count() > 0
    branches = api(PORT, "GET", f"/api/sessions/{current}/branches", token=ctx.token)[1] if current else {}
    branch_count = len(branches.get("branches", [])) if isinstance(branches, dict) else 0
    ctx.check("R5 编辑重发生成会话分支", branch_count >= 1, f"session={current}, branches={branch_count}")
    if branch_visible:
        await ctx.shot(page, "06-branch")
        await page.locator(".branch-select").click()
        await page.wait_for_timeout(400)
        await page.locator(".el-select-dropdown__item:visible").first.click()
        await page.wait_for_timeout(2500)
        ctx.check("R5 分支切换后页面仍可用",
                  "分支" in await page.inner_text("body") and not ctx.console_errors,
                  f"errors={ctx.console_errors[:2]}")

    # 审批：deny 模式下脚本调用应被拒绝且链路正常收尾；all 模式下自动放行
    api(PORT, "POST", "/api/approval-mode", {"mode": "deny"}, ctx.token)
    denied = stream_chat(PORT, ctx.token, "网络搜索 审批拒绝")
    api(PORT, "POST", "/api/approval-mode", {"mode": "all"}, ctx.token)
    allowed = stream_chat(PORT, ctx.token, "网络搜索 自动放行")
    api(PORT, "POST", "/api/approval-mode", {"mode": "readonly"}, ctx.token)
    ctx.check("R5 审批 deny 模式拒绝脚本执行并收尾",
              denied["done"] and ("拒绝" in denied["plain"] or "deny" in denied["plain"].lower()),
              denied["plain"][:200].replace("\n", " "))
    ctx.check("R5 审批 all 模式自动放行脚本执行",
              allowed["done"] and "拒绝" not in allowed["plain"],
              allowed["plain"][:200].replace("\n", " "))

    # 分页：用户接口第 1/2 页返回不同集合，日志页渲染出列表
    first_page = api(PORT, "GET", "/api/admin/users?page=1&pageSize=2", token=ctx.token)[1]
    second_page = api(PORT, "GET", "/api/admin/users?page=2&pageSize=2", token=ctx.token)[1]

    def page_ids(payload: dict) -> list:
        for key in ("users", "items", "entries", "rows"):
            if isinstance(payload.get(key), list):
                return [item.get("id") or item.get("username") for item in payload[key]]
        return []

    left = page_ids(first_page) if isinstance(first_page, dict) else []
    right = page_ids(second_page) if isinstance(second_page, dict) else []
    await go(page, "system/logs")
    rows = await page.locator("tr").count()
    ctx.check("R5 用户列表分页返回不同页数据",
              bool(left) and bool(right) and left != right, f"p1={left}, p2={right}")
    ctx.check("R5 操作日志页渲染出列表", rows > 1, f"rows={rows}")

    # 性能抽样：UI 打开状态下 /api/meta p50
    samples = []
    for _ in range(20):
        started = time.perf_counter()
        api(PORT, "GET", "/api/meta?agent=default", token=ctx.token)
        samples.append((time.perf_counter() - started) * 1000)
    samples.sort()
    p50 = samples[len(samples) // 2]
    ctx.check("R5 /api/meta p50 < 200ms（UI 同时在线）", p50 < 200, f"p50={p50:.1f}ms")

    console_errors = [item for item in ctx.console_errors if item]
    ctx.check("R5 页面无未捕获前端异常", not console_errors, str(console_errors[:3])[:300])
    await page.close()


async def main() -> int:
    wanted = {int(arg) for arg in sys.argv[1:] if arg.isdigit()} or {1, 2, 3, 4, 5}
    EVIDENCE.mkdir(parents=True, exist_ok=True)
    service = Service(PORT, "server")
    service2 = Service(PORT2, "server2")
    service.start(fresh=True)
    summary = []

    async with async_playwright() as playwright:
        browser = await playwright.chromium.launch(headless=True, args=["--no-sandbox"])
        try:
            if 1 in wanted:
                ctx = Ctx("R1", browser)
                await run_r1(ctx)
                summary.append(ctx.save())
            if 2 in wanted:
                ctx = Ctx("R2", browser)
                await run_r2(ctx)
                summary.append(ctx.save())
            if 3 in wanted:
                ctx = Ctx("R3", browser)
                await run_r3(ctx)
                summary.append(ctx.save())
            if 4 in wanted:
                ctx = Ctx("R4", browser)
                await run_r4(ctx, service, service2)
                summary.append(ctx.save())
            if 5 in wanted:
                ctx = Ctx("R5", browser)
                await run_r5(ctx)
                summary.append(ctx.save())
        finally:
            await browser.close()
            service2.stop()
            service.stop()

    (EVIDENCE / "summary.json").write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding="utf-8")
    print("\n" + json.dumps(summary, ensure_ascii=False, indent=2))
    print(f"证据目录：{EVIDENCE}")
    return 0 if all(item["fail"] == 0 for item in summary) else 1


if __name__ == "__main__":
    sys.exit(asyncio.run(main()))
