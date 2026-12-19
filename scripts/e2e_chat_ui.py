#!/usr/bin/env python3
"""对话页 UI 三轮验证（Playwright，真实浏览器渲染）。

覆盖用户要求的三轮：
  1) 功能主流程：发送、流式、思考、工具、审批、反问、附件、切换会话、滚动跟随、取消
  2) 边界：超长消息折叠、代码块复制、表格横向滚动、工具卡折叠、快速切换、390 窄屏、暗色
  3) 全量回归：历史回放、断流重试、spill 截断展示、RBAC、主题、分页、通知

用法（服务已启动）：
  python3 scripts/e2e_chat_ui.py --round 1            # mock 模型
  python3 scripts/e2e_chat_ui.py --round 2            # 需要返回代码块/表格的模型（stub 或真实模型）
  python3 scripts/e2e_chat_ui.py --round 3            # mock 模型（spill/重试依赖 mock 场景）
可选：--base http://127.0.0.1:5170 --shots docs/screenshots --headed

说明：真实模型密钥、第三方远程 MCP、OS 级沙箱不在本脚本范围；无法验证的项在 docs/test-report.md 中单列。
"""
from __future__ import annotations

import argparse
import base64
import json
import os
import sys
import urllib.request

from playwright.sync_api import sync_playwright

BASE = 'http://127.0.0.1:5170'
ADMIN = ('admin', 'Admin12345!')
SHOTS = 'docs/screenshots'
RESULTS: list[tuple[str, bool, str]] = []

TINY_PNG = base64.b64decode(
    'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=='
)


def check(case: str, name: str, ok: bool, detail: object = '') -> None:
    RESULTS.append((case, ok, str(detail)))
    print(('PASS ' if ok else 'FAIL ') + case + ' ' + name + (f' :: {detail}' if detail != '' else ''), flush=True)


def shot(page, name: str) -> None:
    if not SHOTS:
        return
    os.makedirs(SHOTS, exist_ok=True)
    try:
        page.screenshot(path=os.path.join(SHOTS, name))
    except Exception as exc:  # noqa: BLE001
        print('shot failed', name, exc)


def api(path: str, payload: dict | None = None, token: str | None = None, method: str | None = None):
    data = None if payload is None else json.dumps(payload).encode()
    request = urllib.request.Request(BASE + path, data=data, method=method or ('POST' if data else 'GET'))
    request.add_header('Content-Type', 'application/json')
    if token:
        request.add_header('Authorization', 'Bearer ' + token)
    with urllib.request.urlopen(request, timeout=30) as response:
        return json.loads(response.read() or b'{}')


def api_token(username: str, password: str) -> str:
    return api('/api/auth/login', {'username': username, 'password': password})['token']


def login(page, username: str = ADMIN[0], password: str = ADMIN[1]) -> None:
    page.goto(BASE + '/')
    page.fill('input[placeholder="用户名"]', username)
    page.fill('input[placeholder="密码"]', password)
    page.click('button[type="submit"]')
    page.wait_for_timeout(2200)


def open_chat(page) -> None:
    page.goto(BASE + '/#/chat')
    page.wait_for_selector('.chat-panel', timeout=20000)
    page.wait_for_timeout(600)


def wait_idle(page, timeout_ms: int = 40000) -> None:
    """等待本轮结束：运行指示消失、无审批弹窗、发送按钮恢复。"""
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
        page.wait_for_timeout(300)
        return


def new_session(page) -> None:
    page.click('button:has-text("新建会话")')
    page.wait_for_timeout(900)


def send(page, text: str, wait: bool = True) -> None:
    page.fill('.composer textarea', text)
    page.keyboard.press('Enter')
    if wait:
        wait_idle(page)


def collecting_errors(page) -> list[str]:
    errors: list[str] = []

    def on_console(message):
        if message.type == 'error':
            errors.append(message.text)

    page.on('console', on_console)
    page.on('pageerror', lambda exc: errors.append(str(exc)))
    return errors


