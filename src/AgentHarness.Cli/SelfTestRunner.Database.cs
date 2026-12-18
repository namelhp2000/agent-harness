using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SqlSugar;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Cli.ConsoleUi;
using AgentHarness.Core.Agent;
using AgentHarness.Core.ChatClients;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Mcp;
using AgentHarness.Core.Providers;
using AgentHarness.Core.Sessions;
using AgentHarness.Core.Skills;
using AgentHarness.Core.Tools;
using AgentHarness.Data;
using AgentHarness.Hosting;
using AgentHarness.Hosting.Logging;
using AgentHarness.Hosting.Seed;
using AgentHarness.Hosting.Security;

namespace AgentHarness.Cli;

internal static partial class SelfTestRunner
{
    private static async Task TestDatabaseAsync(string workRoot, string repoRoot)
    {
        string directory = Path.Combine(workRoot, "db-config");
        Directory.CreateDirectory(directory);
        var options = new DatabaseOptions
        {
            Enabled = true,
            Provider = "sqlite",
            ConnectionString = "Data Source=config-test.db",
            AutoMigrate = true,
            SeedFromConfig = true,
        };

        using HarnessDatabase database = HarnessDatabase.Create(options, directory);
        database.Initialize();

        var agents = new AgentConfigRepository(database);
        var tools = new ToolConfigRepository(database);

        var agent = new AgentConfigEntity
        {
            Id = "db-test",
            Name = "数据库测试",
            Model = "default",
            Mode = "execute",
            ToolsJson = "{}",
            SkillsJson = "{}",
            McpServersJson = "[]",
        };
        await agents.InsertAsync(agent);
        Assert(await agents.ExistsAsync("db-test"), "插入智能体后应能查询到");
        agent.Name = "数据库测试（已改名）";
        await agents.UpdateAsync(agent);
        Assert((await agents.FindAsync("db-test"))?.Name == "数据库测试（已改名）", "更新智能体应生效");

        await tools.InsertAsync(new ToolConfigEntity
        {
            Name = "db-tool",
            Kind = "tool",
            Category = "general",
            Enabled = false,
            SettingsJson = "{}",
        });
        Assert((await tools.FindAsync("db-tool"))?.Enabled == false, "插入工具开关应可读取");

        TransactionProbeResult probe = await database.RunTransactionProbeAsync();
        Assert(probe.RolledBack, "事务回滚后不应留下数据");
        Assert(probe.Committed, "事务提交后应能读到数据");

        HarnessConfig source = ConfigLoader.Load(null, repoRoot, validate: false);
        source.Tools.EnableShellTool = true;
        source.Tools.Shell.Enabled = true;
        await DatabaseConfigStore.SeedAsync(database, source, repoRoot);
        Assert(await agents.CountAsync() >= 4, "seed 应写入默认与命名智能体");

        ToolConfigEntity? shell = await tools.FindAsync("shell");
        Assert(shell is not null, "seed 应写入 shell 模块");
        shell!.Enabled = false;
        await tools.UpdateAsync(shell);

        HarnessConfig target = ConfigLoader.Load(null, repoRoot, validate: false);
        target.Tools.EnableShellTool = true;
        await DatabaseConfigStore.ApplyAsync(database, target, repoRoot);
        Assert(!target.Tools.Shell.Enabled && !target.Tools.EnableShellTool, "数据库中的工具开关应覆盖 appsettings");
        Assert(target.Agents.Count >= 4, "数据库中的智能体应覆盖 appsettings");

        await agents.DeleteAsync("db-test");
        Assert(!await agents.ExistsAsync("db-test"), "删除智能体后不应再查询到");
    }

