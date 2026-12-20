#!/usr/bin/env python3
"""本地 OpenAI 兼容桩（非真实厂商模型），用于覆盖真实厂商才有的协议行为：
- 分片流式输出；
- 工具调用增量（function arguments 分片）；
- 429 限流（前两次失败，第三次成功），验证重试；
- 响应超时（sleep 超过模型 timeoutSeconds）。

请求日志写入 /tmp/unverified-stub.log，供断言重试次数。
"""
from __future__ import annotations

import json
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

LOG = "/tmp/unverified-stub.log"
ATTEMPTS = {"count": 0}
SCENARIO = {"text": "", "count": 0}


def last_user_text(messages: list[dict]) -> str:
    for message in reversed(messages):
        if message.get("role") == "user":
            content = message.get("content")
            if isinstance(content, str):
                return content
            if isinstance(content, list):
                return " ".join(part.get("text", "") for part in content if isinstance(part, dict))
    return ""


def has_tool_result(messages: list[dict]) -> bool:
    return any(message.get("role") == "tool" for message in messages)


def record(line: str) -> None:
    with open(LOG, "a", encoding="utf-8") as handle:
        handle.write(f"{time.strftime('%H:%M:%S')} {line}\n")


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, fmt, *args):  # noqa: N802
        pass

    def do_POST(self):  # noqa: N802
        length = int(self.headers.get("Content-Length", "0"))
        body = json.loads(self.rfile.read(length) or b"{}")
        messages = body.get("messages") or []
        text = last_user_text(messages)
        stream = bool(body.get("stream"))
        ATTEMPTS["count"] += 1
        if text != SCENARIO["text"]:
            SCENARIO["text"] = text
            SCENARIO["count"] = 0
        SCENARIO["count"] += 1
        record(f"attempt={ATTEMPTS['count']} scenarioAttempt={SCENARIO['count']} stream={stream} text={text[:40]!r}")

        if "TOOL_SCENARIO" in text and not has_tool_result(messages):
            self._tool_call(stream)
            return

        if "429_SCENARIO" in text and SCENARIO["count"] <= 2:
            record("return 429")
            self._json(429, {"error": {"message": "rate limit", "type": "rate_limit"}}, retry_after="0")
            return

        if "TIMEOUT_SCENARIO" in text:
            record("sleep 15s for timeout")
            time.sleep(15)

        answer = "TOOL_DONE" if "TOOL_SCENARIO" in text else (
            "RETRY_OK" if "429_SCENARIO" in text else "STUB_OK")
        self._text(answer, stream)

    def _tool_call(self, stream: bool) -> None:
        if not stream:
            self._json(200, {
                "id": "stub", "object": "chat.completion", "model": "stub-model",
                "choices": [{
                    "index": 0,
                    "message": {
                        "role": "assistant", "content": None,
                        "tool_calls": [{
                            "id": "call_stub_1", "type": "function",
                            "function": {"name": "now", "arguments": "{\"timezone\":\"Asia/Shanghai\"}"},
                        }],
                    },
                    "finish_reason": "tool_calls",
                }],
                "usage": {"prompt_tokens": 1, "completion_tokens": 1, "total_tokens": 2},
            })
            return

        chunks = [
            {"choices": [{"index": 0, "delta": {"role": "assistant", "content": ""}, "finish_reason": None}]},
            {"choices": [{"index": 0, "delta": {"tool_calls": [{
                "index": 0, "id": "call_stub_1", "type": "function",
                "function": {"name": "now", "arguments": ""}}]}, "finish_reason": None}]},
            {"choices": [{"index": 0, "delta": {"tool_calls": [{
                "index": 0, "function": {"arguments": "{\"timezone\":"}}]}, "finish_reason": None}]},
            {"choices": [{"index": 0, "delta": {"tool_calls": [{
                "index": 0, "function": {"arguments": "\"Asia/Shanghai\"}"}}]}, "finish_reason": None}]},
            {"choices": [{"index": 0, "delta": {}, "finish_reason": "tool_calls"}],
             "usage": {"prompt_tokens": 1, "completion_tokens": 1, "total_tokens": 2}},
        ]
        self._sse(chunks)

    def _text(self, text: str, stream: bool) -> None:
        if not stream:
            self._json(200, {
                "id": "stub", "object": "chat.completion", "model": "stub-model",
                "choices": [{"index": 0, "message": {"role": "assistant", "content": text},
                             "finish_reason": "stop"}],
                "usage": {"prompt_tokens": 1, "completion_tokens": 1, "total_tokens": 2},
            })
            return
        chunks = [{"choices": [{"index": 0, "delta": {"role": "assistant", "content": ""}, "finish_reason": None}]}]
        for offset in range(0, len(text), 4):
            chunks.append({"choices": [{"index": 0, "delta": {"content": text[offset:offset + 4]},
                                        "finish_reason": None}]})
        chunks.append({"choices": [{"index": 0, "delta": {}, "finish_reason": "stop"}],
                       "usage": {"prompt_tokens": 1, "completion_tokens": 1, "total_tokens": 2}})
        self._sse(chunks)

    def _json(self, status: int, payload: dict, retry_after: str | None = None) -> None:
        raw = json.dumps(payload).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(raw)))
        if retry_after is not None:
            self.send_header("Retry-After", retry_after)
        self.end_headers()
        self.wfile.write(raw)

    def _sse(self, chunks: list[dict]) -> None:
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Cache-Control", "no-cache")
        self.send_header("Connection", "keep-alive")
        self.end_headers()
        for chunk in chunks:
            item = {"id": "stub", "object": "chat.completion.chunk", "model": "stub-model", **chunk}
            self.wfile.write(("data: " + json.dumps(item) + "\n\n").encode())
            self.wfile.flush()
            time.sleep(0.005)
        self.wfile.write(b"data: [DONE]\n\n")
        self.wfile.flush()


def main() -> int:
    record("stub start")
    ThreadingHTTPServer(("127.0.0.1", 5181), Handler).serve_forever()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