def round_one(page) -> None:
    login(page)
    open_chat(page)
    new_session(page)
    send(page, '现在几点了')
    check('U01', '发送后出现用户消息与助手回复', page.locator('.msg.user').count() >= 1 and page.locator('.msg.assistant').count() >= 1)
    check('U02', '流式结束后正文非空', len(page.locator('.msg.assistant').last.inner_text().strip()) > 10)
    heads = page.locator('.tool-group-head')
    check('U03', '工具组收起态可见工具名与成功状态',
          heads.count() >= 1 and 'demo__get_current_time' in heads.last.inner_text() and '成功' in heads.last.inner_text(),
          heads.last.inner_text().replace('\n', ' ') if heads.count() else 'none')
    heads.last.click()
    page.wait_for_timeout(400)
    check('U04', '展开工具组后显示工具卡片', page.locator('.tool-group .tool-card').count() >= 1)

    page.fill('.composer textarea', '帮我写个文件')
    page.keyboard.press('Enter')
    page.wait_for_selector('.el-dialog:visible', timeout=20000)
    page.wait_for_timeout(500)
    allow = page.get_by_role('button', name='允许', exact=True)
    check('U05', '有副作用的工具触发审批弹窗', allow.count() == 1)
    shot(page, 'chat-ui-approval.png')
    allow.click()
    wait_idle(page)
    group = page.locator('.tool-group').last
    if group.count():
        group.locator('.tool-group-head').click()
        page.wait_for_timeout(400)
    check('U06', '允许后工具完成且未重复卡片',
          group.count() >= 1 and group.locator('.tool-card').count() == 1
          and '成功' in group.locator('.tool-group-head').inner_text(),
          group.locator('.tool-card').count() if group.count() else 'none')

    send(page, '这个任务信息不全，先问我')
    if page.locator('.elicit-card').count() == 0:
        page.wait_for_selector('.elicit-card', timeout=20000)
    check('U07', '反问卡片展示题目与选项', page.locator('.elicit-option').count() >= 2)
    shot(page, 'chat-ui-elicit.png')
    page.locator('.elicit-option').first.click()
    page.click('.elicit-card button:has-text("提交回答")')
    wait_idle(page)
    check('U08', '回答后继续本轮并结束', page.locator('.elicit-card').count() == 0 and page.locator('.msg.assistant').count() >= 3)

    path = '/tmp/chat-ui-tiny.png'
    with open(path, 'wb') as handle:
        handle.write(TINY_PNG)
    page.set_input_files('.file-picker', path)
    page.wait_for_timeout(600)
    check('U09', '附件进入待发送列表', page.locator('.image-chip').count() == 1)
    page.click('.composer button:has-text("发送")')
    wait_idle(page)
    check('U10', '发送后图片消息渲染', page.locator('.msg-images img').count() >= 1)

    before = page.locator('.session-item .session-title').first.inner_text()
    page.locator('.session-item').nth(1).click()
    page.wait_for_timeout(1500)
    after = page.locator('.chat-head-title').inner_text()
    check('U11', '切换会话后标题与历史更新', after != '' and page.locator('.msg').count() >= 2, f'{before[:12]} -> {after[:12]}')

    page.evaluate("() => { const el = document.querySelector('.chat-scroll'); el.scrollTop = 0; el.dispatchEvent(new Event('scroll')); }")
    page.wait_for_timeout(500)
    check('U12', '向上翻阅后出现回到底部按钮', page.locator('.jump-bottom').count() == 1)
    page.locator('.jump-bottom').click(force=True)
    page.wait_for_timeout(600)
    check('U13', '点击后恢复贴底并隐藏按钮', page.locator('.jump-bottom').count() == 0)

    # 取消：在反问挂起（可长时间等待）时点停止，验证终态提示与挂起卡片清理
    page.fill('.composer textarea', '多题澄清')
    page.keyboard.press('Enter')
    page.wait_for_selector('.elicit-card', timeout=20000)
    page.wait_for_timeout(300)
    page.locator('.composer button:has-text("停止")').click()
    wait_idle(page)
    check('U14', '取消有明确提示且终态为已取消',
          page.locator('.note:has-text("已请求停止本轮运行")').count() == 1
          and page.locator('.run-footer:has-text("已取消")').count() >= 1,
          page.locator('.note').last.inner_text()[:40] if page.locator('.note').count() else 'no note')
    check('U15', '取消后挂起的反问与审批卡片不残留',
          page.locator('.elicit-card').count() == 0 and page.locator('.el-dialog:visible').count() == 0)
    shot(page, 'chat-ui-main-flow.png')


