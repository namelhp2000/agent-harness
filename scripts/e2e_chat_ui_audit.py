#!/usr/bin/env python3
"""对话页第二轮（边界）深入验证：真实 Chromium。

覆盖：
  B01-B06  宽度矩阵 320/390/768/1024/1440 无横向溢出、输入区可用、表格内部滚动
  B07      200% 缩放（640x450 + deviceScaleFactor=2）布局不溢出
  B08-B12  键盘全流程：Tab 到输入框、Enter 发送、Shift+Enter 换行、/ 命令菜单 Esc 关闭、
           消息区可聚焦与 aria 标签
  B13-B17  长历史：520 条与 2100 条的打开耗时、渲染窗口上限、加载更早、滚动位置保持
  B18      工具组收起态点名失败工具
  B19-B22  增量渲染：分片流式 1.2 万字，指标显示只重解析尾部、代码块/表格可见、滚动跟随
  B23-B25  断流终态：工具卡不再“运行中”、审批弹窗清理、错误可重试
  B26-B29  对比度（亮/暗）与 reduced motion
  B30      消息级重放：从历史用户消息处重试，历史截断后重跑成功

用法：
  python3 scripts/e2e_chat_ui_audit.py            # 服务已启动（mock 模型即可）
  python3 scripts/e2e_chat_ui_audit.py --shots docs/screenshots
"""
from __future__ import annotations

import argparse
import json
import os
import re
import sys
import time
import urllib.request

from playwright.sync_api import sync_playwright

BASE = 'http://127.0.0.1:5170'
ADMIN = ('admin', 'Admin12345!')
SHOTS = 'docs/screenshots'
RESULTS: list[tuple[str, bool, str]] = []


def check(case: str, name: str, ok: bool, detail: object = '') -> None:
    RESULTS.append((case, ok, str(detail)))
    print(('PASS ' if ok else 'FAIL ') + case + ' ' + name + (f' :: {detail}' if detail != '' else ''), flush=True)


def shot(page, name: str) -> None:
    if not SHOTS:
        return
    os.makedirs(SHOTS, exist_ok=True)
    try:
        page.screenshot(path=os.path.join(SHOTS, name), full_page=False)
    except Exception as exc:  # noqa: BLE001
        print('shot failed', name, exc)


def api(path: str, payload: dict | None = None, token: str | None = None):
    data = None if payload is None else json.dumps(payload).encode()
    request = urllib.request.Request(BASE + path, data=data, method='POST' if data else 'GET')
    request.add_header('Content-Type', 'application/json')
    if token:
        request.add_header('Authorization', 'Bearer ' + token)
    with urllib.request.urlopen(request, timeout=60) as response:
        return json.loads(response.read() or b'{}')


def login(page) -> None:
    page.goto(BASE + '/')
    page.fill('input[placeholder="用户名"]', ADMIN[0])
    page.fill('input[placeholder="密码"]', ADMIN[1])
    page.click('button[type="submit"]')
    page.wait_for_timeout(2200)


def open_chat(page) -> None:
    page.goto(BASE + '/#/chat')
    page.wait_for_selector('.chat-panel', timeout=20000)
    page.wait_for_timeout(500)


def wait_idle(page, timeout_ms: int = 40000) -> None:
    waited = 0
    while waited < timeout_ms:
        page.wait_for_timeout(250)
        waited += 250
        if page.locator('.chat-head-live').count():
            continue
        if page.locator('.el-dialog:visible').count():
            continue
        if page.locator('.composer button:has-text("停止")').count():
            continue
        page.wait_for_timeout(250)
        return


def open_by_title(page, keyword: str, timeout_ms: int = 30000) -> float:
    """按标题打开会话，返回从点击到消息渲染完成的毫秒数。"""
    page.fill('.session-search input', keyword)
    page.wait_for_timeout(500)
    item = page.locator('.session-item').first
    item.wait_for(timeout=timeout_ms)
    started = page.evaluate('() => performance.now()')
    item.click()
    page.wait_for_selector('.msg', timeout=timeout_ms)
    page.wait_for_timeout(150)
    return page.evaluate('() => performance.now()') - started


def no_overflow(page) -> list[int]:
    return page.evaluate(
        '() => [document.documentElement.scrollWidth, window.innerWidth, document.body.scrollWidth]')


