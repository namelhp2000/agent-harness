# 技能链路：发现、优先级与展示（2026-12-17）

本文梳理「技能从哪来 → 怎么合并 → 谁能看到 → 在哪里显示」，并给出分类、命名与冲突规则。配套改造见文末「落地清单」。

## 1. 全链路

```
配置来源                                   统一技能对象 AgentSkill
─────────────────────────────────────    ─────────────────────────────
skills.paths[]（目录）                     name / description / body
  └─ **/SKILL.md（含 imported/）           resources[] / scripts[]
skills.sources[type=directory]             directoryPath / skillFilePath
skills.sources[type=inline]（DB 内联）      sourceType（directory|inline|mcp|class）
skills.sources[type=mcp]                   origin（builtin|imported|external|inline|mcp|class）
skills.sources[type=class]                         │
AgentProfile.skills.additionalPaths               │
        │                                         ▼
        └────────────► AgentSkillsSource.BuildFromRequestsAsync（按优先级去重）
                                                      │
                                   Filter(include, exclude) + 内置可见性规则
                                                      │
                        ┌─────────────────────────────┼──────────────────────────┐
                        ▼                             ▼                          ▼
              AgentSkillsProvider             /api/meta.skills            生效配置预览
        （系统提示清单 + list_skills /      （当前档案实际可见）        （profile.SkillPaths 等）
         load_skill / read_skill_resource /
         run_skill_script）
```

### 1.1 来源与发现方式

| 来源 | 配置位置 | 发现方式 | sourceType | origin |
| --- | --- | --- | --- | --- |
| 仓库内置技能 | `skills.paths`（默认 `skills`） | 递归 `**/SKILL.md` | directory | `builtin` |
| 导入技能（zip / Git） | 落在 `<第一个技能目录>/imported/<name>` | 同上，按相对路径是否含 `imported/` 判定 | directory | `imported` |
| 外部目录 | 档案 `skills.additionalPaths` 或额外 `paths` | 递归 `**/SKILL.md` | directory | `external` |
| 内联技能 | 配置中心「技能」kind=inline → DB | 直接读 name/description/body | inline | `inline` |
| MCP 技能源 | `skills.sources[type=mcp]` + `options.server` | 复用 MCP 连接，调 `skills_list` 或 `skill://` 资源 | mcp | `mcp` |
| 类技能 | `skills.sources[type=class]` | `ClassSkillRegistry` 扫描插件程序集 | class | `class` |
| 插件来源 | `SkillSourceRegistry.Register` | 插件自定义 `ISkillSource` | 插件 type | `external` |

### 1.2 加载顺序与重名优先级

历史实现：请求按「目录 → 非目录来源 → 内联」顺序加载，`AgentSkillsSource.Add` 遇到同名**静默丢弃后来者**，`Directory.EnumerateFiles` 顺序还不稳定 —— 谁生效取决于枚举顺序，用户无法判断。

现在的规则（`AgentSkillsSource.Add` 按 `origin` 排名，排名小者胜；同排名按目录路径字典序）：

```
inline (0) > imported (1) > external (2) > builtin (3) > mcp (4) > class (5) > directory (6)
```

- 被覆盖的一方不会消失，而是记录到 `AgentSkillsSource.Conflicts`：`{name, keptOrigin, keptPath, ignoredOrigin, ignoredPath}`。
- 目录扫描前先按完整路径排序，保证同一目录内的重名结果稳定。
- 规则解释：显式配置（inline）> 用户导入 > 显式挂载的外部目录 > 仓库内置 > 远程 MCP > 类技能。

### 1.3 档案三态语义（`skills.include / exclude / mcpSources`）

| 项 | 留空 | 选中若干 | `none` |
| --- | --- | --- | --- |
| `include` | 继承全局（全局 include 为空即全部） | 覆盖全局 include，只暴露匹配项（通配 `*`） | 匹配不到任何技能 = 显式关闭 |
| `exclude` | 不额外排除 | 与全局 exclude **并集** | 无意义（`none` 只是普通模式） |
| `mcpSources` | 继承全局 | 只保留这些 MCP 技能服务器 | 清空全部 MCP 技能源 |
| `additionalPaths` | 无额外目录 | 与全局 paths 并集 | — |

补充规则：

