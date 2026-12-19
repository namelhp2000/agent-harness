-- SQL Server 建表脚本（静态快照，不连接数据库）
-- 由 SqlSugar 5.1.4.222 的 CodeFirst DDL 逻辑 + 当前实体注解生成；TEXT 列由应用启动后的
-- ApplySqlServerTextCompatibility 升级为 nvarchar(max)。
-- 实体、索引或默认值变更后需重新生成并在 docs/test-report.md 记录。
-- 关键校验：默认值只包一层引号；表名统一 ah_* 复数；主键约束名 PK_<table>_<column>。
SET NOCOUNT ON;
GO

-- AgentConfigEntity
CREATE TABLE [ah_agents](
[Id] nvarchar(64) NOT NULL  ,
[Name] nvarchar(128) NOT NULL  ,
[Description] nvarchar(512) NULL  ,
[Model] nvarchar(64) NOT NULL  ,
[Instructions] TEXT NULL  ,
[Mode] nvarchar(32) NOT NULL  ,
[MaxIterations] int NOT NULL  ,
[MaxToolCalls] int NOT NULL  ,
[MaxToolResultChars] int NOT NULL  ,
[ToolTimeoutSeconds] int NOT NULL  ,
[Temperature] float NULL  ,
[MaxOutputTokens] int NULL  ,
[CompactionTokenBudget] int NOT NULL  ,
[EnableAgentMode] bit NOT NULL  ,
[EnableTodo] bit NOT NULL  ,
[EnableMemory] bit NOT NULL  ,
[EnableSkills] bit NOT NULL  ,
[EnableCompaction] bit NOT NULL  ,
[ToolsJson] TEXT NULL  ,
[SkillsJson] TEXT NULL  ,
[McpServersJson] TEXT NULL  ,
[Enabled] bit NOT NULL  ,
[IsDefault] bit NOT NULL  ,
[IsSystem] bit NOT NULL  ,
[SeedSource] nvarchar(192) NULL  ,
[UpdatedAt] datetime NOT NULL  )
  alter table [ah_agents] ADD DEFAULT '' FOR [Name];
  alter table [ah_agents] ADD DEFAULT 'default' FOR [Model];
  alter table [ah_agents] ADD DEFAULT 'execute' FOR [Mode];
  alter table [ah_agents] ADD DEFAULT '12' FOR [MaxIterations];
  alter table [ah_agents] ADD DEFAULT '40' FOR [MaxToolCalls];
  alter table [ah_agents] ADD DEFAULT '32000' FOR [MaxToolResultChars];
  alter table [ah_agents] ADD DEFAULT '120' FOR [ToolTimeoutSeconds];
  alter table [ah_agents] ADD DEFAULT '0.3' FOR [Temperature];
  alter table [ah_agents] ADD DEFAULT '48000' FOR [CompactionTokenBudget];
  alter table [ah_agents] ADD DEFAULT '1' FOR [EnableAgentMode];
  alter table [ah_agents] ADD DEFAULT '1' FOR [EnableTodo];
  alter table [ah_agents] ADD DEFAULT '1' FOR [EnableMemory];
  alter table [ah_agents] ADD DEFAULT '1' FOR [EnableSkills];
  alter table [ah_agents] ADD DEFAULT '1' FOR [EnableCompaction];
  alter table [ah_agents] ADD DEFAULT '1' FOR [Enabled];
  alter table [ah_agents] ADD DEFAULT '0' FOR [IsDefault];
  alter table [ah_agents] ADD DEFAULT '0' FOR [IsSystem];
  ALTER TABLE [ah_agents] ADD CONSTRAINT [PK_ah_agents_Id] PRIMARY KEY([Id]);
  EXECUTE sp_addextendedproperty N'MS_Description', N'智能体档案', N'user', N'dbo', N'table', N'ah_agents', NULL, NULL;
  EXECUTE sp_addextendedproperty N'MS_Description', N'智能体标识（稳定主键）', N'user', N'dbo', N'table', N'ah_agents', N'column', N'Id';
  EXECUTE sp_addextendedproperty N'MS_Description', N'显示名称', N'user', N'dbo', N'table', N'ah_agents', N'column', N'Name';
  EXECUTE sp_addextendedproperty N'MS_Description', N'描述', N'user', N'dbo', N'table', N'ah_agents', N'column', N'Description';
  EXECUTE sp_addextendedproperty N'MS_Description', N'引用的模型档案名', N'user', N'dbo', N'table', N'ah_agents', N'column', N'Model';
  EXECUTE sp_addextendedproperty N'MS_Description', N'系统提示词/指令', N'user', N'dbo', N'table', N'ah_agents', N'column', N'Instructions';
  EXECUTE sp_addextendedproperty N'MS_Description', N'运行模式：execute/plan', N'user', N'dbo', N'table', N'ah_agents', N'column', N'Mode';
  EXECUTE sp_addextendedproperty N'MS_Description', N'最大迭代轮数', N'user', N'dbo', N'table', N'ah_agents', N'column', N'MaxIterations';
  EXECUTE sp_addextendedproperty N'MS_Description', N'单轮最大工具调用数', N'user', N'dbo', N'table', N'ah_agents', N'column', N'MaxToolCalls';
  EXECUTE sp_addextendedproperty N'MS_Description', N'工具结果最大字符数', N'user', N'dbo', N'table', N'ah_agents', N'column', N'MaxToolResultChars';
  EXECUTE sp_addextendedproperty N'MS_Description', N'工具调用超时（秒）', N'user', N'dbo', N'table', N'ah_agents', N'column', N'ToolTimeoutSeconds';
  EXECUTE sp_addextendedproperty N'MS_Description', N'采样温度', N'user', N'dbo', N'table', N'ah_agents', N'column', N'Temperature';
  EXECUTE sp_addextendedproperty N'MS_Description', N'最大输出 token 数', N'user', N'dbo', N'table', N'ah_agents', N'column', N'MaxOutputTokens';
  EXECUTE sp_addextendedproperty N'MS_Description', N'上下文压缩 token 预算', N'user', N'dbo', N'table', N'ah_agents', N'column', N'CompactionTokenBudget';
  EXECUTE sp_addextendedproperty N'MS_Description', N'是否启用 Agent 模式', N'user', N'dbo', N'table', N'ah_agents', N'column', N'EnableAgentMode';
  EXECUTE sp_addextendedproperty N'MS_Description', N'是否启用待办工具', N'user', N'dbo', N'table', N'ah_agents', N'column', N'EnableTodo';
  EXECUTE sp_addextendedproperty N'MS_Description', N'是否启用记忆', N'user', N'dbo', N'table', N'ah_agents', N'column', N'EnableMemory';
  EXECUTE sp_addextendedproperty N'MS_Description', N'是否启用技能', N'user', N'dbo', N'table', N'ah_agents', N'column', N'EnableSkills';
  EXECUTE sp_addextendedproperty N'MS_Description', N'是否启用上下文压缩', N'user', N'dbo', N'table', N'ah_agents', N'column', N'EnableCompaction';
  EXECUTE sp_addextendedproperty N'MS_Description', N'工具选择 JSON', N'user', N'dbo', N'table', N'ah_agents', N'column', N'ToolsJson';
  EXECUTE sp_addextendedproperty N'MS_Description', N'技能选择 JSON', N'user', N'dbo', N'table', N'ah_agents', N'column', N'SkillsJson';
  EXECUTE sp_addextendedproperty N'MS_Description', N'MCP 服务器白名单 JSON', N'user', N'dbo', N'table', N'ah_agents', N'column', N'McpServersJson';
  EXECUTE sp_addextendedproperty N'MS_Description', N'是否启用', N'user', N'dbo', N'table', N'ah_agents', N'column', N'Enabled';
  EXECUTE sp_addextendedproperty N'MS_Description', N'是否默认智能体', N'user', N'dbo', N'table', N'ah_agents', N'column', N'IsDefault';
  EXECUTE sp_addextendedproperty N'MS_Description', N'是否系统内置（force 重置会还原）', N'user', N'dbo', N'table', N'ah_agents', N'column', N'IsSystem';
  EXECUTE sp_addextendedproperty N'MS_Description', N'种子来源：json / code:类名', N'user', N'dbo', N'table', N'ah_agents', N'column', N'SeedSource';
  EXECUTE sp_addextendedproperty N'MS_Description', N'更新时间（UTC，应用写入）', N'user', N'dbo', N'table', N'ah_agents', N'column', N'UpdatedAt';
  CREATE NONCLUSTERED INDEX [ix_ah_agents_model] ON [ah_agents] ([Model] ASC);
  CREATE NONCLUSTERED INDEX [ix_ah_agents_enabled_updated] ON [ah_agents] ([Enabled] ASC, [UpdatedAt] DESC);
GO

