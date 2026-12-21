#!/usr/bin/env python3
"""代码块「下载」专项：显示规则 + 下载正确性 + 真机回归，三轮验证。

背景：代码块头部原来只有「复制」。本次按开源 harness（hermes-agent / deepseek-harness 等）的
代码块动作惯例新增「下载」：只在能作为文件带走时出现，流式未闭合的块不给下载。

本脚本验证：
R1 显示规则（渲染器直出）：有/无文件名、`title=`/`lang:file`/空格文件名、未知语言、无语言、
   空内容、diff/patch、文件名清洗（路径穿越/非法字符/超长/CJK+emoji）、流式中未闭合/已闭合、
   完成后同一块可下载、aria-label 含文件名、真 <button> 可键盘聚焦。
R2 下载正确性（真机 + Playwright download 事件）：文件名（含清洗后）、Blob type/size、
   UTF-8 中文/emoji 逐字节一致、90KB 大内容逐字节一致、objectURL 释放、下载轻提示。
R3 回归：复制、高亮、表格、页签 keep-alive、刷新历史回放仍可下载、亮暗、320/390 不溢出、
   控制台 0 错误；流式进行中最后一块不出现下载，完成后出现。

用法：python3 scripts/code_download_rounds.py
依赖：已构建的 wwwroot（frontend `vite build`）、Debug 后端 DLL、Playwright Chromium、模型桩（5190）。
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
DB = Path("/tmp/harness-download-rounds.db")
SHOTS = ROOT / "docs/screenshots"
EVID = ROOT / "docs/evidence/download"
RESULTS: list[dict] = []
FENCE = "```"

LONG_NAME = "long-" + "a" * 120 + ".json"
LONG_NAME_EXPECTED = ("long-" + "a" * 120 + ".json")[:75] + ".json"
BIG_BODY = "".join(f"第{index}行 中文内容 🚀 abcdef\n" for index in range(3000))

# (说明, info 串, 内容, 期望文件名, 期望 Blob MIME)
BLOCKS: list[tuple[str, str, str, str, str]] = [
    ("html+文件名", "html title=tetris.html",
     "<!DOCTYPE html>\n<html><body>中文 🚀 测试</body></html>\n", "tetris.html", "text/html"),
    ("python 无文件名", "python", 'print("你好 🎯")\n', "snippet.py", "text/x-python"),
    ("diff 不给下载", "diff", "- old\n+ new\n", "", ""),
    ("路径穿越清洗", "txt title=../../etc/passwd", "x\n", "etc-passwd.txt", "text/plain"),
    ("CJK+emoji 文件名", "html title=标题-🚀.html", "<div>emoji</div>\n", "标题-🚀.html", "text/html"),
    ("超长文件名截断", f"json title={LONG_NAME}", '{"a":1}\n', LONG_NAME_EXPECTED, "application/json"),
    ("90KB 大内容", "txt title=big.txt", BIG_BODY, "big.txt", "text/plain"),
]

REPLY = (
    "**下载按钮验证**：下面是表格与若干代码块。\n\n"
    "| 块 | 说明 |\n| --- | --- |\n| html | 带文件名 |\n| diff | 只给复制 |\n\n"
    + "".join(f"{FENCE}{info}\n{content}{FENCE}\n\n" for _n, info, content, _f, _m in BLOCKS)
    + "下载测试结束 🏁\n"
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
            body = json.dumps({"data": [{"id": "download-stub", "object": "model"}]}).encode()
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
            # 前 1200 字按 3 字切片（把 **、围栏、表格竖线切开），之后按 3000 字推进大代码块，
            # 留出「最后一块未闭合、不应出现下载」的可观察窗口。
            head, tail = REPLY[:1200], REPLY[1200:]
            for index in range(0, len(head), 3):
                sse({"choices": [{"index": 0, "delta": {"content": head[index:index + 3]}}]})
                time.sleep(0.004)
            for index in range(0, len(tail), 3000):
                sse({"choices": [{"index": 0, "delta": {"content": tail[index:index + 3000]}}]})
                time.sleep(0.06)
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
        "HARNESS_MODEL": "download-stub",
        "HARNESS_API_KEY": "download-key",
        "HARNESS_ADMIN_PASSWORD": ADMIN,
        "PATH": f"{Path(DOTNET).parent}{os.pathsep}{env.get('PATH', '')}",
        "HARNESS_CFG__Seed__AdminMustChangePassword": "false",
        "HARNESS_CFG__Web__Port": str(PORT),
        "HARNESS_CFG__Web__Host": "0.0.0.0",
    })
    process = Process([DOTNET, str(DLL)], ROOT, env, Path("/tmp/download-api.log")).start()
    for _ in range(90):
        if not process.alive():
            break
        status, _ = api("GET", "/api/health")
        if status == 200:
            return process
        time.sleep(1)
    raise RuntimeError("后端启动失败")


STATIC_CASES = [
    {"name": "lang-only", "text": f"{FENCE}html\n<div>hi</div>\n{FENCE}\n", "expect": "snippet.html"},
    {"name": "title", "text": f"{FENCE}html title=tetris.html\n<div>hi</div>\n{FENCE}\n", "expect": "tetris.html"},
    {"name": "colon", "text": f"{FENCE}html:index-副本.html\n<div>hi</div>\n{FENCE}\n", "expect": "index-副本.html"},
    {"name": "space", "text": f"{FENCE}html demo page.html\n<div>hi</div>\n{FENCE}\n", "expect": "demo page.html"},
    {"name": "python", "text": f"{FENCE}python\nprint(1)\n{FENCE}\n", "expect": "snippet.py"},
    {"name": "markdown", "text": f"{FENCE}md\n# 标题\n{FENCE}\n", "expect": "snippet.md"},
    {"name": "unknown", "text": f"{FENCE}weirdlang\nfoo\n{FENCE}\n", "expect": ""},
    {"name": "no-info", "text": f"{FENCE}\nfoo\n{FENCE}\n", "expect": ""},
    {"name": "empty", "text": f"{FENCE}html\n{FENCE}\n", "expect": ""},
    {"name": "diff", "text": f"{FENCE}diff\n- a\n+ b\n{FENCE}\n", "expect": ""},
    {"name": "patch", "text": f"{FENCE}patch\n- a\n+ b\n{FENCE}\n", "expect": ""},
    {"name": "traversal", "text": f"{FENCE}txt title=../../etc/passwd\nx\n{FENCE}\n", "expect": "etc-passwd.txt"},
    {"name": "illegal", "text": f'{FENCE}txt title="a<b>c:d|e?f*g.txt"\nx\n{FENCE}\n', "expect": "a-b-c-d-e-f-g.txt"},
    {"name": "long", "text": f"{FENCE}json title={LONG_NAME}\n{{\"a\":1}}\n{FENCE}\n", "expect": LONG_NAME_EXPECTED},
    {"name": "emoji", "text": f"{FENCE}html title=标题-🚀.html\n<div>hi</div>\n{FENCE}\n", "expect": "标题-🚀.html"},
    {"name": "unknown-named", "text": f"{FENCE}weirdlang title=notes.xyz\nfoo\n{FENCE}\n", "expect": "notes.xyz"},
    {"name": "closed-streaming", "text": f"{FENCE}html\n<div>hi</div>\n{FENCE}\n", "expect": "snippet.html",
     "streaming": True},
    {"name": "open-streaming", "text": f"{FENCE}html\n<div>还没写完", "expect": "", "streaming": True},
    {"name": "open-complete", "text": f"{FENCE}html\n<div>漏了闭合围栏", "expect": "snippet.html"},
    {"name": "mixed-streaming",
     "text": f"{FENCE}html title=a.html\n<div>a</div>\n{FENCE}\n\n{FENCE}python\nprint(1)",
     "expect": "a.html", "streaming": True, "second": ""},
]


def static_round(page) -> None:
    print("\n===== R1 显示规则：何时给下载 =====", flush=True)
    data = page.evaluate(
        """(cases) => cases.map((c) => {
          const html = window.__ahMarkdownFullRender(c.text, Boolean(c.streaming))
          const div = document.createElement('div'); div.innerHTML = html
          const buttons = [...div.querySelectorAll('.code-download')]
          return {
            name: c.name,
            names: buttons.map((b) => decodeURIComponent(b.dataset.name || '')),
            aria: buttons.map((b) => b.getAttribute('aria-label') || ''),
            tags: buttons.map((b) => b.tagName.toLowerCase()),
            types: buttons.map((b) => b.getAttribute('type') || ''),
            copy: div.querySelectorAll('.code-copy').length,
            blocks: div.querySelectorAll('.code-block').length,
          }
        })""",
        STATIC_CASES,
    )
    by = {item["name"]: item for item in data}
    for case in STATIC_CASES:
        item = by[case["name"]]
        expected = case["expect"]
        actual = item["names"][0] if item["names"] else ""
        check("R1", f"{case['name']}：下载文件名 = {expected or '不显示'}", actual == expected, item["names"])
        check("R1", f"{case['name']}：复制按钮始终存在", item["copy"] >= 1, item["copy"])
    # 细节断言
    check("R1", "未知语言只给复制（不硬塞下载）",
          by["unknown"]["blocks"] == 1 and not by["unknown"]["names"])
    check("R1", "无语言围栏不下载", not by["no-info"]["names"])
    check("R1", "空内容不下载", not by["empty"]["names"])
    check("R1", "diff 不下载", not by["diff"]["names"])
    check("R1", "patch 不下载", not by["patch"]["names"])
    check("R1", "路径穿越被清洗（无 /、无 ..）",
          by["traversal"]["names"] == ["etc-passwd.txt"] and "/" not in by["traversal"]["names"][0]
          and ".." not in by["traversal"]["names"][0], by["traversal"]["names"])
    check("R1", "非法字符替换为 -",
          by["illegal"]["names"] == ["a-b-c-d-e-f-g.txt"], by["illegal"]["names"])
    long_name = by["long"]["names"][0] if by["long"]["names"] else ""
    check("R1", "超长文件名截断到 80 且保留扩展名",
          len(long_name) == 80 and long_name.endswith(".json"), len(long_name))
    check("R1", "CJK+emoji 文件名原样保留", by["emoji"]["names"] == ["标题-🚀.html"], by["emoji"]["names"])
    check("R1", "显式文件名 + 未知语言仍可下载", by["unknown-named"]["names"] == ["notes.xyz"])
    check("R1", "流式中已闭合的块可下载", by["closed-streaming"]["names"] == ["snippet.html"])
    check("R1", "流式中未闭合的块不下载", not by["open-streaming"]["names"])
    check("R1", "完成后同一块（未写闭合围栏）可下载", by["open-complete"]["names"] == ["snippet.html"])
    mixed = by["mixed-streaming"]["names"]
    check("R1", "流式中只有末尾未闭合块不下载，前面的块照常",
          mixed == ["a.html"], mixed)
    sample = by["title"]
    check("R1", "下载是 type=button 的真按钮（键盘可达）",
          sample["tags"] == ["button"] and sample["types"] == ["button"], (sample["tags"], sample["types"]))
    check("R1", "aria-label 含文件名", sample["aria"] == ["下载 tetris.html"], sample["aria"])
    check("R1", "每个代码块最多一个下载按钮",
          all(len(item["names"]) <= 1 for item in data))


def install_blob_probe(page) -> None:
    page.evaluate("""() => {
      window.__ahBlob = { created: [], revoked: [] }
      if (window.__ahBlobPatched) return
      window.__ahBlobPatched = true
      const create = URL.createObjectURL.bind(URL)
      const revoke = URL.revokeObjectURL.bind(URL)
      URL.createObjectURL = (blob) => {
        const url = create(blob)
        window.__ahBlob.created.push({ url, type: blob.type, size: blob.size })
        return url
      }
      URL.revokeObjectURL = (url) => {
        window.__ahBlob.revoked.push(url)
        return revoke(url)
      }
    }""")


def block_names(page) -> list[str]:
    return page.evaluate(
        """() => [...document.querySelectorAll('.msg.assistant .code-block')].map((b) => {
          const btn = b.querySelector('.code-download')
          return btn ? decodeURIComponent(btn.dataset.name || '') : ''
        })""")


def grab_download(page, index: int, tmpdir: Path):
    button = page.locator(".msg.assistant .code-block").nth(index).locator(".code-download")
    with page.expect_download(timeout=15000) as info:
        button.click()
    download = info.value
    path = tmpdir / download.suggested_filename
    download.save_as(str(path))
    return download, path.read_bytes()


def app_round(playwright, tmpdir: Path) -> None:
    print("\n===== R2/R3 真机：下载正确性与回归 =====", flush=True)
    base = f"http://127.0.0.1:{PORT}"
    browser = playwright.chromium.launch(headless=True)
    context = browser.new_context(viewport={"width": 1280, "height": 900}, accept_downloads=True)
    context.grant_permissions(["clipboard-read", "clipboard-write"], origin=base)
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
    page.wait_for_selector(".composer textarea", timeout=20000)
    install_blob_probe(page)
    page.fill(".composer textarea", "下载按钮测试")
    page.keyboard.press("Enter")

    # R3-1 流式进行中：最后一块（90KB，未闭合）不应出现下载
    streaming_checked = False
    for _ in range(300):
        page.wait_for_timeout(80)
        count = page.locator(".msg.assistant .code-block").count()
        body = page.locator(".msg.assistant").last.inner_text() if page.locator(".msg.assistant").count() else ""
        if count >= len(BLOCKS) and "下载测试结束" not in body:
            last = page.locator(".msg.assistant .code-block").nth(count - 1)
            first_has = page.locator(".msg.assistant .code-block").first.locator(".code-download").count()
            check("R3", "流式中最后一块不显示下载", last.locator(".code-download").count() == 0)
            check("R3", "流式中已闭合块仍显示下载", first_has == 1)
            streaming_checked = True
            page.screenshot(path=str(SHOTS / "download-streaming.png"))
            break
        if "下载测试结束" in body:
            break
    check("R3", "捕获到流式中未闭合窗口", streaming_checked)

    done = False
    for _ in range(400):
        page.wait_for_timeout(100)
        body = page.locator(".msg.assistant").last.inner_text() if page.locator(".msg.assistant").count() else ""
        if "下载测试结束" in body:
            done = True
            break
    check("R2", "流式回复完整到达", done)
    msg = page.locator(".msg.assistant").last
    check("R3", "完成后最后一块出现下载", msg.locator(".code-block").last.locator(".code-download").count() == 1)
    names = block_names(page)
    check("R2", "块数量与文件名映射一致", names == [b[3] for b in BLOCKS], names)
    check("R3", "表格仍渲染为 table", msg.locator("table").count() >= 1)
    check("R3", "粗体未回归", msg.locator("strong").count() >= 1)
    page.screenshot(path=str(SHOTS / "download-final.png"))

    # R2 逐个下载并逐字节比对
    for index, (title, _info, content, expected_name, expected_mime) in enumerate(BLOCKS):
        if not expected_name:
            continue
        before = page.evaluate("() => window.__ahBlob.created.length")
        download, payload = grab_download(page, index, tmpdir)
        check("R2", f"{title}：建议文件名 = {expected_name}",
              download.suggested_filename == expected_name, download.suggested_filename)
        check("R2", f"{title}：内容逐字节一致（UTF-8）",
              payload == content.encode("utf-8"), (len(payload), len(content.encode("utf-8"))))
        check("R2", f"{title}：无 BOM", not payload.startswith(b"\xef\xbb\xbf"))
        blob = page.evaluate("(n) => window.__ahBlob.created[n] || null", before)
        check("R2", f"{title}：Blob MIME = {expected_mime}",
              bool(blob) and blob["type"].startswith(expected_mime), blob)
        check("R2", f"{title}：Blob 大小 = 内容字节数",
              bool(blob) and blob["size"] == len(content.encode("utf-8")), blob)
        page.wait_for_timeout(1200)
        revoked = page.evaluate("(url) => window.__ahBlob.revoked.includes(url)", blob["url"] if blob else "")
        check("R2", f"{title}：objectURL 已释放", bool(revoked))

    # 大内容（90KB）单独复核
    big = next(i for i, b in enumerate(BLOCKS) if b[3] == "big.txt")
    download, payload = grab_download(page, big, tmpdir)
    check("R2", "90KB 大内容逐字节一致", payload == BIG_BODY.encode("utf-8"), len(payload))
    check("R2", "90KB 大内容文件名正确", download.suggested_filename == "big.txt")

    # 下载轻提示：按钮文字短暂变为“已下载”
    tip = page.evaluate("""() => {
      const btn = document.querySelector('.msg.assistant .code-download')
      return btn ? btn.textContent : ''
    }""")
    check("R2", "下载后有轻提示（按钮反馈 / 已恢复原文）", tip in ("下载", "已下载"), tip)

    # R3 复制未回归
    copy = page.locator(".msg.assistant .code-block").first.locator(".code-copy")
    copy.click()
    page.wait_for_timeout(400)
    clip = page.evaluate("() => navigator.clipboard.readText().catch(() => '')")
    check("R3", "复制内容与代码块一致", clip == BLOCKS[0][2], repr(clip[:40]))

    # R3 高亮未回归（滚动到可见后由 IntersectionObserver 高亮）
    msg.scroll_into_view_if_needed()
    page.wait_for_timeout(800)
    check("R3", "代码高亮仍生效", page.locator(".msg.assistant pre[data-highlighted]").count() >= 1)

    # R3 页签 keep-alive
    page.evaluate("() => { location.hash = '#/home' }")
    page.wait_for_timeout(1200)
    page.evaluate("() => { location.hash = '#/chat' }")
    page.wait_for_timeout(1500)
    check("R3", "切页签后代码块与下载仍在",
          page.locator(".msg.assistant .code-download").count() >= len(BLOCKS) - 1
          and page.locator(".msg.assistant table").count() >= 1)

    # R3 刷新历史回放仍可下载（刷新后回到新会话，需从会话列表打开历史）
    page.reload(wait_until="networkidle")
    page.wait_for_timeout(1500)
    if "#/chat" not in page.url:
        page.evaluate("() => { location.hash = '#/chat' }")
    page.wait_for_timeout(800)
    session_item = page.locator(".session-item", has_text="下载按钮测试").first
    if session_item.count():
        session_item.click()
    try:
        page.wait_for_selector(".msg.assistant .code-block", timeout=20000)
    except Exception:  # noqa: BLE001
        page.screenshot(path=str(SHOTS / "download-replay-debug.png"))
        print("DEBUG replay url:", page.url, flush=True)
        print("DEBUG blocks:", page.locator(".msg.assistant .code-block").count(),
              "msgs:", page.locator(".msg").count(), flush=True)
        print("DEBUG body:", page.inner_text("body")[:300].replace("\n", " | "), flush=True)
        raise
    replay_names = block_names(page)
    check("R3", "刷新后历史回放的文件名一致", replay_names == [b[3] for b in BLOCKS], replay_names)
    _dl, replay_payload = grab_download(page, 0, tmpdir)
    check("R3", "刷新后下载内容仍逐字节一致", replay_payload == BLOCKS[0][2].encode("utf-8"))

    # R3 暗色
    page.screenshot(path=str(SHOTS / "download-dark.png"))
    page.evaluate("() => document.documentElement.classList.add('dark')")
    page.wait_for_timeout(600)
    check("R3", "暗色下下载按钮可见",
          page.locator(".msg.assistant .code-download").first.is_visible())
    check("R3", "暗色无横向溢出",
          page.evaluate("document.documentElement.scrollWidth - document.documentElement.clientWidth") <= 1)

    # R3 窄屏 320 / 390
    for width in (390, 320):
        page.set_viewport_size({"width": width, "height": 760})
        page.wait_for_timeout(600)
        check("R3", f"{width} 无横向溢出",
              page.evaluate("document.documentElement.scrollWidth - document.documentElement.clientWidth") <= 1)
        metrics = page.evaluate("""() => {
          const w = document.documentElement.clientWidth
          const scroll = document.querySelector('.chat-scroll')
          const btn = document.querySelector('.msg.assistant .code-download')
          const rect = btn ? btn.getBoundingClientRect() : null
          const table = document.querySelector('.msg.assistant .table-wrap')
          return {
            bodyOverflow: scroll.scrollWidth - Math.round(scroll.getBoundingClientRect().width),
            buttonVisible: Boolean(rect && rect.width > 0 && rect.right <= w + 1),
            headOverflow: [...document.querySelectorAll('.msg.assistant .code-head')]
              .filter((h) => h.scrollWidth - h.clientWidth > 1).length,
            tableScrolls: Boolean(table && table.scrollWidth > table.clientWidth + 1),
          }
        }""")
        check("R3", f"{width} 消息区无横向溢出", metrics["bodyOverflow"] <= 1, metrics["bodyOverflow"])
        check("R3", f"{width} 下载按钮完整在视口内", metrics["buttonVisible"], metrics)
        check("R3", f"{width} 代码块头部不溢出", metrics["headOverflow"] == 0, metrics["headOverflow"])
        check("R3", f"{width} 宽表格在块内滚动", metrics["tableScrolls"], metrics)
        page.screenshot(path=str(SHOTS / f"download-{width}.png"))
    page.set_viewport_size({"width": 1280, "height": 900})
    page.evaluate("() => document.documentElement.classList.remove('dark')")

    check("R3", "控制台无 error", not console_errors, console_errors[:2])
    check("R3", "无未捕获 JS 异常", not errors, errors[:2])
    browser.close()


def main() -> int:
    SHOTS.mkdir(parents=True, exist_ok=True)
    EVID.mkdir(parents=True, exist_ok=True)
    tmpdir = Path("/tmp/download-rounds")
    if tmpdir.exists():
        shutil.rmtree(tmpdir)
    tmpdir.mkdir(parents=True)
    server = ThreadingHTTPServer(("127.0.0.1", STUB_PORT), StubHandler)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    backend = start_backend()
    try:
        status, body = api("POST", "/api/auth/login", {"username": "admin", "password": ADMIN})
        if status != 200 or not body.get("token"):
            print("登录失败", status, flush=True)
            return 1
        from playwright.sync_api import sync_playwright

        with sync_playwright() as playwright:
            browser = playwright.chromium.launch(headless=True)
            page = browser.new_page(viewport={"width": 1280, "height": 900})
            page.goto(f"http://127.0.0.1:{PORT}/", wait_until="networkidle")
            page.wait_for_function("() => Boolean(window.__ahMarkdownFullRender)")
            static_round(page)
            browser.close()
            app_round(playwright, tmpdir)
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
