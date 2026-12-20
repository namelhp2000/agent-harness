#!/usr/bin/env python3
"""AgentHarness 核心缺口修复五轮验证（S01-S07）。

真实两实例进程 + 真实 HTTP + SQLite 共享库；R5 使用 Playwright 真实浏览器。
用法：python3 scripts/core_gap_rounds.py [--skip-r5]
证据：evidence/core-gap-five-rounds-<stamp>/
"""

from __future__ import annotations

import concurrent.futures as futures
import json
import os
import shutil
import signal
import sqlite3
import subprocess
import sys
import threading
import time
from datetime import datetime, timedelta, timezone
from pathlib import Path

import multi_instance_rounds as mi

ROOT = mi.ROOT
STAMP = datetime.now().strftime("%Y%m%d-%H%M%S")
DB = ROOT / ".harness" / "core-gap-rounds.db"
EVIDENCE = ROOT / "evidence" / f"core-gap-five-rounds-{STAMP}"
LOGS = EVIDENCE / "logs"
SHOTS = EVIDENCE / "screenshots"
REPORT = EVIDENCE / "rounds.json"

# 复用旧脚本的真实进程/HTTP/DB/浏览器辅助，但把路径与标记切到本轮。
mi.DB = DB
mi.EVIDENCE = EVIDENCE
mi.LOGS = LOGS
mi.SHOTS = SHOTS
mi.REPORT = REPORT
mi.STAMP = STAMP
mi.PROCS.clear()
mi.TOKENS.clear()

RESULTS: dict = {}
TOKEN = {"a": "", "b": ""}
ADMIN_INITIAL = mi.ADMIN_INITIAL
ADMIN_PASSWORD = mi.ADMIN_PASSWORD
PORTS = mi.PORTS


def log(message: str) -> None:
    print(f"[{datetime.now().strftime('%H:%M:%S')}] {message}", flush=True)


def ensure_dirs() -> None:
    for path in (EVIDENCE, LOGS, SHOTS):
        path.mkdir(parents=True, exist_ok=True)


def query(sql: str, parameters: tuple = ()) -> list[tuple]:
    return mi.db_query(sql, parameters)


def execute(sql: str, parameters: tuple = ()) -> None:
    with sqlite3.connect(DB, timeout=60) as conn:
        conn.execute("PRAGMA busy_timeout=60000")
        conn.execute(sql, parameters)
        conn.commit()


def api(side: str, method: str, path: str, body: object | None = None, timeout: float = 60, headers: dict | None = None) -> dict:
    return mi.http(PORTS[side], method, path, body, token=TOKEN.get(side) or None, timeout=timeout, headers=headers)


def wait_until(predicate, timeout: float, interval: float = 0.5, label: str = "") -> bool:
    deadline = time.time() + timeout
    while time.time() < deadline:
        try:
            if predicate():
                return True
        except Exception:  # noqa: BLE001 - 轮询期间允许瞬态错误
            pass
        time.sleep(interval)
    log(f"等待超时：{label}")
    return False


def spawn_instance(side: str) -> subprocess.Popen:
    env = os.environ.copy()
    env.update(
        {
            "PATH": str(Path(mi.DOTNET).parent) + os.pathsep + env.get("PATH", ""),
            "HARNESS_MODEL_PROVIDER": "mock",
            "HARNESS_ADMIN_PASSWORD": ADMIN_INITIAL,
            "HARNESS_WEB_PORT": str(PORTS[side]),
            "HARNESS_INSTANCE_ID": f"cg-{side}-{STAMP}",
            "HARNESS_DB_CONNECTION": f"Data Source={DB}",
            "HARNESS_SESSIONS_DIR": str(ROOT / ".harness" / f"cg-sessions-{side}"),
            "HARNESS_MEMORY_DIR": str(ROOT / ".harness" / f"cg-memory-{side}"),
            "HARNESS_JOURNAL_PATH": str(ROOT / ".harness" / f"cg-journal-{side}.jsonl"),
            "HARNESS_LOG_LEVEL": "info",
        }
    )
    log_file = open(LOGS / f"instance-{side}.log", "ab", buffering=0)
    log_file.write(f"\n===== start {datetime.now().isoformat()} =====\n".encode())
    process = subprocess.Popen(
        [mi.DOTNET, "run", "--project", "src/AgentHarness.Web", "-c", "Debug", "--no-build"],
        cwd=ROOT,
        env=env,
        stdout=log_file,
        stderr=subprocess.STDOUT,
        start_new_session=True,
    )
    mi.PROCS[side] = process
    log(f"实例 {side} 已发起启动 pid={process.pid} port={PORTS[side]}")
    return process