-- ModelConfigEntity
CREATE TABLE [ah_models](
[Name] nvarchar(64) NOT NULL  ,
[Provider] nvarchar(32) NOT NULL  ,
[Model] nvarchar(128) NOT NULL  ,
[BaseUrl] nvarchar(512) NULL  ,
[ApiVersion] nvarchar(32) NULL  ,
[TimeoutSeconds] int NOT NULL  ,
[MaxRetries] int NOT NULL  ,
[ApiKeyEnv] nvarchar(128) NULL  ,
[ExtraHeadersJson] TEXT NULL  ,
[Description] nvarchar(512) NULL  ,
[Enabled] bit NOT NULL  ,
[IsDefault] bit NOT NULL  ,
[IsSystem] bit NOT NULL  ,
[SeedSource] nvarchar(192) NULL  ,
[UpdatedAt] datetime NOT NULL  )
  alter table [ah_models] ADD DEFAULT 'openai' FOR [Provider];
  alter table [ah_models] ADD DEFAULT 'gpt-4o-mini' FOR [Model];
  alter table [ah_models] ADD DEFAULT '180' FOR [TimeoutSeconds];
  alter table [ah_models] ADD DEFAULT '2' FOR [MaxRetries];
  alter table [ah_models] ADD DEFAULT '1' FOR [Enabled];
  alter table [ah_models] ADD DEFAULT '0' FOR [IsDefault];
  alter table [ah_models] ADD DEFAULT '0' FOR [IsSystem];
  ALTER TABLE [ah_models] ADD CONSTRAINT [PK_ah_models_Name] PRIMARY KEY([Name]);
  EXECUTE sp_addextendedproperty N'MS_Description', N'模型档案', N'user', N'dbo', N'table', N'ah_models', NULL, NULL;
  EXECUTE sp_addextendedproperty N'MS_Description', N'模型档案名', N'user', N'dbo', N'table', N'ah_models', N'column', N'Name';
  EXECUTE sp_addextendedproperty N'MS_Description', N'提供方：openai/azure-openai/deepseek/ollama/mock', N'user', N'dbo', N'table', N'ah_models', N'column', N'Provider';
  EXECUTE sp_addextendedproperty N'MS_Description', N'模型名', N'user', N'dbo', N'table', N'ah_models', N'column', N'Model';
  EXECUTE sp_addextendedproperty N'MS_Description', N'API 基地址', N'user', N'dbo', N'table', N'ah_models', N'column', N'BaseUrl';
  EXECUTE sp_addextendedproperty N'MS_Description', N'Azure API 版本', N'user', N'dbo', N'table', N'ah_models', N'column', N'ApiVersion';
  EXECUTE sp_addextendedproperty N'MS_Description', N'请求超时（秒）', N'user', N'dbo', N'table', N'ah_models', N'column', N'TimeoutSeconds';
  EXECUTE sp_addextendedproperty N'MS_Description', N'最大重试次数', N'user', N'dbo', N'table', N'ah_models', N'column', N'MaxRetries';
  EXECUTE sp_addextendedproperty N'MS_Description', N'密钥环境变量名（不存密钥）', N'user', N'dbo', N'table', N'ah_models', N'column', N'ApiKeyEnv';
  EXECUTE sp_addextendedproperty N'MS_Description', N'额外请求头 JSON', N'user', N'dbo', N'table', N'ah_models', N'column', N'ExtraHeadersJson';
  EXECUTE sp_addextendedproperty N'MS_Description', N'描述', N'user', N'dbo', N'table', N'ah_models', N'column', N'Description';
  EXECUTE sp_addextendedproperty N'MS_Description', N'是否启用', N'user', N'dbo', N'table', N'ah_models', N'column', N'Enabled';
  EXECUTE sp_addextendedproperty N'MS_Description', N'是否默认模型', N'user', N'dbo', N'table', N'ah_models', N'column', N'IsDefault';
  EXECUTE sp_addextendedproperty N'MS_Description', N'是否系统内置', N'user', N'dbo', N'table', N'ah_models', N'column', N'IsSystem';
  EXECUTE sp_addextendedproperty N'MS_Description', N'种子来源：json / code:类名', N'user', N'dbo', N'table', N'ah_models', N'column', N'SeedSource';
  EXECUTE sp_addextendedproperty N'MS_Description', N'更新时间（UTC，应用写入）', N'user', N'dbo', N'table', N'ah_models', N'column', N'UpdatedAt';
  CREATE NONCLUSTERED INDEX [ix_ah_models_provider] ON [ah_models] ([Provider] ASC);
  CREATE NONCLUSTERED INDEX [ix_ah_models_enabled] ON [ah_models] ([Enabled] ASC);
GO

-- ToolConfigEntity
CREATE TABLE [ah_tools](
[Name] nvarchar(128) NOT NULL  ,
[Kind] nvarchar(32) NOT NULL  ,
[Category] nvarchar(32) NOT NULL  ,
[Enabled] bit NOT NULL  ,
[Description] nvarchar(512) NULL  ,
[SettingsJson] TEXT NULL  ,
[IsSystem] bit NOT NULL  ,
[SeedSource] nvarchar(192) NULL  ,
[UpdatedAt] datetime NOT NULL  )
  alter table [ah_tools] ADD DEFAULT 'module' FOR [Kind];
  alter table [ah_tools] ADD DEFAULT 'general' FOR [Category];
  alter table [ah_tools] ADD DEFAULT '1' FOR [Enabled];
  alter table [ah_tools] ADD DEFAULT '0' FOR [IsSystem];
  ALTER TABLE [ah_tools] ADD CONSTRAINT [PK_ah_tools_Name] PRIMARY KEY([Name]);
  EXECUTE sp_addextendedproperty N'MS_Description', N'工具配置', N'user', N'dbo', N'table', N'ah_tools', NULL, NULL;
  EXECUTE sp_addextendedproperty N'MS_Description', N'工具或模块名', N'user', N'dbo', N'table', N'ah_tools', N'column', N'Name';
  EXECUTE sp_addextendedproperty N'MS_Description', N'module/tool', N'user', N'dbo', N'table', N'ah_tools', N'column', N'Kind';
  EXECUTE sp_addextendedproperty N'MS_Description', N'工具分类', N'user', N'dbo', N'table', N'ah_tools', N'column', N'Category';
  EXECUTE sp_addextendedproperty N'MS_Description', N'是否启用', N'user', N'dbo', N'table', N'ah_tools', N'column', N'Enabled';
  EXECUTE sp_addextendedproperty N'MS_Description', N'描述', N'user', N'dbo', N'table', N'ah_tools', N'column', N'Description';
  EXECUTE sp_addextendedproperty N'MS_Description', N'工具设置 JSON', N'user', N'dbo', N'table', N'ah_tools', N'column', N'SettingsJson';
  EXECUTE sp_addextendedproperty N'MS_Description', N'是否系统内置', N'user', N'dbo', N'table', N'ah_tools', N'column', N'IsSystem';
  EXECUTE sp_addextendedproperty N'MS_Description', N'种子来源：json / code:类名', N'user', N'dbo', N'table', N'ah_tools', N'column', N'SeedSource';
  EXECUTE sp_addextendedproperty N'MS_Description', N'更新时间（UTC，应用写入）', N'user', N'dbo', N'table', N'ah_tools', N'column', N'UpdatedAt';
  CREATE NONCLUSTERED INDEX [ix_ah_tools_kind] ON [ah_tools] ([Kind] ASC);
  CREATE NONCLUSTERED INDEX [ix_ah_tools_category] ON [ah_tools] ([Category] ASC);
GO

-- McpServerConfigEntity
CREATE TABLE [ah_mcp_servers](
[Name] nvarchar(64) NOT NULL  ,
[Transport] nvarchar(16) NOT NULL  ,
[Command] nvarchar(256) NULL  ,
[ArgsJson] TEXT NULL  ,
[EnvJson] TEXT NULL  ,
[Cwd] nvarchar(512) NULL  ,
[Source] nvarchar(16) NOT NULL  ,
[Description] nvarchar(512) NULL  ,
[Url] nvarchar(512) NULL  ,
[HeadersJson] TEXT NULL  ,
[Enabled] bit NOT NULL  ,
[RequireApproval] bit NOT NULL  ,
[Required] bit NOT NULL  ,
[TimeoutSeconds] int NOT NULL  ,
[ReconnectEnabled] bit NOT NULL  ,
[MaxReconnectAttempts] int NOT NULL  ,
[ReconnectBaseDelayMs] int NOT NULL  ,
[ReconnectMaxDelayMs] int NOT NULL  ,
[MaxOutputChars] int NOT NULL  ,
[ToolAllowJson] TEXT NULL  ,
[ToolDenyJson] TEXT NULL  ,
[ExposeResourcesAsTools] bit NOT NULL  ,
[ExposePromptsAsTools] bit NOT NULL  ,
[IsSystem] bit NOT NULL  ,
[SeedSource] nvarchar(192) NULL  ,
[UpdatedAt] datetime NOT NULL  )
  alter table [ah_mcp_servers] ADD DEFAULT 'stdio' FOR [Transport];
  alter table [ah_mcp_servers] ADD DEFAULT 'manual' FOR [Source];
  alter table [ah_mcp_servers] ADD DEFAULT '1' FOR [Enabled];
  alter table [ah_mcp_servers] ADD DEFAULT '0' FOR [RequireApproval];
  alter table [ah_mcp_servers] ADD DEFAULT '0' FOR [Required];
  alter table [ah_mcp_servers] ADD DEFAULT '60' FOR [TimeoutSeconds];
  alter table [ah_mcp_servers] ADD DEFAULT '1' FOR [ReconnectEnabled];
  alter table [ah_mcp_servers] ADD DEFAULT '5' FOR [MaxReconnectAttempts];
  alter table [ah_mcp_servers] ADD DEFAULT '1000' FOR [ReconnectBaseDelayMs];
  alter table [ah_mcp_servers] ADD DEFAULT '30000' FOR [ReconnectMaxDelayMs];
  alter table [ah_mcp_servers] ADD DEFAULT '100000' FOR [MaxOutputChars];
  alter table [ah_mcp_servers] ADD DEFAULT '0' FOR [ExposeResourcesAsTools];
  alter table [ah_mcp_servers] ADD DEFAULT '0' FOR [ExposePromptsAsTools];
  alter table [ah_mcp_servers] ADD DEFAULT '0' FOR [IsSystem];
  ALTER TABLE [ah_mcp_servers] ADD CONSTRAINT [PK_ah_mcp_servers_Name] PRIMARY KEY([Name]);
  EXECUTE sp_addextendedproperty N'MS_Description', N'MCP 服务器配置', N'user', N'dbo', N'table', N'ah_mcp_servers', NULL, NULL;
  EXECUTE sp_addextendedproperty N'MS_Description', N'服务器名', N'user', N'dbo', N'table', N'ah_mcp_servers', N'column', N'Name';
  EXECUTE sp_addextendedproperty N'MS_Description', N'传输方式：stdio/http', N'user', N'dbo', N'table', N'ah_mcp_servers', N'column', N'Transport';
  EXECUTE sp_addextendedproperty N'MS_Description', N'stdio 启动命令', N'user', N'dbo', N'table', N'ah_mcp_servers', N'column', N'Command';
  EXECUTE sp_addextendedproperty N'MS_Description', N'命令参数 JSON 数组', N'user', N'dbo', N'table', N'ah_mcp_servers', N'column', N'ArgsJson';
  EXECUTE sp_addextendedproperty N'MS_Description', N'环境变量 JSON 对象', N'user', N'dbo', N'table', N'ah_mcp_servers', N'column', N'EnvJson';
  EXECUTE sp_addextendedproperty N'MS_Description', N'stdio 工作目录（仓库相对路径）', N'user', N'dbo', N'table', N'ah_mcp_servers', N'column', N'Cwd';
  EXECUTE sp_addextendedproperty N'MS_Description', N'配置来源：manual/import/seed/config', N'user', N'dbo', N'table', N'ah_mcp_servers', N'column', N'Source';
  EXECUTE sp_addextendedproperty N'MS_Description', N'说明/禁用原因', N'user', N'dbo', N'table', N'ah_mcp_servers', N'column', N'Description';
  EXECUTE sp_addextendedproperty N'MS_Description', N'HTTP 端点', N'user', N'dbo', N'table', N'ah_mcp_servers', N'column', N'Url';
  EXECUTE sp_addextendedproperty N'MS_Description', N'HTTP 头 JSON 对象', N'user', N'dbo', N'table', N'ah_mcp_servers', N'column', N'HeadersJson';
  EXECUTE sp_addextendedproperty N'MS_Description', N'是否启用', N'user', N'dbo', N'table', N'ah_mcp_servers', N'column', N'Enabled';
  EXECUTE sp_addextendedproperty N'MS_Description', N'调用是否需要审批', N'user', N'dbo', N'table', N'ah_mcp_servers', N'column', N'RequireApproval';
  EXECUTE sp_addextendedproperty N'MS_Description', N'是否必需（失败阻断启动）', N'user', N'dbo', N'table', N'ah_mcp_servers', N'column', N'Required';
  EXECUTE sp_addextendedproperty N'MS_Description', N'调用超时（秒）', N'user', N'dbo', N'table', N'ah_mcp_servers', N'column', N'TimeoutSeconds';
  EXECUTE sp_addextendedproperty N'MS_Description', N'进程退出后自动重连', N'user', N'dbo', N'table', N'ah_mcp_servers', N'column', N'ReconnectEnabled';
  EXECUTE sp_addextendedproperty N'MS_Description', N'最大重连次数', N'user', N'dbo', N'table', N'ah_mcp_servers', N'column', N'MaxReconnectAttempts';
  EXECUTE sp_addextendedproperty N'MS_Description', N'首次重连等待毫秒', N'user', N'dbo', N'table', N'ah_mcp_servers', N'column', N'ReconnectBaseDelayMs';
  EXECUTE sp_addextendedproperty N'MS_Description', N'重连等待上限毫秒', N'user', N'dbo', N'table', N'ah_mcp_servers', N'column', N'ReconnectMaxDelayMs';
  EXECUTE sp_addextendedproperty N'MS_Description', N'单次工具输出上限字符', N'user', N'dbo', N'table', N'ah_mcp_servers', N'column', N'MaxOutputChars';
  EXECUTE sp_addextendedproperty N'MS_Description', N'工具白名单 JSON', N'user', N'dbo', N'table', N'ah_mcp_servers', N'column', N'ToolAllowJson';
  EXECUTE sp_addextendedproperty N'MS_Description', N'工具黑名单 JSON', N'user', N'dbo', N'table', N'ah_mcp_servers', N'column', N'ToolDenyJson';
  EXECUTE sp_addextendedproperty N'MS_Description', N'是否把资源暴露为工具', N'user', N'dbo', N'table', N'ah_mcp_servers', N'column', N'ExposeResourcesAsTools';
  EXECUTE sp_addextendedproperty N'MS_Description', N'是否把提示词暴露为工具', N'user', N'dbo', N'table', N'ah_mcp_servers', N'column', N'ExposePromptsAsTools';
  EXECUTE sp_addextendedproperty N'MS_Description', N'是否系统内置', N'user', N'dbo', N'table', N'ah_mcp_servers', N'column', N'IsSystem';
  EXECUTE sp_addextendedproperty N'MS_Description', N'种子来源：json / code:类名', N'user', N'dbo', N'table', N'ah_mcp_servers', N'column', N'SeedSource';
  EXECUTE sp_addextendedproperty N'MS_Description', N'更新时间（UTC，应用写入）', N'user', N'dbo', N'table', N'ah_mcp_servers', N'column', N'UpdatedAt';
  CREATE NONCLUSTERED INDEX [ix_ah_mcp_servers_transport] ON [ah_mcp_servers] ([Transport] ASC);
  CREATE NONCLUSTERED INDEX [ix_ah_mcp_servers_enabled] ON [ah_mcp_servers] ([Enabled] ASC);
