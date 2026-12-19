#!/usr/bin/env python3
"""Fast web search skill (v2.3.1).

设计目标：
- 单次调用、默认 6 秒整体超时；
- Bing 国际/中国站点并发主备，技术查询可加 GitHub；
- 去重 + 相关度排序，只输出紧凑 JSON（title/url/snippet/score）；
- 标准库实现，无第三方依赖；失败快速返回可读错误。
"""
from __future__ import annotations

import argparse
import html
import ipaddress
import json
import re
import socket
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
from dataclasses import dataclass
from typing import Iterable

USER_AGENT = (
    "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 "
    "(KHTML, like Gecko) Chrome/122.0 Safari/537.36"
)
# cn.bing.com 在同一网络下通常比国际站快 30%+；作为主源，失败/空结果再回退国际站。
BING_HOSTS = ("https://cn.bing.com", "https://www.bing.com")
GITHUB_API = "https://api.github.com"
MAX_QUERY_CHARS = 200
DEFAULT_LIMIT = 5
MAX_LIMIT = 8
DEFAULT_TIMEOUT = 6.0
MAX_SNIPPET = 220
TRACKING_PARAMS = ("utm_", "gclid", "spm", "ref", "source", "from")
# 仅用于识别“UTF-8 字节被当作 GBK 解码”的典型残留字，避免整段结果变成乱码。
MOJIBAKE_MARKERS = (
    "锛", "銆", "鈥", "鍜", "鏂", "鐨", "涓", "鎴", "鏄", "妯", "鍙", "璁", "缁", "鐢",
    "鍦", "瀵", "娆", "闂", "鍔", "寮", "鎵", "浠", "杩", "鏃", "鍚", "绋", "鐐", "閿",
    "鎶", "鏈", "鏅", "鍗", "銉", "銊", "銇", "锝", "锟",
)
GB_ALIASES = {"gb2312", "gbk", "gb18030", "x-gbk", "cp936", "ms936", "windows-936"}
TECH_HINTS = {
    "api", "sdk", "github", "python", "java", "javascript", "typescript", "rust", "go",
    "docker", "kubernetes", "llm", "agent", "framework", "library", "package", "repo",
    "documentation", "docs", "cli", "server", "database", "sql", "http", "json",
}
STOPWORDS = {
    "the", "a", "an", "of", "for", "and", "or", "to", "in", "on", "with", "is", "are",
    "what", "how", "why", "best", "latest", "please", "search", "find",
    "的", "了", "是", "和", "与", "在", "请", "帮", "查", "搜索", "一下", "最",
}


@dataclass
class Result:
    title: str
    url: str
    snippet: str
    source: str
    rank: int = 0
    score: float = 0.0


def strip_tags(value: str) -> str:
    return html.unescape(re.sub(r"<[^>]+>", " ", value or "")).strip()


def normalize_whitespace(value: str) -> str:
    return re.sub(r"\s+", " ", value).strip()


def normalize_url(url: str) -> str:
    try:
        parsed = urllib.parse.urlsplit(url)
    except ValueError:
        return url
    query = []
    for key, value in urllib.parse.parse_qsl(parsed.query, keep_blank_values=True):
        if not key.lower().startswith(TRACKING_PARAMS):
            query.append((key, value))
    path = parsed.path.rstrip("/") or "/"
    return urllib.parse.urlunsplit((parsed.scheme.lower(), parsed.netloc.lower(), path,
                                    urllib.parse.urlencode(query), ""))


def is_safe_public_url(url: str) -> bool:
    """只允许 http/https 且拒绝 localhost、内网、保留地址，防止 SSRF。"""
    try:
        parsed = urllib.parse.urlsplit(url)
    except ValueError:
        return False
    if parsed.scheme not in ("http", "https") or not parsed.hostname:
        return False
    host = parsed.hostname.lower()
    if host in ("localhost", "localhost.localdomain") or host.endswith(".local"):
        return False
    try:
        addresses = {info[4][0] for info in socket.getaddrinfo(host, None)}
    except socket.gaierror:
        return False
    for address in addresses:
        ip = ipaddress.ip_address(address)
        if ip.is_private or ip.is_loopback or ip.is_link_local or ip.is_reserved or ip.is_multicast:
            return False
    return True


def validate_query(query: str) -> str | None:
    if not query:
        return "查询词不能为空，用法：search.py \"关键词\" [--limit 5]"
    if len(query) > MAX_QUERY_CHARS:
        return f"查询词过长（{len(query)} > {MAX_QUERY_CHARS} 字符），请缩短后重试"
    if any(ord(ch) < 32 and ch not in "\t" for ch in query):
        return "查询词包含控制字符，请清理后重试"
    return None


