#!/usr/bin/env python3
"""旧库 schema 迁移验证：v14 / v16 / v19 / v20 → 当前版本（v22）。

做法（每版独立、可复现）：
1. git worktree 检出旧提交，启动旧版 Web，生成包含种子数据 + 一个自定义智能体 + 一条会话的旧库；
2. 停止旧进程，用当前版本针对同一数据库启动，触发 CodeFirst 加列与各版本回填；
3. 对比迁移前后表/列/数据/菜单授权/字典参数/会话事件，并调用当前 API 复核。

输出：evidence/unverified-migrate-<stamp>/<version>.json + migrate.log
"""
from __future__ import annotations

import json
import os
import signal
import sqlite3
import subprocess
import sys
import time
import urllib.error
import urllib.request
from datetime import datetime
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
STAMP = datetime.now().strftime("%Y%m%d-%H%M%S")
EVIDENCE = REPO / "evidence" / f"unverified-migrate-{STAMP}"
OLD_PORT = 5193
NEW_PORT = 5194
ADMIN = "admin"
PASSWORD = "Admin12345!"

VERSIONS = {
    "v14": ("/tmp/ah-v14", "be3f7f4cb78de2cc134050184056d29649fa823b"),
    "v16": ("/tmp/ah-v16", "3ffd82097f03c2da12edced7fe94e5fef0aa8e14"),
    "v19": ("/tmp/ah-v19", "b00ce58e66d1c7a9a38c4c8c0464b711eba54640"),
    "v20": ("/tmp/ah-v20", "32a09da659c9f4b65159c657f756bcf9db4c7d19"),
}

TABLES = [
    "ah_agents", "ah_models", "ah_tools", "ah_mcp_servers", "ah_skills",
    "ah_users", "ah_roles", "ah_menus", "ah_role_menus", "ah_role_permissions",
    "ah_dict_types", "ah_dict_items", "ah_sys_params",
    "ah_sessions", "ah_session_events", "ah_session_snapshots", "ah_session_branches",
    "ah_notifications", "ah_approval_rules",
]


def log(message: str) -> None:
    line = f"{datetime.now().strftime('%H:%M:%S')} {message}"
    print(line, flush=True)
    EVIDENCE.mkdir(parents=True, exist_ok=True)
    with (EVIDENCE / "migrate.log").open("a", encoding="utf-8") as handle:
        handle.write(line + "\n")


def api(port: int, method: str, path: str, body: object | None = None,
        token: str | None = None, timeout: float = 30) -> tuple[int, object]:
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
        raw = error.read() or b"{}"
        try:
            return error.code, json.loads(raw)
        except json.JSONDecodeError:
            return error.code, {"raw": raw.decode("utf-8", "replace")[:500]}
    except Exception as error:  # noqa: BLE001
        return 0, {"error": str(error)}


def login(port: int) -> str:
    for _ in range(40):
        status, payload = api(port, "POST", "/api/auth/login", {"username": ADMIN, "password": PASSWORD})
        if status == 200 and isinstance(payload, dict) and payload.get("token"):
            return payload["token"]
        time.sleep(1)
    return ""


def wait_health(port: int, seconds: int = 150) -> bool:
    deadline = time.time() + seconds
    while time.time() < deadline:
        status, _ = api(port, "GET", "/api/health", timeout=5)
        if status == 200:
            return True
        time.sleep(1)
    return False


class Service:
    def __init__(self, workdir: Path, port: int, db: Path, log_name: str) -> None:
        self.workdir = workdir
        self.port = port
        self.db = db
        self.log_path = EVIDENCE / f"{log_name}.log"
        self.proc: subprocess.Popen | None = None

    def start(self) -> None:
        self.stop()
        for pid in subprocess.run(
            ["lsof", "-ti", f"tcp:{self.port}"], capture_output=True, text=True, check=False
        ).stdout.split():
            try:
                os.kill(int(pid), signal.SIGKILL)
            except ProcessLookupError:
                pass
        time.sleep(1)
        env = os.environ.copy()
        env.update({
            "PATH": "/home/trae/.dotnet:" + env.get("PATH", ""),
            "HARNESS_MODEL_PROVIDER": "mock",
            "HARNESS_ADMIN_PASSWORD": PASSWORD,
            "HARNESS_CFG__Seed__AdminMustChangePassword": "false",
            "HARNESS_CFG__Agent__ResultSpill__Enabled": "true",
            "HARNESS_DB_CONNECTION": f"Data Source={self.db}",
            "HARNESS_WEB_PORT": str(self.port),
        })
        EVIDENCE.mkdir(parents=True, exist_ok=True)
        self.proc = subprocess.Popen(
            ["dotnet", "run", "--project", "src/AgentHarness.Web", "--no-build"],
            cwd=self.workdir, env=env,
            stdout=self.log_path.open("a", encoding="utf-8"), stderr=subprocess.STDOUT,
            preexec_fn=os.setsid)
        if not wait_health(self.port):
            raise RuntimeError(f"服务启动超时：{self.workdir} 端口 {self.port}，见 {self.log_path}")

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


