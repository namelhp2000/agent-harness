using System.Globalization;
using System.Net;
using System.Net.Sockets;
using AgentHarness.Abstractions.Tools;

namespace AgentHarness.Core.Tools;

public sealed class HttpToolsOptions
{
    /// <summary>工具层捕获上限（字符）；0 表示不按字符截断，仅受 <see cref="MaxResponseBytes"/> 约束。</summary>
    public int MaxChars { get; set; } = 12000;

    /// <summary>
    /// 捕获全文（仅受 <see cref="MaxResponseBytes"/> 约束）：spill 启用时由宿主开启，
    /// 让完整内容进入投影层落盘，模型只看预览并按 spillId 回读。
    /// </summary>
    public bool CaptureFull { get; set; }

    /// <summary>
    /// 参数 max_chars 的下限：spill 启用时由宿主设为「spill 阈值 + 预览预算」，
    /// 避免模型传入过小值导致结果在进入投影前被裸切、无法落盘。
    /// </summary>
    public int MinCaptureChars { get; set; }

    /// <summary>响应体读取上限，避免大文件占满内存。</summary>
    public long MaxResponseBytes { get; set; } = 2_000_000;

    public int TimeoutSeconds { get; set; } = 25;

    /// <summary>允许访问的主机（含子域匹配）；为空表示按 SSRF 规则限制为公网地址。</summary>
    public List<string> AllowedHosts { get; set; } = [];
}

