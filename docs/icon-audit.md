# 全站图标审计与菜单图标选择器

本文件记录「系统管理 → 菜单管理 → 编辑菜单 → 图标」这个字段的修复过程，以及顺带完成的全站图标一致性审计。
所有结论均来自真实浏览器（Playwright + Chromium）与真实 HTTP 后端，验证脚本见 `scripts/e2e_icons_rounds.py`。

## 1. 目标与根因

截图红框指向编辑菜单弹窗中的「图标」行（当前值 `Grid`）。修复前的实现是：

```html
<el-input v-model="form.icon" placeholder="Element Plus 图标名，如 Setting">
  <template #append>
    <el-select v-model="form.icon" style="width: 130px" clearable>…14 个纯文字选项…</el-select>
  </template>
</el-input>
```

四个问题叠加，导致这一行既不好用也改不动：

1. **没有图形预览**：只显示图标名，管理员无法判断 `Grid` 和 `Setting` 哪个是想要的图形；输入错误名字也不会有任何提示。
2. **目录只有 14 项且与全站不一致**：`MenuAdmin.vue` 自带一份 `iconMap`（14 个），`src/icons.ts` 是另一份（17 个）。`Grid / Share / Bell / Collection / SetUp` 只在后者里，所以菜单表格把 `工作台(Grid)` 渲染成了 `Setting`，与侧边栏、页签的图标对不上。
3. **尾部下拉与文本框重复表达同一个值**（右侧还带一个含义不明的圆形清除按钮），在 620px 弹窗里挤成两个控件。
4. **这一行根本保存不了**：后端 `AuthService.PageComponents` 白名单缺少 `home / logs / notices / teams`，编辑工作台等页面会返回
   `页面必须配置组件，可选：chat / config / maintenance / menus / profile / roles / users。`
   —— 也就是说即使只改图标，保存也会失败。这是本次一并修掉的功能性缺陷。

## 2. 全站图标审计（修复前基线）

| 位置 | 来源 | 尺寸档位 | 颜色 | 状态/可访问性 | 问题 |
| --- | --- | --- | --- | --- | --- |
| 侧边栏菜单 `.rail-item` | `src/icons.ts` | 12 / 12.5px 混排（继承字号） | `--icon-muted` | hover/active 有底色，`aria-label` 有 | 与页签 13px 不一致 |
| 页签 `.tab-icon` | `src/icons.ts` | 13px | 继承页签文字色 | active 有下划线 + 颜色 | 正常 |
| 菜单表格 `.menu-name` | `MenuAdmin.vue` 私有 `iconMap` | 12px | 继承单元格文字色 | 无 tooltip、无别名 | 目录缺失导致回退错误；比页签小 1px |
| 编辑弹窗图标行 | 文本 + 纯文字下拉 | 无预览 | 无 | 无 aria、无键盘选择 | 本次目标 |
| 顶栏按钮（通知/主题/账号） | `@element-plus/icons-vue` 直接引用 | 12px（`el-button--small`） | 继承按钮色 | `aria-label`/`title` 齐全 | 正常 |
| 通知抽屉 / 配置中心 / 对话工具卡 | 各自直接引用 | 12–14px | 语义色 | 有 | 正常 |

不一致点归纳：

- **目录双份**：`icons.ts`（17）与 `MenuAdmin.iconMap`（14）不同步，未知图标静默回退成 `Setting`。
- **尺寸三档**：侧栏 12/12.5px、表格 12px、页签 13px，同一批图标在三个位置大小不同。
- **状态缺失**：表格图标没有 tooltip，未知图标与正常图标长得一样。
- **字段本身**：无预览、无别名、无键盘路径、无错误提示，且保存被后端白名单挡住。

## 3. 修复内容

### 3.1 图标目录单一来源（`frontend/src/icons.ts`）

- 导出 `iconCatalog: { name, label, component }[]`（26 个内置图标，含全部种子菜单用到的 17 个），以及 `iconOf`、`iconLabelOf`、`isKnownIcon`。
- 侧边栏、页签、菜单表格、图标选择器全部走这一份；`iconOf` 仍然对未知名字回退 `Setting`，保证导航不出现空图标。

### 3.2 图标字段（`frontend/src/components/MenuAdmin.vue`）

- 结构改为「**预览 + 名称输入 + 选择图标**」：
  - 预览：34×34 圆角框 + 18px 字形，`role="img"` + `aria-label` + `title`（名字与中文别名）。
  - 名称输入：仍可直接粘贴任意 Element Plus 图标名（保留高级用法），`aria-label="图标名称"`。
  - 图形选择器：点击后在行下方展开内联面板（不是 teleport popover，避免 320px 下被裁切、也便于断言），4 列网格（≤480px 变 3 列）、搜索框、当前项高亮、`role="listbox"`/`role="option"`/`aria-selected`。
