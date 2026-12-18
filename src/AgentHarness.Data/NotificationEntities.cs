using SqlSugar;

namespace AgentHarness.Data;

/// <summary>
/// 站内通知：管理员公告（announcement）与系统告警（alert）共用一张表。
/// 公告由管理端创建，支持草稿/定时发布/过期/目标范围；告警由真实运行时事件生成，
/// 通过 DedupKey 合并同类事件，只更新时间与次数，避免每次启动重复插入。
/// </summary>
[SugarTable("ah_notifications", "站内公告与系统告警")]
[SugarIndex("ix_ah_notifications_type_publish", nameof(Type), OrderByType.Asc, nameof(PublishAt), OrderByType.Desc)]
[SugarIndex("ix_ah_notifications_dedup", nameof(DedupKey), OrderByType.Asc)]
[SugarIndex("ix_ah_notifications_scope", nameof(TargetScope), OrderByType.Asc)]
public sealed class NotificationEntity
{
    [SugarColumn(ColumnName = nameof(Id), IsPrimaryKey = true, IsIdentity = true, ColumnDescription = "自增主键")]
    public int Id { get; set; }

    /// <summary>通知类型：announcement（公告）/ alert（系统告警）。</summary>
    [SugarColumn(ColumnName = nameof(Type), Length = 16, DefaultValue = "'announcement'", ColumnDescription = "类型：announcement/alert")]
    public string Type { get; set; } = "announcement";

    /// <summary>级别：info / warning / error。</summary>
    [SugarColumn(ColumnName = nameof(Level), Length = 16, DefaultValue = "'info'", ColumnDescription = "级别：info/warning/error")]
    public string Level { get; set; } = "info";

    [SugarColumn(ColumnName = nameof(Title), Length = 200, DefaultValue = "''", ColumnDescription = "标题")]
    public string Title { get; set; } = string.Empty;

    /// <summary>正文按纯文本渲染，前端使用文本插值而非 v-html。</summary>
    [SugarColumn(ColumnName = nameof(Body), Length = 8000, DefaultValue = "''", ColumnDescription = "正文（纯文本）")]
    public string Body { get; set; } = string.Empty;

    /// <summary>来源：manual / model / mcp / database / seed / config。</summary>
    [SugarColumn(ColumnName = nameof(Source), Length = 32, DefaultValue = "'manual'", ColumnDescription = "来源")]
    public string Source { get; set; } = "manual";

    /// <summary>关联页面：仅允许站内路径（/ 开头）或 http(s) 绝对地址。</summary>
    [SugarColumn(ColumnName = nameof(Link), Length = 512, IsNullable = true, ColumnDescription = "关联链接（站内路径或 http(s)）")]
    public string? Link { get; set; }

    /// <summary>目标范围：all（全员）/ role（角色）/ user（指定用户）。</summary>
    [SugarColumn(ColumnName = nameof(TargetScope), Length = 16, DefaultValue = "'all'", ColumnDescription = "目标范围：all/role/user")]
    public string TargetScope { get; set; } = "all";

    /// <summary>role 时存逗号分隔的角色 ID；user 时存逗号分隔的用户 ID；all 时为空。</summary>
    [SugarColumn(ColumnName = nameof(TargetValue), Length = 512, IsNullable = true, ColumnDescription = "目标值：角色 ID / 用户 ID（逗号分隔）")]
    public string? TargetValue { get; set; }

    /// <summary>发布状态：draft（草稿）/ published（已发布）。</summary>
    [SugarColumn(ColumnName = nameof(Status), Length = 16, DefaultValue = "'published'", ColumnDescription = "状态：draft/published")]
    public string Status { get; set; } = "published";

    [SugarColumn(ColumnName = nameof(PublishAt), ColumnDescription = "发布时间（UTC，定时发布依据）")]
    public DateTime PublishAt { get; set; } = DateTime.UtcNow;

    [SugarColumn(ColumnName = nameof(ExpiresAt), IsNullable = true, ColumnDescription = "过期时间（UTC，空表示永不过期）")]
    public DateTime? ExpiresAt { get; set; }

    [SugarColumn(ColumnName = nameof(Enabled), DefaultValue = "1", ColumnDescription = "是否启用")]
    public bool Enabled { get; set; } = true;

    /// <summary>告警去重键：同类事件只保留一行并累加次数；公告可为空。</summary>
    [SugarColumn(ColumnName = nameof(DedupKey), Length = 160, IsNullable = true, ColumnDescription = "去重键（告警合并）")]
    public string? DedupKey { get; set; }

    [SugarColumn(ColumnName = nameof(CreatedBy), Length = 64, IsNullable = true, ColumnDescription = "创建人用户 ID")]
    public string? CreatedBy { get; set; }

    [SugarColumn(ColumnName = nameof(CreatedByName), Length = 128, IsNullable = true, ColumnDescription = "创建人显示名")]
    public string? CreatedByName { get; set; }

    [SugarColumn(ColumnName = nameof(CreatedAt), ColumnDescription = "创建时间（UTC）")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    [SugarColumn(ColumnName = nameof(UpdatedAt), ColumnDescription = "更新时间（UTC）")]
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>告警累计发生次数（公告固定为 1）。</summary>
    [SugarColumn(ColumnName = nameof(Occurrences), DefaultValue = "1", ColumnDescription = "累计发生次数")]
    public int Occurrences { get; set; } = 1;

    [SugarColumn(ColumnName = nameof(LastOccurredAt), IsNullable = true, ColumnDescription = "最近一次发生时间（UTC）")]
    public DateTime? LastOccurredAt { get; set; }
}

/// <summary>用户已读状态；按“通知 + 用户”唯一，避免重复写入。</summary>
[SugarTable("ah_notification_reads", "通知已读状态")]
[SugarIndex("ux_ah_notification_reads_notification_user", nameof(NotificationId), OrderByType.Asc, nameof(UserId), OrderByType.Asc, true)]
[SugarIndex("ix_ah_notification_reads_user", nameof(UserId), OrderByType.Asc)]
public sealed class NotificationReadEntity
{
    [SugarColumn(ColumnName = nameof(Id), IsPrimaryKey = true, IsIdentity = true, ColumnDescription = "自增主键")]
    public int Id { get; set; }

    [SugarColumn(ColumnName = nameof(NotificationId), ColumnDescription = "通知 ID")]
    public int NotificationId { get; set; }

    [SugarColumn(ColumnName = nameof(UserId), Length = 64, ColumnDescription = "用户 ID")]
    public string UserId { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(ReadAt), ColumnDescription = "已读时间（UTC）")]
    public DateTime ReadAt { get; set; } = DateTime.UtcNow;
}
