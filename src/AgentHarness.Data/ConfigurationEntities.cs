using SqlSugar;

namespace AgentHarness.Data;

/// <summary>
/// 字典类型：一组枚举值的容器（如 notification.level）。
/// Code 是稳定自然键（与权限码风格一致，使用小写点分命名），供后端与前端同时引用。
/// </summary>
[SugarTable("ah_dict_types", "字典类型")]
[SugarIndex("ix_ah_dict_types_enabled_sort", nameof(Enabled), OrderByType.Asc, nameof(Sort), OrderByType.Asc)]
public sealed class DictTypeEntity
{
    [SugarColumn(ColumnName = nameof(Code), Length = 64, IsPrimaryKey = true, ColumnDescription = "字典类型编码（稳定自然键）")]
    public string Code { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Name), Length = 128, DefaultValue = "''", ColumnDescription = "显示名称")]
    public string Name { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Description), Length = 512, IsNullable = true, ColumnDescription = "说明")]
    public string? Description { get; set; }

    /// <summary>是否允许维护树形结构（父级/层级/路径）；关闭时前端按平铺列表展示。</summary>
    [SugarColumn(ColumnName = nameof(IsTree), DefaultValue = "0", ColumnDescription = "是否树形字典")]
    public bool IsTree { get; set; }

    [SugarColumn(ColumnName = nameof(Sort), DefaultValue = "0", ColumnDescription = "排序值")]
    public int Sort { get; set; }

    [SugarColumn(ColumnName = nameof(Enabled), DefaultValue = "1", ColumnDescription = "是否启用")]
    public bool Enabled { get; set; } = true;

    [SugarColumn(ColumnName = nameof(IsSystem), DefaultValue = "0", ColumnDescription = "是否系统内置（force 重置会还原）")]
    public bool IsSystem { get; set; }

    [SugarColumn(ColumnName = nameof(SeedSource), Length = 192, IsNullable = true, ColumnDescription = "种子来源：json / code:类名")]
    public string? SeedSource { get; set; }

    [SugarColumn(ColumnName = nameof(UpdatedAt), ColumnDescription = "更新时间（UTC）")]
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// 字典项：类型下的具体值。支持树形（ParentValue/Level/Path）、标签颜色、启停与内置标记。
/// 唯一索引覆盖 (TypeCode, Value)，避免同一类型下出现重复值。
/// </summary>
[SugarTable("ah_dict_items", "字典项")]
[SugarIndex("ux_ah_dict_items_type_value", nameof(TypeCode), OrderByType.Asc, nameof(Value), OrderByType.Asc, true)]
[SugarIndex("ix_ah_dict_items_type_sort", nameof(TypeCode), OrderByType.Asc, nameof(Sort), OrderByType.Asc)]
public sealed class DictItemEntity
{
    [SugarColumn(ColumnName = nameof(Id), IsPrimaryKey = true, IsIdentity = true, ColumnDescription = "自增主键")]
    public int Id { get; set; }

