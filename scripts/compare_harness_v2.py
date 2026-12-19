#!/usr/bin/env python3
"""优化前后同基准对比：溢出恢复 / 迭代收尾 / 压缩结构。

前置：一个 OpenAI 兼容 stub 模型（scripts/stub_model.py 或 /workspace/stub_model.py）
监听 5199，Web 实例使用独立数据库。

用法：
  python3 scripts/compare_harness_v2.py --base http://localhost:5171 --label before
  python3 scripts/compare_harness_v2.py --base http://localhost:5170 --label after
"""
from __future__ import annotations

import argparse
import http.client
import json
import os
import sys
import time
import urllib.error
import urllib.request
import uuid

TOKEN = ""
BASE = "http://localhost:5170"
RESULT: dict[str, object] = {}


def req(method: str, path: str, body=None, token: str | None = None, timeout: float = 60):
    if token is None:
        token = TOKEN
    headers = {"Content-Type": "application/json"}
    if token:
        headers["Authorization"] = "Bearer " + token
    data = json.dumps(body).encode() if body is not None else None
    request = urllib.request.Request(BASE + path, data=data, headers=headers, method=method)
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:
            raw = response.read()
            return response.status, (json.loads(raw) if raw else None)
    except urllib.error.HTTPError as error:
        raw = error.read()
        try:
            payload = json.loads(raw) if raw else None
        except Exception:
            payload = raw.decode(errors="replace")
        return error.code, payload


def sse(payload, timeout: float = 120):
    conn = http.client.HTTPConnection(BASE.split("//", 1)[1], timeout=timeout)
    conn.request("POST", "/api/chat", body=json.dumps(payload), headers={
        "Content-Type": "application/json",
        "Authorization": "Bearer " + TOKEN,
    })
    response = conn.getresponse()
    if response.status != 200:
        raw = response.read().decode(errors="replace")
        conn.close()
        raise RuntimeError(f"HTTP {response.status}: {raw[:300]}")
    events: list[tuple[str, object]] = []
    event = None
    data_lines: list[str] = []
    try:
        while True:
            line = response.readline()
            if not line:
                break
            text = line.decode("utf-8", errors="replace").rstrip("\r\n")
            if text == "":
                if data_lines:
                    raw = "\n".join(data_lines)
                    try:
                        obj = json.loads(raw)
                    except Exception:
                        obj = raw
                    events.append((event or "message", obj))
                event = None
                data_lines = []
                continue
            if text.startswith(":"):
                continue
            if text.startswith("event:"):
                event = text[6:].strip()
            elif text.startswith("data:"):
                data_lines.append(text[5:].lstrip())
    finally:
        if data_lines:
            raw = "\n".join(data_lines)
            try:
                obj = json.loads(raw)
            except Exception:
                obj = raw
            events.append((event or "message", obj))
        conn.close()
    return events


def find(events, name):
    return [data for kind, data in events if kind == name]


def new_session() -> str:
    status, created = req("POST", "/api/sessions")
    session_id = (created or {}).get("sessionId") or (created or {}).get("session", {}).get("sessionId")
    if not session_id:
        raise RuntimeError(f"创建会话失败：{status} {created}")
    return session_id


def set_model(base: str) -> None:
    status, created = req("POST", "/api/auth/login", {"username": "admin", "password": "Admin12345!"}, token="")
    global TOKEN
    TOKEN = (created or {}).get("token") or ""
    payload = {
        "name": "default",
        "provider": "openai",
        "model": "stub",
        "baseUrl": "http://127.0.0.1:5199/v1",
        "apiVersion": "2024-10-21",
        "timeoutSeconds": 60,
        "maxRetries": 0,
        "apiKeyEnv": "OPENAI_API_KEY",
        "extraHeaders": {},
        "enabled": True,
        "isDefault": True,
    }
    status, body = req("PUT", "/api/admin/models/default", payload)
    RESULT["model_switch"] = {"status": status, "model": "stub", "baseUrl": payload["baseUrl"], "body": body}


def set_agent(max_iterations: int, budget: int) -> None:
    status, agents = req("GET", "/api/admin/agents")
    default = next((item for item in (agents or {}).get("agents", []) if item.get("id") == "default"), None)
    if default is None:
        raise RuntimeError("default agent 不存在")
    payload = {key: value for key, value in default.items() if key not in ("updatedAt", "isSystem")}
    payload["maxIterations"] = max_iterations
    payload["compactionTokenBudget"] = budget
    status, body = req("PUT", "/api/admin/agents/default", payload)
    RESULT["agent_config"] = {"status": status, "maxIterations": max_iterations, "compactionTokenBudget": budget}


def session_items(session_id: str) -> list[dict]:
    status, body = req("GET", f"/api/sessions/{session_id}")
    if status != 200:
        return []
    return (body or {}).get("items") or []


