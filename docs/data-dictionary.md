# 数据字典（SqlSugar CodeFirst）

> 本文件由 `python3 scripts/tools/gen-data-dictionary.py` 从实体注解生成，请勿手工编辑。
> 实体是唯一事实来源；新增/调整字段或索引后重新生成本文件即可。

- 表数量：**24**
- 字段数量：**262**
- 索引数量：**53**（含唯一约束）
- 数据库类型以 SQLite / MySQL / PostgreSQL / SQL Server 的公共类型为准；`varchar(n)`、`TEXT`、`integer`、`bigint`、`bit`、`real`、`datetime` 由各 provider 自行映射。
  SQL Server 下字符串列为 `nvarchar(n)`，`TEXT` 列由启动时的 `ApplySqlServerTextCompatibility()` 升级为 `nvarchar(max)`；
  默认值在 SQL Server 建表前会剥掉一层单引号，避免生成 `DEFAULT ''default''`。
- 时间字段统一存 UTC；`默认值`列中的 `—（应用写入）` 表示无 DDL 默认值，由仓储写入当前时间。

## 表清单

| 表名 | 表注释 | 字段数 | 索引数 |
| --- | --- | ---: | ---: |
| `ah_agents` | 智能体档案 | 26 | 2 |
| `ah_tools` | 工具配置 | 9 | 2 |
| `ah_mcp_servers` | MCP 服务器配置 | 26 | 2 |
| `ah_skills` | 技能配置 | 9 | 2 |
| `ah_models` | 模型档案 | 17 | 2 |
| `ah_sessions` | 会话 | 8 | 2 |
| `ah_approval_rules` | 审批规则 | 7 | 2 |
| `ah_meta` | 元数据 | 3 | 0 |
| `ah_users` | 本地账号 | 15 | 2 |
| `ah_roles` | 角色 | 9 | 2 |
| `ah_user_roles` | 用户-角色关联 | 3 | 2 |
| `ah_role_permissions` | 角色-权限关联 | 3 | 2 |
| `ah_menus` | 菜单与权限节点 | 14 | 2 |
| `ah_user_menus` | 用户级菜单授权 | 4 | 2 |
| `ah_role_menus` | 角色-菜单关联 | 3 | 2 |
| `ah_role_parents` | 角色继承 | 3 | 2 |
| `ah_auth_sessions` | 认证会话 | 10 | 4 |
| `ah_auth_audit` | 安全审计与登录日志 | 16 | 5 |
| `ah_password_history` | 密码历史 | 6 | 1 |
| `ah_error_logs` | 异常日志 | 17 | 4 |
| `ah_operation_logs` | 操作日志 | 19 | 5 |
| `ah_dict_types` | 字典类型 | 9 | 1 |
| `ah_dict_items` | 字典项 | 14 | 2 |
| `ah_sys_params` | 系统参数 | 12 | 1 |

## `ah_agents`

**表注释：** 智能体档案

**索引**

| 索引名 | 类型 | 字段 | 用途 |
| --- | --- | --- | --- |
| `ix_ah_agents_model` | 普通 | `Model` Asc | 按模型档案关联查询 |
| `ix_ah_agents_enabled_updated` | 普通 | `Enabled` Asc, `UpdatedAt` Desc | 按启用状态过滤；按更新时间排序/增量读取 |

**字段**

| 字段 | 类型 | 可空 | 默认值 | 键 | 注释 | 索引 |
| --- | --- | --- | --- | --- | --- | --- |
| `Id` | varchar(64) | 否 | — | PK | 智能体标识（稳定主键） | — |
| `Name` | varchar(128) | 否 | '' | — | 显示名称 | — |
| `Description` | varchar(512) | 是 | — | — | 描述 | — |
| `Model` | varchar(64) | 否 | 'default' | — | 引用的模型档案名 | ix_ah_agents_model（普通） |
| `Instructions` | TEXT | 是 | — | — | 系统提示词/指令 | — |
| `Mode` | varchar(32) | 否 | 'execute' | — | 运行模式：execute/plan | — |
| `MaxIterations` | integer | 否 | 12 | — | 最大迭代轮数 | — |
| `MaxToolCalls` | integer | 否 | 40 | — | 单轮最大工具调用数 | — |
| `MaxToolResultChars` | integer | 否 | 32000 | — | 工具结果最大字符数 | — |
| `ToolTimeoutSeconds` | integer | 否 | 120 | — | 工具调用超时（秒） | — |
| `Temperature` | real | 是 | 0.3 | — | 采样温度 | — |
| `MaxOutputTokens` | integer | 是 | — | — | 最大输出 token 数 | — |
| `CompactionTokenBudget` | integer | 否 | 48000 | — | 上下文压缩 token 预算 | — |
| `EnableAgentMode` | bit | 否 | 1 | — | 是否启用 Agent 模式 | — |
| `EnableTodo` | bit | 否 | 1 | — | 是否启用待办工具 | — |
| `EnableMemory` | bit | 否 | 1 | — | 是否启用记忆 | — |
| `EnableSkills` | bit | 否 | 1 | — | 是否启用技能 | — |
| `EnableCompaction` | bit | 否 | 1 | — | 是否启用上下文压缩 | — |
| `ToolsJson` | TEXT | 是 | — | — | 工具选择 JSON | — |
| `SkillsJson` | TEXT | 是 | — | — | 技能选择 JSON | — |
| `McpServersJson` | TEXT | 是 | — | — | MCP 服务器白名单 JSON | — |
| `Enabled` | bit | 否 | 1 | — | 是否启用 | ix_ah_agents_enabled_updated（普通） |
| `IsDefault` | bit | 否 | 0 | — | 是否默认智能体 | — |
| `IsSystem` | bit | 否 | 0 | — | 是否系统内置（force 重置会还原） | — |
| `SeedSource` | varchar(192) | 是 | — | — | 种子来源：json / code:类名 | — |
| `UpdatedAt` | datetime | 否 | —（应用写入） | — | 更新时间（UTC，应用写入） | ix_ah_agents_enabled_updated（普通） |

