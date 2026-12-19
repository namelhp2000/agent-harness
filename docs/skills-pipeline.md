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
| 顶部一行 | 技能总数 + 来源分布标签（可点击筛选）+ 冲突数 + 扫描目录数/最近扫描；同一行只放搜索、来源多选、刷新、导入 |
| 主表 | 列：技能（名称+描述）、来源、状态（已加载/冲突/引用档案数）、资源/脚本数、路径、操作（详情）；行点击打开详情 |
| 详情侧滑 | 元信息（来源、资源/脚本、引用档案数、路径）、冲突提示、SKILL.md 正文、资源与脚本（点击读取，内联预览）、引用情况（可见档案 / 被过滤档案，只读） |
| 操作集中 | 详情底部只放「关闭 / 浏览文件」；编辑、删除属于来源/内联配置，放在下方「扫描与接入设置」 |
| 来源设置 | 默认收起；按目录 / MCP / 内联 / 配置文件接入分组。目录与 MCP 显示状态、已发现技能数、启用开关、编辑/删除；内联技能单独成表 |
| 空状态 | 无技能时区分“未启用扫描目录”和“目录存在但没有 SKILL.md”，并直接给导入按钮 |
| 失败状态 | 列表接口失败显示错误原因 + 重试；来源异常用黄色提示条汇总并跳转到设置 |
| 窄屏 | ≤900px 工具栏换行、详情元信息两列；≤720px 单列，来源/技能表格横向滚动，操作列不再固定，详情全宽 |

### 5.4 顺带修复

- 删除磁盘上的技能后，列表仍显示已删技能：全量目录曾无条件并入各档案运行时快照。现在目录类技能以磁盘扫描为准（运行时快照仅在目录仍存在或来源为 MCP 时补齐），刷新即可消失。
- 技能页与智能体抽屉的“搜索”语义统一为名称/描述/路径，来源筛选与详情引用信息复用同一份 catalog 数据。

### 5.5 添加技能向导（2026-12-19）

新增/导入入口收敛为一个「添加技能」对话框，流程固定为 **选择来源 → 填写与预览 → 确认导入 → 完成页**：

| 步骤 | 内容 |
| --- | --- |
| 选择来源 | zip / 目录来源 / 内联三张卡片，各自给出结构示例与限制；Git 导入仍走旧弹窗 |
| 填写 | zip 拖拽上传（≤200 MB）；目录填路径与来源名；内联填名称、描述与 SKILL.md 正文 |
| 预览 | 调 `POST /api/admin/skills/preview/zip` 或 `POST /api/admin/skills/preview`，展示名称、版本、文件数、脚本/资源、警告、导入位置；冲突与非法包直接给出可定位错误，未通过不允许导入 |
| 导入 | 预览通过后才调用原导入/新增接口；可选绑定到智能体（selected 合并 names，all/inherit 跳过） |
| 完成 | 展示导入/跳过/冲突与绑定结果；绑定成功的档案不再提示“过滤规则未包含” |

预览是**只读**的：zip 解压到系统临时目录、目录只扫描、内联只解析 frontmatter，不会写入 `skills/imported` 或配置行。
同名判定覆盖已发现技能、`ah_skills` 配置行与目标 `imported/<name>` 目录；版本同时读 `version` 与 `metadata.version`。
上传上限与 `SkillImporter.MaxArchiveBytes`（200 MB）对齐，Kestrel/表单上限对导入与预览端点单独放宽。

## 6. 来源配置的作用与重构（2026-12-17）

### 6.1 来源到底在做什么

来源只回答“技能从哪里被发现”，不决定“谁能用”。四个内置类型在运行时各自消费位置不同：

