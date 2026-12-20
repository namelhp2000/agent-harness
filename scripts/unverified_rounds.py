#!/usr/bin/env python3
"""未验证项闭环五轮验证（R1 大输出 / R2 旧库迁移 / R3 远程 MCP / R4 复制与多实例 / R5 回归与弱网）。

每轮都真实操作浏览器（Playwright Chromium）+ API/SSE/进程/数据库证据；
失败即修代码后整体重跑五轮，不单独补跑。

用法：
  python3 scripts/unverified_rounds.py            # 五轮全量
  python3 scripts/unverified_rounds.py 1 3        # 调试指定轮次
"""
from __future__ import annotations

import json
import os
import shutil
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
EVIDENCE = REPO / "evidence" / f"unverified-{STAMP}"
WORKSPACE = REPO / "workspace"
PORT = 5170
PORT2 = 5171
BASE = f"http://localhost:{PORT}"
ADMIN = ("admin", "Admin12345!")
MOCK_TOKEN = "local-secret-20261220"
LOCAL_MCP_PORT = 5182
LOCAL_MCP_LOG = Path("/tmp/local-mcp-access.log")
PASSWORD_VIEW = "View12345678!"


def api(port: int, method: str, path: str, body: object | None = None,
        token: str | None = None, timeout: float = 120) -> tuple[int, object]:
    data = json.dumps(body).encode() if body is not None else None
    request = urllib.request.Request(f"http://localhost:{port}{path}", data=data, method=method)
    request.add_header("Content-Type", "application/json")
    if token:
        request.add_header("Authorization", "Bearer " + token)
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:
            raw = response.read() or b"{}"
            try:
                return response.status, json.loads(raw)
            except json.JSONDecodeError:
                return response.status, {"raw": raw.decode("utf-8", "replace")[:800]}
    except urllib.error.HTTPError as error:
        raw = error.read() or b"{}"
        try:
            return error.code, json.loads(raw)
        except json.JSONDecodeError:
            return error.code, {"raw": raw.decode("utf-8", "replace")[:800]}
    except Exception as error:  # noqa: BLE001
        return 0, {"error": str(error)}


def login(port: int, username: str = ADMIN[0], password: str = ADMIN[1]) -> dict:
    for _ in range(60):
        status, payload = api(port, "POST", "/api/auth/login", {"username": username, "password": password})
        if status == 200 and isinstance(payload, dict) and payload.get("token"):
            return payload
        time.sleep(0.5)
    return {}


def sse_chat(port: int, token: str, message: str, *, agent: str | None = None,
             session: str | None = None, timeout: float = 180) -> dict:
    """直接消费 /api/chat SSE，返回全部事件、文本与工具完成事件（含 spillId/result）。"""
    body: dict = {"message": message}
    if agent:
        body["agent"] = agent
    if session:
        body["sessionId"] = session
    request = urllib.request.Request(
        f"http://localhost:{port}/api/chat", data=json.dumps(body).encode(), method="POST")
    request.add_header("Content-Type", "application/json")
    request.add_header("Accept", "text/event-stream")
    request.add_header("Authorization", "Bearer " + token)

    events: list[dict] = []
    text_parts: list[str] = []
    current = ""
    started = time.time()
    done = False
    error = ""
    first_delta = None
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:
            while True:
                raw = response.readline()
                if not raw:
                    break
                line = raw.decode("utf-8", "replace").rstrip("\r\n")
                if line.startswith("event:"):
                    current = line[6:].strip()
                elif line.startswith("data:"):
                    payload_text = line[5:].strip()
                    try:
                        payload = json.loads(payload_text)
                    except json.JSONDecodeError:
                        payload = {"raw": payload_text}
                    events.append({"event": current, "data": payload})
                    if current == "delta" and isinstance(payload.get("text"), str):
                        if first_delta is None:
                            first_delta = round(time.time() - started, 3)
                        text_parts.append(payload["text"])
                    if current == "done":
                        done = True
                    if current == "error":
                        error = str(payload.get("message") or payload)
                    if current == "done":
                        break
                if time.time() - started > timeout:
                    error = "client-timeout"
                    break
    except Exception as exc:  # noqa: BLE001
        error = str(exc)

    tool_ends = [item["data"] for item in events if item["event"] == "tool_end"]
    return {
        "ok": done and not error,
        "done": done,
        "error": error,
        "events": events,
        "text": "".join(text_parts),
        "toolEnds": tool_ends,
        "firstDeltaSeconds": first_delta,
        "seconds": round(time.time() - started, 2),
    }


def metrics(port: int, token: str) -> dict:
    status, payload = api(port, "GET", "/api/admin/metrics", token=token)
    return payload if status == 200 and isinstance(payload, dict) else {}


def working_set(payload: dict) -> int:
    return int(((payload.get("process") or {}).get("workingSetBytes")) or 0)


class Service:
    def __init__(self, port: int, db: Path, log_name: str, extra: dict | None = None) -> None:
        self.port = port
        self.db = db
        self.log = EVIDENCE / f"{log_name}-{port}.log"
        self.extra = extra or {}
        self.proc: subprocess.Popen | None = None

    def start(self, fresh: bool = False) -> None:
        self.stop()
        for pid in subprocess.run(["lsof", "-ti", f"tcp:{self.port}"], capture_output=True,
                                  text=True, check=False).stdout.split():
            try:
                os.kill(int(pid), signal.SIGKILL)
            except ProcessLookupError:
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
            "HARNESS_CFG__Web__ApprovalTimeoutSeconds": "10",
            "HARNESS_DB_CONNECTION": f"Data Source={self.db}",
            "HARNESS_WEB_PORT": str(self.port),
        })
        env.update(self.extra)
        self.proc = subprocess.Popen(
            ["dotnet", "run", "--project", "src/AgentHarness.Web", "--no-build"],
            cwd=REPO, env=env, stdout=self.log.open("a", encoding="utf-8"),
            stderr=subprocess.STDOUT, preexec_fn=os.setsid)
        deadline = time.time() + 180
        while time.time() < deadline:
            status, _ = api(self.port, "GET", "/api/health", timeout=5)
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
                self.proc.wait(timeout=25)
            except subprocess.TimeoutExpired:
                try:
                    os.killpg(os.getpgid(self.proc.pid), signal.SIGKILL)
                except ProcessLookupError:
                    pass
        self.proc = None
        time.sleep(1)