    /// <summary>
    /// SQL Server 映射静态审计（无实例时兜底）：
    /// TEXT 列不能有默认值/不能进索引；唯一索引宽度不超过 900 字节；保留字由 SqlSugar 统一引用。
    /// </summary>
    private static Task TestSqlServerMappingAsync()
    {
        Type[] entities =
        [
            typeof(AgentConfigEntity), typeof(ToolConfigEntity), typeof(McpServerConfigEntity),
            typeof(SkillConfigEntity), typeof(ModelConfigEntity), typeof(SessionEntity),
            typeof(ApprovalRuleEntity), typeof(MetaEntity), typeof(UserEntity), typeof(RoleEntity),
            typeof(UserRoleEntity), typeof(RolePermissionEntity), typeof(MenuEntity),
            typeof(RoleMenuEntity), typeof(UserMenuEntity), typeof(RoleParentEntity),
            typeof(AuthSessionEntity), typeof(AuthAuditEntity), typeof(PasswordHistoryEntity),
            typeof(ErrorLogEntity), typeof(OperationLogEntity),
            typeof(DictTypeEntity), typeof(DictItemEntity), typeof(SystemParameterEntity),
        ];

        foreach (Type type in entities)
        {
            SugarTable table = type.GetCustomAttribute<SugarTable>()
                ?? throw new InvalidOperationException($"{type.Name} 缺少 SugarTable。");
            Assert(table.TableName.StartsWith("ah_", StringComparison.Ordinal), $"{type.Name} 表名不规范。");
            Assert(!string.IsNullOrWhiteSpace(table.TableDescription), $"{table.TableName} 缺少表描述。");

            PropertyInfo[] properties = type.GetProperties();
            SugarIndexAttribute[] indexes = type.GetCustomAttributes<SugarIndexAttribute>().ToArray();
            foreach (PropertyInfo property in properties)
            {
                SugarColumn? column = property.GetCustomAttribute<SugarColumn>();
                if (column is null)
                {
                    continue;
                }

                Assert(!string.IsNullOrWhiteSpace(column.ColumnDescription),
                    $"{table.TableName}.{property.Name} 缺少字段描述。");
                Assert(!column.ColumnName.Contains(']'), $"{table.TableName}.{column.ColumnName} 非法列名。");

                bool isText = string.Equals(column.ColumnDataType, "TEXT", StringComparison.OrdinalIgnoreCase);
                if (!isText)
                {
                    continue;
                }

                Assert(string.IsNullOrEmpty(column.DefaultValue),
                    $"{table.TableName}.{column.ColumnName} 为 TEXT，不能声明数据库默认值（SQL Server 不允许）。");
                foreach (SugarIndexAttribute index in indexes)
                {
                    Assert(!index.IndexFields.Keys.Contains(property.Name, StringComparer.OrdinalIgnoreCase),
                        $"{table.TableName}.{column.ColumnName} 为 TEXT，不能进入索引 {index.IndexName}。");
                }
            }

            foreach (SugarIndexAttribute index in indexes.Where(item => item.IsUnique))
            {
                int bytes = 0;
                foreach (string field in index.IndexFields.Keys)
                {
                    PropertyInfo property = type.GetProperty(field)
                        ?? throw new InvalidOperationException($"{table.TableName} 索引 {index.IndexName} 引用未知字段 {field}。");
                    SugarColumn column = property.GetCustomAttribute<SugarColumn>()
                        ?? throw new InvalidOperationException($"{table.TableName}.{field} 缺少 SugarColumn。");
                    int length = column.Length > 0 ? column.Length : 255;
                    bytes += column.ColumnDataType?.Equals("TEXT", StringComparison.OrdinalIgnoreCase) == true
                        ? 0
                        : length * 2;
                }

                Assert(bytes <= 900,
                    $"{table.TableName} 唯一索引 {index.IndexName} 宽度 {bytes} 字节超过 SQL Server 900 字节限制。");
            }
        }

        SugarColumn stack = typeof(ErrorLogEntity).GetProperty(nameof(ErrorLogEntity.StackTrace))!
            .GetCustomAttribute<SugarColumn>()!;
        Assert(string.Equals(stack.ColumnDataType, "TEXT", StringComparison.OrdinalIgnoreCase),
            "异常堆栈必须使用大文本类型，避免 SQL Server 8060 字节行限制。");
        SugarColumn payload = typeof(SessionEntity).GetProperty(nameof(SessionEntity.PayloadJson))!
            .GetCustomAttribute<SugarColumn>()!;
        Assert(string.IsNullOrEmpty(payload.DefaultValue),
            "PayloadJson 为 TEXT，不能声明数据库默认值。");
        return Task.CompletedTask;
    }