def start_both_concurrently() -> None:
    a = spawn_instance("a")
    b = spawn_instance("b")
    for side, process in (("a", a), ("b", b)):
        if not mi.wait_health(PORTS[side], timeout=120):
            raise RuntimeError(f"实例 {side} 未就绪，见 {LOGS / f'instance-{side}.log'}")
        TOKEN[side] = mi.login(side)
        TOKEN[side] = TOKEN[side] if isinstance(TOKEN[side], str) else mi.TOKENS[side]
    mi.TOKENS.update(TOKEN)
    log("两个实例均健康且已登录")


def start_single(side: str) -> None:
    spawn_instance(side)
    if not mi.wait_health(PORTS[side], timeout=120):
        raise RuntimeError(f"实例 {side} 未就绪")
    TOKEN[side] = mi.login(side)
    mi.TOKENS[side] = TOKEN[side]


def latest_session_id(contains: str = "") -> str | None:
    rows = query("SELECT SessionId FROM ah_sessions ORDER BY CreatedAt DESC LIMIT 5")
    for (session_id,) in rows:
        payload = query("SELECT PayloadJson FROM ah_sessions WHERE SessionId=?", (session_id,))
        if not contains or (payload and contains in payload[0][0]):
            return session_id
    return None


def start_paused_run(side: str, message: str = "写文件") -> dict:
    """用需要审批的 write_file 让会话保持运行：返回 callId / sessionId，不等待 SSE 结束。"""
    state: dict = {}
    thread = threading.Thread(target=lambda: state.update(
        {"result": mi.chat_task(side, None, message)()}), daemon=True)
    thread.start()
    deadline = time.time() + 20
    while time.time() < deadline:
        approvals = api(side, "GET", "/api/approvals")["body"]
        if isinstance(approvals, list) and approvals:
            pending = approvals[0]
            return {"callId": pending["callId"], "sessionId": pending.get("sessionId"), "thread": thread}
        time.sleep(0.5)
    raise RuntimeError("等待审批暂停超时")


def record(round_name: str, checks: list[dict]) -> None:
    passed = sum(1 for item in checks if item.get("pass"))
    RESULTS.setdefault(round_name, {"checks": checks})
    RESULTS[round_name]["passed"] = passed
    RESULTS[round_name]["total"] = len(checks)
    failed = [item for item in checks if not item.get("pass")]
    log(f"{round_name}: {passed}/{len(checks)} 通过")
    if failed:
        raise AssertionError(json.dumps(failed, ensure_ascii=False, indent=2))


def check(name: str, condition: bool, detail: object = None) -> dict:
    return {"name": name, "pass": bool(condition), "detail": detail}