## `ah_tools`

**表注释：** 工具配置

**索引**

| 索引名 | 类型 | 字段 | 用途 |
| --- | --- | --- | --- |
| `ix_ah_tools_kind` | 普通 | `Kind` Asc | 按配置种类过滤；按工具模式匹配审批规则 |
| `ix_ah_tools_category` | 普通 | `Category` Asc | 按分类过滤；按工具模式匹配审批规则 |

**字段**

| 字段 | 类型 | 可空 | 默认值 | 键 | 注释 | 索引 |
| --- | --- | --- | --- | --- | --- | --- |
| `Name` | varchar(128) | 否 | — | PK | 工具或模块名 | — |
| `Kind` | varchar(32) | 否 | 'module' | — | module/tool | ix_ah_tools_kind（普通） |
| `Category` | varchar(32) | 否 | 'general' | — | 工具分类 | ix_ah_tools_category（普通） |
| `Enabled` | bit | 否 | 1 | — | 是否启用 | — |
| `Description` | varchar(512) | 是 | — | — | 描述 | — |
| `SettingsJson` | TEXT | 是 | — | — | 工具设置 JSON | — |
| `IsSystem` | bit | 否 | 0 | — | 是否系统内置 | — |
| `SeedSource` | varchar(192) | 是 | — | — | 种子来源：json / code:类名 | — |
| `UpdatedAt` | datetime | 否 | —（应用写入） | — | 更新时间（UTC，应用写入） | — |

## `ah_mcp_servers`

**表注释：** MCP 服务器配置

**索引**

| 索引名 | 类型 | 字段 | 用途 |
| --- | --- | --- | --- |
| `ix_ah_mcp_servers_transport` | 普通 | `Transport` Asc | 按 MCP 传输方式过滤 |
| `ix_ah_mcp_servers_enabled` | 普通 | `Enabled` Asc | 按启用状态过滤 |

**字段**

| 字段 | 类型 | 可空 | 默认值 | 键 | 注释 | 索引 |
| --- | --- | --- | --- | --- | --- | --- |
| `Name` | varchar(64) | 否 | — | PK | 服务器名 | — |
| `Transport` | varchar(16) | 否 | 'stdio' | — | 传输方式：stdio/http | ix_ah_mcp_servers_transport（普通） |
| `Command` | varchar(256) | 是 | — | — | stdio 启动命令 | — |
| `ArgsJson` | TEXT | 是 | — | — | 命令参数 JSON 数组 | — |
| `EnvJson` | TEXT | 是 | — | — | 环境变量 JSON 对象 | — |
| `Cwd` | varchar(512) | 是 | — | — | stdio 工作目录 | — |
| `Source` | varchar(16) | 否 | 'manual' | — | 配置来源 | — |
| `Description` | varchar(512) | 是 | — | — | 说明/禁用原因 | — |
| `Url` | varchar(512) | 是 | — | — | HTTP 端点 | — |
| `HeadersJson` | TEXT | 是 | — | — | HTTP 头 JSON 对象 | — |
| `Enabled` | bit | 否 | 1 | — | 是否启用 | ix_ah_mcp_servers_enabled（普通） |
| `RequireApproval` | bit | 否 | 0 | — | 调用是否需要审批 | — |
| `Required` | bit | 否 | 0 | — | 是否必需（失败阻断启动） | — |
| `TimeoutSeconds` | integer | 否 | 60 | — | 调用超时（秒） | — |
| `ReconnectEnabled` | bit | 否 | 1 | — | 进程退出后自动重连 | — |
| `MaxReconnectAttempts` | integer | 否 | 5 | — | 最大重连次数 | — |
| `ReconnectBaseDelayMs` | integer | 否 | 1000 | — | 首次重连等待毫秒 | — |
| `ReconnectMaxDelayMs` | integer | 否 | 30000 | — | 重连等待上限毫秒 | — |
| `MaxOutputChars` | integer | 否 | 100000 | — | 工具输出最大字符数 | — |
| `ToolAllowJson` | TEXT | 是 | — | — | 工具白名单 JSON | — |
| `ToolDenyJson` | TEXT | 是 | — | — | 工具黑名单 JSON | — |
| `ExposeResourcesAsTools` | bit | 否 | 0 | — | 是否把资源暴露为工具 | — |
| `ExposePromptsAsTools` | bit | 否 | 0 | — | 是否把提示词暴露为工具 | — |
| `IsSystem` | bit | 否 | 0 | — | 是否系统内置 | — |
| `SeedSource` | varchar(192) | 是 | — | — | 种子来源：json / code:类名 | — |
| `UpdatedAt` | datetime | 否 | —（应用写入） | — | 更新时间（UTC，应用写入） | — |

## `ah_skills`

**表注释：** 技能配置

**索引**

| 索引名 | 类型 | 字段 | 用途 |
| --- | --- | --- | --- |
| `ix_ah_skills_kind` | 普通 | `Kind` Asc | 按配置种类过滤 |
| `ix_ah_skills_enabled` | 普通 | `Enabled` Asc | 按启用状态过滤 |

**字段**

| 字段 | 类型 | 可空 | 默认值 | 键 | 注释 | 索引 |
| --- | --- | --- | --- | --- | --- | --- |
| `Name` | varchar(128) | 否 | — | PK | 技能名 | — |
| `Kind` | varchar(16) | 否 | 'directory' | — | directory/inline | ix_ah_skills_kind（普通） |
| `Path` | varchar(512) | 是 | — | — | 技能目录/文件路径 | — |
| `Description` | varchar(512) | 是 | — | — | 描述 | — |
| `Body` | TEXT | 是 | — | — | 内联技能正文 | — |
| `Enabled` | bit | 否 | 1 | — | 是否启用 | ix_ah_skills_enabled（普通） |
| `IsSystem` | bit | 否 | 0 | — | 是否系统内置 | — |
| `SeedSource` | varchar(192) | 是 | — | — | 种子来源：json / code:类名 | — |
| `UpdatedAt` | datetime | 否 | —（应用写入） | — | 更新时间（UTC，应用写入） | — |

