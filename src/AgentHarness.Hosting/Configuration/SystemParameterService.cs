using System.Globalization;
using System.Text.Json;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Data;

namespace AgentHarness.Hosting.Configuration;

/// <summary>系统参数视图：secret 类型的 Value 始终为掩码。</summary>
public sealed record ParameterView(
    string Key,
    string Group,
    string Name,
    string? Value,
    string ValueType,
    string? Description,
    bool IsSystem,
    bool IsPublic,
    bool IsEditable,
    bool IsSecret,
    bool HasValue,
    bool Encrypted,
    DateTime UpdatedAt,
    string? UpdatedBy);

/// <summary>前端可读参数（公开接口只返回非 secret 项）。</summary>
public sealed record PublicParameterView(
    string Key,
    string Group,
    string Name,
    string? Value,
    string ValueType,
    string? Description);

/// <summary>管理端新增/修改参数输入。</summary>
public sealed record ParameterInput(
    string? Key,
    string? Group,
    string? Name,
    string? ValueType,
    string? ParamValue,
    string? Description,
    bool? IsPublic,
    bool? IsEditable);

/// <summary>参数缓存状态。</summary>
public sealed record ParameterCacheInfo(int Version, DateTime? LoadedAt, int Count);

/// <summary>
/// 系统参数服务：校验 → 加密（secret）→ 落库 → 失效缓存。
/// 读取带进程内快照；修改后立即失效并由消费方重新读取，实现不重启热生效。
/// </summary>
public sealed class SystemParameterService
{
    public static readonly string[] ValueTypes = ["string", "number", "bool", "json", "secret"];

    private readonly HarnessDatabase? _database;
    private readonly SecretProtector _protector;
    private readonly IHarnessLogger? _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IReadOnlyDictionary<string, SystemParameterEntity>? _snapshot;
    private DateTime? _loadedAt;
    private int _version;

    public SystemParameterService(HarnessDatabase? database, SecretProtector protector, IHarnessLogger? logger = null)
    {
        this._database = database;
        this._protector = protector;
        this._logger = logger;
    }

    /// <summary>参数变更通知（键名）；供需要即时刷新的消费方订阅。</summary>
    public event Action<string>? Changed;

    public bool DatabaseEnabled => this._database is not null;

    public ParameterCacheInfo CacheInfo => new(this._version, this._loadedAt, this._snapshot?.Count ?? 0);

    public void Invalidate()
    {
        Interlocked.Increment(ref this._version);
        this._snapshot = null;
        this._loadedAt = null;
    }

    public async Task<IReadOnlyDictionary<string, SystemParameterEntity>> GetSnapshotAsync(
        CancellationToken cancellationToken = default)
    {
        IReadOnlyDictionary<string, SystemParameterEntity>? cached = this._snapshot;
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

            var snapshot = new Dictionary<string, SystemParameterEntity>(StringComparer.OrdinalIgnoreCase);
            if (this._database is not null)
            {
                try
                {
                    List<SystemParameterEntity> rows = await new SystemParameterRepository(this._database)
                        .ListAllAsync()
                        .ConfigureAwait(false);
                    foreach (SystemParameterEntity row in rows)
                    {
                        snapshot[row.Key] = row;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    this._logger?.Warn("params", $"读取系统参数失败，将使用调用方默认值：{ex.Message}");
                }
            }

            this._snapshot = snapshot;
            this._loadedAt = DateTime.UtcNow;
            return snapshot;
        }
        finally
        {
            this._gate.Release();
        }
    }

    public async Task<SystemParameterEntity?> FindEntityAsync(string key, CancellationToken cancellationToken = default)
    {
        IReadOnlyDictionary<string, SystemParameterEntity> snapshot = await this.GetSnapshotAsync(cancellationToken)
            .ConfigureAwait(false);
        return snapshot.TryGetValue(key, out SystemParameterEntity? entity) ? entity : null;
    }

    /// <summary>管理端详情：secret 只返回掩码。</summary>
    public async Task<ParameterView?> FindAsync(string key, CancellationToken cancellationToken = default)
    {
        SystemParameterEntity? entity = await this.FindEntityAsync(key, cancellationToken).ConfigureAwait(false);
        return entity is null ? null : ToView(entity);
    }