| 类型 | 持久化位置 | 消费链路 | 产出/作用 | 是否运行必需 |
| --- | --- | --- | --- | --- |
| `directory` | `ah_skills`（`kind=directory`）→ `skills.paths` / `sources` | `DirectorySkillSource` 递归扫描 `**/SKILL.md` | 每个 `SKILL.md` 变成一个 `AgentSkill`（builtin / imported / external） | 需要磁盘技能时必需；删除来源后其技能不再加载 |
| `inline` | `ah_skills`（`kind=inline`）→ `skills.inline` | `InlineSkillSource` 直接读取正文 | 一条内联技能；没有目录、没有资源文件 | 行本身就是技能；停用即不加载 |
| `mcp` | `ah_skills`（`kind=mcp`，`path=服务器名`）或 `appsettings skills.sources[type=mcp]` | `McpSkillSource` 复用已连接的 MCP 客户端 | 按 `skills_list` 工具或 `skill://` 资源约定产出技能 | 仅当服务器提供技能时必需；还需该服务器在档案的 MCP 范围内 |
| `class` | `appsettings skills.sources[type=class]` | `ClassSkillsSource` → `ClassSkillRegistry` | 把插件中的 C# 类技能转成统一技能 | 仅在加载了类技能插件时需要；来源页只读 |

几条容易误解的关系：

- **来源 ≠ 绑定**：技能是否被某个智能体使用，由「智能体 → 能力范围 → 技能」的 `include/exclude`（以及 `mcpSources`）决定；来源停用只会让技能“不存在”，不会改绑定。
- **导入 ≠ 新来源**：zip / Git 导入写入第一个扫描目录的 `imported/<name>`，复用现有 `directory` 来源；只有导入目录不在任何扫描路径下时才会提示“目录未覆盖”。
- **同名优先级与来源无关**：`inline > imported > external > builtin > mcp > class`，来源只决定技能带着哪个 `origin` 进入候选集。
- **MCP/类技能也会出现在技能列表**：即使没有数据库来源行，它们也会以 `mcp` / `class` 来源标签出现在主表；旧版“来源配置”只列目录与内联，导致用户以为 MCP/类技能没有来源。

截图里让人困惑的点：来源表与技能表视觉权重相同、`skills` 与 `answer-format` 同时像“来源名”又像“技能名”、没有状态/最近扫描/错误原因、也看不到 MCP/类来源，启停效果只能靠猜。

### 6.2 开源对照与分层结论

| 项目 | “来源 / 提供方”层 | “具体条目”层 | 可借鉴 |
| --- | --- | --- | --- |
| Claude / Agent Skills | 没有来源管理 UI；约定 `skills/<name>/SKILL.md` 目录 | 每个 SKILL.md 即条目 | 目录就是隐式提供方，管理界面不必把目录当条目 |
| Open WebUI | 工具服务器（OpenAPI / MCP）连接配置与工具条目分开 | Workspace 中的工具/函数/知识条目 | 连接配置放设置，条目放列表 |
| Dify | 工具“提供方”（内置 / API / MCP）与知识库数据源分开 | 提供方下的具体工具、知识库文档 | 提供方层展示状态与凭据，条目层展示内容 |
| LobeChat | 插件市场与 MCP 服务器设置分开 | 插件条目、单插件设置 | 市场/设置负责接入，条目负责使用 |
| MCP 生态 | Server（transport/command/url）是配置 | Tools / Resources / Prompts 是条目 | 服务器配置与技能条目天然分层 |

结论（已落地）：

- **保留**：`directory` 与 `mcp` 作为“扫描与接入设置”，属于提供方层，默认收起，不与技能列表混排。
- **下沉**：`inline` 本质是“直接写在配置里的技能”，从“来源”表移出，放进设置区中的独立“内联技能”分组，同时继续出现在技能列表。
- **只读**：`class` 与插件来源由代码/配置文件决定，来源页只读展示（`integrations`），不提供增删。
- **不合并**：不把来源开关放到技能列表行上；列表只负责条目状态（已加载/冲突/引用数），来源只负责“能否发现”。

### 6.3 重构后的信息架构

