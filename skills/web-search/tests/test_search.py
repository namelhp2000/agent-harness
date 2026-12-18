#!/usr/bin/env python3
"""离线单测：解析、去重排序、非法查询、断网降级、空结果、SSRF 防护。"""
import importlib.util
import io
import json
import pathlib
import sys
import unittest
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


if __name__ == "__main__":
    unittest.main()
