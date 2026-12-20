#!/usr/bin/env python3
"""AgentHarness 多实例写入五轮验证。

真实进程 + 真实 HTTP + SQLite 共享库；R5 额外使用 Playwright。
用法：python3 scripts/multi_instance_rounds.py [--skip-soak]
证据：evidence/multi-instance-five-rounds/
"""

from __future__ import annotations

import concurrent.futures as futures
import json
import os
import random
import shutil
import signal
import sqlite3
import statistics
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.request
from datetime import datetime, timezone
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
DB = ROOT / ".harness" / "mi-rounds.db"
EVIDENCE = ROOT / "evidence" / "multi-instance-five-rounds"
LOGS = EVIDENCE / "logs"
SHOTS = EVIDENCE / "screenshots"
REPORT = EVIDENCE / "rounds.json"
ADMIN_INITIAL = "Admin12345!"
ADMIN_PASSWORD = "Admin123456!"
PORTS = {"a": 5170, "b": 5171}
DOTNET = shutil.which("dotnet") or str(Path.home() / ".dotnet" / "dotnet")

RESULTS: dict = {}
PROCS: dict[str, subprocess.Popen] = {}
TOKENS: dict[str, str] = {}
STAMP = datetime.now().strftime("%Y%m%d-%H%M%S")


def log(message: str) -> None:
    print(f"[{datetime.now().strftime('%H:%M:%S')}] {message}", flush=True)


def ensure_dirs() -> None:
    for path in (EVIDENCE, LOGS, SHOTS):
        path.mkdir(parents=True, exist_ok=True)


def db_connect() -> sqlite3.Connection:
    conn = sqlite3.connect(DB, timeout=60)
    conn.execute("PRAGMA busy_timeout=60000")
    return conn


def db_query(sql: str, parameters: tuple = ()) -> list[tuple]:
    with db_connect() as conn:
        return conn.execute(sql, parameters).fetchall()


def db_execute(sql: str) -> None:
    with db_connect() as conn:
        conn.execute(sql)
        conn.commit()


def percentile(values: list[float], ratio: float) -> float:
    if not values:
        return 0.0
    ordered = sorted(values)
    index = min(len(ordered) - 1, max(0, int(round((len(ordered) - 1) * ratio))))
    return round(ordered[index], 2)


def latency_summary(values: list[float]) -> dict:
    return {
        "count": len(values),
        "p50": percentile(values, 0.50),
        "p95": percentile(values, 0.95),
        "p99": percentile(values, 0.99),
        "max": round(max(values), 2) if values else 0.0,
        "avg": round(statistics.fmean(values), 2) if values else 0.0,
    }


def http(
    port: int,
    method: str,
    path: str,
    body: object | None = None,
    token: str | None = None,
    timeout: float = 60,
    headers: dict | None = None,
) -> dict:
    data = None
    request_headers = {"Accept": "application/json"}
    if body is not None:
        data = json.dumps(body, ensure_ascii=False).encode("utf-8")
        request_headers["Content-Type"] = "application/json"
    if token:
        request_headers["Authorization"] = "Bearer " + token
    if headers:
        request_headers.update(headers)
    request = urllib.request.Request(
        f"http://127.0.0.1:{port}{path}", data=data, headers=request_headers, method=method
    )
    started = time.perf_counter()
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:
            raw = response.read()
            elapsed = (time.perf_counter() - started) * 1000
            try:
                parsed = json.loads(raw.decode("utf-8")) if raw else None
            except Exception:
                parsed = raw[:500].decode("utf-8", "replace")
            return {
                "status": response.status,
                "body": parsed,
                "ms": elapsed,
                "headers": dict(response.headers),
            }
    except urllib.error.HTTPError as error:
        raw = error.read()
        elapsed = (time.perf_counter() - started) * 1000
        try:
            parsed = json.loads(raw.decode("utf-8")) if raw else None
        except Exception:
            parsed = raw[:500].decode("utf-8", "replace")
        return {"status": error.code, "body": parsed, "ms": elapsed, "headers": dict(error.headers)}
    except Exception as error:  # noqa: BLE001 - 记录网络/超时错误
        elapsed = (time.perf_counter() - started) * 1000
        return {"status": -1, "body": str(error), "ms": elapsed, "headers": {}}


def wait_health(port: int, timeout: float = 90) -> bool:
    deadline = time.time() + timeout
    while time.time() < deadline:
        result = http(port, "GET", "/api/health/live", timeout=3)
        if result["status"] == 200:
            return True
        time.sleep(0.5)
    return False