GO

-- SkillConfigEntity
CREATE TABLE [ah_skills](
[Name] nvarchar(128) NOT NULL  ,
[Kind] nvarchar(16) NOT NULL  ,
[Path] nvarchar(512) NULL  ,
[Description] nvarchar(512) NULL  ,
[Body] TEXT NULL  ,
[Enabled] bit NOT NULL  ,
[IsSystem] bit NOT NULL  ,
[SeedSource] nvarchar(192) NULL  ,
[UpdatedAt] datetime NOT NULL  )
  alter table [ah_skills] ADD DEFAULT 'directory' FOR [Kind];
  alter table [ah_skills] ADD DEFAULT '1' FOR [Enabled];
  alter table [ah_skills] ADD DEFAULT '0' FOR [IsSystem];
  ALTER TABLE [ah_skills] ADD CONSTRAINT [PK_ah_skills_Name] PRIMARY KEY([Name]);
  EXECUTE sp_addextendedproperty N'MS_Description', N'技能配置', N'user', N'dbo', N'table', N'ah_skills', NULL, NULL;
  EXECUTE sp_addextendedproperty N'MS_Description', N'技能名', N'user', N'dbo', N'table', N'ah_skills', N'column', N'Name';
  EXECUTE sp_addextendedproperty N'MS_Description', N'directory/inline', N'user', N'dbo', N'table', N'ah_skills', N'column', N'Kind';
  EXECUTE sp_addextendedproperty N'MS_Description', N'技能目录/文件路径', N'user', N'dbo', N'table', N'ah_skills', N'column', N'Path';
  EXECUTE sp_addextendedproperty N'MS_Description', N'描述', N'user', N'dbo', N'table', N'ah_skills', N'column', N'Description';
  EXECUTE sp_addextendedproperty N'MS_Description', N'内联技能正文', N'user', N'dbo', N'table', N'ah_skills', N'column', N'Body';
  EXECUTE sp_addextendedproperty N'MS_Description', N'是否启用', N'user', N'dbo', N'table', N'ah_skills', N'column', N'Enabled';
  EXECUTE sp_addextendedproperty N'MS_Description', N'是否系统内置', N'user', N'dbo', N'table', N'ah_skills', N'column', N'IsSystem';
  EXECUTE sp_addextendedproperty N'MS_Description', N'种子来源：json / code:类名', N'user', N'dbo', N'table', N'ah_skills', N'column', N'SeedSource';
  EXECUTE sp_addextendedproperty N'MS_Description', N'更新时间（UTC，应用写入）', N'user', N'dbo', N'table', N'ah_skills', N'column', N'UpdatedAt';
  CREATE NONCLUSTERED INDEX [ix_ah_skills_kind] ON [ah_skills] ([Kind] ASC);
  CREATE NONCLUSTERED INDEX [ix_ah_skills_enabled] ON [ah_skills] ([Enabled] ASC);
GO

-- SessionEntity
CREATE TABLE [ah_sessions](
[SessionId] nvarchar(64) NOT NULL  ,
[Title] nvarchar(200) NOT NULL  ,
[MessageCount] int NOT NULL  ,
[TokenEstimate] bigint NOT NULL  ,
[CreatedAt] DateTimeOffset NOT NULL  ,
[UpdatedAt] DateTimeOffset NOT NULL  ,
[OwnerUserId] nvarchar(64) NULL  ,
[PayloadJson] TEXT NOT NULL  )
  alter table [ah_sessions] ADD DEFAULT '' FOR [Title];
  alter table [ah_sessions] ADD DEFAULT '0' FOR [MessageCount];
  alter table [ah_sessions] ADD DEFAULT '0' FOR [TokenEstimate];
  ALTER TABLE [ah_sessions] ADD CONSTRAINT [PK_ah_sessions_SessionId] PRIMARY KEY([SessionId]);
  EXECUTE sp_addextendedproperty N'MS_Description', N'会话', N'user', N'dbo', N'table', N'ah_sessions', NULL, NULL;
  EXECUTE sp_addextendedproperty N'MS_Description', N'会话 ID', N'user', N'dbo', N'table', N'ah_sessions', N'column', N'SessionId';
  EXECUTE sp_addextendedproperty N'MS_Description', N'会话标题', N'user', N'dbo', N'table', N'ah_sessions', N'column', N'Title';
  EXECUTE sp_addextendedproperty N'MS_Description', N'消息条数', N'user', N'dbo', N'table', N'ah_sessions', N'column', N'MessageCount';
  EXECUTE sp_addextendedproperty N'MS_Description', N'估算 token 数', N'user', N'dbo', N'table', N'ah_sessions', N'column', N'TokenEstimate';
  EXECUTE sp_addextendedproperty N'MS_Description', N'创建时间（UTC）', N'user', N'dbo', N'table', N'ah_sessions', N'column', N'CreatedAt';
  EXECUTE sp_addextendedproperty N'MS_Description', N'更新时间（UTC）', N'user', N'dbo', N'table', N'ah_sessions', N'column', N'UpdatedAt';
  EXECUTE sp_addextendedproperty N'MS_Description', N'所属用户 ID；NULL 为历史共享会话', N'user', N'dbo', N'table', N'ah_sessions', N'column', N'OwnerUserId';
  EXECUTE sp_addextendedproperty N'MS_Description', N'完整会话 JSON', N'user', N'dbo', N'table', N'ah_sessions', N'column', N'PayloadJson';
  CREATE NONCLUSTERED INDEX [ix_ah_sessions_updated] ON [ah_sessions] ([UpdatedAt] DESC);
  CREATE NONCLUSTERED INDEX [ix_ah_sessions_owner_updated] ON [ah_sessions] ([OwnerUserId] ASC, [UpdatedAt] DESC);
GO