def round_two(page) -> None:
    login(page)
    open_chat(page)
    new_session(page)
    long_text = '超长消息折叠验证。' * 260
    send(page, long_text)
    check('U20', '超长用户消息出现折叠入口', page.locator('.fold-toggle').count() >= 1)
    page.locator('.fold-toggle').first.click()
    page.wait_for_timeout(400)
    check('U21', '展开后按钮变为收起', '收起' in page.locator('.fold-toggle').first.inner_text())

    check('U22', '助手回复渲染代码块与复制按钮',
          page.locator('.code-block').count() >= 1 and page.locator('.code-copy').count() >= 1,
          page.locator('.code-block').count())
    if page.locator('.code-copy').count():
        page.locator('.code-copy').first.click()
        page.wait_for_timeout(400)
        check('U23', '代码块复制反馈', '已复制' in page.locator('.code-copy').first.inner_text())
    table = page.evaluate(
        "() => { const el = document.querySelector('.table-wrap'); return el ? [el.scrollWidth, el.clientWidth, el.querySelector('table').getBoundingClientRect().width] : null; }"
    )
    check('U24', '表格在容器内可横向滚动且不被裁切', bool(table) and table[2] >= 420, table)

    reasoning = page.locator('.reasoning-head')
    check('U25', '思考过程默认收起为轻量胶囊', reasoning.count() >= 1 and reasoning.first.get_attribute('aria-expanded') == 'false')
    reasoning.first.click()
    page.wait_for_timeout(400)
    check('U26', '展开后思考正文可见', page.locator('.reasoning-body').first.is_visible()
          and page.locator('.reasoning-head').first.get_attribute('aria-expanded') == 'true')
    shot(page, 'chat-ui-reasoning.png')

    errors = collecting_errors(page)
    for _ in range(5):
        page.locator('.session-item').nth(1).click()
        page.wait_for_timeout(350)
        page.locator('.session-item').nth(0).click()
        page.wait_for_timeout(350)
    check('U27', '快速切换会话无脚本错误', len(errors) == 0, errors[:2])

    # 暗色
    page.click('button[title^="主题"]')
    page.wait_for_timeout(300)
    page.click('.el-dropdown-menu__item:has-text("暗色")')
    page.wait_for_timeout(500)
    check('U28', '暗色主题生效', page.evaluate("() => document.documentElement.classList.contains('dark')"))
    shot(page, 'chat-ui-dark.png')

    # 390 窄屏
    page.set_viewport_size({'width': 390, 'height': 844})
    page.wait_for_timeout(800)
    metrics = page.evaluate("() => [document.documentElement.scrollWidth, window.innerWidth]")
    check('U29', '390 窄屏无横向溢出', metrics[0] <= metrics[1] + 1, metrics)
    check('U30', '窄屏会话抽屉可打开',
          page.locator('.session-toggle').count() == 1)
    page.locator('.session-toggle').click()
    page.wait_for_timeout(500)
    check('U31', '抽屉展示会话列表', page.locator('.sidebar.open').count() == 1)
    shot(page, 'chat-ui-mobile.png')
    page.set_viewport_size({'width': 1280, 'height': 900})