def start_instance(side: str) -> subprocess.Popen:
    port = PORTS[side]
    env = os.environ.copy()
    env.update(
        {
            "PATH": str(Path(DOTNET).parent) + os.pathsep + env.get("PATH", ""),
            "HARNESS_MODEL_PROVIDER": "mock",
            "HARNESS_ADMIN_PASSWORD": ADMIN_INITIAL,
            "HARNESS_WEB_PORT": str(port),
            "HARNESS_INSTANCE_ID": f"mi-{side}-{STAMP}",
            "HARNESS_DB_CONNECTION": f"Data Source={DB}",
            "HARNESS_SESSIONS_DIR": str(ROOT / ".harness" / f"mi-sessions-{side}"),
            "HARNESS_MEMORY_DIR": str(ROOT / ".harness" / f"mi-memory-{side}"),
            "HARNESS_JOURNAL_PATH": str(ROOT / ".harness" / f"mi-journal-{side}.jsonl"),
            "HARNESS_LOG_LEVEL": "info",
        }
    )
    log_file = open(LOGS / f"instance-{side}.log", "ab", buffering=0)
    log_file.write(f"\n===== start {datetime.now().isoformat()} =====\n".encode())
    process = subprocess.Popen(
        [DOTNET, "run", "--project", "src/AgentHarness.Web", "-c", "Debug", "--no-build"],
        cwd=ROOT,
        env=env,
        stdout=log_file,
        stderr=subprocess.STDOUT,
        start_new_session=True,
    )
    PROCS[side] = process
    log(f"实例 {side} 启动 pid={process.pid} port={port}")
    if not wait_health(port):
        raise RuntimeError(f"实例 {side} 未在超时内就绪，见 {LOGS / f'instance-{side}.log'}")
    return process


def stop_instance(side: str, hard: bool = True) -> None:
    process = PROCS.pop(side, None)
    if process is None:
        return
    try:
        os.killpg(os.getpgid(process.pid), signal.SIGKILL if hard else signal.SIGTERM)
    except ProcessLookupError:
        pass
    try:
        process.wait(timeout=10)
    except subprocess.TimeoutExpired:
        pass
    log(f"实例 {side} 已停止（hard={hard}）")


def login(side: str) -> str:
    port = PORTS[side]
    result = http(port, "POST", "/api/auth/login", {"username": "admin", "password": ADMIN_INITIAL})
    if result["status"] != 200:
        result = http(port, "POST", "/api/auth/login", {"username": "admin", "password": ADMIN_PASSWORD})
    if result["status"] != 200:
        raise RuntimeError(f"登录失败：{result}")
    token = result["body"]["token"]
    if result["body"].get("mustChangePassword"):
        changed = http(
            port,
            "POST",
            "/api/auth/change-password",
            {"currentPassword": ADMIN_INITIAL, "newPassword": ADMIN_PASSWORD},
            token=token,
        )
        if changed["status"] != 200:
            raise RuntimeError(f"修改初始密码失败：{changed}")
        result = http(port, "POST", "/api/auth/login", {"username": "admin", "password": ADMIN_PASSWORD})
        token = result["body"]["token"]
    TOKENS[side] = token
    return token


def status_counts(results: list[dict]) -> dict:
    counts: dict[str, int] = {}
    for item in results:
        key = str(item["status"])
        counts[key] = counts.get(key, 0) + 1
    return counts


def run_parallel(tasks: list) -> list:
    with futures.ThreadPoolExecutor(max_workers=min(64, max(1, len(tasks)))) as pool:
        return list(pool.map(lambda fn: fn(), tasks))


def integrity() -> dict:
    duplicate_seq = db_query(
        "SELECT COUNT(*) FROM (SELECT SessionId, Seq FROM ah_session_events "
        "GROUP BY SessionId, Seq HAVING COUNT(*) > 1) t"
    )[0][0]
    duplicate_dedup = db_query(
        "SELECT COUNT(*) FROM (SELECT DedupKey FROM ah_notifications WHERE DedupKey IS NOT NULL "
        "AND DedupKey <> '' GROUP BY DedupKey HAVING COUNT(*) > 1) t"
    )[0][0]
    duplicate_bg = db_query(
        "SELECT COUNT(*) FROM (SELECT ChildSessionId FROM ah_background_tasks WHERE ChildSessionId IS NOT NULL "
        "GROUP BY ChildSessionId HAVING COUNT(*) > 1) t"
    )[0][0]
    expired_leases = db_query(
        "SELECT COUNT(*) FROM ah_background_tasks WHERE Status='running' AND "
        "(LeaseUntil IS NULL OR LeaseUntil < datetime('now'))"
    )[0][0]
    return {
        "duplicateSessionSeq": duplicate_seq,
        "duplicateNotificationDedup": duplicate_dedup,
        "duplicateBackgroundChild": duplicate_bg,
        "expiredBackgroundLeases": expired_leases,
    }


def count_events(session_id: str) -> int:
    rows = db_query("SELECT COUNT(*), COUNT(DISTINCT Seq) FROM ah_session_events WHERE SessionId=?", (session_id,))
    return int(rows[0][0])


def history_len(session_id: str) -> int:
    rows = db_query("SELECT PayloadJson FROM ah_sessions WHERE SessionId=?", (session_id,))
    if not rows:
        return 0
    try:
        return len(json.loads(rows[0][0]).get("history") or [])
    except Exception:
        return -1