    [SugarColumn(ColumnName = nameof(TypeCode), Length = 64, ColumnDescription = "所属字典类型编码")]
    public string TypeCode { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Value), Length = 128, ColumnDescription = "字典值（稳定编码）")]
    public string Value { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Label), Length = 128, DefaultValue = "''", ColumnDescription = "显示标签")]
    public string Label { get; set; } = string.Empty;

    /// <summary>树形字典的父级值；根节点为空。</summary>
    [SugarColumn(ColumnName = nameof(ParentValue), Length = 128, IsNullable = true, ColumnDescription = "父级字典值（根节点为空）")]
    public string? ParentValue { get; set; }

    [SugarColumn(ColumnName = nameof(Level), DefaultValue = "1", ColumnDescription = "层级（从 1 开始）")]
    public int Level { get; set; } = 1;

    /// <summary>从根到当前节点的值路径，使用 / 分隔，例如 1001/100101。</summary>
    [SugarColumn(ColumnName = nameof(Path), Length = 512, IsNullable = true, ColumnDescription = "层级路径（/ 分隔）")]
    public string? Path { get; set; }

    [SugarColumn(ColumnName = nameof(Sort), DefaultValue = "0", ColumnDescription = "排序值")]
    public int Sort { get; set; }

    [SugarColumn(ColumnName = nameof(TagColor), Length = 32, IsNullable = true, ColumnDescription = "标签颜色（CSS 颜色值或 Element Plus 主题色）")]
    public string? TagColor { get; set; }

    [SugarColumn(ColumnName = nameof(Enabled), DefaultValue = "1", ColumnDescription = "是否启用")]
    public bool Enabled { get; set; } = true;

    [SugarColumn(ColumnName = nameof(IsSystem), DefaultValue = "0", ColumnDescription = "是否系统内置（force 重置会还原）")]
    public bool IsSystem { get; set; }

    [SugarColumn(ColumnName = nameof(SeedSource), Length = 192, IsNullable = true, ColumnDescription = "种子来源：json / code:类名")]
    public string? SeedSource { get; set; }

    [SugarColumn(ColumnName = nameof(Remark), Length = 512, IsNullable = true, ColumnDescription = "备注")]
    public string? Remark { get; set; }

    [SugarColumn(ColumnName = nameof(UpdatedAt), ColumnDescription = "更新时间（UTC）")]
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// 系统参数：分组管理的运行时配置项。
/// ValueType 决定校验与存储方式：string / number / bool / json / secret。
/// secret 值使用 AES-GCM 加密后落库，读取接口只返回掩码；IsPublic 控制是否可被登录用户读取。
/// </summary>
[SugarTable("ah_sys_params", "系统参数")]
[SugarIndex("ix_ah_sys_params_group_key", nameof(GroupName), OrderByType.Asc, nameof(Key), OrderByType.Asc)]
public sealed class SystemParameterEntity
{
    [SugarColumn(ColumnName = nameof(Key), Length = 128, IsPrimaryKey = true, ColumnDescription = "参数键（稳定自然键）")]
    public string Key { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(GroupName), Length = 64, DefaultValue = "'general'", ColumnDescription = "分组")]
    public string GroupName { get; set; } = "general";

    [SugarColumn(ColumnName = nameof(Name), Length = 128, DefaultValue = "''", ColumnDescription = "显示名称")]
    public string Name { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Value), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "参数值（secret 类型为密文）")]
    public string? Value { get; set; }

    [SugarColumn(ColumnName = nameof(ValueType), Length = 16, DefaultValue = "'string'", ColumnDescription = "值类型：string/number/bool/json/secret")]
    public string ValueType { get; set; } = "string";

    [SugarColumn(ColumnName = nameof(Description), Length = 512, IsNullable = true, ColumnDescription = "说明")]
    public string? Description { get; set; }

    [SugarColumn(ColumnName = nameof(IsSystem), DefaultValue = "0", ColumnDescription = "是否系统内置（force 重置会还原）")]
    public bool IsSystem { get; set; }

    /// <summary>是否允许登录用户通过 /api/system/params 读取（secret 永远不返回明文）。</summary>
    [SugarColumn(ColumnName = nameof(IsPublic), DefaultValue = "0", ColumnDescription = "是否前端可读")]
    public bool IsPublic { get; set; }

    /// <summary>是否允许运行时通过管理接口修改；内置只读参数置为 false。</summary>
    [SugarColumn(ColumnName = nameof(IsEditable), DefaultValue = "1", ColumnDescription = "是否允许运行时修改")]
    public bool IsEditable { get; set; } = true;

    [SugarColumn(ColumnName = nameof(SeedSource), Length = 192, IsNullable = true, ColumnDescription = "种子来源：json / code:类名")]
    public string? SeedSource { get; set; }

    [SugarColumn(ColumnName = nameof(UpdatedAt), ColumnDescription = "更新时间（UTC）")]
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    [SugarColumn(ColumnName = nameof(UpdatedBy), Length = 64, IsNullable = true, ColumnDescription = "最后修改人")]
    public string? UpdatedBy { get; set; }
}