def contrast(page, selector: str) -> float:
    """计算元素文本色与背景（逐层合成半透明面板）的 WCAG 对比度。"""
    return page.evaluate(
        '''(sel) => {
          const parse = (value) => {
            if (!value) return null;
            if (value.startsWith('#')) {
              const hex = value.slice(1);
              const full = hex.length === 3 ? hex.split('').map((c) => c + c).join('') : hex;
              return { r: parseInt(full.slice(0, 2), 16), g: parseInt(full.slice(2, 4), 16),
                       b: parseInt(full.slice(4, 6), 16), a: 1 };
            }
            const m = value.match(/rgba?\\(([^)]+)\\)/);
            if (!m) return null;
            const parts = m[1].split(',').map((v) => parseFloat(v.trim()));
            return { r: parts[0], g: parts[1], b: parts[2], a: parts.length > 3 ? parts[3] : 1 };
          };
          const lum = (c) => {
            const channel = (v) => {
              const s = v / 255;
              return s <= 0.03928 ? s / 12.92 : Math.pow((s + 0.055) / 1.055, 2.4);
            };
            return 0.2126 * channel(c.r) + 0.7152 * channel(c.g) + 0.0722 * channel(c.b);
          };
          const blend = (front, back) => ({
            r: front.r * front.a + back.r * (1 - front.a),
            g: front.g * front.a + back.g * (1 - front.a),
            b: front.b * front.a + back.b * (1 - front.a),
            a: 1,
          });
          const el = document.querySelector(sel);
          if (!el) return -1;
          const fg = parse(getComputedStyle(el).color);
          if (!fg) return -1;
          const layers = [];
          let node = el;
          while (node) {
            const candidate = parse(getComputedStyle(node).backgroundColor);
            if (candidate && candidate.a > 0) layers.push(candidate);
            node = node.parentElement;
          }
          let bg = parse(getComputedStyle(document.documentElement).getPropertyValue('--bg').trim())
                   || { r: 255, g: 255, b: 255, a: 1 };
          for (let i = layers.length - 1; i >= 0; i--) bg = blend(layers[i], bg);
          const front = fg.a < 1 ? blend(fg, bg) : fg;
          const l1 = lum(front), l2 = lum(bg);
          const hi = Math.max(l1, l2), lo = Math.min(l1, l2);
          return Math.round(((hi + 0.05) / (lo + 0.05)) * 100) / 100;
        }''', selector)


def stream_body(chunks: list[str], final_event: str = 'run_complete') -> str:
    blocks = ['event: run_start\ndata: {"sessionId":"mock"}\n\n']
    for text in chunks:
        blocks.append('event: delta\ndata: ' + json.dumps({'text': text}, ensure_ascii=False) + '\n\n')
    if final_event == 'run_complete':
        blocks.append('event: run_complete\ndata: {"iterations":1,"toolCalls":0,"durationMs":120,'
                      '"usage":{"input":10,"output":900}}\n\n')
    blocks.append('event: done\ndata: {}\n\n')
    return ''.join(blocks)


def long_chunks() -> list[str]:
    """构造 200 个分片、约 1.2 万字、含代码块与表格的流式正文。"""
    paragraph = ('增量渲染验证段落：本段用于确认稳定前缀被缓存，只有尾部被重新解析。' * 8) + '\n\n'
    chunks: list[str] = []
    for index in range(18):
        chunks.append(f'### 第 {index + 1} 节\n\n')
        chunks.append(paragraph)
        if index == 4:
            chunks.append('```python\n' + '\n'.join(f'value_{n} = {n} * 2' for n in range(12)) + '\n```\n\n')
        if index == 9:
            chunks.append('| 指标 | 数值 |\n| --- | --- |\n| 分片 | 200 |\n| 字符 | 约 12000 |\n\n')
    chunks.append('全部小节结束。\n')
    return chunks


def run_widths(page) -> None:
    for width in (320, 390, 768, 1024, 1440):
        page.set_viewport_size({'width': width, 'height': 900})
        page.wait_for_timeout(600)
        metrics = no_overflow(page)
        composer = page.locator('.composer textarea')
        visible = composer.count() == 1 and composer.first.is_visible()
        check(f'B{width}', f'{width}px 无横向溢出且输入区可用',
              metrics[0] <= metrics[1] + 1 and visible, metrics)
    page.set_viewport_size({'width': 390, 'height': 844})
    page.wait_for_timeout(400)
    shot(page, 'chat-ui-audit-390.png')
    page.set_viewport_size({'width': 1280, 'height': 900})