- `exclude` 永远优先于 `include`；档案不能通过“清空白名单”放开全局排除。
- 内置技能默认对档案全量可见（`skills.builtinVisibleToAgents=true`）。设为 `false` 时：`include` 为空的档案**不再自动获得内置技能**，必须显式 include；这解决“导入了一堆技能后，内置技能仍占满清单”的问题。
- `mcpSources` 同时受档案 `mcpServers` 约束：档案禁用的 MCP 服务器即使被 skills.sources 引用，也不会加载其技能。

### 1.4 各展示面显示什么

| 展示面 | 数据来源 | 内容 | 原有问题 |
| --- | --- | --- | --- |
| `/api/meta?agent=` | 该档案 runtime.Skills（已过滤） | name/description/directory/resources/scripts/sourceType | 没有 origin，无法区分内置/导入；不知道被过滤掉什么 |
| 配置中心「技能」列表 | `ah_skills` 行 + 默认档案 runtime.Skills | 配置项（目录/内联）+ 该目录下技能名 | ①只在默认档案视角统计 ②内置与 `skills/imported` 混在一起 ③目录不存在时仍显示“0 个已加载”，无状态 |
| 智能体技能多选 | 同上 `skills` 行 | 把**配置项名称**当成技能名（bug） | 选项是 `skills` / `web-search` 这类来源名，不是技能名 |
| 对话 `list_skills` | AgentSkillsProvider 的 source | 与 meta 同源，一致 | 清单里没有来源分类 |
| 文件树 / 资源 | SkillBrowser + skill.DirectoryPath | 目录内文件 | 导入技能的根路径显示为 `skills/imported/x`，无法和内置区分 |
| 生效配置 | `EffectiveConfigPreview` | `profile.SkillPaths`、include/exclude | 只列路径，不列解析后的技能与冲突 |

### 1.5 已确认的缺陷（含复现路径）

| # | 缺陷 | 复现 | 影响 |
| --- | --- | --- | --- |
| D1 | 智能体技能多选列出的是“来源配置名” | 配置中心 → 智能体 → 编辑 → 能力范围 → 技能，选项为 `skills`/`web-search` | 用户选中后 include 写成来源名，运行时匹配不到任何技能 → 静默零技能 |
| D2 | 重名静默丢弃，无冲突提示 | 在 `skills/foo/SKILL.md` 与 `skills/imported/foo/SKILL.md` 各放一个同名技能 | 谁生效取决于文件枚举顺序；导入结果可能“成功但看不到” |
| D3 | 内置/导入/外部无法区分 | 技能页只显示目录配置与技能名，`skills/imported` 归在 `skills` 目录下 | “内置与导入混在一起”，数量与来源不清 |
| D4 | 技能页“已加载”统计取默认档案运行时 | 给 default 档案加 `skills.include=["none"]` | 技能页显示 0 个已加载，但其他档案实际可用 |
| D5 | 目录不存在/为空无状态 | 配置一个不存在的目录 | 显示“0 个已加载”，没有“目录不存在”的原因 |
| D6 | `skills.mcpSources` 同时含 `none` 与其他服务器 | PUT 智能体传 `["none","demo"]` | 构建时 `none` 直接让所有 MCP 技能源跳过，其他值静默失效 |
| D7 | 内置技能默认可见性不可配 | 导入大量技能后 | 每个新档案默认看到全部内置技能，无法统一收紧 |

## 2. 对照 Anthropic Agent Skills 与开源 harness

Anthropic Agent Skills 规范要点：

1. **目录即技能**：技能是包含 `SKILL.md` 的目录，`SKILL.md` 必须有 YAML frontmatter 的 `name` 与 `description`，可带 `license` / `compatibility` / `metadata`。
2. **渐进披露三层**：① 元数据（name+description）常驻上下文；② 命中后 `load` 正文；③ 需要时再读 `references/` 等资源、运行 `scripts/`。
3. **可组合**：技能目录可打包分发（zip/Git），运行时按目录扫描；同名冲突不是规范定义的行为，需要宿主自行决定。

开源 harness 的处理方式：

