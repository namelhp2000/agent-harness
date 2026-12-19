using SqlSugar;

namespace AgentHarness.Data;

/// <summary>
/// 会话事件（追加式）：同一会话内 Seq 从 1 单调递增；(SessionId, Seq) 唯一。
/// PayloadJson 是统一 JSON（消息事件为 { message }，审计事件为对应字段），
/// IdempotencyKey 用于重复提交幂等（同会话内唯一，可为空）。
/// </summary>
[SugarTable("ah_session_events", "会话事件（追加式）")]
[SugarIndex("ux_ah_session_events_session_seq", nameof(SessionId), OrderByType.Asc, nameof(Seq), OrderByType.Asc, true)]
[SugarIndex("ix_ah_session_events_session_idem", nameof(SessionId), OrderByType.Asc, nameof(IdempotencyKey), OrderByType.Asc)]
[SugarIndex("ix_ah_session_events_session_type", nameof(SessionId), OrderByType.Asc, nameof(Type), OrderByType.Asc)]
public sealed class SessionEventEntity
{
    [SugarColumn(ColumnName = nameof(Id), IsPrimaryKey = true, IsIdentity = true, ColumnDescription = "自增主键")]
    public int Id { get; set; }

    [SugarColumn(ColumnName = nameof(SessionId), Length = 64, ColumnDescription = "会话 ID")]
    public string SessionId { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Seq), ColumnDescription = "会话内单调序号（从 1 开始）")]
    public long Seq { get; set; }

    [SugarColumn(ColumnName = nameof(Type), Length = 32, ColumnDescription = "事件类型")]
    public string Type { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(PayloadJson), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "事件载荷 JSON")]
    public string? PayloadJson { get; set; }

    [SugarColumn(ColumnName = nameof(IdempotencyKey), Length = 128, IsNullable = true, ColumnDescription = "幂等键（同会话唯一）")]
    public string? IdempotencyKey { get; set; }

    [SugarColumn(ColumnName = nameof(Actor), Length = 64, IsNullable = true, ColumnDescription = "写入者")]
    public string? Actor { get; set; }

    [SugarColumn(ColumnName = nameof(CreatedAt), ColumnDescription = "写入时间")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// 会话快照：某个事件序号处的完整会话 payload。恢复时取最新快照 + 其后事件重放。
/// 同一会话同一序号只保留一条（重复写入按覆盖处理）。
/// </summary>
[SugarTable("ah_session_snapshots", "会话快照")]
[SugarIndex("ux_ah_session_snapshots_session_seq", nameof(SessionId), OrderByType.Asc, nameof(Seq), OrderByType.Asc, true)]
[SugarIndex("ix_ah_session_snapshots_session_created", nameof(SessionId), OrderByType.Asc, nameof(CreatedAt), OrderByType.Desc)]
public sealed class SessionSnapshotEntity
{
    [SugarColumn(ColumnName = nameof(Id), IsPrimaryKey = true, IsIdentity = true, ColumnDescription = "自增主键")]
    public int Id { get; set; }

    [SugarColumn(ColumnName = nameof(SessionId), Length = 64, ColumnDescription = "会话 ID")]
    public string SessionId { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Seq), ColumnDescription = "快照覆盖到的最后事件序号")]
    public long Seq { get; set; }

    [SugarColumn(ColumnName = nameof(MessageCount), ColumnDescription = "快照中的历史条数")]
    public int MessageCount { get; set; }

    [SugarColumn(ColumnName = nameof(Reason), Length = 32, ColumnDescription = "快照原因：auto/checkpoint/restore/migration")]
    public string Reason { get; set; } = "auto";

    [SugarColumn(ColumnName = nameof(PayloadJson), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "完整会话 payload")]
    public string? PayloadJson { get; set; }

    [SugarColumn(ColumnName = nameof(CreatedAt), ColumnDescription = "创建时间")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
