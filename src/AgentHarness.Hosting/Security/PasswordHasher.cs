using System.Security.Cryptography;

namespace AgentHarness.Hosting.Security;

/// <summary>
/// PBKDF2-SHA256 密码哈希。每个账号独立随机盐，迭代次数随哈希一起存储，
/// 便于以后提高强度而不影响旧账号；校验使用固定时间比较。
/// </summary>
public static class PasswordHasher
{
    public const int DefaultIterations = 120_000;

    private const int SaltBytes = 16;

    private const int HashBytes = 32;

    public static (string Hash, string Salt, int Iterations) Create(string password, int iterations = DefaultIterations)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        byte[] salt = RandomNumberGenerator.GetBytes(SaltBytes);
        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, HashBytes);
        return (Convert.ToBase64String(hash), Convert.ToBase64String(salt), iterations);
    }

    public static bool Verify(string password, string hash, string salt, int iterations)
    {
        if (string.IsNullOrEmpty(password) || string.IsNullOrEmpty(hash) || string.IsNullOrEmpty(salt))
        {
            return false;
        }

        byte[] expected;
        byte[] saltBytes;
        try
        {
            expected = Convert.FromBase64String(hash);
            saltBytes = Convert.FromBase64String(salt);
        }
        catch (FormatException)
        {
            return false;
        }

        byte[] actual = Rfc2898DeriveBytes.Pbkdf2(
            password, saltBytes, Math.Max(iterations, 1), HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    /// <summary>生成易读但足够随机的临时密码（避免 0/O、1/l 等歧义字符）。</summary>
    public static string Generate(int length = 14)
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789";
        Span<char> buffer = stackalloc char[length];
        for (int index = 0; index < length; index++)
        {
            buffer[index] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        }

        // 保证至少包含一个数字，满足默认密码策略。
        buffer[^1] = "23456789"[RandomNumberGenerator.GetInt32(8)];
        return new string(buffer);
    }

    /// <summary>密码策略：8-128 字符，至少包含字母与数字，且不能与用户名相同。</summary>
    public static List<string> Validate(string? password, string? username = null)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(password))
        {
            errors.Add("密码不能为空。");
            return errors;
        }

        if (password.Length is < 8 or > 128)
        {
            errors.Add("密码长度需在 8-128 个字符之间。");
        }

        if (!password.Any(char.IsLetter) || !password.Any(char.IsDigit))
        {
            errors.Add("密码必须同时包含字母与数字。");
        }

        if (!string.IsNullOrWhiteSpace(username) &&
            password.Equals(username, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add("密码不能与用户名相同。");
        }

        return errors;
    }
}
