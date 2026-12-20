using SqlSugar;

namespace AgentHarness.Data;

/// <summary>团队定义：引用现有 Agent 档案，策略与预算在创建运行时固化。</summary>
[SugarTable("ah_agent_teams", "多智能体团队")]
[SugarIndex("ix_ah_agent_teams_enabled_updated", nameof(Enabled), OrderByType.Asc, nameof(UpdatedAt), OrderByType.Desc)]
public sealed class AgentTeamEntity
{
    [SugarColumn(ColumnName = nameof(Id), Length = 64, IsPrimaryKey = true, ColumnDescription = "团队标识")]
    public string Id { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Name), Length = 128, DefaultValue = "''", ColumnDescription = "显示名称")]
    public string Name { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Description), Length = 512, IsNullable = true, ColumnDescription = "描述")]
    public string? Description { get; set; }

    [SugarColumn(ColumnName = nameof(Strategy), Length = 24, DefaultValue = "'sequential'", ColumnDescription = "sequential/parallel/supervisor")]
    public string Strategy { get; set; } = "sequential";

    [SugarColumn(ColumnName = nameof(FailurePolicy), Length = 24, DefaultValue = "'fail_fast'", ColumnDescription = "fail_fast/continue")]
    public string FailurePolicy { get; set; } = "fail_fast";

    [SugarColumn(ColumnName = nameof(MaxMembers), DefaultValue = "12", ColumnDescription = "成员上限")]
    public int MaxMembers { get; set; } = 12;

    [SugarColumn(ColumnName = nameof(MaxConcurrency), DefaultValue = "3", ColumnDescription = "并行上限")]
    public int MaxConcurrency { get; set; } = 3;

    [SugarColumn(ColumnName = nameof(MaxDepth), DefaultValue = "1", ColumnDescription = "嵌套深度上限")]
    public int MaxDepth { get; set; } = 1;

    [SugarColumn(ColumnName = nameof(MaxTokens), DefaultValue = "100000", ColumnDescription = "token 预算（0 不限）")]
    public int MaxTokens { get; set; } = 100_000;

    [SugarColumn(ColumnName = nameof(MaxWallClockSeconds), DefaultValue = "900", ColumnDescription = "墙钟预算秒（0 不限）")]
    public int MaxWallClockSeconds { get; set; } = 900;

    [SugarColumn(ColumnName = nameof(MaxHandoffs), DefaultValue = "12", ColumnDescription = "交接上限")]
    public int MaxHandoffs { get; set; } = 12;

    [SugarColumn(ColumnName = nameof(MaxRounds), DefaultValue = "3", ColumnDescription = "群聊/辩论轮次上限")]
    public int MaxRounds { get; set; } = 3;

    [SugarColumn(ColumnName = nameof(MaxRetries), DefaultValue = "0", ColumnDescription = "单成员失败重试次数")]
    public int MaxRetries { get; set; }

    [SugarColumn(ColumnName = nameof(SupervisorMemberId), Length = 64, IsNullable = true, ColumnDescription = "监督者成员")]
    public string? SupervisorMemberId { get; set; }

    [SugarColumn(ColumnName = nameof(Enabled), DefaultValue = "1", ColumnDescription = "是否启用")]
    public bool Enabled { get; set; } = true;

    [SugarColumn(ColumnName = nameof(IsSystem), DefaultValue = "0", ColumnDescription = "是否系统内置")]
    public bool IsSystem { get; set; }

    [SugarColumn(ColumnName = nameof(SeedSource), Length = 192, IsNullable = true, ColumnDescription = "种子来源")]
    public string? SeedSource { get; set; }

    [SugarColumn(ColumnName = nameof(Version), DefaultValue = "0", ColumnDescription = "乐观并发版本")]
    public int Version { get; set; }

    [SugarColumn(ColumnName = nameof(CreatedBy), Length = 64, IsNullable = true, ColumnDescription = "创建人")]
    public string? CreatedBy { get; set; }

    [SugarColumn(ColumnName = nameof(CreatedAt), ColumnDescription = "创建时间（UTC）")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    [SugarColumn(ColumnName = nameof(UpdatedAt), ColumnDescription = "更新时间（UTC）")]
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>团队成员：只引用 Agent 档案，可收窄工具/技能/MCP。</summary>
[SugarTable("ah_agent_team_members", "多智能体团队成员")]
[SugarIndex("ux_ah_agent_team_members_team_member", nameof(TeamId), OrderByType.Asc, nameof(MemberId), OrderByType.Asc, true)]
[SugarIndex("ix_ah_agent_team_members_team_sort", nameof(TeamId), OrderByType.Asc, nameof(SortOrder), OrderByType.Asc)]
public sealed class AgentTeamMemberEntity
{
    [SugarColumn(ColumnName = nameof(Id), IsPrimaryKey = true, IsIdentity = true, ColumnDescription = "自增主键")]
    public int Id { get; set; }

    [SugarColumn(ColumnName = nameof(TeamId), Length = 64, ColumnDescription = "团队 ID")]
    public string TeamId { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(MemberId), Length = 64, ColumnDescription = "团队内成员标识")]
    public string MemberId { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(AgentId), Length = 64, IsNullable = true, ColumnDescription = "Agent 档案 ID（嵌套团队时为空）")]
    public string AgentId { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(NestedTeamId), Length = 64, IsNullable = true, ColumnDescription = "嵌套团队 ID")]
    public string? NestedTeamId { get; set; }

    [SugarColumn(ColumnName = nameof(Name), Length = 128, DefaultValue = "''", ColumnDescription = "成员显示名")]
    public string Name { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Role), Length = 24, DefaultValue = "'worker'", ColumnDescription = "lead/worker/supervisor/reviewer")]
    public string Role { get; set; } = "worker";

    [SugarColumn(ColumnName = nameof(SortOrder), DefaultValue = "0", ColumnDescription = "顺序编排顺序")]
    public int SortOrder { get; set; }

    [SugarColumn(ColumnName = nameof(Weight), DefaultValue = "1", ColumnDescription = "权重")]
    public int Weight { get; set; } = 1;

    [SugarColumn(ColumnName = nameof(Enabled), DefaultValue = "1", ColumnDescription = "是否启用")]
    public bool Enabled { get; set; } = true;

    [SugarColumn(ColumnName = nameof(ToolAllowJson), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "工具白名单 JSON")]
    public string? ToolAllowJson { get; set; }

    [SugarColumn(ColumnName = nameof(SkillAllowJson), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "技能白名单 JSON")]
    public string? SkillAllowJson { get; set; }

    [SugarColumn(ColumnName = nameof(McpAllowJson), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "MCP 白名单 JSON")]
    public string? McpAllowJson { get; set; }

    [SugarColumn(ColumnName = nameof(Instructions), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "成员附加指令")]
    public string? Instructions { get; set; }

    [SugarColumn(ColumnName = nameof(CreatedAt), ColumnDescription = "创建时间（UTC）")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    [SugarColumn(ColumnName = nameof(UpdatedAt), ColumnDescription = "更新时间（UTC）")]
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>团队运行：团队快照 + 预算快照 + 租约，重启后明确终态。</summary>
[SugarTable("ah_team_runs", "多智能体运行")]
[SugarIndex("ix_ah_team_runs_team_created", nameof(TeamId), OrderByType.Asc, nameof(CreatedAt), OrderByType.Desc)]
[SugarIndex("ix_ah_team_runs_status_created", nameof(Status), OrderByType.Asc, nameof(CreatedAt), OrderByType.Desc)]
[SugarIndex("ix_ah_team_runs_owner_created", nameof(OwnerUserId), OrderByType.Asc, nameof(CreatedAt), OrderByType.Desc)]
public sealed class TeamRunEntity
{
    [SugarColumn(ColumnName = nameof(Id), Length = 64, IsPrimaryKey = true, ColumnDescription = "运行 ID")]
    public string Id { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(TeamId), Length = 64, ColumnDescription = "团队 ID")]
    public string TeamId { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(TeamName), Length = 128, ColumnDescription = "团队名称快照")]
    public string TeamName { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Strategy), Length = 24, ColumnDescription = "策略快照")]
    public string Strategy { get; set; } = "sequential";

    [SugarColumn(ColumnName = nameof(FailurePolicy), Length = 24, ColumnDescription = "失败策略快照")]
    public string FailurePolicy { get; set; } = "fail_fast";

    [SugarColumn(ColumnName = nameof(Status), Length = 24, ColumnDescription = "运行状态")]
    public string Status { get; set; } = "queued";

    [SugarColumn(ColumnName = nameof(Goal), ColumnDataType = "TEXT", ColumnDescription = "目标")]
    public string Goal { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(InputJson), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "结构化输入")]
    public string? InputJson { get; set; }

    [SugarColumn(ColumnName = nameof(TeamSnapshotJson), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "团队定义快照 JSON")]
    public string? TeamSnapshotJson { get; set; }

    [SugarColumn(ColumnName = nameof(ResultJson), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "聚合结果 JSON")]
    public string? ResultJson { get; set; }

    [SugarColumn(ColumnName = nameof(Error), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "错误信息")]
    public string? Error { get; set; }

    [SugarColumn(ColumnName = nameof(BudgetJson), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "预算快照 JSON")]
    public string? BudgetJson { get; set; }

    [SugarColumn(ColumnName = nameof(UsageJson), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "用量 JSON")]
    public string? UsageJson { get; set; }

    [SugarColumn(ColumnName = nameof(OwnerUserId), Length = 64, IsNullable = true, ColumnDescription = "发起用户")]
    public string? OwnerUserId { get; set; }

    [SugarColumn(ColumnName = nameof(OwnerSessionId), Length = 64, IsNullable = true, ColumnDescription = "父会话")]
    public string? OwnerSessionId { get; set; }

    [SugarColumn(ColumnName = nameof(ParentAgentId), Length = 64, IsNullable = true, ColumnDescription = "父 Agent")]
    public string? ParentAgentId { get; set; }

    [SugarColumn(ColumnName = nameof(Depth), DefaultValue = "0", ColumnDescription = "运行深度")]
    public int Depth { get; set; }

    [SugarColumn(ColumnName = nameof(ParentRunId), Length = 64, IsNullable = true, ColumnDescription = "父 TeamRun（嵌套团队）")]
    public string? ParentRunId { get; set; }

    [SugarColumn(ColumnName = nameof(ResumeFromCheckpoint), DefaultValue = "0", ColumnDescription = "是否从检查点恢复")]
    public bool ResumeFromCheckpoint { get; set; }

    [SugarColumn(ColumnName = nameof(LeaseOwner), Length = 64, IsNullable = true, ColumnDescription = "租约持有者")]
    public string? LeaseOwner { get; set; }

    [SugarColumn(ColumnName = nameof(LeaseUntil), IsNullable = true, ColumnDescription = "租约到期（UTC）")]
    public DateTime? LeaseUntil { get; set; }

    [SugarColumn(ColumnName = nameof(HeartbeatAt), IsNullable = true, ColumnDescription = "心跳（UTC）")]
    public DateTime? HeartbeatAt { get; set; }

    [SugarColumn(ColumnName = nameof(Attempt), DefaultValue = "0", ColumnDescription = "认领次数")]
    public int Attempt { get; set; }

    [SugarColumn(ColumnName = nameof(CancelReason), Length = 32, IsNullable = true, ColumnDescription = "取消原因")]
    public string? CancelReason { get; set; }

    /// <summary>运行级审批模式覆盖（readonly/all/deny）；为空时沿用进程默认。</summary>
    [SugarColumn(ColumnName = nameof(ApprovalMode), Length = 16, IsNullable = true, ColumnDescription = "审批模式覆盖：readonly/all/deny")]
    public string? ApprovalMode { get; set; }

    [SugarColumn(ColumnName = nameof(CreatedBy), Length = 64, IsNullable = true, ColumnDescription = "发起人")]
    public string? CreatedBy { get; set; }

    [SugarColumn(ColumnName = nameof(CreatedAt), ColumnDescription = "创建时间（UTC）")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    [SugarColumn(ColumnName = nameof(StartedAt), IsNullable = true, ColumnDescription = "开始时间（UTC）")]
    public DateTime? StartedAt { get; set; }

    [SugarColumn(ColumnName = nameof(CompletedAt), IsNullable = true, ColumnDescription = "完成时间（UTC）")]
    public DateTime? CompletedAt { get; set; }

    [SugarColumn(ColumnName = nameof(Version), DefaultValue = "0", ColumnDescription = "乐观并发版本")]
    public int Version { get; set; }
}

