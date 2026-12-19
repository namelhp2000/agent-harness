using System.Text.Json;
using System.Text.RegularExpressions;
using AgentHarness.Core.Mcp;
using AgentHarness.Data;
using AgentHarness.Hosting;
using AgentHarness.Hosting.Seed;

namespace AgentHarness.Web;

/// <summary>
/// 配置管理 API（/api/admin/*）：智能体、工具、MCP、技能四类实体的增删改查。
/// 职责边界：
/// - 本层只做校验、DTO 映射与数据库写入；
/// - 配置注入与运行时重建交给 Hosting 的 DatabaseConfigStore 与 WebHostState；
/// - 前端只通过这里读写配置，不直接接触数据库。
/// </summary>
public static partial class AdminApi
{
    private static readonly Regex IdPattern = new("^[A-Za-z0-9_-]{1,64}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex NamePattern = new("^[A-Za-z0-9_][A-Za-z0-9_.*-]{0,127}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly HashSet<string> ModuleNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "file", "shell", "http", "time", "todo",
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static void MapAdminApi(this WebApplication app, WebHostState state)
    {
        MapAgents(app, state);
        MapTools(app, state);
        MapMcp(app, state);
        MapSkills(app, state);
        MapDatabase(app, state);
        MapSandbox(app, state);
        MapSessionEvents(app, state);

        ModelAdminApi.Map(app, state);
    }

}