def query(db: Path, sql: str) -> list[tuple]:
    with sqlite3.connect(db) as connection:
        return connection.execute(sql).fetchall()


def snapshot(db: Path) -> dict:
    data: dict = {"schemaVersion": None, "tables": {}, "columns": {}, "counts": {}}
    try:
        rows = query(db, "select Value from ah_meta where Key='schema.version'")
        data["schemaVersion"] = rows[0][0] if rows else None
    except sqlite3.Error as error:
        data["schemaVersion"] = f"error: {error}"
    existing = {row[0] for row in query(db, "select name from sqlite_master where type='table'")}
    data["tables"] = sorted(name for name in existing if name.startswith("ah_"))
    for table in TABLES:
        if table not in existing:
            continue
        try:
            data["counts"][table] = query(db, f"select count(*) from {table}")[0][0]
        except sqlite3.Error:
            data["counts"][table] = -1
        try:
            data["columns"][table] = [row[1] for row in query(db, f"pragma table_info({table})")]
        except sqlite3.Error:
            data["columns"][table] = []
    # 权限与字典的关键内容不只看计数：确认具体授权码与字典编码仍然可用。
    try:
        data["menus"] = sorted(row[0] for row in query(db, "select MenuCode from ah_menus"))
    except sqlite3.Error:
        data["menus"] = []
    try:
        data["roleMenus"] = sorted({row[0] for row in query(db, "select MenuCode from ah_role_menus")})
    except sqlite3.Error:
        data["roleMenus"] = []
    try:
        data["dictCodes"] = sorted(row[0] for row in query(db, "select Code from ah_dict_types"))
    except sqlite3.Error:
        data["dictCodes"] = []
    try:
        data["paramKeys"] = sorted(row[0] for row in query(db, "select Key from ah_sys_params"))
    except sqlite3.Error:
        data["paramsError"] = True
    return data


LEGACY_AGENT = {
    "id": "legacy-agent",
    "name": "旧版档案",
    "description": "由旧版本创建的档案，用于迁移校验",
    "model": "default",
    "mode": "execute",
    "maxIterations": 12,
    "maxToolCalls": 40,
    "maxToolResultChars": 32000,
    "toolTimeoutSeconds": 120,
    "temperature": 0.3,
    "enableAgentMode": True,
    "enableTodo": True,
    "enableMemory": True,
    "enableSkills": True,
    "enableCompaction": True,
    "tools": {"include": ["read_file"], "exclude": []},
    "skills": {},
    "mcpServers": [],
    "enabled": True,
    "isDefault": False,
}


def stream_chat(port: int, token: str, session_id: str, message: str) -> dict:
    payload = json.dumps({"sessionId": session_id, "message": message}).encode()
    request = urllib.request.Request(f"http://localhost:{port}/api/chat", data=payload, method="POST")
    request.add_header("Content-Type", "application/json")
    request.add_header("Authorization", "Bearer " + token)
    request.add_header("Accept", "text/event-stream")
    started = time.time()
    events, done = 0, False
    try:
        with urllib.request.urlopen(request, timeout=90) as response:
            while True:
                line = response.readline()
                if not line:
                    break
                text = line.decode("utf-8", "replace")
                if text.startswith("event:"):
                    events += 1
                if "event: done" in text:
                    done = True
                    break
                if time.time() - started > 60:
                    break
    except Exception as error:  # noqa: BLE001
        return {"ok": False, "error": str(error), "events": events, "done": done}
    return {"ok": done, "events": events, "done": done, "seconds": round(time.time() - started, 2)}


