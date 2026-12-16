using System.Globalization;
using AgentHarness.Abstractions.Tools;

namespace AgentHarness.Core.Tools;

public sealed class HttpToolsOptions
{
    public int MaxChars { get; set; } = 12000;

    public int TimeoutSeconds { get; set; } = 25;

    /// <summary>允许访问的主机（含子域匹配）；为空表示不限制。</summary>
    public List<string> AllowedHosts { get; set; } = [];
}

/// <summary>网络抓取工具：让智能体能读取在线文档（需要审批，限制大小与耗时）。</summary>
public sealed class HttpTools
{
    private readonly int _maxChars;
    private readonly HttpToolsOptions _options;
    private readonly HttpClient _httpClient;

    public HttpTools(int maxChars = 12000)
        : this(new HttpToolsOptions { MaxChars = maxChars })
    {
    }

    public HttpTools(HttpToolsOptions options)
    {
        this._options = options ?? new HttpToolsOptions();
        this._maxChars = this._options.MaxChars;
        this._httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(Math.Clamp(this._options.TimeoutSeconds, 1, 300)),
        };
    }

    public IReadOnlyList<AITool> CreateTools() =>
    [
        AIFunctionFactory.Create(
            this.HttpGet,
            "http_get",
            "抓取一个 http/https 页面或接口，返回文本内容（自动截断）。仅用于读取公开资料。",
            requiresApproval: true,
            category: "network"),
    ];

    public async Task<string> HttpGet(string url, int maxChars = 0)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return "错误：只支持 http/https 绝对地址。";
        }

        if (this._options.AllowedHosts.Count > 0 &&
            !this._options.AllowedHosts.Any(host => HostMatches(uri.Host, host)))
        {
            return $"错误：主机 '{uri.Host}' 不在允许列表中（{string.Join(", ", this._options.AllowedHosts)}）。";
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("User-Agent", "AgentHarness/1.0");
            using HttpResponseMessage response = await this._httpClient.SendAsync(request).ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

            int limit = maxChars > 0 ? maxChars : this._maxChars;
            string truncated = body.Length <= limit ? body : body[..limit] + "\n...[内容已截断]";
            return $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}\nContent-Type: {response.Content.Headers.ContentType}\n\n{truncated}";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return $"错误：抓取失败：{ex.Message}";
        }
    }

    private static bool HostMatches(string host, string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return false;
        }

        if (pattern.StartsWith("*.", StringComparison.Ordinal))
        {
            string suffix = pattern[1..];
            return host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ||
                   host.Equals(pattern[2..], StringComparison.OrdinalIgnoreCase);
        }

        return host.Equals(pattern, StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith("." + pattern, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class TimeToolsOptions
{
    /// <summary>默认时区（IANA）；为空表示本地时区。</summary>
    public string DefaultTimezone { get; set; } = string.Empty;
}

/// <summary>时间工具：不依赖 MCP 也能拿到准确当前时间，避免模型编造。</summary>
public sealed class TimeTools
{
    private readonly TimeToolsOptions _options;

    public TimeTools() => this._options = new TimeToolsOptions();

    public TimeTools(TimeToolsOptions options) => this._options = options ?? new TimeToolsOptions();

    public IReadOnlyList<AITool> CreateTools() =>
    [
        AIFunctionFactory.Create(
            this.Now,
            "now",
            "获取当前日期时间（可指定 IANA 时区，默认本地时区）。",
            category: "system"),
    ];

    public string Now(string timezone = "")
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (string.IsNullOrWhiteSpace(timezone))
        {
            timezone = this._options.DefaultTimezone;
        }

        if (!string.IsNullOrWhiteSpace(timezone))
        {
            try
            {
                TimeZoneInfo zone = TimeZoneInfo.FindSystemTimeZoneById(timezone);
                now = TimeZoneInfo.ConvertTime(now, zone);
                return $"{now:yyyy-MM-dd HH:mm:ss zzz}（{timezone}，UTC{now.Offset:hh\\:mm}）";
            }
            catch (TimeZoneNotFoundException)
            {
                return $"错误：未知时区 '{timezone}'。";
            }
            catch (InvalidTimeZoneException)
            {
                return $"错误：时区数据无效 '{timezone}'。";
            }
        }

        return now.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);
    }
}
