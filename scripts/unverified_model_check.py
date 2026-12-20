#!/usr/bin/env python3
"""第 7 项验证：真实厂商模型不可用时的本地 OpenAI 兼容桩（非真实厂商）。

覆盖：分片流式、工具调用增量、429 重试、响应超时；并记录“无厂商密钥”的环境事实。
输出：evidence/unverified-model-<stamp>/{checks.json,*.sse.json,*.png}
"""
from __future__ import annotations

import json
import os
import signal
import subprocess
import sys
import time
import urllib.error
import urllib.request
from datetime import datetime
from pathlib import Path

from playwright.async_api import async_playwright

REPO = Path(__file__).resolve().parent.parent
STAMP = datetime.now().strftime("%Y%m%d-%H%M%S")
EVIDENCE = REPO / "evidence" / f"unverified-model-{STAMP}"
PORT = 5170
ADMIN = ("admin", "Admin12345!")
STUB_LOG = Path("/tmp/unverified-stub.log")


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
                return response.status, {"raw": raw.decode("utf-8", "replace")[:500]}
    except urllib.error.HTTPError as error:
        return error.code, {"raw": error.read().decode("utf-8", "replace")[:500]}
    except Exception as error:  # noqa: BLE001
        return 0, {"error": str(error)}


def sse_chat(token: str, message: str, agent: str, timeout: float = 120) -> dict:
    request = urllib.request.Request(
        f"http://localhost:{PORT}/api/chat",
        data=json.dumps({"message": message, "agent": agent}).encode(), method="POST")
    request.add_header("Content-Type", "application/json")
    request.add_header("Accept", "text/event-stream")
    request.add_header("Authorization", "Bearer " + token)
    events: list[dict] = []
    text: list[str] = []
    current = ""
    started = time.time()
    error = ""
    done = False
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
                    try:
                        payload = json.loads(line[5:].strip())
                    except json.JSONDecodeError:
                        payload = {}
                    events.append({"event": current, "data": payload})
                    if current == "delta":
                        text.append(str(payload.get("text") or ""))
                    if current == "error":
                        error = str(payload.get("message") or payload)
                    if current == "done":
                        done = True
                        break
                if time.time() - started > timeout:
                    error = "client-timeout"
                    break
    except Exception as exc:  # noqa: BLE001
        error = str(exc)
    return {
        "done": done, "error": error, "text": "".join(text),
        "toolEnds": [item["data"] for item in events if item["event"] == "tool_end"],
        "events": events, "seconds": round(time.time() - started, 2),
    }