def query_tokens(query: str) -> list[str]:
    tokens = [word.lower() for word in re.findall(r"[A-Za-z0-9_+.#-]{2,}", query)]
    cjk = re.findall(r"[\u4e00-\u9fff]", query)
    tokens.extend("".join(cjk[index:index + 2]) for index in range(max(0, len(cjk) - 1)))
    return [token for token in tokens if token and token not in STOPWORDS]


def relevance(query: str, tokens: list[str], result: Result) -> float:
    """在搜索引擎排序之上做轻量重排：源顺序是强先验，token 命中只做 tie-breaker。"""
    title = result.title.lower()
    snippet = result.snippet.lower()
    url = result.url.lower()
    score = max(0.0, 6.0 - result.rank * 0.45)
    for token in tokens:
        if token in title:
            score += 0.35
        if token in snippet:
            score += 0.2
        if token in url:
            score += 0.2
    phrase = normalize_whitespace(query).lower()
    if phrase and phrase in title:
        score += 0.8
    if phrase and phrase in snippet:
        score += 0.3
    if result.source == "bing":
        score += 0.3
    return round(score, 3)


def needs_backup(results: list[Result], query: str) -> bool:
    """质量门控：结果不足或 top3 覆盖太低时回退备份源。

    如果 top1 的域名本身命中了查询词（如 gitee.com ← "gitee"），视为品牌/站点直达，
    即使标题里缺少其余词也不回退，避免为了“覆盖率”把快路径拖慢。
    """
    if len(results) < 3:
        return True
    tokens = query_tokens(query)
    if not tokens:
        return False
    text = " ".join((item.title + " " + item.snippet + " " + item.url).lower() for item in results[:3])
    coverage = sum(1 for token in tokens if token in text) / len(tokens)
    if coverage >= 0.6:
        return False
    host = (urllib.parse.urlsplit(results[0].url).hostname or "").lower()
    return not any(token in host for token in tokens)


def _sniff_charset(content_type: str | None, raw: bytes) -> str:
    """从响应头或 HTML meta 中取 charset；取不到返回空串。"""
    if content_type:
        match = re.search(r"charset\s*=\s*[\"']?([\w.:-]+)", content_type, re.I)
        if match:
            return match.group(1).strip().lower()
    head = raw[:4096].decode("ascii", "ignore")
    match = re.search(r"<meta[^>]+charset\s*=\s*[\"']?([\w.:-]+)", head, re.I)
    return match.group(1).strip().lower() if match else ""


def _decode_strict(raw: bytes, charset: str) -> str | None:
    """严格解码；失败返回 None，交给下一种候选编码。"""
    codec = "gb18030" if charset in GB_ALIASES else charset
    try:
        text = raw.decode(codec)
    except (LookupError, UnicodeDecodeError):
        return None
    return text[1:] if text.startswith("\ufeff") else text


def _mojibake_score(text: str) -> float:
    """乱码字占比：正常的 UTF-8 中文页面几乎不会出现这些组合。"""
    if not text:
        return 0.0
    cjk = sum(1 for ch in text if "\u4e00" <= ch <= "\u9fff")
    if cjk < 8:
        return 0.0
    bad = sum(text.count(marker) for marker in MOJIBAKE_MARKERS)
    return bad / cjk


def decode_body(raw: bytes, content_type: str | None = None) -> str:
    """按 BOM / 响应头 / meta / 内容自动选择编码，任何非法字节都替换为 U+FFFD。

    重点处理两种真实故障：
    1. 响应头声明 gb2312，但正文其实是 UTF-8（Bing 等站点常见），直接按 GBK 解码会得到
       “锛/銆/鈥”这类整段乱码；此时用 UTF-8 严格解码并通过乱码字占比反向确认。
    2. 既没有响应头也没有 meta 的老站点，先试 UTF-8，再退回 gb18030，最后 UTF-8 replace。
    """
    if not raw:
        return ""
    if raw.startswith(b"\xef\xbb\xbf"):
        raw = raw[3:]

    declared = _sniff_charset(content_type, raw)
    if declared in GB_ALIASES:
        gb_text = _decode_strict(raw, "gb18030")
        utf8_text = _decode_strict(raw, "utf-8")
        if gb_text is None:
            text = utf8_text if utf8_text is not None else raw.decode("gb18030", errors="replace")
        elif utf8_text is not None and _mojibake_score(gb_text) >= 0.15 \
                and _mojibake_score(utf8_text) < _mojibake_score(gb_text):
            text = utf8_text
        else:
            text = gb_text
    elif declared.startswith("utf"):
        text = _decode_strict(raw, "utf-8")
        if text is None:
            # 响应头写 UTF-8、正文其实是 GBK 的站点同样存在，严格解码失败时按 GB18030 兜底。
            text = _decode_strict(raw, "gb18030")
        if text is None:
            text = raw.decode("utf-8", errors="replace")
    else:
        text = None
        if declared:
            text = _decode_strict(raw, declared)
        if text is None:
            text = _decode_strict(raw, "utf-8")
        if text is None:
            text = _decode_strict(raw, "gb18030")
        if text is None:
            text = raw.decode("utf-8", errors="replace")
    return text.lstrip("\ufeff")


