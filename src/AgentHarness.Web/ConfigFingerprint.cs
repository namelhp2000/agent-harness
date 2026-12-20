using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentHarness.Core.Agent;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Skills;
using AgentHarness.Hosting;

namespace AgentHarness.Web;

/// <summary>
/// 配置装配指纹：决定“配置保存后哪些档案必须重建运行时”。
/// - Global：除 agents / defaultAgent 外的全部配置（模型、工具、技能全局配置、提供器、审批等）；
/// - Profile：解析后的档案参数 + 该档案技能目录内容签名 + 全局指纹。
/// 任何一步无法序列化时返回空串，调用方按“一律重建”处理，宁可慢也不复用错误运行时。
/// </summary>
internal static class ConfigFingerprint
{
    /// <summary>全局部分指纹；空串表示无法判定。</summary>
    internal static string Global(HarnessConfig config, Core.Diagnostics.IHarnessLogger? logger = null)
    {
        try
        {
            if (JsonSerializer.SerializeToNode(config) is not JsonObject root)
            {
                return string.Empty;
            }

            // defaultAgent 只影响“默认选中哪个档案”，不改变各档案能力；单独变化不需要重建运行时。
            // agent 是全局档案基线：其有效值已合并进每个 ResolvedProfile.Agent（下面按档案序列化），
            // 放进全局会退化成“改任意一个档案就重建全部档案”，失去精确失效的意义。
            RemoveProperty(root, "agents");
            RemoveProperty(root, "agent");
            RemoveProperty(root, "defaultAgent");
            string hash = Hash(root.ToJsonString());
            logger?.Debug("runtime", $"配置全局指纹 {hash[..12]}");
            return hash;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            return string.Empty;
        }
    }

    /// <summary>单个档案的能力指纹；依赖技能目录内容签名，技能文件变化会自动失效。</summary>
    internal static string Profile(
        ResolvedProfile profile,
        HarnessOptions options,
        string globalFingerprint,
        Dictionary<string, string> signatureCache,
        Core.Diagnostics.IHarnessLogger? logger = null)
    {
        if (string.IsNullOrEmpty(globalFingerprint))
        {
            return string.Empty;
        }

        try
        {
            var skillSignatureList = new List<string>();
            foreach (string root in SkillRoots(options).OrderBy(item => item, StringComparer.Ordinal))
            {
                if (!signatureCache.TryGetValue(root, out string? signature))
                {
                    signature = SkillScanCache.Signature(root);
                    signatureCache[root] = signature;
                }

                logger?.Debug("runtime", $"技能目录签名 {root}={signature}");
                skillSignatureList.Add(root + "=" + signature);
            }

            string payload = JsonSerializer.Serialize(new
            {
                global = globalFingerprint,
                profile.Id,
                profile.Name,
                profile.Description,
                profile.Agent,
                profile.ModelSettings,
                profile.Model,
                mcp = profile.McpServers
                    .Where(server => server.Enabled)
                    .Select(server => new
                    {
                        server.Name,
                        server.Transport,
                        server.Command,
                        server.Args,
                        server.Env,
                        server.Url,
                        server.Headers,
                        server.ToolAllow,
                        server.ToolDeny,
                        server.ExposeResourcesAsTools,
                        server.ExposePromptsAsTools,
                        server.RequireApproval,
                        server.MaxOutputChars,
                    })
                    .ToList(),
                profile.SkillPaths,
                skillSignatures = skillSignatureList,
                flags = new
                {
                    profile.EnableCompaction,
                    profile.CompactionStrategy,
                    profile.MinRetainedMessages,
                    profile.CheckpointEachStep,
                    profile.EnableMessageInjection,
                    profile.ShowReasoning,
                    profile.SupportsVision,
                },
                profile.LoopAgent,
                backgroundAgents = options.EnableBackgroundAgents
                    ? string.Join(",", options.BackgroundAgentOptions.AllowedAgents)
                    : string.Empty,
            });
            return Hash(payload);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            return string.Empty;
        }
    }

    /// <summary>该档案实际使用的技能目录（含默认目录与显式目录来源）。</summary>
    private static IEnumerable<string> SkillRoots(HarnessOptions options)
    {
        IEnumerable<string> roots = options.SkillPaths.Count > 0
            ? options.SkillPaths
            : [Path.Combine(options.WorkspaceRoot, "skills"), "skills"];

        var all = new List<string>(roots);
        all.AddRange(options.SkillSources
            .Where(source => string.Equals(source.Type, "directory", StringComparison.OrdinalIgnoreCase) &&
                             !string.IsNullOrWhiteSpace(source.Root))
            .Select(source => source.Root));
        return all;
    }

    private static string Hash(string payload)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));

    /// <summary>按属性名忽略大小写移除（配置序列化默认用 PascalCase，写死小写会漏删）。</summary>
    private static void RemoveProperty(JsonObject root, string name)
    {
        foreach (string key in root.Select(pair => pair.Key)
                     .Where(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                     .ToList())
        {
            root.Remove(key);
        }
    }
}