## `ah_models`

**表注释：** 模型档案

**索引**

| 索引名 | 类型 | 字段 | 用途 |
| --- | --- | --- | --- |
| `ix_ah_models_provider` | 普通 | `Provider` Asc | 按模型提供方过滤；按模型档案关联查询 |
| `ix_ah_models_enabled` | 普通 | `Enabled` Asc | 按启用状态过滤；按模型档案关联查询 |

**字段**

| 字段 | 类型 | 可空 | 默认值 | 键 | 注释 | 索引 |
| --- | --- | --- | --- | --- | --- | --- |
| `Name` | varchar(64) | 否 | — | PK | 模型档案名 | — |
| `Provider` | varchar(32) | 否 | 'openai' | — | 提供方：openai/azure-openai/deepseek/ollama/mock | ix_ah_models_provider（普通） |
| `Model` | varchar(128) | 否 | 'gpt-4o-mini' | — | 模型名 | — |
| `BaseUrl` | varchar(512) | 是 | — | — | API 基地址 | — |
| `ApiVersion` | varchar(32) | 是 | — | — | Azure API 版本 | — |
| `TimeoutSeconds` | integer | 否 | 180 | — | 请求超时（秒） | — |
| `MaxRetries` | integer | 否 | 2 | — | 最大重试次数 | — |
| `ApiKeyEnv` | varchar(128) | 是 | — | — | 密钥环境变量名（不存密钥） | — |
| `ApiKeyCipher` | TEXT | 是 | — | — | API Key 密文（AES-GCM，不存明文） | — |
| `ExtraHeadersJson` | TEXT | 是 | — | — | 额外请求头 JSON | — |
| `Description` | varchar(512) | 是 | — | — | 描述 | — |
| `Enabled` | bit | 否 | 1 | — | 是否启用 | ix_ah_models_enabled（普通） |
| `IsDefault` | bit | 否 | 0 | — | 是否默认模型 | — |
| `IsSystem` | bit | 否 | 0 | — | 是否系统内置 | — |
| `SupportsVision` | bit | 是 | — | — | 是否支持图片输入（null 表示按厂商默认） | — |
| `SeedSource` | varchar(192) | 是 | — | — | 种子来源：json / code:类名 | — |
| `UpdatedAt` | datetime | 否 | —（应用写入） | — | 更新时间（UTC，应用写入） | — |

## `ah_sessions`

**表注释：** 会话

**索引**

| 索引名 | 类型 | 字段 | 用途 |
| --- | --- | --- | --- |
| `ix_ah_sessions_updated` | 普通 | `UpdatedAt` Desc | 按更新时间排序/增量读取 |
| `ix_ah_sessions_owner_updated` | 普通 | `OwnerUserId` Asc, `UpdatedAt` Desc | 按更新时间排序/增量读取 |

**字段**

| 字段 | 类型 | 可空 | 默认值 | 键 | 注释 | 索引 |
| --- | --- | --- | --- | --- | --- | --- |
| `SessionId` | varchar(64) | 否 | — | PK | 会话 ID | — |
| `Title` | varchar(200) | 否 | '' | — | 会话标题 | — |
| `MessageCount` | integer | 否 | 0 | — | 消息条数 | — |
| `TokenEstimate` | bigint | 否 | 0 | — | 估算 token 数 | — |
| `CreatedAt` | datetime | 否 | —（应用写入） | — | 创建时间（UTC） | — |
| `UpdatedAt` | datetime | 否 | —（应用写入） | — | 更新时间（UTC） | ix_ah_sessions_updated（普通）<br>ix_ah_sessions_owner_updated（普通） |
| `OwnerUserId` | varchar(64) | 是 | — | — | 所属用户 ID；NULL 为历史共享会话 | ix_ah_sessions_owner_updated（普通） |
| `PayloadJson` | TEXT | 否 | — | — | 完整会话 JSON | — |

## `ah_approval_rules`

**表注释：** 审批规则

**索引**

| 索引名 | 类型 | 字段 | 用途 |
| --- | --- | --- | --- |
| `ix_ah_approval_rules_tool` | 普通 | `ToolPattern` Asc | 按工具模式匹配审批规则 |
| `ix_ah_approval_rules_category` | 普通 | `Category` Asc | 按分类过滤 |

**字段**

| 字段 | 类型 | 可空 | 默认值 | 键 | 注释 | 索引 |
| --- | --- | --- | --- | --- | --- | --- |
| `Id` | integer | 否 | — | PK / 自增 | 自增主键 | — |
| `ToolPattern` | varchar(128) | 是 | — | — | 工具名匹配模式（支持 *） | ix_ah_approval_rules_tool（普通） |
| `Category` | varchar(32) | 是 | — | — | 工具分类 | ix_ah_approval_rules_category（普通） |
| `Decision` | varchar(16) | 否 | 'allow' | — | allow/deny | — |
| `IsSystem` | bit | 否 | 0 | — | 是否系统内置 | — |
| `SeedSource` | varchar(192) | 是 | — | — | 种子来源：code:类名 | — |
| `CreatedAt` | datetime | 否 | —（应用写入） | — | 创建时间（UTC，应用写入） | — |

## `ah_meta`

**表注释：** 元数据

**索引：** 无（主键除外）

**字段**