-- ApprovalRuleEntity
CREATE TABLE [ah_approval_rules](
[Id] int NOT NULL  IDENTITY(1,1),
[ToolPattern] nvarchar(128) NULL  ,
[Category] nvarchar(32) NULL  ,
[Decision] nvarchar(16) NOT NULL  ,
[IsSystem] bit NOT NULL  ,
[CreatedAt] datetime NOT NULL  )
  alter table [ah_approval_rules] ADD DEFAULT 'allow' FOR [Decision];
  alter table [ah_approval_rules] ADD DEFAULT '0' FOR [IsSystem];
  ALTER TABLE [ah_approval_rules] ADD CONSTRAINT [PK_ah_approval_rules_Id] PRIMARY KEY([Id]);
  EXECUTE sp_addextendedproperty N'MS_Description', N'审批规则', N'user', N'dbo', N'table', N'ah_approval_rules', NULL, NULL;
  EXECUTE sp_addextendedproperty N'MS_Description', N'自增主键', N'user', N'dbo', N'table', N'ah_approval_rules', N'column', N'Id';
  EXECUTE sp_addextendedproperty N'MS_Description', N'工具名匹配模式（支持 *）', N'user', N'dbo', N'table', N'ah_approval_rules', N'column', N'ToolPattern';
  EXECUTE sp_addextendedproperty N'MS_Description', N'工具分类', N'user', N'dbo', N'table', N'ah_approval_rules', N'column', N'Category';
  EXECUTE sp_addextendedproperty N'MS_Description', N'allow/deny', N'user', N'dbo', N'table', N'ah_approval_rules', N'column', N'Decision';
  EXECUTE sp_addextendedproperty N'MS_Description', N'是否系统内置', N'user', N'dbo', N'table', N'ah_approval_rules', N'column', N'IsSystem';
  EXECUTE sp_addextendedproperty N'MS_Description', N'创建时间（UTC，应用写入）', N'user', N'dbo', N'table', N'ah_approval_rules', N'column', N'CreatedAt';
  CREATE NONCLUSTERED INDEX [ix_ah_approval_rules_tool] ON [ah_approval_rules] ([ToolPattern] ASC);
  CREATE NONCLUSTERED INDEX [ix_ah_approval_rules_category] ON [ah_approval_rules] ([Category] ASC);
GO

-- MetaEntity
CREATE TABLE [ah_meta](
[Key] nvarchar(128) NOT NULL  ,
[Value] TEXT NULL  ,
[UpdatedAt] datetime NOT NULL  )
  ALTER TABLE [ah_meta] ADD CONSTRAINT [PK_ah_meta_Key] PRIMARY KEY([Key]);
  EXECUTE sp_addextendedproperty N'MS_Description', N'元数据', N'user', N'dbo', N'table', N'ah_meta', NULL, NULL;
  EXECUTE sp_addextendedproperty N'MS_Description', N'元数据键', N'user', N'dbo', N'table', N'ah_meta', N'column', N'Key';
  EXECUTE sp_addextendedproperty N'MS_Description', N'元数据值', N'user', N'dbo', N'table', N'ah_meta', N'column', N'Value';
  EXECUTE sp_addextendedproperty N'MS_Description', N'更新时间（UTC，应用写入）', N'user', N'dbo', N'table', N'ah_meta', N'column', N'UpdatedAt';
GO

-- UserEntity
CREATE TABLE [ah_users](
[Id] nvarchar(64) NOT NULL  ,
[Username] nvarchar(64) NOT NULL  ,
[DisplayName] nvarchar(128) NOT NULL  ,
[PasswordHash] nvarchar(512) NOT NULL  ,
[PasswordSalt] nvarchar(256) NOT NULL  ,
[PasswordIterations] int NOT NULL  ,
[MustChangePassword] bit NOT NULL  ,
[Enabled] bit NOT NULL  ,
[SecurityStamp] nvarchar(64) NOT NULL  ,
[CreatedAt] datetime NOT NULL  ,
[UpdatedAt] datetime NOT NULL  ,
[LastLoginAt] datetime NULL  ,
[FailedCount] int NOT NULL  ,
[LockoutUntil] datetime NULL  ,
[PasswordChangedAt] datetime NULL  )
  alter table [ah_users] ADD DEFAULT '' FOR [Username];
  alter table [ah_users] ADD DEFAULT '' FOR [DisplayName];
  alter table [ah_users] ADD DEFAULT '' FOR [PasswordHash];
  alter table [ah_users] ADD DEFAULT '' FOR [PasswordSalt];
  alter table [ah_users] ADD DEFAULT '120000' FOR [PasswordIterations];
  alter table [ah_users] ADD DEFAULT '0' FOR [MustChangePassword];
  alter table [ah_users] ADD DEFAULT '1' FOR [Enabled];
  alter table [ah_users] ADD DEFAULT '' FOR [SecurityStamp];
  alter table [ah_users] ADD DEFAULT '0' FOR [FailedCount];
  ALTER TABLE [ah_users] ADD CONSTRAINT [PK_ah_users_Id] PRIMARY KEY([Id]);
  EXECUTE sp_addextendedproperty N'MS_Description', N'本地账号', N'user', N'dbo', N'table', N'ah_users', NULL, NULL;
  EXECUTE sp_addextendedproperty N'MS_Description', N'用户 ID', N'user', N'dbo', N'table', N'ah_users', N'column', N'Id';
  EXECUTE sp_addextendedproperty N'MS_Description', N'登录名（唯一）', N'user', N'dbo', N'table', N'ah_users', N'column', N'Username';
  EXECUTE sp_addextendedproperty N'MS_Description', N'显示名', N'user', N'dbo', N'table', N'ah_users', N'column', N'DisplayName';
  EXECUTE sp_addextendedproperty N'MS_Description', N'PBKDF2 密码哈希', N'user', N'dbo', N'table', N'ah_users', N'column', N'PasswordHash';
  EXECUTE sp_addextendedproperty N'MS_Description', N'密码盐', N'user', N'dbo', N'table', N'ah_users', N'column', N'PasswordSalt';
  EXECUTE sp_addextendedproperty N'MS_Description', N'PBKDF2 迭代次数', N'user', N'dbo', N'table', N'ah_users', N'column', N'PasswordIterations';
  EXECUTE sp_addextendedproperty N'MS_Description', N'是否强制下次登录改密', N'user', N'dbo', N'table', N'ah_users', N'column', N'MustChangePassword';
  EXECUTE sp_addextendedproperty N'MS_Description', N'是否启用', N'user', N'dbo', N'table', N'ah_users', N'column', N'Enabled';
  EXECUTE sp_addextendedproperty N'MS_Description', N'安全戳（改密轮换）', N'user', N'dbo', N'table', N'ah_users', N'column', N'SecurityStamp';
  EXECUTE sp_addextendedproperty N'MS_Description', N'创建时间（UTC，应用写入）', N'user', N'dbo', N'table', N'ah_users', N'column', N'CreatedAt';
  EXECUTE sp_addextendedproperty N'MS_Description', N'更新时间（UTC，应用写入）', N'user', N'dbo', N'table', N'ah_users', N'column', N'UpdatedAt';
  EXECUTE sp_addextendedproperty N'MS_Description', N'最近登录时间（UTC）', N'user', N'dbo', N'table', N'ah_users', N'column', N'LastLoginAt';
  EXECUTE sp_addextendedproperty N'MS_Description', N'连续登录失败次数', N'user', N'dbo', N'table', N'ah_users', N'column', N'FailedCount';
  EXECUTE sp_addextendedproperty N'MS_Description', N'锁定截止时间（UTC）', N'user', N'dbo', N'table', N'ah_users', N'column', N'LockoutUntil';
  EXECUTE sp_addextendedproperty N'MS_Description', N'最近改密时间（UTC）', N'user', N'dbo', N'table', N'ah_users', N'column', N'PasswordChangedAt';
  CREATE UNIQUE NONCLUSTERED INDEX [ux_ah_users_username] ON [ah_users] ([Username] ASC);
  CREATE NONCLUSTERED INDEX [ix_ah_users_enabled] ON [ah_users] ([Enabled] ASC);
GO

-- RoleEntity
CREATE TABLE [ah_roles](
[Id] nvarchar(64) NOT NULL  ,
[Name] nvarchar(64) NOT NULL  ,
[DisplayName] nvarchar(128) NOT NULL  ,
[Description] nvarchar(512) NULL  ,
[IsBuiltin] bit NOT NULL  ,
[Enabled] bit NOT NULL  ,
[DataScope] nvarchar(16) NOT NULL  ,
[CreatedAt] datetime NOT NULL  ,
[UpdatedAt] datetime NOT NULL  )
  alter table [ah_roles] ADD DEFAULT '' FOR [Name];
  alter table [ah_roles] ADD DEFAULT '' FOR [DisplayName];
  alter table [ah_roles] ADD DEFAULT '0' FOR [IsBuiltin];
  alter table [ah_roles] ADD DEFAULT '1' FOR [Enabled];
  alter table [ah_roles] ADD DEFAULT 'all' FOR [DataScope];
  ALTER TABLE [ah_roles] ADD CONSTRAINT [PK_ah_roles_Id] PRIMARY KEY([Id]);
  EXECUTE sp_addextendedproperty N'MS_Description', N'角色', N'user', N'dbo', N'table', N'ah_roles', NULL, NULL;
  EXECUTE sp_addextendedproperty N'MS_Description', N'角色 ID', N'user', N'dbo', N'table', N'ah_roles', N'column', N'Id';
  EXECUTE sp_addextendedproperty N'MS_Description', N'角色名（唯一）', N'user', N'dbo', N'table', N'ah_roles', N'column', N'Name';
  EXECUTE sp_addextendedproperty N'MS_Description', N'显示名', N'user', N'dbo', N'table', N'ah_roles', N'column', N'DisplayName';
  EXECUTE sp_addextendedproperty N'MS_Description', N'描述', N'user', N'dbo', N'table', N'ah_roles', N'column', N'Description';
  EXECUTE sp_addextendedproperty N'MS_Description', N'是否内置角色', N'user', N'dbo', N'table', N'ah_roles', N'column', N'IsBuiltin';
  EXECUTE sp_addextendedproperty N'MS_Description', N'是否启用', N'user', N'dbo', N'table', N'ah_roles', N'column', N'Enabled';
  EXECUTE sp_addextendedproperty N'MS_Description', N'数据范围：all/self', N'user', N'dbo', N'table', N'ah_roles', N'column', N'DataScope';
  EXECUTE sp_addextendedproperty N'MS_Description', N'创建时间（UTC，应用写入）', N'user', N'dbo', N'table', N'ah_roles', N'column', N'CreatedAt';
  EXECUTE sp_addextendedproperty N'MS_Description', N'更新时间（UTC，应用写入）', N'user', N'dbo', N'table', N'ah_roles', N'column', N'UpdatedAt';
  CREATE UNIQUE NONCLUSTERED INDEX [ux_ah_roles_name] ON [ah_roles] ([Name] ASC);
  CREATE NONCLUSTERED INDEX [ix_ah_roles_enabled] ON [ah_roles] ([Enabled] ASC);