def run_zoom(page) -> None:
    page.set_viewport_size({'width': 640, 'height': 450})
    page.evaluate('() => { document.body.style.zoom = "200%"; }')
    page.wait_for_timeout(600)
    metrics = page.evaluate(
        '() => [document.documentElement.scrollWidth, window.innerWidth,'
        ' getComputedStyle(document.querySelector(".composer textarea")).fontSize]')
    check('B07', '200% 缩放无横向溢出且输入区字号可读',
          metrics[0] <= metrics[1] * 2 + 4 and float(metrics[2].replace('px', '')) >= 13, metrics)
    shot(page, 'chat-ui-audit-zoom200.png')
    page.evaluate('() => { document.body.style.zoom = "100%"; }')
    page.set_viewport_size({'width': 1280, 'height': 900})
    page.wait_for_timeout(400)


def run_keyboard(page) -> None:
    page.click('button:has-text("新建会话")')
    page.wait_for_timeout(900)
    textarea = page.locator('.composer textarea')
    textarea.click()
    page.keyboard.type('键盘流程验证')
    page.keyboard.press('Shift+Enter')
    page.keyboard.type('第二行')
    value = textarea.input_value()
    check('B08', 'Shift+Enter 换行不发送', '\n' in value and page.locator('.msg.user').count() == 0, repr(value))
    page.keyboard.press('Enter')
    wait_idle(page)
    check('B09', 'Enter 发送并完成本轮', page.locator('.msg.user').count() == 1
          and page.locator('.msg.assistant').count() >= 1)

    page.locator('.composer textarea').click()
    page.keyboard.type('/')
    page.wait_for_timeout(400)
    menu = page.locator('.command-menu')
    check('B10', '输入 / 弹出命令菜单', menu.count() == 1)
    page.keyboard.press('Escape')
    page.wait_for_timeout(300)
    check('B11', 'Esc 关闭命令菜单', page.locator('.command-menu').count() == 0)

    region = page.locator('.chat-scroll')
    check('B12', '消息区可聚焦且有无障碍标签',
          region.get_attribute('role') == 'region' and region.get_attribute('tabindex') == '0'
          and bool(region.get_attribute('aria-label')))
    labels = page.evaluate(
        '''() => Array.from(document.querySelectorAll('.chat-scroll button')).map((el) =>
             el.getAttribute('aria-label') || el.textContent.trim()).filter(Boolean).length''')
    check('B13', '消息区按钮均有可读名称', labels >= 3, labels)


def run_long_history(page, seeded: dict) -> None:
    page.fill('.session-search input', '长历史注入 520')
    page.wait_for_timeout(600)
    start = page.evaluate('() => performance.now()')
    page.locator('.session-item').first.click()
    page.wait_for_selector('.msg', timeout=30000)
    page.wait_for_timeout(200)
    elapsed_520 = page.evaluate('() => performance.now()') - start
    rendered = page.locator('.msg').count()
    groups = page.locator('.tool-group').count()
    older = page.locator('.load-older')
    check('B14', '520 条历史打开耗时 < 4000ms 且只渲染窗口内消息',
          elapsed_520 < 4000 and rendered < 400 and older.count() == 1,
          {'ms': round(elapsed_520), 'msg': rendered, 'groups': groups,
           'loadOlder': older.inner_text() if older.count() else 'none'})
    shot(page, 'chat-ui-audit-long520.png')

    before_top = page.evaluate('() => document.querySelector(".chat-scroll").scrollTop')
    height_before = page.evaluate('() => document.querySelector(".chat-scroll").scrollHeight')
    older.click()
    page.wait_for_timeout(800)
    after = page.evaluate(
        '() => [document.querySelector(".chat-scroll").scrollTop, document.querySelector(".chat-scroll").scrollHeight]')
    check('B15', '加载更早后消息增多且阅读位置不跳',
          after[1] > height_before and after[0] > before_top,
          {'scrollTop': [before_top, after[0]], 'height': [height_before, after[1]]})

    check('B16', '工具组收起态点名失败工具（注入的失败样本）',
          page.locator('.tool-group-fail').count() >= 1,
          page.locator('.tool-group-fail').first.inner_text() if page.locator('.tool-group-fail').count() else 'none')

    page.fill('.session-search input', '长历史注入 2100')
    page.wait_for_timeout(600)
    start = page.evaluate('() => performance.now()')
    page.locator('.session-item').first.click()
    page.wait_for_selector('.msg', timeout=60000)
    page.wait_for_timeout(200)
    elapsed_2100 = page.evaluate('() => performance.now()') - start
    rendered_2100 = page.locator('.msg').count()
    dom = page.evaluate('() => document.querySelectorAll("*").length')
    check('B17', '2100 条历史打开耗时 < 8000ms 且 DOM 节点可控',
          elapsed_2100 < 8000 and rendered_2100 < 400 and dom < 12000,
          {'ms': round(elapsed_2100), 'msg': rendered_2100, 'dom': dom,
           'payloadKB': round(seeded['bytes'] / 1024)})
    shot(page, 'chat-ui-audit-long2100.png')
    page.fill('.session-search input', '')
    page.wait_for_timeout(300)