| 字段 | 类型 | 可空 | 默认值 | 键 | 注释 | 索引 |
| --- | --- | --- | --- | --- | --- | --- |
| `Key` | varchar(128) | 否 | — | PK | 元数据键 | — |
| `Value` | TEXT | 是 | — | — | 元数据值 | — |
| `UpdatedAt` | datetime | 否 | —（应用写入） | — | 更新时间（UTC，应用写入） | — |

## `ah_users`

**表注释：** 本地账号

**索引**

| 索引名 | 类型 | 字段 | 用途 |
| --- | --- | --- | --- |
| `ux_ah_users_username` | 唯一 | `Username` Asc | 唯一约束，防止重复写入；按用户过滤会话/日志/授权 |
| `ix_ah_users_enabled` | 普通 | `Enabled` Asc | 按用户过滤会话/日志/授权；按启用状态过滤 |

**字段**

| 字段 | 类型 | 可空 | 默认值 | 键 | 注释 | 索引 |
| --- | --- | --- | --- | --- | --- | --- |
| `Id` | varchar(64) | 否 | — | PK | 用户 ID | — |
| `Username` | varchar(64) | 否 | '' | — | 登录名（唯一） | ux_ah_users_username（唯一） |
| `DisplayName` | varchar(128) | 否 | '' | — | 显示名 | — |
| `PasswordHash` | varchar(512) | 否 | '' | — | PBKDF2 密码哈希 | — |
| `PasswordSalt` | varchar(256) | 否 | '' | — | 密码盐 | — |
| `PasswordIterations` | integer | 否 | 120000 | — | PBKDF2 迭代次数 | — |
| `MustChangePassword` | bit | 否 | 0 | — | 是否强制下次登录改密 | — |
| `Enabled` | bit | 否 | 1 | — | 是否启用 | ix_ah_users_enabled（普通） |
| `SecurityStamp` | varchar(64) | 否 | '' | — | 安全戳（改密轮换） | — |
| `CreatedAt` | datetime | 否 | —（应用写入） | — | 创建时间（UTC，应用写入） | — |
| `UpdatedAt` | datetime | 否 | —（应用写入） | — | 更新时间（UTC，应用写入） | — |
| `LastLoginAt` | datetime | 是 | —（应用写入） | — | 最近登录时间（UTC） | — |
| `FailedCount` | integer | 否 | 0 | — | 连续登录失败次数 | — |
| `LockoutUntil` | datetime | 是 | —（应用写入） | — | 锁定截止时间（UTC） | — |
| `PasswordChangedAt` | datetime | 是 | —（应用写入） | — | 最近改密时间（UTC） | — |

## `ah_roles`

**表注释：** 角色

**索引**

| 索引名 | 类型 | 字段 | 用途 |
| --- | --- | --- | --- |
| `ux_ah_roles_name` | 唯一 | `Name` Asc | 唯一约束，防止重复写入；按角色查询关联数据 |
| `ix_ah_roles_enabled` | 普通 | `Enabled` Asc | 按启用状态过滤；按角色查询关联数据 |

**字段**

| 字段 | 类型 | 可空 | 默认值 | 键 | 注释 | 索引 |
| --- | --- | --- | --- | --- | --- | --- |
| `Id` | varchar(64) | 否 | — | PK | 角色 ID | — |
| `Name` | varchar(64) | 否 | '' | — | 角色名（唯一） | ux_ah_roles_name（唯一） |
| `DisplayName` | varchar(128) | 否 | '' | — | 显示名 | — |
| `Description` | varchar(512) | 是 | — | — | 描述 | — |
| `IsBuiltin` | bit | 否 | 0 | — | 是否内置角色 | — |
| `Enabled` | bit | 否 | 1 | — | 是否启用 | ix_ah_roles_enabled（普通） |
| `DataScope` | varchar(16) | 否 | 'all' | — | 数据范围：all/self | — |
| `CreatedAt` | datetime | 否 | —（应用写入） | — | 创建时间（UTC，应用写入） | — |
| `UpdatedAt` | datetime | 否 | —（应用写入） | — | 更新时间（UTC，应用写入） | — |

## `ah_user_roles`

**表注释：** 用户-角色关联

**索引**

| 索引名 | 类型 | 字段 | 用途 |
| --- | --- | --- | --- |
| `ux_ah_user_roles_user_role` | 唯一 | `UserId` Asc, `RoleId` Asc | 唯一约束，防止重复写入；按用户过滤会话/日志/授权；按角色查询关联数据 |
| `ix_ah_user_roles_role` | 普通 | `RoleId` Asc | 按用户过滤会话/日志/授权；按角色查询关联数据 |

**字段**

| 字段 | 类型 | 可空 | 默认值 | 键 | 注释 | 索引 |
| --- | --- | --- | --- | --- | --- | --- |
| `Id` | integer | 否 | — | PK / 自增 | 自增主键 | — |
| `UserId` | varchar(64) | 否 | — | — | 用户 ID | ux_ah_user_roles_user_role（唯一） |
| `RoleId` | varchar(64) | 否 | — | — | 角色 ID | ux_ah_user_roles_user_role（唯一）<br>ix_ah_user_roles_role（普通） |

## `ah_role_permissions`

**表注释：** 角色-权限关联

**索引**

| 索引名 | 类型 | 字段 | 用途 |
| --- | --- | --- | --- |
| `ux_ah_role_permissions_role_perm` | 唯一 | `RoleId` Asc, `PermissionCode` Asc | 唯一约束，防止重复写入；按角色查询关联数据；按权限码反查角色 |
| `ix_ah_role_permissions_perm` | 普通 | `PermissionCode` Asc | 按角色查询关联数据；按权限码反查角色 |

**字段**

| 字段 | 类型 | 可空 | 默认值 | 键 | 注释 | 索引 |
| --- | --- | --- | --- | --- | --- | --- |
| `Id` | integer | 否 | — | PK / 自增 | 自增主键 | — |
| `RoleId` | varchar(64) | 否 | — | — | 角色 ID | ux_ah_role_permissions_role_perm（唯一） |
| `PermissionCode` | varchar(64) | 否 | — | — | 权限码 | ux_ah_role_permissions_role_perm（唯一）<br>ix_ah_role_permissions_perm（普通） |

