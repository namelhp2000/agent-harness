using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentHarness.Hosting.Security;

public sealed record JwtClaims(
    string UserId,
    string Username,
    string SecurityStamp,
    string TokenId,
    string SessionId,
    DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt);

public sealed record JwtValidation(bool Valid, string? Error, JwtClaims? Claims);

/// <summary>
/// 自包含 HS256 JWT：不引入额外 NuGet 依赖，签名密钥来自 HARNESS_JWT_SECRET 或 .harness/jwt.key。
/// 登出通过 jti 撤销表实现；改密/重置通过轮换 SecurityStamp 使全部旧令牌失效。
/// </summary>
public sealed class JwtTokenService
{
    private const string Issuer = "agent-harness";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly byte[] _key;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _revoked = new(StringComparer.Ordinal);

    public JwtTokenService(string? secret, string repoRoot, Action<string>? log = null)
    {
        string? material = secret;
        string keyPath = Path.Combine(repoRoot, ".harness", "jwt.key");
        if (string.IsNullOrWhiteSpace(material))
        {
            try
            {
                if (File.Exists(keyPath))
                {
                    material = File.ReadAllText(keyPath).Trim();
                }
                else
                {
                    material = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
                    Directory.CreateDirectory(Path.GetDirectoryName(keyPath)!);
                    File.WriteAllText(keyPath, material);
                    if (!OperatingSystem.IsWindows())
                    {
                        File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    }

                    log?.Invoke($"已生成 JWT 签名密钥：{keyPath}");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log?.Invoke("JWT 密钥文件不可用，改用进程内随机密钥，重启后令牌会失效：" + ex.Message);
                material = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
            }
        }

        this._key = SHA256.HashData(Encoding.UTF8.GetBytes(material!));
    }

    public (string Token, DateTimeOffset ExpiresAt) Issue(
        string userId,
        string username,
        string securityStamp,
        string sessionId,
        int lifetimeHours)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset expires = now.AddHours(Math.Clamp(lifetimeHours, 1, 24 * 30));
        string jti = Guid.NewGuid().ToString("N");
        var header = new { alg = "HS256", typ = "JWT" };
        var payload = new
        {
            iss = Issuer,
            sub = userId,
            name = username,
            sst = securityStamp,
            sid = sessionId,
            jti,
            iat = now.ToUnixTimeSeconds(),
            exp = expires.ToUnixTimeSeconds(),
        };

        string encodedHeader = Base64Url(JsonSerializer.SerializeToUtf8Bytes(header, JsonOptions));
        string encodedPayload = Base64Url(JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions));
        string signature = Sign(encodedHeader + "." + encodedPayload);
        return ($"{encodedHeader}.{encodedPayload}.{signature}", expires);
    }

    public JwtValidation Validate(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return new JwtValidation(false, "缺少令牌。", null);
        }

        string[] parts = token.Split('.');
        if (parts.Length != 3)
        {
            return new JwtValidation(false, "令牌格式非法。", null);
        }

        string expected = this.Sign(parts[0] + "." + parts[1]);
        byte[] actualBytes = Encoding.UTF8.GetBytes(parts[2]);
        byte[] expectedBytes = Encoding.UTF8.GetBytes(expected);
        if (actualBytes.Length != expectedBytes.Length ||
            !CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes))
        {
            return new JwtValidation(false, "令牌签名无效。", null);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(Base64UrlDecode(parts[1]));
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return new JwtValidation(false, "令牌载荷非法。", null);
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (!root.TryGetProperty("iss", out JsonElement issuer) || issuer.GetString() != Issuer)
            {
                return new JwtValidation(false, "令牌签发方不匹配。", null);
            }

            string? userId = root.TryGetProperty("sub", out JsonElement sub) ? sub.GetString() : null;
            string? username = root.TryGetProperty("name", out JsonElement name) ? name.GetString() : null;
            string? stamp = root.TryGetProperty("sst", out JsonElement sst) ? sst.GetString() : null;
            string? sessionId = root.TryGetProperty("sid", out JsonElement sid) ? sid.GetString() : null;
            string? jti = root.TryGetProperty("jti", out JsonElement tokenId) ? tokenId.GetString() : null;
            long exp = root.TryGetProperty("exp", out JsonElement expiry) ? expiry.GetInt64() : 0;
            long iat = root.TryGetProperty("iat", out JsonElement issued) ? issued.GetInt64() : 0;
            if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(stamp) ||
                string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(jti) || exp <= 0)
            {
                return new JwtValidation(false, "令牌声明不完整。", null);
            }

            DateTimeOffset expiresAt = DateTimeOffset.FromUnixTimeSeconds(exp);
            if (expiresAt <= DateTimeOffset.UtcNow)
            {
                return new JwtValidation(false, "令牌已过期。", null);
            }

            if (this._revoked.ContainsKey(jti))
            {
                return new JwtValidation(false, "令牌已登出。", null);
            }

            this.PruneRevoked();
            return new JwtValidation(
                true,
                null,
                new JwtClaims(
                    userId,
                    username ?? string.Empty,
                    stamp,
                    jti,
                    sessionId,
                    DateTimeOffset.FromUnixTimeSeconds(iat),
                    expiresAt));
        }
    }

    public void Revoke(string tokenId, DateTimeOffset expiresAt)
    {
        if (!string.IsNullOrWhiteSpace(tokenId))
        {
            this._revoked[tokenId] = expiresAt;
        }
    }

    private void PruneRevoked()
    {
        if (this._revoked.Count < 256)
        {
            return;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach ((string tokenId, DateTimeOffset expiry) in this._revoked)
        {
            if (expiry <= now)
            {
                this._revoked.TryRemove(tokenId, out _);
            }
        }
    }

    private string Sign(string value)
    {
        byte[] signature = HMACSHA256.HashData(this._key, Encoding.ASCII.GetBytes(value));
        return Base64Url(signature);
    }

    private static string Base64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string value)
    {
        string padded = value.Replace('-', '+').Replace('_', '/');
        padded += new string('=', (4 - padded.Length % 4) % 4);
        return Convert.FromBase64String(padded);
    }
}
