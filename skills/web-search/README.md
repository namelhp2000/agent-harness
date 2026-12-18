# web-search v2.3.0

面向智能体单次调用的快速联网搜索技能：标准库实现，cn.bing 主源 + 国际站备份，
默认 5 条、6 秒整体超时，输出去重排序后的紧凑 JSON。

## 为什么快

| 设计 | 效果 |
| --- | --- |
| 只调用一次、拿到 JSON 直接回答（SKILL.md 契约） | 避免模型反复试探/多轮工具调用 |
| cn.bing 主源、国际站仅失败回退 | 快路径单请求，通常 160–320 ms |
| 无重试、单请求 3.5s 上限、整体 6s 上限 | 最坏情况有界，不会挂住 |
| 只解析搜索结果块，不保存 HTML | 输出通常 < 4 KB |
| 去重 + 相关度排序 + top N | 模型无需再筛选，直接引用 |

## 用法

```bash
python3 scripts/search.py "OpenAI Agents SDK" --limit 5
python3 scripts/search.py "北京 天气预报" --limit 3 --timeout 5
python3 scripts/search.py "microsoft agent-framework" --source github
python3 scripts/search.py "python asyncio" --deep   # 可选：抓前 2 条正文描述
```

## 输出

`query / count / elapsed_ms / sources / results[title,url,snippet,source,score]`；
失败时 `error`，空结果时 `notice`，退出码 2/3。

## 测试

```bash
python3 -m unittest discover -s tests -v
```

## 安全

- 只允许 http/https；拒绝 localhost/内网/保留地址（SSRF）。
- 无 shell 拼接；查询长度 ≤200、无控制字符。
- 单次读取上限 800 KB，输出 snippet 截断 220 字符。
- 无第三方依赖；`requirements.txt` 为空说明。