## `ah_menus`

**表注释：** 菜单与权限节点

**索引**

| 索引名 | 类型 | 字段 | 用途 |
| --- | --- | --- | --- |
| `ix_ah_menus_parent` | 普通 | `ParentCode` Asc | 菜单/角色继承的父子关系查询；按菜单/权限码反查授权 |
| `ix_ah_menus_type` | 普通 | `Type` Asc | 按节点类型过滤；按菜单/权限码反查授权 |

**字段**

| 字段 | 类型 | 可空 | 默认值 | 键 | 注释 | 索引 |
| --- | --- | --- | --- | --- | --- | --- |
| `Code` | varchar(64) | 否 | — | PK | 节点/权限码 | — |
| `Name` | varchar(128) | 否 | '' | — | 显示名 | — |
| `Type` | varchar(16) | 否 | 'button' | — | 节点类型：directory/page/button | ix_ah_menus_type（普通） |
| `ParentCode` | varchar(64) | 是 | — | — | 父节点 Code | ix_ah_menus_parent（普通） |
| `Route` | varchar(128) | 是 | — | — | 前端路由 | — |
| `Component` | varchar(64) | 是 | — | — | 前端组件标识 | — |
| `Icon` | varchar(64) | 是 | — | — | 图标名 | — |
| `Sort` | integer | 否 | 0 | — | 排序值 | — |
| `Description` | varchar(512) | 是 | — | — | 描述 | — |
| `Visible` | bit | 否 | 1 | — | 是否可见 | — |
| `Enabled` | bit | 否 | 1 | — | 是否启用 | — |
| `IsSystem` | bit | 否 | 0 | — | 是否系统内置 | — |
| `SeedSource` | varchar(192) | 是 | — | — | 种子来源：json / code:类名 | — |
| `UpdatedAt` | datetime | 否 | —（应用写入） | — | 更新时间（UTC，应用写入） | — |

## `ah_user_menus`

**表注释：** 用户级菜单授权

**索引**

| 索引名 | 类型 | 字段 | 用途 |
| --- | --- | --- | --- |
| `ux_ah_user_menus_user_menu` | 唯一 | `UserId` Asc, `MenuCode` Asc | 唯一约束，防止重复写入；按用户过滤会话/日志/授权；按菜单/权限码反查授权 |
| `ix_ah_user_menus_menu` | 普通 | `MenuCode` Asc | 按用户过滤会话/日志/授权；按菜单/权限码反查授权 |

**字段**

| 字段 | 类型 | 可空 | 默认值 | 键 | 注释 | 索引 |
| --- | --- | --- | --- | --- | --- | --- |
| `Id` | integer | 否 | — | PK / 自增 | 自增主键 | — |
| `UserId` | varchar(64) | 否 | — | — | 用户 ID | ux_ah_user_menus_user_menu（唯一） |
| `MenuCode` | varchar(64) | 否 | — | — | 菜单/权限码 | ux_ah_user_menus_user_menu（唯一）<br>ix_ah_user_menus_menu（普通） |
| `Effect` | varchar(8) | 否 | 'allow' | — | allow/deny | — |

## `ah_role_menus`

**表注释：** 角色-菜单关联

**索引**

| 索引名 | 类型 | 字段 | 用途 |
| --- | --- | --- | --- |
| `ux_ah_role_menus_role_menu` | 唯一 | `RoleId` Asc, `MenuCode` Asc | 唯一约束，防止重复写入；按菜单/权限码反查授权；按角色查询关联数据 |
| `ix_ah_role_menus_menu` | 普通 | `MenuCode` Asc | 按菜单/权限码反查授权；按角色查询关联数据 |

**字段**

| 字段 | 类型 | 可空 | 默认值 | 键 | 注释 | 索引 |
| --- | --- | --- | --- | --- | --- | --- |
| `Id` | integer | 否 | — | PK / 自增 | 自增主键 | — |
| `RoleId` | varchar(64) | 否 | — | — | 角色 ID | ux_ah_role_menus_role_menu（唯一） |
| `MenuCode` | varchar(64) | 否 | — | — | 菜单/权限码 | ux_ah_role_menus_role_menu（唯一）<br>ix_ah_role_menus_menu（普通） |

## `ah_role_parents`

**表注释：** 角色继承

**索引**

| 索引名 | 类型 | 字段 | 用途 |
| --- | --- | --- | --- |
| `ux_ah_role_parents_role_parent` | 唯一 | `RoleId` Asc, `ParentRoleId` Asc | 唯一约束，防止重复写入；菜单/角色继承的父子关系查询；按角色查询关联数据 |
| `ix_ah_role_parents_parent` | 普通 | `ParentRoleId` Asc | 菜单/角色继承的父子关系查询；按角色查询关联数据 |

**字段**

| 字段 | 类型 | 可空 | 默认值 | 键 | 注释 | 索引 |
| --- | --- | --- | --- | --- | --- | --- |
| `Id` | integer | 否 | — | PK / 自增 | 自增主键 | — |
| `RoleId` | varchar(64) | 否 | — | — | 子角色 ID | ux_ah_role_parents_role_parent（唯一） |
| `ParentRoleId` | varchar(64) | 否 | — | — | 父角色 ID | ux_ah_role_parents_role_parent（唯一）<br>ix_ah_role_parents_parent（普通） |

## `ah_auth_sessions`

**表注释：** 认证会话

**索引**

