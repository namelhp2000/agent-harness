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
    /// <summary>种子：空库首次、二次幂等、用户修改不被覆盖、force 只重置系统项、关闭种子。</summary>
    private static async Task TestSeedAsync(string workRoot, string repoRoot, IHarnessLogger logger)
    {
        string dbPath = Path.Combine(workRoot, $"seed-{Guid.NewGuid():N}.db");
        HarnessConfig config = ConfigLoader.Load(null, repoRoot, validate: false);
        string previousPassword = Environment.GetEnvironmentVariable("HARNESS_ADMIN_PASSWORD")!;
        Environment.SetEnvironmentVariable("HARNESS_ADMIN_PASSWORD", "SeedTest@123456");

        try
        {
            HarnessDatabase database = HarnessDatabase.Create(
                new DatabaseOptions { Provider = "sqlite", ConnectionString = $"Data Source={dbPath}" },
                workRoot,
                null);
            database.Initialize();

            // 1) 空库首次：全部类别补齐，统计可查询。
            SeedReport first = await SeedService.RunAsync(database, config, repoRoot, SeedMode.MissingOnly, logger);
            Assert(first.Executed, "空库种子应执行");
            Assert(first.Inserted > 0, "空库种子应有新增");
            Assert(first.Category("menus").Inserted == MenuCatalog.All.Count, "菜单应全部补齐");
            Assert(first.Category("roles").Inserted == 3, "应补齐 admin/operator/viewer 三个角色");
            Assert(first.Category("admin").Inserted == 1, "应创建初始管理员");
            Assert(first.Category("models").Inserted >= 6, $"应补齐 default+5 个模型档案，实际 {first.Category("models").Inserted}");
            Assert(first.Category("agents").Inserted == 4, "应补齐 default/researcher/coder/planner");
            Assert(first.Category("tools").Inserted >= 20, "应补齐内置工具");
            Assert(first.Category("mcp").Inserted >= 1, "应补齐 demo MCP");
            Assert(first.Category("skills").Inserted >= 2, "应补齐目录与内联技能");
            Assert(!string.IsNullOrWhiteSpace(await database.GetMetaAsync("seed.lastReport")), "种子报告应写入 meta");

            // 2) 二次启动：不重复插入。
            SeedReport second = await SeedService.RunAsync(database, config, repoRoot, SeedMode.MissingOnly, logger);
            Assert(second.Inserted == 0, $"二次种子不应新增，实际 {second.Inserted}");
            Assert(second.Skipped > 0, "二次种子应记录跳过");
            Assert(second.Category("admin").Skipped == 1, "已存在管理员应跳过");

            // 3) 用户修改与用户新增：missing-only 不覆盖、不误删。
            var agents = new AgentConfigRepository(database);
            AgentConfigEntity defaultAgent = (await agents.FindAsync("default"))!;
            string baselineName = defaultAgent.Name;
            defaultAgent.Name = "用户改名后的智能体";
            await agents.UpdateAsync(defaultAgent);

            var menus = new MenuRepository(database);
            MenuEntity chatMenu = (await menus.FindAsync("chat"))!;
            chatMenu.Name = "用户改名的对话页";
            await menus.UpdateAsync(chatMenu);

            var roles = new RoleRepository(database);
            RoleEntity operatorRole = (await roles.FindByNameAsync("operator"))!;
            await roles.SetMenuCodesAsync(operatorRole.Id, ["chat", "chat.use"]);

            var models = new ModelConfigRepository(database);
            ModelConfigEntity openai = (await models.FindAsync("openai"))!;
            openai.Description = "用户修改的描述";
            await models.UpdateAsync(openai);
            await models.InsertAsync(new ModelConfigEntity
            {
                Name = "stale-system",
                Provider = "mock",
                Model = "mock",
                Enabled = true,
                IsSystem = true,
            });
            await models.InsertAsync(new ModelConfigEntity
            {
                Name = "mine-model",
                Provider = "mock",
                Model = "mock",
                Enabled = true,
                IsSystem = false,
            });

            await agents.InsertAsync(new AgentConfigEntity { Id = "mine-agent", Name = "用户新增智能体", Model = "default" });
            await new ToolConfigRepository(database).InsertAsync(new ToolConfigEntity
            {
                Name = "mine-tool",
                Kind = "tool",
                Category = "test",
                Enabled = true,
            });
            await new McpServerConfigRepository(database).InsertAsync(new McpServerConfigEntity
            {
                Name = "mine-mcp",
                Command = "dotnet",
            });
            await new SkillConfigRepository(database).InsertAsync(new SkillConfigEntity
            {
                Name = "mine-skill",
                Kind = "inline",
                Body = "# 用户技能",
                Enabled = true,
            });
            await new ApprovalRuleRepository(database).AddAsync("mine_tool", null, true);

            SeedReport third = await SeedService.RunAsync(database, config, repoRoot, SeedMode.MissingOnly, logger);
            Assert(third.Inserted == 0, "用户修改后 missing-only 不应新增");
            Assert((await agents.FindAsync("default"))!.Name == "用户改名后的智能体", "missing-only 不得覆盖用户修改");
            Assert((await menus.FindAsync("chat"))!.Name == "用户改名的对话页", "missing-only 不得覆盖菜单改名");
            Assert((await roles.GetMenuCodesAsync(operatorRole.Id)).Count == 2, "missing-only 不得覆盖角色授权");
            Assert((await models.FindAsync("openai"))!.Description == "用户修改的描述", "missing-only 不得覆盖模型档案");
            Assert(await agents.FindAsync("mine-agent") is not null, "用户新增智能体应保留");

            // 4) force：只重置系统项，用户新增项与管理员密码保持不变。
            UserEntity admin = (await new UserRepository(database).FindByUsernameAsync("admin"))!;
            string hash = admin.PasswordHash;
            SeedReport forced = await SeedService.RunAsync(database, config, repoRoot, SeedMode.Force, logger);
            Assert(forced.Updated > 0, "force 应记录更新");
            Assert(forced.Deleted >= 1, "force 应删除不在基线中的系统行");
            Assert((await agents.FindAsync("default"))!.Name == baselineName, "force 应把内置智能体恢复为基线");
            Assert((await menus.FindAsync("chat"))!.Name == "对话工作台", "force 应把内置菜单恢复为基线");
            Assert((await roles.GetMenuCodesAsync(operatorRole.Id)).Count > 2, "force 应恢复内置角色授权");
            Assert((await models.FindAsync("openai"))!.Description?.Contains("系统内置基线", StringComparison.Ordinal) == true,
                "force 应把内置模型档案恢复为基线");
            Assert(await models.FindAsync("stale-system") is null, "force 应删除不在基线中的系统行");
            Assert(await models.FindAsync("mine-model") is not null, "force 必须保留用户新增模型");
            Assert(await agents.FindAsync("mine-agent") is not null, "force 必须保留用户新增智能体");
            Assert(await new ToolConfigRepository(database).FindAsync("mine-tool") is not null, "force 必须保留用户新增工具");
            Assert(await new McpServerConfigRepository(database).FindAsync("mine-mcp") is not null, "force 必须保留用户新增 MCP");
            Assert(await new SkillConfigRepository(database).FindAsync("mine-skill") is not null, "force 必须保留用户新增技能");
            Assert((await new ApprovalRuleRepository(database).GetAllAsync())
                .Any(row => row.ToolPattern == "mine_tool" && !row.IsSystem), "force 必须保留用户新增审批规则");
            Assert((await new UserRepository(database).FindByUsernameAsync("admin"))!.PasswordHash == hash,
                "force 不应重置管理员密码");

            // 5) seed.enabled=false：不执行也不改动。
            config.Seed.Enabled = false;
            SeedReport disabled = await SeedService.RunAsync(database, config, repoRoot, SeedMode.Force, logger);
            Assert(!disabled.Executed && disabled.SkippedReason?.Contains("seed.enabled", StringComparison.Ordinal) == true,
                "关闭种子后应跳过执行");
        }
        finally
        {
            Environment.SetEnvironmentVariable("HARNESS_ADMIN_PASSWORD", previousPassword);
            try
            {
                if (File.Exists(dbPath))
                {
                    File.Delete(dbPath);
                }
            }
            catch (IOException)
            {
                // 临时文件清理失败不影响测试结论。
            }
        }
    }

    /// <summary>种子 profile：minimal / standard / demo 的层选择、重复执行与损坏文件定位。</summary>
    private static async Task TestSeedProfilesAsync(string workRoot, string repoRoot, IHarnessLogger logger)
    {
        string previousPassword = Environment.GetEnvironmentVariable("HARNESS_ADMIN_PASSWORD")!;
        Environment.SetEnvironmentVariable("HARNESS_ADMIN_PASSWORD", "SeedProfile@123456");
        var created = new List<HarnessDatabase>();
        try
        {
            HarnessConfig config = ConfigLoader.Load(null, repoRoot, validate: false);

            async Task<HarnessDatabase> NewDatabaseAsync(string name)
            {
                string path = Path.Combine(workRoot, $"seed-profile-{name}-{Guid.NewGuid():N}.db");
                HarnessDatabase db = HarnessDatabase.Create(
                    new DatabaseOptions { Provider = "sqlite", ConnectionString = $"Data Source={path}" },
                    workRoot,
                    null);
                db.Initialize();
                created.Add(db);
                return db;
            }

            HarnessDatabase minimalDb = await NewDatabaseAsync("minimal");
            config.Seed.Profile = "minimal";
            SeedReport minimal = await SeedService.RunAsync(minimalDb, config, repoRoot, SeedMode.MissingOnly, logger);
            Assert(minimal.Layers.Count == 1 && minimal.Layers[0].Name == "core", "minimal 只应加载 core 层");
            Assert(minimal.Category("menus").Inserted == MenuCatalog.All.Count, "minimal 应补齐全部菜单");
            Assert(minimal.Category("roles").Inserted == 3, "minimal 应补齐三个内置角色");
            Assert(minimal.Category("admin").Inserted == 1, "minimal 应创建初始管理员");
            Assert(minimal.Category("models").Inserted == 0, "minimal 不应加载平台层模型");
            Assert(minimal.Category("agents").Inserted == 0, "minimal 不应加载平台层智能体");
            Assert(minimal.Layers.All(item => item.Name != "code"), "minimal 不应加载代码种子层");

            HarnessDatabase standardDb = await NewDatabaseAsync("standard");
            config.Seed.Profile = "standard";
            SeedReport standard = await SeedService.RunAsync(standardDb, config, repoRoot, SeedMode.MissingOnly, logger);
            Assert(standard.Category("models").Inserted == 6, "standard 应加载 default+5 个模型档案");
            Assert(standard.Category("agents").Inserted == 4, "standard 应加载 4 个智能体");
            Assert(standard.Category("mcp").Inserted == 1, "standard 应加载 demo MCP");
            Assert(standard.Category("skills").Inserted == 2, "standard 应加载目录与内联技能");
            Assert(standard.Category("approvalRules").Inserted == 7, "standard 应加载审批规则");
            Assert(standard.Category("demo").Inserted == 0, "standard 不应加载演示层");
            Assert(standard.Layers.All(item => item.Name != "code"), "standard 不应加载仅 demo profile 的代码种子");
            Assert(standard.Layers.Select(item => item.Name).Contains("platform") &&
                   standard.Layers.Select(item => item.Name).Contains("content"), "standard 应包含平台层与内容层");

            HarnessDatabase demoDb = await NewDatabaseAsync("demo");
            config.Seed.Profile = "demo";
            SeedReport demo = await SeedService.RunAsync(demoDb, config, repoRoot, SeedMode.MissingOnly, logger);
            Assert(demo.Category("demo").Inserted == 4, "demo 层应加载 1 模型 / 1 智能体 / 1 技能 / 1 规则");
            Assert(demo.Layers.Any(item => item.Name == "demo"), "demo 报告应包含 demo 层");
            SeedLayerResult demoCode = demo.Layers.Single(item => item.Name == "code");
            Assert(demoCode.Inserted == 5, $"demo profile 应执行 5 个代码种子类，实际 {demoCode.Inserted}");
            Assert(demoCode.Categories.All(item => item.Source.StartsWith("code:", StringComparison.Ordinal)),
                "代码种子分类的 source 应为 code:类名");

            SeedReport repeated = await SeedService.RunAsync(demoDb, config, repoRoot, SeedMode.MissingOnly, logger);
            Assert(repeated.Inserted == 0, "同一 profile 重复执行不应新增");
            Assert(repeated.Category("demo").Skipped == 4, "demo 层重复执行应全部跳过");
            Assert(repeated.Layers.Single(item => item.Name == "code").Skipped == 5, "代码种子重复执行应全部跳过");

            // 损坏文件：把模型 provider 置空，错误必须指出文件与条目。
            string badRepo = Path.Combine(workRoot, $"badseed-{Guid.NewGuid():N}");
            CopyDirectory(Path.Combine(repoRoot, "seed"), Path.Combine(badRepo, "seed"));
            string modelFile = Path.Combine(badRepo, "seed/platform/10-models.json");
            string json = await File.ReadAllTextAsync(modelFile);
            int index = json.IndexOf("\"provider\": \"openai\"", StringComparison.Ordinal);
            Assert(index >= 0, "测试前置：模型文件应包含 provider");
            json = json[..index] + "\"provider\": \"\"" + json[(index + "\"provider\": \"openai\"".Length)..];
            await File.WriteAllTextAsync(modelFile, json);
            try
            {
                SeedCatalog.Load(badRepo, "standard");
                Assert(false, "损坏的种子文件应抛出校验异常");
            }
            catch (SeedValidationException ex)
            {
                Assert(ex.Message.Contains("seed/platform/10-models.json", StringComparison.Ordinal),
                    "校验错误应指出文件：" + ex.Message);
                Assert(ex.Message.Contains("models[0].provider", StringComparison.Ordinal),
                    "校验错误应指出条目：" + ex.Message);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("HARNESS_ADMIN_PASSWORD", previousPassword);
            foreach (HarnessDatabase db in created)
            {
                db.Dispose();
            }
        }

        static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (string file in Directory.GetFiles(source))
            {
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
            }

            foreach (string directory in Directory.GetDirectories(source))
            {
                CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
            }
        }
    }

    /// <summary>代码种子：程序集/插件发现、幂等、force、IgnoreUpdateSeed 与跨类校验。</summary>
    private static async Task TestCodeSeedsAsync(string workRoot, string repoRoot, IHarnessLogger logger)
    {
        string previousPassword = Environment.GetEnvironmentVariable("HARNESS_ADMIN_PASSWORD")!;
        Environment.SetEnvironmentVariable("HARNESS_ADMIN_PASSWORD", "CodeSeed@123456");
        string dbPath = Path.Combine(workRoot, $"code-seed-{Guid.NewGuid():N}.db");
        HarnessDatabase? database = null;
        try
        {
            HarnessConfig config = ConfigLoader.Load(null, repoRoot, validate: false);
            config.Seed.Profile = "demo";
            database = HarnessDatabase.Create(
                new DatabaseOptions { Provider = "sqlite", ConnectionString = $"Data Source={dbPath}" },
                workRoot,
                null);
            database.Initialize();

            SeedReport first = await SeedService.RunAsync(database, config, repoRoot, SeedMode.MissingOnly, logger);
            SeedLayerResult codeLayer = first.Layers.Single(item => item.Name == "code");
            Assert(codeLayer.Inserted == 5, $"demo 空库应插入 5 个代码种子项，实际 {codeLayer.Inserted}");
            Assert(codeLayer.Categories.Select(item => item.Name).OrderBy(item => item, StringComparer.Ordinal)
                    .SequenceEqual(new[] { "agents", "mcp", "models", "skills", "tools" }),
                "代码种子分类应为 agents/mcp/models/skills/tools");
            Assert(codeLayer.Categories.All(item => item.Source.StartsWith("code:", StringComparison.Ordinal)),
                "分类 source 应带 code:类名");

            var models = new ModelConfigRepository(database);
            ModelConfigEntity model = (await models.FindAsync("code-demo-model"))!;
            Assert(model.SeedSource == "code:" + typeof(SeedProfiles).Namespace + ".Samples.CodeDemoModelSeedData",
                $"模型 SeedSource 应为代码类名，实际 {model.SeedSource}");
            Assert(await new ToolConfigRepository(database).FindAsync("plugin-demo-tool") is not null,
                "插件程序集里的代码种子类应被发现并插入");

            SeedReport second = await SeedService.RunAsync(database, config, repoRoot, SeedMode.MissingOnly, logger);
            Assert(second.Inserted == 0, $"重复执行不应新增，实际 {second.Inserted}");
            Assert(second.Layers.Single(item => item.Name == "code").Skipped == 5, "重复执行应跳过 5 个代码种子项");

            string baselineDescription = model.Description!;
            model.Description = "用户修改的代码种子模型";
            await models.UpdateAsync(model);
            var skills = new SkillConfigRepository(database);
            SkillConfigEntity skill = (await skills.FindAsync("code-demo-skill"))!;
            skill.Body = "用户修改的代码种子技能";
            await skills.UpdateAsync(skill);

            SeedReport third = await SeedService.RunAsync(database, config, repoRoot, SeedMode.MissingOnly, logger);
            Assert(third.Inserted == 0, "missing-only 不应新增");
            Assert((await models.FindAsync("code-demo-model"))!.Description == "用户修改的代码种子模型",
                "missing-only 不得覆盖代码种子行");
            Assert((await skills.FindAsync("code-demo-skill"))!.Body == "用户修改的代码种子技能",
                "missing-only 不得覆盖 IgnoreUpdateSeed 行");

            SeedReport forced = await SeedService.RunAsync(database, config, repoRoot, SeedMode.Force, logger);
            Assert((await models.FindAsync("code-demo-model"))!.Description == baselineDescription,
                "force 应重置未标记 IgnoreUpdateSeed 的代码种子行");
            Assert((await skills.FindAsync("code-demo-skill"))!.Body == "用户修改的代码种子技能",
                "force 下 [IgnoreUpdateSeed] 仍不覆盖已有数据");
            Assert(forced.Layers.Single(item => item.Name == "code").Categories
                    .Single(item => item.Name == "skills").Skipped == 1,
                "IgnoreUpdateSeed 在 force 下应计入 skipped");
            Assert((await models.GetAllAsync()).Count == 8, "force 不应删除代码种子行，也不应级联删除其他层");

            var errors = new List<string>();
            SeedClassCatalog.ValidateDescriptors(
                [
                    new CodeSeedDescriptor
                    {
                        ClassType = typeof(object), ClassName = "Demo.SeedA", EntityType = typeof(ModelConfigEntity),
                        Order = 900, IgnoreUpdate = false, Profile = "standard", Data = [], KeyOf = _ => string.Empty,
                        Category = "models",
                    },
                    new CodeSeedDescriptor
                    {
                        ClassType = typeof(object), ClassName = "Demo.SeedB", EntityType = typeof(ModelConfigEntity),
                        Order = 900, IgnoreUpdate = false, Profile = "standard", Data = [], KeyOf = _ => string.Empty,
                        Category = "models",
                    },
                ],
                errors);
            Assert(errors.Any(item => item.Contains("order 冲突", StringComparison.Ordinal) &&
                                      item.Contains("Demo.SeedA", StringComparison.Ordinal) &&
                                      item.Contains("Demo.SeedB", StringComparison.Ordinal)),
                "order 冲突错误应包含类名：" + string.Join(" | ", errors));
            Assert(errors.Any(item => item.Contains("实体类型重复", StringComparison.Ordinal) &&
                                      item.Contains("ModelConfigEntity", StringComparison.Ordinal)),
                "实体类型重复错误应指出实体：" + string.Join(" | ", errors));

            string missingKey = SeedClassCatalog.MissingKeyMessage(typeof(SessionEntity), "Demo.SessionSeed");
            Assert(missingKey.Contains("Demo.SessionSeed", StringComparison.Ordinal) &&
                   missingKey.Contains("SessionEntity", StringComparison.Ordinal) &&
                   missingKey.Contains("自然键", StringComparison.Ordinal),
                "缺自然键错误应包含类名与实体：" + missingKey);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HARNESS_ADMIN_PASSWORD", previousPassword);
            database?.Dispose();
            try
            {
                if (File.Exists(dbPath))
                {
                    File.Delete(dbPath);
                }
            }
            catch (IOException)
            {
                // 临时文件清理失败不影响测试结论。
            }
        }
    }

}
