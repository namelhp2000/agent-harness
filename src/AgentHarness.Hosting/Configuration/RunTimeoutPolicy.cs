using System.Globalization;

namespace AgentHarness.Hosting.Configuration;

/// <summary>运行时间预算的生效值及来源（便于 /api/config 断言与排查）。</summary>
public sealed record RunTimeoutResolution(int Seconds, string Source)
{
    /// <summary>转为运行预算；0 表示不限制。</summary>
    public TimeSpan? ToDuration() => this.Seconds <= 0 ? null : TimeSpan.FromSeconds(this.Seconds);
}

/// <summary>
/// 单轮运行墙钟预算（<c>agent.runTimeoutSeconds</c>）的解析与校验。
/// 优先级：测试环境变量 &gt; 系统参数（热生效）&gt; 档案/appsettings 解析值 &gt; 默认值。
/// 该预算只限制“同一轮内两次模型调用之间”的总时长，不影响 SSE 空闲心跳、单工具超时与反问/审批等待。
/// </summary>
public static class RunTimeoutPolicy
{
    /// <summary>系统参数键；存在且合法时覆盖档案/appsettings 的值，下一次运行生效（无需重启）。</summary>
    public const string ParameterKey = "agent.runTimeoutSeconds";

    /// <summary>默认预算：1 小时。</summary>
    public const int DefaultSeconds = 3600;

    /// <summary>系统参数允许的最小正值（秒）：低于 1 分钟的预算在管理端没有实际意义。</summary>
    public const int MinSeconds = 60;

    /// <summary>上限（秒）：24 小时，与配置校验保持一致。</summary>
    public const int MaxSeconds = 86_400;

    /// <summary>测试/自动化专用覆盖（仅接受 1-86400 秒），用于缩短同一代码路径的验证时间。</summary>
    public const string EnvironmentVariable = "HARNESS_RUN_TIMEOUT_SECONDS";

    public const string SourceEnvironment = "env";
    public const string SourceParameter = "system-parameter";
    public const string SourceConfig = "config";
    public const string SourceDefault = "default";

    /// <summary>管理端提示用的可填范围说明。</summary>
    public static string RangeText => $"0（不限制）或 {MinSeconds}-{MaxSeconds} 秒";

    /// <summary>
    /// 校验参数值：0 表示不限制，其余必须是 60-86400 的整数秒。
    /// 返回 null 表示合法，否则返回给管理端直接展示的错误文案。
    /// </summary>
    public static string? Validate(string? raw)
    {
        if (raw is null)
        {
            return $"{ParameterKey} 不能为空，可选 {RangeText}。";
        }

        if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int seconds))
        {
            return $"{ParameterKey} 必须是整数秒，可选 {RangeText}。";
        }

        if (seconds == 0)
        {
            return null;
        }

        if (seconds is < MinSeconds or > MaxSeconds)
        {
            return $"{ParameterKey} 必须在 {RangeText} 之间（当前 {seconds}）。" +
                   $"低于 {MinSeconds} 秒仅允许通过测试环境变量 {EnvironmentVariable} 临时覆盖。";
        }

        return null;
    }

    /// <summary>
    /// 解析本次运行实际生效的预算。系统参数缺失或非法时回退到调用方已解析的配置值，
    /// 配置值也缺失/为负时使用默认 1 小时，保证“旧配置无该参数”仍能正常工作。
    /// </summary>
    public static async Task<RunTimeoutResolution> ResolveAsync(
        SystemParameterService? parameters,
        int configuredSeconds,
        CancellationToken cancellationToken = default)
    {
        string? env = Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(env) &&
            int.TryParse(env.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int envSeconds) &&
            envSeconds is >= 1 and <= MaxSeconds)
        {
            return new RunTimeoutResolution(envSeconds, SourceEnvironment);
        }

        if (parameters is not null)
        {
            string? raw = await parameters.GetStringAsync(ParameterKey, null, cancellationToken).ConfigureAwait(false);
            if (raw is not null &&
                Validate(raw) is null &&
                int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int paramSeconds))
            {
                return new RunTimeoutResolution(paramSeconds, SourceParameter);
            }
        }

        return configuredSeconds >= 0
            ? new RunTimeoutResolution(configuredSeconds, SourceConfig)
            : new RunTimeoutResolution(DefaultSeconds, SourceDefault);
    }
}
