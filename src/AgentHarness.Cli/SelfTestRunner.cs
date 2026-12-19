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

/// <summary>离线自测：覆盖工具循环、审批、路径安全、技能、MCP、会话持久化、压缩、流式。</summary>
internal static partial class SelfTestRunner
{
    private static readonly List<(string Name, bool Passed, string Detail)> Results = [];

    public static async Task<int> RunAsync(string repoRoot, IHarnessLogger logger)
    {
        Ansi.Line("== Agent Harness 自测（离线，无需模型密钥）==", ConsoleColor.Cyan);
        string workRoot = Path.Combine(Path.GetTempPath(), "agent-harness-selftest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(workRoot);
        Ansi.Line($"临时工作区：{workRoot}", ConsoleColor.DarkGray);

        try
        {
            await RunTestAsync("工具循环：模型 -> 工具 -> 结果回填 -> 最终回答", () => TestToolLoopAsync(workRoot, logger));
            await RunTestAsync("工具并行：只读调用并发执行并按序回填", () => TestToolParallelAsync(workRoot, logger));
            await RunTestAsync("工具重试：只读瞬时失败后成功", () => TestToolRetryAsync(workRoot, logger));
            await RunTestAsync("工具超时：取消并按错误回填", () => TestToolTimeoutAsync(workRoot, logger));
            await RunTestAsync("工具异常：类型与信息按错误回填", () => TestToolErrorAsync(workRoot, logger));
            await RunTestAsync("工具过滤：未绑定工具不可见且强行调用被拒绝", () => TestUnboundToolRejectedAsync(workRoot, logger));
            await RunTestAsync("历史修复：工具调用超限/中断后补齐结果", () => TestToolLimitHistoryAsync(workRoot, logger));
            await RunTestAsync("运行中压缩：模型调用前按预算收敛历史", () => TestMidRunCompactionAsync(workRoot, logger));
            await RunTestAsync("项目规则：AGENTS.md / CLAUDE.md 分层注入", () => TestProjectRulesAsync(workRoot, logger));
            await RunTestAsync("编辑工具：精确替换 / 多匹配拒绝 / diff 预览", () => TestEditFileAsync(workRoot));
            await RunTestAsync("斜杠命令：匹配 / 参数展开 / 未知命令不误判", TestCommandsAsync);
            await RunTestAsync("hooks：默认关闭 / 工具匹配 / abort 中止", () => TestHooksAsync(workRoot, logger));
            await RunTestAsync("仓库地图：结构摘要与限制", () => TestRepoMapAsync(workRoot));
            await RunTestAsync("文件级回退：快照 / 外部修改跳过 / 新建删除", () => TestFileSnapshotsAsync(workRoot));
            await RunTestAsync("审批拒绝：写文件被策略拦截", () => TestApprovalDenyAsync(workRoot, logger));
            await RunTestAsync("审批允许：写文件成功落盘", () => TestApprovalApproveAsync(workRoot, logger));
            await RunTestAsync("路径安全：阻止逃逸工作区", () => TestPathEscapeAsync(workRoot, logger));
            await RunTestAsync("技能：渐进披露 + 资源读取 + 脚本执行", () => TestSkillsAsync(repoRoot, logger));
            await RunTestAsync("技能脚本编码：UTF-8 / cp936 模拟 / emoji / 截断", () => TestSkillScriptEncodingAsync(workRoot, logger));
            await RunTestAsync("MCP：连接 / 工具 / 资源 / 提示词", () => TestMcpAsync(repoRoot, logger));
            await RunTestAsync("MCP 工具接入 Agent 循环", () => TestMcpInAgentAsync(repoRoot, workRoot, logger));
            await RunTestAsync("会话持久化：历史与待办状态恢复", () => TestSessionPersistenceAsync(workRoot, logger));
            await RunTestAsync("TodoProvider：Mock 驱动待办创建与状态注入", () => TestTodoAsync(workRoot, logger));
            await RunTestAsync("异步工具：run_skill_script 结果回填", () => TestAsyncToolAsync(repoRoot, workRoot, logger));
            await RunTestAsync("AgentModeProvider：plan 模式拦截写操作", () => TestAgentModeAsync(workRoot, logger));
            await RunTestAsync("历史压缩：超阈值自动裁剪", () => TestCompactionAsync(workRoot, logger));
            await RunTestAsync("流式输出：增量文本聚合", () => TestStreamingAsync(workRoot, logger));
            await RunTestAsync("运行中插话：末轮响应后到达仍追加一轮", () => TestInjectionAfterRoundAsync(workRoot, logger));
            await RunTestAsync("流式取消：已输出的部分回复写回历史", () => TestPartialStreamAsync(workRoot, logger));
            await RunTestAsync("配置 v2：多模型 / 多档案 / 工具过滤解析", () => TestConfigV2Async(workRoot, logger));
            await RunTestAsync("配置继承：全局工具/技能/指令 → 档案覆盖", () => TestConfigInheritanceAsync(workRoot));
            await RunTestAsync("配置校验：非法 provider / 未知模型被拦截", () => TestConfigValidationAsync());
            await RunTestAsync("工具开关与过滤：写/删/时间/HTTP 可配置", () => TestToolTogglesAsync(workRoot, logger));
            await RunTestAsync("内联技能与技能白名单", () => TestInlineSkillsAsync(workRoot, logger));
            await RunTestAsync("技能绑定模型：迁移映射 + 系统工具不被误关", () => TestSkillBindingModelAsync(workRoot, logger));
            await RunTestAsync("技能导入：zip 包 -> 发现 -> 资源/脚本", () => TestSkillImportAsync(workRoot));
            await RunTestAsync("多智能体隔离：MCP none 与按档案选择", TestMcpIsolationAsync);
            await RunTestAsync("MCP 工具白/黑名单 + 资源/提示词工具化", () => TestMcpSelectionAsync(repoRoot, workRoot, logger));
            await RunTestAsync("MCP Streamable HTTP 传输", () => TestMcpHttpAsync(logger));
            await RunTestAsync("MCP 进程崩溃 → 状态检测 → 按需重连 → 工具再调用", () => TestMcpReconnectAsync(repoRoot, logger));
            await RunTestAsync("MCP stdio 安全边界：shell/换行/cwd 校验", () => TestMcpCommandValidationAsync(logger));
            await RunTestAsync("MCP Windows 命令解析：PATHEXT / 空格路径 / cmd.exe 包装", TestMcpCommandResolutionAsync);
            await RunTestAsync("MCP 缺必需 env：可读错误且不拉起进程", () => TestMcpEnvironmentGuardAsync(logger));
            await RunTestAsync("MCP 敏感 env：加密落库 / 接口掩码 / 占位符保留", () => TestMcpSecretProtectionAsync(logger));
            await RunTestAsync("MCP 输出上限截断", () => TestMcpOutputTruncationAsync(repoRoot, logger));
            await RunTestAsync("MCP 共享连接宿主：引用计数 + 失败缓存", () => TestMcpHostSharingAsync(repoRoot, logger));
            await RunTestAsync("摘要压缩：移除旧消息并插入摘要", () => TestSummarizingCompactionAsync(workRoot, logger));
            await RunTestAsync("工具结果压缩：优先裁剪冗长结果", () => TestToolResultCompactionAsync(workRoot, logger));
            await RunTestAsync("运行中消息注入 + 事件", () => TestMessageInjectionAsync(workRoot, logger));
            await RunTestAsync("逐步检查点：每个步骤回调持久化", () => TestCheckpointAsync(workRoot, logger));
            await RunTestAsync("审批规则：允许/拒绝优先于模式 + 持久化", () => TestApprovalRulesAsync(workRoot, logger));
            await RunTestAsync("评测循环 LoopAgent：失败重试后放行", () => TestLoopAgentAsync(workRoot, logger));
            await RunTestAsync("档案初始 plan 模式：运行时拦截写操作", () => TestInitialPlanModeAsync(workRoot, logger));
            await RunTestAsync("Shell 允许命令 / HTTP 允许主机限制", () => TestToolGuardsAsync(workRoot, logger));
            await RunTestAsync("会话存储：file / memory 可配置", () => TestSessionStoreSelectionAsync(workRoot));
            await RunTestAsync("配置诊断 JSON：包含 agents 且无密钥", () => TestConfigJsonAsync());
            await RunTestAsync("数据库：建表 / 实体 CRUD / 事务 / 配置覆盖", () => TestDatabaseAsync(workRoot, repoRoot));
            await RunTestAsync("数据库：会话 store=database 写入与恢复", () => TestDatabaseSessionStoreAsync(workRoot));
            await RunTestAsync("配置：环境变量与 appsettings.{环境}.json 覆盖", () => TestConfigOverlayAsync(repoRoot));
            await RunTestAsync("配置：Ollama provider 默认模型 / baseUrl / 环境变量", TestOllamaConfigAsync);
            await RunTestAsync("模型 Provider 注册表：内置厂商 / 别名 / apiKeyEnv 密钥引用", TestModelProviderRegistryAsync);
            await RunTestAsync("插件加载：模型 / 工具 / MCP 传输 / 技能来源四类扩展点", () => TestPluginLoadingAsync(workRoot, logger));
            await RunTestAsync("技能文件浏览：文件树 / 内容预览 / 路径逃逸防护", () => TestSkillBrowserAsync(workRoot, logger));
            await RunTestAsync("MCP 传输注册表：内置 stdio/http 与未知传输拒绝", TestMcpTransportRegistryAsync);
            await RunTestAsync("模型档案入库：seed / 更新 / 默认切换 / Apply", () => TestModelDatabaseAsync(workRoot, repoRoot));
            await RunTestAsync("可观测性：运行事件写入 JSONL 审计日志", () => TestObservabilityAsync(workRoot, logger));
            await RunTestAsync("抽象契约：GetService / RunContext / 会话版本 / 状态键冲突", () => TestAgentContractsAsync(workRoot, logger));
            await RunTestAsync("压缩策略：上下文窗口钳制 + pipeline 组合", TestCompactionPipelineAsync);
            await RunTestAsync("遥测：OTLP/HTTP 批量导出 span", TestOtlpExportAsync);
            await RunTestAsync("认证与 RBAC：默认 admin / 强制改密 / 令牌失效 / 角色权限", () => TestAuthAsync(workRoot, repoRoot));
            await RunTestAsync("后台智能体：派生 / 并发 / 超时 / 取消 / 深度限制", () => TestBackgroundAgentsAsync(logger));
            await RunTestAsync("MCP 技能源：列表 / 正文 / 资源 / 脚本 / 降级", () => TestMcpSkillSourceAsync(repoRoot, logger));
            await RunTestAsync("类技能：注册 / 发现 / 插件程序集 / 审批一致", () => TestClassSkillsAsync(repoRoot, logger));
            await RunTestAsync("新功能配置校验：后台限制与 MCP 技能源", TestNewFeatureConfigAsync);
            await RunTestAsync("种子数据：空库 / 幂等 / 保留用户修改 / force 重置", () => TestSeedAsync(workRoot, repoRoot, logger));
            await RunTestAsync("种子分层：minimal / standard / demo / 损坏文件报错", () => TestSeedProfilesAsync(workRoot, repoRoot, logger));
            await RunTestAsync("npx MCP 种子：默认停用 / 占位符 / 同名用户配置不被接管", () => TestNpxMcpSeedsAsync(workRoot, repoRoot, logger));
            await RunTestAsync("代码种子：发现 / 幂等 / force / IgnoreUpdateSeed / 校验", () => TestCodeSeedsAsync(workRoot, repoRoot, logger));
            await RunTestAsync("初始管理员密码：环境变量 / 配置 / 随机文件 / 弱密码 / 策略边界", () => TestAdminPasswordAsync(workRoot, repoRoot, logger));
            await RunTestAsync("SQL Server 映射静态审计：文本列/默认值/索引宽度", TestSqlServerMappingAsync);
            await RunTestAsync("SQL Server DDL 静态审计：默认值/对象名/约束名", TestSqlServerDdlAsync);
            await RunTestAsync("日志脱敏：JSON / 文本 / 查询串与截断", TestLogMaskingAsync);
            await RunTestAsync("日志中心：异步落库 / 过滤 / 分页 / 清理", () => TestLogStoreAsync(workRoot, logger));
            await RunTestAsync("站内通知：公告/告警读写、去重、过期与目标范围", () => TestNotificationsAsync(workRoot, logger));
            await RunTestAsync("字典配置：种子 / 树形 / 缓存失效 / 内置回退", () => TestDictionaryAsync(workRoot, repoRoot));
            await RunTestAsync("系统参数：AES 加密 / 掩码 / 类型校验 / 热更新", () => TestSystemParametersAsync(workRoot, repoRoot));
            await RunTestAsync("日志配置：级别 / 队列 / 保留天数校验与覆盖", () => TestLogConfigAsync(repoRoot));
            await RunTestAsync("思考解析：OpenAI/DeepSeek/Anthropic 字段与正文分离", TestReasoningParsingAsync);
            await RunTestAsync("思考流式：reasoning_delta 顺序与聚合 + Anthropic 事件", TestReasoningStreamingAsync);
            await RunTestAsync("思考事件：ReasoningDeltaEvent 先于正文并写入历史", () => TestReasoningEventsAsync());
            await RunTestAsync("思考开关：agent.showReasoning 与档案覆盖 / 启动校验", () => { TestReasoningConfig(); return Task.CompletedTask; });
            await RunTestAsync("思考持久化：会话序列化恢复思考与图片", () => { TestReasoningPersistence(); return Task.CompletedTask; });
            await RunTestAsync("多模态校验：MIME / 大小 / 数量 / 文件头 / 视觉能力", () => { TestMultimodalValidation(); return Task.CompletedTask; });
            await RunTestAsync("多模态请求：content array 构造与思考不回传", () => TestMultimodalRequestAsync());
            await RunTestAsync("多模态 Mock：收到图片的演示回答", () => TestMockMultimodalAsync());
            await RunTestAsync("反问判定：规则命中 / 缺槽短路 / 自定义规则", TestElicitationDetectorAsync);
            await RunTestAsync("反问前置：暂停 -> 回答 -> 同轮继续并写入历史", () => TestElicitationPreflightAsync(workRoot, logger));
            await RunTestAsync("反问工具：ask_user 挂起与工具结果回填", () => TestElicitationToolAsync(workRoot, logger));
            await RunTestAsync("反问超时：未回答结束本轮且不调用模型", () => TestElicitationTimeoutAsync(logger));
            await RunTestAsync("反问关闭：不判定 / 不提问 / 直接回答", () => TestElicitationDisabledAsync(logger));
            await RunTestAsync("反问 schema：必填 / 多选上限 / 选项合法性 / 长度 / 规范化", TestElicitationSchemaAsync);
            await RunTestAsync("反问工具兜底：乱填参数 / 空问题 / 关闭时不提问", () => TestElicitationToolGuardsAsync(logger));
            await RunTestAsync("反问其他项：必填 / 计数 / 单选互斥 / 长度 / 组合文本", TestElicitationOtherAsync);
            await RunTestAsync("反问四形态：纯文本 / 单选 / 多选 / 带其他的工具归一化", () => TestElicitationFormsAsync(logger));
            await RunTestAsync("user input 多题：单选/多选/文本/确认 + 逐题答案与检查点", () => TestUserInputMultiQuestionAsync(logger));
            await RunTestAsync("user input 校验：未知题型/重复选项/缺题/可选空答案", TestUserInputValidationAsync);
            await RunTestAsync("工具名解析：空名/迟到分片/分片拼接/legacy function_call", TestToolNameParsingAsync);
            await RunTestAsync("工具名兜底：空名与未知名拒绝执行且错误可读", () => TestToolNameRejectionAsync(logger));
            await RunTestAsync("工具名端到端：空名不崩溃 / ask_user 恢复 / legacy 执行", () => TestToolNameEndToEndAsync(logger));
            await RunTestAsync("技能脚本边界：成功/非零退出/超时终止/非法 JSON/路径穿越/无网络", () => TestSkillScriptRuntimeAsync(workRoot, logger));
            await RunTestAsync("工具契约：未知工具/参数错误/超时/拒绝的状态与错误码", () => TestToolContractAsync(workRoot, logger));
            await RunTestAsync("工具契约：大输出截断元数据", () => TestToolContractTruncationAsync(workRoot, logger));
            await RunTestAsync("运行预算：超时收尾并保留可重放历史", () => TestRunBudgetAsync(workRoot, logger));
            await RunTestAsync("上下文预算：请求明细与压缩原因事件", () => TestContextBudgetEventAsync(workRoot, logger));
            await RunTestAsync("planner 能力：不静态裁剪工具，execute 后可执行脚本", TestPlannerCapabilitySeedAsync);
        }
        finally
        {
            try
            {
                Directory.Delete(workRoot, true);
            }
            catch (IOException)
            {
                // 临时目录清理失败可忽略。
            }
        }

        int passed = Results.Count(r => r.Passed);
        Ansi.Line($"\n结果：{passed}/{Results.Count} 通过", passed == Results.Count ? ConsoleColor.Green : ConsoleColor.Red);
        return passed == Results.Count ? 0 : 1;
    }

    private static async Task RunTestAsync(string name, Func<Task> body)
    {
        try
        {
            await body().ConfigureAwait(false);
            Results.Add((name, true, string.Empty));
            Ansi.Line($"  ✓ {name}", ConsoleColor.Green);
        }
        catch (Exception ex)
        {
            Results.Add((name, false, ex.Message));
            Ansi.Line($"  ✗ {name}", ConsoleColor.Red);
            Ansi.Line($"    {ex.GetType().Name}: {ex.Message}", ConsoleColor.DarkRed);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static HarnessOptions BaseOptions(string workRoot, IToolApprovalPolicy approval, bool skills = false)
        => new()
        {
            WorkspaceRoot = workRoot,
            EnableSkills = skills,
            EnableMemory = false,
            EnableTodo = false,
            EnableHttpTool = false,
            EnableShellTool = false,
            // 自测工作区没有项目规则文件；需要验证时由用例显式开启，避免扫描 /tmp 的无关文件。
            EnableProjectRules = false,
            ApprovalPolicy = approval,
        };

    private static FunctionCallContent Call(string toolName, object arguments)
    {
        string json = JsonSerializer.Serialize(arguments);
        return new FunctionCallContent("call_" + Guid.NewGuid().ToString("N")[..8], toolName, JsonDocument.Parse(json).RootElement.Clone(), json);
    }

}
