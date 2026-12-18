---
name: web-search
description: 一次调用完成联网搜索，返回去重排序后的标题/链接/摘要。需要最新信息、事实核查或资料检索时使用；拿到 JSON 后直接回答，不要重复调用。
license: MIT
metadata:
  version: "2.3.0"
  language: python
  entry: scripts/search.py
---

# 联网搜索（Web Search v2.3）

## 性能契约（重要）

1. **只调用一次** `run_skill_script`，脚本内部会并发查询 Bing 主备源，默认 6 秒内返回。
2. 拿到 JSON 后**直接基于 `results` 回答**，不要再次搜索、不要逐条试参数。
3. 结果已按相关度去重排序，引用前 3 条即可；确需更多时才加 `--limit`（最大 8）。
4. 只有出现 `error` 时最多重试 1 次，并收紧查询词；不要循环重试。
5. 脚本返回的是搜索页摘要，不是模型记忆；引用链接前可打开原文核对。

## 调用示例

- `"OpenAI Agents SDK"`：默认 5 条、6 秒超时。
- `"北京 天气预报" --limit 3`：只要 3 条。
- `"microsoft agent-framework github" --timeout 5`：收紧整体超时。
- `"python asyncio" --source github`：只查 GitHub（技术类查询，避免网页噪声）。

## 输出

```json
{
  "query": "OpenAI Agents SDK",
  "count": 5,
  "elapsed_ms": 412,
  "sources": [{"name": "bing", "http_status": 200, "elapsed_ms": 260, "count": 8}],
  "results": [
    {"title": "...", "url": "https://...", "snippet": "...", "source": "bing", "score": 3.2}
  ]
}
```

- `count=0` 时退出码 3，并带 `notice`；网络全部失败退出码 2，并带 `error`。
- 查询为空、超长（>200 字符）或含控制字符时直接返回可读错误，不发起网络请求。
- 无第三方依赖；只允许 http/https，拒绝本机与内网地址。
