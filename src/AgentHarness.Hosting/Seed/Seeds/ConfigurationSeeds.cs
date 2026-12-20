using AgentHarness.Data;
using AgentHarness.Hosting.Security;

namespace AgentHarness.Hosting.Seed.Seeds;

/// <summary>
/// 核心层：字典类型（profile=minimal，layer=core）。
/// 把原先散落在前后端的硬编码枚举（通知类型/级别、公告状态、日志级别/模块/动作、审批结论等）
/// 收敛为可维护的字典数据；<see cref="DictionaryService"/> 同时保留内置兜底，升级期间不会丢标签。
/// </summary>
[SeedData(40, Profile = SeedProfiles.Minimal, Layer = SeedLayers.Core)]
public sealed class CoreDictTypeSeed : ISqlSugarEntitySeedData<DictTypeEntity>
{
    public IEnumerable<DictTypeEntity> HasData() => DictSeedData.Types();
}

/// <summary>
/// 核心层：字典项（profile=minimal，layer=core）。
/// 自然键为 TypeCode + Value；force 只重置内置项，管理员新增/修改的项保留。
/// </summary>
[SeedData(41, Profile = SeedProfiles.Minimal, Layer = SeedLayers.Core)]
public sealed class CoreDictItemSeed : ISqlSugarEntitySeedData<DictItemEntity>
{
    public IEnumerable<DictItemEntity> HasData() => DictSeedData.Items();
}

/// <summary>
/// 核心层：系统参数（profile=minimal，layer=core）。
/// secret 值以明文基线落库，启动时由 <c>SystemParameterService.EnsureEncryptedAsync</c> 就地加密，
/// 避免把随机的部署密钥写进代码仓库。
/// </summary>
[SeedData(42, Profile = SeedProfiles.Minimal, Layer = SeedLayers.Core)]
public sealed class CoreSystemParameterSeed : ISqlSugarEntitySeedData<SystemParameterEntity>
{
    public IEnumerable<SystemParameterEntity> HasData() =>
    [
        Parameter("general", "system.site.name", "站点名称", "Agent Harness", "string",
            "展示在登录页与工作台的站点名称", isPublic: true),
        Parameter("notifications", "notifications.pageSize.default", "通知默认每页条数", "20", "number",
            "站内通知列表未显式传 pageSize 时的默认值，修改后立即生效（无需重启）", isPublic: true),
        Parameter("features", "features.dicts.enabled", "启用字典标签", "true", "bool",
            "前端状态标签是否优先使用字典配置（关闭后回退到内置文案）", isPublic: true),
        Parameter("integration", "integration.webhook.secret", "Webhook 签名密钥", "demo-webhook-secret", "secret",
            "第三方回调签名密钥；AES-GCM 加密存储，接口只返回掩码", isPublic: false),
        Parameter("agent", "agent.runTimeoutSeconds", "单轮运行时间预算（秒）", "3600", "number",
            "单轮运行的墙钟时间预算，默认 3600（1 小时）；可填 0（不限制）或 60-86400 秒。" +
            "只限制同一轮内模型调用之间的总时长，不影响 SSE 心跳、单工具超时与反问/审批等待；保存后下一次运行即生效（无需重启）",
            isPublic: false),
    ];

    private static SystemParameterEntity Parameter(
        string group,
        string key,
        string name,
        string value,
        string valueType,
        string description,
        bool isPublic) => new()
    {
        Key = key,
        GroupName = group,
        Name = name,
        Value = value,
        ValueType = valueType,
        Description = description,
        IsSystem = true,
        IsPublic = isPublic,
        IsEditable = true,
        UpdatedAt = DateTime.UtcNow,
    };
}

/// <summary>字典种子数据工厂：类型与项保持同源，便于测试与文档引用。</summary>
public static class DictSeedData
{
    public static IReadOnlyList<DictTypeEntity> Types() =>
    [
        Type("notification.type", "通知类型", "站内公告与告警的类型"),
        Type("notification.level", "通知级别", "站内通知的严重程度"),
        Type("notice.status", "公告状态", "公告的草稿与发布状态"),
        Type("log.level", "日志级别", "异常/操作日志级别"),
        Type("log.result", "日志结果", "操作日志执行结果"),
        Type("log.module", "日志模块", "操作日志所属业务模块"),
        Type("log.action", "日志动作", "操作日志动作类型"),
        Type("auth.action", "登录动作", "登录日志动作与结果"),
        Type("approval.decision", "审批结论", "工具调用审批结论"),
        Type("approval.mode", "审批模式", "工具调用审批模式"),
        Type("agent.mode", "智能体模式", "智能体运行模式"),
        Type("param.valueType", "参数值类型", "系统参数支持的值类型"),
        Type("org.region", "行政区划", "树形字典示例：省 / 市 / 区三级", isTree: true, sort: 10),
    ];

