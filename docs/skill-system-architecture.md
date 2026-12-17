# 技能体系架构决策（2026-12-17）

本文回答三个问题：技能调用工具是否应内置、技能领域如何分层、智能体绑定用什么模型。结论已落地在 `src/AgentHarness.Core/Skills`、`src/AgentHarness.Hosting/SkillBindingMigrator.cs`、`src/AgentHarness.Web/AdminEndpoints.Skills.cs` 与配置中心技能页。

## 1. 上游调研：microsoft/agent-framework

对象：`HarnessAgent` / `AgentSkillsProvider`（`dotnet/src/Microsoft.Agents.AI/Skills/AgentSkillsProvider.cs`、`Microsoft.Agents.AI.Harness/HarnessAgent.cs`）。

| 问题 | 上游实现 |
| --- | --- |
| 技能如何发现 | `AgentSkillsSource` 抽象；便捷构造支持目录路径、内存技能，或由 `AgentSkillsProviderBuilder` 组装“目录 → 过滤 → 冲突合并”管线；来源由宿主代码决定，不是终端用户逐条配置 |
| 渐进披露 | 广告：技能 `name: description` 注入系统提示；加载：`load_skill` 返回完整正文；资源：`read_skill_resource`；脚本：`run_skill_script`（仅当存在脚本） |
| 工具由谁注入 | `AgentSkillsProvider.InvokingAsync` 在**存在技能时**把工具并入 `AIContext.Tools`；没有 `list_skills` 工具（广告已在系统提示里） |
| 是否用户可配置 | 工具本身不可配置；宿主用 `AgentSkillsProviderOptions` 控制脚本开关/审批，或用 `DisableAgentSkillsProvider` 整体关闭 |
| 与普通工具/MCP 边界 | 技能工具有独立名字与生命周期，由提供器按技能可见性注入；MCP 是另一类 `AIFunction` 来源；Harness 不把技能工具放进用户工具清单 |

对照结论：**技能调用工具属于 harness 能力，不是用户资产**。本项目保留额外的 `list_skills`（便于模型在长对话中重新枚举），但同样由提供器注入，不进入工具配置。

## 2. 开源对照

| 项目 | 技能/工具来源 | 条目暴露 | 绑定/启用方式 | 对本项目的结论 |
| --- | --- | --- | --- | --- |
| Claude Code / Agent Skills | `.claude/skills/<name>/SKILL.md` 约定目录 | 启动时广告，按需加载 | 插件/市场启用；工具权限用 allow/deny | 目录是隐式来源，管理页不必把目录当条目 |
| microsoft/agent-framework | `AgentSkillsSource` 管线 | 提供器注入 4 个工具 | 宿主代码 + 提供器选项 | 工具内置、按可见性注入 |
| OpenHands | 内置 runtime 工具 + microagents（关键词触发） | 工具固定暴露 | 运行时能力，无用户工具清单 | 能力类工具不做逐项开关 |
| Cline | 内置工具 + `.clinerules`/workflows | 固定工具集 | MCP 服务器单独配置 | MCP 与内置工具分层展示 |
| Open WebUI | Tools/Functions（Python）+ 知识库 + MCP | Workspace 条目 | 模型/会话级选择 | 来源配置进设置，条目进列表 |
| Dify | 工具提供方（内置/API/MCP）+ 知识库 | 提供方下的工具条目 | 应用编排里勾选工具 | “提供方 → 条目 → 应用绑定”三层 |
| LobeChat | 插件市场 + MCP 服务器 | 插件条目 | 助手级启用插件 | 绑定只表达启用哪些条目 |

共性：**来源/提供方是接入配置，条目是资产，绑定是使用关系，工具暴露由运行时按可见性决定**。四者混在同一张表是本次重构要消除的问题。

## 3. 决策

### 3.1 技能调用工具：内置

