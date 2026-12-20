#!/usr/bin/env python3
"""确定性的本地独立进程 MCP HTTP/SSE 服务器（用于远程传输验证，不代表第三方厂商）。

- 鉴权：必须携带 Authorization: Bearer <LOCAL_MCP_TOKEN>，否则 401；
- initialize 用 text/event-stream 返回（验证 SSE 解析），其余请求用 application/json；
- 工具：echo / auth_echo / big(1MB) / slow(可配置秒数，用于超时)；
- 每次请求写入 access.log，便于断言鉴权头与 ${VAR} 展开结果。
"""
from __future__ import annotations

import argparse
import json
import os
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

TOKEN = os.environ.get("LOCAL_MCP_TOKEN", "local-secret")
ACCESS_LOG = os.environ.get("LOCAL_MCP_LOG", "/tmp/local-mcp-access.log")

TOOLS = [
    {
        "name": "echo",
        "description": "回显文本",
        "inputSchema": {"type": "object", "properties": {"text": {"type": "string"}}},
    },
    {
        "name": "auth_echo",
        "description": "回显收到的 Authorization 头（验证 ${VAR} 展开）",
        "inputSchema": {"type": "object", "properties": {}},
    },
    {
        "name": "big",
        "description": "返回指定长度的文本（默认 1MB）",
        "inputSchema": {"type": "object", "properties": {"size": {"type": "integer"}}},
    },
    {
        "name": "slow",
        "description": "延迟指定秒数后返回（用于超时验证）",
        "inputSchema": {"type": "object", "properties": {"seconds": {"type": "integer"}}},
    },
]


def record(kind: str, detail: str) -> None:
    with open(ACCESS_LOG, "a", encoding="utf-8") as handle:
        handle.write(f"{time.strftime('%H:%M:%S')} {kind} {detail}\n")


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, fmt: str, *args) -> None:  # noqa: A003
        record("http", fmt % args)

    def _body(self) -> bytes:
        length = int(self.headers.get("Content-Length", "0"))
        return self.rfile.read(length) if length else b""

    def _send(self, status: int, payload: bytes, content_type: str, session: str | None = None) -> None:
        self.send_response(status)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(payload)))
        if session:
            self.send_header("Mcp-Session-Id", session)
        self.end_headers()
        self.wfile.write(payload)

    def do_POST(self) -> None:  # noqa: N802
        body = self._body()
        auth = self.headers.get("Authorization", "")
        record("POST", f"path={self.path} auth={'present' if auth else 'missing'} bytes={len(body)}")
        if auth != f"Bearer {TOKEN}":
            self._send(401, json.dumps({"error": "unauthorized"}).encode(), "application/json")
            return

        try:
            message = json.loads(body or b"{}")
        except json.JSONDecodeError:
            self._send(400, b'{"error":"bad json"}', "application/json")
            return

        method = message.get("method")
        request_id = message.get("id")
        params = message.get("params") or {}

        if method == "notifications/initialized" or request_id is None:
            self._send(202, b"", "application/json")
            return

        if method == "initialize":
            result = {
                "protocolVersion": "2024-11-05",
                "capabilities": {"tools": {"listChanged": False}},
                "serverInfo": {"name": "LocalDeterministicMCP", "version": "1.0.0"},
            }
            payload = f"event: message\ndata: {json.dumps({'jsonrpc': '2.0', 'id': request_id, 'result': result})}\n\n".encode()
            self._send(200, payload, "text/event-stream", session="local-session-1")
            return

        if method == "tools/list":
            result = {"tools": TOOLS}
        elif method == "tools/call":
            name = params.get("name")
            arguments = params.get("arguments") or {}
            if name == "echo":
                text = str(arguments.get("text", ""))
            elif name == "auth_echo":
                text = json.dumps({"authorization": auth, "path": self.path})
            elif name == "big":
                size = int(arguments.get("size") or 1_048_576)
                size = max(1, min(size, 4_000_000))
                text = ("BIG-" + "x" * 60 + "-") * (size // 65 + 1)
                text = text[:size]
            elif name == "slow":
                seconds = float(arguments.get("seconds") or 5)
                time.sleep(max(0.1, min(seconds, 30)))
                text = f"slept {seconds}s"
            else:
                self._send(200, json.dumps({
                    "jsonrpc": "2.0", "id": request_id,
                    "error": {"code": -32601, "message": f"unknown tool {name}"},
                }).encode(), "application/json")
                return
            result = {"content": [{"type": "text", "text": text}], "isError": False}
        else:
            self._send(200, json.dumps({
                "jsonrpc": "2.0", "id": request_id,
                "error": {"code": -32601, "message": f"unknown method {method}"},
            }).encode(), "application/json")
            return

        payload = json.dumps({"jsonrpc": "2.0", "id": request_id, "result": result}).encode()
        self._send(200, payload, "application/json", session="local-session-1")

    def do_GET(self) -> None:  # noqa: N802
        # 健康探测（不参与 MCP 协议）。
        self._send(200, b'{"ok":true}', "application/json")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--port", type=int, default=5182)
    args = parser.parse_args()
    record("start", f"port={args.port} token={'set' if TOKEN else 'empty'}")
    server = ThreadingHTTPServer(("127.0.0.1", args.port), Handler)
    server.serve_forever()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