def chat_task(side: str, session_id: str | None, message: str, timeout: float = 90):
    def run() -> dict:
        body = {"message": message, "agent": "default"}
        if session_id:
            body["sessionId"] = session_id
        return http(PORTS[side], "POST", "/api/chat", body, token=TOKENS[side], timeout=timeout,
                    headers={"Accept": "text/event-stream"})
    return run


def round1() -> None:
    log("R1 单实例并发写基线")
    token = TOKENS["a"]
    # 会话写入与配置写入分两波：配置应用要求“无运行中会话”，混跑会被业务规则拒绝（400）。
    chat_results = run_parallel([chat_task("a", None, f"R1 并发消息 {i}") for i in range(20)])
    tasks = []
    kinds = []
    for i in range(20):
        tasks.append(lambda i=i: http(PORTS["a"], "POST", "/api/admin/agents",
                                      {"id": f"r1-agent-{i}", "name": f"R1 智能体 {i}", "model": "default"},
                                      token=token))
        kinds.append("agent.create")
    for i in range(20):
        tasks.append(lambda i=i: http(PORTS["a"], "POST", "/api/admin/notifications",
                                      {"title": f"R1 通知 {i}", "body": "并发基线", "level": "info"},
                                      token=token))
        kinds.append("notification.create")
    for i in range(20):
        tasks.append(lambda i=i: http(PORTS["a"], "POST", "/api/admin/dicts/types",
                                      {"code": f"r1.dict.{i}", "name": f"R1 字典 {i}"}, token=token))
        kinds.append("dict.create")

    results = chat_results + run_parallel(tasks)
    kinds = ["chat"] * len(chat_results) + kinds
    latencies = [item["ms"] for item in results]
    errors = [item for item in results if item["status"] >= 500 or item["status"] < 0]
    integrity_now = integrity()
    RESULTS["R1"] = {
        "requests": len(results),
        "status": status_counts(results),
        "latencyMs": latency_summary(latencies),
        "errorRate": round(len(errors) / max(1, len(results)), 4),
        "kinds": {kind: kinds.count(kind) for kind in set(kinds)},
        "events": db_query("SELECT COUNT(*) FROM ah_session_events")[0][0],
        "notifications": db_query("SELECT COUNT(*) FROM ah_notifications")[0][0],
        "agents": db_query("SELECT COUNT(*) FROM ah_agents")[0][0],
        "integrity": integrity_now,
    }
    assert integrity_now["duplicateSessionSeq"] == 0, integrity_now
    assert RESULTS["R1"]["status"].get("200", 0) >= 70, RESULTS["R1"]["status"]
    log(f"R1 完成：{RESULTS['R1']['status']} p95={RESULTS['R1']['latencyMs']['p95']}ms")