- 技能页顶部只保留：搜索、来源筛选、刷新、导入、技能列表与详情；不再放“新增来源”。
- 下方 `扫描与接入设置` 默认收起，标题显示 `N 目录 / N MCP / N 内联` 与待处理数；展开后按目录 / MCP / 内联 / 配置文件接入四组展示。
- 目录与 MCP 行展示：名称、状态（有效 / 缺失 / 已停用 / 未发现技能）、已发现技能数、启用开关、编辑/删除；最近扫描时间放在分组标题。
- 来源异常（目录不存在、MCP 服务器未配置、正文为空、目录无 SKILL.md）汇总为黄色提示条，点击“打开扫描与接入设置”定位。
- 新增/编辑表单按类型切换字段：目录用路径下拉（可输入），MCP 用服务器下拉并自动带出名称/描述，内联用正文编辑器；类型创建后不可修改，避免路径与正文互相污染。
- 接口保持兼容：`GET /api/admin/skills` 追加 `scannedAt`、`integrations`，行内追加 `status` / `issue`；`kind` 扩展 `mcp`，旧的 `directory|inline` 调用与数据不变。

## 7. 技能体系重设计：绑定模型与系统工具（2026-12-17）

> 本节是绑定模型的当前口径，取代第 4 节“双栏穿梭 + include 通配”的描述。

### 7.1 概念分层（四个边界）

| 层 | 回答的问题 | 载体 | 配置入口 |
| --- | --- | --- | --- |
| 技能源 | 从哪里发现技能 | `ah_skills` 行（directory/inline/mcp）+ `skills.sources`/`paths`/`inline` + 插件 class 源 | 技能页「扫描与接入设置」（默认收起） |
| 技能 | 有哪些可加载资源 | `AgentSkill`（`SKILL.md` + references + scripts，含 `origin` 与冲突记录） | 技能库列表 / 详情 |
| 智能体绑定 | 谁能用哪些技能 | `agents.<id>.skills.mode/names` | 智能体表单技能区 或 技能页「智能体绑定」 |
| 运行时工具 | 如何调用 | `AgentSkillsProvider` 注入的系统工具 + `/api/meta` | 自动注入，无用户工具开关 |

### 7.2 绑定模型：全局库 + 智能体显式选择

- 模式：`inherit`（沿用全局基线）/ `all`（全部可见）/ `selected`（显式 `names`）/ `off`（关闭）。
- 选择“仅选择”后只保存名称清单，集合语义、不支持通配；新增技能不会自动进入已有清单。
- 未选择模式（`mode` 为空）时保持旧 `include/exclude` 行为，保证未迁移配置运行结果不变。
- 合并规则：档案显式模式覆盖基线；`inherit` 克隆基线；`additionalPaths` 始终并集；`mcpSources` 非空覆盖、空继承；`enableScripts` 档案优先。
- `builtinVisibleToAgents=false` 时，只有 `selected`（或旧 include 白名单）能拿到内置技能。

### 7.3 技能调用工具内置

- 四个工具由提供器在“可见技能非空”时注入，全部 `IsSystem=true`、`Category=skill`；没有技能或绑定 `off` 时不注入，`/api/meta` 也不返回。
- 不进入 `ah_tools`（schema v12 删除历史 4 行），`/api/admin/tools` 不返回，创建/更新工具时拒绝 `category=skill`。
- `ChatClientAgent` 的工具过滤器跳过系统工具，因此档案 `tools.include` 白名单不再误关技能工具；`excludeCategories=skill` 也无效。
- 脚本能力独立开关：全局 `skills.enableScripts` + 档案覆盖；`requireApprovalForScripts` 控制审批。
- `/api/meta` 的 `tools[].isSystem` 是前端“系统工具”标识的唯一依据。

### 7.4 迁移映射（一次性，meta 标记 `skills.binding.v2`）

