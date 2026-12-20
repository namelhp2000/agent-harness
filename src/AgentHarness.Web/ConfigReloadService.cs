using AgentHarness.Core.Diagnostics;
using AgentHarness.Hosting;

namespace AgentHarness.Web;

/// <summary>
/// 配置加载、校验与热重载协调：从 WebHostState 拆出，管理端点只依赖本组件。
/// - LoadFresh：读取 appsettings 并叠加数据库配置；
/// - ApplyEffective：加载 + 校验 + 应用，校验失败抛 InvalidOperationException；
/// - Apply：只负责应用一份已就绪的配置，应用期失败以 applied=false 返回。
/// </summary>
public sealed class ConfigReloadService
{
    private readonly WebHostState _state;

    public ConfigReloadService(WebHostState state) => this._state = state;

    /// <summary>读取 appsettings 并叠加数据库配置，不做校验。</summary>
    public HarnessConfig LoadFresh() => ConfigLoader.Load(null, this._state.RepoRoot, validate: false);

    /// <summary>加载并校验生效配置；校验失败抛 InvalidOperationException。</summary>
    public async Task<HarnessConfig> LoadEffectiveAsync(CancellationToken cancellationToken = default)
    {
        HarnessMetrics.Count("config.load");
        using HarnessMetrics.Scope scope = HarnessMetrics.Measure("config.load.ms");
        HarnessConfig fresh = this.LoadFresh();
        if (this._state.Database is not null)
        {
            await DatabaseConfigStore.ApplyAsync(this._state.Database, fresh, this._state.RepoRoot)
                .ConfigureAwait(false);
        }

        ConfigLoader.ApplyDeploymentOverrides(fresh);

        ConfigLoader.ValidateOrThrow(fresh, this._state.RepoRoot, "appsettings + database");
        return fresh;
    }

    /// <summary>应用配置并重建运行时；应用期失败以 applied=false 返回，不向调用方抛出。</summary>
    public async Task<AdminMutationResult> ApplyAsync(
        HarnessConfig config,
        string message,
        object? entity,
        CancellationToken cancellationToken = default,
        bool force = false)
    {
        try
        {
            await this._state.ApplyConfigAndReloadAsync(config, force, cancellationToken).ConfigureAwait(false);
            // 写操作成功后递增版本：其他实例的轮询据此发现变更并各自热重载。
            try
            {
                using (HarnessMetrics.Measure("config.version.ms"))
                {
                    await this._state.BumpConfigVersionAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 版本号写失败不影响本次应用结果，只影响其他实例的自动发现。
                this._state.Logger.Warn("config", "配置版本号写入失败：" + ex.Message);
            }

            return new AdminMutationResult(true, true, true, message, entity ?? this.BuildRuntimeSummary());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 连接 MCP 失败可能是 Win32Exception/SocketException 等，不能只捕获 IO 异常，
            // 否则管理端会收到 500，用户看不到“已保存/未应用”的明确状态。
            return new AdminMutationResult(
                true,
                true,
                false,
                message + "；配置已保存，运行期应用失败：" + ex.Message,
                entity);
        }
    }

    /// <summary>加载、校验并应用；校验失败抛 InvalidOperationException。</summary>
    public async Task<AdminMutationResult> ApplyEffectiveAsync(
        string message,
        object? entity,
        CancellationToken cancellationToken = default,
        bool force = false)
    {
        HarnessConfig fresh = await this.LoadEffectiveAsync(cancellationToken).ConfigureAwait(false);
        return await this.ApplyAsync(fresh, message, entity, cancellationToken, force).ConfigureAwait(false);
    }

    private object BuildRuntimeSummary() => new
    {
        agents = this._state.Entries.Select(e => e.Profile.Id).ToList(),
        tools = this._state.Runtime.Tools.Count(this._state.Runtime.IsToolAllowed),
        skills = this._state.Runtime.Skills.Count,
        mcpServers = this._state.Runtime.McpToolsets.Select(t => t.Client.ServerName).ToList(),
        defaultAgent = this._state.Config.DefaultAgent,
    };
}