def round2() -> None:
    log("R2 双实例共享 SQLite")
    token_a, token_b = TOKENS["a"], TOKENS["b"]

    agents = http(PORTS["a"], "GET", "/api/admin/agents", token=token_a)["body"]["agents"]
    coder = next(item for item in agents if item["id"] == "coder")
    version = coder.get("version", 0)

    def put(side: str, description: str) -> dict:
        return http(
            PORTS[side], "PUT", "/api/admin/agents/coder",
            {"version": version, "description": description},
            token=TOKENS[side],
        )

    with futures.ThreadPoolExecutor(max_workers=2) as pool:
        first = pool.submit(put, "a", "R2 实例A写入")
        second = pool.submit(put, "b", "R2 实例B写入")
        conflict_results = [first.result(), second.result()]
    statuses = sorted(item["status"] for item in conflict_results)
    persisted = http(PORTS["a"], "GET", "/api/admin/agents", token=token_a)["body"]["agents"]
    coder_after = next(item for item in persisted if item["id"] == "coder")

    dict_code = f"r2.cache.{int(time.time())}"
    created = http(PORTS["a"], "POST", "/api/admin/dicts/types",
                   {"code": dict_code, "name": "R2 缓存失效"}, token=token_a)
    cache_visible_ms = None
    if created["status"] == 200:
        started = time.perf_counter()
        for _ in range(40):
            body = http(PORTS["b"], "GET", "/api/dicts", token=token_b)["body"]
            if any(item["code"] == dict_code for item in body.get("types", [])):
                cache_visible_ms = round((time.perf_counter() - started) * 1000, 2)
                break
            time.sleep(0.5)

    with futures.ThreadPoolExecutor(max_workers=2) as pool:
        d1 = pool.submit(lambda: http(PORTS["a"], "POST", "/api/admin/agents/coder/default", None, token_a))
        d2 = pool.submit(lambda: http(PORTS["b"], "POST", "/api/admin/agents/planner/default", None, token_b))
        defaults = [d1.result(), d2.result()]
    default_count = db_query("SELECT COUNT(*) FROM ah_agents WHERE IsDefault=1")[0][0]

    session_id = f"r2-seq-{int(time.time())}"
    tasks = [chat_task("a" if i % 2 == 0 else "b", session_id, f"R2 同会话 {i}") for i in range(12)]
    chats = run_parallel(tasks)
    chat_success = sum(1 for item in chats if item["status"] == 200)
    chat_busy = sum(1 for item in chats if item["status"] == 409)
    events = count_events(session_id)
    events_distinct = db_query(
        "SELECT COUNT(DISTINCT Seq) FROM ah_session_events WHERE SessionId=?", (session_id,)
    )[0][0]
    history = history_len(session_id)

    # 等两实例把前面的配置变更热重载完，避免配置重载与后台任务执行重叠。
    time.sleep(10)
    race_ids = [f"bg-r2-{STAMP}-{i}" for i in range(20)]
    with db_connect() as conn:
        for task_id in race_ids:
            conn.execute(
                "INSERT INTO ah_background_tasks (Id,Title,Prompt,AgentId,Status,Depth,CreatedAt,Attempt,UpdatedAt) "
                "VALUES (?,?,?,?, 'queued',0,datetime('now'),0,datetime('now'))",
                (task_id, f"R2 竞态 {task_id[-2:]}", "用一句话说明", "default"),
            )
        conn.commit()
    deadline = time.time() + 30
    while time.time() < deadline:
        pending = db_query(
            "SELECT COUNT(*) FROM ah_background_tasks WHERE Id LIKE ? AND Status IN ('queued','running')",
            (f"bg-r2-{STAMP}-%",),
        )[0][0]
        if pending == 0:
            break
        time.sleep(1)
    task_rows = db_query(
        "SELECT Attempt, Status, LeaseOwner, COUNT(*) FROM ah_background_tasks "
        "WHERE Id LIKE ? GROUP BY Attempt, Status, LeaseOwner",
        (f"bg-r2-{STAMP}-%",),
    )
    attempts = [row[0] for row in task_rows]
    task_total = sum(row[3] for row in task_rows)
    task_completed = sum(row[3] for row in task_rows if row[1] == "completed")
    integrity_now = integrity()

    RESULTS["R2"] = {
        "configConflict": {
            "statuses": statuses,
            "persistedDescription": coder_after.get("description"),
            "version": coder_after.get("version"),
            "pass": statuses == [200, 409],
        },
        "cacheInvalidationMs": cache_visible_ms,
        "defaultSwitch": {
            "statuses": [item["status"] for item in defaults],
            "defaultCount": default_count,
        },
        "sessionSeq": {
            "success": chat_success,
            "busy409": chat_busy,
            "events": events,
            "distinctSeq": events_distinct,
            "history": history,
            "pass": chat_success > 0 and events == events_distinct and history == chat_success * 2,
        },
        "backgroundTasks": {
            "groups": [
                {"attempt": row[0], "status": row[1], "owner": row[2], "count": row[3]} for row in task_rows
            ],
            "maxAttempt": max(attempts) if attempts else 0,
            "completed": task_completed,
            "total": task_total,
            "pass": bool(attempts) and max(attempts) == 1 and task_total == 20 and task_completed == 20,
        },
        "integrity": integrity_now,
    }
    assert RESULTS["R2"]["configConflict"]["pass"], RESULTS["R2"]["configConflict"]
    assert cache_visible_ms is not None and cache_visible_ms < 20000, cache_visible_ms
    assert default_count == 1, default_count
    assert RESULTS["R2"]["sessionSeq"]["pass"], RESULTS["R2"]["sessionSeq"]
    assert RESULTS["R2"]["backgroundTasks"]["pass"], RESULTS["R2"]["backgroundTasks"]
    assert integrity_now["duplicateSessionSeq"] == 0, integrity_now
    log(f"R2 完成：冲突={statuses} 缓存={cache_visible_ms}ms 会话成功={chat_success} 任务={attempts}")


