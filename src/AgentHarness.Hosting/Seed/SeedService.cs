using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Data;
using AgentHarness.Hosting.Seed.Seeds;
using AgentHarness.Hosting.Security;

namespace AgentHarness.Hosting.Seed;

/// <summary>
/// 唯一的种子调度器：所有类别都来自 <see cref="ISqlSugarEntitySeedData{TEntity}"/> 代码种子类。
/// - 按 [SeedData(order)] 顺序执行，profile（minimal/standard/demo）决定加载范围；
/// - 自然键幂等：missing-only 只补缺失，force 只重置系统内置项，用户新增项始终保留；
/// - 执行前统一校验字段、引用与跨类自然键，错误包含类名与条目索引，并阻断启动。
/// </summary>
public sealed class SeedService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private static readonly Dictionary<Type, PropertyInfo?> PrimaryKeyCache = [];

    private readonly HarnessDatabase _database;
    private readonly HarnessConfig _config;
    private readonly string _repoRoot;
    private readonly IHarnessLogger _logger;
    private readonly StartupLockRepository _locks;
    private readonly string _lockOwner;

    public SeedService(HarnessDatabase database, HarnessConfig config, string repoRoot, IHarnessLogger? logger = null)
    {
        this._database = database;
        this._config = config;
        this._repoRoot = repoRoot;
        this._logger = logger ?? new ConsoleHarnessLogger();
        this._locks = new StartupLockRepository(database);
        this._lockOwner = Environment.GetEnvironmentVariable("HARNESS_INSTANCE_ID") is { Length: > 0 } instance
            ? instance
            : $"{Environment.MachineName}-{Environment.ProcessId}";
    }

    public static async Task<SeedReport> RunAsync(
        HarnessDatabase database,
        HarnessConfig config,
        string repoRoot,
        SeedMode? mode = null,
        IHarnessLogger? logger = null,
        CancellationToken cancellationToken = default)
        => await new SeedService(database, config, repoRoot, logger)
            .RunAsync(mode, cancellationToken)
            .ConfigureAwait(false);

    public async Task<SeedReport> RunAsync(SeedMode? mode = null, CancellationToken cancellationToken = default)
    {
        SeedMode effective = mode ?? this._config.Seed.ToMode();
        string profile = string.IsNullOrWhiteSpace(this._config.Seed.Profile)
            ? SeedProfiles.Standard
            : this._config.Seed.Profile.Trim().ToLowerInvariant();
        var report = new SeedReport
        {
            Mode = effective == SeedMode.Force ? "force" : "missing-only",
            Profile = profile,
            StartedAt = DateTimeOffset.UtcNow,
        };

        if (!this._config.Seed.Enabled)
        {
            report.Executed = false;
            report.SkippedReason = "seed.enabled=false";
            report.CompletedAt = DateTimeOffset.UtcNow;
            await this.SaveReportAsync(report).ConfigureAwait(false);
            this._logger.Info(
                "seed",
                "种子已禁用（seed.enabled=false），跳过：不会创建初始管理员，也不会生成初始密码文件。");
            return report;
        }

        if (!await this.TryAcquireLockAsync(cancellationToken).ConfigureAwait(false))
        {
            report.Executed = false;
            report.SkippedReason = "seed.lock.busy：另一实例正在执行启动种子";
            report.CompletedAt = DateTimeOffset.UtcNow;
            this._logger.Warn(
                "seed",
                $"未获取到启动种子锁（key=seed.startup，owner={this._lockOwner}），本实例跳过种子，等待下一实例完成。");
            return report;
        }

        try
        {
            return await this.RunLockedAsync(report, effective, profile, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await this._locks.ReleaseAsync("seed.startup", this._lockOwner, CancellationToken.None)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 获取跨实例启动种子租约：等待 lockWaitSeconds，超时返回 false（跳过而不是并发播种）。
    /// 租约 10 分钟，进程崩溃后到期可被其他实例抢占。
    /// </summary>
    private async Task<bool> TryAcquireLockAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Max(0, this._config.Seed.LockWaitSeconds));
        bool waiting = false;
        while (true)
        {
            if (await this._locks
                    .TryAcquireAsync("seed.startup", this._lockOwner, TimeSpan.FromMinutes(10), cancellationToken)
                    .ConfigureAwait(false))
            {
                if (waiting)
                {
                    HarnessMetrics.Count("seed.lock.acquired.afterWait");
                }

                return true;
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                HarnessMetrics.Count("seed.lock.timeout");
                return false;
            }

            if (!waiting)
            {
                waiting = true;
                HarnessMetrics.Count("seed.lock.wait");
                this._logger.Warn(
                    "seed",
                    $"另一实例正在执行启动种子，本实例最多等待 {this._config.Seed.LockWaitSeconds}s。");
            }

            await Task.Delay(300, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<SeedReport> RunLockedAsync(
        SeedReport report,
        SeedMode effective,
        string profile,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<CodeSeedDescriptor> seeds;
        try
        {
            seeds = SeedClassCatalog.Load(this._config, this._repoRoot, profile, this._logger);
        }
        catch (SeedValidationException ex)
        {
            this._logger.Log(HarnessLogLevel.Error, "seed", ex.Message);
            throw;
        }

        // 菜单/角色目录与种子同源，角色授权展开（自动补祖先与读取码）依赖它。
        MenuCatalog.Initialize();

        var stopwatch = Stopwatch.StartNew();
        try
        {
            foreach (CodeSeedDescriptor descriptor in seeds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await this.SeedDescriptorAsync(report, descriptor, effective, cancellationToken).ConfigureAwait(false);
            }

            stopwatch.Stop();
            report.CompletedAt = DateTimeOffset.UtcNow;
            report.DurationMs = stopwatch.ElapsedMilliseconds;
            await this.SaveReportAsync(report).ConfigureAwait(false);

            string layerSummary = string.Join(
                "；",
                report.Layers.Select(layer =>
                    $"{layer.Name} 新增 {layer.Inserted}/更新 {layer.Updated}/跳过 {layer.Skipped}/删除 {layer.Deleted}"));
            this._logger.Info(
                "seed",
                $"种子完成（profile={profile}，{report.Mode}）：新增 {report.Inserted}，更新 {report.Updated}，" +
                $"跳过 {report.Skipped}，删除 {report.Deleted}，标记内置 {report.MarkedSystem}，耗时 {report.DurationMs}ms。" +
                (layerSummary.Length > 0 ? " 分层：" + layerSummary : string.Empty));
            return report;
        }
        catch
        {
            stopwatch.Stop();
            report.Executed = false;
            report.SkippedReason = "种子执行失败，详见日志。";
            report.CompletedAt = DateTimeOffset.UtcNow;
            report.DurationMs = stopwatch.ElapsedMilliseconds;
            await this.SaveReportAsync(report).ConfigureAwait(false);
            throw;
        }
    }

    private async Task SeedDescriptorAsync(
        SeedReport report,
        CodeSeedDescriptor descriptor,
        SeedMode mode,
        CancellationToken cancellationToken)
    {
        MethodInfo method = typeof(SeedService)
            .GetMethod(nameof(SeedEntitiesAsync), BindingFlags.Instance | BindingFlags.NonPublic)!
            .MakeGenericMethod(descriptor.EntityType);
        try
        {
            await ((Task)method.Invoke(this, [report, descriptor, mode, cancellationToken])!).ConfigureAwait(false);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            throw new InvalidOperationException(
                $"代码种子 {descriptor.ClassName} 执行失败：{ex.InnerException.Message}", ex.InnerException);
        }
    }

    /// <summary>
    /// 单个种子类的通用执行器：按自然键插入缺失行；已存在时交给种子类钩子，
    /// 否则按 missing-only（只补系统标记与来源）/ force（重置为基线）处理；
    /// force 且 PruneOnForce 时删除本类基线之外、由本类或旧 JSON 基线创建的系统行。
    /// </summary>
    private async Task SeedEntitiesAsync<TEntity>(
        SeedReport report,
        CodeSeedDescriptor descriptor,
        SeedMode mode,
        CancellationToken cancellationToken)
        where TEntity : class, new()
    {
        SeedCategoryResult category = report.Category(
            descriptor.Category,
            descriptor.Layer,
            "code:" + descriptor.ClassName);
        string source = "code:" + descriptor.ClassName;
        var context = new SeedContext
        {
            Database = this._database,
            Config = this._config,
            RepoRoot = this._repoRoot,
            Logger = this._logger,
            ClassName = descriptor.ClassName,
            Source = source,
            Mode = mode,
            Profile = report.Profile,
        };
        var hooks = descriptor.Instance as ISeedEntityHooks<TEntity>;

        List<TEntity> existing = await this._database.Db.Queryable<TEntity>().ToListAsync().ConfigureAwait(false);
        var byKey = new Dictionary<string, TEntity>(StringComparer.OrdinalIgnoreCase);
        foreach (TEntity row in existing)
        {
            string key = descriptor.KeyOf(row).Trim();
            if (key.Length > 0)
            {
                byKey.TryAdd(key, row);
            }
        }

        var baselineKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (object item in descriptor.Data)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var baseline = (TEntity)item;
            string key = descriptor.KeyOf(baseline).Trim();
            baselineKeys.Add(key);
            if (!byKey.TryGetValue(key, out TEntity? current))
            {
                TEntity? toInsert = hooks is null
                    ? baseline
                    : await hooks.PrepareInsertAsync(baseline, context, cancellationToken).ConfigureAwait(false);
                if (toInsert is null)
                {
                    category.Skipped++;
                    continue;
                }

                FillPrimaryKey(toInsert, existing: null);
                MarkSystem(toInsert);
                SetSeedSource(toInsert, source);
                await this._database.Db.Insertable(toInsert).ExecuteCommandAsync().ConfigureAwait(false);
                if (hooks is not null)
                {
                    await hooks.AfterInsertAsync(toInsert, context, cancellationToken).ConfigureAwait(false);
                }

                byKey[key] = toInsert;
                category.Inserted++;
                continue;
            }

            if (hooks is not null)
            {
                SeedExistingOutcome? outcome = await hooks
                    .OnExistingAsync(current, baseline, context, cancellationToken)
                    .ConfigureAwait(false);
                if (outcome is not null)
                {
                    CountOutcome(category, outcome.Value);
                    continue;
                }
            }

            // 旧 JSON 基线与空来源视为“历史内置行”：只补标记与来源，不覆盖内容。
            // 用户手动/导入创建的同名行（如 MCP Source=manual/import）绝不由种子接管。
            bool owned = IsSeedOwned(current, source);
            bool changed = owned && AdoptLegacyRow(current, source, category);
            if (!owned)
            {
                category.Skipped++;
                continue;
            }

            if (descriptor.IgnoreUpdate || mode != SeedMode.Force)
            {
                if (changed)
                {
                    await this._database.Db.Updateable(current).ExecuteCommandAsync().ConfigureAwait(false);
                }

                category.Skipped++;
                continue;
            }

            FillPrimaryKey(baseline, current);
            MarkSystem(baseline);
            SetSeedSource(baseline, source);
            await this._database.Db.Updateable(baseline).ExecuteCommandAsync().ConfigureAwait(false);
            byKey[key] = baseline;
            category.Updated++;
        }

        if (mode != SeedMode.Force || !descriptor.PruneOnForce)
        {
            return;
        }

        foreach (TEntity row in existing.Where(item =>
                     !baselineKeys.Contains(descriptor.KeyOf(item)) &&
                     IsPrunable(item, source)))
        {
            object? primaryKey = PrimaryKeyValue(row);
            if (primaryKey is null)
            {
                continue;
            }

            await this._database.Db.Deleteable<TEntity>().In(primaryKey).ExecuteCommandAsync().ConfigureAwait(false);
            category.Deleted++;
        }
    }

    private static void CountOutcome(SeedCategoryResult category, SeedExistingOutcome outcome)
    {
        switch (outcome)
        {
            case SeedExistingOutcome.Updated:
                category.Updated++;
                break;
            case SeedExistingOutcome.MarkedSystem:
                category.MarkedSystem++;
                break;
            default:
                category.Skipped++;
                break;
        }
    }

    /// <summary>
    /// 判断已有行是否归本种子类（或历史 JSON 基线）所有。
    /// 用户手动/导入创建的同名行必须保留：即使自然键相同，也不能被标记内置或在 force 下重置。
    /// </summary>
    private static bool IsSeedOwned<TEntity>(TEntity row, string source)
    {
        string? current = GetSeedSource(row);
        if (!string.IsNullOrWhiteSpace(current) &&
            !string.Equals(current, "json", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(current, source, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // MCP 等实体另有 Source=manual/import/seed/config，用来区分业务来源；
        // 只有 seed/config 或空来源才允许种子接管。
        PropertyInfo? origin = typeof(TEntity).GetProperty("Source");
        if (origin is { CanRead: true } && origin.PropertyType == typeof(string))
        {
            string? value = origin.GetValue(row) as string;
            if (value is not null &&
                (string.Equals(value, "manual", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(value, "import", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>把历史（JSON/空来源）系统行标记为本类所有；返回是否写入了变更。</summary>
    private static bool AdoptLegacyRow<TEntity>(TEntity row, string source, SeedCategoryResult category)
    {
        if (!IsSeedOwned(row, source))
        {
            return false;
        }

        bool changed = false;
        if (TrySetSystemFlag(row, true, out bool newlyMarked))
        {
            changed = true;
            if (newlyMarked)
            {
                category.MarkedSystem++;
            }
        }

        // 只接管历史来源，绝不改写其他代码种子类拥有的行。
        string? current = GetSeedSource(row);
        if (!string.IsNullOrWhiteSpace(current) &&
            !string.Equals(current, "json", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(current, source, StringComparison.OrdinalIgnoreCase))
        {
            return changed;
        }

        return TrySetSeedSource(row, source, out _) || changed;
    }

    /// <summary>本类或旧 JSON 来源的系统行才允许在 force 下删除；用户新增行永不删除。</summary>
    private static bool IsPrunable<TEntity>(TEntity row, string source)
    {
        if (!TryGetSystemFlag(row))
        {
            return false;
        }

        string? current = GetSeedSource(row);
        return string.IsNullOrWhiteSpace(current) ||
               string.Equals(current, "json", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(current, source, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>补齐主键：字符串主键为空时生成 Guid；自增主键沿用已存在行的值。</summary>
    private static void FillPrimaryKey<TEntity>(TEntity entity, TEntity? existing)
        where TEntity : class
    {
        PropertyInfo? primaryKey = PrimaryKeyProperty(typeof(TEntity));
        if (primaryKey is null)
        {
            return;
        }

        object? existingValue = existing is null ? null : primaryKey.GetValue(existing);
        object? value = primaryKey.GetValue(entity);
        if (primaryKey.PropertyType == typeof(string))
        {
            if (string.IsNullOrWhiteSpace(value as string))
            {
                primaryKey.SetValue(entity, existingValue as string is { Length: > 0 } reused
                    ? reused
                    : Guid.NewGuid().ToString("N"));
            }
        }
        else if (existingValue is not null && value is null or 0)
        {
            primaryKey.SetValue(entity, existingValue);
        }
    }

    private static object? PrimaryKeyValue<TEntity>(TEntity entity)
        => PrimaryKeyProperty(typeof(TEntity))?.GetValue(entity);

    private static PropertyInfo? PrimaryKeyProperty(Type type)
    {
        lock (PrimaryKeyCache)
        {
            if (PrimaryKeyCache.TryGetValue(type, out PropertyInfo? cached))
            {
                return cached;
            }

            // 主键由 SqlSugar 的 [SugarColumn(IsPrimaryKey = true)] 声明；按特性名反射，避免宿主层直接依赖 SqlSugar。
            PropertyInfo? property = type.GetProperties().FirstOrDefault(item =>
                item.GetCustomAttributes().Any(attribute =>
                    string.Equals(attribute.GetType().Name, "SugarColumnAttribute", StringComparison.Ordinal) &&
                    attribute.GetType().GetProperty("IsPrimaryKey")?.GetValue(attribute) is true))
                ?? type.GetProperty("Id")
                ?? type.GetProperty("Code")
                ?? type.GetProperty("Name");
            PrimaryKeyCache[type] = property;
            return property;
        }
    }

    private static string? GetSeedSource<TEntity>(TEntity entity)
        => typeof(TEntity).GetProperty("SeedSource")?.GetValue(entity) as string;

    private static bool TrySetSeedSource<TEntity>(TEntity entity, string source, out bool changed)
    {
        changed = false;
        PropertyInfo? property = typeof(TEntity).GetProperty("SeedSource");
        if (property is not { CanWrite: true } || property.PropertyType != typeof(string))
        {
            return false;
        }

        if (string.Equals(property.GetValue(entity) as string, source, StringComparison.Ordinal))
        {
            return false;
        }

        property.SetValue(entity, source);
        changed = true;
        return true;
    }

    private static void SetSeedSource<TEntity>(TEntity entity, string source)
        => TrySetSeedSource(entity, source, out _);

    private static void MarkSystem<TEntity>(TEntity entity)
        => TrySetSystemFlag(entity, true, out _);

    private static bool TryGetSystemFlag<TEntity>(TEntity entity)
        => typeof(TEntity).GetProperty("IsSystem")?.GetValue(entity) is true;

    private static bool TrySetSystemFlag<TEntity>(TEntity entity, bool value, out bool changed)
    {
        changed = false;
        PropertyInfo? property = typeof(TEntity).GetProperty("IsSystem");
        if (property is not { CanWrite: true } || property.PropertyType != typeof(bool))
        {
            return false;
        }

        if (property.GetValue(entity) is true == value)
        {
            return false;
        }

        property.SetValue(entity, value);
        changed = true;
        return true;
    }

    private async Task SaveReportAsync(SeedReport report)
    {
        try
        {
            this._database.SetMeta("seed.lastReport", JsonSerializer.Serialize(report, JsonOptions));
            foreach (string marker in new[]
                     {
                         "seed.menus", "seed.roles", "seed.admin", "seed.agents", "seed.models",
                         "seed.tools", "seed.mcp", "seed.skills", "seed.approvalRules", "seed.demo",
                     })
            {
                if (report.Executed)
                {
                    await this._database.SetMarkerAsync(marker).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            this._logger.Warn("seed", "种子结果写入 meta 失败：" + ex.Message);
        }
    }
}
