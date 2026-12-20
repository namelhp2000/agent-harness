using AgentHarness.Data;
using AgentHarness.Hosting;
using AgentHarness.Hosting.Configuration;
using AgentHarness.Hosting.Seed.Seeds;

namespace AgentHarness.Cli;

internal static partial class SelfTestRunner
{
    /// <summary>
    /// 字典模块：种子入库、树形组装、缓存失效、内置兜底与禁用过滤。
    /// 只使用独立 SQLite 文件，不影响开发者本地数据。
    /// </summary>
    private static async Task TestDictionaryAsync(string workRoot, string repoRoot)
    {
        string directory = Path.Combine(workRoot, "dict-module");
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, "dict-test.db");
        DeleteSqlite(file);

        using HarnessDatabase database = HarnessDatabase.Create(new DatabaseOptions
        {
            Enabled = true,
            Provider = "sqlite",
            ConnectionString = "Data Source=dict-test.db",
            AutoMigrate = true,
        }, directory);
        database.Initialize();

        Assert(HarnessDatabase.SchemaVersion >= 18, "MCP 生命周期字段上线后 schema 版本应不低于 18");
        Assert(database.Db.DbMaintenance.IsAnyTable("ah_dict_types", false), "应创建 ah_dict_types");
        Assert(database.Db.DbMaintenance.IsAnyTable("ah_dict_items", false), "应创建 ah_dict_items");
        Assert(database.Db.DbMaintenance.IsAnyTable("ah_sys_params", false), "应创建 ah_sys_params");

        HarnessConfig config = ConfigLoader.Load(null, repoRoot, validate: false);
        await DatabaseConfigStore.SeedAsync(database, config, repoRoot);

        var repository = new DictionaryRepository(database);
        DictTypeEntity? levelType = await repository.FindTypeAsync("notification.level");
        Assert(levelType is not null, "种子应写入 notification.level 字典类型");
        Assert(levelType!.IsSystem, "内置字典类型应标记 IsSystem");
        Assert(await repository.CountTypesAsync(null) == DictSeedData.Types().Count, "字典类型种子数量应与代码种子一致");
        Assert(await repository.CountItemsAsync(null, null) == DictSeedData.Items().Count, "字典项种子数量应与代码种子一致");
        Assert(await repository.CountItemsAsync("notification.level", null) == 3, "通知级别应有 3 个内置字典项");

        // 菜单与角色授权：2 个页面 + 9 个按钮，admin/operator 全量、viewer 只读。
        string[] configMenuCodes =
        [
            "config.dicts", "dicts.view", "dicts.create", "dicts.edit", "dicts.delete", "dicts.toggle",
            "config.params", "params.view", "params.create", "params.edit", "params.delete",
        ];
        Assert(database.Db.Queryable<MenuEntity>().Count(item => configMenuCodes.Contains(item.Code)) == 11,
            "字典/参数菜单与按钮种子应为 11 个");
        var roleMenus = database.Db.Queryable<RoleEntity>()
            .Where(item => item.IsBuiltin)
            .ToList()
            .Select(role => new
            {
                role.Name,
                Codes = database.Db.Queryable<RoleMenuEntity>()
                    .Where(item => item.RoleId == role.Id && configMenuCodes.Contains(item.MenuCode))
                    .Select(item => item.MenuCode)
                    .ToList(),
            })
            .ToDictionary(item => item.Name, item => item.Codes, StringComparer.OrdinalIgnoreCase);
        Assert(roleMenus["admin"].Count == 11, "admin 应拥有全部字典/参数菜单");
        Assert(roleMenus["operator"].Count == 11, "operator 应拥有全部字典/参数菜单");
        Assert(roleMenus["viewer"].Count == 4 && roleMenus["viewer"].Contains("dicts.view") &&
               roleMenus["viewer"].Contains("params.view"), "viewer 应只有字典/参数查看权限");

        // 重复执行种子应保持幂等，不重复插入类型/字典项/菜单/授权。
        await DatabaseConfigStore.SeedAsync(database, config, repoRoot);
        Assert(await repository.CountTypesAsync(null) == DictSeedData.Types().Count &&
               await repository.CountItemsAsync(null, null) == DictSeedData.Items().Count &&
               database.Db.Queryable<MenuEntity>().Count(item => configMenuCodes.Contains(item.Code)) == 11,
            "重复种子不应插入重复字典类型/字典项/菜单");

