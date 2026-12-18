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
    private static async Task TestConfigV2Async(string workRoot, IHarnessLogger logger)    {
        string directory = Path.Combine(workRoot, "cfg-v2");
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, "appsettings.json");

        await File.WriteAllTextAsync(file, """
            {
              "version": 2,
              "model": { "provider": "mock", "model": "mock-default" },
              "models": {
                "alt": { "provider": "mock", "model": "mock-alt", "description": "备用模型" }
              },
              "agent": { "name": "Base", "maxIterations": 5, "tools": { "include": [], "exclude": [] } },
              "defaultAgent": "default",
              "agents": {
                "reader": {
                  "name": "Reader",
                  "model": "alt",
                  "mode": "plan",
                  "maxToolCalls": 7,
                  "tools": { "include": ["read_file", "now"], "exclude": ["write_file"], "excludeCategories": ["shell"] }
                }
              },
              "tools": {
                "workspaceRoot": "ws",
                "file": { "enabled": true, "enableWrite": false, "enableDelete": false }
              },
              "sessions": { "store": "memory" },
              "mcpServers": []
            }
            """);

        HarnessConfig config = ConfigLoader.Load(file, directory);
        Assert(config.Version == 2, "配置版本应为 2");
        Assert(config.Models.ContainsKey("alt"), "应解析出备用模型档案");

        ResolvedProfile reader = AgentProfileResolver.Resolve(config, "reader");
        Assert(reader.Id == "reader", "应解析 reader 档案");
        Assert(reader.Agent.Name == "Reader", $"档案名称应为 Reader，实际 {reader.Agent.Name}");
        Assert(reader.Model.Model == "mock-alt", $"档案应引用 alt 模型，实际 {reader.Model.Model}");
        Assert(reader.Agent.Mode == "plan", "档案模式应为 plan");
        Assert(reader.Agent.MaxToolCalls == 7, "档案应覆盖 maxToolCalls");

        HarnessOptions options = HarnessRuntimeBuilder.BuildOptions(reader);
        Assert(!options.EnableFileWriteTools, "全局 file.enableWrite=false 应生效");
        Assert(!options.EnableFileDeleteTools, "全局 file.enableDelete=false 应生效");
        Assert(options.ToolFilter is not null, "档案工具白名单应生成过滤器");

        var fileTools = new FileSystemTools(workRoot).CreateTools();
        AITool write = fileTools.First(t => t.Name == "write_file");
        AITool read = fileTools.First(t => t.Name == "read_file");
        AITool listDir = fileTools.First(t => t.Name == "list_directory");
        Assert(!options.ToolFilter!(write), "write_file 应被档案过滤");
        Assert(options.ToolFilter!(read), "read_file 应在白名单内");
        Assert(!options.ToolFilter!(listDir), "list_directory 不在白名单内应被过滤");

        ResolvedProfile defaultProfile = AgentProfileResolver.Resolve(config, null);
        Assert(defaultProfile.Id == "default", "未指定档案时应使用 default");
        Assert(defaultProfile.Model.Model == "mock-default", "default 档案应使用根模型配置");
    }

    private static Task TestConfigValidationAsync()
    {
        var badProvider = new HarnessConfig();
        badProvider.Model.Provider = "bogus";
        badProvider.Model.BaseUrl = "not-a-url";
        ConfigValidationResult result = ConfigValidator.Validate(badProvider, Directory.GetCurrentDirectory());
        Assert(result.Errors.Any(e => e.Contains("provider", StringComparison.Ordinal)), "应报告非法 provider");
        Assert(result.Errors.Any(e => e.Contains("baseUrl", StringComparison.Ordinal)), "应报告非法 baseUrl");

        var missingModel = new HarnessConfig();
        missingModel.Agents["x"] = new AgentProfileSettings { Model = "missing" };
        ConfigValidationResult result2 = ConfigValidator.Validate(missingModel, Directory.GetCurrentDirectory());
        Assert(result2.Errors.Any(e => e.Contains("不存在的模型档案", StringComparison.Ordinal)), "应报告未知模型引用");

        var badCompaction = new HarnessConfig();
        badCompaction.Compaction.Strategy = "pipeline";
        badCompaction.Compaction.Pipeline.Add("bogus");
        badCompaction.Compaction.ContextWindowTokens = 100;
        badCompaction.Compaction.ReserveTokens = 2048;
        ConfigValidationResult result3 = ConfigValidator.Validate(badCompaction, Directory.GetCurrentDirectory());
        Assert(result3.Errors.Any(e => e.Contains("compaction.pipeline", StringComparison.Ordinal)), "应报告非法 pipeline 子策略");
        Assert(result3.Errors.Any(e => e.Contains("contextWindowTokens", StringComparison.Ordinal)), "应报告上下文窗口预算不足");

        return Task.CompletedTask;
    }

    private static Task TestConfigJsonAsync()
    {
        var config = new HarnessConfig();
        config.Agents["demo"] = new AgentProfileSettings { Name = "Demo" };
        config.Model.Provider = "mock";
        config.Database.ConnectionString = "Server=db;User Id=sa;Password=S3cret!;Database=harness";

        string json = ConfigLoader.ToJson(config);
        Assert(json.Contains("\"agents\"", StringComparison.Ordinal), "诊断 JSON 应包含 agents");
        Assert(json.Contains("\"provider\"", StringComparison.Ordinal), "诊断 JSON 应包含模型 provider");
        Assert(!json.Contains("apiKey", StringComparison.OrdinalIgnoreCase), "诊断 JSON 不应包含密钥字段");
        Assert(json.Contains("Password=***", StringComparison.Ordinal), "诊断 JSON 应脱敏连接串密码");
        Assert(!json.Contains("S3cret", StringComparison.Ordinal), "诊断 JSON 不应泄露连接串密码");
        return Task.CompletedTask;
    }

    private static Task TestConfigOverlayAsync(string repoRoot)
    {
        string? oldTitle = Environment.GetEnvironmentVariable("HARNESS_CFG__Web__Title");
        string? oldEnvironment = Environment.GetEnvironmentVariable("HARNESS_ENVIRONMENT");
        try
        {
            Environment.SetEnvironmentVariable("HARNESS_CFG__Web__Title", "环境变量覆盖标题");
            HarnessConfig envConfig = ConfigLoader.Load(null, repoRoot, validate: false);
            Assert(envConfig.Web.Title == "环境变量覆盖标题", "HARNESS_CFG__* 应覆盖 appsettings 标量");

            Environment.SetEnvironmentVariable("HARNESS_CFG__Web__Title", null);
            Environment.SetEnvironmentVariable("HARNESS_ENVIRONMENT", "Development");
            HarnessConfig devConfig = ConfigLoader.Load(null, repoRoot, validate: false);
            Assert(devConfig.Web.Title.Contains("Development", StringComparison.Ordinal),
                "appsettings.{环境}.json 应覆盖基础配置");
        }
        finally
        {
            Environment.SetEnvironmentVariable("HARNESS_CFG__Web__Title", oldTitle);
            Environment.SetEnvironmentVariable("HARNESS_ENVIRONMENT", oldEnvironment);
        }

        return Task.CompletedTask;
    }

    private static Task TestOllamaConfigAsync()
    {
        string[] names =
        [
            "HARNESS_MODEL_PROVIDER", "HARNESS_MODEL", "HARNESS_BASE_URL",
            "HARNESS_OLLAMA_MODEL", "HARNESS_OLLAMA_BASE_URL",
            "OLLAMA_MODEL", "OLLAMA_BASE_URL", "OLLAMA_HOST", "OLLAMA_API_KEY",
            "HARNESS_API_KEY", "OPENAI_API_KEY", "DEEPSEEK_API_KEY", "AZURE_OPENAI_API_KEY",
        ];
        Dictionary<string, string?> previous = names.ToDictionary(name => name, Environment.GetEnvironmentVariable);

        try
        {
            foreach (string name in names)
            {
                Environment.SetEnvironmentVariable(name, null);
            }

            var settings = new ModelSettings
            {
                Provider = "ollama",
                Model = "gpt-4o-mini",
                BaseUrl = "https://api.openai.com/v1",
            };

            ModelConnection local = ConfigLoader.ResolveModel(settings);
            Assert(local.Provider == "ollama", "provider 应归一化为 ollama");
            Assert(local.Model == "llama3.2", $"Ollama 默认模型应为 llama3.2，实际 {local.Model}");
            Assert(local.BaseUrl == "http://localhost:11434/v1", $"Ollama 默认地址错误：{local.BaseUrl}");
            Assert(!local.HasCredentials, "Ollama 默认不应要求 API Key");
            Assert(settings.BaseUrl.Contains("api.openai.com", StringComparison.Ordinal),
                "ResolveModel 不应修改调用方的配置对象");

            Environment.SetEnvironmentVariable("OLLAMA_HOST", "192.168.1.50:11434");
            ModelConnection remote = ConfigLoader.ResolveModel(new ModelSettings { Provider = "ollama" });
            Assert(remote.BaseUrl == "http://192.168.1.50:11434/v1", $"OLLAMA_HOST 解析错误：{remote.BaseUrl}");

            Environment.SetEnvironmentVariable("OLLAMA_HOST", null);
            Environment.SetEnvironmentVariable("HARNESS_OLLAMA_MODEL", "qwen2.5:7b");
            Environment.SetEnvironmentVariable("HARNESS_OLLAMA_BASE_URL", "http://127.0.0.1:11435");
            ModelConnection overridden = ConfigLoader.ResolveModel(new ModelSettings { Provider = "ollama" });
            Assert(overridden.Model == "qwen2.5:7b", $"HARNESS_OLLAMA_MODEL 未生效：{overridden.Model}");
            Assert(overridden.BaseUrl == "http://127.0.0.1:11435/v1", $"HARNESS_OLLAMA_BASE_URL 未补 /v1：{overridden.BaseUrl}");

            var config = new HarnessConfig
            {
                Model = new ModelSettings
                {
                    Provider = "ollama",
                    Model = "llama3.2",
                    BaseUrl = "http://localhost:11434/v1",
                },
            };
            ConfigValidationResult validation = ConfigValidator.Validate(config, Directory.GetCurrentDirectory());
            Assert(!validation.Errors.Any(error => error.Contains("provider", StringComparison.OrdinalIgnoreCase)),
                "ollama 应被识别为合法 provider");
        }
        finally
        {
            foreach ((string name, string? value) in previous)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }

        return Task.CompletedTask;
    }

    private static Task TestModelProviderRegistryAsync()
    {
        List<string> names = ModelProviderRegistry.List().Select(item => item.Name).ToList();
        foreach (string expected in new[] { "openai", "azure-openai", "deepseek", "ollama", "mock" })
        {
            Assert(names.Contains(expected), $"内置 provider 缺少 {expected}。");
        }

        Assert(ModelProviderRegistry.IsKnown("openai-compatible"), "别名 openai-compatible 应可用。");
        Assert(ModelProviderRegistry.TryGet("azure", out IModelProviderFactory azure) && azure.Name == "azure-openai",
            "别名 azure 应映射到 azure-openai。");

        string envName = "HARNESS_SELFTEST_KEY_" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        string? previous = Environment.GetEnvironmentVariable(envName);
        Environment.SetEnvironmentVariable(envName, "sk-selftest");
        try
        {
            var settings = new ModelSettings
            {
                Provider = "deepseek",
                Model = "deepseek-chat",
                BaseUrl = "https://api.openai.com/v1",
                ApiKeyEnv = envName,
            };
            ModelConnection connection = ConfigLoader.ResolveModel(settings);
            Assert(connection.ApiKey == "sk-selftest", "apiKeyEnv 应解析到对应环境变量。");
            Assert(connection.ApiKeySource == envName, $"密钥来源应为 {envName}，实际 {connection.ApiKeySource}。");
            Assert(connection.BaseUrl == "https://api.deepseek.com/v1", $"DeepSeek BaseUrl 应被规范化，实际 {connection.BaseUrl}。");

            var invalid = new HarnessConfig();
            invalid.Model.Provider = "not-a-provider";
            ConfigValidationResult result = ConfigValidator.Validate(invalid, Path.GetTempPath());
            Assert(result.Errors.Any(error => error.Contains("provider", StringComparison.OrdinalIgnoreCase)),
                "未知 provider 应被配置校验拦截。");
        }
        finally
        {
            Environment.SetEnvironmentVariable(envName, previous);
        }

        return Task.CompletedTask;
    }

    private static async Task TestModelDatabaseAsync(string workRoot, string repoRoot)
    {
        string dbPath = Path.Combine(workRoot, "models-" + Guid.NewGuid().ToString("N")[..6] + ".db");
        using var database = HarnessDatabase.Create(
            new DatabaseOptions
            {
                Provider = "sqlite",
                ConnectionString = $"Data Source={dbPath}",
                AutoMigrate = true,
                SeedFromConfig = true,
            },
            workRoot,
            message => Console.Error.WriteLine(message));
        database.Initialize();

        var config = new HarnessConfig
        {
            Model = new ModelSettings
            {
                Provider = "openai",
                Model = "gpt-4o-mini",
                BaseUrl = "https://api.openai.com/v1",
                ApiKeyEnv = "TEST_OPENAI_KEY",
            },
        };
        config.Models["local"] = new ModelSettings
        {
            Provider = "ollama",
            Model = "llama3.2",
            BaseUrl = "http://localhost:11434/v1",
        };

        await DatabaseConfigStore.SeedAsync(database, config, repoRoot);
        var repo = new ModelConfigRepository(database);
        ModelConfigEntity? defaultRow = await repo.FindAsync("default");
        Assert(defaultRow is not null && defaultRow.IsDefault, "default 模型档案应被 seed 并标记默认。");
        Assert(defaultRow!.ApiKeyEnv == "OPENAI_API_KEY", "apiKeyEnv 应随声明式种子文件入库。");
        Assert(await repo.FindAsync("ollama") is { Provider: "ollama" }, "平台层模型档案应被 seed。");

        defaultRow.Provider = "deepseek";
        defaultRow.Model = "deepseek-chat";
        defaultRow.BaseUrl = "https://api.deepseek.com/v1";
        defaultRow.ApiKeyEnv = "TEST_DEEPSEEK_KEY";
        await repo.UpdateAsync(defaultRow);

        var applied = new HarnessConfig();
        await DatabaseConfigStore.ApplyAsync(database, applied, workRoot);
        Assert(applied.Model.Provider == "deepseek", "数据库应覆盖根模型。");
        Assert(applied.Model.ApiKeyEnv == "TEST_DEEPSEEK_KEY", "数据库应覆盖密钥引用。");
        Assert(applied.Models.ContainsKey("ollama") && !applied.Models.ContainsKey("default"), "模型档案映射错误。");

        // 档案密钥：只存密文，运行时解密后优先于环境变量。
        var protector = AgentHarness.Hosting.Configuration.SecretProtector.Create(workRoot);
        string cipher = protector.Protect("sk-db-secret-1234");
        defaultRow.ApiKeyCipher = cipher;
        defaultRow.ApiKeyEnv = "TEST_FALLBACK_KEY";
        await repo.UpdateAsync(defaultRow);
        Assert(!cipher.Contains("sk-db-secret", StringComparison.Ordinal) && cipher.StartsWith("enc:v1:", StringComparison.Ordinal),
            "档案密钥必须以 AES-GCM 密文（enc:v1:）落库。");
        ModelConfigEntity reloaded = await repo.FindAsync("default") ?? defaultRow;
        Assert(reloaded.ApiKeyCipher == cipher, "数据库不应保存密钥明文。");

        const string fallbackEnv = "TEST_FALLBACK_KEY";
        string? previousEnv = Environment.GetEnvironmentVariable(fallbackEnv);
        Environment.SetEnvironmentVariable(fallbackEnv, "sk-from-env-should-lose");
        try
        {
            var appliedKey = new HarnessConfig();
            await DatabaseConfigStore.ApplyAsync(database, appliedKey, workRoot);
            ModelConnection keyConnection = ConfigLoader.ResolveModel(appliedKey.Model);
            Assert(keyConnection.ApiKey == "sk-db-secret-1234", "运行时应解密档案密钥。");
            Assert(keyConnection.ApiKeySource == "模型档案密钥", $"密钥来源应为档案密钥，实际 {keyConnection.ApiKeySource}。");

            defaultRow.ApiKeyCipher = null;
            await repo.UpdateAsync(defaultRow);
            var appliedEnv = new HarnessConfig();
            await DatabaseConfigStore.ApplyAsync(database, appliedEnv, workRoot);
            ModelConnection envConnection = ConfigLoader.ResolveModel(appliedEnv.Model);
            Assert(envConnection.ApiKey == "sk-from-env-should-lose", "清除档案密钥后应回落到 apiKeyEnv。");
        }
        finally
        {
            Environment.SetEnvironmentVariable(fallbackEnv, previousEnv);
        }

        await repo.SetDefaultAsync("ollama");
        var applied2 = new HarnessConfig();
        await DatabaseConfigStore.ApplyAsync(database, applied2, workRoot);
        Assert(applied2.Model.Provider == "ollama", "切换默认后根模型应指向 ollama。");
    }

    /// <summary>新功能配置校验：后台限制、MCP 技能源与档案级 MCP 技能选择。</summary>
    private static Task TestNewFeatureConfigAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "agent-harness-cfg-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);

        var config = new HarnessConfig();
        config.Model.Provider = "mock";
        config.Model.Model = "mock";
        config.Model.BaseUrl = string.Empty;
        config.BackgroundAgents.MaxDepth = -1;
        config.BackgroundAgents.TimeoutSeconds = 1;
        config.BackgroundAgents.AllowedAgents.Add("missing-agent");
        config.Skills.Sources.Add(new SkillSourceSettings
        {
            Type = "mcp",
            Path = string.Empty,
            Options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["server"] = "not-configured" },
        });
        config.McpServers.Add(new McpServerConfig { Name = "demo", Command = "dotnet" });
        config.Agents["audit"] = new AgentProfileSettings
        {
            Name = "审计档案",
            Skills = new SkillSelectionSettings { McpSources = ["unknown-server"] },
        };

        ConfigValidationResult result = ConfigValidator.Validate(config, root);
        Assert(result.Errors.Any(error => error.Contains("backgroundAgents.maxDepth", StringComparison.Ordinal)),
            "应校验 backgroundAgents.maxDepth");
        Assert(result.Errors.Any(error => error.Contains("backgroundAgents.timeoutSeconds", StringComparison.Ordinal)),
            "应校验 backgroundAgents.timeoutSeconds");
        Assert(result.Errors.Any(error => error.Contains("allowedAgents", StringComparison.Ordinal)),
            "应校验 allowedAgents 引用");
        Assert(result.Errors.Any(error => error.Contains("skills.mcpSources", StringComparison.Ordinal)),
            "应校验档案级 MCP 技能源引用");
        Assert(result.Warnings.Any(warning => warning.Contains("not-configured", StringComparison.Ordinal)),
            "未定义的 MCP 技能服务器应给出告警");

        Directory.Delete(root, recursive: true);
        return Task.CompletedTask;
    }

    private static Task TestConfigInheritanceAsync(string workRoot)
    {
        var config = new HarnessConfig { DefaultAgent = "default" };
        config.Agent.Instructions = "全局指令";
        config.Agent.Tools = new ToolSelectionSettings
        {
            Include = ["read_file"],
            Exclude = ["run_command"],
            ExcludeCategories = ["shell"],
        };
        config.Agent.Skills = new SkillSelectionSettings { Exclude = ["legacy-skill"] };
        config.Agents["reader"] = new AgentProfileSettings
        {
            Model = "default",
            Tools = new ToolSelectionSettings(),
            Skills = new SkillSelectionSettings(),
        };

        ResolvedProfile inherited = AgentProfileResolver.Resolve(config, "reader");
        Assert(inherited.Agent.Tools.Include.SequenceEqual(["read_file"]),
            "档案工具列表为空时应继承全局白名单");
        Assert(inherited.Agent.Tools.Exclude.Contains("run_command"),
            "档案工具列表为空时应继承全局黑名单");
        Assert(inherited.Agent.Tools.ExcludeCategories.Contains("shell"),
            "档案工具列表为空时应继承全局类别黑名单");
        Assert(inherited.Agent.Skills.Exclude.Contains("legacy-skill"),
            "技能黑名单应继承全局");

        config.Agents["reader"].Tools = new ToolSelectionSettings
        {
            Include = ["grep"],
            Exclude = ["write_file"],
        };
        ResolvedProfile overridden = AgentProfileResolver.Resolve(config, "reader");
        Assert(overridden.Agent.Tools.Include.SequenceEqual(["grep"]),
            "档案显式白名单应覆盖全局白名单");
        Assert(overridden.Agent.Tools.Exclude.Contains("write_file") &&
               overridden.Agent.Tools.Exclude.Contains("run_command"),
            "档案黑名单应与全局黑名单合并");

        string instructionFile = Path.Combine(workRoot, "agent-instructions.md");
        File.WriteAllText(instructionFile, "档案文件指令");
        config.Agents["reader"].InstructionsFile = instructionFile;
        ResolvedProfile fileProfile = AgentProfileResolver.Resolve(config, "reader");
        Assert(fileProfile.Agent.Instructions == "档案文件指令",
            "档案指令文件应优先于全局内联指令");

        config.Agents["reader"].Instructions = "档案内联指令";
        ResolvedProfile inlineProfile = AgentProfileResolver.Resolve(config, "reader");
        Assert(inlineProfile.Agent.Instructions == "档案内联指令",
            "档案内联指令应优先于档案文件");
        return Task.CompletedTask;
    }

}
