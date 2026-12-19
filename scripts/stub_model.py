#!/usr/bin/env python3
"""OpenAI 兼容的离线 stub 模型，用于优化前后同基准对比。

场景由最后一条 user 消息决定：
  OVERFLOW_SCENARIO：同一文本第一次请求返回 400 context_length_exceeded，重试返回成功
  GRACE_SCENARIO：首次请求返回 list_directory 工具调用；收到 tool 结果后返回 GRACE_FINAL
  其它：返回 OK
"""
from __future__ import annotations

import json
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

COUNTS: dict[str, int] = {}
LOCK = threading.Lock()


def last_user_text(messages: list[dict]) -> str:
    for message in reversed(messages):
        if message.get("role") == "user":
            content = message.get("content")
            if isinstance(content, str):
                return content
            if isinstance(content, list):
                return " ".join(part.get("text", "") for part in content if isinstance(part, dict))
    return ""


def last_role(messages: list[dict]) -> str:
    return messages[-1].get("role", "") if messages else ""


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, fmt, *args):  # noqa: N802
        with open("/tmp/stub-model.log", "a", encoding="utf-8") as handle:
            handle.write("%s %s\n" % (time.strftime("%H:%M:%S"), fmt % args))

    def do_POST(self):  # noqa: N802
        length = int(self.headers.get("Content-Length", "0"))
        body = json.loads(self.rfile.read(length) or b"{}")
        messages = body.get("messages") or []
        text = last_user_text(messages)
        stream = bool(body.get("stream"))
        role = last_role(messages)

        if "OVERFLOW_SCENARIO" in text:
            with LOCK:
                count = COUNTS.get(text, 0) + 1
                COUNTS[text] = count
            if count == 1:
                self._json(400, {
                    "error": {
                        "message": "context_length_exceeded: maximum context length is 8192 tokens",
                        "type": "invalid_request_error",
                        "code": "context_length_exceeded",
                    }
                })
                return
            self._answer("OVERFLOW_RECOVERED", stream)
            return

        if "GRACE_SCENARIO" in text and role != "tool":
            self._tool_call(stream)
            return

        if "GRACE_SCENARIO" in text:
            self._answer("GRACE_FINAL", stream)
            return

        self._answer("OK", stream)

    def _json(self, status: int, payload: dict):
        raw = json.dumps(payload).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(raw)))
        self.end_headers()
        self.wfile.write(raw)

    def _answer(self, text: str, stream: bool):
        if not stream:
            self._json(200, {
                "id": "stub", "object": "chat.completion", "model": "stub",
                "choices": [{"index": 0, "message": {"role": "assistant", "content": text},
                             "finish_reason": "stop"}],
                "usage": {"prompt_tokens": 1, "completion_tokens": 1, "total_tokens": 2},
            })
            return
        self._sse([
            {"choices": [{"index": 0, "delta": {"role": "assistant", "content": text}, "finish_reason": None}]},
            {"choices": [{"index": 0, "delta": {}, "finish_reason": "stop"}],
             "usage": {"prompt_tokens": 1, "completion_tokens": 1, "total_tokens": 2}},
        ])

    def _tool_call(self, stream: bool):
        call = {
            "id": "call_stub_1",
            "type": "function",
            "function": {"name": "list_directory", "arguments": "{\"path\":\".\"}"},
        }
        if not stream:
            self._json(200, {
                "id": "stub", "object": "chat.completion", "model": "stub",
                "choices": [{"index": 0, "message": {"role": "assistant", "content": None, "tool_calls": [call]},
                             "finish_reason": "tool_calls"}],
                "usage": {"prompt_tokens": 1, "completion_tokens": 1, "total_tokens": 2},
            })
            return
        self._sse([
            {"choices": [{"index": 0, "delta": {"role": "assistant", "tool_calls": [
                {"index": 0, "id": call["id"], "type": "function",
                 "function": {"name": "list_directory", "arguments": call["function"]["arguments"]}}]},
                "finish_reason": None}]},
            {"choices": [{"index": 0, "delta": {}, "finish_reason": "tool_calls"}],
             "usage": {"prompt_tokens": 1, "completion_tokens": 1, "total_tokens": 2}},
        ])

    def _sse(self, chunks: list[dict]):
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Cache-Control", "no-cache")
        self.send_header("Connection", "close")
        self.end_headers()
        for chunk in chunks:
            chunk = {"id": "stub", "object": "chat.completion.chunk", "model": "stub", **chunk}
            self.wfile.write(("data: " + json.dumps(chunk) + "\n\n").encode())
            self.wfile.flush()
        self.wfile.write(b"data: [DONE]\n\n")
        self.wfile.flush()


if __name__ == "__main__":
    ThreadingHTTPServer(("127.0.0.1", 5199), Handler).serve_forever()
