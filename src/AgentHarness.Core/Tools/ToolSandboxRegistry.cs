using AgentHarness.Abstractions.Tools;

namespace AgentHarness.Core.Tools;

/// <summary>沙箱创建参数（来自配置，路径已解析为绝对路径）。</summary>
public sealed record ToolSandboxContext(
    string RootDirectory,
    IReadOnlyCollection<string> EnvironmentWhitelist,
    int MaxStdoutChars,
    int MaxStderrChars,
    TimeSpan DefaultTimeout,
    TimeSpan MaxTimeout);

/// <summary>
/// 可插拔沙箱工厂注册表：
/// 内置 "process" 为进程级受控实现；插件可用 <see cref="Register"/> 注册自定义实现（如容器/远程隔离），
/// 配置 tools.sandbox.implementation=custom + customProvider=注册名 即可切换。
/// </summary>
public static class ToolSandboxRegistry
{
    public const string Process = "process";

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Func<ToolSandboxContext, IToolSandbox>> Factories =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>当前可用实现名（process 始终存在）。</summary>
    public static IReadOnlyList<string> Names
    {
        get
        {
            lock (Gate)
            {
                return [Process, .. Factories.Keys.OrderBy(name => name, StringComparer.Ordinal)];
            }
        }
    }

    public static void Register(string name, Func<ToolSandboxContext, IToolSandbox> factory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(factory);
        string key = name.Trim();
        if (string.Equals(key, Process, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("内置实现 process 不允许被覆盖。", nameof(name));
        }

        lock (Gate)
        {
            Factories[key] = factory;
        }
    }

    public static bool IsRegistered(string name)
    {
        lock (Gate)
        {
            return Factories.ContainsKey(name.Trim());
        }
    }

    /// <summary>创建沙箱；自定义实现未注册时返回 null（调用方按配置校验失败处理）。</summary>
    public static IToolSandbox? Create(string implementation, string? customProvider, ToolSandboxContext context)
    {
        if (string.Equals(implementation, Process, StringComparison.OrdinalIgnoreCase))
        {
            return new ProcessToolSandbox(new ProcessToolSandboxOptions
            {
                RootDirectory = context.RootDirectory,
                DefaultTimeout = context.DefaultTimeout,
                MaxTimeout = context.MaxTimeout,
                MaxStdoutChars = context.MaxStdoutChars,
                MaxStderrChars = context.MaxStderrChars,
                EnvironmentWhitelist = new HashSet<string>(context.EnvironmentWhitelist, StringComparer.OrdinalIgnoreCase),
            });
        }

        Func<ToolSandboxContext, IToolSandbox>? factory;
        lock (Gate)
        {
            if (string.IsNullOrWhiteSpace(customProvider) ||
                !Factories.TryGetValue(customProvider.Trim(), out factory))
            {
                return null;
            }
        }

        return factory(context);
    }
}