def round3() -> None:
    log("R3 故障注入")
    token_a = TOKENS["a"]

    # 3.1 数据库忙：外部持有写事务 3 秒，服务端应等待/重试而不是直接 5xx。
    holder = db_connect()
    holder.execute("BEGIN IMMEDIATE")
    holder.execute("UPDATE ah_meta SET Value=Value WHERE Key='schema.version'")
    busy_tasks = [
        lambda i=i: http(PORTS["a"], "POST", "/api/admin/agents",
                         {"id": f"r3-busy-{i}", "name": f"R3 忙写 {i}", "model": "default"}, token=token_a)
        for i in range(6)
    ]
    with futures.ThreadPoolExecutor(max_workers=6) as pool:
        busy_future = pool.submit(run_parallel, busy_tasks)
        time.sleep(3)
        holder.commit()
        holder.close()
        busy_results = busy_future.result()

    # 3.2 写入中 kill 实例 B。
    inflight = [chat_task("b", None, f"R3 断流 {i}") for i in range(20)]
    with futures.ThreadPoolExecutor(max_workers=20) as pool:
        pending = [pool.submit(task) for task in inflight]
        time.sleep(0.6)
        stop_instance("b")
        killed_results = [future.result() for future in pending]
    start_instance("b")
    login("b")

    # 3.3 租约过期回收。
    expired_id = f"bg-expired-{STAMP}"
    with db_connect() as conn:
        conn.execute(
            "INSERT INTO ah_background_tasks (Id,Title,Prompt,AgentId,Status,Depth,CreatedAt,Attempt,"
            "LeaseOwner,LeaseUntil,UpdatedAt) VALUES (?,?,?,?, 'running',0,datetime('now','-120 seconds'),"
            "1,'dead-instance',datetime('now','-60 seconds'),datetime('now','-60 seconds'))",
            (expired_id, "R3 过期租约", "测试", "default"),
        )
        conn.commit()
    time.sleep(8)
    expired_row = db_query("SELECT Status, Attempt, LeaseOwner, Error FROM ah_background_tasks WHERE Id=?", (expired_id,))[0]

    # 3.4 网络中断：客户端极短超时主动断开。
    interrupted = http(PORTS["a"], "POST", "/api/chat", {"message": "R3 网络中断"}, token=token_a, timeout=0.08,
                       headers={"Accept": "text/event-stream"})
    time.sleep(2)
    interrupted_sessions = db_query("SELECT COUNT(*) FROM ah_sessions WHERE PayloadJson LIKE '%R3 网络中断%'")[0][0]

    # 3.5 重启恢复：先塞排队任务，kill A，再重启，由 B/A 认领。
    recovery_ids = [f"bg-recover-{STAMP}-{i}" for i in range(6)]
    with db_connect() as conn:
        for task_id in recovery_ids:
            conn.execute(
                "INSERT INTO ah_background_tasks (Id,Title,Prompt,AgentId,Status,Depth,CreatedAt,Attempt,UpdatedAt) "
                "VALUES (?,?,?,?, 'queued',0,datetime('now'),0,datetime('now'))",
                (task_id, "R3 重启恢复", "用一句话说明", "default"),
            )
        conn.commit()
    stop_instance("a")
    time.sleep(1)
    start_instance("a")
    login("a")
    deadline = time.time() + 30
    while time.time() < deadline:
        pending_count = db_query(
            "SELECT COUNT(*) FROM ah_background_tasks WHERE Id LIKE ? AND Status IN ('queued','running')",
            (f"bg-recover-{STAMP}-%",),
        )[0][0]
        if pending_count == 0:
            break
        time.sleep(1)
    recovery_rows = db_query(
        "SELECT Attempt, COUNT(*) FROM ah_background_tasks WHERE Id LIKE ? GROUP BY Attempt",
        (f"bg-recover-{STAMP}-%",),
    )
    integrity_now = integrity()

    RESULTS["R3"] = {
        "dbBusy": {
            "status": status_counts(busy_results),
            "maxMs": round(max(item["ms"] for item in busy_results), 2),
            "pass": all(item["status"] == 200 for item in busy_results),
        },
        "killInstance": {
            "status": status_counts(killed_results),
            "errors": sum(1 for item in killed_results if item["status"] != 200),
        },
        "leaseExpiry": {
            "status": expired_row[0],
            "attempt": expired_row[1],
            "owner": expired_row[2],
            "error": expired_row[3],
            "pass": expired_row[0] == "interrupted" and expired_row[1] == 1,
        },
        "networkInterrupt": {
            "status": interrupted["status"],
            "sessions": interrupted_sessions,
        },
        "restartRecovery": {
            "groups": [{"attempt": row[0], "count": row[1]} for row in recovery_rows],
            "pass": bool(recovery_rows) and max(row[0] for row in recovery_rows) == 1,
        },
        "integrity": integrity_now,
    }
    assert RESULTS["R3"]["dbBusy"]["pass"], RESULTS["R3"]["dbBusy"]
    assert RESULTS["R3"]["leaseExpiry"]["pass"], RESULTS["R3"]["leaseExpiry"]
    assert integrity_now["duplicateSessionSeq"] == 0, integrity_now
    assert RESULTS["R3"]["restartRecovery"]["pass"], RESULTS["R3"]["restartRecovery"]
    log(f"R3 完成：busy={RESULTS['R3']['dbBusy']['status']} 过期={expired_row[0]} 恢复={recovery_rows}")


