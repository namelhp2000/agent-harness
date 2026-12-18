using AgentHarness.Core.Diagnostics;
using AgentHarness.Data;

namespace AgentHarness.Hosting.Configuration;

/// <summary>字典项视图（运行期与接口共用）。</summary>
public sealed record DictItemView(
    string TypeCode,
    string Value,
    string Label,
    string? ParentValue,
    int Level,
    string? Path,
    int Sort,
    string? TagColor,
    bool Enabled,
    bool IsSystem,
    string? Remark);

/// <summary>字典类型视图，Items 已按 Sort/Value 排序。</summary>
public sealed record DictTypeView(
    string Code,
    string Name,
    string? Description,
    bool IsTree,
    int Sort,
    bool Enabled,
    IReadOnlyList<DictItemView> Items);

/// <summary>树形字典节点。</summary>
public sealed record DictTreeNode(
    string Value,
    string Label,
    string? TagColor,
    int Sort,
    IReadOnlyList<DictTreeNode> Children);

/// <summary>字典缓存状态（管理接口展示，测试用于验证失效与重载）。</summary>
public sealed record DictCacheInfo(int Version, DateTime? LoadedAt, int Types, int Items);

/// <summary>
/// 字典服务：统一读取字典类型/字典项，带进程内缓存与写后失效。
/// 数据库不可用时回退到内置字典（与前端静态标签一致的兼容路径），
/// 数据库可用但缺少某个内置类型时同样用内置定义补齐，避免升级后标签丢失。
/// </summary>
public sealed class DictionaryService
{
    private readonly HarnessDatabase? _database;
    private readonly IHarnessLogger? _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IReadOnlyDictionary<string, DictTypeView>? _snapshot;
    private DateTime? _loadedAt;
    private int _version;

    public DictionaryService(HarnessDatabase? database, IHarnessLogger? logger = null)
    {
        this._database = database;
        this._logger = logger;
    }

    public bool DatabaseEnabled => this._database is not null;

    public DictCacheInfo CacheInfo => new(
        this._version,
        this._loadedAt,
        this._snapshot?.Count ?? 0,
        this._snapshot?.Values.Sum(item => item.Items.Count) ?? 0);

    /// <summary>写操作后调用：清空快照并递增版本，下次读取重新加载。</summary>
    public void Invalidate()
    {
        Interlocked.Increment(ref this._version);
        this._snapshot = null;
        this._loadedAt = null;
    }

