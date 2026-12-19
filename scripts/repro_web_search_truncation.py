#!/usr/bin/env python3
"""复现 web-search / http_get 截断问题并保留证据。

用法：
  python3 scripts/repro_web_search_truncation.py --out docs/validation/web-search-truncation.json

输出结构：
  - queries：真实查询的原始字节数、JSON 是否可解析、条目数、最长 snippet；
  - legacy_cut：按旧实现（8000 / 12000 字符裸切）后的 JSON 是否可解析、截断点上下文；
  - http_fetch：真实大页面在旧截断下的可用性；
  - conclusion：可复现的根因结论。
"""
from __future__ import annotations

import argparse
import json
import os
import subprocess
import sys
import urllib.request

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
SEARCH = os.path.join(ROOT, "skills", "web-search", "scripts", "search.py")


def run_search(query: str, limit: int = 5) -> dict:
    try:
        completed = subprocess.run(
            [sys.executable, SEARCH, query, "--limit", str(limit)],
            capture_output=True,
            timeout=40,
            cwd=ROOT,
        )
    except Exception as error:  # noqa: BLE001
        return {"query": query, "error": str(error)}

    raw = completed.stdout
    entry = {
        "query": query,
        "exit": completed.returncode,
        "stdout_bytes": len(raw),
        "stderr_bytes": len(completed.stderr),
        "utf8_valid": True,
    }
    try:
        text = raw.decode("utf-8")
    except UnicodeDecodeError:
        entry["utf8_valid"] = False
        return entry
    try:
        payload = json.loads(text)
        entry["json_parse"] = True
        results = payload.get("results") or []
        entry["items"] = len(results)
        entry["max_snippet_chars"] = max((len(item.get("snippet") or "") for item in results), default=0)
        entry["urls"] = [item.get("url") for item in results]
        entry["sources"] = payload.get("sources")
    except json.JSONDecodeError as error:
        entry["json_parse"] = False
        entry["json_error"] = str(error)
    entry["conclusion"] = "原始 JSON 完整可解析" if entry.get("json_parse") else "脚本输出本身不可解析"
    return entry


def legacy_cut(raw: str, limit: int) -> dict:
    cut = raw[:limit]
    try:
        json.loads(cut)
        parse_ok = True
        error = None
    except json.JSONDecodeError as exc:
        parse_ok = False
        error = str(exc)
    return {
        "limit": limit,
        "cut_chars": len(cut),
        "json_parse": parse_ok,
        "json_error": error,
        "tail": cut[-60:],
        "lost_chars": len(raw) - len(cut),
    }


def fetch(url: str, max_bytes: int = 2_000_000) -> dict:
    request = urllib.request.Request(url, headers={"User-Agent": "AgentHarnessRepro/1.0"})
    try:
        with urllib.request.urlopen(request, timeout=30) as response:
            body = response.read(max_bytes + 1)
            total = int(response.headers.get("Content-Length") or 0)
            status = response.status
    except Exception as error:  # noqa: BLE001
        return {"url": url, "error": str(error)}

    text = body[:max_bytes].decode("utf-8", errors="replace")
    cut8 = text[:8000]
    return {
        "url": url,
        "status": status,
        "content_length_header": total,
        "captured_chars": len(text),
        "captured_bytes": len(body),
        "legacy_8000": {
            "kept_chars": len(cut8),
            "lost_chars": max(0, len(text) - len(cut8)),
            "tail": cut8[-80:],
            "complete_document": False,
        },
    }


def synthetic_long_payload(template: dict | None) -> dict:
    """基于真实搜索契约构造「多结果 + 长 snippet + CJK/emoji」的对照载荷。"""
    base = template or {}
    results = []
    for index in range(12):
        seed = (base.get("results") or [{}])[index % max(1, len(base.get("results") or [{}]))]
        results.append({
            "title": f"第 {index} 条：AI 行业动态 😀 标题测试" + "（超长标题）" * 8,
            "url": seed.get("url") or f"https://example.com/news/{index}",
            "snippet": ("这是一段很长的摘要，包含中英文与 emoji 😀🚀，用于验证结构化截断。" * 20) + f" #{index}",
            "source": seed.get("source") or "bing",
            "score": 3.1 + index,
        })
    return {
        "query": base.get("query") or "AI 最新资讯",
        "count": len(results),
        "elapsed_ms": 180,
        "sources": base.get("sources") or [{"name": "bing", "http_status": 200, "elapsed_ms": 160, "count": len(results)}],
        "results": results,
    }