GO

-- UserRoleEntity
CREATE TABLE [ah_user_roles](
[Id] int NOT NULL  IDENTITY(1,1),
[UserId] nvarchar(64) NOT NULL  ,
[RoleId] nvarchar(64) NOT NULL  )
  ALTER TABLE [ah_user_roles] ADD CONSTRAINT [PK_ah_user_roles_Id] PRIMARY KEY([Id]);
  EXECUTE sp_addextendedproperty N'MS_Description', N'用户-角色关联', N'user', N'dbo', N'table', N'ah_user_roles', NULL, NULL;
  EXECUTE sp_addextendedproperty N'MS_Description', N'自增主键', N'user', N'dbo', N'table', N'ah_user_roles', N'column', N'Id';
  EXECUTE sp_addextendedproperty N'MS_Description', N'用户 ID', N'user', N'dbo', N'table', N'ah_user_roles', N'column', N'UserId';
  EXECUTE sp_addextendedproperty N'MS_Description', N'角色 ID', N'user', N'dbo', N'table', N'ah_user_roles', N'column', N'RoleId';
  CREATE UNIQUE NONCLUSTERED INDEX [ux_ah_user_roles_user_role] ON [ah_user_roles] ([UserId] ASC, [RoleId] ASC);
  CREATE NONCLUSTERED INDEX [ix_ah_user_roles_role] ON [ah_user_roles] ([RoleId] ASC);
GO

-- RolePermissionEntity
CREATE TABLE [ah_role_permissions](
[Id] int NOT NULL  IDENTITY(1,1),
[RoleId] nvarchar(64) NOT NULL  ,
[PermissionCode] nvarchar(64) NOT NULL  )
  ALTER TABLE [ah_role_permissions] ADD CONSTRAINT [PK_ah_role_permissions_Id] PRIMARY KEY([Id]);
  EXECUTE sp_addextendedproperty N'MS_Description', N'角色-权限关联', N'user', N'dbo', N'table', N'ah_role_permissions', NULL, NULL;
  EXECUTE sp_addextendedproperty N'MS_Description', N'自增主键', N'user', N'dbo', N'table', N'ah_role_permissions', N'column', N'Id';
  EXECUTE sp_addextendedproperty N'MS_Description', N'角色 ID', N'user', N'dbo', N'table', N'ah_role_permissions', N'column', N'RoleId';
  EXECUTE sp_addextendedproperty N'MS_Description', N'权限码', N'user', N'dbo', N'table', N'ah_role_permissions', N'column', N'PermissionCode';
  CREATE UNIQUE NONCLUSTERED INDEX [ux_ah_role_permissions_role_perm] ON [ah_role_permissions] ([RoleId] ASC, [PermissionCode] ASC);
  CREATE NONCLUSTERED INDEX [ix_ah_role_permissions_perm] ON [ah_role_permissions] ([PermissionCode] ASC);
GO

-- MenuEntity
CREATE TABLE [ah_menus](
[Code] nvarchar(64) NOT NULL  ,
[Name] nvarchar(128) NOT NULL  ,
[Type] nvarchar(16) NOT NULL  ,
[ParentCode] nvarchar(64) NULL  ,
[Route] nvarchar(128) NULL  ,
[Component] nvarchar(64) NULL  ,
[Icon] nvarchar(64) NULL  ,
[Sort] int NOT NULL  ,
[Description] nvarchar(512) NULL  ,
[Visible] bit NOT NULL  ,
[Enabled] bit NOT NULL  ,
[IsSystem] bit NOT NULL  ,
[SeedSource] nvarchar(192) NULL  ,
[UpdatedAt] datetime NOT NULL  )
  alter table [ah_menus] ADD DEFAULT '' FOR [Name];
  alter table [ah_menus] ADD DEFAULT 'button' FOR [Type];
  alter table [ah_menus] ADD DEFAULT '0' FOR [Sort];
  alter table [ah_menus] ADD DEFAULT '1' FOR [Visible];
  alter table [ah_menus] ADD DEFAULT '1' FOR [Enabled];
  alter table [ah_menus] ADD DEFAULT '0' FOR [IsSystem];
  ALTER TABLE [ah_menus] ADD CONSTRAINT [PK_ah_menus_Code] PRIMARY KEY([Code]);
  EXECUTE sp_addextendedproperty N'MS_Description', N'菜单与权限节点', N'user', N'dbo', N'table', N'ah_menus', NULL, NULL;
  EXECUTE sp_addextendedproperty N'MS_Description', N'节点/权限码', N'user', N'dbo', N'table', N'ah_menus', N'column', N'Code';
  EXECUTE sp_addextendedproperty N'MS_Description', N'显示名', N'user', N'dbo', N'table', N'ah_menus', N'column', N'Name';
  EXECUTE sp_addextendedproperty N'MS_Description', N'节点类型：directory/page/button', N'user', N'dbo', N'table', N'ah_menus', N'column', N'Type';
  EXECUTE sp_addextendedproperty N'MS_Description', N'父节点 Code', N'user', N'dbo', N'table', N'ah_menus', N'column', N'ParentCode';
  EXECUTE sp_addextendedproperty N'MS_Description', N'前端路由', N'user', N'dbo', N'table', N'ah_menus', N'column', N'Route';
  EXECUTE sp_addextendedproperty N'MS_Description', N'前端组件标识', N'user', N'dbo', N'table', N'ah_menus', N'column', N'Component';
  EXECUTE sp_addextendedproperty N'MS_Description', N'图标名', N'user', N'dbo', N'table', N'ah_menus', N'column', N'Icon';
  EXECUTE sp_addextendedproperty N'MS_Description', N'排序值', N'user', N'dbo', N'table', N'ah_menus', N'column', N'Sort';
  EXECUTE sp_addextendedproperty N'MS_Description', N'描述', N'user', N'dbo', N'table', N'ah_menus', N'column', N'Description';
  EXECUTE sp_addextendedproperty N'MS_Description', N'是否可见', N'user', N'dbo', N'table', N'ah_menus', N'column', N'Visible';
  EXECUTE sp_addextendedproperty N'MS_Description', N'是否启用', N'user', N'dbo', N'table', N'ah_menus', N'column', N'Enabled';
  EXECUTE sp_addextendedproperty N'MS_Description', N'是否系统内置', N'user', N'dbo', N'table', N'ah_menus', N'column', N'IsSystem';
  EXECUTE sp_addextendedproperty N'MS_Description', N'种子来源：json / code:类名', N'user', N'dbo', N'table', N'ah_menus', N'column', N'SeedSource';
  EXECUTE sp_addextendedproperty N'MS_Description', N'更新时间（UTC，应用写入）', N'user', N'dbo', N'table', N'ah_menus', N'column', N'UpdatedAt';
  CREATE NONCLUSTERED INDEX [ix_ah_menus_parent] ON [ah_menus] ([ParentCode] ASC);
  CREATE NONCLUSTERED INDEX [ix_ah_menus_type] ON [ah_menus] ([Type] ASC);
GO

-- RoleMenuEntity
CREATE TABLE [ah_role_menus](
[Id] int NOT NULL  IDENTITY(1,1),
[RoleId] nvarchar(64) NOT NULL  ,
[MenuCode] nvarchar(64) NOT NULL  )
  ALTER TABLE [ah_role_menus] ADD CONSTRAINT [PK_ah_role_menus_Id] PRIMARY KEY([Id]);
  EXECUTE sp_addextendedproperty N'MS_Description', N'角色-菜单关联', N'user', N'dbo', N'table', N'ah_role_menus', NULL, NULL;
  EXECUTE sp_addextendedproperty N'MS_Description', N'自增主键', N'user', N'dbo', N'table', N'ah_role_menus', N'column', N'Id';
  EXECUTE sp_addextendedproperty N'MS_Description', N'角色 ID', N'user', N'dbo', N'table', N'ah_role_menus', N'column', N'RoleId';
  EXECUTE sp_addextendedproperty N'MS_Description', N'菜单/权限码', N'user', N'dbo', N'table', N'ah_role_menus', N'column', N'MenuCode';
  CREATE UNIQUE NONCLUSTERED INDEX [ux_ah_role_menus_role_menu] ON [ah_role_menus] ([RoleId] ASC, [MenuCode] ASC);
  CREATE NONCLUSTERED INDEX [ix_ah_role_menus_menu] ON [ah_role_menus] ([MenuCode] ASC);
GO

-- UserMenuEntity
CREATE TABLE [ah_user_menus](
[Id] int NOT NULL  IDENTITY(1,1),
[UserId] nvarchar(64) NOT NULL  ,
[MenuCode] nvarchar(64) NOT NULL  ,
[Effect] nvarchar(8) NOT NULL  )
  alter table [ah_user_menus] ADD DEFAULT 'allow' FOR [Effect];
  ALTER TABLE [ah_user_menus] ADD CONSTRAINT [PK_ah_user_menus_Id] PRIMARY KEY([Id]);
  EXECUTE sp_addextendedproperty N'MS_Description', N'用户级菜单授权', N'user', N'dbo', N'table', N'ah_user_menus', NULL, NULL;
  EXECUTE sp_addextendedproperty N'MS_Description', N'自增主键', N'user', N'dbo', N'table', N'ah_user_menus', N'column', N'Id';
  EXECUTE sp_addextendedproperty N'MS_Description', N'用户 ID', N'user', N'dbo', N'table', N'ah_user_menus', N'column', N'UserId';
  EXECUTE sp_addextendedproperty N'MS_Description', N'菜单/权限码', N'user', N'dbo', N'table', N'ah_user_menus', N'column', N'MenuCode';
  EXECUTE sp_addextendedproperty N'MS_Description', N'allow/deny', N'user', N'dbo', N'table', N'ah_user_menus', N'column', N'Effect';
  CREATE UNIQUE NONCLUSTERED INDEX [ux_ah_user_menus_user_menu] ON [ah_user_menus] ([UserId] ASC, [MenuCode] ASC);
  CREATE NONCLUSTERED INDEX [ix_ah_user_menus_menu] ON [ah_user_menus] ([MenuCode] ASC);
