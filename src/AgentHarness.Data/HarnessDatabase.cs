using System.Text.RegularExpressions;
using SqlSugar;

namespace AgentHarness.Data;

public sealed record DatabaseTableStatus(string Table, string Entity, int Count);

public sealed record DatabaseStatus(
    bool Enabled,
    string Provider,
    string Connection,
    bool IsSqlite,
    string? Path,
    bool AutoMigrate,
    int SchemaVersion,
    IReadOnlyList<DatabaseTableStatus> Tables,
    string? Warning);

public sealed record TransactionProbeResult(bool RolledBack, bool Committed, int RowsAfterRollback, int RowsAfterCommit, string? Error);

/// <summary>
/// SqlSugar 数据库上下文：负责连接串解析、建库建表、事务与元数据。
/// 通过 appsettings 的 database 节点配置；默认 SQLite，切换连接串即可使用 MySQL/PostgreSQL。
/// </summary>
public sealed class HarnessDatabase : IDisposable
{
    public const int SchemaVersion = 28;

    private static readonly Regex PasswordPattern = new(
        @"(?i)\b(password|pwd)\s*=\s*[^;]*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly SqlSugarScope _db;
    private readonly bool _autoMigrate;
    private bool _disposed;

    private HarnessDatabase(
        SqlSugarScope db,
        string provider,
        string connectionString,
        string? sqlitePath,
        bool autoMigrate,
        Action<string>? log)
    {
        this._db = db;
        this.Provider = provider;
        this.ConnectionString = connectionString;
        this.SqlitePath = sqlitePath;
        this._autoMigrate = autoMigrate;
        this.Log = log;
    }

    public SqlSugarScope Db => this._db;

    /// <summary>
    /// 独立的 SqlSugar 客户端：用于后台任务/心跳等并发长生命周期任务，
    /// 避免 SqlSugarScope 的 AsyncLocal 上下文在多个 Task.Run 之间共享同一个连接/命令。
    /// 调用方负责 using 释放。
    /// </summary>
    public SqlSugarClient CreateIsolatedClient() => this._db.CopyNew();

    /// <summary>规范化后的数据库类型（sqlite/mysql/postgresql/sqlserver/oracle）。</summary>
    public string Provider { get; }

    public string ConnectionString { get; }

    public string? SqlitePath { get; }

    public bool IsSqlite => string.Equals(this.Provider, "sqlite", StringComparison.OrdinalIgnoreCase);

    /// <summary>脱敏后的连接串（密钥显示为 ***）。</summary>
    public string ConnectionDisplay => MaskConnectionString(this.ConnectionString);

    public Action<string>? Log { get; }

    public string? Warning { get; private set; }

    /// <summary>按配置创建数据库上下文；未知 provider 或非法连接串直接抛错，避免静默降级。</summary>
    public static HarnessDatabase Create(DatabaseOptions options, string baseDirectory, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.Enabled)
        {
            throw new InvalidOperationException("数据库未启用（database.enabled=false）。");
        }

        (DbType dbType, string connectionString, string provider, string? sqlitePath) =
            Resolve(options, baseDirectory);

        var scope = new SqlSugarScope(new ConnectionConfig
        {
            DbType = dbType,
            ConnectionString = connectionString,
            IsAutoCloseConnection = true,
            InitKeyType = InitKeyType.Attribute,
            ConfigureExternalServices = new ConfigureExternalServices
            {
                // SQL Server 的 CodeFirst 默认值模板会再包一层单引号，实体里的字符串默认值本身就带引号；
                // 不剥掉会生成 DEFAULT ''default''，SQL Server 报“约束 'TABLE' 的定义中有语法错误”。
                EntityService = (_, column) =>
                {
                    if (dbType == DbType.SqlServer)
                    {
                        NormalizeSqlServerColumnDefault(column);
                    }
                },
            },
            MoreSettings = new ConnMoreSettings
            {
                IsAutoRemoveDataCache = true,
                SqliteCodeFirstEnableDefaultValue = true,
                // SQL Server 默认生成 varchar，中文会受排序规则影响；统一用 nvarchar 与文档/验收一致。
                SqlServerCodeFirstNvarchar = true,
            },
        });

        return new HarnessDatabase(scope, provider, connectionString, sqlitePath, options.AutoMigrate, log);
    }

    /// <summary>
    /// SQL Server CodeFirst 默认值兼容：实体注解中的字符串默认值带单引号（如 <c>'default'</c>、<c>''</c>），
    /// 而 SqlSugar 的 SQL Server 模板会统一再包一层（<c>DEFAULT '{2}'</c>）。
    /// 这里剥掉一层，让模板生成 <c>DEFAULT 'default'</c> / <c>DEFAULT ''</c>；数字默认值保持不变。
    /// </summary>
    public static void NormalizeSqlServerColumnDefault(EntityColumnInfo column)
    {
        string? value = column.DefaultValue;
        if (value is { Length: >= 2 } && value[0] == '\'' && value[^1] == '\'')
        {
            column.DefaultValue = value[1..^1];
        }
    }

