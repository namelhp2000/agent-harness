using AgentHarness.Abstractions.Chat;
using AgentHarness.Core.ChatClients;
using AgentHarness.Core.Diagnostics;

namespace AgentHarness.Hosting;

/// <summary>模型厂商描述（用于配置中心展示，不含任何密钥）。</summary>
public sealed record ModelProviderDescriptor(
    string Name,
    string Description,
    bool RequiresApiKey,
    bool IsOffline,
    IReadOnlyList<string> Aliases);

/// <summary>
/// 模型 Provider 工厂：把一个厂商的 endpoint / 鉴权 / 协议差异收敛到单独实现。
/// 新增厂商只需实现该接口并注册到 <see cref="ModelProviderRegistry"/>，无需改动运行时代码。
/// </summary>
public interface IModelProviderFactory
{
    /// <summary>Provider 主名称（写入 model.provider）。</summary>
    string Name { get; }

    string Description { get; }

    /// <summary>是否必须提供 API Key；为 false 时允许无鉴权连接（如本地 Ollama、Mock）。</summary>
    bool RequiresApiKey { get; }

    /// <summary>是否离线实现（不访问网络）。</summary>
    bool IsOffline { get; }

    /// <summary>兼容别名（旧配置中的 provider 名称）。</summary>
    IReadOnlyList<string> Aliases => [];

    /// <summary>该厂商的默认 BaseUrl；为空表示由配置显式提供。</summary>
    string? DefaultBaseUrl => null;

    IChatClient Create(ModelConnection connection, ModelSettings settings, IHarnessLogger logger);
}

/// <summary>模型 Provider 注册表：内置 OpenAI / Azure OpenAI / DeepSeek / Ollama / Mock，支持插件扩展。</summary>
public static class ModelProviderRegistry
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, IModelProviderFactory> Factories = new(StringComparer.OrdinalIgnoreCase);

    static ModelProviderRegistry()
    {
        Register(new MockModelProvider());
        Register(new OpenAiModelProvider());
        Register(new AzureOpenAiModelProvider());
        Register(new DeepSeekModelProvider());
        Register(new OllamaModelProvider());
    }

    public static IReadOnlyList<ModelProviderDescriptor> List()
    {
        lock (Gate)
        {
            return Factories.Values
                .Distinct()
                .OrderBy(factory => factory.Name, StringComparer.Ordinal)
                .Select(factory => new ModelProviderDescriptor(
                    factory.Name,
                    factory.Description,
                    factory.RequiresApiKey,
                    factory.IsOffline,
                    factory.Aliases))
                .ToList();
        }
    }

    public static void Register(IModelProviderFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (string.IsNullOrWhiteSpace(factory.Name))
        {
            throw new ArgumentException("模型 Provider 名称不能为空。", nameof(factory));
        }

        lock (Gate)
        {
            Factories[factory.Name.Trim()] = factory;
            foreach (string alias in factory.Aliases)
            {
                if (!string.IsNullOrWhiteSpace(alias))
                {
                    Factories[alias.Trim()] = factory;
                }
            }
        }
    }

    public static bool TryGet(string? provider, out IModelProviderFactory factory)
    {
        lock (Gate)
        {
            if (!string.IsNullOrWhiteSpace(provider) && Factories.TryGetValue(provider.Trim(), out IModelProviderFactory? found))
            {
                factory = found;
                return true;
            }
        }

        factory = null!;
        return false;
    }

    public static bool IsKnown(string? provider) => TryGet(provider, out _);

    public static string Names
    {
        get
        {
            lock (Gate)
            {
                return string.Join(" / ", Factories.Values
                    .Distinct()
                    .Select(factory => factory.Name)
                    .OrderBy(name => name, StringComparer.Ordinal));
            }
        }
    }
}

internal sealed class MockModelProvider : IModelProviderFactory
{
    public string Name => "mock";

    public string Description => "离线 Mock 模型：不访问网络，用于自测与演示";

    public bool RequiresApiKey => false;

    public bool IsOffline => true;

    public IReadOnlyList<string> Aliases => ["offline"];

    public IChatClient Create(ModelConnection connection, ModelSettings settings, IHarnessLogger logger)
    {
        logger.Info("model", "使用离线 Mock 模型（不访问网络）。");
        return new MockChatClient();
    }
}

internal sealed class OpenAiModelProvider : IModelProviderFactory
{
    public string Name => "openai";

    public string Description => "OpenAI 官方 API / 任意 OpenAI 兼容网关";

    public bool RequiresApiKey => true;

    public bool IsOffline => false;

    public IReadOnlyList<string> Aliases => ["openai-compatible", "custom"];

    public string? DefaultBaseUrl => "https://api.openai.com/v1";

    public IChatClient Create(ModelConnection connection, ModelSettings settings, IHarnessLogger logger)
        => OpenAiCompatibleFactory.Create(connection, settings, logger, "openai");
}

internal sealed class AzureOpenAiModelProvider : IModelProviderFactory
{
    public string Name => "azure-openai";

    public string Description => "Azure OpenAI（endpoint + api-version）";

    public bool RequiresApiKey => true;

    public bool IsOffline => false;

    public IReadOnlyList<string> Aliases => ["azure"];

    public IChatClient Create(ModelConnection connection, ModelSettings settings, IHarnessLogger logger)
        => OpenAiCompatibleFactory.Create(connection, settings, logger, "azure-openai");
}

internal sealed class DeepSeekModelProvider : IModelProviderFactory
{
    public string Name => "deepseek";

    public string Description => "DeepSeek 官方 API（OpenAI 兼容）";

    public bool RequiresApiKey => true;

    public bool IsOffline => false;

    public string? DefaultBaseUrl => "https://api.deepseek.com/v1";

    public IChatClient Create(ModelConnection connection, ModelSettings settings, IHarnessLogger logger)
        => OpenAiCompatibleFactory.Create(connection, settings, logger, "deepseek");
}

internal sealed class OllamaModelProvider : IModelProviderFactory
{
    public string Name => "ollama";

    public string Description => "本地 Ollama（OpenAI 兼容 /v1，默认无鉴权）";

    public bool RequiresApiKey => false;

    public bool IsOffline => false;

    public string? DefaultBaseUrl => "http://localhost:11434/v1";

    public IChatClient Create(ModelConnection connection, ModelSettings settings, IHarnessLogger logger)
        => OpenAiCompatibleFactory.Create(connection, settings, logger, "ollama");
}

internal static class OpenAiCompatibleFactory
{
    public static IChatClient Create(
        ModelConnection connection,
        ModelSettings settings,
        IHarnessLogger logger,
        string providerName)
    {
        var options = new OpenAiCompatibleOptions
        {
            Provider = providerName,
            Model = connection.Model,
            BaseUrl = connection.BaseUrl,
            ApiKey = connection.ApiKey,
            ApiVersion = connection.ApiVersion,
            Timeout = TimeSpan.FromSeconds(settings.TimeoutSeconds),
        };

        foreach (KeyValuePair<string, string> header in settings.ExtraHeaders)
        {
            options.ExtraHeaders[header.Key] = header.Value;
        }

        string credentialNote = connection.HasCredentials
            ? $"密钥来自 {connection.ApiKeySource ?? "环境变量"}"
            : "无密钥";
        logger.Info("model", $"使用模型 {providerName} / {connection.Model}（{connection.BaseUrl}），{credentialNote}。");
        return new OpenAiCompatibleChatClient(options, logger);
    }
}