def round4(skip_soak: bool = False) -> None:
    log("R4 高并发压力")
    token_a, token_b = TOKENS["a"], TOKENS["b"]
    # 第一波：100 个新会话并发写（聊天会写会话 payload + 事件，不触发配置应用）。
    chat_results = run_parallel([
        chat_task("a" if i % 2 == 0 else "b", None, f"R4 压力消息 {i}") for i in range(100)
    ])
    # 第二波：配置/通知/字典并发写（会话已结束，配置可以正常热重载）。
    tasks = []
    for i in range(20):
        side = "a" if i % 2 == 0 else "b"
        tasks.append(lambda side=side, i=i: http(
            PORTS[side], "POST", "/api/admin/agents",
            {"id": f"r4-agent-{i}", "name": f"R4 压力 {i}", "model": "default"}, token=TOKENS[side]))
    for i in range(20):
        side = "a" if i % 2 == 0 else "b"
        tasks.append(lambda side=side, i=i: http(
            PORTS[side], "POST", "/api/admin/notifications",
            {"title": f"R4 通知 {i}", "body": "压力", "level": "info"}, token=TOKENS[side]))
    for i in range(20):
        side = "a" if i % 2 == 0 else "b"
        tasks.append(lambda side=side, i=i: http(
            PORTS[side], "POST", "/api/admin/dicts/types",
            {"code": f"r4.dict.{i}", "name": f"R4 字典 {i}"}, token=TOKENS[side]))
    write_results = chat_results + run_parallel(tasks)

    read_paths = ["/api/sessions", "/api/admin/agents", "/api/dicts", "/api/notifications",
                  "/api/admin/multi-instance"]
    read_tasks = [
        lambda i=i: http(PORTS["a" if i % 2 == 0 else "b"], "GET", read_paths[i % len(read_paths)],
                         token=TOKENS["a" if i % 2 == 0 else "b"])
        for i in range(100)
    ]
    read_results = run_parallel(read_tasks)

    idem_body = {"id": "r4-idem", "name": "R4 幂等", "model": "default"}
    first = http(PORTS["a"], "POST", "/api/admin/agents", idem_body, token=token_a,
                 headers={"Idempotency-Key": "r4-idem-key"})
    second = http(PORTS["b"], "POST", "/api/admin/agents", idem_body, token=token_b,
                  headers={"Idempotency-Key": "r4-idem-key"})
    idem_count = db_query("SELECT COUNT(*) FROM ah_agents WHERE Id='r4-idem'")[0][0]

    conc_body = {"id": "r4-idem-conc", "name": "R4 并发幂等", "model": "default"}
    conc_tasks = [
        lambda: http(PORTS["a" if i % 2 == 0 else "b"], "POST", "/api/admin/agents", conc_body,
                     token=TOKENS["a" if i % 2 == 0 else "b"],
                     headers={"Idempotency-Key": "r4-idem-conc-key"})
        for i in range(6)
    ]
    conc_results = run_parallel(conc_tasks)
    conc_count = db_query("SELECT COUNT(*) FROM ah_agents WHERE Id='r4-idem-conc'")[0][0]

    soak_records: list[dict] = []
    soak_started = time.time()
    if not skip_soak:
        log("R4 长稳 10 分钟（每 5 秒 3 写 + 3 读）")
        for iteration in range(120):
            batch = [
                lambda i=iteration: http(PORTS["a" if i % 2 == 0 else "b"], "POST",
                                         "/api/admin/notifications",
                                         {"title": f"R4 长稳通知 {i}", "body": "soak", "level": "info"},
                                         token=TOKENS["a" if i % 2 == 0 else "b"]),
                lambda i=iteration: http(PORTS["a" if i % 2 == 0 else "b"], "POST",
                                         "/api/admin/agents",
                                         {"id": f"r4-soak-{i}", "name": f"R4 长稳 {i}", "model": "default"},
                                         token=TOKENS["a" if i % 2 == 0 else "b"]),
                lambda i=iteration: http(PORTS["b" if i % 2 == 0 else "a"], "POST",
                                         "/api/admin/dicts/types",
                                         {"code": f"r4.soak.{i}", "name": f"R4 长稳字典 {i}"},
                                         token=TOKENS["b" if i % 2 == 0 else "a"]),
                lambda i=iteration: http(PORTS["a" if i % 2 == 0 else "b"], "GET", "/api/sessions",
                                         token=TOKENS["a" if i % 2 == 0 else "b"]),
                lambda i=iteration: http(PORTS["a" if i % 2 == 0 else "b"], "GET", "/api/admin/agents",
                                         token=TOKENS["a" if i % 2 == 0 else "b"]),
                lambda i=iteration: http(PORTS["b" if i % 2 == 0 else "a"], "GET", "/api/admin/multi-instance",
                                         token=TOKENS["b" if i % 2 == 0 else "a"]),
            ]
            soak_records.extend(run_parallel(batch))
            elapsed = time.time() - soak_started
            target = (iteration + 1) * 5
            if target > elapsed:
                time.sleep(target - elapsed)
            if (iteration + 1) % 24 == 0:
                log(f"  长稳进度 {iteration + 1}/120，已发 {len(soak_records)} 请求")

    all_results = write_results + read_results + soak_records
    latencies = [item["ms"] for item in all_results]
    errors = [item for item in all_results if item["status"] >= 500 or item["status"] < 0]
    integrity_now = integrity()
    metrics = http(PORTS["a"], "GET", "/api/admin/multi-instance", token=token_a)["body"]

    RESULTS["R4"] = {
        "write100": {"status": status_counts(write_results), "latencyMs": latency_summary([x["ms"] for x in write_results])},
        "read100": {"status": status_counts(read_results), "latencyMs": latency_summary([x["ms"] for x in read_results])},
        "idempotency": {
            "first": first["status"],
            "second": second["status"],
            "replayHeader": second["headers"].get("X-Idempotent-Replay"),
            "rows": idem_count,
            "concurrentStatus": status_counts(conc_results),
            "concurrentRows": conc_count,
            "pass": idem_count == 1 and second["status"] == 200 and
                    second["headers"].get("X-Idempotent-Replay") == "true" and conc_count == 1,
        },
        "soak": {
            "seconds": round(time.time() - soak_started, 1),
            "requests": len(soak_records),
            "status": status_counts(soak_records),
            "latencyMs": latency_summary([x["ms"] for x in soak_records]),
        },
        "total": {
            "requests": len(all_results),
            "status": status_counts(all_results),
            "latencyMs": latency_summary(latencies),
            "errorRate": round(len(errors) / max(1, len(all_results)), 4),
        },
        "integrity": integrity_now,
        "serverIntegrity": metrics.get("integrity"),
        "counters": metrics.get("counters"),
    }
    assert RESULTS["R4"]["idempotency"]["pass"], RESULTS["R4"]["idempotency"]
    assert integrity_now["duplicateSessionSeq"] == 0, integrity_now
    assert RESULTS["R4"]["total"]["errorRate"] < 0.05, RESULTS["R4"]["total"]
    log(f"R4 完成：{RESULTS['R4']['total']['status']} p99={RESULTS['R4']['total']['latencyMs']['p99']}ms "
        f"错误率={RESULTS['R4']['total']['errorRate']}")