/// <summary>
/// 网络抓取工具：让智能体能读取在线文档（需要审批，限制大小与耗时）。
/// 安全边界：
/// - 只允许 http/https，拒绝 URL 内嵌用户名/密码；
/// - 未显式配置 AllowedHosts 时，拒绝回环、私网、链路本地、保留地址与解析到这些地址的主机，降低 SSRF；
/// - 关闭自动重定向，逐跳校验目标主机，最多 5 次；
/// - 响应体按字节上限读取，避免内存放大。
/// </summary>
public sealed class HttpTools
{
    private const int MaxRedirects = 5;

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
        TimeSpan timeout = TimeSpan.FromSeconds(Math.Clamp(this._options.TimeoutSeconds, 1, 300));
        this._httpClient = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = timeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        })
        {
            Timeout = timeout,
        };
    }

    public IReadOnlyList<AITool> CreateTools() =>
    [
        AIFunctionFactory.Create(
            this.HttpGet,
            "http_get",
            "抓取一个 http/https 页面或接口，返回文本内容；结果过长会自动落盘并返回结构化预览（可用 read_tool_result 读取完整内容）。仅用于读取公开资料。",
            requiresApproval: true,
            category: "network",
            parallelSafe: true),
    ];

    public async Task<string> HttpGet(string url, int maxChars = 0)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || !IsHttp(uri))
        {
            return "错误：只支持 http/https 绝对地址。";
        }

        // 模型可传 max_chars 收缩返回量；spill 启用时捕获全文，由投影层负责预览与落盘。
        int limit = this._options.CaptureFull
            ? int.MaxValue
            : maxChars > 0
                ? Math.Max(maxChars, this._options.MinCaptureChars)
                : this._maxChars;
        TimeSpan timeout = TimeSpan.FromSeconds(Math.Clamp(this._options.TimeoutSeconds, 1, 300));
        using var timeoutCts = new CancellationTokenSource(timeout);
        try
        {
            Uri current = uri;
            for (int redirect = 0; redirect <= MaxRedirects; redirect++)
            {
                string? error = await this.ValidateTargetAsync(current, timeoutCts.Token).ConfigureAwait(false);
                if (error is not null)
                {
                    return error;
                }

                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                request.Headers.TryAddWithoutValidation("User-Agent", "AgentHarness/1.0");
                using HttpResponseMessage response = await this._httpClient
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                    .ConfigureAwait(false);

                if (IsRedirect(response.StatusCode) && response.Headers.Location is Uri location)
                {
                    if (redirect == MaxRedirects)
                    {
                        return "错误：重定向次数过多。";
                    }

                    current = location.IsAbsoluteUri ? location : new Uri(current, location);
                    if (!IsHttp(current))
                    {
                        return "错误：重定向目标只支持 http/https。";
                    }

                    continue;
                }

                return await this.FormatResponseAsync(response, limit, timeoutCts.Token).ConfigureAwait(false);
            }

            return "错误：重定向次数过多。";
        }
        catch (OperationCanceledException)
        {
            return $"错误：抓取超时（{timeout.TotalSeconds:0}s）。";
        }
        catch (HttpRequestException ex)
        {
            return $"错误：抓取失败：{ex.Message}";
        }
    }

    private async Task<string> FormatResponseAsync(
        HttpResponseMessage response,
        int maxChars,
        CancellationToken cancellationToken)
    {
        long limit = Math.Max(1, this._options.MaxResponseBytes);
        using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[81920];
        long total = 0;
        bool truncated = false;
        while (true)
        {
            int read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            total += read;
            if (total > limit)
            {
                int keep = (int)Math.Max(0, limit - buffer.Length);
                if (keep > 0)
                {
                    buffer.Write(chunk, 0, Math.Min(keep, read));
                }

                truncated = true;
                break;
            }

            buffer.Write(chunk, 0, read);
        }

        string body = System.Text.Encoding.UTF8.GetString(buffer.ToArray());
        string text = body;
        if (maxChars > 0 && body.Length > maxChars)
        {
            // UTF-16 安全截断：不切断代理对，并标注原长度/保留长度，避免“看起来完整其实不可用”。
            text = AgentHarness.Core.Text.TextTruncation.Truncate(
                body,
                maxChars,
                $"\n...[内容已截断：原始 {body.Length} 字符，保留 {maxChars} 字符；" +
                "完整内容会在结果过长时自动落盘，可用 read_tool_result 读取]");
        }

        if (truncated)
        {
            text += "\n...[响应体超过读取上限]";
        }

        return $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}\n" +
               $"Content-Type: {response.Content.Headers.ContentType}\n\n{text}";
    }

    /// <summary>校验目标地址；返回 null 表示允许，否则返回给模型的错误文本。</summary>
    private async Task<string?> ValidateTargetAsync(Uri uri, CancellationToken cancellationToken)
    {
        if (!IsHttp(uri))
        {
            return "错误：只支持 http/https 绝对地址。";
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return "错误：URL 不能包含用户名或密码。";
        }

        if (this._options.AllowedHosts.Count > 0)
        {
            return this._options.AllowedHosts.Any(host => HostMatches(uri.Host, host))
                ? null
                : $"错误：主机 '{uri.Host}' 不在允许列表中（{string.Join(", ", this._options.AllowedHosts)}）。";
        }

        string host = uri.Host.Trim('[', ']').TrimEnd('.');
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
        {
            return $"错误：出于 SSRF 防护，拒绝访问本地地址 '{uri.Host}'。如需访问内网，请显式配置 tools.http.allowedHosts。";
        }

        try
        {
            IPAddress[] addresses = IPAddress.TryParse(host, out IPAddress? literal)
                ? [literal]
                : await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
            if (addresses.Length == 0 || addresses.Any(IsBlockedAddress))
            {
                return $"错误：出于 SSRF 防护，拒绝访问内网或保留地址 '{uri.Host}'。如需访问，请显式配置 tools.http.allowedHosts。";
            }
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            return $"错误：无法解析主机 '{uri.Host}'：{ex.Message}";
        }

        return null;
    }

    private static bool IsHttp(Uri uri)
        => uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;

    private static bool IsRedirect(HttpStatusCode status)
        => status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    /// <summary>回环、私网、链路本地、CGNAT、文档/基准测试段与组播地址。</summary>
    private static bool IsBlockedAddress(IPAddress address)
    {
        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast ||
                address.IsIPv6UniqueLocal || address.Equals(IPAddress.IPv6Any))
            {
                return true;
            }

            if (address.IsIPv4MappedToIPv6)
            {
                return IsBlockedAddress(address.MapToIPv4());
            }

            byte[] v6 = address.GetAddressBytes();
            return v6[0] == 0x20 && v6[1] == 0x01 && v6[2] == 0x0d && v6[3] == 0xb8; // 2001:db8::/32
        }

        byte[] b = address.GetAddressBytes();
        return b[0] == 0 ||
               b[0] == 10 ||
               (b[0] == 100 && b[1] >= 64 && b[1] <= 127) ||
               (b[0] == 169 && b[1] == 254) ||
               (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
               (b[0] == 192 && b[1] == 168) ||
               (b[0] == 192 && b[1] == 0 && b[2] is 0 or 2) ||
               (b[0] == 198 && (b[1] == 18 || b[1] == 19)) ||
               (b[0] == 198 && b[1] == 51 && b[2] == 100) ||
               (b[0] == 203 && b[1] == 0 && b[2] == 113) ||
               b[0] >= 224;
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
            category: "system",
            parallelSafe: true),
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
