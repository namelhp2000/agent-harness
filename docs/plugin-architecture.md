# 插件架构与扩展指南

本文说明 AgentHarness 的插件化架构：四类可扩展能力（模型 Provider、工具、MCP 传输、技能来源）的接口契约、注册与发现机制、加载顺序、配置方式、最小实现与运维约束。

## 1. 设计目标

1. **开闭原则**：新增厂商 / 工具 / 传输 / 技能来源只新增实现与注册，不修改核心装配代码。
2. **统一注册表**：每类扩展点只有一个注册表和一个发现入口，避免 `switch` 分支散落在运行时。
3. **失败隔离**：单个插件初始化或创建工具失败只告警，不阻断宿主启动与其他能力。
4. **配置可覆盖**：插件注册的实现可以被配置选中；工具插件可按名称禁用；内置实现保持向后兼容。
5. **密钥不入库**：模型档案只保存密钥环境变量名，插件也不接触持久化密钥值。

## 2. 扩展点总览

| 扩展点 | 接口 | 注册表 | 内置实现 | 配置入口 |
| --- | --- | --- | --- | --- |
| 模型 Provider | `IModelProviderFactory` | `ModelProviderRegistry` | openai、azure-openai、deepseek、ollama、mock | `model.provider` / `models.<name>.provider` |
| 工具 | `IToolPlugin` | `ToolPluginRegistry` | 内置工具由 harness 装配器创建 | `tools.disabledPlugins` |
| MCP 传输 | `IMcpTransportFactory` | `McpTransportRegistry` | stdio、http | `mcpServers[].transport` |
| 技能来源 | `ISkillSource` | `SkillSourceRegistry` | directory、inline | `skills.sources[].type` |
| 插件入口 | `IHarnessPlugin` | `HarnessPluginHost` | — | `plugins.assemblies` / `plugins.directories` |

命名空间：

- 模型 Provider、工具插件、插件宿主：`AgentHarness.Hosting`
- MCP 传输：`AgentHarness.Core.Mcp`
- 技能来源：`AgentHarness.Core.Skills`

## 3. 加载与发现顺序

```
读取 appsettings / 环境变量
  → 数据库 seed 与覆盖（模型档案、智能体、工具、MCP、技能）
  → HarnessPluginHost.Load(config)：扫描程序集，调用 IHarnessPlugin.Configure
  → 配置校验：使用注册表判断 provider / transport / source 是否合法
  → 构建运行时：Provider 创建 ChatClient、工具插件产出工具、技能来源加载技能
```

**顺序很关键**：插件必须先于配置校验加载，否则自定义 provider 会被判定为非法；插件加载失败只记录告警并继续，配置校验仍会拦截真正不可用的引用。

发现入口：

- 进程内：`ModelProviderRegistry.List()`、`ToolPluginRegistry.List()`、`McpTransportRegistry.List()`、`SkillSourceRegistry.List()`。
- HTTP：`GET /api/admin/plugins` 返回四类注册项与已加载插件（含错误信息），供配置中心与运维排查使用。
- 启动日志：每个插件注册成功/失败都会输出 `plugin` 类别日志。

## 4. 插件入口 `IHarnessPlugin`

```csharp
public interface IHarnessPlugin
{
    string Name { get; }
    string Description { get; }
    string? Version => null;
    void Configure(HarnessPluginContext context);
}
```

`HarnessPluginContext` 只暴露四个注册方法和只读配置：

```csharp
context.RegisterModelProvider(factory);
context.RegisterToolPlugin(plugin);
context.RegisterMcpTransport(factory);
context.RegisterSkillSource(source);
```

同名注册会覆盖旧实现（大小写不敏感），因此热迭代时不需要重启进程以外的额外清理。

### 4.1 程序集加载配置

```json
{
  "plugins": {
    "enabled": true,
    "assemblies": [
      {
        "path": "plugins/AgentHarness.Plugin.Example.dll",
        "types": ["AgentHarness.Plugin.Example.ExamplePlugin"],
        "enabled": true,
        "required": false
      }
    ],
    "directories": ["plugins"]
  }
}
```

- `path` 相对仓库根或绝对路径；`types` 为空表示扫描程序集内全部 `IHarnessPlugin`。
- `required=true` 时程序集缺失会导致启动失败；默认缺失仅告警。
- `directories` 会扫描目录下所有 `*.dll`，适合把插件与依赖一起复制到 `plugins/`。
- 同一个程序集路径只加载一次；类型加载异常通过 `ReflectionTypeLoadException.Types` 尽力恢复。

