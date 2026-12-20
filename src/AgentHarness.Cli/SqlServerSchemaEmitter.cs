using System.Reflection;
using System.Text;
using AgentHarness.Data;
using SqlSugar;

namespace AgentHarness.Cli;

/// <summary>
/// 从当前实体注解生成 SQL Server 静态 DDL 快照（不连接数据库）：
/// 表/列/主键/默认值来自 SqlSugar CodeFirst 模板，描述与索引来自实体注解。
/// 用法：AgentHarness.Cli --emit-sqlserver-schema docs/sqlserver-schema.sql
/// </summary>
internal static class SqlServerSchemaEmitter
{
    public static int Emit(string repoRoot, string outputPath)
    {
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

        Type[] entities = typeof(AgentConfigEntity).Assembly.GetTypes()
            .Where(type => type.IsClass && !type.IsAbstract &&
                           type.GetCustomAttribute<SugarTable>() is not null)
            .OrderBy(type => type.GetCustomAttribute<SugarTable>()!.TableName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var output = new StringBuilder();
        output.AppendLine("-- SQL Server 建表脚本（静态快照，不连接数据库）");
        output.AppendLine("-- 由 SqlSugar 5.1.4.222 的 CodeFirst 列映射 + 当前实体注解生成；TEXT 列由应用启动后的");
        output.AppendLine("-- ApplySqlServerTextCompatibility 升级为 nvarchar(max)。");
        output.AppendLine("-- 实体、索引或默认值变更后执行：dotnet run --project src/AgentHarness.Cli -- --emit-sqlserver-schema docs/sqlserver-schema.sql");
        output.AppendLine("-- 关键校验：默认值只包一层引号；表名统一 ah_* 复数；主键约束名 PK_<table>_<column>。");
        output.AppendLine($"-- 生成时间：{DateTimeOffset.UtcNow:O}；表数：{entities.Length}");
        output.AppendLine("SET NOCOUNT ON;");
        output.AppendLine("GO");
        output.AppendLine();

        int indexCount = 0;
        foreach (Type type in entities)
        {
            EntityInfo info = database.EntityMaintenance.GetEntityInfo(type);
            var columns = new List<EntityColumnInfo>();
            var dbColumns = new List<DbColumnInfo>();
            foreach (EntityColumnInfo column in info.Columns.Where(item => !item.IsIgnore)
                         .OrderBy(item => item.CreateTableFieldSort))
            {
                columns.Add(column);
                dbColumns.Add((DbColumnInfo)toDbColumn.Invoke(database.CodeFirst, [info, info.DbTableName, column])!);
            }

            var lines = new List<string>();
            foreach ((EntityColumnInfo column, DbColumnInfo dbColumn) in columns.Zip(dbColumns))
            {
                string typeSql = NormalizeType(dbColumn);
                string nullability = dbColumn.IsNullable ? "NULL" : "NOT NULL";
                string identity = dbColumn.IsIdentity ? " IDENTITY(1,1)" : string.Empty;
                string line = $"[{dbColumn.DbColumnName}] {typeSql}{identity} {nullability}";
                if (HasDefault(dbColumn))
                {
                    line += " DEFAULT " + FormatDefault(dbColumn.DefaultValue);
                }

                lines.Add(line);
            }

            output.AppendLine($"-- {type.Name}");
            output.AppendLine($"CREATE TABLE [{info.DbTableName}](");
            output.AppendLine(string.Join(",\n", lines));
            output.AppendLine(");");

            foreach (DbColumnInfo pk in dbColumns.Where(item => item.IsPrimarykey))
            {
                output.AppendLine(
                    $"  ALTER TABLE [{info.DbTableName}] ADD CONSTRAINT [PK_{info.DbTableName}_{pk.DbColumnName}] PRIMARY KEY([{pk.DbColumnName}]);");
            }

            foreach (DbColumnInfo column in dbColumns.Where(HasDefault))
            {
                output.AppendLine(
                    $"  ALTER TABLE [{info.DbTableName}] ADD DEFAULT {FormatDefault(column.DefaultValue)} FOR [{column.DbColumnName}];");
            }

            if (!string.IsNullOrWhiteSpace(info.TableDescription))
            {
                output.AppendLine(
                    $"  EXECUTE sp_addextendedproperty N'MS_Description', N'{Escape(info.TableDescription)}', N'user', N'dbo', N'table', N'{info.DbTableName}', NULL, NULL;");
            }

            foreach (EntityColumnInfo column in columns)
            {
                if (string.IsNullOrWhiteSpace(column.ColumnDescription))
                {
                    continue;
                }

                output.AppendLine(
                    $"  EXECUTE sp_addextendedproperty N'MS_Description', N'{Escape(column.ColumnDescription)}', N'user', N'dbo', N'table', N'{info.DbTableName}', N'column', N'{column.DbColumnName}';");
            }

            foreach (string index in BuildIndexes(info, type))
            {
                indexCount++;
                output.AppendLine("  " + index);
            }

            output.AppendLine("GO");
            output.AppendLine();
        }

        Console.WriteLine($"索引：{indexCount}；描述：{output.ToString().Split("sp_addextendedproperty").Length - 1}");

        string fullPath = Path.IsPathRooted(outputPath) ? outputPath : Path.Combine(repoRoot, outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, output.ToString().TrimEnd() + Environment.NewLine);
        Console.WriteLine($"已生成 {fullPath}：{entities.Length} 张表。");
        return 0;
    }

    /// <summary>SQL Server 字符串列统一 nvarchar，避免中文受 varchar 排序规则影响。</summary>
    private static string NormalizeType(DbColumnInfo column)
    {
        string type = (column.DataType ?? string.Empty).Trim();
        if (type.Contains('(', StringComparison.Ordinal))
        {
            return type.Replace("varchar(", "nvarchar(", StringComparison.OrdinalIgnoreCase);
        }

        if (type.Equals("varchar", StringComparison.OrdinalIgnoreCase))
        {
            type = "nvarchar";
        }

        if (column.Length > 0 &&
            type is not ("TEXT" or "text") &&
            type is not ("int" or "bigint" or "smallint" or "tinyint" or "bit" or "datetime" or "datetime2" or "float" or "decimal" or "money" or "uniqueidentifier"))
        {
            return $"{type}({(column.Length == -1 ? "max" : column.Length.ToString())})";
        }

        return type;
    }

    private static bool HasDefault(DbColumnInfo column)
        => column.DefaultValue is not null;

    /// <summary>默认值只包一层引号：数字/布尔/函数原样，字符串加单引号。</summary>
    private static string FormatDefault(string? value)
    {
        string raw = value ?? string.Empty;
        if (raw.Length == 0)
        {
            return "''";
        }

        if (double.TryParse(raw, out _) ||
            raw.Equals("true", StringComparison.OrdinalIgnoreCase) ||
            raw.Equals("false", StringComparison.OrdinalIgnoreCase) ||
            raw.StartsWith("CURRENT_TIMESTAMP", StringComparison.OrdinalIgnoreCase) ||
            raw.StartsWith("getdate", StringComparison.OrdinalIgnoreCase))
        {
            return raw;
        }

        return $"'{Escape(raw)}'";
    }

    /// <summary>从 SugarIndex 特性生成 CREATE INDEX（兼容多列/唯一索引的参数顺序）。</summary>
    private static IEnumerable<string> BuildIndexes(EntityInfo info, Type entityType)
    {
        foreach (CustomAttributeData attribute in entityType.GetCustomAttributesData()
                     .Where(item => item.AttributeType.Name == "SugarIndexAttribute"))
        {
            var arguments = new List<object?>();
            foreach (CustomAttributeTypedArgument argument in attribute.ConstructorArguments)
            {
                if (argument.Value is System.Collections.IEnumerable items and not string)
                {
                    arguments.AddRange(items.Cast<CustomAttributeTypedArgument>().Select(item => item.Value));
                }
                else
                {
                    arguments.Add(argument.Value);
                }
            }

            string name = arguments.FirstOrDefault() as string ?? string.Empty;
            bool unique = arguments.Any(value => value is bool flag && flag);
            List<string> fields = arguments.Skip(1)
                .Where(value => value is string text && !string.IsNullOrWhiteSpace(text))
                .Select(value => (string)value!)
                .ToList();
            List<string> orders = arguments
                .Where(value => value?.GetType().IsEnum == true)
                .Select(value => value!.ToString() ?? "Asc")
                .ToList();
            if (string.IsNullOrWhiteSpace(name) || fields.Count == 0)
            {
                continue;
            }

            var parts = fields.Select((field, index) =>
            {
                string order = index < orders.Count ? orders[index] : "Asc";
                return $"[{field}] {(order.Contains("Desc", StringComparison.OrdinalIgnoreCase) ? "DESC" : "ASC")}";
            });
            yield return $"CREATE {(unique ? "UNIQUE " : string.Empty)}NONCLUSTERED INDEX [{name}] ON [{info.DbTableName}] ({string.Join(", ", parts)});";
        }
    }

    private static string Escape(string value) => value.Replace("'", "''");
}
