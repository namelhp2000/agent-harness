#!/usr/bin/env python3
"""AgentHarness harness 执行效率基线 / 优化后对比基准（同一脚本、同一口径）。

测量项：
  - 启动耗时（从进程启动到 /api/health 200）
  - /api/meta 冷启动构建、热缓存、并发冷构建（能力解析缓存与锁粒度）
  - 配置保存（PUT /api/admin/agents/{id}）时延与重建次数（档案构建 / 技能扫描 / MCP 工具集加载）
  - 真实对话 SSE：首事件时延、总耗时、SSE 冲刷次数
  - 进程内存（工作集 / 托管堆）

用法：
  python3 scripts/e2e_harness_perf.py --label baseline
  python3 scripts/e2e_harness_perf.py --label optimized
"""
from __future__ import annotations

import argparse
import asyncio
import json
import os
import signal
import statistics
import subprocess
import sys
import time
import urllib.error
import urllib.request
from datetime import datetime
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
ADMIN = ("admin", "Admin12345!")
DB_PATH = Path("/tmp/harness-perf.db")
PORT = 5170


def base() -> str:
    return f"http://localhost:{PORT}"


def api(method: str, path: str, body: object | None = None, token: str | None = None,
        timeout: float = 60) -> tuple[int, object]:
    data = json.dumps(body).encode() if body is not None else None
    request = urllib.request.Request(base() + path, data=data, method=method)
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


def login() -> str:
    for _ in range(20):
        status, payload = api("POST", "/api/auth/login",
                              {"username": ADMIN[0], "password": ADMIN[1]})
        if status == 200 and isinstance(payload, dict) and payload.get("token"):
            return str(payload["token"])
        time.sleep(0.5)
    raise RuntimeError("登录失败")


def free_port() -> None:
    listed = subprocess.run(["lsof", "-ti", f"tcp:{PORT}"], capture_output=True, text=True, check=False)
    for pid in listed.stdout.split():
        try:
            os.kill(int(pid), signal.SIGKILL)
        except ProcessLookupError:
            pass


class Server:
    def __init__(self, log: Path) -> None:
        self.log = log
        self.proc: subprocess.Popen | None = None

    def start(self) -> float:
        free_port()
        time.sleep(1)
        path = Path(str(DB_PATH))
        for suffix in ("", "-shm", "-wal"):
            candidate = Path(str(path) + suffix)
            if candidate.exists():
                candidate.unlink()
        env = os.environ.copy()
        env.update({
            "PATH": "/home/trae/.dotnet:" + env.get("PATH", ""),
            "HARNESS_MODEL_PROVIDER": "mock",
            "HARNESS_ADMIN_PASSWORD": ADMIN[1],
            "HARNESS_CFG__Seed__AdminMustChangePassword": "false",
            "HARNESS_DB_CONNECTION": f"Data Source={DB_PATH}",
            "HARNESS_WEB_PORT": str(PORT),
        })
        started = time.perf_counter()
        self.proc = subprocess.Popen(
            ["dotnet", "run", "--project", "src/AgentHarness.Web", "--no-build"],
            cwd=REPO, env=env, stdout=self.log.open("w", encoding="utf-8"),
            stderr=subprocess.STDOUT, preexec_fn=os.setsid)
        deadline = time.time() + 120
        while time.time() < deadline:
            status, _ = api("GET", "/api/health", timeout=5)
            if status == 200:
                return (time.perf_counter() - started) * 1000
            time.sleep(0.2)
        raise RuntimeError(f"服务启动超时，见 {self.log}")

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


def counters(token: str) -> dict:
    status, payload = api("GET", "/api/admin/metrics", token=token)
    if status != 200 or not isinstance(payload, dict):
        return {}
    return payload


def diff(before: dict, after: dict, key_path: str) -> int:
    a = before.get("counters", {}).get(key_path, 0) if before else 0
    b = after.get("counters", {}).get(key_path, 0) if after else 0
    return int(b - a)


def timed(fn):
    started = time.perf_counter()
    result = fn()
    return (time.perf_counter() - started) * 1000, result