    public static IReadOnlyList<DictItemEntity> Items()
    {
        var items = new List<DictItemEntity>();
        var counters = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        void Add(string type, string value, string label, string? color = null)
        {
            int sort = counters.TryGetValue(type, out int current) ? current : 0;
            counters[type] = sort + 10;
            items.Add(Item(type, value, label, color, sort: sort));
        }

        Add("notification.type", "announcement", "公告", "#409eff");
        Add("notification.type", "alert", "告警", "#e6a23c");
        Add("notification.level", "info", "提示", "#909399");
        Add("notification.level", "warning", "警告", "#e6a23c");
        Add("notification.level", "error", "错误", "#f56c6c");
        Add("notice.status", "draft", "草稿", "#909399");
        Add("notice.status", "published", "已发布", "#67c23a");
        Add("log.level", "debug", "调试", "#909399");
        Add("log.level", "info", "信息", "#409eff");
        Add("log.level", "warn", "警告", "#e6a23c");
        Add("log.level", "error", "错误", "#f56c6c");
        Add("log.result", "success", "成功", "#67c23a");
        Add("log.result", "failure", "失败", "#f56c6c");

        foreach ((string value, string label) in new[]
                 {
                     ("agents", "智能体"), ("models", "模型"), ("tools", "工具"), ("mcp", "MCP"),
                     ("skills", "技能"), ("users", "用户"), ("roles", "角色"), ("menus", "菜单"),
                     ("logs", "日志"), ("database", "数据库"), ("seed", "种子"), ("reload", "配置"),
                     ("plugins", "插件"), ("sessions", "会话"), ("approval", "审批"),
                     ("background-tasks", "后台任务"), ("config", "配置"), ("chat", "对话"),
                     ("api", "接口"), ("dicts", "字典"), ("sys-params", "系统参数"),
                     ("notices", "公告通知"),
                 })
        {
            Add("log.module", value, label);
        }

        foreach ((string value, string label) in new[]
                 {
                     ("create", "新增"), ("update", "修改"), ("delete", "删除"), ("toggle", "启停"),
                     ("default", "设默认"), ("copy", "复制"), ("reset", "重置密码"), ("run", "执行"),
                     ("import", "导入"), ("export", "导出"), ("cleanup", "清理"), ("probe", "链路自检"),
                     ("reload", "重载"), ("decide", "审批"), ("inject", "插话"), ("cancel", "取消"),
                     ("query", "查询"), ("test", "测试连接"),
                 })
        {
            Add("log.action", value, label);
        }

        Add("auth.action", "login.success", "登录成功", "#67c23a");
        Add("auth.action", "login.failed", "登录失败", "#f56c6c");
        Add("auth.action", "login.locked", "账号锁定", "#f56c6c");
        Add("auth.action", "login.disabled", "账号禁用", "#f56c6c");
        Add("auth.action", "login.rate_limited", "登录限速", "#e6a23c");
        Add("auth.action", "refresh.success", "刷新令牌", "#409eff");
        Add("auth.action", "refresh.failed", "刷新失败", "#f56c6c");
        Add("auth.action", "logout", "退出登录", "#909399");
        Add("auth.action", "logout.all", "登出全部", "#909399");
        Add("auth.action", "session.revoke", "撤销会话", "#909399");
        Add("auth.action", "password.change", "修改密码", "#409eff");
        Add("auth.action", "password.reset", "重置密码", "#e6a23c");
        Add("approval.decision", "allow", "允许", "#67c23a");
        Add("approval.decision", "deny", "拒绝", "#f56c6c");
        Add("approval.mode", "readonly", "只读", "#409eff");
        Add("approval.mode", "all", "全部询问", "#e6a23c");
        Add("approval.mode", "deny", "全部拒绝", "#f56c6c");
        Add("agent.mode", "execute", "执行", "#67c23a");
        Add("agent.mode", "plan", "计划", "#e6a23c");
        Add("param.valueType", "string", "字符串");
        Add("param.valueType", "number", "数字");
        Add("param.valueType", "bool", "布尔");
        Add("param.valueType", "json", "JSON");
        Add("param.valueType", "secret", "敏感值", "#f56c6c");

        items.Add(Item("org.region", "330000", "浙江省", "#409eff", level: 1, path: "330000", sort: 10));
        items.Add(Item("org.region", "330100", "杭州市", null, "330000", 2, "330000/330100", 20));
        items.Add(Item("org.region", "330106", "西湖区", null, "330100", 3, "330000/330100/330106", 30));
        items.Add(Item("org.region", "330200", "宁波市", null, "330000", 2, "330000/330200", 20));
        items.Add(Item("org.region", "320000", "江苏省", "#409eff", level: 1, path: "320000", sort: 10));
        items.Add(Item("org.region", "320100", "南京市", null, "320000", 2, "320000/320100", 20));
        return items;
    }

    private static DictTypeEntity Type(
        string code,
        string name,
        string description,
        bool isTree = false,
        int sort = 0) => new()
    {
        Code = code,
        Name = name,
        Description = description,
        IsTree = isTree,
        Sort = sort,
        Enabled = true,
        IsSystem = true,
        UpdatedAt = DateTime.UtcNow,
    };

    private static DictItemEntity Item(
        string type,
        string value,
        string label,
        string? color,
        string? parent = null,
        int level = 1,
        string? path = null,
        int sort = 0) => new()
    {
        TypeCode = type,
        Value = value,
        Label = label,
        ParentValue = parent,
        Level = level,
        Path = path,
        Sort = sort,
        TagColor = color,
        Enabled = true,
        IsSystem = true,
        UpdatedAt = DateTime.UtcNow,
    };
}