# ---------------------------------------------------------------- R1
def round1() -> None:
    log("R1 台账复核与修复项功能闭环")
    checks: list[dict] = []

    health = api("a", "GET", "/api/health")
    checks.append(check("health", health["status"] == 200 and health["body"].get("status") == "ok",
                        health["body"].get("instance")))

    schema = query("SELECT Value FROM ah_meta WHERE Key='schema.version'")[0][0]
    tables = query("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name LIKE 'ah_%'")[0][0]
    checks.append(check("schema v24", schema == "24" and tables == 35, {"schema": schema, "tables": tables}))

    seed = api("a", "GET", "/api/admin/seed")["body"]
    checks.append(check("seed report", seed.get("lastRun", {}).get("executed") is True,
                        seed.get("lastRun", {}).get("mode")))

    storage = api("a", "GET", "/api/admin/multi-instance")["body"].get("storage")
    checks.append(check("storage self-check", bool(storage and storage.get("ok") and len(storage.get("checks", [])) == 3),
                        storage))
    probe_files = sorted(path.name for path in (ROOT / ".harness" / "storage-probe").glob("*.json"))
    checks.append(check("storage probes", len(probe_files) >= 2, probe_files))

    pending = api("a", "GET", "/api/admin/config/pending")["body"]
    checks.append(check("pending endpoint", pending.get("pending") is False, pending))

    # S03：显式重试终态任务；重复点击 409。
    retry_id = f"bg-r1-retry-{STAMP}"
    execute(
        "INSERT INTO ah_background_tasks (Id,Title,Prompt,AgentId,Status,Depth,CreatedAt,Attempt,UpdatedAt) "
        "VALUES (?,?,?,?, 'interrupted',0,datetime('now'),1,datetime('now'))",
        (retry_id, "R1 重试验证", "用一句话说明", "default"),
    )
    first = api("a", "POST", f"/api/background-tasks/{retry_id}/retry")
    second = api("a", "POST", f"/api/background-tasks/{retry_id}/retry")
    completed = wait_until(
        lambda: query("SELECT Status FROM ah_background_tasks WHERE Id=?", (retry_id,))[0][0] == "completed",
        40, 0.5, "后台任务重试完成")
    row = query("SELECT Status, Attempt FROM ah_background_tasks WHERE Id=?", (retry_id,))[0]
    checks.append(check("background retry", first["status"] == 200 and completed and row[1] == 2,
                        {"first": first["status"], "row": row}))
    checks.append(check("background retry idempotent", second["status"] == 409, second["status"]))

    # S07：自己的审批规则可列出/撤销（通过 API 创建，确保进入运行期规则集）。
    rule_scope = "session-r1-" + STAMP
    created = api("a", "POST", "/api/approval-rules", {
        "tool": "read_file",
        "decision": "allow",
        "scope": "session",
        "scopeId": rule_scope,
    })
    rule_id = created.get("body", {}).get("id", 0)
    mine = api("a", "GET", "/api/approval-rules/mine")["body"]
    revoked = api("a", "DELETE", f"/api/approval-rules/mine/{rule_id}")
    checks.append(check("approval self list", created["status"] == 200 and
                        any(item["id"] == rule_id for item in mine.get("rules", [])),
                        len(mine.get("rules", []))))
    checks.append(check("approval self revoke", revoked["status"] == 200 and
                        query("SELECT COUNT(*) FROM ah_approval_rules WHERE Id=?", (rule_id,))[0][0] == 0,
                        revoked["status"]))

    # S06：静态 DDL 快照覆盖当前实体（35 表）。
    schema_text = (ROOT / "docs" / "sqlserver-schema.sql").read_text(encoding="utf-8")
    checks.append(check("sqlserver schema doc", schema_text.count("CREATE TABLE") == 35,
                        schema_text.count("CREATE TABLE")))

    # S12：主题三态源码存在（浏览器行为在 R5 验证）。
    theme = (ROOT / "frontend" / "src" / "theme.ts").read_text(encoding="utf-8")
    checks.append(check("theme 3-state", all(token in theme for token in ("light", "dark", "system")), None))

    RESULTS["R1"] = {"checks": checks}
    record("R1", checks)