| 旧配置 | 新配置 | 说明 |
| --- | --- | --- |
| `include=[]`、`exclude=[]` | `mode=inherit` | 继续跟随全局 |
| `include=["none"]` | `mode=off` | 忽略同列表其它值并告警 |
| `include=["workspace-*"]` | `mode=selected` + 展开后的名称 | 按当前技能库快照展开，通配不再纳入未来技能 |
| `include=[]`、`exclude=["web-*"]` | `mode=selected` + 其余技能名称 | 排除项固化 |
| 工具清单含 `run_skill_script` / `*skill*` | 移除条目；命中脚本工具时 `enableScripts=false` | 避免改为系统工具后失去脚本限制 |
| 档案 `mode` 已存在 | 跳过 | 幂等 |

迁移在 Web 启动时执行（`SkillBindingMigrator`），转换后重新应用数据库配置并重建运行时；报告中每个档案的语义变化写入 `warnings`，`/api/admin/skills` 返回 `migration`，前端以提示条展示。多个技能同名冲突仍按 `inline > imported > external > builtin > mcp > class` 保留一个。

## 9. planner 模式切换与脚本工具注入（2026-12-18 修正）

旧种子/迁移把 `planner` 的写文件、`run_command`、脚本与网络工具按 **plan 模式** 静态裁掉。
`set_agent_mode` 只改变运行时受限模式，不会改变工具表，因此切到 execute 后仍然没有
`run_skill_script`，`web-search` 这类依赖脚本的技能只能报“缺少工具”。

修正后的语义：

- `planner` 档案不再静态裁剪工具，也不单独关闭 `enableScripts`；plan 模式由
  `AgentModeProvider` 在运行时拦截需要审批的写/命令/脚本工具（返回可读错误），
  切换到 execute 后即可按审批规则执行。
- 已存在的历史库由 `PlannerCapabilityMigrator`（标记 `agents.planner.execution.v1`）
  一次性修复；只处理平台种子且仍是旧只读裁剪形态的 `planner`，不覆盖用户自定义档案。
- `researcher` 仍保持只读定位（脚本关闭）；需要技能脚本时应显式开启或改用默认档案。
- 档案关闭脚本时，系统提示会明确写“`run_skill_script` 不在工具表中”及开启路径，
  避免模型把“能力关闭”误判成“工具丢失”。

脚本执行边界：工作目录固定为技能目录、路径逃逸拒绝、按解释器白名单启动（无 shell）、
默认 60s 超时且超时会杀掉整棵进程树、stdout/stderr 各限制 200k 字符；非零退出码转换为
`错误：脚本退出码 N`，确保工具运行时按 `isError` 回传。

## 10. web-search v2.3.0 性能优化（2026-12-19）

工作区没有用户那份 v2.2.0 原件，以上一轮同结构技能（单 Bing、20s 超时、无排序/去重）
作为基线，按同一接口重写为 v2.3.0：

- **单次调用契约**：SKILL.md 明确“只调用一次 `run_skill_script`，拿到 JSON 直接回答”，
  禁止反复试探；失败最多重试一次。
- **有界快路径**：cn.bing 主源、国际站备份；主源 top3 查询词覆盖率不足且域名不命中时才回退；
  单请求 3.5s、整体默认 6s（可 2–8s）；无自动重试。
- **轻量解析**：只解析搜索结果块，输出 top 5–8 的 title/url/snippet/score；snippet 截断 220；
  去除 utm 等跟踪参数；URL 去重。
- **轻量重排**：以搜索引擎顺序为强先验，token 命中只做 tie-breaker，避免把好结果挤下去。
- **可选增强**：`--source github` 技术查询；`--deep` 抓前 2 条正文描述（默认关闭）。
- **安全**：http/https only、拒绝 localhost/内网（SSRF）、查询 ≤200 字符、无 shell 拼接、
  单次读取 ≤800 KB。