/// <summary>子智能体运行：独立子会话 + 简报 + 结构化输出。</summary>
[SugarTable("ah_team_agent_runs", "多智能体子运行")]
[SugarIndex("ix_ah_team_agent_runs_run_sort", nameof(RunId), OrderByType.Asc, nameof(SortOrder), OrderByType.Asc)]
public sealed class TeamAgentRunEntity
{
    [SugarColumn(ColumnName = nameof(Id), Length = 64, IsPrimaryKey = true, ColumnDescription = "子运行 ID")]
    public string Id { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(RunId), Length = 64, ColumnDescription = "TeamRun ID")]
    public string RunId { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(MemberId), Length = 64, ColumnDescription = "成员标识")]
    public string MemberId { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(AgentId), Length = 64, ColumnDescription = "Agent 档案")]
    public string AgentId { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Role), Length = 24, ColumnDescription = "角色")]
    public string Role { get; set; } = "worker";

    [SugarColumn(ColumnName = nameof(Status), Length = 24, ColumnDescription = "子运行状态")]
    public string Status { get; set; } = "pending";

    [SugarColumn(ColumnName = nameof(TaskBrief), ColumnDataType = "TEXT", ColumnDescription = "任务简报")]
    public string TaskBrief { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(OutputText), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "最终输出")]
    public string? OutputText { get; set; }

    [SugarColumn(ColumnName = nameof(Error), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "错误")]
    public string? Error { get; set; }

    [SugarColumn(ColumnName = nameof(ChildSessionId), Length = 64, IsNullable = true, ColumnDescription = "子会话")]
    public string? ChildSessionId { get; set; }

    [SugarColumn(ColumnName = nameof(ParentAgentRunId), Length = 64, IsNullable = true, ColumnDescription = "父 AgentRun")]
    public string? ParentAgentRunId { get; set; }

    [SugarColumn(ColumnName = nameof(HandoffFromMemberId), Length = 64, IsNullable = true, ColumnDescription = "交接来源")]
    public string? HandoffFromMemberId { get; set; }

    [SugarColumn(ColumnName = nameof(Depth), DefaultValue = "0", ColumnDescription = "子运行深度")]
    public int Depth { get; set; }

    [SugarColumn(ColumnName = nameof(Attempt), DefaultValue = "0", ColumnDescription = "尝试次数")]
    public int Attempt { get; set; }

    [SugarColumn(ColumnName = nameof(SortOrder), DefaultValue = "0", ColumnDescription = "展示顺序")]
    public int SortOrder { get; set; }

    [SugarColumn(ColumnName = nameof(InputTokens), ColumnDataType = "bigint", DefaultValue = "0", ColumnDescription = "输入 token")]
    public long InputTokens { get; set; }

    [SugarColumn(ColumnName = nameof(OutputTokens), ColumnDataType = "bigint", DefaultValue = "0", ColumnDescription = "输出 token")]
    public long OutputTokens { get; set; }

    [SugarColumn(ColumnName = nameof(DurationMs), ColumnDataType = "bigint", DefaultValue = "0", ColumnDescription = "耗时毫秒")]
    public long DurationMs { get; set; }

    [SugarColumn(ColumnName = nameof(CreatedAt), ColumnDescription = "创建时间（UTC）")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    [SugarColumn(ColumnName = nameof(StartedAt), IsNullable = true, ColumnDescription = "开始时间（UTC）")]
    public DateTime? StartedAt { get; set; }

    [SugarColumn(ColumnName = nameof(CompletedAt), IsNullable = true, ColumnDescription = "完成时间（UTC）")]
    public DateTime? CompletedAt { get; set; }
}