GO

-- RoleParentEntity
CREATE TABLE [ah_role_parents](
[Id] int NOT NULL  IDENTITY(1,1),
[RoleId] nvarchar(64) NOT NULL  ,
[ParentRoleId] nvarchar(64) NOT NULL  )
  ALTER TABLE [ah_role_parents] ADD CONSTRAINT [PK_ah_role_parents_Id] PRIMARY KEY([Id]);
  EXECUTE sp_addextendedproperty N'MS_Description', N'角色继承', N'user', N'dbo', N'table', N'ah_role_parents', NULL, NULL;
  EXECUTE sp_addextendedproperty N'MS_Description', N'自增主键', N'user', N'dbo', N'table', N'ah_role_parents', N'column', N'Id';
  EXECUTE sp_addextendedproperty N'MS_Description', N'子角色 ID', N'user', N'dbo', N'table', N'ah_role_parents', N'column', N'RoleId';
  EXECUTE sp_addextendedproperty N'MS_Description', N'父角色 ID', N'user', N'dbo', N'table', N'ah_role_parents', N'column', N'ParentRoleId';
  CREATE UNIQUE NONCLUSTERED INDEX [ux_ah_role_parents_role_parent] ON [ah_role_parents] ([RoleId] ASC, [ParentRoleId] ASC);
  CREATE NONCLUSTERED INDEX [ix_ah_role_parents_parent] ON [ah_role_parents] ([ParentRoleId] ASC);
GO

-- AuthSessionEntity
CREATE TABLE [ah_auth_sessions](
[Id] nvarchar(64) NOT NULL  ,
[UserId] nvarchar(64) NOT NULL  ,
[Username] nvarchar(64) NOT NULL  ,
[RefreshTokenHash] nvarchar(128) NOT NULL  ,
[CreatedAt] datetime NOT NULL  ,
[LastSeenAt] datetime NOT NULL  ,
[ExpiresAt] datetime NOT NULL  ,
[RevokedAt] datetime NULL  ,
[Ip] nvarchar(64) NULL  ,
[UserAgent] nvarchar(256) NULL  )
  alter table [ah_auth_sessions] ADD DEFAULT '' FOR [Username];
  alter table [ah_auth_sessions] ADD DEFAULT '' FOR [RefreshTokenHash];
  ALTER TABLE [ah_auth_sessions] ADD CONSTRAINT [PK_ah_auth_sessions_Id] PRIMARY KEY([Id]);
  EXECUTE sp_addextendedproperty N'MS_Description', N'认证会话', N'user', N'dbo', N'table', N'ah_auth_sessions', NULL, NULL;
  EXECUTE sp_addextendedproperty N'MS_Description', N'会话 ID（JWT sid）', N'user', N'dbo', N'table', N'ah_auth_sessions', N'column', N'Id';
  EXECUTE sp_addextendedproperty N'MS_Description', N'用户 ID', N'user', N'dbo', N'table', N'ah_auth_sessions', N'column', N'UserId';
  EXECUTE sp_addextendedproperty N'MS_Description', N'用户名快照', N'user', N'dbo', N'table', N'ah_auth_sessions', N'column', N'Username';
  EXECUTE sp_addextendedproperty N'MS_Description', N'刷新令牌 SHA-256 摘要', N'user', N'dbo', N'table', N'ah_auth_sessions', N'column', N'RefreshTokenHash';
  EXECUTE sp_addextendedproperty N'MS_Description', N'创建时间（UTC）', N'user', N'dbo', N'table', N'ah_auth_sessions', N'column', N'CreatedAt';
  EXECUTE sp_addextendedproperty N'MS_Description', N'最近活跃时间（UTC）', N'user', N'dbo', N'table', N'ah_auth_sessions', N'column', N'LastSeenAt';
  EXECUTE sp_addextendedproperty N'MS_Description', N'刷新令牌过期时间（UTC）', N'user', N'dbo', N'table', N'ah_auth_sessions', N'column', N'ExpiresAt';
  EXECUTE sp_addextendedproperty N'MS_Description', N'撤销时间（UTC）', N'user', N'dbo', N'table', N'ah_auth_sessions', N'column', N'RevokedAt';
  EXECUTE sp_addextendedproperty N'MS_Description', N'登录 IP', N'user', N'dbo', N'table', N'ah_auth_sessions', N'column', N'Ip';
  EXECUTE sp_addextendedproperty N'MS_Description', N'登录 User-Agent', N'user', N'dbo', N'table', N'ah_auth_sessions', N'column', N'UserAgent';
  CREATE UNIQUE NONCLUSTERED INDEX [ux_ah_auth_sessions_refresh_hash] ON [ah_auth_sessions] ([RefreshTokenHash] ASC);
  CREATE NONCLUSTERED INDEX [ix_ah_auth_sessions_user] ON [ah_auth_sessions] ([UserId] ASC);
  CREATE NONCLUSTERED INDEX [ix_ah_auth_sessions_expires] ON [ah_auth_sessions] ([ExpiresAt] ASC);
  CREATE NONCLUSTERED INDEX [ix_ah_auth_sessions_user_revoked] ON [ah_auth_sessions] ([UserId] ASC, [RevokedAt] ASC);
GO

-- AuthAuditEntity
CREATE TABLE [ah_auth_audit](
[Id] int NOT NULL  IDENTITY(1,1),
[At] datetime NOT NULL  ,
[Category] nvarchar(16) NOT NULL  ,
[Action] nvarchar(48) NOT NULL  ,
[Success] bit NOT NULL  ,
[UserId] nvarchar(64) NULL  ,
[Username] nvarchar(64) NULL  ,
[ActorId] nvarchar(64) NULL  ,
[ActorName] nvarchar(64) NULL  ,
[TargetType] nvarchar(32) NULL  ,
[TargetId] nvarchar(64) NULL  ,
[Detail] nvarchar(512) NULL  ,
[Reason] nvarchar(512) NULL  ,
[Ip] nvarchar(64) NULL  ,
[UserAgent] nvarchar(512) NULL  ,
[TraceId] nvarchar(64) NULL  )
  alter table [ah_auth_audit] ADD DEFAULT 'auth' FOR [Category];
  alter table [ah_auth_audit] ADD DEFAULT '' FOR [Action];
  alter table [ah_auth_audit] ADD DEFAULT '1' FOR [Success];
  ALTER TABLE [ah_auth_audit] ADD CONSTRAINT [PK_ah_auth_audit_Id] PRIMARY KEY([Id]);
  EXECUTE sp_addextendedproperty N'MS_Description', N'安全审计与登录日志', N'user', N'dbo', N'table', N'ah_auth_audit', NULL, NULL;
  EXECUTE sp_addextendedproperty N'MS_Description', N'自增主键', N'user', N'dbo', N'table', N'ah_auth_audit', N'column', N'Id';
  EXECUTE sp_addextendedproperty N'MS_Description', N'事件时间（UTC）', N'user', N'dbo', N'table', N'ah_auth_audit', N'column', N'At';
  EXECUTE sp_addextendedproperty N'MS_Description', N'类别：auth/permission', N'user', N'dbo', N'table', N'ah_auth_audit', N'column', N'Category';
  EXECUTE sp_addextendedproperty N'MS_Description', N'事件动作，如 login.success', N'user', N'dbo', N'table', N'ah_auth_audit', N'column', N'Action';
  EXECUTE sp_addextendedproperty N'MS_Description', N'是否成功', N'user', N'dbo', N'table', N'ah_auth_audit', N'column', N'Success';
  EXECUTE sp_addextendedproperty N'MS_Description', N'目标用户 ID', N'user', N'dbo', N'table', N'ah_auth_audit', N'column', N'UserId';
  EXECUTE sp_addextendedproperty N'MS_Description', N'目标用户名', N'user', N'dbo', N'table', N'ah_auth_audit', N'column', N'Username';
  EXECUTE sp_addextendedproperty N'MS_Description', N'操作者用户 ID', N'user', N'dbo', N'table', N'ah_auth_audit', N'column', N'ActorId';
  EXECUTE sp_addextendedproperty N'MS_Description', N'操作者用户名', N'user', N'dbo', N'table', N'ah_auth_audit', N'column', N'ActorName';
  EXECUTE sp_addextendedproperty N'MS_Description', N'目标类型：user/role/menu/session', N'user', N'dbo', N'table', N'ah_auth_audit', N'column', N'TargetType';
  EXECUTE sp_addextendedproperty N'MS_Description', N'目标 ID', N'user', N'dbo', N'table', N'ah_auth_audit', N'column', N'TargetId';
  EXECUTE sp_addextendedproperty N'MS_Description', N'人类可读摘要', N'user', N'dbo', N'table', N'ah_auth_audit', N'column', N'Detail';
  EXECUTE sp_addextendedproperty N'MS_Description', N'失败原因', N'user', N'dbo', N'table', N'ah_auth_audit', N'column', N'Reason';
  EXECUTE sp_addextendedproperty N'MS_Description', N'客户端 IP', N'user', N'dbo', N'table', N'ah_auth_audit', N'column', N'Ip';
  EXECUTE sp_addextendedproperty N'MS_Description', N'客户端 User-Agent', N'user', N'dbo', N'table', N'ah_auth_audit', N'column', N'UserAgent';
  EXECUTE sp_addextendedproperty N'MS_Description', N'关联 TraceId', N'user', N'dbo', N'table', N'ah_auth_audit', N'column', N'TraceId';
  CREATE NONCLUSTERED INDEX [ix_ah_auth_audit_at] ON [ah_auth_audit] ([At] DESC);
  CREATE NONCLUSTERED INDEX [ix_ah_auth_audit_category_at] ON [ah_auth_audit] ([Category] ASC, [At] DESC);
  CREATE NONCLUSTERED INDEX [ix_ah_auth_audit_user] ON [ah_auth_audit] ([UserId] ASC);
  CREATE NONCLUSTERED INDEX [ix_ah_auth_audit_trace] ON [ah_auth_audit] ([TraceId] ASC);
  CREATE NONCLUSTERED INDEX [ix_ah_auth_audit_action] ON [ah_auth_audit] ([Action] ASC);
GO