    /// <summary>建库（尽力而为）+ 建表 + 写入 schema 版本。可重复调用。</summary>
    public void Initialize()
    {
        if (!this._autoMigrate)
        {
            return;
        }

        try
        {
            this._db.DbMaintenance.CreateDatabase();
        }
        catch (Exception ex)
        {
            this.Warning = "自动建库失败（可能已存在或无权限）：" + ex.Message;
            this.Log?.Invoke(this.Warning);
        }

        this.ApplySqlitePragmas();

        int previousVersion = this.ReadSchemaVersion();

        // 唯一索引上线前先去重关联表，避免历史脏数据导致索引创建失败、启动中断。
        this.DeduplicateBeforeUniqueIndexes();

        this._db.CodeFirst.InitTables(
            typeof(AgentConfigEntity),
            typeof(ModelConfigEntity),
            typeof(ToolConfigEntity),
            typeof(McpServerConfigEntity),
            typeof(SkillConfigEntity),
            typeof(SessionEntity),
            typeof(SessionEventEntity),
            typeof(SessionSnapshotEntity),
            typeof(ApprovalRuleEntity),
            typeof(MetaEntity),
            typeof(UserEntity),
            typeof(RoleEntity),
            typeof(UserRoleEntity),
            typeof(RolePermissionEntity),
            typeof(MenuEntity),
            typeof(RoleMenuEntity),
            typeof(UserMenuEntity),
            typeof(RoleParentEntity),
            typeof(AuthSessionEntity),
            typeof(AuthAuditEntity),
            typeof(PasswordHistoryEntity),
            typeof(ErrorLogEntity),
            typeof(OperationLogEntity),
            typeof(NotificationEntity),
            typeof(NotificationReadEntity),
            typeof(BackgroundTaskEntity),
            typeof(SessionBranchEntity),
            typeof(DictTypeEntity),
            typeof(DictItemEntity),
            typeof(SystemParameterEntity),
            typeof(ConfigChangeEntity),
            typeof(InstanceEntity),
            typeof(IdempotencyKeyEntity),
            typeof(SessionLeaseEntity),
            typeof(StartupLockEntity),
            typeof(AgentTeamEntity),
            typeof(AgentTeamMemberEntity),
            typeof(TeamRunEntity),
            typeof(TeamAgentRunEntity),
            typeof(TeamHandoffEntity),
            typeof(TeamArtifactEntity),
            typeof(TeamRunEventEntity),
            typeof(TeamCheckpointEntity));

        // SQL Server：TEXT 为旧类型且不支持中文/默认值/索引，启动时统一升级为 nvarchar(max)。
        this.ApplySqlServerTextCompatibility();

        // v5：新增菜单可见/启用/系统标记、角色启用、用户级授权表。旧行需要回填，避免 CodeFirst 加列默认值把既有菜单判为“隐藏/禁用”。
        if (previousVersion < 5)
        {
            this.BackfillVersion5();
        }

        // v6：认证会话、刷新令牌、失败锁定、密码历史、角色继承与数据范围。
        if (previousVersion < 6)
        {
            this.BackfillVersion6();
        }

        // v7：配置实体新增 IsSystem 标记（系统内置 / 用户新增），由种子服务在首次运行时回填。
        if (previousVersion < 7)
        {
            this.Log?.Invoke("数据库已升级到 schema v7：配置实体已支持系统内置标记。");
        }

        // v8：异常日志 / 操作日志表，以及认证审计的失败原因、UA、TraceId 列。
        if (previousVersion < 8)
        {
            this.Log?.Invoke("数据库已升级到 schema v8：异常日志、操作日志与登录日志字段已就绪。");
        }

        // v9：实体映射补齐（显式列名/类型/可空/默认值）与查询索引；仅新增索引，不改既有列。
        if (previousVersion < 9)
        {
            this.Log?.Invoke("数据库已升级到 schema v9：实体映射与唯一/查询索引已补齐。");
        }

        // v10：种子来源列（json / code:类名），用于区分分层 JSON 与代码种子的归属，force 不再互相误删。
        if (previousVersion < 10)
        {
            this.BackfillVersion10();
        }

        // v11：审批规则也记录 seedSource；统一为代码种子后 force 只重置同一来源的系统规则。
        if (previousVersion is >= 10 and < 11)
        {
            this.BackfillVersion10();
            this.Log?.Invoke("数据库已升级到 schema v11：审批规则已补齐 seedSource。");
        }

        // v12：技能调用工具改为运行时注入的系统工具，不再作为用户可配置工具行存在。
        if (previousVersion < 12)
        {
            this.BackfillVersion12();
        }

        // v13：站内公告/告警表上线。
        if (previousVersion < 13)
        {
            this.BackfillVersion13();
        }

        // v14：为既有内置角色补授工作台首页（建表回填早于种子建菜单，故单独升一版）。
        if (previousVersion < 14)
        {
            this.BackfillVersion14();
        }

        // v15：字典类型/字典项与系统参数表上线；数据由代码种子写入，无需回填旧行。
        if (previousVersion < 15)
        {
            this.Log?.Invoke("数据库已升级到 schema v15：字典与系统参数表已就绪。");
        }

        // v16：为既有内置角色补授字典/参数菜单（v15 建表早于新菜单种子，missing-only 不会扩展 operator/viewer）。
        if (previousVersion < 16)
        {
            this.BackfillVersion16();
        }

        // v17：模型档案支持直接保存 API Key（仅密文），CodeFirst 自动加列，旧行保持 ApiKeyCipher=NULL。
        if (previousVersion < 17)
        {
            this.Log?.Invoke("数据库已升级到 schema v17：模型档案支持加密保存 API Key（旧档案继续使用环境变量）。");
        }

        // v18：MCP 生命周期字段（cwd/来源/重连/输出上限）由 CodeFirst 自动加列。
        // v19：MCP 增加说明/禁用原因列，用于 npx 种子标记依赖与密钥要求；旧行保持 NULL。
        if (previousVersion < 19)
        {
            this.Log?.Invoke("数据库已升级到 schema v19：MCP 服务器支持说明/禁用原因（旧行保持为空）。");
        }

        // v20：事件溯源会话表（事件 + 快照）上线；旧会话由启动迁移幂等回填为初始快照事件。
        if (previousVersion < 20)
        {
            this.Log?.Invoke("数据库已升级到 schema v20：会话事件/快照表已就绪，旧会话将在启动时幂等回填。");
        }

        // v21：审批规则支持作用域（全局/智能体/会话）与过期时间；后台任务表上线，任务状态可跨重启查询。
        if (previousVersion < 21)
        {
            this.BackfillVersion21();
        }

        // v22：会话分支快照表上线（编辑重发/分支切换），旧会话无需回填。
        if (previousVersion < 22)
        {
            this.Log?.Invoke("数据库已升级到 schema v22：会话分支快照表已就绪。");
        }

        // v23：多实例写入治理——配置版本列、配置变更表、实例心跳、幂等键、后台任务租约列。
        if (previousVersion < 23)
        {
            this.Log?.Invoke("数据库已升级到 schema v23：多实例配置版本/变更表/实例心跳/幂等键/后台任务租约已就绪。");
        }

        // v24：跨实例启动租约锁（首次种子、保留清理等低频独占任务）。
        if (previousVersion < 24)
        {
            this.Log?.Invoke("数据库已升级到 schema v24：跨实例启动租约锁表已就绪。");
        }

        // v25：多智能体团队/成员/运行/子运行/交接/产物/事件表上线；旧库仅新增表，不改旧表语义。
        if (previousVersion < 25)
        {
            this.Log?.Invoke("数据库已升级到 schema v25：多智能体团队与运行表已就绪。");
        }

        // v26：群聊/辩论轮次、嵌套团队、检查点与运行恢复字段上线；旧行保持默认值。
        if (previousVersion < 26)
        {
            this.Log?.Invoke("数据库已升级到 schema v26：多智能体支持群聊/辩论、嵌套团队与检查点恢复。");
        }

        // v27：会话增加“内部会话”标记，团队子会话不再进入普通会话列表；旧库按 payload 幂等回填。
        if (previousVersion < 27)
        {
            this.BackfillVersion27();
        }

        // v28：团队运行支持独立的审批模式；旧运行保持 NULL（沿用进程默认）。
        if (previousVersion < 28)
        {
            this.Log?.Invoke("数据库已升级到 schema v28：团队运行支持独立审批模式（旧运行沿用全局默认）。");
        }

        this.SetMeta("schema.version", SchemaVersion.ToString());
    }