/// <summary>交接记录：每次委派/回传都留痕。</summary>
[SugarTable("ah_team_handoffs", "多智能体交接")]
[SugarIndex("ix_ah_team_handoffs_run_created", nameof(RunId), OrderByType.Asc, nameof(CreatedAt), OrderByType.Asc)]
public sealed class TeamHandoffEntity
{
    [SugarColumn(ColumnName = nameof(Id), Length = 64, IsPrimaryKey = true, ColumnDescription = "交接 ID")]
    public string Id { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(RunId), Length = 64, ColumnDescription = "TeamRun ID")]
    public string RunId { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(FromMemberId), Length = 64, ColumnDescription = "来源成员")]
    public string FromMemberId { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(ToMemberId), Length = 64, ColumnDescription = "目标成员")]
    public string ToMemberId { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Reason), Length = 512, IsNullable = true, ColumnDescription = "原因")]
    public string? Reason { get; set; }

    [SugarColumn(ColumnName = nameof(Brief), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "交接简报")]
    public string? Brief { get; set; }

    [SugarColumn(ColumnName = nameof(PayloadJson), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "结构化上下文包")]
    public string? PayloadJson { get; set; }

    [SugarColumn(ColumnName = nameof(Status), Length = 24, DefaultValue = "'completed'", ColumnDescription = "状态")]
    public string Status { get; set; } = "completed";

    [SugarColumn(ColumnName = nameof(CreatedAt), ColumnDescription = "创建时间（UTC）")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    [SugarColumn(ColumnName = nameof(CompletedAt), IsNullable = true, ColumnDescription = "完成时间（UTC）")]
    public DateTime? CompletedAt { get; set; }
}

