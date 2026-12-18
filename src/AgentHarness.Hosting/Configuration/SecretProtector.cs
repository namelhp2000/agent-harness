using System.Security.Cryptography;
using System.Text;

namespace AgentHarness.Hosting.Configuration;

/// <summary>
/// 敏感参数加密：AES-GCM（12 字节随机 nonce + 16 字节认证标签）。
/// 密钥优先级：环境变量 <c>HARNESS_PARAM_SECRET</c>（任意口令，SHA-256 派生）→
/// 仓库根 <c>.harness/param-secret.key</c>（首次自动生成 32 字节随机密钥，Unix 下权限 0600）。
/// 密文格式 <c>enc:v1:base64(nonce|tag|cipher)</c>；无前缀的值视为历史明文，读取时原样返回以保持兼容。
/// </summary>
public sealed class SecretProtector
{
    public const string Prefix = "enc:v1:";
    public const string Mask = "******";

    private readonly byte[] _key;

    private SecretProtector(byte[] key) => this._key = key;

    /// <summary>按仓库根解析密钥（环境变量优先），必要时生成密钥文件。</summary>
    public static SecretProtector Create(string repoRoot)
    {
        string? secret = Environment.GetEnvironmentVariable("HARNESS_PARAM_SECRET");
        if (!string.IsNullOrWhiteSpace(secret))
        {
            return new SecretProtector(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
        }

        string directory = Path.Combine(repoRoot, ".harness");
        string path = Path.Combine(directory, "param-secret.key");
        byte[] key;
        if (File.Exists(path))
        {
            key = File.ReadAllBytes(path);
            if (key.Length != 32)
            {
                throw new InvalidOperationException(
                    $"参数加密密钥文件长度非法（{key.Length} 字节，应为 32）：{path}");
            }
        }
        else
        {
            Directory.CreateDirectory(directory);
            key = RandomNumberGenerator.GetBytes(32);
            File.WriteAllBytes(path, key);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }

        return new SecretProtector(key);
    }

    /// <summary>直接使用口令派生密钥（测试或外部密钥托管场景）。</summary>
    public static SecretProtector FromSecret(string secret)
        => new(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    public bool IsProtected(string? value)
        => value is not null && value.StartsWith(Prefix, StringComparison.Ordinal);

    public string Protect(string plain)
    {
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] plainBytes = Encoding.UTF8.GetBytes(plain);
        byte[] cipher = new byte[plainBytes.Length];
        byte[] tag = new byte[16];
        using var aes = new AesGcm(this._key, tag.Length);
        aes.Encrypt(nonce, plainBytes, cipher, tag);
        byte[] payload = new byte[nonce.Length + tag.Length + cipher.Length];
        nonce.CopyTo(payload, 0);
        tag.CopyTo(payload, nonce.Length);
        cipher.CopyTo(payload, nonce.Length + tag.Length);
        return Prefix + Convert.ToBase64String(payload);
    }

    /// <summary>解密；历史明文（无前缀）直接返回。密文损坏或密钥不匹配时抛错，避免静默返回密文。</summary>
    public string Unprotect(string value)
    {
        if (!this.IsProtected(value))
        {
            return value;
        }

        byte[] payload = Convert.FromBase64String(value[Prefix.Length..]);
        if (payload.Length < 28)
        {
            throw new InvalidOperationException("参数密文长度非法。");
        }

        ReadOnlySpan<byte> nonce = payload.AsSpan(0, 12);
        ReadOnlySpan<byte> tag = payload.AsSpan(12, 16);
        ReadOnlySpan<byte> cipher = payload.AsSpan(28);
        byte[] plain = new byte[cipher.Length];
        using var aes = new AesGcm(this._key, 16);
        aes.Decrypt(nonce, cipher, tag, plain);
        return Encoding.UTF8.GetString(plain);
    }

    public static string MaskValue(string? value)
        => string.IsNullOrEmpty(value) ? string.Empty : Mask;
}
