using AgentHarness.Abstractions.Chat;

namespace AgentHarness.Hosting;

/// <summary>图片输入：Url 为 data URL（data:image/png;base64,...）或 http(s) 直链。</summary>
public sealed record ChatImageInput(string? Url, string? MediaType = null, string? Name = null);

/// <summary>图片校验结果：Ok 为 false 时 Error 是给前端的明确原因。</summary>
public sealed record ChatImageValidation(bool Ok, string? Error, IReadOnlyList<ImageContent> Images)
{
    public static ChatImageValidation Fail(string error) => new(false, error, []);
}

/// <summary>
/// 多模态图片校验：数量 / 单张大小 / 总量 / MIME 白名单 / 文件头嗅探。
/// 只接受 data URL 与 http(s) 直链；远端地址交给模型服务拉取，服务端不做代理下载（避免 SSRF）。
/// </summary>
public static class ChatImageValidator
{
    public static ChatImageValidation Validate(
        IReadOnlyList<ChatImageInput>? inputs,
        MultimodalSettings settings,
        bool visionSupported)
    {
        if (inputs is null || inputs.Count == 0)
        {
            return new ChatImageValidation(true, null, []);
        }

        if (!settings.Enabled)
        {
            return ChatImageValidation.Fail("多模态图片对话已关闭（multimodal.enabled=false）。");
        }

        if (!visionSupported)
        {
            return ChatImageValidation.Fail(
                "当前模型不支持图片输入：请切换到视觉模型，或在 models.<name>.supportsVision=true 后重试。");
        }

        if (inputs.Count > settings.MaxImagesPerMessage)
        {
            return ChatImageValidation.Fail($"单条消息最多 {settings.MaxImagesPerMessage} 张图片，当前 {inputs.Count} 张。");
        }

        var allowed = new HashSet<string>(settings.AllowedMimeTypes, StringComparer.OrdinalIgnoreCase);
        var images = new List<ImageContent>(inputs.Count);
        long total = 0;

        for (int index = 0; index < inputs.Count; index++)
        {
            ChatImageInput input = inputs[index];
            string url = (input.Url ?? string.Empty).Trim();
            if (url.Length == 0)
            {
                return ChatImageValidation.Fail($"第 {index + 1} 张图片地址为空。");
            }

            if (url.Length > settings.MaxUrlLength)
            {
                return ChatImageValidation.Fail($"第 {index + 1} 张图片地址过长（上限 {settings.MaxUrlLength} 字符）。");
            }

            if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                ChatImageValidation? error = ParseDataUrl(url, input, index, settings, allowed, out ImageContent? image, out int bytes);
                if (error is not null)
                {
                    return error;
                }

                total += bytes;
                if (total > settings.MaxTotalImageBytes)
                {
                    return ChatImageValidation.Fail(
                        $"图片总大小超过上限（{FormatMb(settings.MaxTotalImageBytes)}），请减少数量或压缩后再发送。");
                }

                images.Add(image!);
                continue;
            }

            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                return ChatImageValidation.Fail($"第 {index + 1} 张图片地址非法：需为 data URL 或 http(s) 直链。");
            }

            if (!settings.AllowRemoteUrls)
            {
                return ChatImageValidation.Fail("已禁止 http(s) 图片直链（multimodal.allowRemoteUrls=false），请改用上传的图片。");
            }

            string mediaType = string.IsNullOrWhiteSpace(input.MediaType) ? "image/*" : input.MediaType;
            if (!string.IsNullOrWhiteSpace(input.MediaType) && !allowed.Contains(mediaType))
            {
                return ChatImageValidation.Fail($"第 {index + 1} 张图片类型 {mediaType} 不在允许列表内。");
            }