    /// <summary>
    /// SQLite 多进程写优化：WAL 允许读写并行，busy_timeout 让写冲突等待而不是立刻报错。
    /// journal_mode 是数据库文件级设置（持久生效），其余 PRAGMA 尽力而为。
    /// </summary>
    private void ApplySqlitePragmas()
    {
        if (!this.IsSqlite)
        {
            return;
        }

        foreach (string pragma in new[]
                 {
                     "PRAGMA journal_mode=WAL;",
                     "PRAGMA synchronous=NORMAL;",
                     "PRAGMA busy_timeout=30000;",
                     "PRAGMA wal_autocheckpoint=1000;",
                 })
        {
            try
            {
                this._db.Ado.ExecuteCommand(pragma);
            }
            catch (Exception ex)
            {
                this.Warning = $"SQLite PRAGMA 设置失败（{pragma}）：{ex.Message}";
                this.Log?.Invoke(this.Warning);
            }
        }
    }

    /// <summary>读取配置版本号（多实例轮询热重载用）；以变更表自增 Id 为准，不存在时返回 0。</summary>
    public async Task<long> GetConfigVersionAsync()
    {
        try
        {
            int latest = await this._db.Queryable<ConfigChangeEntity>()
                .MaxAsync(row => row.Id)
                .ConfigureAwait(false);
            return latest;
        }
        catch
        {
            string? value = await this.GetMetaAsync("config.version").ConfigureAwait(false);
            return long.TryParse(value, out long version) ? version : 0;
        }
    }

