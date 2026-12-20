# 多智能体团队种子说明（feature/multi-agent）

本文说明 `AgentHarness.Hosting/Seed/Seeds/TeamSeeds.cs` 中内置团队种子的内容、自然键、幂等/升级语义与验证方式。

## 1. 种子位置与标记

| 项 | 值 |
| --- | --- |
| 团队种子 | `DemoTeamSeed`，SeedData order 45，Profile=Minimal，Layer=Core |
| 成员种子 | `DemoTeamMemberSeed`，SeedData order 46，Profile=Minimal，Layer=Core |
| 团队自然键 | `Id`（`ah_agent_teams.Id`） |
| 成员自然键 | `TeamId + MemberId`（`ah_agent_team_members` 唯一索引） |
| 内置标记 | `IsSystem=true`、`SeedSource=code:DemoTeamSeed`、`CreatedBy=seed` |
| 默认状态 | `Enabled=true`，只定义不自动运行 |
| 覆盖策略 | 两个种子类均标注 `[IgnoreUpdateSeed]`，missing-only 与 force 都只补缺失，不更新已存在行 |

成员只引用现有内置 agent profile（`default` / `researcher` / `coder`），不复制模型、密钥、工具或 MCP 配置。v2 起种子成员显式设置只读 `ToolAllow`（`read_file` / `list_directory` / `search_files` / `grep` / `now`），`SkillAllow/McpAllow` 仍为 NULL 表示继承；保存与运行期仍会做子集校验与执行期边界检查。旧库启动时仅对 `ToolAllowJson` 为空的内置成员补齐，不覆盖用户已配置的收窄。

## 2. 三套种子

### 2.1 `demo-supervisor` 监督者 + 交接

| 成员 | agent | 角色 | 顺序 | 说明 |
| --- | --- | --- | --- | --- |
| lead | default | supervisor | 0 | 拆解目标、选择成员、汇总 |
| researcher | researcher | worker | 10 | 只读调查与事实总结 |
| coder | coder | worker | 20 | 根据结论实现与验证 |

策略 `supervisor`，`SupervisorMemberId=lead`，`MaxHandoffs=4`，`MaxConcurrency=2`，`MaxMembers=3`，token 50,000，墙钟 300s，重试 1。

### 2.2 `demo-sequential` 顺序写作流水线

| 成员 | agent | 角色 | 顺序 | 说明 |
| --- | --- | --- | --- | --- |
| research | researcher | worker | 0 | 只读调查，输出事实/引用/未决问题 |
| writer | default | worker | 10 | 基于研究结果写完整初稿 |
| reviewer | coder | reviewer | 20 | 审校事实、结构与可执行性，输出终稿 |

策略 `sequential`，`MaxConcurrency=1`，`MaxMembers=3`，token 60,000，墙钟 600s，重试 1。

### 2.3 `demo-parallel` 并行研究团队

| 成员 | agent | 角色 | 顺序 | 说明 |
| --- | --- | --- | --- | --- |
| research-a | researcher | worker | 0 | 架构与可维护性 |
| research-b | researcher | worker | 10 | 安全、权限与数据隔离 |
| research-c | researcher | worker | 20 | 测试、可观测性与运维 |

策略 `parallel`，`MaxConcurrency=3`，`MaxMembers=3`，token 80,000，墙钟 600s，重试 1；fan-in 按成员权重聚合。

## 3. 幂等与升级语义

种子执行走现有 `SeedService` 的缺失项补插流程：

- **全新库**：首次启动插入团队 3 行、成员 9 行；schema 初始化为 v25，其他系统种子正常插入。
- **旧库升级**：已有 `demo-supervisor` 的旧库只补插 `demo-sequential`、`demo-parallel` 及 6 个成员；不重建已有团队。
- **重复执行**：再次执行 `POST /api/admin/seed/run`（missing-only）团队/成员 `inserted=0`，其余系统项 `updated=0`。
- **自然键冲突**：同 Id 团队或同 `TeamId|MemberId` 成员不会被重复插入，也不会静默改 ID。
- **用户改动保护**：用户改过名称/描述的种子团队在 missing-only 与 force 下都保留原值；`Source=manual` 的同名团队完全不会被种子触碰。
- **删除保护**：有 `queued/running/paused` 运行的团队拒绝删除；种子团队与普通团队走同一 API。

## 4. 校验与权限

- `TeamValidation.ValidateDefinition` 校验 ID/名称/策略/成员唯一/角色/顺序/权重/监督者/预算上界；
- `TeamValidation.ValidateCapabilities` 校验成员声明的工具/技能/MCP 必须是 agent 能力子集；
- 三套种子均通过 `TeamSeedTests` 的定义校验、成员引用校验和自然键唯一性校验；
- RBAC 沿用 `teams.view/create/edit/delete/run/cancel`：admin 全量，operator 可创建/运行/取消但不能删除，viewer 只读且只能查看本人发起的运行（已确认，保持现状）。

## 5. 验证记录

| 场景 | 结果 |
| --- | --- |
| 全新库启动 | 3 团队 / 9 成员全部插入，IsSystem=1，Enabled=1 |
| 旧库（删两套新种子）启动 | 补插 2 团队 / 6 成员，demo-supervisor 不变 |
| 用户改动 + 缺失并行种子 | 仅补插并行团队；被改名的顺序团队保持不变 |
| force 重跑 | 团队/成员 skipped，用户改名仍保留 |
| missing-only 重跑 | inserted=0、updated=0、skipped=全部 |
| 单测 | `TeamSeedTests` 7 个用例通过（结构/自然键/Agent 引用/定义校验/顺序/并行/监督者） |
| API | 三套种子出现在 `/api/teams`，成员数与预算可回读 |
| 运行 | 三套种子均可被 admin/operator 启动；viewer 启动返回 403 |

## 6. 临时真实模型配置（已清理）

真实模型验证使用临时档案 `ollama-qwen`（provider=ollama，baseUrl=`http://127.0.0.1:11434`，model=`qwen2.5:0.5b`）与临时 agent `ollama-worker`；另用 `stub-sup`、`slow-model`/`slow-worker` 做无效 JSON 与慢速边界验证。测试结束后已删除这些临时 model/agent，恢复默认模型档案，种子团队本身不依赖任何临时配置。

## 7. 已知边界

- 种子成员默认只读工具；若要演示写工具，请单独复制团队并显式放开，避免小模型进入审批等待。
- 种子只定义团队，不预创建运行；首次运行仍受预算、审批、租约与权限约束。
- force 模式对 `[IgnoreUpdateSeed]` 种子只补缺失，不修复被用户修改的种子内容；如需重置应删除该团队后重新种子。