/// <summary>产物：显式传递，不共享父会话。</summary>
[SugarTable("ah_team_artifacts", "多智能体产物")]
[SugarIndex("ix_ah_team_artifacts_run_created", nameof(RunId), OrderByType.Asc, nameof(CreatedAt), OrderByType.Asc)]
public sealed class TeamArtifactEntity
{
    [SugarColumn(ColumnName = nameof(Id), Length = 64, IsPrimaryKey = true, ColumnDescription = "产物 ID")]
    public string Id { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(RunId), Length = 64, ColumnDescription = "TeamRun ID")]
    public string RunId { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(AgentRunId), Length = 64, IsNullable = true, ColumnDescription = "AgentRun ID")]
    public string? AgentRunId { get; set; }

    [SugarColumn(ColumnName = nameof(MemberId), Length = 64, IsNullable = true, ColumnDescription = "成员标识")]
    public string? MemberId { get; set; }

    [SugarColumn(ColumnName = nameof(Name), Length = 128, ColumnDescription = "产物名")]
    public string Name { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Kind), Length = 32, DefaultValue = "'text'", ColumnDescription = "text/json/file")]
    public string Kind { get; set; } = "text";

    [SugarColumn(ColumnName = nameof(Content), ColumnDataType = "TEXT", ColumnDescription = "内容")]
    public string Content { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(ContentHash), Length = 64, ColumnDescription = "内容哈希")]
    public string ContentHash { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(SizeChars), DefaultValue = "0", ColumnDescription = "字符数")]
    public int SizeChars { get; set; }

    [SugarColumn(ColumnName = nameof(CreatedAt), ColumnDescription = "创建时间（UTC）")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>团队事件：里程碑可回放；高频 delta 不落库。</summary>
[SugarTable("ah_team_run_events", "多智能体运行事件")]
[SugarIndex("ux_ah_team_run_events_run_seq", nameof(RunId), OrderByType.Asc, nameof(Seq), OrderByType.Asc, true)]
public sealed class TeamRunEventEntity
{
    [SugarColumn(ColumnName = nameof(Id), IsPrimaryKey = true, IsIdentity = true, ColumnDescription = "自增主键")]
    public int Id { get; set; }

    [SugarColumn(ColumnName = nameof(RunId), Length = 64, ColumnDescription = "TeamRun ID")]
    public string RunId { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Seq), ColumnDataType = "bigint", ColumnDescription = "运行内序号")]
    public long Seq { get; set; }

    [SugarColumn(ColumnName = nameof(Type), Length = 40, ColumnDescription = "事件类型")]
    public string Type { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(PayloadJson), ColumnDataType = "TEXT", ColumnDescription = "载荷 JSON")]
    public string PayloadJson { get; set; } = "{}";

    [SugarColumn(ColumnName = nameof(At), ColumnDescription = "发生时间（UTC）")]
    public DateTime At { get; set; } = DateTime.UtcNow;
}

