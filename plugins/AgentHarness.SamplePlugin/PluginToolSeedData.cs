using AgentHarness.Data;
using AgentHarness.Hosting.Seed;

namespace AgentHarness.SamplePlugin;

/// <summary>
/// 插件程序集内的代码种子示例：随插件分发，宿主启动时自动发现。
/// 与宿主内置代码种子共用 order/实体唯一性校验，按 demo profile 加载。
/// </summary>
[SeedData(200, Profile = SeedProfiles.Demo)]
public sealed class PluginToolSeedData : ISqlSugarEntitySeedData<ToolConfigEntity>
{
    public IEnumerable<ToolConfigEntity> HasData() =>
    [
        new()
        {
            Name = "plugin-demo-tool",
            Kind = "tool",
            Category = "general",
            Enabled = true,
            Description = "插件程序集提供的代码种子工具配置。",
            SettingsJson = "{}",
            IsSystem = true,
            UpdatedAt = DateTime.UtcNow,
        },
    ];
}
