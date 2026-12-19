using System.Text.Json;

namespace AgentHarness.Abstractions.Tools;

/// <summary>所有可被模型调用的工具的基类。</summary>
public abstract class AITool
{
    public abstract string Name { get; }

    public virtual string? Description { get; }

    /// <summary>参数的 JSON Schema（object 类型）。无参数时返回空 object schema。</summary>
    public virtual JsonElement JsonSchema => JsonSchemaFactory.EmptyObjectSchema;

    /// <summary>是否需要在执行前获得人工/策略审批。写操作与命令执行默认需要审批。</summary>
    public virtual bool RequiresApproval => false;

    /// <summary>工具分类，用于审批策略与展示（如 mcp / file / shell / skill）。</summary>
    public virtual string Category => "general";

    /// <summary>
    /// 系统工具：由运行时按能力可见性自动注入（如技能工具），不进入用户可配置的工具清单，
    /// 也不受档案/全局工具白名单与黑名单影响；只能通过对应模块开关整体启停。
    /// </summary>
    public virtual bool IsSystem => false;

    /// <summary>
    /// 是否允许与其他工具并行执行。只有明确无共享状态、无副作用的只读工具才应返回 true；
    /// 默认 false，避免写文件、命令执行、会话状态类工具在并行批次中互相干扰。
    /// </summary>
    public virtual bool IsParallelSafe => false;

    /// <summary>
    /// 工具是否必须经 <see cref="IToolSandbox"/> 契约执行（命令、脚本等会启动子进程的工具）。
    /// 为 true 时运行时在缺少沙箱实现的情况下拒绝执行，而不是退化成不受控的 Process.Start。
    /// </summary>
    public virtual bool RequiresSandbox => false;

    public override string ToString() => this.Name;
}

/// <summary>工具调用的参数包。</summary>
public sealed class AIFunctionArguments : Dictionary<string, object?>
{
    public AIFunctionArguments()
        : base(StringComparer.OrdinalIgnoreCase)
    {
    }

    public AIFunctionArguments(IDictionary<string, object?> values)
        : base(values, StringComparer.OrdinalIgnoreCase)
    {
    }

    /// <summary>原始 JSON 参数，供需要自行解析的工具使用。</summary>
    public JsonElement Raw { get; set; }

    /// <summary>本轮运行可用的服务（会话、日志、取消令牌等），由运行时注入。</summary>
    public IServiceProvider? Services { get; set; }
}

/// <summary>具体可执行的函数工具。</summary>
public sealed class AIFunction : AITool
{
    private readonly Func<AIFunctionArguments, CancellationToken, ValueTask<object?>> _invoker;

    public AIFunction(
        string name,
        string? description,
        JsonElement jsonSchema,
        Func<AIFunctionArguments, CancellationToken, ValueTask<object?>> invoker,
        bool requiresApproval = false,
        string category = "general",
        bool parallelSafe = false,
        bool isSystem = false,
        bool requiresSandbox = false)
    {
        this.Name = name;
        this.Description = description;
        this.JsonSchemaValue = jsonSchema;
        this.RequiresApproval = requiresApproval;
        this.Category = category;
        this.IsParallelSafe = parallelSafe;
        this.IsSystem = isSystem;
        this.RequiresSandbox = requiresSandbox;
        this._invoker = invoker;
    }

    public override string Name { get; }

    public override string? Description { get; }

    public override bool RequiresApproval { get; }

    public override string Category { get; }

    public override bool IsParallelSafe { get; }

    public override bool IsSystem { get; }

    public override bool RequiresSandbox { get; }

    public JsonElement JsonSchemaValue { get; }

    public override JsonElement JsonSchema => this.JsonSchemaValue;

    public ValueTask<object?> InvokeAsync(AIFunctionArguments arguments, CancellationToken cancellationToken = default)
        => this._invoker(arguments, cancellationToken);
}

/// <summary>JSON Schema 辅助工具。</summary>
public static class JsonSchemaFactory
{
    public static JsonElement EmptyObjectSchema { get; } = JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone();

    public static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();
}