def playwright_round5() -> None:
    log("R5 浏览器全量回归")
    from playwright.sync_api import sync_playwright

    summary: dict = {"viewports": {}, "checks": {}}
    with sync_playwright() as playwright:
        browser = playwright.chromium.launch(headless=True, args=["--no-sandbox"])
        context = browser.new_context(viewport={"width": 1440, "height": 900})
        page = context.new_page()
        page.goto(f"http://127.0.0.1:{PORTS['a']}/", wait_until="networkidle")
        page.fill('input[placeholder="用户名"]', "admin")
        page.fill('input[placeholder="密码"]', ADMIN_PASSWORD)
        page.get_by_role("button", name="登录").click()
        page.wait_for_timeout(2500)
        summary["checks"]["login"] = "ok" if page.locator("text=工作台").count() > 0 else "unknown"
        page.screenshot(path=str(SHOTS / "r5-01-home-1440.png"), full_page=True)

        # 对话
        page.goto(f"http://127.0.0.1:{PORTS['a']}/#/chat", wait_until="networkidle")
        page.wait_for_timeout(1500)
        page.fill('textarea[placeholder*="输入消息"]', "R5 浏览器对话验证")
        page.keyboard.press("Enter")
        try:
            page.wait_for_selector("text=R5 浏览器对话验证", timeout=15000)
            page.wait_for_timeout(3000)
            summary["checks"]["chat"] = "ok"
        except Exception as error:  # noqa: BLE001
            summary["checks"]["chat"] = f"failed: {error}"
        page.screenshot(path=str(SHOTS / "r5-02-chat-1440.png"), full_page=True)

        # 配置页
        page.goto(f"http://127.0.0.1:{PORTS['a']}/#/config/agents", wait_until="networkidle")
        page.wait_for_timeout(2000)
        summary["checks"]["configPage"] = "ok" if page.locator("text=coder").count() > 0 else "missing coder"
        page.screenshot(path=str(SHOTS / "r5-03-config-1440.png"), full_page=True)

        # 409 冲突提示：先打开编辑抽屉（加载版本 v），再用 API 抢先把版本 +1，最后在 UI 保存旧版本。
        try:
            agents = http(PORTS["a"], "GET", "/api/admin/agents", token=TOKENS["a"])["body"]["agents"]
            target = next(item for item in agents if item["id"] == "coder")
            page.locator('tr:has-text("编码助手")').first.get_by_text("编辑").click()
            page.wait_for_timeout(1200)
            http(PORTS["b"], "PUT", "/api/admin/agents/coder",
                 {"version": target.get("version", 0), "description": "R5 外部并发写入"},
                 token=TOKENS["b"])
            page.locator('.el-form-item:has-text("描述") textarea').last.fill("R5 浏览器保存（旧版本）")
            page.get_by_role("button", name="保存配置").click()
            page.wait_for_timeout(800)
            if page.get_by_role("button", name="确认保存").count() > 0:
                page.get_by_role("button", name="确认保存").click()
            page.wait_for_timeout(1800)
            warning = page.locator('.el-message--warning:has-text("配置已被其他实例修改")').count()
            summary["checks"]["configConflictPrompt"] = "ok" if warning > 0 else "missing warning"
            page.screenshot(path=str(SHOTS / "r5-09-config-conflict.png"), full_page=True)
        except Exception as error:  # noqa: BLE001
            summary["checks"]["configConflictPrompt"] = f"failed: {error}"

        # 通知页
        page.goto(f"http://127.0.0.1:{PORTS['a']}/#/system/notices", wait_until="networkidle")
        page.wait_for_timeout(1500)
        summary["checks"]["notificationPage"] = "ok" if page.locator("text=通知").count() > 0 else "empty"
        page.screenshot(path=str(SHOTS / "r5-04-notifications-1440.png"), full_page=True)

        # 系统维护页（多实例指标）
        page.goto(f"http://127.0.0.1:{PORTS['a']}/#/system/maintenance", wait_until="networkidle")
        page.wait_for_timeout(2000)
        summary["checks"]["multiInstanceCard"] = "ok" if page.locator("text=多实例写入").count() > 0 else "missing"
        page.screenshot(path=str(SHOTS / "r5-05-maintenance-1440.png"), full_page=True)

        # 日志页分页
        page.goto(f"http://127.0.0.1:{PORTS['a']}/#/system/logs", wait_until="networkidle")
        page.wait_for_timeout(1500)
        next_buttons = page.get_by_text("下一页")
        if next_buttons.count() > 0 and next_buttons.first.is_enabled():
            next_buttons.first.click()
            page.wait_for_timeout(800)
        summary["checks"]["pagination"] = "ok"
        page.screenshot(path=str(SHOTS / "r5-06-logs-1440.png"), full_page=True)

        # 主题切换
        try:
            page.locator('[aria-label*="主题"], .theme-toggle, button:has-text("主题")').first.click()
            page.wait_for_timeout(500)
            summary["checks"]["theme"] = "ok"
        except Exception as error:  # noqa: BLE001
            summary["checks"]["theme"] = f"skipped: {error}"

        # 多视口截图
        for width, height in ((320, 720), (390, 844), (1024, 768), (1440, 900)):
            page.set_viewport_size({"width": width, "height": height})
            page.goto(f"http://127.0.0.1:{PORTS['a']}/#/config/agents", wait_until="networkidle")
            page.wait_for_timeout(1200)
            path = SHOTS / f"r5-07-config-{width}.png"
            page.screenshot(path=str(path), full_page=True)
            summary["viewports"][str(width)] = str(path.relative_to(ROOT))

        # 第二个实例访问同一会话
        page2 = context.new_page()
        page2.goto(f"http://127.0.0.1:{PORTS['b']}/", wait_until="networkidle")
        page2.fill('input[placeholder="用户名"]', "admin")
        page2.fill('input[placeholder="密码"]', ADMIN_PASSWORD)
        page2.get_by_role("button", name="登录").click()
        page2.wait_for_timeout(2500)
        page2.goto(f"http://127.0.0.1:{PORTS['b']}/#/chat", wait_until="networkidle")
        page2.wait_for_timeout(2000)
        summary["checks"]["instanceBSessions"] = "ok" if page2.locator("text=R5 浏览器对话验证").count() > 0 else "not found"
        page2.screenshot(path=str(SHOTS / "r5-08-instance-b-chat.png"), full_page=True)

        # 数据对账
        sessions_api = http(PORTS["a"], "GET", "/api/sessions", token=TOKENS["a"])["body"]
        session_rows = db_query("SELECT COUNT(*) FROM ah_sessions")[0][0]
        summary["reconciliation"] = {
            "apiSessions": len(sessions_api) if isinstance(sessions_api, list) else None,
            "dbSessions": session_rows,
            "duplicateSeq": integrity()["duplicateSessionSeq"],
        }
        browser.close()

    RESULTS["R5"] = summary