- **交付**：`dist/web-search-skill.zip`（SKILL.md、manifest、scripts、tests、README、requirements）。

## 11. 技能列表、导出与删除（2026-12-19）

配置中心「技能」页只承担“发现结果 + 管理动作”，不再维护扫描设置：
目录来源、zip/ Git 导入与内联编写统一收进「添加技能」向导；MCP 接入留在「MCP」页签。
调用链仍是 agent-framework 方式（`SKILL.md` + 渐进式披露 + `list_skills / load_skill /
read_skill_file / run_skill_script`），本页不改变任何调用语义。

### 11.1 来源与删除策略

| 来源（`AgentSkill.Origin`） | 判定 | 页面删除 | 处理方式 |
| --- | --- | --- | --- |
| `builtin` | 仓库 `skills/` 扫描目录下的技能 | 禁止 | 提示修改仓库文件；不做物理删除 |
| `imported` | 位于 `<扫描目录>/imported/` 下 | 允许 | 删除技能目录（含嵌套技能），并解绑 |
| `external` | 其它目录来源 / 插件目录 | 禁止 | 只提示“请在磁盘删除”，不碰用户目录 |
| `inline` | 数据库内联技能 | 允许 | 删除 `ah_skills` 行；系统种子技能会提示 force 会恢复 |
| `mcp` | MCP 服务器技能 | 禁止 | 引导到「MCP」页签停用/删除服务器 |
| `class` | 代码/插件类技能 | 禁止 | 无页面删除入口 |

删除一次完成三件事：文件/元数据删除 → 解除所有智能体绑定（`skillsJSON` 的 `names` 与旧
`include/exclude` 精确匹配项）→ `ApplyEffectiveAsync` 热重载，运行时立即不再加载。
appsettings 中的智能体无法在页面修改，删除结果会返回告警提示手工调整。

### 11.2 导出

`GET /api/admin/skills/{name}/export`（权限 `skills.export`）返回 zip：

- 目录技能：按技能目录打包 `SKILL.md`、`scripts/`、`resources/` 及自定义结构；
  跳过 `.git`、`__pycache__`、`node_modules`、`.venv`、`.tmp-*`、`*.pyc/*.pyo` 与符号链接。
- 内联技能：没有磁盘目录，按当前正文合成 `SKILL.md`（含 frontmatter）后打包。
- 附加 `manifest.json`：名称、描述、版本、来源、导出时间与文件清单。
- 文件名 `{name}-{version}.zip`；无版本时用导出日期 `{name}-yyyymmdd.zip`。
- 校验：所有条目必须位于技能目录内；上限 200 MB / 10000 文件；导出包可直接再次导入。

### 11.3 列表字段

技能名/描述、来源、状态（已加载 / 冲突 / 引用档案数）、资源/脚本数、
版本与路径、更新时间（`SKILL.md` mtime）、操作（详情 / 导出 / 删除）。
来源筛选与统计标签都由后端 `origin` 计算；版本取 frontmatter `version` 或 `metadata.version`。

### 11.4 权限与审计

- 新增按钮码 `skills.export`（admin 全量、operator 默认拥有、viewer 不含）。
- 删除沿用 `skills.delete`；MCP 删除沿用 `mcp.delete`，测试连接沿用 `mcp.debug`。
- 导出（`/export` 结尾的 GET）、删除、测试连接都会写入操作日志（模块 `skills` / `mcp`），
  失败请求按 `success=false` 记录，便于审计。
- 内置角色升级补齐规则：仅当角色权限集基本保持基线（≥ 基线一半）且只缺 ≤3 个新增码时自动补齐；
  被大幅裁剪或自定义的角色不覆盖，需管理员在角色管理中手动勾选。

### 11.5 约束

- 同一技能目录内的嵌套技能会被一并删除，删除前确认框与返回值会列出数量。
- 外部目录技能永不物理删除，避免误删用户数据；需要清理时请在磁盘操作。
- 导出为内存打包，超大技能受 200 MB / 10000 文件限制。