        var service = new DictionaryService(database);
        IReadOnlyDictionary<string, DictTypeView> snapshot = await service.GetSnapshotAsync();
        Assert(snapshot.ContainsKey("notification.level"), "快照应包含通知级别字典");
        Assert(await service.ResolveLabelAsync("notification.level", "warning") == "警告", "字典值应解析为标签");
        Assert(await service.ResolveLabelAsync("notification.level", "unknown-value") == "unknown-value",
            "未知值应回退为原始值，保证旧数据可展示");

        IReadOnlyList<DictTreeNode> region = await service.GetTreeAsync("org.region");
        Assert(region.Count == 2, "行政区划字典应有 2 个根节点");
        DictTreeNode zhejiang = region.First(item => item.Value == "330000");
        Assert(zhejiang.Children.Count == 2, "浙江省下应有 2 个市");
        Assert(zhejiang.Children.Any(item => item.Children.Any(child => child.Value == "330106")),
            "树形层级至少应支持三级");

        int versionBefore = service.CacheInfo.Version;
        await repository.InsertItemAsync(new DictItemEntity
        {
            TypeCode = "notification.level",
            Value = "success",
            Label = "成功",
            Level = 1,
            Sort = 90,
            Enabled = true,
        });
        Assert(!(await service.GetItemsAsync("notification.level")).Any(item => item.Value == "success"),
            "写库后未失效前仍应读取旧缓存");
        service.Invalidate();
        Assert(service.CacheInfo.Version > versionBefore, "失效后缓存版本应递增");
        IReadOnlyList<DictItemView> refreshed = await service.GetItemsAsync("notification.level");
        Assert(refreshed.Any(item => item.Value == "success"), "失效后应读取到新增字典项");

        DictItemEntity added = (await repository.ListItemsByTypeAsync("notification.level", true))
            .First(item => item.Value == "success");
        added.Enabled = false;
        await repository.UpdateItemAsync(added);
        service.Invalidate();
        Assert(!(await service.GetItemsAsync("notification.level")).Any(item => item.Value == "success"),
            "禁用字典项不应出现在登录用户快照");

        DictTypeEntity? noticeType = await repository.FindTypeAsync("notification.type");
        noticeType!.Enabled = false;
        await repository.UpdateTypeAsync(noticeType);
        service.Invalidate();
        Assert(!(await service.GetSnapshotAsync()).ContainsKey("notification.type"),
            "禁用字典类型后应整体从快照移除");
        noticeType.Enabled = true;
        await repository.UpdateTypeAsync(noticeType);
        service.Invalidate();

        var offline = new DictionaryService(null);
        IReadOnlyDictionary<string, DictTypeView> builtin = await offline.GetSnapshotAsync();
        Assert(builtin.ContainsKey("notification.level") && builtin.ContainsKey("log.level"),
            "数据库关闭时应回退到内置字典");
        Assert(await offline.ResolveLabelAsync("approval.decision", "deny") == "拒绝",
            "内置字典应提供审批结论标签");

        var builder = DictionaryService.BuildTree(
        [
            new DictItemView("t", "a", "A", null, 1, "a", 0, null, true, false, null),
            new DictItemView("t", "b", "B", "a", 2, "a/b", 0, null, true, false, null),
        ]);
        Assert(builder.Count == 1 && builder[0].Children.Count == 1, "BuildTree 应把子节点挂到父节点下");

        // 升级兼容：模拟 v14 数据库（字典表不存在）升级时自动建表、补种子，并到达最新 schema。
        database.Db.DbMaintenance.DropTable("ah_dict_items");
        database.Db.DbMaintenance.DropTable("ah_dict_types");
        database.SetMeta("schema.version", "14");
        database.Initialize();
        Assert(database.Db.DbMaintenance.IsAnyTable("ah_dict_types", false), "v14 → v16 应自动创建字典类型表");
        Assert(await database.GetMetaAsync("schema.version") == HarnessDatabase.SchemaVersion.ToString(),
            "升级后 schema.version 应为当前版本");
        await DatabaseConfigStore.SeedAsync(database, config, repoRoot);
        service.Invalidate();
        Assert((await service.GetItemsAsync("notification.level")).Count >= 3,
            "升级后重新种子应恢复内置字典项");