| 项目 | 技能来源 | 冲突处理 | 展示 |
| --- | --- | --- | --- |
| Claude Code / Agent Skills | 项目 `.claude/skills`、用户目录、插件 | 就近优先，后加载覆盖或忽略 | `/skills` 列表含来源与路径 |
| LibreChat | 内置工具 + MCP + 自定义 action | 工具名唯一，重复注册报错 | 工具选择器按类别分组 |
| Open WebUI | Workspace 工具/函数、知识库 | 同名覆盖并提示 | 列表带类型标签与启用状态 |
| Dify | 内置工具 / 自定义工具 / MCP | provider 命名空间隔离 | 按 provider 分组搜索 |

取舍：

- **采纳** agentskills.io 目录格式与渐进披露（现有实现已符合）；不引入额外 manifest 文件。
- **采纳**“来源分组 + 冲突显式化”，但不做命名空间前缀（会破坏现有 include 写法与调用习惯），改为 `origin` 字段 + 冲突列表。
- **不采纳**“后加载覆盖前者”的隐式规则，改为固定优先级 + 可见冲突；避免同一次启动结果随文件系统顺序漂移。
- **保留** `skills.include/exclude` 通配语义（与工具白名单一致），新增内置可见性开关补齐“默认全量可见”的规则缺口。

## 3. 落地清单

见 [frontend-backend.md](frontend-backend.md) 第 5.10 节与 [test-report.md](test-report.md) 第 43 节。核心改动：

1. `AgentSkill.Origin` + `AgentSkillsSource.Conflicts`，固定优先级去重（D2）。
2. 目录扫描排序 + `imported/` 识别（D2/D3）。
3. `/api/admin/skills` 追加 `catalog`（全量已发现技能，含 origin、路径、可见档案）、`conflicts`、`builtinVisibleToAgents`、`scanPaths`；`resolvedSkills` 改为全量目录视角（D3/D4）。
4. `/api/meta` 的 `skills[]` 增加 `origin`（D3）。
5. 配置中心技能页按来源分组展示、冲突横幅、目录状态（D3/D5）。
6. 智能体技能多选改用真实技能名，按 origin 分组，并实时显示“当前档案会过滤掉哪些”（D1）。
7. `skills.builtinVisibleToAgents` 配置项（D7）。
8. `skills.mcpSources` 的 `none` 互斥校验（D6）。

## 4. 技能绑定选型：双栏穿梭（2026-12-17）

### 4.1 开源做法对照

| 产品 | 绑定方式 | 可借鉴 / 不足 |
| --- | --- | --- |
| Open WebUI Workspace → Models | 知识/文件用多选弹窗 + 已选 chips | 已选项与全量清单分离；但来源分组弱 |
| Dify 工具选择 | 左侧按 provider 分组搜索，右侧展示已选工具并可批量移除 | 双栏结构最清晰；没有“继承/关闭”三态 |
| LibreChat Agent | 工具清单勾选，保存后生效 | 勾选列表在工具多时拥挤，无法看出“全局有但被过滤” |
| LobeChat 助手设置 | 插件多选 + 分类搜索 | 交互轻，但缺少当前生效模式的显式表达 |

结论：技能需要同时回答“全局有哪些”“当前档案绑了哪些”“为什么某些看不到”，多选下拉或勾选列表都做不到。采用**双栏穿梭（Transfer）**，并把三态模式提到面板上方。

### 4.2 为什么不给右栏做拖拽排序

后端 `skills.include` 是**集合**语义：`AgentSkillsSource.Filter` 只判断“是否匹配”，与顺序无关；`list_skills` 按扫描顺序输出，不读 include 顺序。做拖拽只会产生无法持久化、也不影响运行的假交互，因此右栏明确标注“顺序不影响生效，不提供拖拽排序”。

### 4.3 交互规范

| 区域 | 行为 |
| --- | --- |
| 模式分段控件 | `继承全局`（include 空）/ `自定义绑定`（include 非空）/ `显式关闭`（include=`none`） |
| 切到自定义 | 首次进入用“全局默认可见”清单（`catalog[].defaultVisible`）初始化右栏，避免误清空；再次进入恢复上次草稿 |
| 切到关闭 | 保留右栏草稿到缓存，切回自定义可恢复 |
| 左栏 | 按 origin 分组；搜索（名称/描述/路径）；来源多选筛选；显示已加载、冲突标记；已绑定项置灰且不可重复添加；双击或「添加」加入右栏 |
| 批量 | 「添加当前结果（N）」只添加当前搜索+来源筛选下未绑定的技能 |
| 右栏 | 展示名称、来源、描述摘要、路径；单条移除、全部清空（= 回到继承）、撤销未保存变更 |
| 通配项 | 历史配置里的 `workspace-*` 保留为「通配模式」项，显示当前匹配数量，可单独移除 |
| 未保存 | 有改动时面板底部提示并支持撤销；关闭抽屉时二次确认 |
| 窄屏 | ≤900px 上下两栏，≤720px 工具条换行、按钮纵向 |
| 与高级项关系 | `exclude` 优先于右栏；`additionalPaths` 只是追加扫描目录，不等于绑定；`mcpSources` 只约束 MCP 技能源 |