def configure_utf8_stdio() -> None:
    """Windows 默认 stdout 是 cp936；强制 UTF-8，避免中文/emoji 被父进程按 UTF-8 读取时乱码。"""
    for stream in (sys.stdout, sys.stderr):
        try:
            if stream is not None and hasattr(stream, "reconfigure"):
                stream.reconfigure(encoding="utf-8", errors="replace")
        except (AttributeError, ValueError, OSError):
            pass


def fetch_text(url: str, timeout: float, headers: dict[str, str] | None = None) -> tuple[int, str]:
    request = urllib.request.Request(url, headers={
        "User-Agent": USER_AGENT,
        "Accept-Language": "zh-CN,zh;q=0.9,en;q=0.8",
        "Accept": "text/html,application/xhtml+xml,application/json;q=0.9,*/*;q=0.8",
        **(headers or {}),
    })
    with urllib.request.urlopen(request, timeout=max(0.5, timeout)) as response:
        raw = response.read(800_000)
        return response.status, decode_body(raw, response.headers.get("Content-Type"))


def parse_bing(page: str, source: str) -> list[Result]:
    results = []
    blocks = re.findall(r'<li class="b_algo".*?</li>', page, re.S)
    for rank, block in enumerate(blocks):
        match = re.search(r'<h2[^>]*>.*?<a[^>]*href="([^"]+)"[^>]*>(.*?)</a>', block, re.S)
        if not match:
            continue
        url = html.unescape(match.group(1))
        title = normalize_whitespace(strip_tags(match.group(2)))
        snippet_match = re.search(r'<p[^>]*>(.*?)</p>', block, re.S)
        snippet = normalize_whitespace(strip_tags(snippet_match.group(1))) if snippet_match else ""
        if not title or not url.startswith(("http://", "https://")):
            continue
        results.append(Result(title, url, snippet[:MAX_SNIPPET], source, rank))
    return results


def search_bing(host: str, query: str, limit: int, timeout: float) -> tuple[str, list[Result]]:
    url = host + "/search?" + urllib.parse.urlencode({
        "q": query, "setlang": "zh-Hans", "count": str(max(limit * 2, 10)), "first": "1",
    })
    status, page = fetch_text(url, timeout)
    if status != 200:
        raise RuntimeError(f"HTTP {status}")
    return host, parse_bing(page, "bing")


def search_github(query: str, limit: int, timeout: float) -> tuple[str, list[Result]]:
    url = GITHUB_API + "/search/repositories?" + urllib.parse.urlencode({
        "q": query, "per_page": str(max(limit, 5)), "sort": "stars",
    })
    status, body = fetch_text(url, timeout, {"Accept": "application/vnd.github+json"})
    if status != 200:
        raise RuntimeError(f"HTTP {status}")
    payload = json.loads(body)
    results = []
    for rank, item in enumerate(payload.get("items", [])):
        description = normalize_whitespace(item.get("description") or "")
        stars = item.get("stargazers_count") or 0
        snippet = f"{description}（★{stars}）" if description else f"★{stars}"
        results.append(Result(item.get("full_name") or "", item.get("html_url") or "",
                              snippet[:MAX_SNIPPET], "github", rank))
    return "github", results


def merge_results(groups: Iterable[list[Result]], query: str, limit: int) -> list[Result]:
    tokens = query_tokens(query)
    deduped: dict[str, Result] = {}
    for group in groups:
        for item in group:
            if not item.url:
                continue
            key = normalize_url(item.url)
            existing = deduped.get(key)
            if existing is None:
                item.url = key  # 输出去掉 utm 等跟踪参数，便于模型直接引用
                deduped[key] = item
            elif item.source == "github" and existing.source != "github":
                deduped[key] = item
            elif len(item.snippet) > len(existing.snippet):
                existing.snippet = item.snippet
    for item in deduped.values():
        item.score = relevance(query, tokens, item)
    return sorted(deduped.values(), key=lambda item: (-item.score, item.rank, item.title))[:limit]