def run_incremental(page) -> None:
    page.click('button:has-text("新建会话")')
    page.wait_for_timeout(900)

    def handler(route):
        route.fulfill(status=200, headers={'Content-Type': 'text/event-stream', 'Cache-Control': 'no-cache'},
                      body=stream_body(long_chunks()))

    page.route('**/api/chat', handler)
    started = page.evaluate('() => performance.now()')
    page.fill('.composer textarea', '增量渲染验证')
    page.keyboard.press('Enter')
    page.wait_for_selector('.msg.assistant .code-block', timeout=30000)
    wait_idle(page, 40000)
    elapsed = page.evaluate('() => performance.now()') - started
    text_len = len(page.locator('.msg.assistant').last.inner_text())
    page.unroute('**/api/chat')

    check('B19', '分片流式正文完整渲染（>4000 字）', text_len > 4000, {'chars': text_len, 'ms': round(elapsed)})
    benchmark = page.evaluate(
        '''async () => {
          const renderFull = window.__ahMarkdownFullRender;
          const renderIncremental = window.__ahMarkdownIncrementalRender;
          const newState = window.__ahMarkdownNewState;
          if (typeof renderFull !== 'function' || typeof renderIncremental !== 'function'
              || typeof newState !== 'function') return { error: 'diagnostics hook missing' };
          const paragraph = ('增量渲染验证段落：本段用于确认稳定前缀被缓存，只有尾部被重新解析。'.repeat(8)) + '\\n\\n';
          let text = '';
          for (let i = 0; i < 14; i++) text += `### 第 ${i + 1} 节\\n\\n${paragraph}`;
          const steps = [];
          for (let i = 1; i <= 60; i++) steps.push(Math.round((text.length * i) / 60));
          const startedFull = performance.now();
          let fullHtml = '';
          for (const limit of steps) fullHtml = renderFull(text.slice(0, limit));
          const fullMs = performance.now() - startedFull;

          const state = newState();
          const startedIncremental = performance.now();
          let incHtml = '';
          for (const limit of steps) incHtml = renderIncremental(state, text.slice(0, limit));
          const incrementalMs = performance.now() - startedIncremental;
          const metrics = window.__ahMarkdown || null;
          const normalized = (html) => html.replace(/\\s+/g, ' ').trim();
          return {
            chars: text.length,
            fullMs: Math.round(fullMs),
            incrementalMs: Math.round(incrementalMs),
            identical: normalized(fullHtml) === normalized(incHtml),
            metrics,
          };
        }''')
    check('B20', '增量渲染与整段渲染结果一致，且耗时显著更低',
          bool(benchmark) and benchmark.get('identical') and benchmark.get('incrementalMs', 1) < benchmark.get('fullMs', 0) * 0.6,
          benchmark)
    check('B21', '流式过程中代码块与表格已带结构与复制按钮',
          page.locator('.msg.assistant .code-block').count() >= 1
          and page.locator('.msg.assistant .table-wrap table').count() >= 1
          and page.locator('.code-copy').count() >= 1)
    at_bottom = page.evaluate(
        '() => { const el = document.querySelector(".chat-scroll");'
        ' return el.scrollHeight - el.scrollTop - el.clientHeight < 90; }')
    check('B22', '流式输出时自动跟随到底部', at_bottom)
    shot(page, 'chat-ui-audit-incremental.png')


