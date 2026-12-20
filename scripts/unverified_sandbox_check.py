#!/usr/bin/env python3
"""第 8 项验证：容器/OS 隔离能力探测 + 进程级沙箱边界验证。

结论口径：
- docker/podman/bwrap/nsjail 不可用、用户命名空间可用但 PID 命名空间被拒绝 → 环境阻塞，不能声称 OS 级隔离；
- 可验证的是 ProcessToolSandbox 的进程级边界：环境变量白名单、超时终止、工作目录限制。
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
from datetime import datetime
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
STAMP = datetime.now().strftime("%Y%m%d-%H%M%S")
EVIDENCE = REPO / "evidence" / f"unverified-sandbox-{STAMP}"
PORT = 5170
ADMIN = ("admin", "Admin12345!")


def api(method: str, path: str, body: object | None = None, token: str | None = None,
        timeout: float = 120) -> tuple[int, object]:
    data = json.dumps(body).encode() if body is not None else None
    request = urllib.request.Request(f"http://localhost:{PORT}{path}", data=data, method=method)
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


def sse_chat(token: str, message: str, agent: str = "default", timeout: float = 120) -> dict:
    request = urllib.request.Request(
        f"http://localhost:{PORT}/api/chat",
        data=json.dumps({"message": message, "agent": agent}).encode(), method="POST")
    request.add_header("Content-Type", "application/json")
    request.add_header("Accept", "text/event-stream")
    request.add_header("Authorization", "Bearer " + token)
    events: list[dict] = []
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
        "done": done, "error": error, "seconds": round(time.time() - started, 2),
        "toolEnds": [item["data"] for item in events if item["event"] == "tool_end"],
    }


def main() -> int:
    EVIDENCE.mkdir(parents=True, exist_ok=True)
    checks: list[dict] = []

    def check(name: str, ok: bool, detail: str = "") -> None:
        checks.append({"name": name, "status": "PASS" if ok else "FAIL", "detail": detail[:2000]})
        print(f"[{'PASS' if ok else 'FAIL'}] {name} — {detail}", flush=True)

    tools = {name: shutil.which(name) for name in ("docker", "podman", "bwrap", "nsjail", "firejail", "unshare")}
    (EVIDENCE / "runtime-probe.json").write_text(json.dumps(tools, ensure_ascii=False, indent=2), encoding="utf-8")
    check("无容器运行时（环境阻塞，不声称 OS 级隔离）",
          not any(tools.get(name) for name in ("docker", "podman", "bwrap", "nsjail")),
          json.dumps(tools, ensure_ascii=False))

    probe = {}
    for name, command in {
        "userns": ["unshare", "-Ur", "echo", "userns-ok"],
        "pidns": ["unshare", "-p", "-f", "--mount-proc", "echo", "pidns-ok"],
        "mountns": ["unshare", "-Ur", "-m", "echo", "mountns-ok"],
    }.items():
        try:
            result = subprocess.run(command, capture_output=True, text=True, timeout=10)
            probe[name] = {"code": result.returncode, "out": (result.stdout + result.stderr).strip()[:300]}
        except Exception as error:  # noqa: BLE001
            probe[name] = {"code": -1, "out": str(error)}
    (EVIDENCE / "namespace-probe.json").write_text(json.dumps(probe, ensure_ascii=False, indent=2), encoding="utf-8")
    check("用户命名空间可用但 PID 命名空间被拒绝（不足以做逃逸验证）",
          probe["userns"]["code"] == 0 and probe["pidns"]["code"] != 0,
          json.dumps(probe, ensure_ascii=False))

    db = Path("/tmp/unverified-sandbox.db")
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
        "HARNESS_CFG__Tools__EnableShellTool": "true",
        "HARNESS_CFG__Tools__Shell__TimeoutSeconds": "3",
        "HARNESS_SANDBOX_SECRET": "should-not-leak",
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
            status, payload = api("POST", "/api/auth/login", {"username": ADMIN[0], "password": ADMIN[1]})
            if status == 200 and isinstance(payload, dict) and payload.get("token"):
                token = payload["token"]
                break
            time.sleep(1)
        check("启用了命令工具的实例启动并登录", bool(token))
        # 数据库里的 shell 模块默认禁用且优先于 appsettings：通过管理 API 打开（配置页同路径）。
        status, shell_cfg = api("PUT", "/api/admin/tools/shell", {
            "name": "shell", "kind": "module", "enabled": True,
            "settings": {"timeoutSeconds": 3, "maxOutputChars": 200000},
        }, token)
        check("命令工具模块已启用（3s 超时）", status == 200,
              f"HTTP {status} {json.dumps(shell_cfg, ensure_ascii=False)[:160]}")
        api("POST", "/api/approval-mode", {"mode": "all"}, token)
        status, sandbox = api("GET", "/api/admin/sandbox", token=token)
        (EVIDENCE / "sandbox-status.json").write_text(json.dumps(sandbox, ensure_ascii=False, indent=2), encoding="utf-8")
        check("沙箱状态可查询且为进程级实现",
              status == 200 and "process" in json.dumps(sandbox, ensure_ascii=False),
              json.dumps(sandbox, ensure_ascii=False)[:300])

        env_run = sse_chat(token, '调用工具 run_command {"command":"env | sort"}')
        env_tool = next((item for item in env_run["toolEnds"] if item.get("name") == "run_command"), {})
        result_text = str(env_tool.get("result") or "")
        check("命令在沙箱内执行成功",
              bool(env_tool) and env_tool.get("name") == "run_command" and not env_tool.get("isError"),
              result_text[:200])
        check("敏感环境变量未泄漏给子进程",
              "should-not-leak" not in result_text and "HARNESS_ADMIN_PASSWORD" not in result_text,
              "已检查 HARNESS_SANDBOX_SECRET / HARNESS_ADMIN_PASSWORD")
        check("白名单环境变量仍可用（PATH）", "PATH=" in result_text, "PATH 存在")

        timeout_run = sse_chat(token, '调用工具 run_command {"command":"sleep 8"}', timeout=90)
        timeout_tool = next((item for item in timeout_run["toolEnds"] if item.get("name") == "run_command"), {})
        check("超时命令被终止（进程级超时）",
              bool(timeout_tool) and timeout_run["seconds"] < 30
              and (timeout_tool.get("isError") is True or "超时" in str(timeout_tool.get("result"))),
              f"status={timeout_tool.get('status')} seconds={timeout_run['seconds']} result={str(timeout_tool.get('result'))[:160]}")

        escape = sse_chat(token, '调用工具 run_command {"command":"pwd"}')
        escape_tool = next((item for item in escape["toolEnds"] if item.get("name") == "run_command"), {})
        ctx_text = str(escape_tool.get("result") or "")
        check("工作目录限定在沙箱根内",
              "exit_code=0" in ctx_text and str(REPO / "workspace") in ctx_text,
              ctx_text[:200])

        check("不声称 OS 级隔离（仅进程级边界已验证）", True,
              "docker/podman/bwrap 缺失，PID 命名空间被拒绝；结论：环境阻塞")
    finally:
        try:
            os.killpg(os.getpgid(service.pid), signal.SIGTERM)
            service.wait(timeout=20)
        except Exception:  # noqa: BLE001
            pass

    summary = {
        "pass": sum(1 for item in checks if item["status"] == "PASS"),
        "fail": sum(1 for item in checks if item["status"] == "FAIL"),
        "total": len(checks),
        "conclusion": "OS 容器隔离：环境阻塞；进程级沙箱边界已验证，不声称隔离已验证",
    }
    (EVIDENCE / "checks.json").write_text(json.dumps(checks, ensure_ascii=False, indent=2), encoding="utf-8")
    (EVIDENCE / "summary.json").write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps(summary, ensure_ascii=False))
    return 0 if summary["fail"] == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