def round_three(page, args) -> None:
    login(page)
    token = api_token(*ADMIN)
    users = api('/api/admin/users?page=1&pageSize=5', token=token)
    check('U40', '用户分页接口返回 total/page/pageSize',
          users.get('page') == 1 and users.get('pageSize') == 5 and users.get('total', 0) >= 1, {k: users.get(k) for k in ('total', 'page', 'pageSize')})

    open_chat(page)
    new_session(page)
    send(page, 'U17 历史回放 现在几点了')
    page.reload()
    page.wait_for_selector('.chat-panel', timeout=20000)
    page.fill('.session-search input', 'U17')
    page.wait_for_timeout(800)
    page.locator('.session-item').first.click()
    page.wait_for_timeout(1500)
    check('U41', '刷新后按标题检索并回放历史（含工具组）',
          page.locator('.msg').count() >= 2 and page.locator('.tool-group').count() >= 1,
          page.locator('.msg').count())

    # 断流重试
    page.route('**/api/chat', lambda route: route.abort())
    page.fill('.composer textarea', '断流重试验证')
    page.keyboard.press('Enter')
    page.wait_for_selector('.note.error', timeout=15000)
    check('U42', '请求失败时展示错误提示与重试入口', page.locator('.note-retry').count() == 1)
    shot(page, 'chat-ui-retry.png')
    page.unroute('**/api/chat')
    page.click('.note-retry')
    wait_idle(page)
    check('U43', '重试后本轮成功', '（离线 Mock 模型）' in page.locator('.msg.assistant').last.inner_text(),
          page.locator('.msg.assistant').last.inner_text()[:24])

    # spill 截断展示
    workspace = args.workspace
    created: list[str] = []
    for index in range(320):
        path = os.path.join(workspace, f'ui-spill-{index:04d}-long-name-for-spill-threshold-and-truncation.txt')
        with open(path, 'w', encoding='utf-8') as handle:
            handle.write('x')
        created.append(path)
    try:
        send(page, '看看工作目录文件')
        heads = page.locator('.tool-group-head')
        if heads.count() and heads.last.get_attribute('aria-expanded') != 'true':
            heads.last.click()
            page.wait_for_timeout(500)
        check('U44', '超长工具结果展示“可读取”落盘标记', page.locator('.tool-spill').count() >= 1,
              {'groups': heads.count(), 'cards': page.locator('.tool-card').count(),
               'spill': page.locator('.tool-spill').count(), 'file': os.path.exists(created[0])})
        group = page.locator('.tool-group:has(.tool-spill)').first
        if group.count() and group.locator('.tool-group-head').get_attribute('aria-expanded') != 'true':
            group.locator('.tool-group-head').click()
            page.wait_for_timeout(400)
        card_head = group.locator('.tool-card:has(.tool-spill) .tool-head').first
        if card_head.count() and card_head.is_visible():
            card_head.click()
            page.wait_for_timeout(400)
        check('U45', '截断说明包含原始/保留字符数', page.locator('.tool-trunc-hint').count() >= 1,
              page.locator('.tool-trunc-hint').count())
        shot(page, 'chat-ui-spill.png')
    finally:
        for path in created:
            try:
                os.remove(path)
            except OSError:
                pass

    # RBAC：viewer 只读账号
    roles = api('/api/admin/roles', token=token)
    role_list = roles.get('roles') or roles if isinstance(roles, list) else roles.get('roles', [])
    viewer = next((role for role in role_list if role.get('name') == 'viewer'), None)
    if viewer:
        try:
            api('/api/admin/users', {
                'username': 'uiviewer', 'displayName': 'UI 观察员', 'password': 'Viewer12345!',
                'roleIds': [viewer['id']], 'mustChangePassword': False,
            }, token=token)
        except Exception:  # noqa: BLE001
            pass

    # 通知抽屉（admin）
    page.click('button[aria-label="打开通知"]')
    page.wait_for_timeout(800)
    check('U46', '通知抽屉可打开', page.locator('.notice-panel').count() == 1)
    shot(page, 'chat-ui-notice.png')
    page.keyboard.press('Escape')
    page.wait_for_timeout(400)

    # 主题切换
    page.click('button[title^="主题"]')
    page.wait_for_timeout(300)
    page.click('.el-dropdown-menu__item:has-text("亮色")')
    page.wait_for_timeout(400)
    light = page.evaluate("() => document.documentElement.classList.contains('dark')")
    page.click('button[title^="主题"]')
    page.wait_for_timeout(300)
    page.click('.el-dropdown-menu__item:has-text("暗色")')
    page.wait_for_timeout(400)
    dark = page.evaluate("() => document.documentElement.classList.contains('dark')")
    check('U47', '亮/暗主题切换生效', light is False and dark is True, {'lightDark': light, 'darkDark': dark})

    # RBAC：viewer 菜单不含用户管理，但保留对话
    if viewer:
        context = page.context.browser.new_context(viewport={'width': 1280, 'height': 900})
        viewer_page = context.new_page()
        login(viewer_page, 'uiviewer', 'Viewer12345!')
        body = viewer_page.inner_text('body')
        check('U48', 'viewer 无用户管理菜单但可进入对话',
              '用户管理' not in body and '对话工作台' in body, body[:60].replace('\n', ' '))
        viewer_page.goto(BASE + '/#/chat')
        viewer_page.wait_for_selector('.chat-panel', timeout=15000)
        check('U49', 'viewer 可打开对话页', viewer_page.locator('.composer textarea').count() == 1)
        context.close()


def main() -> int:
    global BASE, SHOTS
    parser = argparse.ArgumentParser()
    parser.add_argument('--round', type=int, required=True, choices=[1, 2, 3])
    parser.add_argument('--base', default=BASE)
    parser.add_argument('--shots', default=SHOTS)
    parser.add_argument('--workspace', default=os.path.abspath(os.path.join(os.path.dirname(__file__), '..', 'workspace')))
    parser.add_argument('--headed', action='store_true')
    args = parser.parse_args()
    BASE = args.base.rstrip('/')
    SHOTS = args.shots

    with sync_playwright() as playwright:
        browser = playwright.chromium.launch(headless=not args.headed)
        page = browser.new_page(viewport={'width': 1280, 'height': 900})
        try:
            {1: round_one, 2: round_two, 3: lambda p: round_three(p, args)}[args.round](page)
        finally:
            browser.close()

    total = len(RESULTS)
    passed = sum(1 for _, ok, _ in RESULTS if ok)
    print(f'\nSUMMARY round {args.round}: {passed}/{total} ({passed / total * 100:.1f}%)')
    return 0 if passed == total else 1


if __name__ == '__main__':
    sys.exit(main())