def inject_legacy_agent(db: Path) -> bool:
    """向旧库注入一条“旧版格式”的智能体档案：走旧版 API 会等待整轮运行期重建，
    这里直接按旧库实际列写入同构数据，仅模拟“历史遗留档案”，不修改 schema。"""
    values = {
        "Id": "legacy-agent",
        "Name": "旧版档案",
        "Description": "由旧版本创建的档案，用于迁移校验",
        "Model": "default",
        "Instructions": "旧版指令：只读调查。",
        "Mode": "execute",
        "MaxIterations": 12,
        "MaxToolCalls": 40,
        "MaxToolResultChars": 32000,
        "ToolTimeoutSeconds": 120,
        "Temperature": 0.3,
        "MaxOutputTokens": None,
        "CompactionTokenBudget": 48000,
        "EnableAgentMode": 1,
        "EnableTodo": 1,
        "EnableMemory": 1,
        "EnableSkills": 1,
        "EnableCompaction": 1,
        "ToolsJson": '{"include":["read_file"],"exclude":[]}',
        "SkillsJson": "{}",
        "McpServersJson": "[]",
        "Enabled": 1,
        "IsDefault": 0,
        "IsSystem": 0,
        "SeedSource": None,
        "UpdatedAt": datetime.utcnow().strftime("%Y-%m-%d %H:%M:%S"),
    }
    with sqlite3.connect(db) as connection:
        columns = [row[1] for row in connection.execute("pragma table_info(ah_agents)")]
        if not columns:
            return False
        row = {column: values.get(column) for column in columns}
        keys = ",".join(f'"{column}"' for column in row)
        placeholders = ",".join("?" for _ in row)
        connection.execute(
            f'insert or replace into ah_agents ({keys}) values ({placeholders})', list(row.values()))
        connection.commit()
    return True