# ---------------------------------------------------------------- R2
def round2() -> None:
    log("R2 并发启动/种子锁 + 运行中配置热重载排队")
    checks: list[dict] = []

    # 冷启动并发：先停掉两个实例并使用全新库。
    mi.stop_all()
    for suffix in ("", "-wal", "-shm"):
        path = Path(str(DB) + suffix)
        if path.exists():
            path.unlink()
    for side in ("a", "b"):
        TOKEN[side] = ""
    start_both_concurrently()

    admin_rows = query("SELECT COUNT(*) FROM ah_users WHERE UserName='admin'")[0][0]
    menus = query("SELECT COUNT(*) FROM ah_menus")[0][0]
    lock_rows = query("SELECT Key, ExpiresAt FROM ah_startup_locks WHERE Key='seed.startup'")
    checks.append(check("concurrent seed no duplicates", admin_rows == 1 and menus > 0,
                        {"admin": admin_rows, "menus": menus}))
    checks.append(check("seed lock released", bool(lock_rows), lock_rows))

    # 确定性竞争：人为持锁 6s，再同时启动两个实例，两个都必须等待而不是并发执行种子。
    mi.stop_all()
    execute(
        "INSERT OR REPLACE INTO ah_startup_locks (Key,Owner,ExpiresAt,UpdatedAt) "
        "VALUES ('seed.startup','r2-holder',(strftime('%s','now')+40)*1000,strftime('%s','now')*1000)")
    for side in ("a", "b"):
        TOKEN[side] = ""
    start_both_concurrently()
    logs = "\n".join((LOGS / f"instance-{side}.log").read_text(encoding="utf-8", errors="replace")
                     for side in ("a", "b"))
    counters: dict = {}
    for side in ("a", "b"):
        body = api(side, "GET", "/api/admin/multi-instance")["body"]
        counters.update(body.get("counters", {}))
    waited = counters.get("seed.lock.wait", 0) or counters.get("seed.lock.acquired.afterWait", 0)
    checks.append(check("seed lock contention waits", waited > 0 or "另一实例正在执行启动种子" in logs,
                        {"wait": waited, "counters": {k: v for k, v in counters.items() if "seed" in k}}))
    checks.append(check("seed lock contention no duplicates",
                        query("SELECT COUNT(*) FROM ah_users WHERE UserName='admin'")[0][0] == 1,
                        query("SELECT COUNT(*) FROM ah_users WHERE UserName='admin'")[0][0]))

    # 运行中保存配置：应 200 + queued=true，空闲后自动应用。
    agents = api("a", "GET", "/api/admin/agents")["body"]["agents"]
    coder = next(item for item in agents if item["id"] == "coder")
    version = coder.get("version", 0)

    def saving_while_running(first_desc: str, second_desc: str) -> dict:
        paused = start_paused_run("a")
        time.sleep(0.5)
        first = api("a", "PUT", "/api/admin/agents/coder",
                    {"version": version, "description": first_desc})
        second = api("a", "PUT", "/api/admin/agents/coder",
                     {"version": version + 1, "description": second_desc})
        pending_now = api("a", "GET", "/api/admin/config/pending")["body"]
        api("a", "POST", f"/api/approvals/{paused['callId']}", {"approved": False})
        paused["thread"].join(timeout=15)
        return {"first": first, "second": second, "pending": pending_now, "paused": paused}

    saved = saving_while_running("R2 待应用-1", "R2 待应用-final")
    checks.append(check("save while running queued",
                        saved["first"]["status"] == 200 and saved["first"]["body"].get("queued") is True,
                        {"status": saved["first"]["status"], "queued": saved["first"]["body"].get("queued")}))
    checks.append(check("pending visible", saved["pending"].get("pending") is True,
                        saved["pending"]))
    applied = wait_until(lambda: api("a", "GET", "/api/admin/config/pending")["body"].get("pending") is False,
                         30, 1.0, "挂起配置自动应用")
    latest = api("a", "GET", "/api/admin/agents")["body"]["agents"]
    final_desc = next(item for item in latest if item["id"] == "coder").get("description")
    checks.append(check("pending auto applied", applied and final_desc == "R2 待应用-final",
                        {"applied": applied, "description": final_desc}))

    # 取消运行后也应自动应用。
    paused = start_paused_run("a")
    time.sleep(0.5)
    queued = api("a", "PUT", "/api/admin/agents/coder",
                 {"version": version + 2, "description": "R2 取消后应用"})
    if paused.get("sessionId"):
        api("a", "POST", f"/api/sessions/{paused['sessionId']}/cancel")
    paused["thread"].join(timeout=15)
    cancelled_applied = wait_until(
        lambda: api("a", "GET", "/api/admin/config/pending")["body"].get("pending") is False,
        30, 1.0, "取消后应用")
    desc = next(item for item in api("a", "GET", "/api/admin/agents")["body"]["agents"]
                if item["id"] == "coder").get("description")
    checks.append(check("cancel then auto apply",
                        queued["status"] == 200 and queued["body"].get("queued") is True and
                        cancelled_applied and desc == "R2 取消后应用",
                        {"queued": queued["status"], "description": desc}))

    RESULTS["R2"] = {"checks": checks}
    record("R2", checks)