## 5. 模型 Provider 扩展

### 5.1 接口

```csharp
public interface IModelProviderFactory
{
    string Name { get; }
    string Description { get; }
    bool RequiresApiKey { get; }
    bool IsOffline { get; }
    IReadOnlyList<string> Aliases => [];
    string? DefaultBaseUrl => null;
    IChatClient Create(ModelConnection connection, ModelSettings settings, IHarnessLogger logger);
}
```

- `RequiresApiKey=true` 且解析不到密钥时，运行时会回退到 `MockChatClient` 并输出告警，避免静默 401。
- `DefaultBaseUrl` 在配置 BaseUrl 为空时补齐；DeepSeek 还会把误填的 `api.openai.com` 纠正为官方地址。
- `Aliases` 让旧配置（如 `azure`、`openai-compatible`）继续可用。
- `Create` 拿到的是解析后的 `ModelConnection`（含端点、模型、密钥、密钥来源），不接触配置文件原文。

### 5.2 每智能体独立模型

模型档案与智能体解耦：

```json
{
  "models": {
    "deepseek": {
      "provider": "deepseek",
      "model": "deepseek-chat",
      "baseUrl": "https://api.deepseek.com/v1",
      "apiKeyEnv": "DEEPSEEK_API_KEY"
    },
    "local": {
      "provider": "ollama",
      "model": "qwen2.5",
      "baseUrl": "http://localhost:11434/v1"
    }
  },
  "agents": {
    "researcher": { "model": "deepseek" },
    "coder": { "model": "local" }
  }
}
```

密钥解析顺序：

1. `model.apiKeyEnv` 指定的环境变量；
2. `HARNESS_API_KEY`；
3. provider 专属变量（`OPENAI_API_KEY` / `DEEPSEEK_API_KEY` / `AZURE_OPENAI_API_KEY` / `OLLAMA_API_KEY`）；
4. 常见 OpenAI 兼容变量回退。

解析结果中的 `ApiKeySource` 只记录变量名，可通过 `/api/config` 与模型管理 API 查看，用于确认“这个智能体到底用了哪把密钥”。

### 5.3 自定义 Provider 示例

```csharp
public sealed class MyGatewayProvider : IModelProviderFactory
{
    public string Name => "my-gateway";
    public string Description => "企业内网 OpenAI 兼容网关";
    public bool RequiresApiKey => true;
    public bool IsOffline => false;
    public string? DefaultBaseUrl => "https://llm.internal.example/v1";

    public IChatClient Create(ModelConnection connection, ModelSettings settings, IHarnessLogger logger)
    {
        var options = new OpenAiCompatibleOptions
        {
            Provider = this.Name,
            Model = connection.Model,
            BaseUrl = connection.BaseUrl,
            ApiKey = connection.ApiKey,
            ApiVersion = connection.ApiVersion,
            Timeout = TimeSpan.FromSeconds(settings.TimeoutSeconds),
        };
        return new OpenAiCompatibleChatClient(options, logger);
    }
}
```

注册后即可在模型档案中写 `"provider": "my-gateway"`；配置校验、前端厂商下拉与 `/api/admin/models` 都会自动包含它。

## 6. 工具插件扩展

### 6.1 接口与上下文

```csharp
public interface IToolPlugin
{
    string Name { get; }
    string Description { get; }
    string Category { get; }
    bool IsEnabled(ToolPluginContext context) => true;
    IEnumerable<AITool> CreateTools(ToolPluginContext context);
}
```

`ToolPluginContext` 提供 `Config`、`Agent`、`Profile`、`WorkspaceRoot` 与 `Logger`，插件可据此按档案决定是否暴露工具。

装配规则：

1. 插件工具进入 `HarnessOptions.ExtraTools`，与文件/命令/HTTP/时间/MCP 工具处于同一工具表；
2. 统一参与智能体 `tools.include / exclude / excludeCategories` 过滤；
3. 统一参与审批策略与 plan 模式拦截（由工具的 `Category` 与 `RequiresApproval` 决定）；
4. `tools.disabledPlugins` 可按名称关闭插件，插件仍会被发现但不会产出工具；
5. 单个插件抛异常只影响自身，不影响其他工具。

### 6.2 示例