        // v15 → v16：既有 operator/viewer 缺少字典/参数授权时，Initialize 只补缺失行。
        List<string> viewerRoleIds = database.Db.Queryable<RoleEntity>()
            .Where(item => item.Name == "operator" || item.Name == "viewer")
            .Select(item => item.Id)
            .ToList();
        database.Db.Deleteable<RoleMenuEntity>()
            .Where(item => viewerRoleIds.Contains(item.RoleId) && configMenuCodes.Contains(item.MenuCode))
            .ExecuteCommand();
        database.SetMeta("schema.version", "15");
        database.Initialize();
        Assert(await database.GetMetaAsync("schema.version") == HarnessDatabase.SchemaVersion.ToString(),
            "v15 → 当前版本应更新 schema.version");
        foreach (RoleEntity role in database.Db.Queryable<RoleEntity>()
                     .Where(item => item.Name == "operator" || item.Name == "viewer")
                     .ToList())
        {
            int expected = role.Name == "viewer" ? 4 : 11;
            int actual = database.Db.Queryable<RoleMenuEntity>()
                .Count(item => item.RoleId == role.Id && configMenuCodes.Contains(item.MenuCode));
            Assert(actual == expected, $"v15 → v16 应为 {role.Name} 补授 {expected} 个字典/参数菜单");
        }
    }

    /// <summary>
    /// 系统参数模块：AES-GCM 加密落库、掩码读取、类型校验、缓存版本与热更新。
    /// </summary>
    private static async Task TestSystemParametersAsync(string workRoot, string repoRoot)
    {
        string directory = Path.Combine(workRoot, "param-module");
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, "param-test.db");
        DeleteSqlite(file);

        using HarnessDatabase database = HarnessDatabase.Create(new DatabaseOptions
        {
            Enabled = true,
            Provider = "sqlite",
            ConnectionString = "Data Source=param-test.db",
            AutoMigrate = true,
        }, directory);
        database.Initialize();

        HarnessConfig config = ConfigLoader.Load(null, repoRoot, validate: false);
        await DatabaseConfigStore.SeedAsync(database, config, repoRoot);

        var seedRepository = new SystemParameterRepository(database);
        List<SystemParameterEntity> seeded = await seedRepository.ListAllAsync();
        Assert(seeded.Count == 5, "系统参数种子应为 5 个");
        Assert(seeded.All(item => item.IsSystem && item.IsEditable), "内置参数应标记 IsSystem 且允许运行时修改");
        Assert(seeded.Count(item => item.ValueType == "secret") == 1, "内置参数应包含 1 个 secret 类型");

        SecretProtector protector = SecretProtector.FromSecret("self-test-param-secret");
        string cipher = protector.Protect("hello-secret");
        Assert(protector.IsProtected(cipher), "密文应带 enc:v1: 前缀");
        Assert(protector.Unprotect(cipher) == "hello-secret", "同密钥应能解密");
        Assert(protector.Unprotect("plain-value") == "plain-value", "历史明文应原样返回");
        bool failed = false;
        try
        {
            SecretProtector.FromSecret("other-secret").Unprotect(cipher);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            failed = true;
        }

        Assert(failed, "错误密钥解密应失败而不是静默返回密文");

        var service = new SystemParameterService(database, protector);
        await service.EnsureEncryptedAsync();

        var repository = new SystemParameterRepository(database);
        SystemParameterEntity secretRow = (await repository.FindAsync("integration.webhook.secret"))!;
        Assert(secretRow.Value is not null && secretRow.Value.StartsWith(SecretProtector.Prefix),
            "secret 参数应以密文落库");
        Assert(!secretRow.Value!.Contains("demo-webhook-secret", StringComparison.Ordinal),
            "数据库中不应出现敏感值明文");

        ParameterView? masked = await service.FindAsync("integration.webhook.secret");
        Assert(masked is not null && masked.Value == SecretProtector.Mask, "管理端读取敏感参数应脱敏");
        Assert(masked!.IsSecret && masked.Encrypted && masked.HasValue, "敏感参数应标记加密且有值");
        Assert(await service.GetStringAsync("integration.webhook.secret") == "demo-webhook-secret",
            "后端读取敏感参数应自动解密");

        int version = service.CacheInfo.Version;
        string? changedKey = null;
        service.Changed += key => changedKey = key;
        await service.UpdateAsync(
            "integration.webhook.secret",
            new ParameterInput(null, null, null, "secret", string.Empty, null, null, null),
            "self-test");
        Assert(await service.GetStringAsync("integration.webhook.secret") == "demo-webhook-secret",
            "secret 未提交新值时应保留原密文");
        await service.UpdateAsync(
            "integration.webhook.secret",
            new ParameterInput(null, null, null, "secret", "rotated-secret", null, null, null),
            "self-test");
        Assert(await service.GetStringAsync("integration.webhook.secret") == "rotated-secret",
            "提交新值后应重新加密并可解密");
        Assert(changedKey == "integration.webhook.secret", "参数变更应触发 Changed 事件");
        Assert(service.CacheInfo.Version > version, "参数写入后缓存版本应递增");

        ParameterView? updated = await service.UpdateAsync(
            "notifications.pageSize.default",
            new ParameterInput(null, null, null, "number", "33", null, null, null),
            "self-test");
        Assert(updated is not null && updated.Value == "33", "数值参数应保存新值");
        Assert(await service.GetIntAsync("notifications.pageSize.default", 20) == 33,
            "读取方无需重启即可拿到新值（热更新）");

        bool invalidRejected = false;
        try
        {
            await service.UpdateAsync(
                "notifications.pageSize.default",
                new ParameterInput(null, null, null, "number", "not-a-number", null, null, null),
                "self-test");
        }
        catch (InvalidOperationException)
        {
            invalidRejected = true;
        }

        Assert(invalidRejected, "number 类型非法值应被拒绝");
        Assert(SystemParameterService.ValidateValue("bool", "maybe") is not null, "bool 非法值应被拒绝");
        Assert(SystemParameterService.ValidateValue("json", "{oops}") is not null, "非法 JSON 应被拒绝");
        Assert(SystemParameterService.ValidateValue("json", "{\"a\":1}") is null, "合法 JSON 应通过");

        // 值类型拼错时必须报错：早期实现会先 NormalizeType 再校验，导致 bogus 被存成 string。
        bool badTypeRejected = false;
        try
        {
            await service.CreateAsync(
                new ParameterInput("self.test.badtype", "tests", "非法类型", "bogus", "x", null, false, true),
                "self-test");
        }
        catch (InvalidOperationException)
        {
            badTypeRejected = true;
        }

        Assert(badTypeRejected, "未知值类型应在写入前被拒绝，而不是静默归一化为 string");
        Assert(await service.FindAsync("self.test.badtype") is null, "被拒绝的非法类型参数不应落库");

        ParameterView created = await service.CreateAsync(
            new ParameterInput("self.test.flag", "tests", "自测开关", "bool", "true", "自测参数", true, true),
            "self-test");
        Assert(created.Key == "self.test.flag" && created.IsPublic, "新增自定义参数应成功");
        IReadOnlyList<PublicParameterView> publicItems = await service.ListPublicAsync();
        Assert(publicItems.Any(item => item.Key == "self.test.flag"), "公开参数应出现在前端可读列表");
        Assert(publicItems.All(item => item.ValueType != "secret"), "公开接口不应下发敏感参数");

        bool systemProtected = false;
        try
        {
            await service.DeleteAsync("notifications.pageSize.default");
        }
        catch (InvalidOperationException)
        {
            systemProtected = true;
        }

        Assert(systemProtected, "系统内置参数不允许删除");
        Assert(await service.DeleteAsync("self.test.flag"), "自定义参数应可删除");
        Assert(await service.FindAsync("self.test.flag") is null, "删除后不应再查到参数");
    }

    private static void DeleteSqlite(string path)
    {
        foreach (string suffix in new[] { string.Empty, "-wal", "-shm" })
        {
            string target = path + suffix;
            if (File.Exists(target))
            {
                File.Delete(target);
            }
        }
    }
}