# ---------------------------------------------------------------- R3
def round3() -> None:
    log("R3 后台重试 + 跨实例检查点 + 共享目录 + 保留清理")
    checks: list[dict] = []

    # 3.1 跨实例重试：B 触发，任一实例执行且只执行一次。
    retry_id = f"bg-r3-retry-{STAMP}"
    execute(
        "INSERT INTO ah_background_tasks (Id,Title,Prompt,AgentId,Status,Depth,CreatedAt,Attempt,UpdatedAt) "
        "VALUES (?,?,?,?, 'failed',0,datetime('now'),1,datetime('now'))",
        (retry_id, "R3 跨实例重试", "用一句话说明", "default"),
    )
    first = api("b", "POST", f"/api/background-tasks/{retry_id}/retry")
    duplicate = api("b", "POST", f"/api/background-tasks/{retry_id}/retry")
    done = wait_until(
        lambda: query("SELECT Status FROM ah_background_tasks WHERE Id=?", (retry_id,))[0][0] == "completed",
        40, 0.5, "跨实例重试完成")
    row = query("SELECT Status, Attempt, ChildSessionId, LeaseOwner FROM ah_background_tasks WHERE Id=?",
                (retry_id,))[0]
    checks.append(check("cross-instance retry", first["status"] == 200 and done and row[1] == 2, row))
    checks.append(check("retry duplicate 409", duplicate["status"] == 409, duplicate["status"]))

    # 3.2 租约冲突：未过期 running 不可重试；过期回收后可以。
    lease_id = f"bg-r3-lease-{STAMP}"
    execute(
        "INSERT INTO ah_background_tasks (Id,Title,Prompt,AgentId,Status,Depth,CreatedAt,Attempt,"
        "LeaseOwner,LeaseUntil,UpdatedAt) VALUES (?,?,?,?, 'running',0,datetime('now'),1,"
        "'ghost',datetime('now','+5 minutes'),datetime('now'))",
        (lease_id, "R3 租约冲突", "测试", "default"),
    )
    conflict = api("a", "POST", f"/api/background-tasks/{lease_id}/retry")
    execute("UPDATE ah_background_tasks SET LeaseUntil=datetime('now','-60 seconds') WHERE Id=?", (lease_id,))
    reclaimed = wait_until(
        lambda: query("SELECT Status FROM ah_background_tasks WHERE Id=?", (lease_id,))[0][0] == "interrupted",
        20, 0.5, "租约回收")
    after = api("a", "POST", f"/api/background-tasks/{lease_id}/retry")
    checks.append(check("retry lease conflict", conflict["status"] == 409 and reclaimed and after["status"] == 200,
                        {"conflict": conflict["status"], "after": after["status"]}))

    # 3.3 跨实例检查点可见：A 对话产生检查点，B 能列出且文件存在。
    chat = mi.chat_task("a", None, "R3 检查点跨实例")()
    rows = query("SELECT SessionId FROM ah_sessions ORDER BY CreatedAt DESC LIMIT 1")
    session_id = rows[0][0] if rows else None
    listed = api("b", "GET", f"/api/sessions/{session_id}/checkpoints") if session_id else {"status": -1, "body": {}}
    checkpoint_dir = ROOT / ".harness" / "checkpoints" / (session_id or "missing")
    checks.append(check("checkpoint visible from B",
                        chat["status"] == 200 and listed["status"] == 200 and
                        len(listed["body"].get("checkpoints", [])) >= 1 and checkpoint_dir.exists(),
                        {"session": session_id, "checkpoints": len(listed["body"].get("checkpoints", [])),
                         "dir": checkpoint_dir.exists()}))

    storage_b = api("b", "GET", "/api/admin/multi-instance")["body"].get("storage")
    probes = sorted(path.stem for path in (ROOT / ".harness" / "storage-probe").glob("*.json"))
    checks.append(check("cross-instance storage visible",
                        bool(storage_b and storage_b.get("ok")) and any("cg-a-" in item for item in probes)
                        and any("cg-b-" in item for item in probes), probes))

    # 3.4 保留清理：旧会话事件删除、近期会话保留、分支按上限裁剪。
    old_session = f"sess-old-{STAMP}"
    recent_session = session_id or f"sess-recent-{STAMP}"
    if not session_id:
        execute(
            "INSERT INTO ah_sessions (SessionId,Title,MessageCount,TokenEstimate,CreatedAt,UpdatedAt,PayloadJson) "
            "VALUES (?,?,0,0,datetime('now'),datetime('now'),'{}')",
            (recent_session, "R3 近期会话"),
        )
    execute(
        "INSERT INTO ah_sessions (SessionId,Title,MessageCount,TokenEstimate,CreatedAt,UpdatedAt,PayloadJson) "
        "VALUES (?,?,0,0,datetime('now','-400 days'),datetime('now','-400 days'),'{}')",
        (old_session, "R3 旧会话"),
    )
    for index in range(5):
        execute(
            "INSERT INTO ah_session_events (SessionId,Seq,Type,PayloadJson,CreatedAt) "
            "VALUES (?,?, 'message', '{}', datetime('now','-400 days'))",
            (old_session, index + 1),
        )
    recent_before = query("SELECT COUNT(*) FROM ah_session_events WHERE SessionId=?", (recent_session,))[0][0]
    for index in range(55):
        execute(
            "INSERT INTO ah_session_branches (Id,SessionId,Label,Anchor,MessageCount,Payload,CreatedAt) "
            "VALUES (?,?,?,0,0,'{}',datetime('now'))",
            (f"br-r3-{STAMP}-{index}", recent_session, f"分支 {index}"),
        )
    run = api("a", "POST", "/api/admin/retention/run")
    old_events = query("SELECT COUNT(*) FROM ah_session_events WHERE SessionId=?", (old_session,))[0][0]
    recent_after = query("SELECT COUNT(*) FROM ah_session_events WHERE SessionId=?", (recent_session,))[0][0]
    branches = query("SELECT COUNT(*) FROM ah_session_branches WHERE SessionId=?", (recent_session,))[0][0]
    checks.append(check("retention events", run["status"] == 200 and old_events == 0,
                        {"old": old_events, "recentBefore": recent_before, "recentAfter": recent_after}))
    checks.append(check("retention keeps recent events", recent_after == recent_before,
                        {"before": recent_before, "after": recent_after}))
    checks.append(check("retention branch cap", branches == 50, branches))
    replay = api("a", "GET", f"/api/sessions/{recent_session}") if recent_session else {"status": -1}
    checks.append(check("recent session replay", replay["status"] == 200, replay["status"]))
    detail = api("a", "GET", "/api/admin/retention")["body"]
    checks.append(check("retention report", detail.get("last", {}).get("skipped") is False, detail.get("last")))

    RESULTS["R3"] = {"checks": checks}
    record("R3", checks)


