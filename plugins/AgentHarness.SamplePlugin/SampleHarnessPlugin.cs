using System.Text;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Skills;
using AgentHarness.Hosting;

namespace AgentHarness.SamplePlugin;

/// <summary>
/// 示例插件：演示插件程序集如何注册类技能。
/// 插件加载器会自动发现 <see cref="IAgentClassSkill"/>（无需显式注册），
/// 这里额外用 <see cref="HarnessPluginContext.RegisterClassSkill"/> 展示“接口 + 注册”用法。
/// </summary>
public sealed class SampleHarnessPlugin : IHarnessPlugin
{
    public string Name => "sample-plugin";

    public string Description => "示例插件：注册 C# 类技能 release-notes";

    public string Version => "1.0.0";

    public void Configure(HarnessPluginContext context)
    {
        context.RegisterClassSkill(new ReleaseNotesSkill(), overwrite: true);
        context.Logger.Info("plugin", "示例插件已注册类技能 release-notes。");
    }
}

/// <summary>
/// 用 C# 类定义的技能：正文、资源与脚本都由代码提供，不需要 SKILL.md 目录。
/// 配置开启 <c>skills.sources</c> 中 type=class 后即可被智能体发现。
/// </summary>
[AgentSkill(
    Name = "release-notes",
    Description = "生成发布说明：按“变更 / 影响 / 验证”组织内容，并可读取模板与运行校验脚本。")]
public sealed class ReleaseNotesSkill : IAgentClassSkill
{
    public string Name => "release-notes";

    public string Description => "生成发布说明：按“变更 / 影响 / 验证”组织内容。";

    public string Body => """
        # 发布说明（Release Notes）

        输出结构固定为：
        1. **变更**：按功能 / 修复 / 破坏性变更分组；
        2. **影响**：受影响模块、配置项与升级步骤；
        3. **验证**：给出可复现的验证命令或步骤。

        需要模板时读取 `references/template.md`；需要自检时运行 `scripts/check.sh`。
        """;

    public IReadOnlyList<string> Resources => ["references/template.md"];

    public IReadOnlyList<string> Scripts => ["scripts/check.sh"];

    public Task<string> ReadResourceAsync(string path, CancellationToken cancellationToken = default)
    {
        string content = path switch
        {
            "references/template.md" => """
                # vX.Y.Z

                ## 变更
                - 新增：
                - 修复：

                ## 影响
                - 模块：
                - 升级步骤：

                ## 验证
                - 命令：
                """,
            "scripts/check.sh" => "#!/usr/bin/env bash\necho \"release notes check ok\"\n",
            _ => throw new FileNotFoundException($"类技能 release-notes 中不存在资源 '{path}'。"),
        };

        return Task.FromResult(content);
    }

    public Task<string> RunScriptAsync(string script, string arguments, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(script, "scripts/check.sh", StringComparison.OrdinalIgnoreCase))
        {
            throw new FileNotFoundException($"类技能 release-notes 中不存在脚本 '{script}'。");
        }

        var output = new StringBuilder();
        output.AppendLine("类技能脚本已执行：release-notes/scripts/check.sh");
        output.AppendLine($"参数：{(string.IsNullOrWhiteSpace(arguments) ? "(none)" : arguments)}");
        output.AppendLine("检查结果：标题 / 变更 / 影响 / 验证 四个段落齐全。");
        return Task.FromResult(output.ToString().TrimEnd());
    }
}