    /// <summary>
    /// 记录一条配置变更：自增 Id 即全局版本号（原子分配，不再读改写 ah_meta），
    /// 同时把 ah_meta.config.version 同步为最新值，兼容旧诊断/脚本。
    /// </summary>
    public async Task<long> RecordConfigChangeAsync(
        string kind,
        string? resourceId,
        string action,
        string? actor,
        string? instanceId,
        string? summary = null)
    {
        var entity = new ConfigChangeEntity
        {
            Kind = (kind ?? "config").Trim().ToLowerInvariant(),
            ResourceId = Truncate(resourceId, 128),
            Action = string.IsNullOrWhiteSpace(action)
                ? "update"
                : Truncate(action.Trim().ToLowerInvariant(), 32) ?? "update",
            Actor = Truncate(actor, 64),
            InstanceId = Truncate(instanceId, 64),
            Summary = Truncate(summary, 2000),
            CreatedAt = DateTime.UtcNow,
        };
        long id = await this._db.Insertable(entity).ExecuteReturnIdentityAsync().ConfigureAwait(false);
        try
        {
            this.SetMeta("config.version", id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        catch
        {
            // 兼容字段写入失败不影响变更表；轮询以变更表为准。
        }

        return id;
    }

    /// <summary>兼容旧调用：递增版本号（写入变更表，自增 Id 原子分配）。</summary>
    public Task<long> BumpConfigVersionAsync()
        => this.RecordConfigChangeAsync("runtime", null, "bump", "system", null, "兼容旧调用");

    /// <summary>读取某个版本之后的配置变更，供实例分类失效（运行时重载 / 字典参数缓存）。</summary>
    public async Task<IReadOnlyList<ConfigChangeEntity>> GetConfigChangesAfterAsync(
        long version,
        int limit = 200)
    {
        int threshold = version <= 0 ? 0 : (int)Math.Min(version, int.MaxValue);
        return await this._db.Queryable<ConfigChangeEntity>()
            .Where(row => row.Id > threshold)
            .OrderBy(row => row.Id, OrderByType.Asc)
            .Take(Math.Clamp(limit, 1, 1000))
            .ToListAsync()
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 命名锁事务：对 ah_meta 中固定 key 的行做一次更新取得行锁，再执行 action。
    /// SQLite 下等价于串行化写事务；PostgreSQL/MySQL 下等价于行级互斥，用于告警合并等 check-then-insert。
    /// </summary>
    public async Task<T> InNamedLockTransactionAsync<T>(string lockKey, Func<Task<T>> action)
    {
        string key = "__lock__:" + (lockKey ?? string.Empty);
        return await this.InTransactionAsync(async () =>
        {
            bool exists = await this._db.Queryable<MetaEntity>().AnyAsync(row => row.Key == key).ConfigureAwait(false);
            if (!exists)
            {
                try
                {
                    await this._db.Insertable(new MetaEntity
                    {
                        Key = key,
                        Value = "1",
                        UpdatedAt = DateTime.UtcNow,
                    }).ExecuteCommandAsync().ConfigureAwait(false);
                }
                catch
                {
                    // 并发插入同名锁行：唯一主键冲突等价于锁已存在。
                }
            }

            await this._db.Updateable<MetaEntity>()
                .SetColumns(row => row.UpdatedAt == DateTime.UtcNow)
                .Where(row => row.Key == key)
                .ExecuteCommandAsync()
                .ConfigureAwait(false);

            return await action().ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    private static string? Truncate(string? value, int max)
        => string.IsNullOrEmpty(value) || value.Length <= max ? value : value[..max];

    /// <summary>
    /// 唯一索引上线前的兼容清理：关联表中历史上可能存在重复行（早期实现未加唯一约束）。
    /// 只删除语义完全重复的多余行（保留最小 Id），不触碰业务数据；表不存在时直接跳过。
    /// </summary>
    private void DeduplicateBeforeUniqueIndexes()
    {
        try
        {
            int removed = 0;
            removed += this.Deduplicate<UserRoleEntity>(
                "ah_user_roles", row => row.Id, row => row.UserId + "\u001f" + row.RoleId);
            removed += this.Deduplicate<RolePermissionEntity>(
                "ah_role_permissions", row => row.Id, row => row.RoleId + "\u001f" + row.PermissionCode);
            removed += this.Deduplicate<RoleMenuEntity>(
                "ah_role_menus", row => row.Id, row => row.RoleId + "\u001f" + row.MenuCode);
            removed += this.Deduplicate<UserMenuEntity>(
                "ah_user_menus", row => row.Id, row => row.UserId + "\u001f" + row.MenuCode);
            removed += this.Deduplicate<RoleParentEntity>(
                "ah_role_parents", row => row.Id, row => row.RoleId + "\u001f" + row.ParentRoleId);

            if (removed > 0)
            {
                this.Log?.Invoke($"唯一索引前清理重复关联行 {removed} 条（保留每组最小 Id）。");
            }
        }
        catch (Exception ex)
        {
            this.Warning = "唯一索引前去重失败：" + ex.Message;
            this.Log?.Invoke(this.Warning);
        }
    }

    private int Deduplicate<T>(string table, Func<T, int> id, Func<T, string> key)
        where T : class, new()
    {
        if (!this._db.DbMaintenance.IsAnyTable(table, false))
        {
            return 0;
        }

        List<T> rows = this._db.Queryable<T>().ToList();
        List<int> duplicates = rows
            .GroupBy(key)
            .Where(group => group.Count() > 1)
            .SelectMany(group => group.OrderBy(id).Skip(1))
            .Select(id)
            .ToList();
        if (duplicates.Count == 0)
        {
            return 0;
        }

        this._db.Deleteable<T>().In(duplicates).ExecuteCommand();
        return duplicates.Count;
    }

    /// <summary>
    /// SQL Server 文本列兼容：
    /// 1) 实体使用可移植的 TEXT 声明，SQL Server CodeFirst 会创建旧版 text 类型；
    ///    text 不支持中文、不能建索引/默认值，且长堆栈会触发 8060 字节行限制。
    /// 2) 在这里把这些列原地 ALTER 为 nvarchar(max)，只执行一次（已是 nvarchar(max) 时跳过）。
    /// </summary>
    private void ApplySqlServerTextCompatibility()
    {
        if (!string.Equals(this.Provider, "sqlserver", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        (string Table, string Column, bool Nullable)[] targets =
        [
            ("ah_agents", "Instructions", true),
            ("ah_agents", "ToolsJson", true),
            ("ah_agents", "SkillsJson", true),
            ("ah_agents", "McpServersJson", true),
            ("ah_tools", "SettingsJson", true),
            ("ah_mcp_servers", "ArgsJson", true),
            ("ah_mcp_servers", "EnvJson", true),
            ("ah_mcp_servers", "HeadersJson", true),
            ("ah_mcp_servers", "ToolAllowJson", true),
            ("ah_mcp_servers", "ToolDenyJson", true),
            ("ah_skills", "Body", true),
            ("ah_models", "ExtraHeadersJson", true),
            ("ah_sessions", "PayloadJson", false),
            ("ah_meta", "Value", true),
            ("ah_error_logs", "StackTrace", true),
        ];

        int upgraded = 0;
        try
        {
            foreach ((string table, string column, bool nullable) in targets)
            {
                DbColumnInfo? info = this._db.DbMaintenance
                    .GetColumnInfosByTableName(table, false)
                    .FirstOrDefault(item => string.Equals(
                        item.DbColumnName, column, StringComparison.OrdinalIgnoreCase));
                if (info is null)
                {
                    continue;
                }

                string type = (info.DataType ?? string.Empty).Trim().ToLowerInvariant();
                if (type is not ("text" or "ntext"))
                {
                    continue;
                }

                this._db.Ado.ExecuteCommand(
                    $"ALTER TABLE [{table}] ALTER COLUMN [{column}] nvarchar(max) {(nullable ? "NULL" : "NOT NULL")}");
                upgraded++;
            }
        }
        catch (Exception ex)
        {
            string message = "SQL Server 文本列升级失败（需要 ALTER TABLE 权限）：" + ex.Message;
            this.Warning = message;
            this.Log?.Invoke(message);
            throw new InvalidOperationException(message, ex);
        }

        if (upgraded > 0)
        {
            this.Log?.Invoke($"SQL Server：已将 {upgraded} 个 TEXT 列升级为 nvarchar(max)（中文/长文本兼容）。");
        }
    }

    /// <summary>读取数据库里已记录的 schema 版本；表不存在（全新库）时返回 0。</summary>
    private int ReadSchemaVersion()
    {
        try
        {
            if (!this._db.DbMaintenance.IsAnyTable(this._db.EntityMaintenance.GetTableName(typeof(MetaEntity)), false))
            {
                return 0;
            }

            string? value = this._db.Queryable<MetaEntity>()
                .Where(meta => meta.Key == "schema.version")
                .First()?.Value;
            return int.TryParse(value, out int version) ? version : 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>v4 → v5 回填：既有菜单均为系统节点且默认可见/启用，既有角色默认启用。</summary>
    private void BackfillVersion5()
    {
        try
        {
            List<MenuEntity> menus = this._db.Queryable<MenuEntity>().ToList();
            foreach (MenuEntity menu in menus)
            {
                menu.Visible = true;
                menu.Enabled = true;
                menu.IsSystem = true;
            }

            if (menus.Count > 0)
            {
                this._db.Updateable(menus)
                    .UpdateColumns(menu => new { menu.Visible, menu.Enabled, menu.IsSystem })
                    .ExecuteCommand();
            }

            List<RoleEntity> roles = this._db.Queryable<RoleEntity>().ToList();
            foreach (RoleEntity role in roles)
            {
                role.Enabled = true;
            }

            if (roles.Count > 0)
            {
                this._db.Updateable(roles)
                    .UpdateColumns(role => new { role.Enabled })
                    .ExecuteCommand();
            }

            this.Log?.Invoke($"数据库已升级到 schema v{SchemaVersion}：菜单/角色启用状态已回填。");
        }
        catch (Exception ex)
        {
            this.Warning = "schema v5 回填失败：" + ex.Message;
            this.Log?.Invoke(this.Warning);
        }
    }

    /// <summary>
    /// v5 → v6 回填：既有账号失败计数清零/无锁定、改密时间取更新时间；角色默认数据范围 all（保持原有共享视图）；
    /// 既有会话没有 owner，按“历史共享会话”处理，由数据范围 all 的账号继续可见。
    /// </summary>
    private void BackfillVersion6()
    {
        try
        {
            List<UserEntity> users = this._db.Queryable<UserEntity>().ToList();
            foreach (UserEntity user in users)
            {
                user.FailedCount = 0;
                user.LockoutUntil = null;
                user.PasswordChangedAt ??= user.UpdatedAt;
            }

            if (users.Count > 0)
            {
                this._db.Updateable(users)
                    .UpdateColumns(user => new { user.FailedCount, user.LockoutUntil, user.PasswordChangedAt })
                    .ExecuteCommand();
            }

            List<RoleEntity> roles = this._db.Queryable<RoleEntity>().ToList();
            foreach (RoleEntity role in roles)
            {
                if (string.IsNullOrWhiteSpace(role.DataScope))
                {
                    role.DataScope = "all";
                }
            }

            if (roles.Count > 0)
            {
                this._db.Updateable(roles)
                    .UpdateColumns(role => new { role.DataScope })
                    .ExecuteCommand();
            }

            this.Log?.Invoke($"数据库已升级到 schema v{SchemaVersion}：认证会话/审计/密码历史/角色继承表已就绪。");
        }
        catch (Exception ex)
        {
            this.Warning = "schema v6 回填失败：" + ex.Message;
            this.Log?.Invoke(this.Warning);
        }
    }

    /// <summary>v10：既有系统内置项回填 seedSource=json；用户新增项保持 NULL。v11 复用该回填补齐审批规则。</summary>
    private void BackfillVersion10()
    {
        try
        {
            int rows = 0;
            List<AgentConfigEntity> agents = this._db.Queryable<AgentConfigEntity>()
                .Where(item => item.IsSystem && item.SeedSource == null).ToList();
            agents.ForEach(item => item.SeedSource = "json");
            if (agents.Count > 0)
            {
                this._db.Updateable(agents).UpdateColumns(item => new { item.SeedSource }).ExecuteCommand();
                rows += agents.Count;
            }

            List<ModelConfigEntity> models = this._db.Queryable<ModelConfigEntity>()
                .Where(item => item.IsSystem && item.SeedSource == null).ToList();
            models.ForEach(item => item.SeedSource = "json");
            if (models.Count > 0)
            {
                this._db.Updateable(models).UpdateColumns(item => new { item.SeedSource }).ExecuteCommand();
                rows += models.Count;
            }

            List<ToolConfigEntity> tools = this._db.Queryable<ToolConfigEntity>()
                .Where(item => item.IsSystem && item.SeedSource == null).ToList();
            tools.ForEach(item => item.SeedSource = "json");
            if (tools.Count > 0)
            {
                this._db.Updateable(tools).UpdateColumns(item => new { item.SeedSource }).ExecuteCommand();
                rows += tools.Count;
            }

            List<McpServerConfigEntity> mcp = this._db.Queryable<McpServerConfigEntity>()
                .Where(item => item.IsSystem && item.SeedSource == null).ToList();
            mcp.ForEach(item => item.SeedSource = "json");
            if (mcp.Count > 0)
            {
                this._db.Updateable(mcp).UpdateColumns(item => new { item.SeedSource }).ExecuteCommand();
                rows += mcp.Count;
            }

            List<SkillConfigEntity> skills = this._db.Queryable<SkillConfigEntity>()
                .Where(item => item.IsSystem && item.SeedSource == null).ToList();
            skills.ForEach(item => item.SeedSource = "json");
            if (skills.Count > 0)
            {
                this._db.Updateable(skills).UpdateColumns(item => new { item.SeedSource }).ExecuteCommand();
                rows += skills.Count;
            }

            List<MenuEntity> menus = this._db.Queryable<MenuEntity>()
                .Where(item => item.IsSystem && item.SeedSource == null).ToList();
            menus.ForEach(item => item.SeedSource = "json");
            if (menus.Count > 0)
            {
                this._db.Updateable(menus).UpdateColumns(item => new { item.SeedSource }).ExecuteCommand();
                rows += menus.Count;
            }

            List<ApprovalRuleEntity> rules = this._db.Queryable<ApprovalRuleEntity>()
                .Where(item => item.IsSystem && item.SeedSource == null).ToList();
            rules.ForEach(item => item.SeedSource = "json");
            if (rules.Count > 0)
            {
                this._db.Updateable(rules).UpdateColumns(item => new { item.SeedSource }).ExecuteCommand();
                rows += rules.Count;
            }

            this.Log?.Invoke($"数据库已升级到 schema v10：{rows} 个系统内置项已回填 seedSource=json。");
        }
        catch (Exception ex)
        {
            this.Warning = "schema v10 回填失败：" + ex.Message;
            this.Log?.Invoke(this.Warning);
        }
    }

    /// <summary>
    /// v12：技能调用工具（list_skills / load_skill / read_skill_resource / run_skill_script）
    /// 改为运行时按技能可见性注入的系统工具，不再出现在用户可配置工具清单里，因此删除历史工具行。
    /// 幂等：表不存在或没有匹配行时不做任何事。
    /// </summary>
    private void BackfillVersion12()
    {
        try
        {
            int removed = this._db.Deleteable<ToolConfigEntity>()
                .Where(item => item.Category == "skill")
                .ExecuteCommand();
            this.Log?.Invoke(removed > 0
                ? $"数据库已升级到 schema v12：移除 {removed} 条技能工具行（改为系统内置注入）。"
                : "数据库已升级到 schema v12：技能工具已改为系统内置注入。");
        }
        catch (Exception ex)
        {
            this.Warning = "schema v12 清理技能工具行失败：" + ex.Message;
            this.Log?.Invoke(this.Warning);
        }
    }

    /// <summary>v13：公告/告警表由 CodeFirst 创建，这里只记录升级结果。</summary>
    private void BackfillVersion13()
    {
        try
        {
            this.Log?.Invoke("数据库已升级到 schema v13：公告/告警表已就绪。");
        }
        catch (Exception ex)
        {
            this.Warning = "schema v13 通知表初始化失败：" + ex.Message;
            this.Log?.Invoke(this.Warning);
        }
    }

    /// <summary>
    /// v14：把“工作台”页面补授给既有内置角色。v13 的建表回填早于种子建菜单，
    /// 因此单独用一次版本回填，确保升级后 operator/viewer 也能以工作台作为落地页。
    /// 只追加 home 一个只读页面，不改动角色已有的其他授权；幂等，可重复执行。
    /// </summary>
    private void BackfillVersion14()
    {
        try
        {
            if (!this._db.DbMaintenance.IsAnyTable("ah_roles", false) ||
                !this._db.DbMaintenance.IsAnyTable("ah_menus", false) ||
                !this._db.DbMaintenance.IsAnyTable("ah_role_menus", false))
            {
                return;
            }

            bool hasHome = this._db.Queryable<MenuEntity>().Any(item => item.Code == "home");
            if (!hasHome)
            {
                return;
            }

            List<RoleEntity> roles = this._db.Queryable<RoleEntity>()
                .Where(item => item.IsBuiltin && item.Enabled)
                .ToList();
            List<RoleMenuEntity> grants = this._db.Queryable<RoleMenuEntity>().ToList();
            var additions = new List<RoleMenuEntity>();
            foreach (RoleEntity role in roles)
            {
                List<string> codes = grants
                    .Where(item => item.RoleId == role.Id)
                    .Select(item => item.MenuCode)
                    .ToList();
                if (!codes.Contains("chat", StringComparer.OrdinalIgnoreCase) ||
                    codes.Contains("home", StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                additions.Add(new RoleMenuEntity { RoleId = role.Id, MenuCode = "home" });
            }

            if (additions.Count > 0)
            {
                this._db.Insertable(additions).ExecuteCommand();
            }

            this.Log?.Invoke($"数据库已升级到 schema v14：为 {additions.Count} 个内置角色补授工作台首页。");
        }
        catch (Exception ex)
        {
            this.Warning = "schema v14 首页授权初始化失败：" + ex.Message;
            this.Log?.Invoke(this.Warning);
        }
    }

    /// <summary>
    /// v16：v15 只建了字典/参数表，新菜单由代码种子在 Initialize 之后写入；
    /// 角色种子的 missing-only 只会给 admin 补新菜单，既有 operator/viewer 不会自动获得入口。
    /// 这里按内置角色基线一次性补授 11 个菜单/按钮码，只插入缺失行，重复执行不会产生重复授权。
    /// </summary>
    private void BackfillVersion16()
    {
        try
        {
            if (!this._db.DbMaintenance.IsAnyTable("ah_roles", false) ||
                !this._db.DbMaintenance.IsAnyTable("ah_role_menus", false))
            {
                return;
            }

            string[] configCodes =
            [
                "config.dicts", "dicts.view", "dicts.create", "dicts.edit", "dicts.delete", "dicts.toggle",
                "config.params", "params.view", "params.create", "params.edit", "params.delete",
            ];
            string[] viewerCodes =
            [
                "config.dicts", "dicts.view", "config.params", "params.view",
            ];

            List<RoleEntity> roles = this._db.Queryable<RoleEntity>()
                .Where(item => item.IsBuiltin)
                .ToList();
            if (roles.Count == 0)
            {
                return;
            }

            List<RoleMenuEntity> grants = this._db.Queryable<RoleMenuEntity>().ToList();
            var additions = new List<RoleMenuEntity>();
            foreach (RoleEntity role in roles)
            {
                string[] expected = role.Name.ToLowerInvariant() switch
                {
                    "admin" => configCodes,
                    "operator" => configCodes,
                    "viewer" => viewerCodes,
                    _ => [],
                };
                if (expected.Length == 0)
                {
                    continue;
                }

                HashSet<string> existing = grants
                    .Where(item => item.RoleId == role.Id)
                    .Select(item => item.MenuCode)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                additions.AddRange(expected
                    .Where(code => !existing.Contains(code))
                    .Select(code => new RoleMenuEntity { RoleId = role.Id, MenuCode = code }));
            }

            if (additions.Count > 0)
            {
                this._db.Insertable(additions).ExecuteCommand();
            }

            this.Log?.Invoke($"数据库已升级到 schema v16：为内置角色补授字典/参数菜单 {additions.Count} 条。");
        }
        catch (Exception ex)
        {
            this.Warning = "schema v16 字典/参数菜单授权初始化失败：" + ex.Message;
            this.Log?.Invoke(this.Warning);
        }
    }

    /// <summary>
    /// v21：审批规则新增作用域（global/agent/session）、过期时间与创建人；后台任务表上线。
    /// CodeFirst 自动加列，历史规则的作用域需要显式回填为 global（否则按空值参与作用域匹配会被忽略）。
    /// </summary>
    private void BackfillVersion21()
    {
        try
        {
            if (this._db.DbMaintenance.IsAnyTable("ah_approval_rules", false))
            {
                int updated = this._db.Updateable<ApprovalRuleEntity>()
                    .SetColumns(row => new ApprovalRuleEntity { ScopeKind = "global" })
                    .Where(row => row.ScopeKind == null || row.ScopeKind == string.Empty)
                    .ExecuteCommand();
                if (updated > 0)
                {
                    this.Log?.Invoke($"schema v21：{updated} 条历史审批规则回填作用域为 global（永久生效，可按需撤销）。");
                }
            }

            this.Log?.Invoke("数据库已升级到 schema v21：审批规则作用域/过期时间与后台任务持久化表已就绪。");
        }
        catch (Exception ex)
        {
            this.Warning = "schema v21 审批规则作用域回填失败：" + ex.Message;
            this.Log?.Invoke(this.Warning);
        }
    }

    /// <summary>
    /// v27：历史会话里由团队子运行创建的会话（payload 含 team_run_id）回填为内部会话。
    /// 只按 payload 幂等匹配，不猜测标题，避免误伤普通会话；重复执行无副作用。
    /// </summary>
    private void BackfillVersion27()
    {
        try
        {
            if (this._db.DbMaintenance.IsAnyTable("ah_sessions", false))
            {
                int updated = this._db.Updateable<SessionEntity>()
                    .SetColumns(row => new SessionEntity { IsInternal = true })
                    .Where(row => !row.IsInternal && row.PayloadJson.Contains("\"team_run_id\""))
                    .ExecuteCommand();
                if (updated > 0)
                {
                    this.Log?.Invoke($"schema v27：{updated} 个团队子会话回填为内部会话（普通列表默认隐藏）。");
                }
            }

            this.Log?.Invoke("数据库已升级到 schema v27：会话支持内部标记，团队子会话不再进入普通会话列表。");
        }
        catch (Exception ex)
        {
            this.Warning = "schema v27 团队子会话回填失败：" + ex.Message;
            this.Log?.Invoke(this.Warning);
        }
    }

    /// <summary>轻量探活：只执行 SELECT 1，失败/超时返回 false，供 readiness 与运维脚本使用。</summary>
    public async Task<bool> PingAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            object? value = await this._db.Ado.GetScalarAsync("SELECT 1", new { }, timeout.Token)
                .ConfigureAwait(false);
            return value is not null and not DBNull;
        }
        catch
        {
            return false;
        }
    }

    public async Task<DatabaseStatus> GetStatusAsync()
    {
        var tables = new List<DatabaseTableStatus>
        {
            new("ah_agents", "智能体", await this._db.Queryable<AgentConfigEntity>().CountAsync()),
            new("ah_models", "模型档案", await this._db.Queryable<ModelConfigEntity>().CountAsync()),
            new("ah_tools", "工具", await this._db.Queryable<ToolConfigEntity>().CountAsync()),
            new("ah_mcp_servers", "MCP 服务器", await this._db.Queryable<McpServerConfigEntity>().CountAsync()),
            new("ah_skills", "技能", await this._db.Queryable<SkillConfigEntity>().CountAsync()),
            new("ah_sessions", "会话", await this._db.Queryable<SessionEntity>().CountAsync()),
            new("ah_session_events", "会话事件", await this._db.Queryable<SessionEventEntity>().CountAsync()),
            new("ah_session_snapshots", "会话快照", await this._db.Queryable<SessionSnapshotEntity>().CountAsync()),
            new("ah_approval_rules", "审批规则", await this._db.Queryable<ApprovalRuleEntity>().CountAsync()),
            new("ah_users", "用户", await this._db.Queryable<UserEntity>().CountAsync()),
            new("ah_roles", "角色", await this._db.Queryable<RoleEntity>().CountAsync()),
            new("ah_menus", "菜单", await this._db.Queryable<MenuEntity>().CountAsync()),
            new("ah_role_menus", "角色菜单", await this._db.Queryable<RoleMenuEntity>().CountAsync()),
            new("ah_user_menus", "用户级授权", await this._db.Queryable<UserMenuEntity>().CountAsync()),
            new("ah_role_parents", "角色继承", await this._db.Queryable<RoleParentEntity>().CountAsync()),
            new("ah_auth_sessions", "登录会话", await this._db.Queryable<AuthSessionEntity>().CountAsync()),
            new("ah_auth_audit", "安全审计", await this._db.Queryable<AuthAuditEntity>().CountAsync()),
            new("ah_password_history", "密码历史", await this._db.Queryable<PasswordHistoryEntity>().CountAsync()),
            new("ah_error_logs", "异常日志", await this._db.Queryable<ErrorLogEntity>().CountAsync()),
            new("ah_operation_logs", "操作日志", await this._db.Queryable<OperationLogEntity>().CountAsync()),
            new("ah_notifications", "公告与告警", await this._db.Queryable<NotificationEntity>().CountAsync()),
            new("ah_notification_reads", "通知已读", await this._db.Queryable<NotificationReadEntity>().CountAsync()),
            new("ah_meta", "元数据", await this._db.Queryable<MetaEntity>().CountAsync()),
        };

        return new DatabaseStatus(
            true,
            this.Provider,
            this.ConnectionDisplay,
            this.IsSqlite,
            this.SqlitePath,
            this._autoMigrate,
            SchemaVersion,
            tables,
            this.Warning);
    }

    /// <summary>在一个事务里执行；异常自动回滚。</summary>
    public async Task<T> InTransactionAsync<T>(Func<Task<T>> action)
    {
        await this._db.Ado.BeginTranAsync().ConfigureAwait(false);
        try
        {
            T result = await action().ConfigureAwait(false);
            await this._db.Ado.CommitTranAsync().ConfigureAwait(false);
            return result;
        }
        catch
        {
            await this._db.Ado.RollbackTranAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<string?> GetMetaAsync(string key)
    {
        MetaEntity? row = await this._db.Queryable<MetaEntity>()
            .Where(m => m.Key == key)
            .FirstAsync()
            .ConfigureAwait(false);
        return row?.Value;
    }

    public void SetMeta(string key, string? value)
    {
        MetaEntity entity = new() { Key = key, Value = value, UpdatedAt = DateTime.UtcNow };
        // 先 UPDATE 再 INSERT：多实例同时启动时避免 check-then-insert 的唯一键竞争。
        int updated = this._db.Updateable(entity).ExecuteCommand();
        if (updated > 0)
        {
            return;
        }

        try
        {
            this._db.Insertable(entity).ExecuteCommand();
        }
        catch (Exception)
        {
            // 另一实例已插入同一 key：退化为更新，保持最后写入值。
            this._db.Updateable(entity).ExecuteCommand();
        }
    }

    public async Task<bool> HasMarkerAsync(string key)
        => await this.GetMetaAsync(key).ConfigureAwait(false) is not null;

    public async Task SetMarkerAsync(string key)
    {
        this.SetMeta(key, DateTime.UtcNow.ToString("O"));
        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <summary>事务自检：先插入后回滚，再插入后提交，验证事务边界真实生效。</summary>
    public async Task<TransactionProbeResult> RunTransactionProbeAsync()
    {
        string rollbackKey = "__probe_rollback__" + Guid.NewGuid().ToString("N")[..8];
        string commitKey = "__probe_commit__" + Guid.NewGuid().ToString("N")[..8];

        await this._db.Ado.BeginTranAsync().ConfigureAwait(false);
        try
        {
            await this._db.Insertable(new MetaEntity { Key = rollbackKey, Value = "x", UpdatedAt = DateTime.UtcNow })
                .ExecuteCommandAsync().ConfigureAwait(false);
            throw new InvalidOperationException("probe rollback");
        }
        catch (InvalidOperationException)
        {
            await this._db.Ado.RollbackTranAsync().ConfigureAwait(false);
        }

        bool rollbackRow = await this._db.Queryable<MetaEntity>().AnyAsync(m => m.Key == rollbackKey).ConfigureAwait(false);

        await this._db.Insertable(new MetaEntity { Key = commitKey, Value = "y", UpdatedAt = DateTime.UtcNow })
            .ExecuteCommandAsync().ConfigureAwait(false);
        bool commitRow = await this._db.Queryable<MetaEntity>().AnyAsync(m => m.Key == commitKey).ConfigureAwait(false);

        if (commitRow)
        {
            await this._db.Deleteable<MetaEntity>().Where(m => m.Key == commitKey).ExecuteCommandAsync().ConfigureAwait(false);
        }

        return new TransactionProbeResult(
            RolledBack: !rollbackRow,
            Committed: commitRow,
            RowsAfterRollback: rollbackRow ? 1 : 0,
            RowsAfterCommit: commitRow ? 1 : 0,
            Error: null);
    }

    public void Dispose()
    {
        if (this._disposed)
        {
            return;
        }

        this._disposed = true;
        this._db.Dispose();
    }

    private static (DbType DbType, string ConnectionString, string Provider, string? SqlitePath) Resolve(
        DatabaseOptions options,
        string baseDirectory)
    {
        string provider = (options.Provider ?? "sqlite").Trim().ToLowerInvariant();
        switch (provider)
        {
            case "sqlite" or "sqlite3":
            {
                string connection = ResolveSqlite(options.ConnectionString, baseDirectory, out string path);
                return (DbType.Sqlite, connection, "sqlite", path);
            }

            case "mysql" or "mariadb":
                return (DbType.MySql, options.ConnectionString, "mysql", null);

            case "postgresql" or "postgres" or "pgsql" or "npgsql":
                return (DbType.PostgreSQL, options.ConnectionString, "postgresql", null);

            case "sqlserver" or "mssql":
                return (DbType.SqlServer, options.ConnectionString, "sqlserver", null);

            case "oracle":
                return (DbType.Oracle, options.ConnectionString, "oracle", null);

            default:
                throw new InvalidOperationException(
                    $"不支持的数据库类型 '{options.Provider}'；可选 sqlite / mysql / postgresql / sqlserver / oracle。");
        }
    }

    /// <summary>SQLite 相对路径以仓库根为基准，并自动创建目录。</summary>
    private static string ResolveSqlite(string connectionString, string baseDirectory, out string absolutePath)
    {
        absolutePath = string.Empty;
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("SQLite 连接串为空（示例：Data Source=.harness/harness.db）。");
        }

        string[] segments = connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries);
        var rebuilt = new List<string>();
        bool found = false;
        bool hasTimeout = segments.Any(segment =>
            segment.TrimStart().StartsWith("Default Timeout", StringComparison.OrdinalIgnoreCase) ||
            segment.TrimStart().StartsWith("Command Timeout", StringComparison.OrdinalIgnoreCase));

        foreach (string segment in segments)
        {
            int index = segment.IndexOf('=');
            if (index <= 0)
            {
                rebuilt.Add(segment);
                continue;
            }

            string key = segment[..index].Trim();
            string value = segment[(index + 1)..].Trim().Trim('"', '\'');
            bool isDataSource = key.Equals("Data Source", StringComparison.OrdinalIgnoreCase) ||
                                key.Equals("DataSource", StringComparison.OrdinalIgnoreCase) ||
                                key.Equals("Filename", StringComparison.OrdinalIgnoreCase) ||
                                key.Equals("FileName", StringComparison.OrdinalIgnoreCase);

            if (!isDataSource)
            {
                rebuilt.Add(segment);
                continue;
            }

            found = true;
            absolutePath = Path.IsPathRooted(value)
                ? Path.GetFullPath(value)
                : Path.GetFullPath(Path.Combine(baseDirectory, value));
            string? directory = Path.GetDirectoryName(absolutePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            rebuilt.Add($"{key}={absolutePath}");
        }

        if (!found)
        {
            absolutePath = Path.GetFullPath(Path.Combine(baseDirectory, ".harness", "harness.db"));
            Directory.CreateDirectory(Path.GetDirectoryName(absolutePath)!);
            rebuilt.Add("Data Source=" + absolutePath);
        }

        // Microsoft.Data.Sqlite 的 Default Timeout 会设置每个连接的 busy_timeout，
        // 让多进程写冲突等待而不是立刻抛 "database is locked"（PRAGMA 只作用于单连接）。
        if (!hasTimeout)
        {
            rebuilt.Add("Default Timeout=30");
        }

        return string.Join(';', rebuilt) + ";";
    }

    /// <summary>脱敏连接串中的密码，供日志与诊断配置使用。</summary>
    public static string MaskConnectionString(string connectionString)
        => PasswordPattern.Replace(connectionString, m => m.Groups[1].Value + "=***");
}