/// <summary>运行检查点：成员边界落库，重启后从最近检查点继续。</summary>
[SugarTable("ah_team_run_checkpoints", "多智能体运行检查点")]
[SugarIndex("ux_ah_team_run_checkpoints_run_seq", nameof(RunId), OrderByType.Asc, nameof(Seq), OrderByType.Asc, true)]
public sealed class TeamCheckpointEntity
{
    [SugarColumn(ColumnName = nameof(Id), IsPrimaryKey = true, IsIdentity = true, ColumnDescription = "自增主键")]
    public int Id { get; set; }

    [SugarColumn(ColumnName = nameof(RunId), Length = 64, ColumnDescription = "TeamRun ID")]
    public string RunId { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Seq), ColumnDataType = "bigint", ColumnDescription = "检查点序号")]
    public long Seq { get; set; }

    [SugarColumn(ColumnName = nameof(Strategy), Length = 24, ColumnDescription = "策略快照")]
    public string Strategy { get; set; } = "sequential";

    [SugarColumn(ColumnName = nameof(PayloadJson), ColumnDataType = "TEXT", ColumnDescription = "检查点载荷 JSON")]
    public string PayloadJson { get; set; } = "{}";

    [SugarColumn(ColumnName = nameof(CreatedAt), ColumnDescription = "创建时间（UTC）")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