# ---------------------------------------------------------------- R4
def round4() -> None:
    log("R4 故障注入与数据一致性")
    checks: list[dict] = []

    # 4.1 外部持有 SQLite 写事务 3s。
    holder = sqlite3.connect(DB, timeout=60)
    holder.execute("BEGIN IMMEDIATE")
    holder.execute("UPDATE ah_meta SET Value=Value WHERE Key='schema.version'")
    busy = []
    with futures.ThreadPoolExecutor(max_workers=6) as pool:
        pending = [
            pool.submit(lambda i=i: api("a", "POST", "/api/admin/agents",
                                        {"id": f"cg-busy-{STAMP}-{i}", "name": f"R4 忙写 {i}", "model": "default"}))
            for i in range(6)
        ]
        time.sleep(3)
        holder.commit()
        holder.close()
        busy = [future.result() for future in pending]
    checks.append(check("sqlite busy retry", all(item["status"] == 200 for item in busy),
                        [item["status"] for item in busy]))

    # 4.2 写入中 kill B，重启后健康。
    inflight = [mi.chat_task("b", None, f"R4 断流 {i}") for i in range(16)]
    with futures.ThreadPoolExecutor(max_workers=16) as pool:
        pending = [pool.submit(task) for task in inflight]
        time.sleep(0.5)
        mi.stop_instance("b")
        results = [future.result() for future in pending]
    start_single("b")
    checks.append(check("kill and restart", api("b", "GET", "/api/health")["status"] == 200,
                        {"statuses": mi.status_counts(results)}))

    # 4.3 租约过期回收 + 不重复执行。
    expired_id = f"bg-r4-expired-{STAMP}"
    execute(
        "INSERT INTO ah_background_tasks (Id,Title,Prompt,AgentId,Status,Depth,CreatedAt,Attempt,"
        "LeaseOwner,LeaseUntil,UpdatedAt) VALUES (?,?,?,?, 'running',0,datetime('now','-120 seconds'),"
        "1,'dead',datetime('now','-60 seconds'),datetime('now','-60 seconds'))",
        (expired_id, "R4 过期租约", "测试", "default"),
    )
    reclaimed = wait_until(
        lambda: query("SELECT Status FROM ah_background_tasks WHERE Id=?", (expired_id,))[0][0] == "interrupted",
        15, 0.5, "R4 租约回收")
    expired_row = query("SELECT Status, Attempt, LeaseOwner FROM ah_background_tasks WHERE Id=?", (expired_id,))[0]
    checks.append(check("lease reclaim", reclaimed and expired_row[1] == 1 and expired_row[2] is None,
                        expired_row))

    # 4.4 挂起配置在实例重启后仍能由版本轮询应用。
    version = next(item for item in api("a", "GET", "/api/admin/agents")["body"]["agents"]
                   if item["id"] == "coder").get("version", 0)
    paused = start_paused_run("a")
    time.sleep(0.5)
    queued = api("a", "PUT", "/api/admin/agents/coder",
                 {"version": version, "description": "R4 重启后应用"})
    mi.stop_instance("a", hard=True)
    paused["thread"].join(timeout=10)
    start_single("a")
    applied = wait_until(
        lambda: api("a", "GET", "/api/admin/config/pending")["body"].get("pending") is False and
        next(item for item in api("a", "GET", "/api/admin/agents")["body"]["agents"]
             if item["id"] == "coder").get("description") == "R4 重启后应用",
        45, 1.0, "重启后配置应用")
    checks.append(check("pending survives restart", queued["status"] == 200 and applied,
                        {"queued": queued["status"], "applied": applied}))

    integrity = mi.integrity()
    checks.append(check("data integrity", integrity["duplicateSessionSeq"] == 0 and
                        integrity["duplicateNotificationDedup"] == 0 and
                        integrity["expiredBackgroundLeases"] == 0, integrity))

    RESULTS["R4"] = {"checks": checks, "integrity": integrity}
    record("R4", checks)