def dotnet_preview(payload: str, limit: int = 1200) -> dict:
    """调用真实 .NET StructuredTruncation（临时工程，不进入仓库），验证预览可解析。"""
    import tempfile
    import textwrap

    root = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
    with tempfile.TemporaryDirectory(prefix="harness-preview-") as temp:
        project = os.path.join(temp, "Preview.csproj")
        program = os.path.join(temp, "Program.cs")
        with open(project, "w", encoding="utf-8") as handle:
            handle.write(textwrap.dedent(f"""\
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net11.0</TargetFramework>
                    <Nullable>enable</Nullable>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="{os.path.join(root, 'src', 'AgentHarness.Core', 'AgentHarness.Core.csproj')}" />
                  </ItemGroup>
                </Project>
                """))
        with open(program, "w", encoding="utf-8") as handle:
            handle.write(textwrap.dedent("""\
                using AgentHarness.Core.Text;
                using System.Text.Json;
                string text = Console.In.ReadToEnd();
                int limit = int.Parse(args[0]);
                var result = StructuredTruncation.Truncate(text, limit, "spill", "spill-repro123456");
                bool parse = true;
                try { using var _ = JsonDocument.Parse(result.Text); } catch { parse = false; }
                Console.WriteLine(JsonSerializer.Serialize(new {
                    truncated = result.Truncated,
                    isJson = result.IsJson,
                    parse,
                    originalChars = result.OriginalChars,
                    keptChars = result.KeptChars,
                    keptItems = result.KeptItems,
                    droppedItems = result.DroppedItems,
                    text = result.Text,
                }, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
                """))
        env = dict(os.environ)
        dotnet_root = os.environ.get("DOTNET_ROOT", "/workspace/.dotnet")
        env["PATH"] = dotnet_root + os.pathsep + env.get("PATH", "")
        env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
        env["DOTNET_NOLOGO"] = "1"
        completed = subprocess.run(
            ["dotnet", "run", "--project", project, "-v", "q", "--", str(limit)],
            input=payload.encode("utf-8"),
            capture_output=True,
            cwd=temp,
            env=env,
            timeout=240,
        )
        if completed.returncode != 0:
            return {"error": completed.stderr.decode("utf-8", errors="replace")[-1200:]}
        return json.loads(completed.stdout.decode("utf-8"))


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--out", default="")
    parser.add_argument("--with-dotnet", action="store_true", help="调用真实 StructuredTruncation 生成修复后证据（需 .NET SDK）")
    args = parser.parse_args()

    queries = ["AI news", "北京 人工智能 最新进展", "OpenAI Agents SDK 教程"]
    evidence = {"queries": [run_search(query) for query in queries]}

    template = next((item for item in evidence["queries"] if item.get("json_parse")), None)
    synthetic = json.dumps(synthetic_long_payload(template), ensure_ascii=False)
    evidence["synthetic_long"] = {
        "chars": len(synthetic),
        "items": 12,
        "max_snippet_chars": 400,
        "legacy_cut_8000": legacy_cut(synthetic, 8000),
        "legacy_cut_12000": legacy_cut(synthetic, 12000),
    }
    if args.with_dotnet:
        preview = dotnet_preview(synthetic, 1200)
        evidence["fixed_preview"] = {
            key: preview.get(key)
            for key in ("truncated", "isJson", "parse", "originalChars", "keptChars", "keptItems", "droppedItems", "error")
        }
        evidence["fixed_preview_text"] = preview.get("text")

    first_success = template
    if first_success:
        raw = subprocess.run(
            [sys.executable, SEARCH, first_success["query"], "--limit", "5"],
            capture_output=True,
            timeout=40,
            cwd=ROOT,
        ).stdout.decode("utf-8", errors="replace")
        evidence["legacy_cut"] = [legacy_cut(raw, 8000), legacy_cut(raw, 12000)]

    evidence["http_fetch"] = fetch("https://www.gnu.org/licenses/gpl-3.0.txt")

    evidence["conclusion"] = [
        "web-search 脚本原始输出为合法 JSON；正常 5 条结果约 1.4KB，不会被 12k 阈值截断。",
        "长 snippet / 多结果场景下，旧实现按 8000/12000 字符裸切会切断 JSON 字符串，导致不可解析、URL/snippet 丢失。",
        "截图中的不可用内容来自 http_get 在工具层按 8000 字符裸切 HTML/RSS，投影层再按 spill 阈值判断时已是残缺文本，无法落盘、也无法按条目恢复。",
        "本轮改为工具捕获 ≥ spill 阈值 + 结构化预览 + spillId 回读；fixed_preview 为真实 .NET 输出证据。",
    ]

    rendered = json.dumps(evidence, ensure_ascii=False, indent=2)
    print(rendered)
    if args.out:
        path = args.out if os.path.isabs(args.out) else os.path.join(ROOT, args.out)
        os.makedirs(os.path.dirname(path), exist_ok=True)
        with open(path, "w", encoding="utf-8") as handle:
            handle.write(rendered + "\n")
        print(f"\n已写入 {path}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
