#!/usr/bin/env python3
"""离线单测：解析、去重排序、非法查询、断网降级、空结果、SSRF 防护。"""
import importlib.util
import io
import json
import os
import pathlib
import subprocess
import sys
import threading
import unittest
import urllib.parse
from contextlib import redirect_stdout
from unittest import mock

ROOT = pathlib.Path(__file__).resolve().parents[1]
SPEC = importlib.util.spec_from_file_location("web_search", ROOT / "scripts" / "search.py")
search = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = search
SPEC.loader.exec_module(search)

SAMPLE = """
<li class="b_algo"><h2><a href="https://example.com/agent-sdk?utm_source=x">Agent SDK Guide</a></h2>
<p>Official agent sdk documentation and quickstart.</p></li>
<li class="b_algo"><h2><a href="https://example.com/agent-sdk">Agent SDK Guide duplicate</a></h2>
<p>Duplicate result with longer snippet for agent sdk.</p></li>
<li class="b_algo"><h2><a href="https://other.example/news">Unrelated news</a></h2>
<p>Weather and sports.</p></li>
"""


class SearchTests(unittest.TestCase):
    def test_parse_dedupe_and_rank(self):
        items = search.parse_bing(SAMPLE, "bing")
        merged = search.merge_results([items], "agent sdk", 5)
        self.assertEqual(len(merged), 2, "同 URL 应去重")
        self.assertEqual(merged[0].url, "https://example.com/agent-sdk")
        self.assertGreater(merged[0].score, merged[1].score)

    def test_invalid_query(self):
        buffer = io.StringIO()
        with redirect_stdout(buffer):
            code = search.main([])
        self.assertEqual(code, 2)
        self.assertIn("error", json.loads(buffer.getvalue()))

    def test_oversized_query(self):
        buffer = io.StringIO()
        with redirect_stdout(buffer):
            code = search.main(["x" * 201])
        self.assertEqual(code, 2)

    def test_no_network(self):
        buffer = io.StringIO()
        with mock.patch.object(search, "fetch_text", side_effect=TimeoutError("blocked")):
            with redirect_stdout(buffer):
                code = search.main(["agent", "--timeout", "2"])
        payload = json.loads(buffer.getvalue())
        self.assertEqual(code, 2)
        self.assertIn("所有搜索源均失败", payload.get("error", ""))

    def test_empty_results(self):
        buffer = io.StringIO()
        with mock.patch.object(search, "fetch_text", return_value=(200, "<html></html>")):
            with redirect_stdout(buffer):
                code = search.main(["nothing", "--source", "bing"])
        payload = json.loads(buffer.getvalue())
        self.assertEqual(code, 3)
        self.assertIn("notice", payload)

    def test_ssrf_guard(self):
        self.assertFalse(search.is_safe_public_url("http://127.0.0.1/"))
        self.assertFalse(search.is_safe_public_url("http://localhost/"))
        self.assertFalse(search.is_safe_public_url("file:///etc/passwd"))


class DecodeTests(unittest.TestCase):
    """编码链路：UTF-8 / GBK 响应、错误 charset、非法字节、HTML 实体与 emoji。"""

    HTML = (
        '<li class="b_algo"><h2><a href="https://example.com/a">中文标题：发布新模型</a></h2>'
        "<p>摘要：UTF-8 与 emoji 😀</p></li>"
    )

    def test_utf8_bytes_with_gb_header(self):
        text = search.decode_body(self.HTML.encode("utf-8"), "text/html; charset=gb2312")
        self.assertIn("中文标题", text)
        self.assertNotIn("锛", text)
        self.assertNotIn("銆", text)

    def test_gbk_bytes_with_gbk_header(self):
        raw = "中文标题：国标编码".encode("gb18030")
        self.assertIn("国标编码", search.decode_body(raw, "text/html; charset=gbk"))

    def test_gbk_bytes_without_header(self):
        raw = "中文标题：无响应头".encode("gbk")
        self.assertIn("无响应头", search.decode_body(raw, None))

    def test_meta_charset(self):
        raw = '<meta charset="gbk"><p>元信息编码</p>'.encode("gbk")
        self.assertIn("元信息编码", search.decode_body(raw, "text/html"))

    def test_invalid_bytes_replaced(self):
        raw = "正常".encode() + b"\xff\xfe" + "结尾".encode()
        text = search.decode_body(raw, "text/html; charset=utf-8")
        self.assertIn("正常", text)
        self.assertIn("结尾", text)
        self.assertIn("\ufffd", text)

    def test_parse_entities_and_emoji(self):
        html = ('<li class="b_algo"><h2><a href="https://example.com/x?a=1&amp;b=2">'
                "A &amp; B 😀</a></h2><p>中文摘要</p></li>")
        items = search.parse_bing(html, "bing")
        self.assertEqual(items[0].title, "A & B 😀")

    def test_chinese_query_percent_encoded(self):
        query = urllib.parse.urlencode({"q": "中文 查询 😀"})
        self.assertEqual(
            query,
            "q=%E4%B8%AD%E6%96%87+%E6%9F%A5%E8%AF%A2+%F0%9F%98%80",
            "查询词必须按 UTF-8 百分号编码，不能跟随系统代码页",
        )

    def test_stdout_utf8_under_cp936(self):
        env = dict(os.environ, PYTHONIOENCODING="cp936", PYTHONUTF8="0")
        process = subprocess.run(
            [sys.executable, str(ROOT / "scripts" / "search.py"), ""],
            capture_output=True, env=env, timeout=30,
        )
        payload = json.loads(process.stdout.decode("utf-8"))
        self.assertIn("查询词不能为空", payload["error"])


class HttpSourceEncodingTests(unittest.TestCase):
    """真实 HTTP 响应头组合：UTF-8 正文 + GBK 头、GBK 正文 + UTF-8 头、无 charset。"""

    @classmethod
    def setUpClass(cls):
        from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

        class Handler(BaseHTTPRequestHandler):
            def do_GET(self):  # noqa: N802 - BaseHTTPRequestHandler 约定
                if self.path == "/utf8-gb":
                    body = "<p>中文 UTF-8 内容 ✅</p>".encode("utf-8")
                    content_type = "text/html; charset=gb2312"
                elif self.path == "/gbk-utf8":
                    body = "<p>中文 GBK 内容</p>".encode("gb18030")
                    content_type = "text/html; charset=utf-8"
                else:
                    body = "<p>中文 无头 内容</p>".encode("gbk")
                    content_type = "text/html"
                self.send_response(200)
                self.send_header("Content-Type", content_type)
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)

            def log_message(self, *args):
                pass

        cls.server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        cls.thread = threading.Thread(target=cls.server.serve_forever, daemon=True)
        cls.thread.start()
        cls.base = "http://127.0.0.1:%d" % cls.server.server_address[1]

    @classmethod
    def tearDownClass(cls):
        cls.server.shutdown()
        cls.server.server_close()

    def test_http_sources(self):
        cases = (
            ("/utf8-gb", "中文 UTF-8 内容"),
            ("/gbk-utf8", "中文 GBK 内容"),
            ("/gbk-no-header", "中文 无头 内容"),
        )
        for path, expected in cases:
            status, text = search.fetch_text(self.base + path, 3)
            self.assertEqual(status, 200)
            self.assertIn(expected, text, path)
            self.assertNotIn("锛", text, path)
            self.assertNotIn("銆", text, path)


if __name__ == "__main__":
    unittest.main()