- 由 `AgentSkillsProvider` 注入：`list_skills`、`load_skill`、`read_skill_resource`，有脚本时再加 `run_skill_script`。
- 全部 `AITool.IsSystem = true`、`Category = skill`。
- 注入条件：该档案可见技能数 > 0；技能为空或绑定 `off` 时不注入，`/api/meta` 不返回。
- 不进入 `ah_tools`：schema v12 删除历史 4 行，`/api/admin/tools` 不返回，创建/更新工具拒绝 `category=skill`。
- `ChatClientAgent` 的工具过滤器跳过系统工具：`tools.include`、`tools.exclude`、`excludeCategories` 都不能误关；旧的 `run_skill_script` 排除在迁移时转换为 `enableScripts=false`。
- 单独禁用方式：全局 `skills.enabled`、档案 `enableSkills`、档案 `skills.enableScripts`；脚本审批由 `requireApprovalForScripts` 控制。
- `/api/meta` 用 `tools[].isSystem` 标识；对话页能力卡展示“其中系统工具 N”，工具页顶部说明这些工具不在列表中。

### 3.2 领域分层

```
技能源（从哪发现） → 技能（可加载资源） → 智能体绑定（谁能用） → 运行时工具（如何调用）
```

| 层 | 职责 | 不负责 |
| --- | --- | --- |
| 技能源 | 扫描目录、内联、MCP、类/插件接入，给出 `origin` 与冲突 | 不决定谁能用 |
| 技能 | `SKILL.md` 正文、references、scripts，状态与引用 | 不决定来源 |
| 智能体绑定 | 选择启用集合（inherit/all/selected/off） | 不感知来源类型、不配置工具 |
| 运行时工具 | 按可见技能注入系统工具并做审批 | 不参与用户工具开关 |

### 3.3 绑定模型：全局库 + 智能体显式选择

评估过两种：

| 方案 | 概念数 | 扩展性 | 理解成本 | 结论 |
| --- | --- | --- | --- | --- |
| 全局库 + 智能体选择（mode + names） | 3（来源、技能、绑定） | 标签/集合可在库层扩展，不改绑定协议 | 低：只有“全部/仅选择/关闭/跟随全局” | **采用** |
| 技能包/标签分组 + 绑定组 | 4+（包、组、继承、优先级） | 需要处理组嵌套与覆盖顺序 | 高：用户需理解组与组的合并 | 不采用 |

理由：技能数量在几十级，显式清单足够；包/标签可以作为技能库的**筛选维度**，不必升级为绑定实体。绑定只保存名称清单，命中与否由运行时按名称解析，MCP 未连接时名称保留并显示“不在技能库”。

### 3.4 旧数据迁移

一次性迁移（`skills.binding.v2` 标记）：

| 旧值 | 新值 | 语义变化 |
| --- | --- | --- |
| `include=[]`、`exclude=[]` | `mode=inherit` | 无 |
| `include=["none"]` | `mode=off` | 无 |
| `include=["workspace-*"]` | `mode=selected` + 展开名称 | 未来新增技能不再自动纳入（显式提示） |
| `include=[]`、`exclude=["web-*"]` | `mode=selected` + 其余名称 | 同上 |
| 工具清单含技能工具/`*skill*` | 移除；含脚本工具时 `enableScripts=false` | 保持“不能跑脚本/不受工具开关影响” |

迁移在 Web 启动时执行，转换后重新加载数据库配置并重建运行时；`/api/admin/skills` 返回 `migration { applied, converted, warnings }`，技能页显示提示条。迁移幂等：已有 `mode` 的档案直接跳过。

## 4. 取舍与未落地项

- 不做技能包/标签实体：标签仅作为库筛选；如后续需要“组织级技能集”，在源层增加 `collection` 字段即可，不影响绑定协议。
- 不做绑定版本历史/审计：当前只记录 `UpdatedAt`。
- 上游没有 `list_skills`：本项目保留，因为长对话里模型可能丢失系统提示中的广告；如需与上游严格一致，可通过提供器选项隐藏。
- MCP 技能在迁移时若服务器未连接，通配展开可能漏掉该技能；迁移报告会提示“技能不在技能库”，连接后可在绑定页手动勾选。
- 未做技能级 RBAC：绑定接口使用 `skills.edit` 权限；技能来源仍由 `config.skills` 控制。
