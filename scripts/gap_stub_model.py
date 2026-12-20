#!/usr/bin/env python3
"""本轮补充的 OpenAI 兼容离线桩：长代码回答 / 慢回答。

与 stub_model.py 相同的协议，额外场景：
  CODE_SCENARIO：返回 8 个大代码块（用于验证离屏代码块延迟高亮）
  SLOW_SCENARIO：等待 8 秒再返回（用于验证运行中强制重载）
"""
from __future__ import annotations

import json
import sys
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer


def last_user_text(messages: list[dict]) -> str:
    for message in reversed(messages):
        if message.get("role") == "user":
            content = message.get("content")
            if isinstance(content, str):
                return content
            if isinstance(content, list):
                return " ".join(part.get("text", "") for part in content if isinstance(part, dict))
    return ""


def code_answer() -> str:
    blocks = []
    for index in range(1, 9):
        body = "\n".join(
            f"def step_{index}_{line}(value):  # 第 {index} 块第 {line} 行\n    return value + {line}"
            for line in range(1, 21))
        blocks.append(f"### 代码块 {index}\n\n```python\n{body}\n```")
    table = "| 编号 | 复杂度 | 说明 |\n| --- | --- | --- |\n" + "\n".join(
        f"| {index} | O(n) | 第 {index} 块 |" for index in range(1, 9))
    return "长代码回答（离线桩，非真实厂商模型）。\n\n" + "\n\n".join(blocks) + "\n\n" + table + "\n\n结束。"


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, fmt, *args):  # noqa: N802
        with open("/tmp/gap-stub.log", "a", encoding="utf-8") as handle:
            handle.write("%s %s\n" % (time.strftime("%H:%M:%S"), fmt % args))

    def do_POST(self):  # noqa: N802
        length = int(self.headers.get("Content-Length", "0"))
        body = json.loads(self.rfile.read(length) or b"{}")
        text = last_user_text(body.get("messages") or [])
        stream = bool(body.get("stream"))
        if "SLOW_SCENARIO" in text:
            time.sleep(8)
        answer = code_answer() if "CODE_SCENARIO" in text else (
            "SLOW_DONE" if "SLOW_SCENARIO" in text else "OK")
        self._answer(answer, stream)

    def _answer(self, text: str, stream: bool):
        if not stream:
            self._json(200, {
                "id": "gap-stub", "object": "chat.completion", "model": "gap-stub",
                "choices": [{"index": 0, "message": {"role": "assistant", "content": text},
                             "finish_reason": "stop"}],
                "usage": {"prompt_tokens": 1, "completion_tokens": 1, "total_tokens": 2},
            })
            return
        # 分片返回：每次 400 字符，模拟真实流式，滚动/高亮逻辑才有意义。
        chunks = [{"choices": [{"index": 0, "delta": {"role": "assistant", "content": ""},
                                "finish_reason": None}]}]
        for offset in range(0, len(text), 400):
            chunks.append({"choices": [{"index": 0, "delta": {"content": text[offset:offset + 400]},
                                        "finish_reason": None}]})
        chunks.append({"choices": [{"index": 0, "delta": {}, "finish_reason": "stop"}],
                       "usage": {"prompt_tokens": 1, "completion_tokens": 1, "total_tokens": 2}})
        self._sse(chunks)

    def _json(self, status: int, payload: dict):
        raw = json.dumps(payload).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(raw)))
        self.end_headers()
        self.wfile.write(raw)

    def _sse(self, chunks: list[dict]):
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Cache-Control", "no-cache")
        self.send_header("Connection", "close")
        self.end_headers()
        for chunk in chunks:
            chunk = {"id": "gap-stub", "object": "chat.completion.chunk", "model": "gap-stub", **chunk}
            self.wfile.write(("data: " + json.dumps(chunk) + "\n\n").encode())
            self.wfile.flush()
            time.sleep(0.01)
        self.wfile.write(b"data: [DONE]\n\n")
        self.wfile.flush()


if __name__ == "__main__":
    port = int(sys.argv[1]) if len(sys.argv) > 1 else 5199
    ThreadingHTTPServer(("127.0.0.1", port), Handler).serve_forever()