## 12. 技能输出编码：UTF-8 端到端（2026-12-19）

### 12.1 故障现象

`run_skill_script` 调用 `web-search` 后，返回 JSON 中的中文标题/摘要出现“锛/銆/鈥”等典型乱码，
英文与 URL 正常；模型把原因误判为查询词编码，改写纯 ASCII 查询也无法恢复。

“锛/銆/鈥”是 UTF-8 字节被按 GBK/CP936 解释的特征，说明乱码发生在读取或解码阶段，
不是模型生成，也不是查询词本身。

### 12.2 根因（两段同时存在）

1. **父进程读取子进程 stdout 的编码未固定**：`SkillScriptRunner` 使用
   `RedirectStandardOutput` 但没有设置 `StandardOutputEncoding`。Linux 默认 UTF-8 正常，
   Windows 中文环境默认按控制台代码页（cp936）解码，于是 Python 写出的 UTF-8 字节被当成 GBK。
2. **Python 子进程 stdout 编码未固定**：Windows 下 `sys.stdout` 默认 cp936，
   中文会按 GBK 写出（emoji 还会直接 `UnicodeEncodeError`），与父进程的 UTF-8 读取再次错位。
3. **响应解码的 charset 不可靠**：`fetch_text` 直接信任 `Content-Type` 的 charset；
   Bing 等站点存在“声明 gb2312、正文实际 UTF-8”的情况，按 GBK 解码会产生整段乱码。
4. **超长输出截断按 UTF-16 下标切分**：可能切在 emoji 的代理对中间，产生非法字符串，
   序列化/渲染时丢字或变成替换字符。

### 12.3 修复

| 层 | 修复 |
| --- | --- |
| 搜索脚本 | 新增 `decode_body`：BOM → 响应头 charset → HTML meta → UTF-8 → GB18030 依次尝试；GB 头但正文是 UTF-8 时用“乱码字占比”纠正；非法字节统一 `errors="replace"` |
| 查询参数 | 继续使用 `urllib.parse.urlencode`，始终按 UTF-8 百分号编码，不依赖系统代码页 |
| Python stdout | `configure_utf8_stdio()` 在入口强制 `sys.stdout/stderr.reconfigure(encoding="utf-8", errors="replace")` |
| .NET 进程 | `StandardOutputEncoding` / `StandardErrorEncoding` 固定为 UTF-8（不抛异常、非法字节替换）；子进程环境强制 `PYTHONIOENCODING=utf-8`、`PYTHONUTF8=1` |
| 截断 | 新增 `TextTruncation.Truncate`：截断点落在代理对中间时回退一个字符；技能输出、`ToolInvoker` 结果上限、模型上下文裁剪统一使用 |
| JSON / SSE | 保持 `application/json` 与 `text/event-stream; charset=utf-8`；前端 `TextDecoder()` 默认 UTF-8，无二次解码 |
| 前端 | 不新增解码逻辑；工具卡直接渲染后端字符串，验证中文与 emoji 原样显示 |

### 12.4 兼容与约束

- 技能脚本的输出契约统一为 UTF-8；若脚本来自旧环境且写出 GBK，非法字节会变成 `�`，不会整段乱码。
- 快速失败与超时策略未改：仍是单次调用、整体 deadline 与源码级超时。
- Windows 上 `cmd` / 原生工具输出 GBK 不在技能链路内（技能脚本由解释器直接执行）。
- 响应头声明 GB 且正文也是 GB 时仍按 GB18030 解码；只有“声明 GB、正文可严格 UTF-8 且 GB 解读出现乱码字”才切换到 UTF-8。

## 13. web-search / http_get 结果截断链路修复（2026-12-19）

### 13.1 现象与定位结论

用户反馈 web-search 检索结果“被截断、内容不完整/不可用”。按链路逐段复现后结论如下：