    /// <summary>管理端分页列表（数据库不可用时返回空页，前端仍可看到内置只读提示）。</summary>
    public async Task<(IReadOnlyList<ParameterView> Items, int Total)> ListAsync(
        string? group,
        string? keyword,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        if (this._database is null)
        {
            return ([], 0);
        }

        var repository = new SystemParameterRepository(this._database);
        int total = await repository.CountAsync(group, keyword).ConfigureAwait(false);
        List<SystemParameterEntity> rows = await repository
            .ListPageAsync(group, keyword, page, pageSize)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return (rows.Select(ToView).ToList(), total);
    }

    public async Task<IReadOnlyList<string>> ListGroupsAsync(CancellationToken cancellationToken = default)
    {
        if (this._database is null)
        {
            return [];
        }

        return await new SystemParameterRepository(this._database).ListGroupsAsync().ConfigureAwait(false);
    }

    /// <summary>登录用户可读参数：仅 IsPublic 且非 secret。</summary>
    public async Task<IReadOnlyList<PublicParameterView>> ListPublicAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyDictionary<string, SystemParameterEntity> snapshot = await this.GetSnapshotAsync(cancellationToken)
            .ConfigureAwait(false);
        return snapshot.Values
            .Where(item => item.IsPublic && !IsSecret(item.ValueType))
            .OrderBy(item => item.GroupName, StringComparer.Ordinal)
            .ThenBy(item => item.Key, StringComparer.Ordinal)
            .Select(item => new PublicParameterView(
                item.Key,
                item.GroupName,
                item.Name,
                item.Value,
                NormalizeType(item.ValueType),
                item.Description))
            .ToList();
    }

    /// <summary>读取字符串参数；secret 自动解密。缺失返回 fallback。</summary>
    public async Task<string?> GetStringAsync(string key, string? fallback = null, CancellationToken cancellationToken = default)
    {
        SystemParameterEntity? entity = await this.FindEntityAsync(key, cancellationToken).ConfigureAwait(false);
        if (entity is null || entity.Value is null)
        {
            return fallback;
        }

        if (!IsSecret(entity.ValueType))
        {
            return entity.Value;
        }

        try
        {
            return this._protector.Unprotect(entity.Value);
        }
        catch (Exception ex) when (ex is FormatException or System.Security.Cryptography.CryptographicException or InvalidOperationException)
        {
            this._logger?.Warn("params", $"参数 {key} 解密失败，已使用默认值：{ex.Message}");
            return fallback;
        }
    }

    public async Task<int> GetIntAsync(string key, int fallback, CancellationToken cancellationToken = default)
    {
        string? value = await this.GetStringAsync(key, null, cancellationToken).ConfigureAwait(false);
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ? parsed : fallback;
    }

    public async Task<bool> GetBoolAsync(string key, bool fallback, CancellationToken cancellationToken = default)
    {
        string? value = await this.GetStringAsync(key, null, cancellationToken).ConfigureAwait(false);
        return bool.TryParse(value, out bool parsed) ? parsed : fallback;
    }

    public async Task<T?> GetJsonAsync<T>(string key, CancellationToken cancellationToken = default)
    {
        string? value = await this.GetStringAsync(key, null, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(value))
        {
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(value);
        }
        catch (JsonException ex)
        {
            this._logger?.Warn("params", $"参数 {key} JSON 解析失败：{ex.Message}");
            return default;
        }
    }

    /// <summary>新增参数；secret 类型加密后落库。</summary>
    public async Task<ParameterView> CreateAsync(
        ParameterInput input,
        string actor,
        CancellationToken cancellationToken = default)
    {
        if (this._database is null)
        {
            throw new InvalidOperationException("数据库未启用，系统参数不可写。");
        }

        string key = (input.Key ?? string.Empty).Trim();
        if (key.Length is 0 or > 128 || !key.All(ch => char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_'))
        {
            throw new InvalidOperationException("参数键只能包含字母、数字、点、短横线与下划线，长度 1-128。");
        }

        string valueType = ResolveValueType(input.ValueType);
        string? validation = ValidateValue(valueType, input.ParamValue);
        if (validation is not null)
        {
            throw new InvalidOperationException(validation);
        }

        string? semantic = ValidateSemantic(key, input.ParamValue);
        if (semantic is not null)
        {
            throw new InvalidOperationException(semantic);
        }

        var repository = new SystemParameterRepository(this._database);
        if (await repository.ExistsAsync(key).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"参数键 '{key}' 已存在。");
        }

        var entity = new SystemParameterEntity
        {
            Key = key,
            GroupName = NormalizeGroup(input.Group),
            Name = string.IsNullOrWhiteSpace(input.Name) ? key : input.Name!.Trim(),
            Value = Encode(valueType, input.ParamValue),
            ValueType = valueType,
            Description = input.Description?.Trim(),
            IsSystem = false,
            IsPublic = input.IsPublic ?? false,
            IsEditable = input.IsEditable ?? true,
            UpdatedBy = actor,
            UpdatedAt = DateTime.UtcNow,
        };
        await repository.InsertAsync(entity).ConfigureAwait(false);
        this.Invalidate();
        this.Changed?.Invoke(key);
        return ToView(entity);
    }

    /// <summary>
    /// 修改参数：secret 类型传空值时保留原密文（前端只拿到掩码，不能回传掩码覆盖真实值）。
    /// 返回修改后的视图；参数不存在返回 null。
    /// </summary>
    public async Task<ParameterView?> UpdateAsync(
        string key,
        ParameterInput input,
        string actor,
        CancellationToken cancellationToken = default)
    {
        if (this._database is null)
        {
            throw new InvalidOperationException("数据库未启用，系统参数不可写。");
        }

        var repository = new SystemParameterRepository(this._database);
        SystemParameterEntity? entity = await repository.FindAsync(key).ConfigureAwait(false);
        if (entity is null)
        {
            return null;
        }

        if (entity.IsSystem && !entity.IsEditable)
        {
            throw new InvalidOperationException($"参数 '{key}' 为系统内置只读项，不允许修改。");
        }

        string valueType = ResolveValueType(input.ValueType ?? entity.ValueType);
        if (!string.Equals(valueType, NormalizeType(entity.ValueType), StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrEmpty(input.ParamValue))
        {
            // 类型切换必须同时给出新值：否则 secret→string 会把密文当明文返回。
            throw new InvalidOperationException("修改值类型时必须同时提供新值。");
        }

        string? rawValue = input.ParamValue;
        if (IsSecret(valueType) && string.IsNullOrEmpty(rawValue))
        {
            // 未提交新值：保留现有密文（兼容前端展示的掩码）。
            rawValue = null;
        }
        else if (rawValue is not null)
        {
            string? validation = ValidateValue(valueType, rawValue);
            if (validation is not null)
            {
                throw new InvalidOperationException(validation);
            }

            string? semantic = ValidateSemantic(key, rawValue);
            if (semantic is not null)
            {
                throw new InvalidOperationException(semantic);
            }
        }

        if (input.Description is not null)
        {
            entity.Description = input.Description.Trim();
        }

        if (!string.IsNullOrWhiteSpace(input.Name))
        {
            entity.Name = input.Name.Trim();
        }

        if (!string.IsNullOrWhiteSpace(input.Group))
        {
            entity.GroupName = NormalizeGroup(input.Group);
        }

        entity.ValueType = valueType;
        entity.IsPublic = input.IsPublic ?? entity.IsPublic;
        entity.IsEditable = input.IsEditable ?? entity.IsEditable;
        entity.UpdatedBy = actor;
        if (rawValue is not null)
        {
            entity.Value = Encode(valueType, rawValue);
        }

        await repository.UpdateAsync(entity).ConfigureAwait(false);
        this.Invalidate();
        this.Changed?.Invoke(key);
        return ToView(entity);
    }

    /// <summary>删除参数；系统内置项受保护。</summary>
    public async Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        if (this._database is null)
        {
            throw new InvalidOperationException("数据库未启用，系统参数不可写。");
        }

        var repository = new SystemParameterRepository(this._database);
        SystemParameterEntity? entity = await repository.FindAsync(key).ConfigureAwait(false);
        if (entity is null)
        {
            return false;
        }

        if (entity.IsSystem)
        {
            throw new InvalidOperationException($"参数 '{key}' 为系统内置项，不允许删除（可修改值或设为只读）。");
        }

        await repository.DeleteAsync(key).ConfigureAwait(false);
        this.Invalidate();
        this.Changed?.Invoke(key);
        return true;
    }

    /// <summary>
    /// 启动迁移：把历史明文 secret 参数就地加密（幂等）。
    /// 兼容早期版本直接写入明文，或种子 force 重置后留下的明文基线。
    /// </summary>
    public async Task<int> EnsureEncryptedAsync(CancellationToken cancellationToken = default)
    {
        if (this._database is null)
        {
            return 0;
        }

        List<SystemParameterEntity> rows = await new SystemParameterRepository(this._database)
            .ListAllAsync()
            .ConfigureAwait(false);
        int converted = 0;
        foreach (SystemParameterEntity row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsSecret(row.ValueType) || string.IsNullOrEmpty(row.Value) || this._protector.IsProtected(row.Value))
            {
                continue;
            }

            row.Value = this._protector.Protect(row.Value);
            await new SystemParameterRepository(this._database).UpdateAsync(row).ConfigureAwait(false);
            converted++;
        }

        if (converted > 0)
        {
            this.Invalidate();
            this._logger?.Info("params", $"已加密 {converted} 个历史明文敏感参数。");
        }

        return converted;
    }

    public static bool IsSecret(string? valueType)
        => string.Equals(NormalizeType(valueType), "secret", StringComparison.OrdinalIgnoreCase);

    /// <summary>值类型校验：返回错误消息，合法时返回 null。</summary>
    public static string? ValidateValue(string? valueType, string? value)
    {
        string type = NormalizeType(valueType);
        if (!ValueTypes.Contains(type, StringComparer.OrdinalIgnoreCase))
        {
            return $"值类型非法：'{valueType}'（可选 string / number / bool / json / secret）。";
        }

        if (type == "secret" && string.IsNullOrEmpty(value))
        {
            return "敏感参数必须提供非空值。";
        }

        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        switch (type)
        {
            case "number":
                return decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out _)
                    ? null
                    : "number 类型的值必须是数字。";
            case "bool":
                return bool.TryParse(value, out _) ? null : "bool 类型的值必须是 true 或 false。";
            case "json":
                try
                {
                    using JsonDocument document = JsonDocument.Parse(value);
                    return null;
                }
                catch (JsonException)
                {
                    return "json 类型的值不是合法 JSON。";
                }
            default:
                return null;
        }
    }

    public static string NormalizeType(string? valueType)
    {
        string type = (valueType ?? string.Empty).Trim().ToLowerInvariant();
        return ValueTypes.Contains(type, StringComparer.OrdinalIgnoreCase) ? type : "string";
    }

    /// <summary>
    /// 键级语义校验：同一参数键除类型外还有业务范围（如运行时间预算 0 或 60-86400），
    /// 必须在写入前拦住，避免非法值落库后只在运行期静默回退。
    /// </summary>
    private static string? ValidateSemantic(string key, string? value)
        => string.Equals(key, RunTimeoutPolicy.ParameterKey, StringComparison.OrdinalIgnoreCase)
            ? RunTimeoutPolicy.Validate(value)
            : null;

    /// <summary>
    /// 写入前显式校验请求中的值类型：未知类型必须报错，不能静默归一化成 string，
    /// 否则管理端拼错类型时参数会被悄悄存成字符串，排查成本很高。
    /// </summary>
    private static string ResolveValueType(string? valueType)
    {
        string type = (valueType ?? string.Empty).Trim().ToLowerInvariant();
        if (!ValueTypes.Contains(type, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"值类型非法：'{valueType}'（可选 string / number / bool / json / secret）。");
        }

        return type;
    }

    private static string NormalizeGroup(string? group)
    {
        string value = (group ?? string.Empty).Trim();
        return value.Length == 0 ? "general" : value.Length <= 64 ? value : value[..64];
    }

    private string? Encode(string valueType, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        return IsSecret(valueType) ? this._protector.Protect(value) : value;
    }

    private ParameterView ToView(SystemParameterEntity entity)
    {
        bool secret = IsSecret(entity.ValueType);
        return new ParameterView(
            entity.Key,
            entity.GroupName,
            entity.Name,
            secret && !string.IsNullOrEmpty(entity.Value) ? SecretProtector.Mask : entity.Value,
            NormalizeType(entity.ValueType),
            entity.Description,
            entity.IsSystem,
            entity.IsPublic,
            entity.IsEditable,
            secret,
            !string.IsNullOrEmpty(entity.Value),
            secret && this._protector.IsProtected(entity.Value),
            entity.UpdatedAt,
            entity.UpdatedBy);
    }
}