```csharp
public sealed class DatabaseToolPlugin : IToolPlugin
{
    public string Name => "database-tools";
    public string Description => "只读 SQL 查询";
    public string Category => "database";

    public bool IsEnabled(ToolPluginContext context)
        => context.Config.Tools.DisabledPlugins.All(name => name != this.Name);

    public IEnumerable<AITool> CreateTools(ToolPluginContext context)
    {
        yield return AIFunctionFactory.Create(
            (string sql) => Query(sql),
            "db_query",
            "执行只读查询。",
            requiresApproval: true,
            category: "database");
    }
}
```

## 7. MCP 传输扩展

```csharp
public interface IMcpTransportFactory
{
    string Name { get; }
    string Description { get; }
    Task<IMcpTransport> CreateAsync(McpServerConfig config, IHarnessLogger logger, CancellationToken cancellationToken);
}

public interface IMcpTransport : IAsyncDisposable
{
    bool IsAlive { get; }
    Task<JsonElement> SendRequestAsync(string method, object? parameters, CancellationToken cancellationToken);
    Task SendNotificationAsync(string method, object? parameters, CancellationToken cancellationToken);
}
```

- 内置 `stdio`（本地子进程 + 换行分隔 JSON-RPC）与 `http`（Streamable HTTP，JSON/SSE）。
- `McpClient.ConnectAsync` 只按 `config.Transport` 查表；未知传输会返回可用列表并抛出明确异常。
- 自定义传输（WebSocket、命名管道、消息队列）只需实现 JSON-RPC 收发，协议语义（initialize/tools/resources/prompts）由 `McpClient` 复用。
- 配置校验会调用 `McpTransportRegistry`，因此插件注册后 `transport` 名称立即可用。

## 8. 技能来源扩展

```csharp
public interface ISkillSource
{
    string Type { get; }
    string Description { get; }
    Task<IReadOnlyList<AgentSkill>> LoadAsync(SkillSourceContext context, CancellationToken cancellationToken = default);
}
```

- 内置 `directory`：递归扫描 `**/SKILL.md`（Agent Skills 目录格式）。
- 内置 `inline`：正文来自配置，不需要文件系统。
- 配置：

```json
{
  "skills": {
    "sources": [
      { "type": "directory", "path": "skills", "enabled": true },
      { "type": "my-registry", "path": "", "options": { "endpoint": "https://skills.internal/api" } }
    ]
  }
}
```

- `SkillSourceContext.Request.Options` 是插件自定义参数字典，宿主不解释其含义。
- 加载器可以是异步的（Git、HTTP 注册表、对象存储），运行时在装配阶段 `await`，单个来源失败只影响该来源。
- 技能加载后仍统一走 `include / exclude` 过滤、渐进披露、资源读取与脚本审批。

### 8.1 示例

```csharp
public sealed class HttpSkillSource : ISkillSource
{
    public string Type => "http-registry";
    public string Description => "从技能注册表按需拉取 SKILL.md";

    public async Task<IReadOnlyList<AgentSkill>> LoadAsync(
        SkillSourceContext context, CancellationToken cancellationToken = default)
    {
        string? endpoint = context.Request.Options.GetValueOrDefault("endpoint");
        if (string.IsNullOrWhiteSpace(endpoint)) return [];
        // 拉取清单 → 下载到本地缓存目录 → 调用 AgentSkillsSource.LoadSkill
        return await DownloadAndLoadAsync(endpoint, cancellationToken);
    }
}
```

## 9. 最小完整插件

```csharp
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Mcp;
using AgentHarness.Core.Skills;
using AgentHarness.Hosting;

public sealed class ExamplePlugin : IHarnessPlugin
{
    public string Name => "example";
    public string Description => "演示四类扩展点";
    public string? Version => "1.0.0";

    public void Configure(HarnessPluginContext context)
    {
        context.RegisterModelProvider(new MyGatewayProvider());
        context.RegisterToolPlugin(new DatabaseToolPlugin());
        context.RegisterMcpTransport(new NamedPipeTransportFactory());
        context.RegisterSkillSource(new HttpSkillSource());
        context.Logger.Info("plugin", "example 插件已注册 4 类扩展点。");
    }
}
```

打包：

```bash
dotnet publish plugins/Example -c Release
cp -r plugins/Example/bin/Release/net11.0/* plugins/
```

`plugins/` 位于仓库根时无需修改配置（默认 `plugins.directories`），启动日志与 `GET /api/admin/plugins` 会显示加载结果。

## 10. 安全与运维约束