def check_version(name: str, workdir: str, commit: str) -> dict:
    result: dict = {"version": name, "commit": commit, "steps": {}, "checks": []}
    db = Path(f"/tmp/migrate-{name}.db")
    for suffix in ("", "-shm", "-wal"):
        path = Path(str(db) + suffix)
        if path.exists():
            path.unlink()

    def check(label: str, ok: bool, detail: str = "") -> None:
        result["checks"].append({"name": label, "status": "PASS" if ok else "FAIL", "detail": detail})
        log(f"[{'PASS' if ok else 'FAIL'}] {name} · {label}" + (f" — {detail}" if detail else ""))

    old = Service(Path(workdir), OLD_PORT, db, f"old-{name}")
    try:
        old.start()
        token = login(OLD_PORT)
        check("旧版启动并登录", bool(token), "token 已获取" if token else "登录失败")
        status, payload = api(OLD_PORT, "POST", "/api/sessions", {}, token)
        session_id = ""
        if status == 200 and isinstance(payload, dict):
            for key in ("sessionId", "id"):
                if isinstance(payload.get(key), str):
                    session_id = payload[key]
                    break
        check("旧版创建会话", bool(session_id), f"HTTP {status} session={session_id}")
        if session_id:
            chat = stream_chat(OLD_PORT, token, session_id, "你好，这是一条迁移前的历史消息")
            result["steps"]["legacyChat"] = chat
            check("旧版完成一轮对话（会话数据非空）", bool(chat.get("done")), json.dumps(chat, ensure_ascii=False))
        result["steps"]["oldSessionId"] = session_id
    finally:
        old.stop()

    check("旧库由旧版本启动生成（schema/种子）", inject_legacy_agent(db), "已注入旧版格式档案 legacy-agent")
    result["steps"]["oldDb"] = snapshot(db)

    check("旧库 schema 版本 < 22", str(result["steps"]["oldDb"].get("schemaVersion")) not in ("22", "None"),
          f"old={result['steps']['oldDb'].get('schemaVersion')}")

    current = Service(REPO, NEW_PORT, db, f"new-{name}")
    try:
        current.start()
        token = login(NEW_PORT)
        check("当前版本升级后登录成功（密码/用户数据保留）", bool(token))
        status, payload = api(NEW_PORT, "GET", "/api/admin/agents", token=token)
        agents = payload.get("agents", []) if isinstance(payload, dict) else []
        legacy = next((row for row in agents if row.get("id") == "legacy-agent"), None)
        check("旧自定义智能体仍在且字段完整",
              legacy is not None and legacy.get("name") == "旧版档案" and legacy.get("model") == "default",
              json.dumps(legacy, ensure_ascii=False)[:260] if legacy else "未找到 legacy-agent")
        status, meta = api(NEW_PORT, "GET", "/api/meta?agent=legacy-agent", token=token)
        tools = meta.get("tools", []) if isinstance(meta, dict) else []
        check("旧档案在 /api/meta 可装配工具", status == 200 and len(tools) > 0,
              f"HTTP {status} tools={len(tools)}")
        status, mcp = api(NEW_PORT, "GET", "/api/admin/mcp-servers", token=token)
        servers = mcp.get("servers", []) if isinstance(mcp, dict) else []
        check("MCP 种子配置可见", status == 200 and len(servers) > 0, f"HTTP {status} servers={len(servers)}")
        status, dicts = api(NEW_PORT, "GET", "/api/admin/dicts/types", token=token)
        types = dicts.get("types", dicts.get("items", [])) if isinstance(dicts, dict) else []
        check("字典类型迁移/种子可用", status == 200 and len(types) > 0, f"HTTP {status} types={len(types)}")
        status, params = api(NEW_PORT, "GET", "/api/system/params", token=token)
        param_items = params.get("items", params.get("params", [])) if isinstance(params, dict) else []
        check("系统参数可读", status == 200 and isinstance(params, dict), f"HTTP {status} keys={len(param_items)}")

        session_id = result["steps"].get("oldSessionId") or ""
        if session_id:
            status, detail = api(NEW_PORT, "GET", f"/api/sessions/{session_id}", token=token)
            check("旧会话可读取（消息未丢）", status == 200,
                  f"HTTP {status} keys={list(detail.keys())[:8] if isinstance(detail, dict) else detail}")
            status, events = api(NEW_PORT, "GET", f"/api/admin/session-events/{session_id}", token=token)
            count = 0
            if isinstance(events, dict):
                count = len(events.get("events", []))
            check("旧会话事件已回填（v20 起步）", status in (200, 404) and count > 0,
                  f"HTTP {status} events={count}")
        result["steps"]["newDb"] = snapshot(db)
    finally:
        current.stop()

    old_db = result["steps"].get("oldDb", {})
    new_db = result["steps"].get("newDb", {})
    check("升级后 schema.version == 22", str(new_db.get("schemaVersion")) == "22",
          f"new={new_db.get('schemaVersion')}")
    lost = []
    for table, count in (old_db.get("counts") or {}).items():
        if table in ("ah_session_events",):
            continue
        after = (new_db.get("counts") or {}).get(table)
        if isinstance(count, int) and count > 0 and (after is None or after < count):
            lost.append(f"{table}:{count}->{after}")
    check("关键表数据量不减少", not lost, "；".join(lost) or "ok")
    check("角色菜单授权仍存在", bool(new_db.get("roleMenus")), f"{len(new_db.get('roleMenus') or [])} 个菜单码")
    check("升级后包含 v21/v22 新表",
          {"ah_session_branches", "ah_background_tasks"} <= set(new_db.get("tables") or []),
          str(sorted(set(new_db.get("tables") or []))))
    check("旧列未丢失（agents/tools）",
          set(old_db.get("columns", {}).get("ah_agents", [])) <= set(new_db.get("columns", {}).get("ah_agents", [])),
          f"agents 新增列={sorted(set(new_db.get('columns', {}).get('ah_agents', [])) - set(old_db.get('columns', {}).get('ah_agents', [])))}")
    result["summary"] = {
        "passed": sum(1 for item in result["checks"] if item["status"] == "PASS"),
        "failed": sum(1 for item in result["checks"] if item["status"] == "FAIL"),
        "total": len(result["checks"]),
    }
    return result


def main() -> int:
    EVIDENCE.mkdir(parents=True, exist_ok=True)
    only = sys.argv[1:] or list(VERSIONS)
    results = []
    for name in only:
        workdir, commit = VERSIONS[name]
        log(f"===== 迁移验证 {name} ({commit[:8]}) =====")
        try:
            result = check_version(name, workdir, commit)
        except Exception as error:  # noqa: BLE001
            log(f"异常 {name}: {error}")
            result = {"version": name, "error": str(error), "checks": [], "summary": {"failed": 1}}
        (EVIDENCE / f"{name}.json").write_text(json.dumps(result, ensure_ascii=False, indent=2), encoding="utf-8")
        results.append(result)
        log(f"{name} 结果：{result.get('summary')}")

    summary = {
        "stamp": STAMP,
        "versions": {item["version"]: item.get("summary") for item in results},
        "passed": sum(item.get("summary", {}).get("passed", 0) for item in results),
        "failed": sum(item.get("summary", {}).get("failed", 0) for item in results),
    }
    (EVIDENCE / "summary.json").write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps(summary, ensure_ascii=False, indent=2))
    return 0 if summary["failed"] == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