-- PasswordHistoryEntity
CREATE TABLE [ah_password_history](
[Id] int NOT NULL  IDENTITY(1,1),
[UserId] nvarchar(64) NOT NULL  ,
[PasswordHash] nvarchar(512) NOT NULL  ,
[PasswordSalt] nvarchar(256) NOT NULL  ,
[PasswordIterations] int NOT NULL  ,
[CreatedAt] datetime NOT NULL  )
  alter table [ah_password_history] ADD DEFAULT '' FOR [PasswordHash];
  alter table [ah_password_history] ADD DEFAULT '' FOR [PasswordSalt];
  alter table [ah_password_history] ADD DEFAULT '120000' FOR [PasswordIterations];
  ALTER TABLE [ah_password_history] ADD CONSTRAINT [PK_ah_password_history_Id] PRIMARY KEY([Id]);
  EXECUTE sp_addextendedproperty N'MS_Description', N'密码历史', N'user', N'dbo', N'table', N'ah_password_history', NULL, NULL;
  EXECUTE sp_addextendedproperty N'MS_Description', N'自增主键', N'user', N'dbo', N'table', N'ah_password_history', N'column', N'Id';
  EXECUTE sp_addextendedproperty N'MS_Description', N'用户 ID', N'user', N'dbo', N'table', N'ah_password_history', N'column', N'UserId';
  EXECUTE sp_addextendedproperty N'MS_Description', N'历史密码哈希', N'user', N'dbo', N'table', N'ah_password_history', N'column', N'PasswordHash';
  EXECUTE sp_addextendedproperty N'MS_Description', N'历史密码盐', N'user', N'dbo', N'table', N'ah_password_history', N'column', N'PasswordSalt';
  EXECUTE sp_addextendedproperty N'MS_Description', N'PBKDF2 迭代次数', N'user', N'dbo', N'table', N'ah_password_history', N'column', N'PasswordIterations';
  EXECUTE sp_addextendedproperty N'MS_Description', N'创建时间（UTC）', N'user', N'dbo', N'table', N'ah_password_history', N'column', N'CreatedAt';
  CREATE NONCLUSTERED INDEX [ix_ah_password_history_user_created] ON [ah_password_history] ([UserId] ASC, [CreatedAt] DESC);
GO

-- ErrorLogEntity
CREATE TABLE [ah_error_logs](
[Id] int NOT NULL  IDENTITY(1,1),
[At] datetime NOT NULL  ,
[Level] nvarchar(16) NOT NULL  ,
[TraceId] nvarchar(64) NULL  ,
[ExceptionType] nvarchar(256) NOT NULL  ,
[Message] nvarchar(1000) NOT NULL  ,
[StackTrace] TEXT NULL  ,
[Method] nvarchar(8) NOT NULL  ,
[Path] nvarchar(512) NOT NULL  ,
[QueryString] nvarchar(1024) NULL  ,
[Parameters] nvarchar(2000) NULL  ,
[StatusCode] int NOT NULL  ,
[DurationMs] float NOT NULL  ,
[UserId] nvarchar(64) NULL  ,
[Username] nvarchar(64) NULL  ,
[Ip] nvarchar(64) NULL  ,
[UserAgent] nvarchar(512) NULL  )
  alter table [ah_error_logs] ADD DEFAULT 'error' FOR [Level];
  alter table [ah_error_logs] ADD DEFAULT '' FOR [ExceptionType];
  alter table [ah_error_logs] ADD DEFAULT '' FOR [Message];
  alter table [ah_error_logs] ADD DEFAULT 'GET' FOR [Method];
  alter table [ah_error_logs] ADD DEFAULT '' FOR [Path];
  alter table [ah_error_logs] ADD DEFAULT '500' FOR [StatusCode];
  alter table [ah_error_logs] ADD DEFAULT '0' FOR [DurationMs];
  ALTER TABLE [ah_error_logs] ADD CONSTRAINT [PK_ah_error_logs_Id] PRIMARY KEY([Id]);
  EXECUTE sp_addextendedproperty N'MS_Description', N'异常日志', N'user', N'dbo', N'table', N'ah_error_logs', NULL, NULL;
  EXECUTE sp_addextendedproperty N'MS_Description', N'自增主键', N'user', N'dbo', N'table', N'ah_error_logs', N'column', N'Id';
  EXECUTE sp_addextendedproperty N'MS_Description', N'发生时间（UTC）', N'user', N'dbo', N'table', N'ah_error_logs', N'column', N'At';
  EXECUTE sp_addextendedproperty N'MS_Description', N'级别：error/warning', N'user', N'dbo', N'table', N'ah_error_logs', N'column', N'Level';
  EXECUTE sp_addextendedproperty N'MS_Description', N'关联 TraceId', N'user', N'dbo', N'table', N'ah_error_logs', N'column', N'TraceId';
  EXECUTE sp_addextendedproperty N'MS_Description', N'异常类型全名', N'user', N'dbo', N'table', N'ah_error_logs', N'column', N'ExceptionType';
  EXECUTE sp_addextendedproperty N'MS_Description', N'异常消息（截断）', N'user', N'dbo', N'table', N'ah_error_logs', N'column', N'Message';
  EXECUTE sp_addextendedproperty N'MS_Description', N'异常堆栈（截断）', N'user', N'dbo', N'table', N'ah_error_logs', N'column', N'StackTrace';
  EXECUTE sp_addextendedproperty N'MS_Description', N'HTTP 方法', N'user', N'dbo', N'table', N'ah_error_logs', N'column', N'Method';
  EXECUTE sp_addextendedproperty N'MS_Description', N'请求路径', N'user', N'dbo', N'table', N'ah_error_logs', N'column', N'Path';
  EXECUTE sp_addextendedproperty N'MS_Description', N'脱敏后的查询串', N'user', N'dbo', N'table', N'ah_error_logs', N'column', N'QueryString';
  EXECUTE sp_addextendedproperty N'MS_Description', N'脱敏参数摘要', N'user', N'dbo', N'table', N'ah_error_logs', N'column', N'Parameters';
  EXECUTE sp_addextendedproperty N'MS_Description', N'返回状态码', N'user', N'dbo', N'table', N'ah_error_logs', N'column', N'StatusCode';
  EXECUTE sp_addextendedproperty N'MS_Description', N'请求耗时（毫秒）', N'user', N'dbo', N'table', N'ah_error_logs', N'column', N'DurationMs';
  EXECUTE sp_addextendedproperty N'MS_Description', N'用户 ID', N'user', N'dbo', N'table', N'ah_error_logs', N'column', N'UserId';
  EXECUTE sp_addextendedproperty N'MS_Description', N'用户名', N'user', N'dbo', N'table', N'ah_error_logs', N'column', N'Username';
  EXECUTE sp_addextendedproperty N'MS_Description', N'客户端 IP', N'user', N'dbo', N'table', N'ah_error_logs', N'column', N'Ip';
  EXECUTE sp_addextendedproperty N'MS_Description', N'客户端 User-Agent', N'user', N'dbo', N'table', N'ah_error_logs', N'column', N'UserAgent';
  CREATE NONCLUSTERED INDEX [ix_ah_error_logs_at] ON [ah_error_logs] ([At] DESC);
  CREATE NONCLUSTERED INDEX [ix_ah_error_logs_trace] ON [ah_error_logs] ([TraceId] ASC);
  CREATE NONCLUSTERED INDEX [ix_ah_error_logs_level_at] ON [ah_error_logs] ([Level] ASC, [At] DESC);
  CREATE NONCLUSTERED INDEX [ix_ah_error_logs_user] ON [ah_error_logs] ([UserId] ASC);
GO