            images.Add(new ImageContent(url, mediaType, input.Name));
        }

        return new ChatImageValidation(true, null, images);
    }

    /// <summary>解析并校验 data URL；返回非 null 表示失败原因。</summary>
    private static ChatImageValidation? ParseDataUrl(
        string url,
        ChatImageInput input,
        int index,
        MultimodalSettings settings,
        HashSet<string> allowed,
        out ImageContent? image,
        out int bytes)
    {
        image = null;
        bytes = 0;

        int comma = url.IndexOf(',', StringComparison.Ordinal);
        if (comma < 0)
        {
            return ChatImageValidation.Fail($"第 {index + 1} 张图片 data URL 格式错误（缺少逗号分隔）。");
        }

        string header = url[5..comma];
        string payload = url[(comma + 1)..];
        if (!header.EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
        {
            return ChatImageValidation.Fail($"第 {index + 1} 张图片需使用 base64 data URL。");
        }

        string declared = header[..^";base64".Length];
        if (declared.Length == 0)
        {
            declared = input.MediaType ?? string.Empty;
        }

        if (!allowed.Contains(declared))
        {
            return ChatImageValidation.Fail(
                $"第 {index + 1} 张图片类型 '{declared}' 不允许（允许：{string.Join(" / ", settings.AllowedMimeTypes)}）。");
        }

        // 先按长度估算解码后大小，避免为超大请求分配内存。
        long estimate = (long)payload.Length * 3 / 4;
        if (estimate > settings.MaxImageBytes)
        {
            return ChatImageValidation.Fail(
                $"第 {index + 1} 张图片约 {FormatMb(estimate)}，超过单张上限 {FormatMb(settings.MaxImageBytes)}。");
        }

        byte[] data;
        try
        {
            data = Convert.FromBase64String(payload);
        }
        catch (FormatException)
        {
            return ChatImageValidation.Fail($"第 {index + 1} 张图片 base64 内容损坏。");
        }

        if (data.Length == 0)
        {
            return ChatImageValidation.Fail($"第 {index + 1} 张图片内容为空。");
        }

        if (data.Length > settings.MaxImageBytes)
        {
            return ChatImageValidation.Fail(
                $"第 {index + 1} 张图片 {FormatMb(data.Length)}，超过单张上限 {FormatMb(settings.MaxImageBytes)}。");
        }

        string? sniffed = SniffImageType(data);
        if (sniffed is null)
        {
            return ChatImageValidation.Fail($"第 {index + 1} 张图片文件头无法识别（支持 PNG / JPEG / WEBP / GIF）。");
        }

        if (!string.Equals(sniffed, declared, StringComparison.OrdinalIgnoreCase))
        {
            return ChatImageValidation.Fail(
                $"第 {index + 1} 张图片声明为 {declared}，实际内容为 {sniffed}，已拒绝。");
        }

        bytes = data.Length;
        image = new ImageContent(url, sniffed, input.Name, data.Length);
        return null;
    }

    /// <summary>按文件头识别图片类型，避免“改扩展名/改 MIME”绕过白名单。</summary>
    private static string? SniffImageType(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 8 &&
            data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47 &&
            data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A)
        {
            return "image/png";
        }

        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
        {
            return "image/jpeg";
        }

        if (data.Length >= 6 &&
            data[0] == 0x47 && data[1] == 0x49 && data[2] == 0x46 && data[3] == 0x38 &&
            (data[4] == 0x37 || data[4] == 0x39) && data[5] == 0x61)
        {
            return "image/gif";
        }

        if (data.Length >= 12 &&
            data[0] == 0x52 && data[1] == 0x49 && data[2] == 0x46 && data[3] == 0x46 &&
            data[8] == 0x57 && data[9] == 0x45 && data[10] == 0x42 && data[11] == 0x50)
        {
            return "image/webp";
        }

        return null;
    }

    private static string FormatMb(long bytes) => bytes >= 1024 * 1024
        ? $"{bytes / 1024d / 1024d:0.##} MB"
        : $"{bytes / 1024d:0.#} KB";
}