def main() -> int:
    EVIDENCE.mkdir(parents=True, exist_ok=True)
    checks: list[dict] = []

    def check(name: str, ok: bool, detail: str = "") -> None:
        checks.append({"name": name, "status": "PASS" if ok else "FAIL", "detail": detail[:1500]})
        print(f"[{'PASS' if ok else 'FAIL'}] {name} — {detail}", flush=True)

    # 环境事实：不打印密钥，只记录变量名是否存在。
    key_names = [name for name in os.environ if name.upper().endswith(("API_KEY", "_KEY")) and "STUB" not in name.upper()]
    check("环境中没有可用的厂商模型密钥", not key_names, f"匹配变量名={key_names or '无'}")

    if STUB_LOG.exists():
        STUB_LOG.unlink()
    stub = subprocess.Popen(
        [sys.executable, str(REPO / "scripts" / "unverified_model_stub.py")],
        stdout=(EVIDENCE / "stub.out").open("a", encoding="utf-8"),
        stderr=subprocess.STDOUT, preexec_fn=os.setsid)

    db = Path("/tmp/unverified-model.db")
    for suffix in ("", "-shm", "-wal"):
        path = Path(str(db) + suffix)
        if path.exists():
            path.unlink()
    env = os.environ.copy()
    env.update({
        "PATH": "/home/trae/.dotnet:" + env.get("PATH", ""),
        "HARNESS_MODEL_PROVIDER": "mock",
        "HARNESS_ADMIN_PASSWORD": ADMIN[1],
        "HARNESS_CFG__Seed__AdminMustChangePassword": "false",
        "HARNESS_STUB_KEY": "stub-key-not-a-real-vendor-key",
        "HARNESS_DB_CONNECTION": f"Data Source={db}",
        "HARNESS_WEB_PORT": str(PORT),
    })
    service = subprocess.Popen(
        ["dotnet", "run", "--project", "src/AgentHarness.Web", "--no-build"],
        cwd=REPO, env=env, stdout=(EVIDENCE / "service.log").open("a", encoding="utf-8"),
        stderr=subprocess.STDOUT, preexec_fn=os.setsid)

    token = ""
    try:
        deadline = time.time() + 180
        while time.time() < deadline:
            status, payload = api(PORT, "POST", "/api/auth/login", {"username": ADMIN[0], "password": ADMIN[1]})
            if status == 200 and isinstance(payload, dict) and payload.get("token"):
                token = payload["token"]
                break
            time.sleep(1)
        check("服务启动并登录", bool(token))

        status, model = api(PORT, "POST", "/api/admin/models", {
            "name": "local-stub", "provider": "openai-compatible", "model": "stub-model",
            "baseUrl": "http://127.0.0.1:5181/v1", "timeoutSeconds": 5, "maxRetries": 2,
            "apiKeyEnv": "HARNESS_STUB_KEY", "enabled": True, "description": "本地 OpenAI 兼容桩（非真实厂商）",
        }, token)
        check("创建本地 OpenAI 兼容模型档案", status in (200, 201), f"HTTP {status} {json.dumps(model, ensure_ascii=False)[:160]}")
        status, agent = api(PORT, "POST", "/api/admin/agents", {
            "id": "stub-agent", "name": "桩模型档案", "model": "local-stub", "mode": "execute",
            "tools": {"include": [], "exclude": []}, "skills": {}, "mcpServers": [],
        }, token)
        check("创建使用桩模型的智能体", status in (200, 201), f"HTTP {status}")

        tool = sse_chat(token, "TOOL_SCENARIO：请先调用时间工具再总结", "stub-agent")
        (EVIDENCE / "tool-scenario.sse.json").write_text(json.dumps(tool, ensure_ascii=False)[:200000], encoding="utf-8")
        tool_end = next((item for item in tool["toolEnds"] if item.get("name") == "now"), {})
        check("分片流式 + 工具调用增量被正确解析",
              tool["done"] and bool(tool_end) and tool_end.get("status") == "Succeeded" and "TOOL_DONE" in tool["text"],
              f"tool={tool_end.get('name')} status={tool_end.get('status')} text={tool['text'][:120]}")

        retry = sse_chat(token, "429_SCENARIO：验证限流重试", "stub-agent")
        log_text = STUB_LOG.read_text(encoding="utf-8") if STUB_LOG.exists() else ""
        attempts = log_text.count("429_SCENARIO")
        check("429 限流后自动重试成功",
              "RETRY_OK" in retry["text"] and attempts >= 3,
              f"attempts={attempts} text={retry['text'][:120]} seconds={retry['seconds']}")
        (EVIDENCE / "retry-scenario.sse.json").write_text(json.dumps(retry, ensure_ascii=False)[:200000], encoding="utf-8")

        timeout = sse_chat(token, "TIMEOUT_SCENARIO：验证超时处理", "stub-agent", timeout=90)
        check("模型超时被终止并回传错误（不悬挂）",
              timeout["seconds"] < 60 and (bool(timeout["error"]) or not timeout["done"]),
              f"seconds={timeout['seconds']} error={timeout['error'][:160]} done={timeout['done']}")
        (EVIDENCE / "timeout-scenario.sse.json").write_text(json.dumps(timeout, ensure_ascii=False)[:200000], encoding="utf-8")
        check("超时后服务仍健康", api(PORT, "GET", "/api/health")[0] == 200)

        # 浏览器证据：把默认档案指向桩模型，确保 UI 对话走桩而不是真实厂商。
        status, _info = api(PORT, "GET", "/api/admin/agents", token=token)
        default_id = (_info or {}).get("defaultAgent") or "default"
        status, _bind = api(PORT, "PUT", f"/api/admin/agents/{default_id}", {"model": "local-stub"}, token)
        check("默认档案切到桩模型（供 UI 验证）", status == 200, f"HTTP {status} agent={default_id}")

        async def browser_checks() -> None:
            async with async_playwright() as playwright:
                browser = await playwright.chromium.launch(args=["--no-sandbox"])
                page = await browser.new_page(viewport={"width": 1440, "height": 900}, locale="zh-CN")
                await page.goto(f"http://localhost:{PORT}/#/", wait_until="networkidle")
                if await page.locator('input[autocomplete="username"]').count():
                    await page.fill('input[autocomplete="username"]', ADMIN[0])
                    await page.fill('input[type="password"]', ADMIN[1])
                    await page.click('button:has-text("登录")')
                    await page.wait_for_timeout(2000)
                await page.goto(f"http://localhost:{PORT}/#/config/models", wait_until="networkidle")
                await page.wait_for_timeout(1200)
                body = await page.locator("body").inner_text()
                check("模型页展示本地兼容桩档案", "local-stub" in body, body[:200].replace("\n", " "))
                await page.screenshot(path=str(EVIDENCE / "model-page.png"), full_page=True)
                await page.locator(".rail-item", has_text="对话工作台").first.click()
                await page.wait_for_selector(".composer textarea", timeout=20000)
                await page.wait_for_timeout(800)
                await page.locator(".composer textarea").first.fill("STUB_UI：你好")
                await page.locator(".composer button", has_text="发送").first.click()
                text = ""
                for _ in range(30):
                    await page.wait_for_timeout(1000)
                    text = await page.locator("body").inner_text()
                    if "STUB_OK" in text:
                        break
                check("浏览器对话走桩模型返回", "STUB_OK" in text, text[-300:].replace("\n", " "))
                await page.wait_for_timeout(1000)
                await page.screenshot(path=str(EVIDENCE / "chat-stub.png"), full_page=True)
                await browser.close()

        import asyncio
        try:
            asyncio.run(browser_checks())
        except Exception as error:  # noqa: BLE001
            check("浏览器证据采集", False, str(error)[:300])
    finally:
        try:
            os.killpg(os.getpgid(service.pid), signal.SIGTERM)
            service.wait(timeout=20)
        except Exception:  # noqa: BLE001
            pass
        try:
            os.killpg(os.getpgid(stub.pid), signal.SIGKILL)
        except Exception:  # noqa: BLE001
            pass

    summary = {
        "pass": sum(1 for item in checks if item["status"] == "PASS"),
        "fail": sum(1 for item in checks if item["status"] == "FAIL"),
        "total": len(checks),
        "note": "本地 OpenAI 兼容桩，非真实厂商；真实厂商需外部凭据（环境阻塞）",
    }
    (EVIDENCE / "checks.json").write_text(json.dumps(checks, ensure_ascii=False, indent=2), encoding="utf-8")
    (EVIDENCE / "summary.json").write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps(summary, ensure_ascii=False))
    return 0 if summary["fail"] == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