| 索引名 | 类型 | 字段 | 用途 |
| --- | --- | --- | --- |
| `ux_ah_auth_sessions_refresh_hash` | 唯一 | `RefreshTokenHash` Asc | 唯一约束，防止重复写入；刷新令牌轮换/校验 |
| `ix_ah_auth_sessions_user` | 普通 | `UserId` Asc | 按用户过滤会话/日志/授权 |
| `ix_ah_auth_sessions_expires` | 普通 | `ExpiresAt` Asc | 过期会话清理 |
| `ix_ah_auth_sessions_user_revoked` | 普通 | `UserId` Asc, `RevokedAt` Asc | 按用户过滤会话/日志/授权 |

**字段**

| 字段 | 类型 | 可空 | 默认值 | 键 | 注释 | 索引 |
| --- | --- | --- | --- | --- | --- | --- |
| `Id` | varchar(64) | 否 | — | PK | 会话 ID（JWT sid） | — |
| `UserId` | varchar(64) | 否 | — | — | 用户 ID | ix_ah_auth_sessions_user（普通）<br>ix_ah_auth_sessions_user_revoked（普通） |
| `Username` | varchar(64) | 否 | '' | — | 用户名快照 | — |
| `RefreshTokenHash` | varchar(128) | 否 | '' | — | 刷新令牌 SHA-256 摘要 | ux_ah_auth_sessions_refresh_hash（唯一） |
| `CreatedAt` | datetime | 否 | —（应用写入） | — | 创建时间（UTC） | — |
| `LastSeenAt` | datetime | 否 | —（应用写入） | — | 最近活跃时间（UTC） | — |
| `ExpiresAt` | datetime | 否 | —（应用写入） | — | 刷新令牌过期时间（UTC） | ix_ah_auth_sessions_expires（普通） |
| `RevokedAt` | datetime | 是 | —（应用写入） | — | 撤销时间（UTC） | ix_ah_auth_sessions_user_revoked（普通） |
| `Ip` | varchar(64) | 是 | — | — | 登录 IP | — |
| `UserAgent` | varchar(256) | 是 | — | — | 登录 User-Agent | — |

## `ah_auth_audit`

**表注释：** 安全审计与登录日志

**索引**

| 索引名 | 类型 | 字段 | 用途 |
| --- | --- | --- | --- |
| `ix_ah_auth_audit_at` | 普通 | `At` Desc | 按时间范围过滤、倒序展示与保留期清理 |
| `ix_ah_auth_audit_category_at` | 普通 | `Category` Asc, `At` Desc | 按时间范围过滤、倒序展示与保留期清理；按分类过滤 |
| `ix_ah_auth_audit_user` | 普通 | `UserId` Asc | 按用户过滤会话/日志/授权 |
| `ix_ah_auth_audit_trace` | 普通 | `TraceId` Asc | 按 TraceId 关联异常/操作/登录日志 |
| `ix_ah_auth_audit_action` | 普通 | `Action` Asc | 查询辅助索引 |

**字段**

| 字段 | 类型 | 可空 | 默认值 | 键 | 注释 | 索引 |
| --- | --- | --- | --- | --- | --- | --- |
| `Id` | integer | 否 | — | PK / 自增 | 自增主键 | — |
| `At` | datetime | 否 | —（应用写入） | — | 事件时间（UTC） | ix_ah_auth_audit_at（普通）<br>ix_ah_auth_audit_category_at（普通） |
| `Category` | varchar(16) | 否 | 'auth' | — | 类别：auth/permission | ix_ah_auth_audit_category_at（普通） |
| `Action` | varchar(48) | 否 | '' | — | 事件动作，如 login.success | ix_ah_auth_audit_action（普通） |
| `Success` | bit | 否 | 1 | — | 是否成功 | — |
| `UserId` | varchar(64) | 是 | — | — | 目标用户 ID | ix_ah_auth_audit_user（普通） |
| `Username` | varchar(64) | 是 | — | — | 目标用户名 | — |
| `ActorId` | varchar(64) | 是 | — | — | 操作者用户 ID | — |
| `ActorName` | varchar(64) | 是 | — | — | 操作者用户名 | — |
| `TargetType` | varchar(32) | 是 | — | — | 目标类型：user/role/menu/session | — |
| `TargetId` | varchar(64) | 是 | — | — | 目标 ID | — |
| `Detail` | varchar(512) | 是 | — | — | 人类可读摘要 | — |
| `Reason` | varchar(512) | 是 | — | — | 失败原因 | — |
| `Ip` | varchar(64) | 是 | — | — | 客户端 IP | — |
| `UserAgent` | varchar(512) | 是 | — | — | 客户端 User-Agent | — |
| `TraceId` | varchar(64) | 是 | — | — | 关联 TraceId | ix_ah_auth_audit_trace（普通） |

## `ah_password_history`

**表注释：** 密码历史

**索引**

| 索引名 | 类型 | 字段 | 用途 |
| --- | --- | --- | --- |
| `ix_ah_password_history_user_created` | 普通 | `UserId` Asc, `CreatedAt` Desc | 按用户过滤会话/日志/授权；按创建时间排序 |

**字段**

| 字段 | 类型 | 可空 | 默认值 | 键 | 注释 | 索引 |
| --- | --- | --- | --- | --- | --- | --- |
| `Id` | integer | 否 | — | PK / 自增 | 自增主键 | — |
| `UserId` | varchar(64) | 否 | — | — | 用户 ID | ix_ah_password_history_user_created（普通） |
| `PasswordHash` | varchar(512) | 否 | '' | — | 历史密码哈希 | — |
| `PasswordSalt` | varchar(256) | 否 | '' | — | 历史密码盐 | — |
| `PasswordIterations` | integer | 否 | 120000 | — | PBKDF2 迭代次数 | — |
| `CreatedAt` | datetime | 否 | —（应用写入） | — | 创建时间（UTC） | ix_ah_password_history_user_created（普通） |

## `ah_error_logs`

**表注释：** 异常日志

**索引**