## 5. 技能页信息架构：紧凑列表 + 详情侧滑（2026-12-17）

### 5.1 截图暴露的问题

| 问题 | 具体表现 |
| --- | --- |
| 层级过深 | 页面卡片 → 「全局技能库」卡片 → 来源分组 → 每个技能卡片，四层边框嵌套 |
| 密度过低 | 每个技能约 90px 高，一屏只能看 3-4 个，10 个技能就要滚动 |
| 重复呈现 | 同一批技能先以卡片铺一遍，下面又用表格列一遍「来源 / 已加载技能」 |
| 概念混杂 | 表格把目录来源（`skills`、`answer-format`）和技能混在一起，来源与技能同名时无法区分 |
| 状态不突出 | 来源标签全是灰色描边、中英混排（`inline`/`directory`/`mcp`）；冲突与「无档案可见」没有汇总 |
| 操作分裂 | 卡片上没有操作，表格里又堆「浏览/编辑/删除」，详情无处可看 |

### 5.2 开源做法对照

| 产品 | 列表与详情 | 可借鉴 |
| --- | --- | --- |
| Open WebUI Workspace | 左侧紧凑列表 / 表格，右侧或弹层编辑详情 | 列表只放识别信息，详情独立 |
| Dify 知识库 / 工具 | 表格列出名称、提供方、状态、引用数，点行进抽屉 | 状态与引用数列前置，行内只留「详情」 |
| LobeChat 插件市场 | 卡片网格 + 顶部分类筛选 | 卡片适合“发现”，不适合管理已有资产 |
| Claude / Agent Skills 目录 | 纯目录 + SKILL.md，无元数据列表 | 说明详情应直接展示 SKILL.md 正文 |

取舍：**管理场景用表格**（可扫描、可比对、字段可控），**发现场景才用卡片**；详情独立成侧滑，避免列表承担阅读职责。来源配置与技能清单拆成两张表，各自有明确标题与计数。

### 5.3 交互规范

| 区域 | 规范 |
| --- | --- |
| 顶部一行 | 技能总数 + 来源分布标签（可点击筛选）+ 冲突数 + 扫描目录数；同一行放搜索、来源多选、刷新、导入、新增来源 |
| 主表 | 列：技能（名称+描述）、来源、状态（已加载/冲突/引用档案数）、资源/脚本数、路径、操作（详情）；行点击打开详情 |
| 详情侧滑 | 元信息（来源、资源/脚本、引用档案数、路径）、冲突提示、SKILL.md 正文、资源与脚本（点击读取，内联预览）、引用情况（可见档案 / 被过滤档案，只读） |
| 操作集中 | 详情底部只放「关闭 / 浏览文件」；编辑、删除仍属于来源配置，放在来源表 |
| 来源表 | 名称、类型（目录/内联）、路径或正文、已加载技能、启用开关、浏览/编辑/删除 |
| 空状态 | 无技能时区分“未配置扫描目录”和“目录存在但没有 SKILL.md”，并直接给导入按钮 |
| 失败状态 | 列表接口失败显示错误原因 + 重试；详情读取失败显示原因 + 重试 |
| 窄屏 | ≤900px 工具栏换行、详情元信息两列；≤720px 单列，表格横向滚动，详情全宽 |

### 5.4 顺带修复

- 删除磁盘上的技能后，列表仍显示已删技能：全量目录曾无条件并入各档案运行时快照。现在目录类技能以磁盘扫描为准（运行时快照仅在目录仍存在或来源为 MCP 时补齐），刷新即可消失。
- 技能页与智能体抽屉的“搜索”语义统一为名称/描述/路径，来源筛选与详情引用信息复用同一份 catalog 数据。