def scenario_overflow() -> None:
    # 先积累足够长的历史，模拟真实长会话下的上下文溢出；
    # 否则单条消息无可压缩空间，强制压缩本身也无能为力。
    set_agent(max_iterations=6, budget=48000)
    session_id = new_session()
    for index in range(20):
        sse({"message": f"OVERFLOW_PREP {index} " + "长" * 800, "agent": "default", "sessionId": session_id})
    set_agent(max_iterations=6, budget=8000)
    started = time.time()
    try:
        events = sse({"message": f"OVERFLOW_SCENARIO {uuid.uuid4().hex} " + "长" * 200,
                      "agent": "default", "sessionId": session_id})
        kinds = [kind for kind, _ in events]
        compactions = find(events, "compaction")
        requests = find(events, "model_request")
        attempts = [item.get("attempt") for item in requests]
        RESULT["overflow"] = {
            "elapsed": round(time.time() - started, 2),
            "kinds": kinds,
            "run_completed": "run_complete" in kinds,
            "error": bool([kind for kind in kinds if kind in ("error", "run_error")]),
            "model_requests": len(requests),
            "attempts": attempts,
            "compactions": [{k: item.get(k) for k in ("reason", "forced", "beforeTokens", "afterTokens")} for item in compactions],
            "final_text": session_items(session_id)[-1].get("text") if session_items(session_id) else None,
        }
    except RuntimeError as error:
        RESULT["overflow"] = {"exception": str(error), "elapsed": round(time.time() - started, 2)}


def scenario_grace() -> None:
    set_agent(max_iterations=1, budget=48000)
    session_id = new_session()
    events = sse({"message": "GRACE_SCENARIO", "agent": "default", "sessionId": session_id})
    kinds = [kind for kind, _ in events]
    items = session_items(session_id)
    assistant_texts = [item.get("text") or "" for item in items if item.get("type") == "assistant"]
    requests = find(events, "model_request")
    RESULT["grace"] = {
        "kinds": kinds,
        "run_completed": "run_complete" in kinds,
        "model_requests": len(requests),
        "grace_flags": [item.get("graceCall") for item in requests],
        "assistant_texts": assistant_texts,
        "final_text": assistant_texts[-1] if assistant_texts else "",
    }


def scenario_compaction() -> None:
    set_agent(max_iterations=6, budget=1000)
    session_id = new_session()
    first_roles: list[str] = []
    compactions: list[dict] = []
    for index in range(8):
        events = sse({
            "message": f"COMPACT_SCENARIO {index} " + "压缩边界" * 400,
            "agent": "default",
            "sessionId": session_id,
        })
        compactions.extend(find(events, "compaction"))
        items = session_items(session_id)
        first_roles.append(items[0].get("type") if items else "")
    RESULT["compaction"] = {
        "first_roles": first_roles,
        "assistant_first_runs": sum(1 for role in first_roles if role == "assistant"),
        "compaction_count": len(compactions),
        "targets": [item.get("targetTokens") for item in compactions],
        "forced": [item.get("forced") for item in compactions],
        "reasons": [item.get("reason") for item in compactions],
    }


def scenario_compaction_structure() -> None:
    # 精心构造「只移除一条长 user 就低于预算」的场景：
    # 旧实现会停在 assistant 开头；新实现必须继续移除到 user 边界。
    set_agent(max_iterations=6, budget=48000)
    session_id = new_session()
    for index in range(4):
        sse({"message": "a" * 4000 + f"#{index}", "agent": "default", "sessionId": session_id})
    set_agent(max_iterations=6, budget=3500)
    events = sse({"message": "COMPACT_STRUCT_SCENARIO", "agent": "default", "sessionId": session_id})
    items = session_items(session_id)
    RESULT["compaction_structure"] = {
        "first_role": items[0].get("type") if items else "",
        "message_count": len(items),
        "compactions": find(events, "compaction"),
    }


def main() -> int:
    global BASE, TOKEN
    parser = argparse.ArgumentParser()
    parser.add_argument("--base", default=BASE)
    parser.add_argument("--label", required=True)
    parser.add_argument("--out", default="docs/validation")
    args = parser.parse_args()
    BASE = args.base.rstrip("/")
    set_model(BASE)

    scenario_overflow()
    scenario_grace()
    scenario_compaction()
    scenario_compaction_structure()

    os.makedirs(args.out, exist_ok=True)
    path = os.path.join(args.out, f"v2-{args.label}.json")
    with open(path, "w", encoding="utf-8") as handle:
        json.dump(RESULT, handle, ensure_ascii=False, indent=2)
    print(json.dumps(RESULT, ensure_ascii=False, indent=2))
    print(f"\nwritten {path}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