| 索引名 | 类型 | 字段 | 用途 |
| --- | --- | --- | --- |
| `ix_ah_error_logs_at` | 普通 | `At` Desc | 按时间范围过滤、倒序展示与保留期清理 |
| `ix_ah_error_logs_trace` | 普通 | `TraceId` Asc | 按 TraceId 关联异常/操作/登录日志 |
| `ix_ah_error_logs_level_at` | 普通 | `Level` Asc, `At` Desc | 按时间范围过滤、倒序展示与保留期清理；按日志级别过滤 |
| `ix_ah_error_logs_user` | 普通 | `UserId` Asc | 按用户过滤会话/日志/授权 |

**字段**

| 字段 | 类型 | 可空 | 默认值 | 键 | 注释 | 索引 |
| --- | --- | --- | --- | --- | --- | --- |
| `Id` | integer | 否 | — | PK / 自增 | 自增主键 | — |
| `At` | datetime | 否 | —（应用写入） | — | 发生时间（UTC） | ix_ah_error_logs_at（普通）<br>ix_ah_error_logs_level_at（普通） |
| `Level` | varchar(16) | 否 | 'error' | — | 级别：error/warning | ix_ah_error_logs_level_at（普通） |
| `TraceId` | varchar(64) | 是 | — | — | 关联 TraceId | ix_ah_error_logs_trace（普通） |
| `ExceptionType` | varchar(256) | 否 | '' | — | 异常类型全名 | — |
| `Message` | varchar(1000) | 否 | '' | — | 异常消息（截断） | — |
| `StackTrace` | TEXT | 是 | — | — | 异常堆栈（截断） | — |
| `Method` | varchar(8) | 否 | 'GET' | — | HTTP 方法 | — |
| `Path` | varchar(512) | 否 | '' | — | 请求路径 | — |
| `QueryString` | varchar(1024) | 是 | — | — | 脱敏后的查询串 | — |
| `Parameters` | varchar(2000) | 是 | — | — | 脱敏参数摘要 | — |
| `StatusCode` | integer | 否 | 500 | — | 返回状态码 | — |
| `DurationMs` | real | 否 | 0 | — | 请求耗时（毫秒） | — |
| `UserId` | varchar(64) | 是 | — | — | 用户 ID | ix_ah_error_logs_user（普通） |
| `Username` | varchar(64) | 是 | — | — | 用户名 | — |
| `Ip` | varchar(64) | 是 | — | — | 客户端 IP | — |
| `UserAgent` | varchar(512) | 是 | — | — | 客户端 User-Agent | — |

## `ah_operation_logs`

**表注释：** 操作日志

**索引**

| 索引名 | 类型 | 字段 | 用途 |
| --- | --- | --- | --- |
| `ix_ah_operation_logs_at` | 普通 | `At` Desc | 按时间范围过滤、倒序展示与保留期清理 |
| `ix_ah_operation_logs_trace` | 普通 | `TraceId` Asc | 按 TraceId 关联异常/操作/登录日志 |
| `ix_ah_operation_logs_module_action_at` | 普通 | `Module` Asc, `Action` Asc, `At` Desc | 按时间范围过滤、倒序展示与保留期清理；按模块+动作过滤操作日志 |
| `ix_ah_operation_logs_user` | 普通 | `UserId` Asc | 按用户过滤会话/日志/授权 |
| `ix_ah_operation_logs_result_at` | 普通 | `Success` Asc, `At` Desc | 按时间范围过滤、倒序展示与保留期清理；按成功/失败结果过滤 |

**字段**

| 字段 | 类型 | 可空 | 默认值 | 键 | 注释 | 索引 |
| --- | --- | --- | --- | --- | --- | --- |
| `Id` | integer | 否 | — | PK / 自增 | 自增主键 | — |
| `At` | datetime | 否 | —（应用写入） | — | 发生时间（UTC） | ix_ah_operation_logs_at（普通）<br>ix_ah_operation_logs_module_action_at（普通）<br>ix_ah_operation_logs_result_at（普通） |
| `Level` | varchar(16) | 否 | 'info' | — | 级别：info/warning/error | — |
| `TraceId` | varchar(64) | 是 | — | — | 关联 TraceId | ix_ah_operation_logs_trace（普通） |
| `Module` | varchar(64) | 否 | '' | — | 业务模块 | ix_ah_operation_logs_module_action_at（普通） |
| `Action` | varchar(64) | 否 | '' | — | 操作动作 | ix_ah_operation_logs_module_action_at（普通） |
| `Target` | varchar(256) | 是 | — | — | 操作目标 | — |
| `Method` | varchar(8) | 否 | 'POST' | — | HTTP 方法 | — |
| `Path` | varchar(512) | 否 | '' | — | 请求路径 | — |
| `QueryString` | varchar(1024) | 是 | — | — | 脱敏后的查询串 | — |
| `Parameters` | varchar(2000) | 是 | — | — | 脱敏参数摘要 | — |
| `StatusCode` | integer | 否 | 0 | — | 返回状态码 | — |
| `Success` | bit | 否 | 0 | — | 是否成功 | ix_ah_operation_logs_result_at（普通） |
| `DurationMs` | real | 否 | 0 | — | 请求耗时（毫秒） | — |
| `UserId` | varchar(64) | 是 | — | — | 用户 ID | ix_ah_operation_logs_user（普通） |
| `Username` | varchar(64) | 是 | — | — | 用户名 | — |
| `Ip` | varchar(64) | 是 | — | — | 客户端 IP | — |
| `UserAgent` | varchar(512) | 是 | — | — | 客户端 User-Agent | — |
| `ErrorMessage` | varchar(1000) | 是 | — | — | 失败错误摘要 | — |

## `ah_dict_types`

**表注释：** 字典类型

**索引**

| 索引名 | 类型 | 字段 | 用途 |
| --- | --- | --- | --- |
| `ix_ah_dict_types_enabled_sort` | 普通 | `Enabled` Asc, `Sort` Asc | 按启用状态过滤；按节点类型过滤 |