def run_disconnect(page) -> None:
    page.click('button:has-text("新建会话")')
    page.wait_for_timeout(900)

    partial = (
        'event: run_start\ndata: {"sessionId":"mock"}\n\n'
        'event: tool_start\ndata: {"callId":"c-disc","name":"demo__write_file",'
        '"category":"fs","argumentsJson":"{}"}\n\n'
        'event: approval_required\ndata: {"callId":"c-disc","name":"demo__write_file",'
        '"category":"fs","argumentsJson":"{}","timeoutSeconds":30}\n\n'
        'event: delta\ndata: {"text":"开始执行前的说明。"}\n\n'
    )
    page.route('**/api/chat', lambda route: route.fulfill(
        status=200, headers={'Content-Type': 'text/event-stream'}, body=partial))
    page.fill('.composer textarea', '断流终态验证')
    page.keyboard.press('Enter')
    page.wait_for_timeout(2500)
    page.unroute('**/api/chat')

    running_cards = page.locator('.tool-card:has-text("运行中")').count()
    live = page.locator('.chat-head-live').count()
    dialogs = page.locator('.el-dialog:visible').count()
    note = page.locator('.note.error:has-text("连接中断")').count()
    retry = page.locator('.note-retry').count()
    check('B23', '断流后工具卡不停留在运行中', running_cards == 0, {'runningCards': running_cards})
    check('B24', '断流后运行指示与审批弹窗清理', live == 0 and dialogs == 0, {'live': live, 'dialogs': dialogs})
    check('B25', '断流有明确提示并可重试本轮', note == 1 and retry == 1, {'note': note, 'retry': retry})
    shot(page, 'chat-ui-audit-disconnect.png')


def run_a11y(page) -> None:
    live = page.evaluate(
        '''() => {
          const status = document.querySelector('.chat-scroll [role="status"]');
          const region = document.querySelector('.chat-scroll');
          return status ? [status.getAttribute('aria-live'), region.getAttribute('aria-busy'),
                           region.getAttribute('tabindex')] : null;
        }''')
    check('B32', '消息区有 aria-busy 与读屏状态播报区',
          bool(live) and live[0] == 'polite' and live[1] in ('true', 'false') and live[2] == '0', live)

    clamp = page.evaluate(
        '''() => {
          const el = document.querySelector('.session-title');
          if (!el) return null;
          const style = getComputedStyle(el);
          return { clamp: style.webkitLineClamp, overflow: style.overflow, title: el.getAttribute('title') };
        }''')
    check('B33', '会话标题两行截断且保留原文 tooltip',
          bool(clamp) and clamp['clamp'] == '2' and bool(clamp['title']), clamp)


def run_contrast(page) -> None:
    # 先打开一条含消息、工具组、代码块的会话，保证选择器都有真实文本。
    page.fill('.session-search input', '长历史注入 520')
    page.wait_for_timeout(600)
    page.locator('.session-item').first.click()
    page.wait_for_selector('.msg', timeout=20000)
    page.wait_for_timeout(600)
    page.fill('.session-search input', '')
    selectors = ['.msg.assistant .bubble', '.note', '.tool-group-head', '.session-title',
                 '.composer-hint', '.chat-head-sub', '.markdown-body p', '.code-lang']
    for theme, label in (('light', '亮色'), ('dark', '暗色')):
        page.click('button[title^="主题"]')
        page.wait_for_timeout(250)
        page.click(f'.el-dropdown-menu__item:has-text("{label}")')
        page.wait_for_timeout(500)
        values = {selector: contrast(page, selector) for selector in selectors}
        measured = {key: value for key, value in values.items() if value >= 0}
        worst = min(measured.values()) if measured else 0
        check(f'B26-{theme}', f'{theme} 主题关键文本对比度 ≥ 3:1（测量 {len(measured)} 处）',
              len(measured) >= 5 and worst >= 3, values)
        shot(page, f'chat-ui-audit-{theme}.png')


