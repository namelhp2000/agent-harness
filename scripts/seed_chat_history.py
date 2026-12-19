#!/usr/bin/env python3
"""向开发库注入超长历史会话，用于验证长历史渲染、窗口加载与滚动性能。

只写入 `ah_sessions` 的会话投影（PayloadJson），与正常保存的 payload 结构一致；
服务端读取时会话投影优先，因此不需要重放事件。

用法：
  python3 scripts/seed_chat_history.py --messages 520  --title "长历史 520"
  python3 scripts/seed_chat_history.py --messages 2100 --title "长历史 2100"
  python3 scripts/seed_chat_history.py --messages 520 --clean   # 删除同前缀的历史注入会话

输出：注入的 sessionId（供 e2e 脚本按标题检索）。
"""
from __future__ import annotations

import argparse
import json
import sqlite3
import sys
import uuid
from datetime import datetime, timedelta, timezone

CODE = '''```python
def quick_sort(items):
    if len(items) <= 1:
        return items
    pivot = items[len(items) // 2]
    left = [item for item in items if item < pivot]
    middle = [item for item in items if item == pivot]
    right = [item for item in items if item > pivot]
    return quick_sort(left) + middle + quick_sort(right)
```'''

TABLE = '''| 算法 | 平均 | 最坏 | 稳定 |
| --- | --- | --- | --- |
| 快速排序 | O(n log n) | O(n²) | 否 |
| 归并排序 | O(n log n) | O(n log n) | 是 |
| 堆排序 | O(n log n) | O(n log n) | 否 |'''


def assistant_text(turn: int) -> str:
    parts = [f'### 第 {turn} 轮结论', '', f'本轮对比了 {turn % 7 + 2} 种方案，主要差异集中在常数项与稳定性。']
    if turn % 7 == 0:
        parts += ['', TABLE]
    if turn % 10 == 0:
        parts += ['', '参考实现：', '', CODE]
    parts += ['', '- 数据规模越大，常数项差异越明显；', '- 稳定性需要额外空间换取；', '- 生产环境优先选内建实现。']
    return '\n'.join(parts)


def build_history(messages: int) -> list[dict]:
    history: list[dict] = []
    turn = 0
    while len(history) < messages:
        turn += 1
        history.append({
            'role': 'user',
            'authorName': None,
            'contents': [{'type': 'text', 'text': f'第 {turn} 轮：请对比排序算法并给出结论（长历史注入样本）。'}],
        })
        if turn % 3 == 0:
            call_id = f'call_seed_{turn}'
            failed = turn % 11 == 0
            history.append({
                'role': 'assistant',
                'authorName': None,
                'contents': [
                    {'type': 'reasoning', 'text': f'需要先确认第 {turn} 轮的输入规模，再决定对比维度。'},
                    {'type': 'functionCall', 'callId': call_id, 'name': 'demo__get_current_time',
                     'arguments': '{"timezone":"Asia/Shanghai"}'},
                ],
            })
            history.append({
                'role': 'tool',
                'authorName': None,
                'contents': [{
                    'type': 'functionResult', 'callId': call_id, 'name': 'demo__get_current_time',
                    'result': '工具执行失败：上游超时（注入样本，用于验证失败态）' if failed
                              else '2026-12-19 21:53:16 CST（Asia/Shanghai），Saturday',
                    'isError': failed,
                }],
            })
            history.append({
                'role': 'assistant',
                'authorName': None,
                'contents': [{'type': 'text', 'text': assistant_text(turn)}],
            })
        else:
            history.append({
                'role': 'assistant',
                'authorName': None,
                'contents': [{'type': 'text', 'text': assistant_text(turn)}],
            })
    return history[:messages]


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument('--db', default='/tmp/ui-visual.db')
    parser.add_argument('--messages', type=int, default=520)
    parser.add_argument('--session-id', default=None)
    parser.add_argument('--title', default=None)
    parser.add_argument('--owner', default='admin', help='会话归属用户名；留空则不限')
    parser.add_argument('--clean', action='store_true', help='只删除标题以“长历史注入”开头的会话')
    args = parser.parse_args()

    session_id = args.session_id or uuid.uuid4().hex[:12]
    title = args.title or f'长历史注入 {args.messages} 条'
    now = datetime.now(timezone.utc)

    connection = sqlite3.connect(args.db)
    try:
        if args.clean:
            rows = connection.execute(
                "select SessionId from ah_sessions where Title like '长历史注入%' or Title like '长历史 %'").fetchall()
            for (sid,) in rows:
                connection.execute('delete from ah_sessions where SessionId = ?', (sid,))
                connection.execute('delete from ah_session_events where SessionId = ?', (sid,))
                connection.execute('delete from ah_session_snapshots where SessionId = ?', (sid,))
            connection.commit()
            print(f'cleaned {len(rows)} sessions')
            return 0

        owner_id = None
        if args.owner:
            row = connection.execute('select Id from ah_users where Username = ?', (args.owner,)).fetchone()
            owner_id = row[0] if row else None

        history = build_history(args.messages)
        payload = {
            'schemaVersion': 1,
            'sessionId': session_id,
            'createdAt': (now - timedelta(days=2)).isoformat(),
            'updatedAt': now.isoformat(),
            'history': history,
            'stateBag': {
                'web_title': title,
                **({'web_owner': owner_id} if owner_id else {}),
            },
        }
        text_chars = sum(len(json.dumps(message, ensure_ascii=False)) for message in history)
        connection.execute(
            'insert or replace into ah_sessions'
            '(SessionId, Title, MessageCount, TokenEstimate, CreatedAt, UpdatedAt, OwnerUserId, PayloadJson)'
            ' values (?,?,?,?,?,?,?,?)',
            (
                session_id, title, len(history), max(1, text_chars // 3),
                now.replace(tzinfo=None), now.replace(tzinfo=None), owner_id,
                json.dumps(payload, ensure_ascii=False),
            ),
        )
        connection.commit()
        print(json.dumps({'sessionId': session_id, 'messages': len(history), 'title': title,
                          'payloadBytes': len(json.dumps(payload, ensure_ascii=False))}, ensure_ascii=False))
        return 0
    finally:
        connection.close()


if __name__ == '__main__':
    sys.exit(main())