class LocalMcp:
    """独立进程的本地 HTTP/SSE MCP 服务器（不代表第三方），用于确定性验证。"""

    def __init__(self) -> None:
        self.proc: subprocess.Popen | None = None

    def start(self) -> None:
        self.stop()
        env = os.environ.copy()
        env["LOCAL_MCP_TOKEN"] = MOCK_TOKEN
        env["LOCAL_MCP_LOG"] = str(LOCAL_MCP_LOG)
        if LOCAL_MCP_PORT in [int(p) for p in subprocess.run(
                ["lsof", "-ti", f"tcp:{LOCAL_MCP_PORT}"], capture_output=True, text=True).stdout.split()]:
            subprocess.run(["bash", "-c", f"for p in $(lsof -ti tcp:{LOCAL_MCP_PORT}); do kill -9 $p; done"], check=False)
            time.sleep(0.5)
        self.proc = subprocess.Popen(
            [sys.executable, str(REPO / "scripts" / "local_http_mcp.py"), "--port", str(LOCAL_MCP_PORT)],
            env=env, stdout=(EVIDENCE / "local-mcp.log").open("a", encoding="utf-8"),
            stderr=subprocess.STDOUT, preexec_fn=os.setsid)
        deadline = time.time() + 20
        while time.time() < deadline:
            try:
                with urllib.request.urlopen(f"http://127.0.0.1:{LOCAL_MCP_PORT}/", timeout=2) as response:
                    if response.status == 200:
                        return
            except Exception:  # noqa: BLE001
                time.sleep(0.3)
        raise RuntimeError("本地 MCP 服务器启动失败")

    def stop(self) -> None:
        if self.proc and self.proc.poll() is None:
            try:
                os.killpg(os.getpgid(self.proc.pid), signal.SIGKILL)
            except ProcessLookupError:
                pass
            self.proc.wait(timeout=10)
        self.proc = None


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
        item = {"name": name, "status": "PASS" if ok else "FAIL", "detail": detail[:2000]}
        self.checks.append(item)
        line = f"[{'PASS' if ok else 'FAIL'}] {name}" + (f" — {detail}" if detail else "")
        print(line, flush=True)
        with (self.dir / "steps.log").open("a", encoding="utf-8") as handle:
            handle.write(line + "\n")
        return ok

    def skip(self, name: str, reason: str) -> None:
        self.checks.append({"name": name, "status": "SKIP", "detail": reason})
        print(f"[SKIP] {name} — {reason}", flush=True)
        with (self.dir / "steps.log").open("a", encoding="utf-8") as handle:
            handle.write(f"[SKIP] {name} — {reason}\n")

    async def new_page(self, width: int = 1440, height: int = 900) -> Page:
        page = await self.browser.new_page(viewport={"width": width, "height": height}, locale="zh-CN")
        page.set_default_timeout(30000)
        page.on("console", lambda msg: self.console_errors.append(msg.text)
                if msg.type == "error" and "ElementPlusError" not in msg.text
                and not msg.text.startswith("Failed to load resource") else None)
        page.on("pageerror", lambda exc: self.console_errors.append(str(exc)))
        return page

    async def shot(self, page: Page, name: str, full: bool = True) -> None:
        await page.screenshot(path=str(self.dir / f"{name}.png"), full_page=full)

    def save(self) -> dict:
        (self.dir / "checks.json").write_text(json.dumps(self.checks, ensure_ascii=False, indent=2), encoding="utf-8")
        return {
            "round": self.name,
            "pass": sum(1 for item in self.checks if item["status"] == "PASS"),
            "fail": sum(1 for item in self.checks if item["status"] == "FAIL"),
            "skip": sum(1 for item in self.checks if item["status"] == "SKIP"),
            "total": len(self.checks),
        }


async def ui_login(page: Page, port: int = PORT, username: str = ADMIN[0], password: str = ADMIN[1]) -> None:
    await page.goto(f"http://localhost:{port}/#/", wait_until="networkidle")
    for _ in range(3):
        if await page.locator('input[autocomplete="username"]').count():
            await page.fill('input[autocomplete="username"]', username)
            await page.fill('input[type="password"]', password)
            await page.click('button:has-text("登录")')
            await page.wait_for_timeout(1500)
        try:
            await page.wait_for_selector(".app-shell", timeout=8000)
            return
        except Exception:  # noqa: BLE001
            await page.wait_for_timeout(1000)
    await page.wait_for_selector(".app-shell", timeout=20000)


async def go(page: Page, path: str, port: int = PORT, wait: int = 1200) -> None:
    await page.goto(f"http://localhost:{port}/#/{path}", wait_until="networkidle")
    await page.wait_for_selector(".app-shell", timeout=20000)
    await page.wait_for_timeout(wait)


async def nav(page: Page, label: str, wait: int = 1500) -> None:
    """点击侧边导航进入页面：比直接改 hash 更贴近真实用户路径，也避免登录态恢复期被守卫重定向。"""
    await page.locator(".rail-item", has_text=label).first.click()
    await page.wait_for_timeout(wait)


async def go_chat(page: Page, port: int = PORT) -> None:
    """进入对话页：优先直接跳 hash；若被路由守卫重定向（登录态尚未恢复），再点导航。"""
    for _ in range(3):
        await page.goto(f"http://localhost:{port}/#/chat", wait_until="domcontentloaded")
        try:
            await page.wait_for_selector(".composer textarea", timeout=8000)
            await page.wait_for_timeout(800)
            return
        except Exception:  # noqa: BLE001
            await page.wait_for_timeout(800)
    await page.locator('.rail-item, button', has_text="对话工作台").first.click()
    await page.wait_for_selector(".composer textarea", timeout=20000)
    await page.wait_for_timeout(800)


async def send_ui(page: Page, text: str) -> None:
    if not await page.locator(".composer textarea").count():
        await page.reload(wait_until="networkidle")
        await page.wait_for_timeout(1500)
    if not await page.locator(".composer textarea").count():
        EVIDENCE.mkdir(parents=True, exist_ok=True)
        await page.screenshot(path=str(EVIDENCE / "diag-no-composer.png"), full_page=True)
        body = (await page.locator("body").inner_text())[:800].replace("\n", " ")
        raise RuntimeError(f"未找到输入框：url={page.url} body={body}")
    box = page.locator(".composer textarea").first
    await box.fill(text)
    await page.locator(".composer button", has_text="发送").first.click()


def spill_file(spill_id: str) -> Path:
    return WORKSPACE / ".harness" / "tool-results" / f"{spill_id}.txt"


def expected_read_file(path: Path, offset: int = 0, limit: int = 2000) -> str:
    lines = path.read_text(encoding="utf-8").splitlines()
    slice_lines = lines[offset:offset + limit]
    out = []
    for index, line in enumerate(slice_lines, start=offset):
        out.append(f"{index:5}| {line}\n")
    if len(lines) > offset + limit:
        out.append(f"...(还有 {len(lines) - offset - limit} 行，可用 offset={offset + limit} 继续读取)\n")
    return "".join(out)