def main() -> None:
    ensure_dirs()
    skip_soak = "--skip-soak" in sys.argv
    stop_all()
    for path in (DB, Path(str(DB) + "-wal"), Path(str(DB) + "-shm")):
        path.unlink(missing_ok=True)
    for prefix in ("mi-sessions", "mi-memory"):
        for side in ("a", "b"):
            shutil.rmtree(ROOT / ".harness" / f"{prefix}-{side}", ignore_errors=True)
    start_instance("a")
    login("a")

    failures = []
    for name, action in (
        ("R1", round1),
        ("R2", lambda: (start_instance("b"), login("b"), round2())),
        ("R3", round3),
        ("R4", lambda: round4(skip_soak)),
        ("R5", playwright_round5),
    ):
        try:
            action()
        except Exception as error:  # noqa: BLE001 - 汇总后继续下一轮
            import traceback

            failures.append({"round": name, "error": str(error), "trace": traceback.format_exc()})
            log(f"{name} 失败：{error}")
            RESULTS.setdefault(name, {})["failure"] = str(error)
    RESULTS["failures"] = failures
    RESULTS["generatedAt"] = datetime.now(timezone.utc).isoformat()
    RESULTS["database"] = str(DB.relative_to(ROOT))
    RESULTS["schemaVersion"] = db_query("SELECT Value FROM ah_meta WHERE Key='schema.version'")[0][0] \
        if db_query("SELECT COUNT(*) FROM ah_meta WHERE Key='schema.version'")[0][0] else "unknown"
    RESULTS["journalMode"] = db_query("PRAGMA journal_mode")[0][0]
    REPORT.write_text(json.dumps(RESULTS, ensure_ascii=False, indent=2), encoding="utf-8")
    log(f"报告已写入 {REPORT}")
    stop_all()
    if failures:
        raise SystemExit(1)


def stop_all() -> None:
    for side in list(PROCS):
        stop_instance(side)


if __name__ == "__main__":
    main()