    /// <summary>启用状态的字典快照（含内置兜底）。</summary>
    public async Task<IReadOnlyDictionary<string, DictTypeView>> GetSnapshotAsync(
        CancellationToken cancellationToken = default)
    {
        IReadOnlyDictionary<string, DictTypeView>? cached = this._snapshot;
        if (cached is not null)
        {
            return cached;
        }

        await this._gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (this._snapshot is not null)
            {
                return this._snapshot;
            }

            IReadOnlyDictionary<string, DictTypeView> snapshot = await this.LoadAsync(cancellationToken)
                .ConfigureAwait(false);
            this._snapshot = snapshot;
            this._loadedAt = DateTime.UtcNow;
            return snapshot;
        }
        finally
        {
            this._gate.Release();
        }
    }

    /// <summary>登录用户可读的字典包：仅启用类型与启用项。</summary>
    public async Task<IReadOnlyDictionary<string, DictTypeView>> GetBundleAsync(
        CancellationToken cancellationToken = default)
        => await this.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);

    public async Task<DictTypeView?> GetTypeAsync(string code, CancellationToken cancellationToken = default)
    {
        IReadOnlyDictionary<string, DictTypeView> snapshot = await this.GetSnapshotAsync(cancellationToken)
            .ConfigureAwait(false);
        return snapshot.TryGetValue(code, out DictTypeView? type) ? type : null;
    }

    public async Task<IReadOnlyList<DictItemView>> GetItemsAsync(
        string code,
        CancellationToken cancellationToken = default)
    {
        DictTypeView? type = await this.GetTypeAsync(code, cancellationToken).ConfigureAwait(false);
        return type?.Items ?? [];
    }

    /// <summary>取字典标签；未知值或未知类型返回原值，保证旧数据仍可展示。</summary>
    public async Task<string> ResolveLabelAsync(
        string code,
        string? value,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        IReadOnlyList<DictItemView> items = await this.GetItemsAsync(code, cancellationToken).ConfigureAwait(false);
        return items.FirstOrDefault(item =>
                string.Equals(item.Value, value, StringComparison.OrdinalIgnoreCase))?.Label ?? value;
    }

    /// <summary>树形字典：按 ParentValue 组装，孤儿节点提升为根，检测环并限深。</summary>
    public async Task<IReadOnlyList<DictTreeNode>> GetTreeAsync(
        string code,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<DictItemView> items = await this.GetItemsAsync(code, cancellationToken).ConfigureAwait(false);
        return BuildTree(items);
    }

    public static IReadOnlyList<DictTreeNode> BuildTree(IEnumerable<DictItemView> items)
    {
        List<DictItemView> all = items
            .OrderBy(item => item.Level)
            .ThenBy(item => item.Sort)
            .ThenBy(item => item.Value, StringComparer.Ordinal)
            .ToList();
        var byParent = all
            .GroupBy(item => item.ParentValue ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.OrdinalIgnoreCase);
        var known = all.Select(item => item.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);

        DictTreeNode Build(DictItemView item, HashSet<string> visited, int depth)
        {
            if (depth > 16 || !visited.Add(item.Value))
            {
                return new DictTreeNode(item.Value, item.Label, item.TagColor, item.Sort, []);
            }

            IReadOnlyList<DictTreeNode> children = byParent.TryGetValue(item.Value, out List<DictItemView>? list)
                ? list.Select(child => Build(child, visited, depth + 1)).ToList()
                : [];
            visited.Remove(item.Value);
            return new DictTreeNode(item.Value, item.Label, item.TagColor, item.Sort, children);
        }

        List<DictItemView> roots = all
            .Where(item => string.IsNullOrWhiteSpace(item.ParentValue) || !known.Contains(item.ParentValue!))
            .ToList();
        return roots
            .Select(item => Build(item, new HashSet<string>(StringComparer.OrdinalIgnoreCase), 1))
            .ToList();
    }

    private async Task<IReadOnlyDictionary<string, DictTypeView>> LoadAsync(CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, DictTypeView>(StringComparer.OrdinalIgnoreCase);
        foreach ((string code, DictTypeView type) in Builtin)
        {
            result[code] = type;
        }

        if (this._database is null)
        {
            return result;
        }

        try
        {
            var repository = new DictionaryRepository(this._database);
            List<DictTypeEntity> types = await repository.ListTypesAsync().ConfigureAwait(false);
            List<DictItemEntity> items = await repository.ListAllItemsAsync(includeDisabled: false)
                .ConfigureAwait(false);
            var byType = items
                .GroupBy(item => item.TypeCode, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.OrdinalIgnoreCase);

            foreach (DictTypeEntity type in types)
            {
                // 数据库显式禁用的类型不进入运行期快照（内置兜底也随之隐藏）。
                if (!type.Enabled)
                {
                    result.Remove(type.Code);
                    continue;
                }

                IReadOnlyList<DictItemView> views = byType.TryGetValue(type.Code, out List<DictItemEntity>? list)
                    ? list.Select(ToView).ToList()
                    : [];
                result[type.Code] = new DictTypeView(
                    type.Code,
                    string.IsNullOrWhiteSpace(type.Name) ? type.Code : type.Name,
                    type.Description,
                    type.IsTree,
                    type.Sort,
                    true,
                    views);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 数据库异常时保留内置字典：读取接口仍可用，管理接口由上层返回真实错误。
            this._logger?.Warn("dicts", $"读取字典失败，已回退到内置字典：{ex.Message}");
        }

        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    public static DictItemView ToView(DictItemEntity item) => new(
        item.TypeCode,
        item.Value,
        string.IsNullOrWhiteSpace(item.Label) ? item.Value : item.Label,
        item.ParentValue,
        item.Level <= 0 ? 1 : item.Level,
        item.Path,
        item.Sort,
        item.TagColor,
        item.Enabled,
        item.IsSystem,
        item.Remark);

    // ---------------- 内置字典（兼容回退基线） ----------------

    private static DictTypeView Flat(
        string code,
        string name,
        string description,
        params (string Value, string Label, string? Color)[] items)
        => new(
            code,
            name,
            description,
            false,
            0,
            true,
            items.Select((item, index) => new DictItemView(
                code, item.Value, item.Label, null, 1, null, index * 10, item.Color, true, true, null)).ToList());

    /// <summary>
    /// 内置字典：与当前代码中的硬编码枚举一一对应。
    /// 数据库种子会写入同样的数据；这里是数据库未启用/升级未完成时的兼容回退。
    /// </summary>
    public static IReadOnlyDictionary<string, DictTypeView> Builtin { get; } =
        new Dictionary<string, DictTypeView>(StringComparer.OrdinalIgnoreCase)
        {
            ["notification.type"] = Flat("notification.type", "通知类型", "站内公告与告警的类型",
                ("announcement", "公告", "#409eff"), ("alert", "告警", "#e6a23c")),
            ["notification.level"] = Flat("notification.level", "通知级别", "站内通知的严重程度",
                ("info", "提示", "#909399"), ("warning", "警告", "#e6a23c"), ("error", "错误", "#f56c6c")),
            ["notice.status"] = Flat("notice.status", "公告状态", "公告的草稿与发布状态",
                ("draft", "草稿", "#909399"), ("published", "已发布", "#67c23a")),
            ["log.level"] = Flat("log.level", "日志级别", "异常/操作日志级别",
                ("debug", "调试", "#909399"), ("info", "信息", "#409eff"),
                ("warn", "警告", "#e6a23c"), ("error", "错误", "#f56c6c")),
            ["log.result"] = Flat("log.result", "日志结果", "操作日志执行结果",
                ("success", "成功", "#67c23a"), ("failure", "失败", "#f56c6c")),
            ["log.module"] = Flat("log.module", "日志模块", "操作日志所属业务模块",
                ("agents", "智能体", null), ("models", "模型", null), ("tools", "工具", null),
                ("mcp", "MCP", null), ("skills", "技能", null), ("users", "用户", null),
                ("roles", "角色", null), ("menus", "菜单", null), ("logs", "日志", null),
                ("database", "数据库", null), ("seed", "种子", null), ("reload", "配置", null),
                ("plugins", "插件", null), ("sessions", "会话", null), ("approval", "审批", null),
                ("background-tasks", "后台任务", null), ("config", "配置", null), ("chat", "对话", null),
                ("api", "接口", null), ("dicts", "字典", null), ("sys-params", "系统参数", null)),
            ["log.action"] = Flat("log.action", "日志动作", "操作日志动作类型",
                ("create", "新增", null), ("update", "修改", null), ("delete", "删除", null),
                ("toggle", "启停", null), ("default", "设默认", null), ("copy", "复制", null),
                ("reset", "重置密码", null), ("run", "执行", null), ("import", "导入", null),
                ("export", "导出", null), ("cleanup", "清理", null), ("probe", "链路自检", null),
                ("reload", "重载", null), ("decide", "审批", null), ("inject", "插话", null),
                ("cancel", "取消", null), ("query", "查询", null)),
            ["auth.action"] = Flat("auth.action", "登录动作", "登录日志动作与结果",
                ("login.success", "登录成功", "#67c23a"), ("login.failed", "登录失败", "#f56c6c"),
                ("login.locked", "账号锁定", "#f56c6c"), ("login.disabled", "账号禁用", "#f56c6c"),
                ("login.rate_limited", "登录限速", "#e6a23c"), ("refresh.success", "刷新令牌", "#409eff"),
                ("refresh.failed", "刷新失败", "#f56c6c"), ("logout", "退出登录", "#909399"),
                ("logout.all", "登出全部", "#909399"), ("session.revoke", "撤销会话", "#909399"),
                ("password.change", "修改密码", "#409eff"), ("password.reset", "重置密码", "#e6a23c")),
            ["approval.decision"] = Flat("approval.decision", "审批结论", "工具调用审批结论",
                ("allow", "允许", "#67c23a"), ("deny", "拒绝", "#f56c6c")),
            ["approval.mode"] = Flat("approval.mode", "审批模式", "工具调用审批模式",
                ("readonly", "只读", "#409eff"), ("all", "全部询问", "#e6a23c"), ("deny", "全部拒绝", "#f56c6c")),
            ["agent.mode"] = Flat("agent.mode", "智能体模式", "智能体运行模式",
                ("execute", "执行", "#67c23a"), ("plan", "计划", "#e6a23c")),
            ["param.valueType"] = Flat("param.valueType", "参数值类型", "系统参数支持的值类型",
                ("string", "字符串", null), ("number", "数字", null), ("bool", "布尔", null),
                ("json", "JSON", null), ("secret", "敏感值", "#f56c6c")),
            ["org.region"] = new DictTypeView(
                "org.region",
                "行政区划",
                "树形字典示例：省 / 市 / 区三级",
                true,
                10,
                true,
                [
                    new("org.region", "330000", "浙江省", null, 1, "330000", 10, "#409eff", true, true, null),
                    new("org.region", "330100", "杭州市", "330000", 2, "330000/330100", 20, null, true, true, null),
                    new("org.region", "330106", "西湖区", "330100", 3, "330000/330100/330106", 30, null, true, true, null),
                    new("org.region", "330200", "宁波市", "330000", 2, "330000/330200", 20, null, true, true, null),
                    new("org.region", "320000", "江苏省", null, 1, "320000", 10, "#409eff", true, true, null),
                    new("org.region", "320100", "南京市", "320000", 2, "320000/320100", 20, null, true, true, null),
                ]),
        };
}