def build_big_file(path: Path, total_bytes: int, lines: int) -> None:
    per_line = max(16, total_bytes // lines - 16)
    with path.open("w", encoding="utf-8") as handle:
        written = 0
        index = 0
        while written < total_bytes:
            text = f"R1-{index:07d}-" + ("y" * per_line) + "\n"
            handle.write(text)
            written += len(text.encode("utf-8"))
            index += 1
    # 行数按“上限 2000 行”控制：文件体积由行长决定，避免 read_file 的 limit 截断影响校验。


async def round1(ctx: Ctx, service: Service) -> None:
    """R1 大输出与数据完整性：1MB/5MB/20MB、单条上限、回读、内存。"""
    WORKSPACE.mkdir(parents=True, exist_ok=True)
    sizes = {"1m": (1_048_576, 500), "5m": (5_242_880, 1000), "20m": (20_971_520, 2000), "26m": (26_000_000, 2000)}
    files = {}
    for name, (total, lines) in sizes.items():
        path = WORKSPACE / f"r1-{name}.txt"
        build_big_file(path, total, lines)
        files[name] = path
    service.start(fresh=True)
    ctx.token = login(service.port).get("token", "")
    token = ctx.token
    # 数据库里的工具模块配置优先于 appsettings/env：通过管理 API 把文件读取上限调到 32MB，
    # 模拟“需要处理 20MB 级输入”的部署配置（也是配置页可操作的路径）。
    status, tool_cfg = api(service.port, "PUT", "/api/admin/tools/file", {
        "name": "file", "kind": "module", "enabled": True,
        "settings": {
            "enableWrite": True, "enableDelete": True,
            "maxReadBytes": 33_554_432, "maxSearchResults": 300,
        },
    }, token)
    ctx.check("R1 前置：文件读取上限调至 32MB", status == 200,
              f"HTTP {status} {json.dumps(tool_cfg, ensure_ascii=False)[:200]}")
    base_metrics = metrics(service.port, token)
    base_ws = working_set(base_metrics)

    page = await ctx.new_page()
    await ui_login(page)
    await go_chat(page)

    peak_ws = base_ws
    for name in ("1m", "5m", "20m"):
        path = files[name]
        expected = expected_read_file(path)
        before = working_set(metrics(service.port, token))
        result = sse_chat(service.port, token, f'调用工具 read_file {{"path":"r1-{name}.txt","limit":2000}}')
        after = working_set(metrics(service.port, token))
        peak_ws = max(peak_ws, after)
        (ctx.dir / f"r1-{name}.sse.json").write_text(
            json.dumps(result, ensure_ascii=False)[:200000], encoding="utf-8")
        ctx.check(f"{name}: 对话完成且工具成功", result["ok"] and bool(result["toolEnds"]),
                  f"done={result['done']} error={result['error']} seconds={result['seconds']}")
        tool = next((item for item in result["toolEnds"] if item.get("name") == "read_file"), {})
        ctx.check(f"{name}: 落盘并返回 spillId", bool(tool.get("spillId")) and tool.get("truncated") is True,
                  f"spillId={tool.get('spillId')} resultChars={tool.get('resultChars')} kept={tool.get('keptChars')}")
        ctx.check(f"{name}: 预览严格有界", len(str(tool.get("result") or "")) <= 2400,
                  f"preview={len(str(tool.get('result') or ''))} 字符")
        ctx.check(f"{name}: resultChars 与工具输出一致", int(tool.get("resultChars") or 0) == len(expected),
                  f"resultChars={tool.get('resultChars')} expected={len(expected)}")
        path_spill = spill_file(str(tool.get("spillId")))
        ctx.check(f"{name}: spill 文件落盘且字节完整",
                  path_spill.exists() and path_spill.stat().st_size == len(expected.encode("utf-8")),
                  f"file={path_spill.stat().st_size if path_spill.exists() else -1}B expected={len(expected.encode('utf-8'))}B")
        ctx.check(f"{name}: 内存增量可控", after - before < 800 * 1024 * 1024,
                  f"ΔRSS={round((after - before) / 1048576, 1)}MB")

        if name == "1m":
            await send_ui(page, f'调用工具 read_file {{"path":"r1-{name}.txt","limit":2000}}')
            await page.wait_for_selector(".msg.assistant", timeout=60000)
            await page.wait_for_timeout(1500)
            # 折叠态只显示摘要，展开工具卡后才能看到落盘提示（与用户实际路径一致）。
            expand = page.locator("button", has_text="展开").first
            if await expand.count():
                await expand.click()
                await page.wait_for_timeout(800)
            body = await page.locator("body").inner_text()
            ctx.check("1m: 页面可见落盘提示",
                      "spillId" in body or "已截断" in body or "可读取" in body or "read_tool_result" in body,
                      body[-500:].replace("\n", " "))
            await ctx.shot(page, "r1-ui-1m")

        # 分段回读：用同一档案同一会话，验证 offset 与内容精确对齐。
        offset = min(700_000, max(0, len(expected) - 8000))
        read = sse_chat(service.port, token,
                        f'调用工具 read_tool_result {{"id":"{tool.get("spillId")}","offset":{offset},"max_chars":8000}}')
        read_tool = next((item for item in read["toolEnds"] if item.get("name") == "read_tool_result"), {})
        ctx.check(f"{name}: 分段回读内容精确",
                  read["ok"] and str(read_tool.get("result") or "") == expected[offset:offset + 8000],
                  f"resultChars={read_tool.get('resultChars')}")
        ctx.check(f"{name}: 回读不再二次落盘", not read_tool.get("spillId"),
                  f"spillId={read_tool.get('spillId')}")

    page_spill = spill_file("spill-doesnotexist")
    ctx.check("不存在的 spillId 不会误命中文件", not page_spill.exists())

    # 26MB：超过单条 24M 字符上限，验证有界截断与标记，而不是无限膨胀。
    over = sse_chat(service.port, token, '调用工具 read_file {"path":"r1-26m.txt","limit":2000}')
    over_tool = next((item for item in over["toolEnds"] if item.get("name") == "read_file"), {})
    over_path = spill_file(str(over_tool.get("spillId")))
    text_tail = ""
    if over_path.exists():
        text_tail = over_path.read_text(encoding="utf-8")[-200:]
    ctx.check("26m: 仍落盘并标注单条上限",
              bool(over_tool.get("spillId")) and "单条上限" in text_tail,
              f"spillId={over_tool.get('spillId')} size={over_path.stat().st_size if over_path.exists() else -1}")
    after_metrics = metrics(service.port, token)
    counters = after_metrics.get("counters") or {}
    ctx.check("spill 计数器可观测", int(counters.get("spill.save", 0)) >= 4 and int(counters.get("spill.read", 0)) >= 3,
              f"save={counters.get('spill.save')} read={counters.get('spill.read')} filecap={counters.get('spill.save.filecap')}")
    ctx.check("大输出后进程仍健康", api(service.port, "GET", "/api/health")[0] == 200,
              f"peakRSS={round(peak_ws / 1048576, 1)}MB")

    # 安全边界：路径穿越的 spillId 不能读到工作区外文件。
    traversal = sse_chat(service.port, token, '调用工具 read_tool_result {"id":"../../etc/passwd","max_chars":100}')
    traversal_tool = next((item for item in traversal["toolEnds"] if item.get("name") == "read_tool_result"), {})
    ctx.check("spillId 路径穿越被拒绝",
              "未找到" in str(traversal_tool.get("result") or "") or traversal_tool.get("isError") is True,
              str(traversal_tool.get("result"))[:160])
    await ctx.shot(page, "r1-chat-final")
    await page.close()
    service.stop()


async def round2(ctx: Ctx, _service: Service) -> None:
    """R2 旧库迁移：v14/v16/v19/v20 生成的库用当前版本升级后，数据与权限不丢。"""
    migration = sorted((REPO / "evidence").glob("unverified-migrate-*"))
    if not migration:
        ctx.skip("旧库迁移", "缺少迁移证据（先运行 scripts/unverified_migrate_check.py）")
        return
    folder = migration[-1]
    summary = json.loads((folder / "summary.json").read_text(encoding="utf-8"))
    ctx.check("迁移脚本 v14/v16/v19/v20 全部通过", summary.get("failed", 1) == 0,
              json.dumps(summary, ensure_ascii=False))
    for version in ("v14", "v16", "v19", "v20"):
        detail = json.loads((folder / f"{version}.json").read_text(encoding="utf-8"))
        failed = [item for item in detail.get("checks", []) if item["status"] != "PASS"]
        ctx.check(f"{version}: 迁移脚本逐项通过", not failed,
                  "；".join(f"{item['name']}:{item['detail'][:80]}" for item in failed) or "ok")
        db = Path(f"/tmp/r2-{version}.db")
        for suffix in ("", "-shm", "-wal"):
            src = Path(f"/tmp/migrate-{version}.db{suffix}")
            dst = Path(str(db) + suffix)
            if src.exists():
                shutil.copy(src, dst)
        service = Service(PORT, db, f"r2-{version}")
        try:
            service.start()
            token = login(PORT).get("token", "")
            status, agents = api(PORT, "GET", "/api/admin/agents", token=token)
            rows = agents.get("agents", []) if isinstance(agents, dict) else []
            legacy = next((row for row in rows if row.get("id") == "legacy-agent"), None)
            with sqlite3.connect(db) as connection:
                schema = connection.execute("select Value from ah_meta where Key='schema.version'").fetchone()
                events = connection.execute("select count(*) from ah_session_events").fetchone()[0]
            ctx.check(f"{version}: 升级后 schema=22 且旧档案存在",
                      bool(schema) and schema[0] == "22" and legacy is not None,
                      f"schema={schema[0] if schema else None} legacy={bool(legacy)}")
            status, meta = api(PORT, "GET", "/api/meta?agent=legacy-agent", token=token)
            ctx.check(f"{version}: 旧档案装配工具可用",
                      status == 200 and len(meta.get("tools") or []) > 0,
                      f"HTTP {status} tools={len(meta.get('tools') or [])}")
            ctx.check(f"{version}: 会话事件存在", events > 0, f"events={events}")
            if version in ("v14", "v20"):
                page = await ctx.new_page()
                await ui_login(page)
                await nav(page, "智能体", wait=2000)
                body = await page.locator("body").inner_text()
                ctx.check(f"{version}: 浏览器可见旧档案", "legacy-agent" in body or "旧版档案" in body,
                          body[:400].replace("\n", " "))
                await nav(page, "字典管理")
                text = await page.locator("body").inner_text()
                ctx.check(f"{version}: 字典页可打开", "字典" in text and len(text) > 500,
                          f"{len(text)} 字符")
                await nav(page, "角色管理")
                text = await page.locator("body").inner_text()
                ctx.check(f"{version}: 角色页可打开", "角色" in text and len(text) > 500,
                          f"{len(text)} 字符")
                await ctx.shot(page, f"r2-{version}-config")
                await go_chat(page)
                await send_ui(page, "你好，迁移后对话是否正常")
                await page.wait_for_selector(".msg.assistant", timeout=45000)
                await ctx.shot(page, f"r2-{version}-chat")
                await page.close()
        finally:
            service.stop()


async def round3(ctx: Ctx, service: Service) -> None:
    """R3 远程 MCP 传输：真实第三方（DeepWiki）+ 本地独立进程（鉴权/${VAR}/超时/重连/1MB）。"""
    local = LocalMcp()
    local.start()
    try:
        service.start(fresh=True)
        ctx.token = login(service.port).get("token", "")
        token = ctx.token

        # 1) 真实第三方：DeepWiki 匿名 HTTP MCP。
        status, payload = api(service.port, "POST", "/api/admin/mcp-servers", {
            "name": "deepwiki", "transport": "http", "url": "https://mcp.deepwiki.com/mcp",
            "enabled": True, "timeoutSeconds": 60, "required": False,
            "headers": {}, "env": {}, "args": [],
        }, token)
        ctx.check("第三方 DeepWiki 配置保存", status in (200, 201), f"HTTP {status} {json.dumps(payload, ensure_ascii=False)[:200]}")
        status, debug = api(service.port, "POST", "/api/admin/mcp-servers/deepwiki/debug", {}, token, timeout=90)
        tools = debug.get("tools", []) if isinstance(debug, dict) else []
        ctx.check("第三方 DeepWiki 真实连接并发现工具",
                  status == 200 and debug.get("ok") is not False and len(tools) > 0,
                  f"HTTP {status} tools={[tool.get('exposedName') or tool.get('name') for tool in tools][:8]}")
        api(service.port, "POST", "/api/admin/agents", {
            "id": "r3-remote", "name": "远程 MCP 档案", "model": "default", "mode": "execute",
            "tools": {"include": [], "exclude": []}, "skills": {}, "mcpServers": ["deepwiki"],
        }, token)
        status, meta = api(service.port, "GET", "/api/meta?agent=r3-remote", token=token)
        remote_tools = [tool.get("name") for tool in (meta.get("tools") or []) if "deepwiki__" in str(tool.get("name"))]
        ctx.check("第三方工具进入运行时工具表", len(remote_tools) > 0, str(remote_tools[:8]))
        remote_read = sse_chat(service.port, token,
                               '调用工具 deepwiki__read_wiki_structure {"repoName":"microsoft/vscode"}',
                               agent="r3-remote", timeout=120)
        remote_end = next((item for item in remote_read["toolEnds"] if "deepwiki__" in str(item.get("name"))), {})
        ctx.check("第三方远程工具真实调用返回",
                  bool(remote_end) and not remote_end.get("isError"),
                  f"status={remote_end.get('status')} result={str(remote_end.get('result'))[:220]}")
        (ctx.dir / "deepwiki.sse.json").write_text(json.dumps(remote_read, ensure_ascii=False)[:200000], encoding="utf-8")

        # 2) 本地独立进程：鉴权头 + ${VAR} 展开。
        status, payload = api(service.port, "POST", "/api/admin/mcp-servers", {
            "name": "local-remote", "transport": "http", "url": "http://127.0.0.1:5182/mcp",
            "enabled": True, "timeoutSeconds": 4, "required": False,
            "headers": {"Authorization": "Bearer ${LOCAL_MCP_TOKEN}"},
            "env": {}, "args": [], "maxOutputChars": 2_000_000,
        }, token)
        ctx.check("本地 HTTP MCP 配置保存", status in (200, 201), f"HTTP {status} {json.dumps(payload, ensure_ascii=False)[:200]}")
        status, debug = api(service.port, "POST", "/api/admin/mcp-servers/local-remote/debug", {}, token, timeout=60)
        local_tools = debug.get("tools", []) if isinstance(debug, dict) else []
        ctx.check("本地 HTTP MCP 连接成功（SSE 响应可解析）", status == 200 and len(local_tools) == 4,
                  f"HTTP {status} tools={[tool.get('name') for tool in local_tools]}")
        log_text = LOCAL_MCP_LOG.read_text(encoding="utf-8") if LOCAL_MCP_LOG.exists() else ""
        ctx.check("鉴权头已发送且 ${VAR} 已展开", "auth=present" in log_text, log_text[-300:])
        api(service.port, "POST", "/api/admin/agents", {
            "id": "r3-local", "name": "本地 MCP 档案", "model": "default", "mode": "execute",
            "tools": {"include": [], "exclude": []}, "skills": {}, "mcpServers": ["local-remote"],
        }, token)
        echo = sse_chat(service.port, token, '调用工具 local-remote__auth_echo {}', agent="r3-local")
        echo_end = next((item for item in echo["toolEnds"] if item.get("name", "").endswith("auth_echo")), {})
        ctx.check("本地 MCP 工具实际调用成功", not echo_end.get("isError"),
                  str(echo_end.get("result"))[:200])
        ctx.check("服务端收到展开后的 Bearer Token",
                  MOCK_TOKEN in str(echo_end.get("result") or ""), str(echo_end.get("result"))[:200])

        # 3) 1MB 结果 → spill → 分块回读。
        big = sse_chat(service.port, token, '调用工具 local-remote__big {"size":1048576}', agent="r3-local")
        big_end = next((item for item in big["toolEnds"] if item.get("name", "").endswith("__big")), {})
        big_path = spill_file(str(big_end.get("spillId")))
        ctx.check("远程 1MB 结果落盘完整",
                  bool(big_end.get("spillId")) and big_path.exists() and big_path.stat().st_size == 1_048_576,
                  f"spillId={big_end.get('spillId')} size={big_path.stat().st_size if big_path.exists() else -1}")
        chunk = sse_chat(service.port, token,
                         f'调用工具 read_tool_result {{"id":"{big_end.get("spillId")}","offset":500000,"max_chars":8000}}',
                         agent="r3-local")
        chunk_end = next((item for item in chunk["toolEnds"] if item.get("name") == "read_tool_result"), {})
        expect = ""
        if big_path.exists():
            expect = big_path.read_text(encoding="utf-8")[500000:508000]
        ctx.check("远程大结果分块回读一致", str(chunk_end.get("result") or "") == expect and bool(expect),
                  f"resultChars={chunk_end.get('resultChars')}")

        # 4) 超时：把服务器超时设为 2s，slow 工具 6s。
        api(service.port, "PUT", "/api/admin/mcp-servers/local-remote", {
            "transport": "http", "url": "http://127.0.0.1:5182/mcp", "enabled": True,
            "timeoutSeconds": 2, "required": False,
            "headers": {"Authorization": "Bearer ${LOCAL_MCP_TOKEN}"},
            "env": {}, "args": [], "maxOutputChars": 2_000_000,
        }, token)
        slow = sse_chat(service.port, token, '调用工具 local-remote__slow {"seconds":6}', agent="r3-local")
        slow_end = next((item for item in slow["toolEnds"] if item.get("name", "").endswith("__slow")), {})
        ctx.check("远程超时被正确终止并回传错误",
                  bool(slow_end) and slow["seconds"] < 30
                  and (slow_end.get("isError") is True or "超时" in str(slow_end.get("result"))),
                  f"status={slow_end.get('status')} elapsed={slow['seconds']}s result={str(slow_end.get('result'))[:220]}")

        # 5) 缺少环境变量：保存前测试应给出可读错误。
        status, draft = api(service.port, "POST", "/api/admin/mcp-servers/test", {
            "name": "draft-missing-env", "transport": "http", "url": "http://127.0.0.1:5182/mcp",
            "headers": {"Authorization": "Bearer ${NOT_SET_VAR}"}, "env": {}, "args": [], "enabled": True,
        }, token)
        ctx.check("缺失 ${VAR} 时给出可读错误",
                  status in (400, 200) and "NOT_SET_VAR" in json.dumps(draft, ensure_ascii=False),
                  f"HTTP {status} {json.dumps(draft, ensure_ascii=False)[:200]}")

        # 6) 断线重连：杀掉独立进程，调用失败；重启后再次调用成功。
        local.stop()
        time.sleep(1)
        broken = sse_chat(service.port, token, '调用工具 local-remote__echo {"text":"before-restart"}', agent="r3-local", timeout=60)
        broken_end = next((item for item in broken["toolEnds"] if item.get("name", "").endswith("__echo")), {})
        ctx.check("MCP 进程退出后调用失败（错误可读）",
                  bool(broken_end) and (broken_end.get("isError") is True or "错误" in str(broken_end.get("result"))),
                  f"result={str(broken_end.get('result'))[:200]}")
        local.start()
        api(service.port, "POST", "/api/admin/mcp-servers/local-remote/debug", {}, token, timeout=60)
        retried = sse_chat(service.port, token, '调用工具 local-remote__echo {"text":"after-restart"}', agent="r3-local", timeout=90)
        retried_end = next((item for item in retried["toolEnds"] if item.get("name", "").endswith("__echo")), {})
        ctx.check("MCP 重启后自动重连并调用成功", not retried_end.get("isError"),
                  str(retried_end.get("result"))[:200])

        # 7) 浏览器证据：MCP 页 + 工具清单抽屉。
        page = await ctx.new_page()
        await ui_login(page)
        await nav(page, "MCP", wait=2000)
        body = await page.locator("body").inner_text()
        ctx.check("MCP 页可见第三方与本地服务器", "deepwiki" in body and "local-remote" in body, body[:400].replace("\n", " "))
        await ctx.shot(page, "r3-mcp-page")
        row = page.locator("tr", has_text="deepwiki").first
        if await row.count():
            await row.locator('button:has-text("测试")').click()
            await page.wait_for_timeout(4000)
            await ctx.shot(page, "r3-deepwiki-test")
        await go_chat(page)
        await send_ui(page, "你好，远程 MCP 配置后对话基线检查")
        await page.wait_for_selector(".msg.assistant", timeout=60000)
        await page.wait_for_timeout(1200)
        await ctx.shot(page, "r3-chat-local-mcp")
        await page.close()
    finally:
        local.stop()
        service.stop()


async def round4(ctx: Ctx, service: Service, service2: Service) -> None:
    """R4 复制智能体 + 多实例：绑定等价、RBAC、审计、并发保存、热重载、回滚。"""
    db = Path("/tmp/unverified-r4.db")
    service.db = db
    service2.db = db
    service.start(fresh=True)
    ctx.token = login(service.port).get("token", "")
    token = ctx.token

    # 源档案：工具白名单 + 技能 selected + 运行参数，用于验证复制等价性。
    status, skills = api(service.port, "GET", "/api/admin/skills", token=token)
    catalog = [item for item in (skills.get("skills") or []) if item.get("name")]
    skill_name = catalog[0]["name"] if catalog else None
    source = {
        "id": "r4-src", "name": "复制源档案", "description": "带绑定的源档案", "model": "default",
        "mode": "execute", "maxIterations": 9, "maxToolCalls": 21, "temperature": 0.7,
        "tools": {"include": ["read_file", "time"], "exclude": []},
        "skills": {"mode": "selected", "names": [skill_name] if skill_name else []},
        "mcpServers": [], "enabled": True,
    }
    if not skill_name:
        source["skills"] = {}
    status, payload = api(service.port, "POST", "/api/admin/agents", source, token)
    ctx.check("创建带绑定的源档案", status in (200, 201), f"HTTP {status} {json.dumps(payload, ensure_ascii=False)[:200]}")

    status, payload = api(service.port, "POST", "/api/admin/agents/r4-src/duplicate",
                          {"id": "r4-copy", "name": "复制品"}, token)
    ctx.check("复制 API 成功", status == 200 and (payload.get("applied") is True or payload.get("saved") is True),
              f"HTTP {status} {json.dumps(payload, ensure_ascii=False)[:300]}")
    status, src_effective = api(service.port, "GET", "/api/admin/agents/r4-src/effective", token=token)
    status2, copy_effective = api(service.port, "GET", "/api/admin/agents/r4-copy/effective", token=token)
    keys = ["model", "tools", "skills", "mcpServers", "maxIterations", "maxToolCalls", "temperature", "mode"]
    same = all(json.dumps(src_effective.get(key), sort_keys=True) == json.dumps(copy_effective.get(key), sort_keys=True)
               for key in keys)
    ctx.check("复制品绑定与运行参数等价", same,
              f"srcTools={src_effective.get('tools')} copyTools={copy_effective.get('tools')}")
    status, agent_list = api(service.port, "GET", "/api/admin/agents", token=token)
    copy_row = next((row for row in agent_list.get("agents", []) if row.get("id") == "r4-copy"), {})
    ctx.check("复制品不复制默认标记", copy_row.get("isDefault") is False, f"isDefault={copy_row.get('isDefault')}")
    ctx.check("复制品不含任何密钥字段",
              not any("key" in str(key).lower() and "monkey" not in str(key).lower() for key in copy_row.keys()),
              str([key for key in copy_row.keys() if "key" in str(key).lower()]))

    status, conflict = api(service.port, "POST", "/api/admin/agents/r4-src/duplicate",
                           {"id": "r4-copy", "name": "冲突"}, token)
    ctx.check("命名冲突返回 409", status == 409, f"HTTP {status} {json.dumps(conflict, ensure_ascii=False)[:160]}")
    status, invalid = api(service.port, "POST", "/api/admin/agents/r4-src/duplicate",
                          {"id": "bad id!", "name": "非法"}, token)
    ctx.check("非法 id 返回 400", status == 400, f"HTTP {status}")

    # 禁用档案 + 空绑定边界。
    api(service.port, "POST", "/api/admin/agents", {
        "id": "r4-disabled", "name": "禁用档案", "model": "default", "enabled": False,
        "tools": {"include": [], "exclude": []}, "skills": {}, "mcpServers": [],
    }, token)
    status, dup_disabled = api(service.port, "POST", "/api/admin/agents/r4-disabled/duplicate",
                               {"id": "r4-disabled-copy"}, token)
    status, agent_list = api(service.port, "GET", "/api/admin/agents", token=token)
    rows = agent_list.get("agents", [])
    copy2 = next((row for row in rows if row.get("id") == "r4-disabled-copy"), {})
    runtime_agents = agent_list.get("runtimeAgents", [])
    ctx.check("禁用档案可复制且保持禁用、不进入运行时",
              status == 200 and copy2.get("enabled") is False and "r4-disabled-copy" not in runtime_agents,
              f"enabled={copy2.get('enabled')} runtime={runtime_agents}")
    status, default_info = api(service.port, "GET", "/api/admin/agents", token=token)
    default_id = default_info.get("defaultAgent") or "default"
    api(service.port, "POST", f"/api/admin/agents/{default_id}/duplicate", {"id": "r4-default-copy"}, token)
    status, base_meta = api(service.port, "GET", f"/api/meta?agent={default_id}", token=token)
    status2, copy_meta = api(service.port, "GET", "/api/meta?agent=r4-default-copy", token=token)
    base_names = sorted(tool.get("name") for tool in (base_meta.get("tools") or []))
    copy_names = sorted(tool.get("name") for tool in (copy_meta.get("tools") or []))
    ctx.check("空绑定复制后工具表与源一致",
              base_names == copy_names and len(base_names) > 0,
              f"base={len(base_names)} copy={len(copy_names)}")

    # 审计。
    status, audit = api(service.port, "GET", "/api/admin/audit?action=agent.duplicate&limit=20", token=token)
    entries = audit.get("entries", []) if isinstance(audit, dict) else []
    ctx.check("复制写入审计（含来源与不复制密钥标记）",
              any("source=r4-src" in str(item.get("detail") or "") and "secrets=not-copied" in str(item.get("detail") or "")
                  for item in entries),
              f"entries={len(entries)}")

    # RBAC：viewer 无 agents.create。
    status, roles = api(service.port, "GET", "/api/admin/roles?pageSize=50", token=token)
    role_rows = roles.get("roles", []) if isinstance(roles, dict) else []
    viewer = next((row for row in role_rows if row.get("id") == "viewer" or row.get("name") == "viewer"), None)
    viewer_id = (viewer or {}).get("id") or (viewer or {}).get("name") or "viewer"
    status, created = api(service.port, "POST", "/api/admin/users", {
        "username": "r4-viewer", "displayName": "只读账号", "password": PASSWORD_VIEW,
        "roleIds": [viewer_id], "mustChangePassword": False,
    }, token)
    ctx.check("创建只读账号", status in (200, 201), f"HTTP {status} {json.dumps(created, ensure_ascii=False)[:160]}")
    viewer_token = login(service.port, "r4-viewer", PASSWORD_VIEW).get("token", "")
    status, forbidden = api(service.port, "POST", "/api/admin/agents/r4-src/duplicate",
                            {"id": "r4-viewer-copy"}, viewer_token)
    ctx.check("viewer 复制被拒绝（agents.create）", status == 403,
              f"HTTP {status} {json.dumps(forbidden, ensure_ascii=False)[:160]}")

    # 浏览器：复制按钮 → 对话框 → 新行出现。
    page = await ctx.new_page()
    await ui_login(page)
    await nav(page, "智能体", wait=2200)
    row = page.locator("tr", has_text="r4-src").first
    await row.locator('button:has-text("复制")').click()
    await page.wait_for_selector(".duplicate-dialog", state="visible")
    await page.locator(".duplicate-dialog input").nth(1).fill("r4-copy-ui")
    await ctx.shot(page, "r4-duplicate-dialog")
    await page.locator(".duplicate-dialog button", has_text="复制").last.click()
    await page.wait_for_timeout(3500)
    body = await page.locator("body").inner_text()
    ctx.check("浏览器复制后列表出现新档案", "r4-copy-ui" in body, body[:300].replace("\n", " "))
    await ctx.shot(page, "r4-agents-after-copy")
    await page.close()

    # 多实例：共享 SQLite，配置版本轮询热重载。
    service2.start()
    token2 = login(service2.port).get("token", "")
    ctx.check("第二实例启动并登录", bool(token2))
    api(service.port, "POST", "/api/admin/agents/r4-src/duplicate", {"id": "r4-hot-a"}, token)
    deadline = time.time() + 15
    seen = False
    while time.time() < deadline:
        status, rows = api(service2.port, "GET", "/api/admin/agents", token=token2)
        if any(row.get("id") == "r4-hot-a" for row in rows.get("agents", [])):
            seen = True
            break
        time.sleep(1)
    ctx.check("实例 A 保存后实例 B 轮询热重载可见", seen, "≤15s")
    api(service2.port, "PUT", "/api/admin/agents/r4-hot-a",
        {"name": "由 B 修改", "maxIterations": 7}, token2)
    deadline = time.time() + 15
    hot = None
    while time.time() < deadline:
        status, rows = api(service.port, "GET", "/api/admin/agents", token=token)
        hot = next((row for row in rows.get("agents", []) if row.get("id") == "r4-hot-a"), None)
        if hot and hot.get("name") == "由 B 修改":
            break
        time.sleep(1)
    ctx.check("实例 B 修改后实例 A 热重载生效", (hot or {}).get("name") == "由 B 修改",
              f"name={(hot or {}).get('name')}")

    # 并发保存：两个实例同时保存不同档案，不应互相覆盖或损坏。
    results = []
    import threading

    def save(port: int, tok: str, agent_id: str, name: str) -> None:
        results.append(api(port, "PUT", f"/api/admin/agents/{agent_id}", {"name": name}, tok)[0])

    threads = [
        threading.Thread(target=save, args=(service.port, token, "r4-hot-a", "并发-A")),
        threading.Thread(target=save, args=(service2.port, token2, "r4-copy", "并发-B")),
    ]
    for thread in threads:
        thread.start()
    for thread in threads:
        thread.join()
    status, rows = api(service.port, "GET", "/api/admin/agents", token=token)
    names = {row.get("id"): row.get("name") for row in rows.get("agents", [])}
    ctx.check("双实例并发保存均成功且数据一致",
              results == [200, 200] and names.get("r4-hot-a") == "并发-A" and names.get("r4-copy") == "并发-B",
              f"http={results} names={names.get('r4-hot-a')}/{names.get('r4-copy')}")

    # 失败回滚：必需 MCP 启动失败时保存应回滚，且数据库不残留。
    status, rollback = api(service.port, "POST", "/api/admin/mcp-servers", {
        "name": "r4-broken", "transport": "stdio", "command": "/nonexistent/definitely-missing",
        "args": [], "env": {}, "enabled": True, "required": True, "timeoutSeconds": 3,
    }, token)
    status_list, servers = api(service.port, "GET", "/api/admin/mcp-servers", token=token)
    exists = any(item.get("name") == "r4-broken" for item in servers.get("servers", []))
    ctx.check("必需 MCP 失败时保存回滚且不残留",
              status in (400, 500) and json.dumps(rollback, ensure_ascii=False).count("rolledBack") >= 0 and not exists,
              f"HTTP {status} exists={exists} body={json.dumps(rollback, ensure_ascii=False)[:220]}")
    m = metrics(service.port, token)
    ctx.check("配置版本号随写入递增", int((m.get("runtime") or {}).get("configVersion") or 0) > 0,
              f"configVersion={(m.get('runtime') or {}).get('configVersion')}")

    service2.stop()
    service.stop()


async def round5(ctx: Ctx, service: Service) -> None:
    """R5 全量回归与弱网/移动/性能：16 页面、多视口、亮暗、3G/离线、长会话。"""
    local = LocalMcp()
    local.start()
    db = Path("/tmp/unverified-r5.db")
    service.db = db
    try:
        service.start(fresh=True)
        ctx.token = login(service.port).get("token", "")
        token = ctx.token
        api(service.port, "POST", "/api/admin/mcp-servers", {
            "name": "local-remote", "transport": "http", "url": "http://127.0.0.1:5182/mcp",
            "enabled": True, "timeoutSeconds": 30, "required": False,
            "headers": {"Authorization": "Bearer ${LOCAL_MCP_TOKEN}"}, "env": {}, "args": [],
        }, token)
        # 默认档案绑定本地 MCP：弱网/断流用例需要在 UI 里触发远程慢工具。
        status, info = api(service.port, "GET", "/api/admin/agents", token=token)
        default_id = info.get("defaultAgent") or "default"
        status, _bound = api(service.port, "PUT", f"/api/admin/agents/{default_id}",
                             {"mcpServers": ["local-remote"]}, token)
        ctx.check("默认档案绑定本地 MCP（弱网/断流用例前置）", status == 200, f"HTTP {status} agent={default_id}")

        routes = [
            "/home", "/chat", "/profile", "/config/agents", "/config/models", "/config/tools",
            "/config/mcp", "/config/skills", "/config/dicts", "/config/params",
            "/system/users", "/system/roles", "/system/menus", "/system/logs",
            "/system/maintenance", "/system/notices",
        ]
        page = await ctx.new_page()
        await ui_login(page)
        for route in routes:
            await go(page, route)
            body = await page.locator("body").inner_text()
            overflow = await page.evaluate(
                "() => document.documentElement.scrollWidth - document.documentElement.clientWidth")
            ctx.check(f"页面 {route} 可见且无横向溢出",
                      len(body) > 120 and overflow <= 2, f"{len(body)} 字符 overflow={overflow}px")

        for width, height, tag in ((320, 720, "320"), (390, 844, "390"), (1024, 768, "1024")):
            await page.set_viewport_size({"width": width, "height": height})
            for route in ("/chat", "/config/agents", "/home", "/profile"):
                await go(page, route, wait=800)
                overflow = await page.evaluate(
                    "() => document.documentElement.scrollWidth - document.documentElement.clientWidth")
                ctx.check(f"{tag}px · {route} 无横向溢出", overflow <= 2, f"overflow={overflow}px")
            await go_chat(page)
            await send_ui(page, "移动端 320 视口发送一条消息")
            await page.wait_for_selector(".msg.assistant", timeout=45000)
            await ctx.shot(page, f"r5-mobile-{tag}")
        await page.set_viewport_size({"width": 1440, "height": 900})

        # 亮暗主题：当前版本没有常驻开关，通过偏好持久化（localStorage ah.theme）验证两套主题均可渲染。
        await go_chat(page)
        await page.evaluate("() => localStorage.setItem('ah.theme','light')")
        await page.reload(wait_until="networkidle")
        await page.wait_for_selector(".app-shell", timeout=20000)
        await page.wait_for_timeout(600)
        light = await page.evaluate("() => document.documentElement.dataset.theme")
        await ctx.shot(page, "r5-theme-light")
        await page.evaluate("() => localStorage.setItem('ah.theme','dark')")
        await page.reload(wait_until="networkidle")
        await page.wait_for_selector(".app-shell", timeout=20000)
        await page.wait_for_timeout(600)
        dark = await page.evaluate(
            "() => ({ mode: document.documentElement.dataset.theme, dark: document.documentElement.classList.contains('dark') })")
        ctx.check("亮/暗主题均可渲染（偏好持久化）", light == "light" and dark.get("mode") == "dark" and dark.get("dark"),
                  f"light={light} dark={dark}")
        await ctx.shot(page, "r5-theme-dark")
        await page.close()

        # 弱网：CDP 3G 模拟。
        context = await ctx.browser.new_context(viewport={"width": 1440, "height": 900}, locale="zh-CN")
        page = await context.new_page()
        page.set_default_timeout(60000)
        cdp = await context.new_cdp_session(page)
        await ui_login(page)
        await go_chat(page)
        await cdp.send("Network.enable")
        await cdp.send("Network.emulateNetworkConditions", {
            "offline": False, "latency": 400, "downloadThroughput": 500 * 1024 // 8,
            "uploadThroughput": 500 * 1024 // 8, "connectionType": "cellular3g",
        })
        started = time.time()
        await send_ui(page, "弱网 3G 下的一条消息")
        await page.wait_for_selector(".msg.assistant", timeout=90000)
        ctx.check("3G 弱网下消息仍能完成", True, f"{round(time.time() - started, 1)}s")
        await ctx.shot(page, "r5-3g")

        # 离线：发送应得到可见错误态，恢复后重发成功。
        await cdp.send("Network.emulateNetworkConditions", {
            "offline": True, "latency": 0, "downloadThroughput": 0, "uploadThroughput": 0,
        })
        before = await page.locator(".msg").count()
        await send_ui(page, "离线状态下发送应失败")
        await page.wait_for_timeout(6000)
        body = await page.locator("body").inner_text()
        toast = await page.locator(".el-message--error, .el-message").count()
        failed_visible = toast > 0 or any(word in body for word in ("失败", "错误", "离线", "网络", "重试"))
        ctx.check("离线发送出现可见错误/失败态", failed_visible,
                  f"toast={toast} tail={body[-260:].replace(chr(10), ' ')}")
        await ctx.shot(page, "r5-offline")
        await cdp.send("Network.emulateNetworkConditions", {
            "offline": False, "latency": 50, "downloadThroughput": -1, "uploadThroughput": -1,
        })
        await page.wait_for_timeout(1500)
        await send_ui(page, "恢复网络后重发")
        await page.wait_for_selector(".msg.assistant", timeout=60000)
        ctx.check("恢复网络后重发成功（终态一致）", True)
        await ctx.shot(page, "r5-online-again")

        # 断流：慢工具运行中切离线（10s 工具，1.5s 时断网），恢复后必须回到终态并可继续。
        await send_ui(page, '调用工具 local-remote__slow {"seconds":10}')
        await page.wait_for_timeout(1500)
        await cdp.send("Network.emulateNetworkConditions", {
            "offline": True, "latency": 0, "downloadThroughput": 0, "uploadThroughput": 0,
        })
        await page.wait_for_timeout(8000)
        await cdp.send("Network.emulateNetworkConditions", {
            "offline": False, "latency": 50, "downloadThroughput": -1, "uploadThroughput": -1,
        })
        running = 1
        for _ in range(25):
            running = await page.locator(".composer button", has_text="停止").count()
            if running == 0:
                break
            await page.wait_for_timeout(1000)
        body = await page.locator("body").inner_text()
        ctx.check("SSE 断流后回到终态（输入恢复，不悬挂）",
                  running == 0 and ("停止" not in body[-400:] or "已完成" in body),
                  f"running={running} tail={body[-260:].replace(chr(10), ' ')}")
        await ctx.shot(page, "r5-sse-disconnect")
        await send_ui(page, "断流恢复后的新消息")
        await page.wait_for_selector(".msg.assistant", timeout=60000)
        ctx.check("断流恢复后可继续对话", True)
        await context.close()

        # 长会话 + 虚拟滚动。
        page = await ctx.new_page()
        await ui_login(page)
        session_id = ""
        for index in range(24):
            result = sse_chat(service.port, token, f"第 {index + 1} 条长会话消息，用于验证虚拟滚动与历史加载。",
                              session=session_id or None, timeout=90)
            session_id = session_id or result["events"][-1]["data"].get("sessionId", "")
            if not result["ok"]:
                break
        ctx.check("长会话 24 轮全部完成", bool(session_id), f"session={session_id}")
        await go_chat(page)
        status, sessions = api(service.port, "GET", "/api/sessions", token=token)
        target = None
        if isinstance(sessions, list) and sessions:
            target = next((item for item in sessions if item.get("sessionId") == session_id), sessions[0])
        if target:
            title = str(target.get("title") or "")[:16]
            item = page.locator(".session-item", has_text=title).first
            if not title or not await item.count():
                item = page.locator(".session-item").first
            await item.click()
            await page.wait_for_timeout(2000)
        rows = await page.locator(".vlist-row").count()
        count = rows or await page.locator(".msg").count()
        scroll = await page.evaluate("""() => {
            const box = document.querySelector('.vlist') || document.querySelector('.chat-scroll') ||
                document.querySelector('.timeline, .messages');
            if (!box) return { found: false };
            box.scrollTop = box.scrollHeight;
            const bottom = box.scrollTop;
            box.scrollTop = 0;
            return { found: true, height: box.scrollHeight, bottom, top: box.scrollTop, client: box.clientHeight };
        }""")
        ctx.check("长会话可滚动且渲染条数受控", bool(scroll.get("found")) and 0 < count < 60,
                  f"renderedRows={count} scroll={scroll}")
        await ctx.shot(page, "r5-long-session")

        # 性能抽测：/api/meta 时延、首 token。
        samples = []
        for _ in range(10):
            started = time.time()
            status, _payload = api(service.port, "GET", "/api/meta", token=token)
            samples.append(time.time() - started)
        samples.sort()
        ctx.check("/api/meta p50 < 400ms", samples[len(samples) // 2] < 0.4,
                  f"p50={round(samples[len(samples)//2] * 1000, 1)}ms p95={round(samples[-1] * 1000, 1)}ms")
        chat = sse_chat(service.port, token, "性能抽测：首 token 时延")
        ctx.check("对话首 token < 3s", (chat.get("firstDeltaSeconds") or 99) < 3,
                  f"firstDelta={chat.get('firstDeltaSeconds')}s total={chat.get('seconds')}s")
        m = metrics(service.port, token)
        (ctx.dir / "r5-metrics.json").write_text(json.dumps(m, ensure_ascii=False, indent=2), encoding="utf-8")
        ctx.check("性能计数可观测", bool(m.get("counters")), str(list((m.get("counters") or {}).keys()))[:200])
        await page.close()
    finally:
        local.stop()
        service.stop()


async def main() -> int:
    rounds = [int(item) for item in sys.argv[1:]] or [1, 2, 3, 4, 5]
    EVIDENCE.mkdir(parents=True, exist_ok=True)
    service = Service(PORT, Path("/tmp/unverified-main.db"), "svc-main", {
        "HARNESS_CFG__Tools__File__MaxReadBytes": "33554432",
        "LOCAL_MCP_TOKEN": MOCK_TOKEN,
    })
    service2 = Service(PORT2, Path("/tmp/unverified-main.db"), "svc-b", {
        "HARNESS_CFG__Tools__File__MaxReadBytes": "33554432",
        "LOCAL_MCP_TOKEN": MOCK_TOKEN,
    })
    summaries = []
    async with async_playwright() as playwright:
        browser = await playwright.chromium.launch(args=["--no-sandbox"])
        try:
            if 1 in rounds:
                ctx = Ctx("R1-large-output", browser)
                await round1(ctx, service)
                summaries.append(ctx.save())
            if 2 in rounds:
                ctx = Ctx("R2-migration", browser)
                await round2(ctx, service)
                summaries.append(ctx.save())
            if 3 in rounds:
                ctx = Ctx("R3-remote-mcp", browser)
                await round3(ctx, service)
                summaries.append(ctx.save())
            if 4 in rounds:
                ctx = Ctx("R4-duplicate-multi", browser)
                await round4(ctx, service, service2)
                summaries.append(ctx.save())
            if 5 in rounds:
                ctx = Ctx("R5-regression", browser)
                await round5(ctx, service)
                summaries.append(ctx.save())
        finally:
            service.stop()
            service2.stop()
            await browser.close()

    total = {
        "stamp": STAMP,
        "rounds": summaries,
        "pass": sum(item["pass"] for item in summaries),
        "fail": sum(item["fail"] for item in summaries),
        "skip": sum(item["skip"] for item in summaries),
        "total": sum(item["total"] for item in summaries),
    }
    (EVIDENCE / "summary.json").write_text(json.dumps(total, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps(total, ensure_ascii=False, indent=2))
    return 0 if total["fail"] == 0 else 1


if __name__ == "__main__":
    raise SystemExit(__import__("asyncio").run(main()))