-- OperationLogEntity
CREATE TABLE [ah_operation_logs](
[Id] int NOT NULL  IDENTITY(1,1),
[At] datetime NOT NULL  ,
[Level] nvarchar(16) NOT NULL  ,
[TraceId] nvarchar(64) NULL  ,
[Module] nvarchar(64) NOT NULL  ,
[Action] nvarchar(64) NOT NULL  ,
[Target] nvarchar(256) NULL  ,
[Method] nvarchar(8) NOT NULL  ,
[Path] nvarchar(512) NOT NULL  ,
[QueryString] nvarchar(1024) NULL  ,
[Parameters] nvarchar(2000) NULL  ,
[StatusCode] int NOT NULL  ,
[Success] bit NOT NULL  ,
[DurationMs] float NOT NULL  ,
[UserId] nvarchar(64) NULL  ,
[Username] nvarchar(64) NULL  ,
[Ip] nvarchar(64) NULL  ,
[UserAgent] nvarchar(512) NULL  ,
[ErrorMessage] nvarchar(1000) NULL  )
  alter table [ah_operation_logs] ADD DEFAULT 'info' FOR [Level];
  alter table [ah_operation_logs] ADD DEFAULT '' FOR [Module];
  alter table [ah_operation_logs] ADD DEFAULT '' FOR [Action];
  alter table [ah_operation_logs] ADD DEFAULT 'POST' FOR [Method];
  alter table [ah_operation_logs] ADD DEFAULT '' FOR [Path];
  alter table [ah_operation_logs] ADD DEFAULT '0' FOR [StatusCode];
  alter table [ah_operation_logs] ADD DEFAULT '0' FOR [Success];
  alter table [ah_operation_logs] ADD DEFAULT '0' FOR [DurationMs];
  ALTER TABLE [ah_operation_logs] ADD CONSTRAINT [PK_ah_operation_logs_Id] PRIMARY KEY([Id]);
  EXECUTE sp_addextendedproperty N'MS_Description', N'操作日志', N'user', N'dbo', N'table', N'ah_operation_logs', NULL, NULL;
  EXECUTE sp_addextendedproperty N'MS_Description', N'自增主键', N'user', N'dbo', N'table', N'ah_operation_logs', N'column', N'Id';
  EXECUTE sp_addextendedproperty N'MS_Description', N'发生时间（UTC）', N'user', N'dbo', N'table', N'ah_operation_logs', N'column', N'At';
  EXECUTE sp_addextendedproperty N'MS_Description', N'级别：info/warning/error', N'user', N'dbo', N'table', N'ah_operation_logs', N'column', N'Level';
  EXECUTE sp_addextendedproperty N'MS_Description', N'关联 TraceId', N'user', N'dbo', N'table', N'ah_operation_logs', N'column', N'TraceId';
  EXECUTE sp_addextendedproperty N'MS_Description', N'业务模块', N'user', N'dbo', N'table', N'ah_operation_logs', N'column', N'Module';
  EXECUTE sp_addextendedproperty N'MS_Description', N'操作动作', N'user', N'dbo', N'table', N'ah_operation_logs', N'column', N'Action';
  EXECUTE sp_addextendedproperty N'MS_Description', N'操作目标', N'user', N'dbo', N'table', N'ah_operation_logs', N'column', N'Target';
  EXECUTE sp_addextendedproperty N'MS_Description', N'HTTP 方法', N'user', N'dbo', N'table', N'ah_operation_logs', N'column', N'Method';
  EXECUTE sp_addextendedproperty N'MS_Description', N'请求路径', N'user', N'dbo', N'table', N'ah_operation_logs', N'column', N'Path';
  EXECUTE sp_addextendedproperty N'MS_Description', N'脱敏后的查询串', N'user', N'dbo', N'table', N'ah_operation_logs', N'column', N'QueryString';
  EXECUTE sp_addextendedproperty N'MS_Description', N'脱敏参数摘要', N'user', N'dbo', N'table', N'ah_operation_logs', N'column', N'Parameters';
  EXECUTE sp_addextendedproperty N'MS_Description', N'返回状态码', N'user', N'dbo', N'table', N'ah_operation_logs', N'column', N'StatusCode';
  EXECUTE sp_addextendedproperty N'MS_Description', N'是否成功', N'user', N'dbo', N'table', N'ah_operation_logs', N'column', N'Success';
  EXECUTE sp_addextendedproperty N'MS_Description', N'请求耗时（毫秒）', N'user', N'dbo', N'table', N'ah_operation_logs', N'column', N'DurationMs';
  EXECUTE sp_addextendedproperty N'MS_Description', N'用户 ID', N'user', N'dbo', N'table', N'ah_operation_logs', N'column', N'UserId';
  EXECUTE sp_addextendedproperty N'MS_Description', N'用户名', N'user', N'dbo', N'table', N'ah_operation_logs', N'column', N'Username';
  EXECUTE sp_addextendedproperty N'MS_Description', N'客户端 IP', N'user', N'dbo', N'table', N'ah_operation_logs', N'column', N'Ip';
  EXECUTE sp_addextendedproperty N'MS_Description', N'客户端 User-Agent', N'user', N'dbo', N'table', N'ah_operation_logs', N'column', N'UserAgent';
  EXECUTE sp_addextendedproperty N'MS_Description', N'失败错误摘要', N'user', N'dbo', N'table', N'ah_operation_logs', N'column', N'ErrorMessage';
  CREATE NONCLUSTERED INDEX [ix_ah_operation_logs_at] ON [ah_operation_logs] ([At] DESC);
  CREATE NONCLUSTERED INDEX [ix_ah_operation_logs_trace] ON [ah_operation_logs] ([TraceId] ASC);
  CREATE NONCLUSTERED INDEX [ix_ah_operation_logs_module_action_at] ON [ah_operation_logs] ([Module] ASC, [Action] ASC, [At] DESC);
  CREATE NONCLUSTERED INDEX [ix_ah_operation_logs_user] ON [ah_operation_logs] ([UserId] ASC);
  CREATE NONCLUSTERED INDEX [ix_ah_operation_logs_result_at] ON [ah_operation_logs] ([Success] ASC, [At] DESC);
GO

-- NotificationEntity
CREATE TABLE [ah_notifications](
[Id] int IDENTITY(1,1) NOT NULL  ,
[Type] nvarchar(16) NOT NULL  DEFAULT 'announcement' ,
[Level] nvarchar(16) NOT NULL  DEFAULT 'info' ,
[Title] nvarchar(200) NOT NULL  DEFAULT '' ,
[Body] nvarchar(8000) NOT NULL  DEFAULT '' ,
[Source] nvarchar(32) NOT NULL  DEFAULT 'manual' ,
[Link] nvarchar(512) NULL ,
[TargetScope] nvarchar(16) NOT NULL  DEFAULT 'all' ,
[TargetValue] nvarchar(512) NULL ,
[Status] nvarchar(16) NOT NULL  DEFAULT 'published' ,
[PublishAt] datetime NOT NULL  ,
[ExpiresAt] datetime NULL ,
[Enabled] bit NOT NULL  DEFAULT 1 ,
[DedupKey] nvarchar(160) NULL ,
[CreatedBy] nvarchar(64) NULL ,
[CreatedByName] nvarchar(128) NULL ,
[CreatedAt] datetime NOT NULL  ,
[UpdatedAt] datetime NOT NULL  ,
[Occurrences] int NOT NULL  DEFAULT 1 ,
[LastOccurredAt] datetime NULL ,
  ALTER TABLE [ah_notifications] ADD CONSTRAINT [PK_ah_notifications_Id] PRIMARY KEY([Id]);
  EXECUTE sp_addextendedproperty N'MS_Description', N'站内公告与系统告警', N'user', N'dbo', N'table', N'ah_notifications', NULL, NULL;
  EXECUTE sp_addextendedproperty N'MS_Description', N'类型：announcement/alert', N'user', N'dbo', N'table', N'ah_notifications', N'column', N'Type';
  EXECUTE sp_addextendedproperty N'MS_Description', N'级别：info/warning/error', N'user', N'dbo', N'table', N'ah_notifications', N'column', N'Level';
  EXECUTE sp_addextendedproperty N'MS_Description', N'标题', N'user', N'dbo', N'table', N'ah_notifications', N'column', N'Title';
  EXECUTE sp_addextendedproperty N'MS_Description', N'正文（纯文本）', N'user', N'dbo', N'table', N'ah_notifications', N'column', N'Body';
  EXECUTE sp_addextendedproperty N'MS_Description', N'来源', N'user', N'dbo', N'table', N'ah_notifications', N'column', N'Source';
  EXECUTE sp_addextendedproperty N'MS_Description', N'关联链接（站内路径或 http(s)）', N'user', N'dbo', N'table', N'ah_notifications', N'column', N'Link';
  EXECUTE sp_addextendedproperty N'MS_Description', N'目标范围：all/role/user', N'user', N'dbo', N'table', N'ah_notifications', N'column', N'TargetScope';
  EXECUTE sp_addextendedproperty N'MS_Description', N'目标值：角色 ID / 用户 ID（逗号分隔）', N'user', N'dbo', N'table', N'ah_notifications', N'column', N'TargetValue';
  EXECUTE sp_addextendedproperty N'MS_Description', N'状态：draft/published', N'user', N'dbo', N'table', N'ah_notifications', N'column', N'Status';
  EXECUTE sp_addextendedproperty N'MS_Description', N'发布时间（UTC，定时发布依据）', N'user', N'dbo', N'table', N'ah_notifications', N'column', N'PublishAt';
  EXECUTE sp_addextendedproperty N'MS_Description', N'过期时间（UTC，空表示永不过期）', N'user', N'dbo', N'table', N'ah_notifications', N'column', N'ExpiresAt';
  EXECUTE sp_addextendedproperty N'MS_Description', N'是否启用', N'user', N'dbo', N'table', N'ah_notifications', N'column', N'Enabled';
  EXECUTE sp_addextendedproperty N'MS_Description', N'去重键（告警合并）', N'user', N'dbo', N'table', N'ah_notifications', N'column', N'DedupKey';
  EXECUTE sp_addextendedproperty N'MS_Description', N'创建人用户 ID', N'user', N'dbo', N'table', N'ah_notifications', N'column', N'CreatedBy';
  EXECUTE sp_addextendedproperty N'MS_Description', N'创建人显示名', N'user', N'dbo', N'table', N'ah_notifications', N'column', N'CreatedByName';
  EXECUTE sp_addextendedproperty N'MS_Description', N'创建时间（UTC）', N'user', N'dbo', N'table', N'ah_notifications', N'column', N'CreatedAt';
  EXECUTE sp_addextendedproperty N'MS_Description', N'更新时间（UTC）', N'user', N'dbo', N'table', N'ah_notifications', N'column', N'UpdatedAt';
  EXECUTE sp_addextendedproperty N'MS_Description', N'累计发生次数', N'user', N'dbo', N'table', N'ah_notifications', N'column', N'Occurrences';
  EXECUTE sp_addextendedproperty N'MS_Description', N'最近一次发生时间（UTC）', N'user', N'dbo', N'table', N'ah_notifications', N'column', N'LastOccurredAt';
  CREATE NONCLUSTERED INDEX [ix_ah_notifications_type_publish] ON [ah_notifications] ([Type] ASC, [PublishAt] DESC);
  CREATE NONCLUSTERED INDEX [ix_ah_notifications_dedup] ON [ah_notifications] ([DedupKey] ASC);
  CREATE NONCLUSTERED INDEX [ix_ah_notifications_scope] ON [ah_notifications] ([TargetScope] ASC);
GO

-- NotificationReadEntity
CREATE TABLE [ah_notification_reads](
[Id] int IDENTITY(1,1) NOT NULL  ,
[NotificationId] int NOT NULL  ,
[UserId] nvarchar(64) NOT NULL  ,
[ReadAt] datetime NOT NULL  ,
  ALTER TABLE [ah_notification_reads] ADD CONSTRAINT [PK_ah_notification_reads_Id] PRIMARY KEY([Id]);
  EXECUTE sp_addextendedproperty N'MS_Description', N'通知已读状态', N'user', N'dbo', N'table', N'ah_notification_reads', NULL, NULL;
  EXECUTE sp_addextendedproperty N'MS_Description', N'通知 ID', N'user', N'dbo', N'table', N'ah_notification_reads', N'column', N'NotificationId';
  EXECUTE sp_addextendedproperty N'MS_Description', N'用户 ID', N'user', N'dbo', N'table', N'ah_notification_reads', N'column', N'UserId';
  EXECUTE sp_addextendedproperty N'MS_Description', N'已读时间（UTC）', N'user', N'dbo', N'table', N'ah_notification_reads', N'column', N'ReadAt';
  CREATE UNIQUE NONCLUSTERED INDEX [ux_ah_notification_reads_notification_user] ON [ah_notification_reads] ([NotificationId] ASC, [UserId] ASC);
  CREATE NONCLUSTERED INDEX [ix_ah_notification_reads_user] ON [ah_notification_reads] ([UserId] ASC);
GO