**字段**

| 字段 | 类型 | 可空 | 默认值 | 键 | 注释 | 索引 |
| --- | --- | --- | --- | --- | --- | --- |
| `Code` | varchar(64) | 否 | — | PK | 字典类型编码（稳定自然键） | — |
| `Name` | varchar(128) | 否 | '' | — | 显示名称 | — |
| `Description` | varchar(512) | 是 | — | — | 说明 | — |
| `IsTree` | bit | 否 | 0 | — | 是否树形字典 | — |
| `Sort` | integer | 否 | 0 | — | 排序值 | ix_ah_dict_types_enabled_sort（普通） |
| `Enabled` | bit | 否 | 1 | — | 是否启用 | ix_ah_dict_types_enabled_sort（普通） |
| `IsSystem` | bit | 否 | 0 | — | 是否系统内置（force 重置会还原） | — |
| `SeedSource` | varchar(192) | 是 | — | — | 种子来源：json / code:类名 | — |
| `UpdatedAt` | datetime | 否 | —（应用写入） | — | 更新时间（UTC） | — |

## `ah_dict_items`

**表注释：** 字典项

**索引**

| 索引名 | 类型 | 字段 | 用途 |
| --- | --- | --- | --- |
| `ux_ah_dict_items_type_value` | 唯一 | `TypeCode` Asc, `Value` Asc | 唯一约束，防止重复写入；按节点类型过滤 |
| `ix_ah_dict_items_type_sort` | 普通 | `TypeCode` Asc, `Sort` Asc | 按节点类型过滤 |

**字段**

| 字段 | 类型 | 可空 | 默认值 | 键 | 注释 | 索引 |
| --- | --- | --- | --- | --- | --- | --- |
| `Id` | integer | 否 | — | PK / 自增 | 自增主键 | — |
| `TypeCode` | varchar(64) | 否 | — | — | 所属字典类型编码 | ux_ah_dict_items_type_value（唯一）<br>ix_ah_dict_items_type_sort（普通） |
| `Value` | varchar(128) | 否 | — | — | 字典值（稳定编码） | ux_ah_dict_items_type_value（唯一） |
| `Label` | varchar(128) | 否 | '' | — | 显示标签 | — |
| `ParentValue` | varchar(128) | 是 | — | — | 父级字典值（根节点为空） | — |
| `Level` | integer | 否 | 1 | — | 层级（从 1 开始） | — |
| `Path` | varchar(512) | 是 | — | — | 层级路径（/ 分隔） | — |
| `Sort` | integer | 否 | 0 | — | 排序值 | ix_ah_dict_items_type_sort（普通） |
| `TagColor` | varchar(32) | 是 | — | — | 标签颜色（CSS 颜色值或 Element Plus 主题色） | — |
| `Enabled` | bit | 否 | 1 | — | 是否启用 | — |
| `IsSystem` | bit | 否 | 0 | — | 是否系统内置（force 重置会还原） | — |
| `SeedSource` | varchar(192) | 是 | — | — | 种子来源：json / code:类名 | — |
| `Remark` | varchar(512) | 是 | — | — | 备注 | — |
| `UpdatedAt` | datetime | 否 | —（应用写入） | — | 更新时间（UTC） | — |

## `ah_sys_params`

**表注释：** 系统参数

**索引**

| 索引名 | 类型 | 字段 | 用途 |
| --- | --- | --- | --- |
| `ix_ah_sys_params_group_key` | 普通 | `GroupName` Asc, `Key` Asc | 查询辅助索引 |

**字段**

| 字段 | 类型 | 可空 | 默认值 | 键 | 注释 | 索引 |
| --- | --- | --- | --- | --- | --- | --- |
| `Key` | varchar(128) | 否 | — | PK | 参数键（稳定自然键） | ix_ah_sys_params_group_key（普通） |
| `GroupName` | varchar(64) | 否 | 'general' | — | 分组 | ix_ah_sys_params_group_key（普通） |
| `Name` | varchar(128) | 否 | '' | — | 显示名称 | — |
| `Value` | TEXT | 是 | — | — | 参数值（secret 类型为密文） | — |
| `ValueType` | varchar(16) | 否 | 'string' | — | 值类型：string/number/bool/json/secret | — |
| `Description` | varchar(512) | 是 | — | — | 说明 | — |
| `IsSystem` | bit | 否 | 0 | — | 是否系统内置（force 重置会还原） | — |
| `IsPublic` | bit | 否 | 0 | — | 是否前端可读 | — |
| `IsEditable` | bit | 否 | 1 | — | 是否允许运行时修改 | — |
| `SeedSource` | varchar(192) | 是 | — | — | 种子来源：json / code:类名 | — |
| `UpdatedAt` | datetime | 否 | —（应用写入） | — | 更新时间（UTC） | — |
| `UpdatedBy` | varchar(64) | 是 | — | — | 最后修改人 | — |

## 升级兼容说明

1. 新库按实体创建 `NOT NULL + DEFAULT`；已有库通过 `CodeFirst.InitTables` 只增列/建索引，不会重建表，历史行数据保留。
2. 历史上由 `ALTER TABLE ADD COLUMN` 增加的列（v5 菜单/角色启用标记、v6 用户锁定与数据范围、v7 `IsSystem`、v8 审计 `Reason/UserAgent/TraceId`）在已有库中物理上仍为可空且无 DDL 默认值；应用写入时始终赋非空值，回填逻辑已保证存量行为非空。新库则与实体一致为非空 + 默认值。
3. 唯一索引只加在业务上确定唯一的组合上（用户名、角色名、用户-角色、角色-权限、角色-菜单、用户-菜单、角色继承、刷新令牌摘要）；菜单路由允许自定义重复，因此不建唯一索引。
4. 索引使用 `IF NOT EXISTS` 语义创建，重复启动幂等；不会删除已有自定义索引。