| 风险 | 控制 |
| --- | --- |
| 不可信程序集 | 只从配置声明的路径/目录加载；生产环境限制目录写权限，配合容器运行 |
| 插件持有密钥 | 插件只接收解析后的连接对象；禁止将密钥写入日志或配置快照 |
| 插件导致启动失败 | 默认非必需；单个插件初始化异常被捕获并记录到发现结果 |
| 工具越权 | 插件工具同样受 include/exclude、类别排除、审批与 plan 模式约束 |
| 技能来源不可信 | 技能脚本默认需审批；路径读取限制在技能目录内 |
| 热更新 | 配置保存会重建运行时，但插件程序集在进程启动时加载；升级插件需重启进程 |

## 11. 与 agent-framework 的对应

| agent-framework 概念 | 本项目 |
| --- | --- |
| Chat client 工厂/中间件 | `IChatClient` + `IModelProviderFactory` 注册表 |
| 工具注册 | `AITool` + `IToolPlugin` 注册表 |
| MCP client transport | `McpClient` + `IMcpTransportFactory` 注册表 |
| Agent Skills 发现 | `ISkillSource` 注册表（directory/inline/mcp/class） |
| 类技能 | `IAgentClassSkill` + `ClassSkillRegistry`（程序集自动发现或显式注册） |
| 后台子 Agent | `IBackgroundAgentHost` + `BackgroundAgentsProvider` |
| 插件组合 | `IHarnessPlugin` + `HarnessPluginHost` |

差异：本项目把插件生命周期放在宿主装配层（`Hosting`），运行时核心（`Core`）只依赖接口，因此可以直接在 CLI 与 Web 之间复用同一套插件。

## 12. 类技能与 MCP 技能源（扩展指南）

### 12.1 用 C# 类定义技能

```csharp
[AgentSkill(Name = "release-notes", Description = "生成发布说明")]
public sealed class ReleaseNotesSkill : IAgentClassSkill
{
    public string Name => "release-notes";
    public string Description => "生成发布说明";
    public string Body => "# 发布说明\n...";
    public IReadOnlyList<string> Resources => ["references/template.md"];
    public IReadOnlyList<string> Scripts => ["scripts/check.sh"];

    public Task<string> ReadResourceAsync(string path, CancellationToken ct = default)
        => Task.FromResult(path switch
        {
            "references/template.md" => "# 模板",
            _ => throw new FileNotFoundException(path),
        });

    public Task<string> RunScriptAsync(string script, string arguments, CancellationToken ct = default)
        => Task.FromResult($"已执行 {script} {arguments}");
}
```

- 插件程序集被 `HarnessPluginHost` 加载时会自动扫描并注册所有 `IAgentClassSkill` 实现（无需 `IHarnessPlugin`）。
- 也可以在插件里显式注册：`context.RegisterClassSkill(new ReleaseNotesSkill(), overwrite: true)`。
- 配置中启用：`"skills": { "sources": [{ "type": "class", "options": { "names": "*" } }] }`。
- 资源与脚本通过 `ISkillContentProvider` 访问，`run_skill_script` 仍需审批；`skills.enableScripts=false` 时不暴露脚本工具。
- 完整示例见 `plugins/AgentHarness.SamplePlugin`。

### 12.2 为 MCP 服务器提供技能

服务器实现以下工具之一即可被 `McpSkillSource` 发现（工具名可在 `options` 覆盖）：

| 工具 | 入参 | 返回 |
| --- | --- | --- |
| `skills_list` | `{}` | `{"skills":[{ "name", "description", "body"?, "resources":[], "scripts":[] }]}` |
| `skills_load` | `{ "name": "..." }` | Markdown 正文 |
| `skills_resource` | `{ "name", "path" }` | 资源/脚本内容 |
| `skills_script` | `{ "name", "script", "arguments" }` | 脚本输出 |

- 没有 `skills_list` 时回退到 MCP 资源：`skill://<name>/SKILL.md` 及同名的 `references/`、`scripts/`。
- 技能服务器可以不在档案的 `mcpServers` 中：工厂会按需连接且只用于技能内容，不暴露其工具。
- 安全边界：路径不能逃逸（拒绝 `..`、绝对路径、`:`）；脚本执行仍由 harness 统一审批。
- 示例：`mcp-servers/AgentHarness.DemoMcpServer` 提供 `demo-mcp-skill`（列表/正文/资源/脚本四个工具）。

### 12.3 后台智能体扩展

- 插件可注册自定义 `IBackgroundAgentHost` 并通过 `HarnessOptions.BackgroundAgentHost` 接入（Web/CLI 默认使用进程内 `BackgroundAgentManager`）。
- 若要把任务表持久化或分发到远端，实现同一接口即可，工具面与前端 API 无需改动。