def stream_chat(token: str, message: str) -> dict:
    body = json.dumps({"sessionId": None, "message": message, "agent": "default"}).encode()
    request = urllib.request.Request(base() + "/api/chat", data=body, method="POST")
    request.add_header("Content-Type", "application/json")
    request.add_header("Authorization", "Bearer " + token)
    request.add_header("Accept", "text/event-stream")
    started = time.perf_counter()
    first = None
    frames = 0
    text = []
    with urllib.request.urlopen(request, timeout=120) as response:
        buffer = b""
        while True:
            chunk = response.read(1024)
            if not chunk:
                break
            if first is None:
                first = (time.perf_counter() - started) * 1000
            buffer += chunk
            while b"\n\n" in buffer:
                frame, buffer = buffer.split(b"\n\n", 1)
                frames += 1
                text.append(frame.decode("utf-8", "replace"))
    total = (time.perf_counter() - started) * 1000
    done = any("event: done" in item for item in text)
    return {
        "first_event_ms": round(first or total, 1),
        "total_ms": round(total, 1),
        "frames": frames,
        "done": done,
    }


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--label", default="baseline")
    args = parser.parse_args()

    stamp = datetime.now().strftime("%Y%m%d-%H%M%S")
    out = REPO / "evidence" / f"perf-{args.label}-{stamp}"
    out.mkdir(parents=True, exist_ok=True)
    server = Server(out / "server.log")
    result: dict = {"label": args.label, "stamp": stamp, "port": PORT}

    try:
        result["startup_ms"] = round(server.start(), 1)
        token = login()
        agents = [item["id"] for item in api("GET", "/api/agents", token=token)[1].get("agents", [])]
        result["agents"] = agents

        # 1) 冷启动：每个档案第一次 /api/meta（构建 + 提供器探测）
        cold = {}
        for agent in agents:
            elapsed, (status, payload) = timed(lambda a=agent: api("GET", f"/api/meta?agent={a}", token=token))
            cold[agent] = {"ms": round(elapsed, 1), "status": status,
                           "tools": len(payload.get("tools", [])) if isinstance(payload, dict) else 0}
        result["meta_cold"] = cold

        # 2) 热缓存：默认档案连续 40 次
        warm: list[float] = []
        for _ in range(40):
            elapsed, (status, _payload) = timed(lambda: api("GET", "/api/meta?agent=default", token=token))
            warm.append(elapsed)
        result["meta_warm"] = {
            "n": len(warm),
            "p50_ms": round(statistics.median(warm), 2),
            "p95_ms": round(sorted(warm)[int(len(warm) * 0.95) - 1], 2),
            "max_ms": round(max(warm), 2),
        }

        # 3) 并发冷构建：强制重载清缓存后 16 个并发请求（4 档案 × 4）
        before = counters(token)
        status, _ = api("POST", "/api/admin/reload", {"force": True}, token=token)
        after_reload = counters(token)

        async def burst() -> float:
            loop = asyncio.get_running_loop()

            def one(agent: str):
                return asyncio.to_thread(api, "GET", f"/api/meta?agent={agent}", None, token)

            started = time.perf_counter()
            await asyncio.gather(*[one(agents[i % len(agents)]) for i in range(16)])
            return (time.perf_counter() - started) * 1000

        burst_ms = asyncio.run(burst())
        after_burst = counters(token)
        result["meta_concurrent"] = {
            "reload_status": status,
            "reload_ms_builds": diff(after_reload, after_burst, "meta.build"),
            "burst16_ms": round(burst_ms, 1),
            "meta_build": diff(after_burst, after_burst, "meta.build"),
            "total_meta_build": after_burst.get("counters", {}).get("meta.build", 0),
        }

        # 4) 配置保存：5 次只改描述，观察全量重建与技能扫描次数
        saves = []
        before = counters(token)
        for index in range(5):
            body = {"description": f"perf-{args.label}-{index}"}
            elapsed, (status, payload) = timed(lambda b=body: api("PUT", "/api/admin/agents/default", b, token=token))
            saves.append({"ms": round(elapsed, 1), "status": status,
                          "applied": payload.get("applied") if isinstance(payload, dict) else None})
        after = counters(token)
        result["config_save"] = {
            "runs": saves,
            "median_ms": round(statistics.median([item["ms"] for item in saves]), 1),
            "factory_build": diff(before, after, "factory.build"),
            "skill_scans": diff(before, after, "skills.scan"),
            "mcp_loads": diff(before, after, "mcp.server.load"),
            "profiles_built": diff(before, after, "runtime.profile.built"),
            "config_apply": diff(before, after, "config.apply"),
            "apply_ms_total": round(after.get("timersMicros", {}).get("config.apply.ms", 0) / 1000, 1),
            "factory_ms_total": round(after.get("timersMicros", {}).get("factory.build.ms", 0) / 1000, 1),
            "skills_scan_ms_total": round(after.get("timersMicros", {}).get("skills.scan.ms", 0) / 1000, 1),
            "mcp_load_ms_total": round(after.get("timersMicros", {}).get("mcp.load.ms", 0) / 1000, 1),
        }

        # 5) 对话 SSE：3 轮
        chats = []
        for index in range(3):
            before = counters(token)
            stats = stream_chat(token, f"性能基线问候 {index}")
            after = counters(token)
            stats["sse_flushes"] = diff(before, after, "sse.flush")
            stats["sse_bytes"] = diff(before, after, "sse.bytes")
            chats.append(stats)
        result["chat"] = chats

        # 6) 资源占用
        snapshot = counters(token)
        result["process"] = snapshot.get("process", {})
        result["counters_final"] = snapshot.get("counters", {})
        result["runtime"] = snapshot.get("runtime", {})

        # /api/health 的启动耗时（banner）
        log_text = (out / "server.log").read_text(encoding="utf-8", errors="replace")
        for line in log_text.splitlines():
            if "启动:" in line:
                result["banner_startup_ms"] = line.strip()
                break
    finally:
        server.stop()

    (out / "perf.json").write_text(json.dumps(result, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps(result, ensure_ascii=False, indent=2))
    print(f"\n证据：{out}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
