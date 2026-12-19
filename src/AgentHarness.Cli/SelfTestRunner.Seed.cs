using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Mcp;
using AgentHarness.Data;
using AgentHarness.Hosting;
using AgentHarness.Hosting.Security;
using AgentHarness.Hosting.Seed;
using AgentHarness.Hosting.Seed.Seeds;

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
            Assert(first.Category("models").Inserted == 6, $"应补齐 default+5 个模型档案，实际 {first.Category("models").Inserted}");
            Assert(first.Category("agents").Inserted == 4, "应补齐 default/researcher/coder/planner");
            Assert(Count(first, "tools") == 25, $"应补齐内置工具，实际 {Count(first, "tools")}");
            Assert(first.Category("mcp").Inserted == PlatformMcpSeed.Create().Count,
                $"应补齐 {PlatformMcpSeed.Create().Count} 个 MCP 种子（demo + npx），实际 {first.Category("mcp").Inserted}");
            Assert(first.Category("skills").Inserted == 2, "应补齐目录与内联技能");
            Assert(first.Category("approvalRules").Inserted == 7, "应补齐 7 条审批白名单");
            Assert(first.Layers.Select(item => item.Name).OrderBy(item => item, StringComparer.Ordinal)
                    .SequenceEqual(new[] { "content", "core", "platform" }),
                "standard profile 应包含 core/platform/content 三层：" +
                string.Join(",", first.Layers.Select(item => item.Name)));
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
                SeedSource = "json",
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
            Assert((await agents.FindAsync("default"))!.SeedSource?.StartsWith("code:", StringComparison.Ordinal) == true,
                "内置行应记录代码种子来源");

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

    /// <summary>种子 profile：minimal / standard / demo 的层选择、重复执行与初始密码策略。</summary>
    private static async Task TestSeedProfilesAsync(string workRoot, string repoRoot, IHarnessLogger logger)
    {
        string previousPassword = Environment.GetEnvironmentVariable("HARNESS_ADMIN_PASSWORD")!;
        Environment.SetEnvironmentVariable("HARNESS_ADMIN_PASSWORD", "SeedProfile@123456");
        var created = new List<HarnessDatabase>();
        string passwordFile = Path.Combine(workRoot, $"admin-password-{Guid.NewGuid():N}.txt");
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
            config.Seed.Profile = SeedProfiles.Minimal;
            SeedReport minimal = await SeedService.RunAsync(minimalDb, config, repoRoot, SeedMode.MissingOnly, logger);
            Assert(minimal.Layers.Count == 1 && minimal.Layers[0].Name == "core", "minimal 只应加载 core 层");
            Assert(minimal.Category("menus").Inserted == MenuCatalog.All.Count, "minimal 应补齐全部菜单");
            Assert(minimal.Category("roles").Inserted == 3, "minimal 应补齐三个内置角色");
            Assert(minimal.Category("admin").Inserted == 1, "minimal 应创建初始管理员");
            Assert(minimal.Category("models").Inserted == 0, "minimal 不应加载平台层模型");
            Assert(minimal.Category("agents").Inserted == 0, "minimal 不应加载平台层智能体");

            HarnessDatabase standardDb = await NewDatabaseAsync("standard");
            config.Seed.Profile = SeedProfiles.Standard;
            SeedReport standard = await SeedService.RunAsync(standardDb, config, repoRoot, SeedMode.MissingOnly, logger);
            Assert(standard.Category("models").Inserted == 6, "standard 应加载 default+5 个模型档案");
            Assert(standard.Category("agents").Inserted == 4, "standard 应加载 4 个智能体");
            Assert(standard.Category("mcp").Inserted == PlatformMcpSeed.Create().Count,
                $"standard 应加载 {PlatformMcpSeed.Create().Count} 个 MCP 种子");
            Assert(standard.Category("skills").Inserted == 2, "standard 应加载目录与内联技能");
            Assert(standard.Category("approvalRules").Inserted == 7, "standard 应加载审批规则");
            Assert(standard.Layers.All(item => item.Name != "demo"), "standard 不应加载演示层");
            Assert(standard.Layers.Select(item => item.Name).Contains("platform") &&
                   standard.Layers.Select(item => item.Name).Contains("content"), "standard 应包含平台层与内容层");

            HarnessDatabase demoDb = await NewDatabaseAsync("demo");
            config.Seed.Profile = SeedProfiles.Demo;
            SeedReport demo = await SeedService.RunAsync(demoDb, config, repoRoot, SeedMode.MissingOnly, logger);
            Assert(demo.Layers.Any(item => item.Name == "demo"), "demo 报告应包含 demo 层");
            SeedLayerResult demoLayer = demo.Layers.Single(item => item.Name == "demo");
            Assert(Count(demo, "models") == 8, $"demo 应加载 6 平台模型 + demo-echo + 代码示例，实际 {Count(demo, "models")}");
            Assert(Count(demo, "agents") == 6, $"demo 应加载 4 平台智能体 + 2 演示智能体，实际 {Count(demo, "agents")}");
            Assert(demoLayer.Categories.All(item => item.Source.StartsWith("code:", StringComparison.Ordinal)),
                "demo 层分类的 source 应为 code:类名");
            Assert(demoLayer.Categories.Any(item => item.Name == "approvalRules" && item.Inserted >= 1),
                "demo 层应包含演示审批规则");

            SeedReport repeated = await SeedService.RunAsync(demoDb, config, repoRoot, SeedMode.MissingOnly, logger);
            Assert(repeated.Inserted == 0, "同一 profile 重复执行不应新增");
            Assert(repeated.Layers.Single(item => item.Name == "demo").Skipped > 0, "demo 层重复执行应跳过");

            // 未设置 HARNESS_ADMIN_PASSWORD：随机生成并写入 seed.initialPasswordFile，且强制首次改密。
            Environment.SetEnvironmentVariable("HARNESS_ADMIN_PASSWORD", null);
            HarnessDatabase generatedDb = await NewDatabaseAsync("generated");
            config.Seed.Profile = SeedProfiles.Minimal;
            config.Seed.InitialPasswordFile = passwordFile;
            SeedReport generated = await SeedService.RunAsync(generatedDb, config, repoRoot, SeedMode.MissingOnly, logger);
            Assert(generated.Category("admin").Inserted == 1, "未设置环境变量时应随机生成初始密码");
            Assert(File.Exists(passwordFile), "随机初始密码应写入 seed.initialPasswordFile");
            string password = (await File.ReadAllTextAsync(passwordFile)).Trim();
            Assert(password.Length >= 12, "随机初始密码长度应至少 12");
            UserEntity admin = (await new UserRepository(generatedDb).FindByUsernameAsync("admin"))!;
            Assert(admin.MustChangePassword, "默认要求首次登录改密");
            Assert(PasswordHasher.Verify(password, admin.PasswordHash, admin.PasswordSalt, admin.PasswordIterations),
                "写入文件的初始密码应能验证通过");
        }
        finally
        {
            Environment.SetEnvironmentVariable("HARNESS_ADMIN_PASSWORD", previousPassword);
            foreach (HarnessDatabase db in created)
            {
                db.Dispose();
            }

            try
            {
                if (File.Exists(passwordFile))
                {
                    File.Delete(passwordFile);
                }
            }
            catch (IOException)
            {
                // 临时文件清理失败不影响测试结论。
            }
        }
    }

    /// <summary>
    /// npx MCP 种子：默认停用、占位符、禁用示例不含真实密钥；
    /// 用户同名手动配置不被接管（missing-only 与 force 均保留）。
    /// </summary>
    private static async Task TestNpxMcpSeedsAsync(string workRoot, string repoRoot, IHarnessLogger logger)
    {
        string previousPassword = Environment.GetEnvironmentVariable("HARNESS_ADMIN_PASSWORD")!;
        Environment.SetEnvironmentVariable("HARNESS_ADMIN_PASSWORD", "NpxSeed@123456");
        string dbPath = Path.Combine(workRoot, $"npx-seed-{Guid.NewGuid():N}.db");
        HarnessDatabase? database = null;
        try
        {
            IReadOnlyList<McpServerConfigEntity> baseline = PlatformMcpSeed.Create();
            List<McpServerConfigEntity> npx = baseline
                .Where(item => string.Equals(item.Command, "npx", StringComparison.OrdinalIgnoreCase))
                .ToList();
            Assert(npx.Count >= 8, $"npx 种子至少应包含 8 个常用服务器，实际 {npx.Count}");
            Assert(npx.All(item => !item.Enabled), "npx 种子默认必须停用，避免无网络/无 npx 时刷错误日志");
            Assert(npx.All(item => item.Cwd == PlatformMcpSeed.WorkspacePlaceholder),
                "npx 种子应使用 ${WORKSPACE} 工作目录占位符");
            Assert(npx.All(item => item.ArgsJson?.Contains("\"-y\"", StringComparison.Ordinal) == true),
                "npx 种子应带 -y 自动安装参数");
            Assert(npx.Any(item => item.Name == "filesystem"), "应包含无密钥 filesystem 示例");
            Assert(npx.Any(item => item.Name == "everything"), "应包含无密钥 everything 示例");
            foreach (McpServerConfigEntity server in npx.Where(item =>
                         item.Name is "github" or "brave-search" or "slack"))
            {
                Assert(server.EnvJson?.Contains("${", StringComparison.Ordinal) == true,
                    $"'{server.Name}' 示例 env 必须使用占位符");
            }

            HarnessConfig config = ConfigLoader.Load(null, repoRoot, validate: false);
            config.Seed.Profile = SeedProfiles.Standard;
            database = HarnessDatabase.Create(
                new DatabaseOptions { Provider = "sqlite", ConnectionString = $"Data Source={dbPath}" },
                workRoot,
                null);
            database.Initialize();

            // 用户先手动创建同名 filesystem：种子不得接管或覆盖。
            var repo = new McpServerConfigRepository(database);
            await repo.InsertAsync(new McpServerConfigEntity
            {
                Name = "filesystem",
                Transport = "stdio",
                Command = "dotnet",
                ArgsJson = "[\"--version\"]",
                Source = "manual",
                Enabled = false,
                IsSystem = false,
                UpdatedAt = DateTime.UtcNow,
            });

            SeedReport first = await SeedService.RunAsync(database, config, repoRoot, SeedMode.MissingOnly, logger);
            Assert(first.Category("mcp").Inserted == baseline.Count - 1,
                $"同名用户配置应跳过，其余 MCP 种子应插入，实际 {first.Category("mcp").Inserted}");
            Assert(first.Category("mcp").Skipped >= 1, "同名用户 MCP 配置应计入跳过");
            McpServerConfigEntity manual = (await repo.FindAsync("filesystem"))!;
            Assert(manual.Source == "manual" && !manual.IsSystem && manual.Command == "dotnet",
                "missing-only 不得把用户同名 MCP 标记为内置，也不得覆盖命令");
            Assert(string.IsNullOrWhiteSpace(manual.Description), "用户同名 MCP 不应被种子写入描述");

            SeedReport forced = await SeedService.RunAsync(database, config, repoRoot, SeedMode.Force, logger);
            manual = (await repo.FindAsync("filesystem"))!;
            Assert(manual.Source == "manual" && !manual.IsSystem && manual.Command == "dotnet",
                "force 也不得重置或删除用户同名 MCP 配置");
            Assert(forced.Category("mcp").Skipped >= 1, "force 下同名用户配置仍应跳过");

            McpServerConfigEntity memory = (await repo.FindAsync("memory"))!;
            Assert(memory.SeedSource?.StartsWith("code:", StringComparison.Ordinal) == true,
                "npx 种子行应记录代码种子来源");
            Assert(!memory.Enabled, "npx 种子行默认停用");

            // 占位符解析：写入数据库的是 ${WORKSPACE}，运行期与接口校验都按仓库绝对路径处理。
            string workspace = ConfigLoader.ExpandMcpPath(repoRoot, PlatformMcpSeed.WorkspacePlaceholder);
            Assert(Path.GetFullPath(workspace) == Path.GetFullPath(Path.Combine(repoRoot, "workspace")),
                "${WORKSPACE} 应解析为 <repo>/workspace");
            Assert(ConfigLoader.ResolveMcpArgument(repoRoot, "${WORKSPACE}/a.txt") ==
                   Path.Combine(Path.GetFullPath(repoRoot), "workspace", "a.txt"),
                "MCP 参数占位符应解析为绝对路径");

            // 命令解析：不存在的命令必须返回 false；npx 可用时解析到绝对路径。
            Assert(!McpCommandResolver.TryResolve("__harness_missing_command__", out _),
                "不存在的命令不应被解析");
            if (McpCommandResolver.TryResolve("npx", out string? npxPath))
            {
                Assert(!string.IsNullOrWhiteSpace(npxPath) && Path.IsPathRooted(npxPath),
                    "npx 可用时应解析为绝对路径");
            }

            // 菜单/角色缺口：新增 mcp.test 后 admin 与 operator 都应有权限。
            Assert(CoreMenuSeed.Create().Any(item => item.Code == "mcp.test"), "菜单种子应包含 mcp.test");
            List<MenuEntity> menus = await new MenuRepository(database).GetAllAsync();
            Assert(menus.Any(item => item.Code == "mcp.test"), "mcp.test 应写入菜单表");
            RoleEntity operatorRole = (await new RoleRepository(database).FindByNameAsync("operator"))!;
            List<string> operatorMenus = await new RoleRepository(database).GetMenuCodesAsync(operatorRole.Id);
            Assert(operatorMenus.Contains("mcp.test"), "operator 角色应补齐 mcp.test 权限");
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

    /// <summary>代码种子：插件发现、幂等、force、IgnoreUpdateSeed 与跨类校验。</summary>
    private static async Task TestCodeSeedsAsync(string workRoot, string repoRoot, IHarnessLogger logger)
    {
        string previousPassword = Environment.GetEnvironmentVariable("HARNESS_ADMIN_PASSWORD")!;
        Environment.SetEnvironmentVariable("HARNESS_ADMIN_PASSWORD", "CodeSeed@123456");
        string dbPath = Path.Combine(workRoot, $"code-seed-{Guid.NewGuid():N}.db");
        HarnessDatabase? database = null;
        try
        {
            HarnessConfig config = ConfigLoader.Load(null, repoRoot, validate: false);
            config.Seed.Profile = SeedProfiles.Demo;
            database = HarnessDatabase.Create(
                new DatabaseOptions { Provider = "sqlite", ConnectionString = $"Data Source={dbPath}" },
                workRoot,
                null);
            database.Initialize();

            SeedReport first = await SeedService.RunAsync(database, config, repoRoot, SeedMode.MissingOnly, logger);
            SeedLayerResult demoLayer = first.Layers.Single(item => item.Name == "demo");
            Assert(demoLayer.Categories.Any(item => item.Name == "models" && item.Inserted >= 1),
                "demo 层应包含代码示例模型");
            Assert(demoLayer.Categories.All(item => item.Source.StartsWith("code:", StringComparison.Ordinal)),
                "分类 source 应带 code:类名");

            var models = new ModelConfigRepository(database);
            ModelConfigEntity model = (await models.FindAsync("code-demo-model"))!;
            Assert(model.SeedSource == "code:" + typeof(SeedProfiles).Namespace + ".Samples.CodeDemoModelSeedData",
                $"模型 SeedSource 应为代码类名，实际 {model.SeedSource}");
            Assert(await new ToolConfigRepository(database).FindAsync("plugin-demo-tool") is not null,
                "插件程序集里的代码种子类应被发现并插入");

            SeedReport second = await SeedService.RunAsync(database, config, repoRoot, SeedMode.MissingOnly, logger);
            Assert(second.Inserted == 0, $"重复执行不应新增，实际 {second.Inserted}");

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
            Assert(forced.Layers.Single(item => item.Name == "demo").Categories
                    .Single(item => item.Name == "skills" &&
                                    item.Source.Contains("CodeDemoSkillSeedData", StringComparison.Ordinal)).Skipped >= 1,
                "IgnoreUpdateSeed 在 force 下应计入 skipped");
            Assert((await models.GetAllAsync()).Count == 8, "force 不应删除其他层数据");

            // 校验：order 冲突、跨类自然键重复、缺 [SeedData]。
            var errors = new List<string>();
            SeedClassCatalog.ValidateDescriptors(
                [
                    Descriptor("Demo.SeedA", typeof(ModelConfigEntity), 900, "dup-key"),
                    Descriptor("Demo.SeedB", typeof(ModelConfigEntity), 900, "dup-key"),
                ],
                errors);
            Assert(errors.Any(item => item.Contains("order 冲突", StringComparison.Ordinal) &&
                                      item.Contains("Demo.SeedA", StringComparison.Ordinal) &&
                                      item.Contains("Demo.SeedB", StringComparison.Ordinal)),
                "order 冲突错误应包含类名：" + string.Join(" | ", errors));
            Assert(errors.Any(item => item.Contains("自然键跨类重复", StringComparison.Ordinal) &&
                                      item.Contains("dup-key", StringComparison.Ordinal)),
                "跨类自然键重复应报错：" + string.Join(" | ", errors));

            var attributeErrors = new List<string>();
            SeedClassCatalog.ValidateSeedType(typeof(MissingAttributeSeed), attributeErrors);
            Assert(attributeErrors.Any(item => item.Contains("缺少 [SeedData", StringComparison.Ordinal)),
                "缺 [SeedData] 应报错：" + string.Join(" | ", attributeErrors));

            var keyErrors = new List<string>();
            SeedClassCatalog.ValidateSeedType(typeof(SessionSeedWithoutKey), keyErrors);
            Assert(keyErrors.Any(item => item.Contains("自然键", StringComparison.Ordinal)),
                "缺自然键实体应报错：" + string.Join(" | ", keyErrors));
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

        static CodeSeedDescriptor Descriptor(string className, Type entityType, int order, string key) => new()
        {
            ClassType = typeof(object),
            ClassName = className,
            EntityType = entityType,
            Instance = new object(),
            Order = order,
            IgnoreUpdate = false,
            PruneOnForce = true,
            Profile = SeedProfiles.Standard,
            Layer = SeedLayers.Core,
            Data = [new ModelConfigEntity { Name = key }],
            KeyOf = _ => key,
            Category = "models",
        };
    }

    /// <summary>初始管理员密码链路：环境变量 &gt; 配置 &gt; 随机文件；弱密码强制改密；策略边界；失败不吞异常。</summary>
    private static async Task TestAdminPasswordAsync(string workRoot, string repoRoot, IHarnessLogger logger)
    {
        string? previousEnv = Environment.GetEnvironmentVariable("HARNESS_ADMIN_PASSWORD");
        var created = new List<HarnessDatabase>();
        var files = new List<string>();
        try
        {
            HarnessConfig config = ConfigLoader.Load(null, repoRoot, validate: false);
            config.Seed.Profile = SeedProfiles.Minimal;
            config.Seed.AdminPassword = string.Empty;
            config.Seed.AdminMustChangePassword = true;
            Environment.SetEnvironmentVariable("HARNESS_ADMIN_PASSWORD", null);

            async Task<HarnessDatabase> NewDatabaseAsync(string name)
            {
                string path = Path.Combine(workRoot, $"admin-pwd-{name}-{Guid.NewGuid():N}.db");
                HarnessDatabase db = HarnessDatabase.Create(
                    new DatabaseOptions { Provider = "sqlite", ConnectionString = $"Data Source={path}" },
                    workRoot,
                    null);
                db.Initialize();
                created.Add(db);
                return db;
            }

            UserEntity Admin(HarnessDatabase db) =>
                new UserRepository(db).FindByUsernameAsync("admin").GetAwaiter().GetResult()!;

            // A) 配置项 123456 + 关闭强制改密 → 弱密码仍强制改密，且不生成随机密码文件。
            string fileA = Path.Combine(workRoot, $"pwd-a-{Guid.NewGuid():N}.txt");
            files.Add(fileA);
            config.Seed.InitialPasswordFile = fileA;
            config.Seed.AdminPassword = "123456";
            config.Seed.AdminMustChangePassword = false;
            HarnessDatabase dbA = await NewDatabaseAsync("config-weak");
            SeedReport reportA = await SeedService.RunAsync(dbA, config, repoRoot, SeedMode.MissingOnly, logger);
            Assert(reportA.Category("admin").Inserted == 1, "配置初始密码应创建管理员");
            UserEntity adminA = Admin(dbA);
            Assert(PasswordHasher.Verify("123456", adminA.PasswordHash, adminA.PasswordSalt, adminA.PasswordIterations),
                "应能使用配置的 123456 登录");
            Assert(adminA.MustChangePassword, "弱密码即使关闭配置也必须强制首登改密");
            Assert(!File.Exists(fileA), "显式配置密码时不应生成随机密码文件");

            // B) 环境变量优先于配置项。
            config.Seed.AdminPassword = "ConfigPass@12345";
            Environment.SetEnvironmentVariable("HARNESS_ADMIN_PASSWORD", "EnvPass@12345");
            HarnessDatabase dbB = await NewDatabaseAsync("env-priority");
            await SeedService.RunAsync(dbB, config, repoRoot, SeedMode.MissingOnly, logger);
            UserEntity adminB = Admin(dbB);
            Assert(PasswordHasher.Verify("EnvPass@12345", adminB.PasswordHash, adminB.PasswordSalt, adminB.PasswordIterations),
                "环境变量密码应优先于配置项");
            Assert(!PasswordHasher.Verify("ConfigPass@12345", adminB.PasswordHash, adminB.PasswordSalt, adminB.PasswordIterations),
                "配置项密码不应覆盖环境变量");
            Assert(!File.Exists(fileA), "环境变量密码也不应生成密码文件");

            // C) 都未配置 → 随机生成并可靠落盘；再次启动（admin 已存在）不重复生成。
            Environment.SetEnvironmentVariable("HARNESS_ADMIN_PASSWORD", null);
            config.Seed.AdminPassword = string.Empty;
            config.Seed.AdminMustChangePassword = true;
            string fileC = Path.Combine(workRoot, "pwd-c-" + Guid.NewGuid().ToString("N") + ".txt");
            files.Add(fileC);
            config.Seed.InitialPasswordFile = fileC;
            HarnessDatabase dbC = await NewDatabaseAsync("random");
            SeedReport reportC = await SeedService.RunAsync(dbC, config, repoRoot, SeedMode.MissingOnly, logger);
            Assert(reportC.Category("admin").Inserted == 1, "未配置密码时应创建管理员");
            Assert(File.Exists(fileC), "随机密码应写入 seed.initialPasswordFile");
            string randomPassword = (await File.ReadAllTextAsync(fileC)).Trim();
            UserEntity adminC = Admin(dbC);
            Assert(PasswordHasher.Verify(randomPassword, adminC.PasswordHash, adminC.PasswordSalt, adminC.PasswordIterations),
                "随机密码应对应管理员哈希");
            Assert(adminC.MustChangePassword, "随机密码默认强制首登改密");
            if (!OperatingSystem.IsWindows())
            {
                UnixFileMode mode = File.GetUnixFileMode(fileC);
                Assert((mode & (UnixFileMode.GroupRead | UnixFileMode.OtherRead)) == 0, "密码文件权限应为 0600");
            }

            File.Delete(fileC);
            SeedReport reportC2 = await SeedService.RunAsync(dbC, config, repoRoot, SeedMode.MissingOnly, logger);
            Assert(reportC2.Category("admin").Skipped == 1, "管理员已存在时应跳过创建");
            Assert(!File.Exists(fileC), "管理员已存在时不应重新生成密码文件");
            Assert(Admin(dbC).PasswordHash == adminC.PasswordHash, "已存在管理员密码不得被种子覆盖");

            // D) 密码文件目录不可创建 → 明确报错，不能吞掉异常，也不能留下管理员。
            string blockingFile = Path.Combine(workRoot, "pwd-block-" + Guid.NewGuid().ToString("N"));
            await File.WriteAllTextAsync(blockingFile, "x");
            files.Add(blockingFile);
            config.Seed.InitialPasswordFile = Path.Combine(blockingFile, "child.txt");
            HarnessDatabase dbD = await NewDatabaseAsync("write-fail");
            bool thrown = false;
            try
            {
                await SeedService.RunAsync(dbD, config, repoRoot, SeedMode.MissingOnly, logger);
            }
            catch (InvalidOperationException ex)
            {
                thrown = ex.Message.Contains("密码文件写入失败", StringComparison.Ordinal);
            }

            Assert(thrown, "密码文件写入失败应抛出包含路径与处理建议的异常");
            Assert(await new UserRepository(dbD).FindByUsernameAsync("admin") is null,
                "密码文件写入失败时不应创建无密码可用的管理员");

            // E) 密码策略边界：123456 被拒绝但不阻断种子；合规密码无告警。
            Assert(PasswordHasher.Validate("123456", "admin").Count >= 2, "123456 应同时触发长度与字符集两条策略错误");
            Assert(PasswordHasher.Validate("12345678", "admin").Any(item => item.Contains("字母", StringComparison.Ordinal)),
                "纯数字密码应被策略拒绝");
            Assert(PasswordHasher.Validate("Abc12345", "admin").Count == 0, "字母+数字且长度合规应通过策略");
            Assert(PasswordHasher.Validate("admin", "admin").Any(item => item.Contains("用户名", StringComparison.Ordinal)),
                "与用户名相同的密码应被拒绝");

            // F) seed.enabled=false 且空库 → 不创建管理员、不生成文件。
            string fileF = Path.Combine(workRoot, "pwd-f-" + Guid.NewGuid().ToString("N") + ".txt");
            files.Add(fileF);
            config.Seed.InitialPasswordFile = fileF;
            config.Seed.Enabled = false;
            HarnessDatabase dbF = await NewDatabaseAsync("disabled");
            SeedReport reportF = await SeedService.RunAsync(dbF, config, repoRoot, SeedMode.MissingOnly, logger);
            Assert(!reportF.Executed, "关闭种子后不应执行");
            Assert(await new UserRepository(dbF).FindByUsernameAsync("admin") is null, "关闭种子时不应创建管理员");
            Assert(!File.Exists(fileF), "关闭种子时不应生成密码文件");
        }
        finally
        {
            Environment.SetEnvironmentVariable("HARNESS_ADMIN_PASSWORD", previousEnv);
            foreach (HarnessDatabase db in created)
            {
                db.Dispose();
            }

            foreach (string file in files.Where(File.Exists))
            {
                try
                {
                    File.Delete(file);
                }
                catch (IOException)
                {
                    // 临时文件清理失败不影响结论。
                }
            }

        }
    }

    /// <summary>按分类名汇总新增数（同一实体可能由多个种子类分层声明）。</summary>
    private static int Count(SeedReport report, string name)
        => report.Categories
            .Where(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase))
            .Sum(item => item.Inserted);

    /// <summary>缺少 [SeedData] 的种子类（仅用于校验测试）。</summary>
    private sealed class MissingAttributeSeed : ISqlSugarEntitySeedData<ModelConfigEntity>
    {
        public IEnumerable<ModelConfigEntity> HasData() => [];
    }

    /// <summary>实体无自然键的种子类（仅用于校验测试）。</summary>
    [SeedData(999)]
    private sealed class SessionSeedWithoutKey : ISqlSugarEntitySeedData<SessionEntity>
    {
        public IEnumerable<SessionEntity> HasData() => [];
    }
}