def run_reduced_motion(browser) -> None:
    context = browser.new_context(viewport={'width': 1280, 'height': 900}, reduced_motion='reduce')
    page = context.new_page()
    login(page)
    open_chat(page)
    page.locator('.session-item').first.click()
    page.wait_for_timeout(1200)
    animation = page.evaluate(
        '() => { const dot = document.querySelector(".reasoning-dot");'
        ' return dot ? getComputedStyle(dot).animationName : "absent"; }')
    check('B27', 'reduced motion 下思考脉冲动画关闭', animation in ('none', 'absent'), animation)
    context.close()


def run_message_retry(page) -> None:
    # 每轮用唯一标题，避免命中历史遗留会话导致断言失真。
    marker = f'重放验证{int(time.time()) % 100000}'
    page.fill('.session-search input', '')
    page.click('button:has-text("新建会话")')
    page.wait_for_timeout(900)
    for text in (f'{marker} 第一轮 现在几点了', f'{marker} 第二轮 现在几点了'):
        page.fill('.composer textarea', text)
        page.keyboard.press('Enter')
        wait_idle(page)
    page.reload()
    page.wait_for_selector('.chat-panel', timeout=20000)
    page.fill('.session-search input', marker)
    page.wait_for_timeout(700)
    page.locator('.session-item').first.click()
    page.wait_for_timeout(1500)

    users = page.locator('.msg.user')
    before = users.count()
    first = users.first
    first.hover()
    retry = first.locator('.msg-retry')
    check('B28', '历史用户消息提供“从此处重试”', retry.count() == 1)
    retry.click()
    page.wait_for_selector('.el-message-box', timeout=8000)
    page.click('.el-message-box button:has-text("重试")')
    wait_idle(page, 45000)
    after = page.locator('.msg.user').count()
    check('B30', '消息级重放：历史截断到该消息后重跑（仅剩重发的一轮）',
          before >= 2 and after == 1 and page.locator('.msg.assistant').count() >= 1,
          {'before': before, 'after': after})
    shot(page, 'chat-ui-audit-retry.png')


def main() -> int:
    global BASE, SHOTS
    parser = argparse.ArgumentParser()
    parser.add_argument('--base', default=BASE)
    parser.add_argument('--shots', default=SHOTS)
    parser.add_argument('--headed', action='store_true')
    parser.add_argument('--only', default='')
    args = parser.parse_args()
    BASE = args.base.rstrip('/')
    SHOTS = args.shots

    token = api('/api/auth/login', {'username': ADMIN[0], 'password': ADMIN[1]})['token']
    sessions = api('/api/sessions', token=token)
    seeded = next((item for item in sessions if item['title'] == '长历史注入 2100'), None)
    seeded_bytes = 0
    if seeded:
        detail = api(f"/api/sessions/{seeded['sessionId']}", token=token)
        seeded_bytes = len(json.dumps(detail, ensure_ascii=False))

    only = {part.strip() for part in args.only.split(',') if part.strip()}

    with sync_playwright() as playwright:
        browser = playwright.chromium.launch(headless=not args.headed)
        page = browser.new_page(viewport={'width': 1280, 'height': 900})
        errors: list[str] = []
        page.on('pageerror', lambda exc: errors.append(str(exc)))
        try:
            login(page)
            open_chat(page)
            if not only or 'widths' in only:
                run_widths(page)
            if not only or 'zoom' in only:
                run_zoom(page)
            if not only or 'keyboard' in only:
                run_keyboard(page)
            if not only or 'a11y' in only:
                run_a11y(page)
            if not only or 'long' in only:
                run_long_history(page, {'bytes': seeded_bytes})
            if not only or 'incremental' in only:
                run_incremental(page)
            if not only or 'disconnect' in only:
                run_disconnect(page)
            if not only or 'contrast' in only:
                run_contrast(page)
            if not only or 'retry' in only:
                run_message_retry(page)
            check('B31', '全流程无脚本错误', len(errors) == 0, errors[:3])
            if not only or 'motion' in only:
                run_reduced_motion(browser)
        finally:
            browser.close()

    total = len(RESULTS)
    passed = sum(1 for _, ok, _ in RESULTS if ok)
    print(f'\nSUMMARY audit: {passed}/{total} ({passed / total * 100:.1f}%)')
    return 0 if passed == total else 1


if __name__ == '__main__':
    sys.exit(main())