def enrich_snippets(results: list[Result], deadline: float) -> None:
    """仅 --deep 时抓取前 2 条正文描述；受整体 deadline 约束，不拖慢默认路径。"""
    for item in results[:2]:
        remaining = deadline - time.monotonic()
        if remaining < 0.8 or not is_safe_public_url(item.url):
            return
        try:
            _, page = fetch_text(item.url, min(1.5, remaining))
        except (urllib.error.URLError, TimeoutError, OSError, ValueError):
            continue
        description = re.search(
            r'<meta[^>]+name=["\']description["\'][^>]+content=["\']([^"\']+)',
            page, re.I,
        )
        text = description.group(1) if description else ""
        if not text:
            paragraph = re.search(r"<p[^>]*>(.*?)</p>", page, re.S | re.I)
            text = strip_tags(paragraph.group(1)) if paragraph else ""
        if text:
            item.snippet = normalize_whitespace(html.unescape(text))[:MAX_SNIPPET]


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Fast web search (Bing primary/backup)")
    parser.add_argument("query", nargs="*", help="查询词；多个词会自动拼接")
    parser.add_argument("--limit", type=int, default=DEFAULT_LIMIT)
    parser.add_argument("--timeout", type=float, default=DEFAULT_TIMEOUT)
    parser.add_argument("--source", choices=("auto", "bing", "github"), default="auto")
    parser.add_argument("--deep", action="store_true", help="抓取前 2 条正文摘要（更慢）")
    args = parser.parse_args(argv)

    query = normalize_whitespace(" ".join(args.query))
    error = validate_query(query)
    if error:
        print(json.dumps({"query": query, "error": error}, ensure_ascii=False, separators=(",", ":")), flush=True)
        return 2

    limit = max(1, min(MAX_LIMIT, args.limit))
    timeout = max(2.0, min(8.0, args.timeout))
    started = time.monotonic()
    deadline = started + timeout
    lower_query = query.lower()
    technical = any(hint in lower_query for hint in TECH_HINTS)

    groups: list[list[Result]] = []
    sources: list[dict] = []
    errors: list[str] = []
    successful_sources = 0

    def run_source(label: str, func, *params) -> list[Result]:
        nonlocal successful_sources
        remaining = deadline - time.monotonic()
        if remaining <= 0.2:
            errors.append(f"{label}: 超出整体超时 {timeout:g}s")
            return []
        source_started = time.monotonic()
        try:
            name, items = func(*params, min(3.5, remaining))
            successful_sources += 1
            sources.append({
                "name": name, "http_status": 200,
                "elapsed_ms": round((time.monotonic() - source_started) * 1000),
                "count": len(items),
            })
            return items
        except Exception as exc:  # noqa: BLE001 - 单个源失败要降级到备份
            errors.append(f"{label}: {exc}")
            return []

    if args.source == "github":
        groups.append(run_source("github", search_github, query, limit))
    else:
        # 主备串行：cn.bing 通常最快；失败、空结果或 top3 查询词覆盖率不足时才回退国际站。
        # 质量门控保证“快”的同时，不会因为地区性结果噪声牺牲精准度。
        for host in BING_HOSTS:
            items = run_source(host, search_bing, host, query, limit)
            if not items:
                continue
            groups.append(items)
            preview = merge_results(groups, query, limit)
            if not needs_backup(preview, query):
                break
        if not groups and technical and args.source == "auto":
            # 技术查询在 Bing 空结果时补一次 GitHub，作为最后的备份源。
            groups.append(run_source("github", search_github, query, limit))

    results = merge_results(groups, query, limit)
    if args.deep and results:
        enrich_snippets(results, deadline)

    payload = {
        "query": query,
        "count": len(results),
        "elapsed_ms": round((time.monotonic() - started) * 1000),
        "sources": sources,
        "results": [
            {"title": item.title, "url": item.url, "snippet": item.snippet,
             "source": item.source, "score": item.score}
            for item in results
        ],
    }
    if errors:
        payload["warnings"] = errors[:3]
    if not results:
        payload["notice"] = "没有找到结果，请缩短或改写查询词；不要重复相同查询。"
        if successful_sources == 0:
            payload["error"] = "所有搜索源均失败：" + "；".join(errors[:2])
    print(json.dumps(payload, ensure_ascii=False, separators=(",", ":")), flush=True)
    if not results:
        return 2 if successful_sources == 0 else 3
    return 0


if __name__ == "__main__":
    configure_utf8_stdio()
    try:
        sys.exit(main())
    except KeyboardInterrupt:
        sys.exit(130)