| 段位 | 旧行为 | 是否截断 |
| --- | --- | --- |
| `skills/web-search/scripts/search.py` | 5 条结果约 1.4–1.8KB 合法 JSON | 否 |
| `SkillScriptRunner` stdout | 20,000 字符上限，UTF-8 安全 | 正常检索不触发 |
| `http_get` 工具层 | 按 `max_chars`（模型可传 8000）或默认 12,000 **裸切**，追加 `[内容已截断]` | **是（根因）** |
| `ToolResultProjectionMiddleware` | spill 阈值 12,000；但收到的已是残缺文本，且长度 ≤ 12,000 时不会落盘 | 无法补救 |
| `TextTruncation` | UTF-16 安全，但只按字符切，不识别 JSON | 截断后 JSON 不可解析 |
| 模型上下文/压缩 | `PruneToolResults` 固定 500 字符裸切 | 压缩后再次不可解析 |
| SSE/前端 | 展示截断文本，无 `keptChars/truncationReason`，无“可读取”提示 | 用户看到“截断但拿不到全文” |

证据：`docs/validation/web-search-truncation.json`
- 真实查询 `AI news` / `北京 人工智能 最新进展` 输出 1.6–1.8KB，`json_parse=true`，5 条 URL 完整；
- 真实大页面 `rfc9110.txt` 502,960 字符，旧实现只保留 8,000/12,000 字符；
- 构造 11,345 字符、12 条、400 字 snippet 的搜索 JSON，旧实现 8,000 字符处裸切后 `json_parse=false`。

### 13.2 修复

1. **统一预算**（`ToolOutputBudget`）：spill 启用时工具层捕获全文/高档位（http 全文、shell/技能 200k），
   不再让工具层在投影前把结果切到阈值以下；`max_chars` 只作为预览偏好，不再造成不可恢复的丢失。
2. **结构化截断**（`StructuredTruncation`）：
   - web-search JSON 保留顶层 `query/count/sources`，`results` 按完整条目保留；
   - URL/标题优先，snippet 按字段截断；放不下时先逐步收缩 snippet（200→20），最后才丢尾部条目；
   - 无法解析时回退 UTF-16 安全截断；
   - 统一输出 `truncation { originalChars, keptChars, keptItems, droppedItems, reason, snippetChars, spillId, recoverable, readWith }`。
   - 技能脚本的 `exit_code/stdout/stderr` 信封会先定位 stdout 里的 JSON，再结构化截断并拼回信封。
3. **spill 预览可解析**：预览本身是合法 JSON（或带明确元数据的文本），并标注“完整内容已落盘、可用
   `read_tool_result` 读取”；完整原文（含 URL）在 `.harness/tool-results/spill-*.txt`。
4. **压缩/溢出裁剪**改用结构化预览，压缩后仍是合法 JSON，`spillId` 保留。
5. **沙箱环境**：`ProcessToolSandbox` 白名单补充 `HTTP_PROXY/HTTPS_PROXY/ALL_PROXY/NO_PROXY`
   （非密钥），修复“本机脚本能联网、沙箱内超时”的隐蔽问题。
6. **前端**：工具卡新增 `已截断` / `可读取` 轻量标记与“原始 N / 保留 M / spillId”提示，不改变旧字段渲染。
7. **观测**：`ToolCallCompletedEvent` 追加 `KeptChars/TruncationReason`，SSE `tool_end` 与
   `tool_result` 会话事件同步；投影层记录原长度、预览长度、spillId。

### 13.3 兼容与限制

- 小结果（未超阈值）输出与旧版本完全一致；未启用 spill 时退回原工具截断。
- `http_get` 在 spill 启用时忽略 `max_chars` 的“硬截断”语义（仍接受参数），以保证全文可回读。
- 工具层仍受 `MaxResponseBytes`（默认 2MB）与 spill 单条上限约束。