- 键盘：打开后焦点进入搜索框；`↑`/`↓` 移动候选、`Enter` 选中、`Esc` 只关面板（`stopPropagation`，不会顺手关掉编辑弹窗）并把焦点还给触发按钮。
- 反馈：留空 → 虚线框 + “留空表示不显示图标”；未登记名字 → 告警色边框/字形 + “「GridX」未登记，将回退为 Setting”；已登记 → “已选 Grid（工作台）”。
- 表格：图标统一 13px + `--icon-muted`，`title` 输出“图标：Grid（工作台）”或“（未登记，回退为 Setting）”，未登记时字形转告警色。

### 3.3 尺寸与颜色统一

- 侧栏图标固定 13px（原 12/12.5 混排），表格图标 12px → 13px，页签保持 13px，选择器 18px，空状态 42px。
- 颜色全部走主题变量：`--icon-muted`（导航/表格）、`--accent`（预览/选中）、`--warn`（未登记/异常），`html.dark` 自动适配。

### 3.4 功能性修复

- `src/AgentHarness.Hosting/Security/AuthService.cs`：`PageComponents` 补齐 `home / chat / teams / config / users / menus / roles / maintenance / logs / notices / profile`（与 `PageHost.vue` 实际支持的组件一致），否则编辑这些页面时图标等字段一律保存失败。
- `MenuAdmin.vue` 的「组件」下拉同步补上 `teams`。
- `App.vue`：菜单树变化时（改名/换图标/权限变更）同步已打开页签的 `title/icon`，页签不会停留在打开时的旧图标。

## 4. 改动前后

| 项目 | 修复前 | 修复后 |
| --- | --- | --- |
| 图标字段形态 | 文本输入 + 130px 纯文字下拉 | 预览 + 文本输入 + 图形选择面板 |
| 可选项 | 14 个纯文字，缺 Grid/Share/Bell/Collection/SetUp | 26 个带中文别名与图形，可搜索 |
| 表格图标 | 12px、无 tooltip、Grid 回退成 Setting | 13px、tooltip 带名字与别名、与侧栏/页签同源 |
| 未知图标 | 静默回退 | 告警色 + 明确文案 |
| 键盘/读屏 | 仅能敲字 | 焦点管理、方向键、Enter、Esc、aria 全套 |
| 保存 | 编辑 home/logs/notices/teams 直接 400 | 正常保存，图标落库并同步页签 |

截图：

- 修复前：`docs/screenshots/icons-before.png`（用户提供）
- 修复后：`docs/screenshots/icons-r1-editor.png`、`icons-r2-editor-dark.png`、`icons-r2-picker-dark.png`、`icons-r2-picker-light.png`、`icons-r2-1024.png`、`icons-r3-320.png`、`icons-r3-390.png`、`icons-r4-consistency.png`、`icons-r4-320.png`、`icons-r5-regression.png`

## 5. 五轮验证

脚本：`python3 scripts/e2e_icons_rounds.py`（临时 SQLite `/tmp/harness-icons-rounds.db`、端口 5172、模型桩 5197）。

| 轮次 | 覆盖 | 结果 |
| --- | --- | --- |
| R1 | 截图定位、后端图标名与前端目录一致性、表格/弹窗基线（字号、预览尺寸） | 17/17 |
| R2 | 亮/暗主题、空值/未知值、hover/active、1440/1024 不溢出 | 22/22 |
| R3 | 鼠标点击、搜索、方向键/Enter/Esc、焦点回归、aria、保存落库、页签图标同步、320/390 | 32/32 |
| R4 | 侧栏/顶栏/页签/表格图标一致性、通知抽屉、对话、多智能体、折叠菜单、320/390 单页 | 21/21 |
| R5 | 菜单/权限、页签 keep-alive、关闭与刷新恢复、通知、主题、对话 SSE、分页、字典/参数 | 20/20 |

构建与单测：`dotnet build AgentHarness.sln -warnaserror` 0 警告 0 错误；`dotnet test` 194/194；
`dotnet run --project src/AgentHarness.Cli -- --self-test` 115/115；前端 `vue-tsc -b` + `vite build` 通过。

全量汇总：**112/112**（五轮串行一次通过，无失败重跑）。

## 6. 限制与未验证项

- 图标集合固定为 `@element-plus/icons-vue` 的 26 个内置项；如需引入新图标，必须同时改 `src/icons.ts` 与测试里的目录契约。
- 图标名仍可手填任意字符串（保留兼容），前端只能做到“提示 + 回退”，无法阻止保存一个后端永远渲染不出的名字。
- `saving` 期间触发按钮会禁用，但该瞬时禁用态未做自动化断言（保存请求过快，断言存在竞态）。
- 1x/2x 高分屏只验证了 SVG 矢量字体图标（不会模糊），未在真机 2x 屏幕上做像素级比对。
- 图标改动后页签同步依赖 `auth.menuTree` 刷新；如果后端菜单树没有重新下发，页签会保持旧图标（刷新页面即恢复）。