    /// <summary>
    /// SQL Server DDL 静态审计（无实例）：
    /// 默认值只能包一层引号、表名必须是 ah_* 复数形式、描述不能含未转义单引号。
    /// </summary>
    private static Task TestSqlServerDdlAsync()
    {
        Type[] entities =
        [
            typeof(AgentConfigEntity), typeof(ToolConfigEntity), typeof(McpServerConfigEntity),
            typeof(SkillConfigEntity), typeof(ModelConfigEntity), typeof(SessionEntity),
            typeof(ApprovalRuleEntity), typeof(MetaEntity), typeof(UserEntity), typeof(RoleEntity),
            typeof(UserRoleEntity), typeof(RolePermissionEntity), typeof(MenuEntity),
            typeof(RoleMenuEntity), typeof(UserMenuEntity), typeof(RoleParentEntity),
            typeof(AuthSessionEntity), typeof(AuthAuditEntity), typeof(PasswordHistoryEntity),
            typeof(ErrorLogEntity), typeof(OperationLogEntity),
            typeof(DictTypeEntity), typeof(DictItemEntity), typeof(SystemParameterEntity),
        ];

        var database = new SqlSugarClient(new ConnectionConfig
        {
            DbType = DbType.SqlServer,
            ConnectionString = "Server=localhost;Database=harness-ddl;User Id=sa;Password=NotUsed!123;TrustServerCertificate=True;Connect Timeout=2",
            IsAutoCloseConnection = true,
            InitKeyType = InitKeyType.Attribute,
            ConfigureExternalServices = new ConfigureExternalServices
            {
                EntityService = (_, column) => HarnessDatabase.NormalizeSqlServerColumnDefault(column),
            },
            MoreSettings = new ConnMoreSettings { SqlServerCodeFirstNvarchar = true },
        });

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        MethodInfo toDbColumn = typeof(CodeFirstProvider)
            .GetMethod("EntityColumnToDbColumn", flags)
            ?? throw new InvalidOperationException("SqlSugar 缺少 EntityColumnToDbColumn。");
        MethodInfo getCreateSql = typeof(DbMaintenanceProvider)
            .GetMethod("GetCreateTableSql", flags)
            ?? throw new InvalidOperationException("SqlSugar 缺少 GetCreateTableSql。");

        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Type type in entities)
        {
            EntityInfo info = database.EntityMaintenance.GetEntityInfoNoCache(type);
            tables.Add(info.DbTableName);
            Assert(!string.IsNullOrWhiteSpace(info.TableDescription), $"{info.DbTableName} 缺少表描述。");
            Assert(!info.TableDescription.Contains('\''), $"{info.DbTableName} 表描述不能含未转义单引号。");

            var columns = new List<DbColumnInfo>();
            foreach (EntityColumnInfo column in info.Columns.Where(item => !item.IsIgnore)
                         .OrderBy(item => item.CreateTableFieldSort))
            {
                columns.Add((DbColumnInfo)toDbColumn.Invoke(database.CodeFirst, [info, info.DbTableName, column])!);
            }

            string create = (string)getCreateSql.Invoke(database.DbMaintenance, [info.DbTableName, columns])!;
            Assert(create.StartsWith($"CREATE TABLE [{info.DbTableName}]", StringComparison.Ordinal),
                $"{info.DbTableName} 的建表语句对象名不正确：{create.Split('\n')[0]}");
            Assert(!create.Contains("CONSTRAINT TABLE", StringComparison.OrdinalIgnoreCase),
                $"{info.DbTableName} 出现非法约束名 TABLE。");

            foreach (EntityColumnInfo column in info.Columns.Where(item => !item.IsIgnore))
            {
                Assert(!string.IsNullOrWhiteSpace(column.ColumnDescription),
                    $"{info.DbTableName}.{column.DbColumnName} 缺少字段描述。");
                Assert(!column.ColumnDescription.Contains('\''),
                    $"{info.DbTableName}.{column.DbColumnName} 描述不能含未转义单引号。");

                string? defaultValue = column.DefaultValue;
                bool hasDefault = !string.IsNullOrEmpty(defaultValue) ||
                                  (defaultValue == "" && column.UnderType == typeof(string));
                if (!hasDefault)
                {
                    continue;
                }

                string value = defaultValue ?? "";
                if (value == "''")
                {
                    value = "";
                }

                Assert(!(value.Length >= 2 && value[0] == '\'' && value[^1] == '\''),
                    $"{info.DbTableName}.{column.DbColumnName} 默认值仍带引号：{value}");
                string sql = $"alter table [{info.DbTableName}] ADD DEFAULT '{value}' FOR [{column.DbColumnName}]";
                Assert(!(value.Length > 0 && sql.Contains("DEFAULT ''", StringComparison.Ordinal)),
                    $"{info.DbTableName}.{column.DbColumnName} 生成了双层引号默认值：{sql}");
            }
        }

        Assert(tables.Contains("ah_menus"), "菜单表名应为 ah_menus。");
        Assert(!tables.Contains("ah_menu"), "不应存在单数表名 ah_menu。");

        var quoted = new EntityColumnInfo { DefaultValue = "'default'" };
        HarnessDatabase.NormalizeSqlServerColumnDefault(quoted);
        Assert(quoted.DefaultValue == "default", "SQL Server 默认值应剥掉一层引号。");
        var empty = new EntityColumnInfo { DefaultValue = "''" };
        HarnessDatabase.NormalizeSqlServerColumnDefault(empty);
        Assert(empty.DefaultValue == "", "空字符串默认值应归一化为空串。");
        var numeric = new EntityColumnInfo { DefaultValue = "0" };
        HarnessDatabase.NormalizeSqlServerColumnDefault(numeric);
        Assert(numeric.DefaultValue == "0", "数字默认值不应被改写。");
        return Task.CompletedTask;
    }

}