# ---------------------------------------------------------------- R5
def round5(skip: bool = False) -> None:
    log("R5 全量回归与浏览器")
    checks: list[dict] = []
    if skip:
        checks.append(check("browser skipped", True, "--skip-r5"))
        RESULTS["R5"] = {"checks": checks}
        record("R5", checks)
        return

    mi.playwright_round5()
    base = mi.RESULTS.get("R5", {})
    checks.append(check("playwright base", bool(base.get("checks")), base.get("checks")))

    from playwright.sync_api import sync_playwright

    with sync_playwright() as playwright:
        browser = playwright.chromium.launch(headless=True, args=["--no-sandbox"])
        context = browser.new_context(viewport={"width": 1440, "height": 900})
        page = context.new_page()
        page.goto(f"http://127.0.0.1:{PORTS['a']}/", wait_until="networkidle")
        if page.locator('input[placeholder="用户名"]').count() > 0:
            page.fill('input[placeholder="用户名"]', "admin")
            page.fill('input[placeholder="密码"]', ADMIN_PASSWORD)
            page.get_by_role("button", name="登录").click()
            page.wait_for_timeout(2000)

        # 主题三态 + 持久化。
        toggle = page.locator('[aria-label*="主题"], .theme-toggle, button:has-text("主题")').first
        toggle.click()
        page.wait_for_timeout(400)
        options = page.locator(".theme-option").all_inner_texts()
        theme_ok = all(any(text in option for option in options) for text in ("亮色", "暗色", "跟随系统"))
        page.locator(".theme-option", has_text="暗色").first.click()
        page.wait_for_timeout(500)
        page.reload(wait_until="networkidle")
        page.wait_for_timeout(800)
        persisted = page.evaluate("document.documentElement.dataset.theme")
        checks.append(check("theme 3-state persisted", theme_ok and persisted == "dark",
                            {"options": options, "persisted": persisted}))
        page.screenshot(path=str(SHOTS / "r5-theme-dark.png"), full_page=True)

        # 四档视口无横向溢出。
        overflow = {}
        for width, height in ((320, 720), (390, 844), (1024, 768), (1440, 900)):
            page.set_viewport_size({"width": width, "height": height})
            page.goto(f"http://127.0.0.1:{PORTS['a']}/#/config/agents", wait_until="networkidle")
            page.wait_for_timeout(1000)
            overflow[str(width)] = page.evaluate(
                "document.documentElement.scrollWidth <= window.innerWidth + 1")
            page.screenshot(path=str(SHOTS / f"r5-config-{width}.png"), full_page=True)
        checks.append(check("responsive no overflow", all(overflow.values()), overflow))
        browser.close()

    RESULTS["R5"] = {"checks": checks, "base": base}
    record("R5", checks)


def main() -> None:
    ensure_dirs()
    log(f"证据目录：{EVIDENCE}")
    mi.stop_all()
    for suffix in ("", "-wal", "-shm"):
        path = Path(str(DB) + suffix)
        if path.exists():
            path.unlink()

    try:
        start_both_concurrently()
        if "--only-r3" in sys.argv:
            round3()
            return
        if "--only-r4" in sys.argv:
            round4()
            return
        if "--only-r5" in sys.argv:
            round5()
            return
        round1()
        round2()
        round3()
        round4()
        round5(skip="--skip-r5" in sys.argv)
    finally:
        RESULTS["meta"] = {
            "stamp": STAMP,
            "db": str(DB),
            "evidence": str(EVIDENCE),
            "finishedAt": datetime.now(timezone.utc).isoformat(),
        }
        REPORT.write_text(json.dumps(RESULTS, ensure_ascii=False, indent=2), encoding="utf-8")
        mi.stop_all()
        log(f"结果写入 {REPORT}")


if __name__ == "__main__":
    main()
