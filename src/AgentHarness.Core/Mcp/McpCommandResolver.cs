using System.Runtime.InteropServices;

namespace AgentHarness.Core.Mcp;

/// <summary>
/// stdio 可执行文件解析。
/// Windows 上的 npx / npm / pnpm 是 .cmd 垫片，ProcessStartInfo 不会自动补 PATHEXT，
/// 直接以 "npx" 启动会得到 Win32Exception；这里按 PATH + PATHEXT 解析为绝对路径。
/// 解析失败时保留原始命令，由传输层给出可读的安装提示。
/// </summary>
public static class McpCommandResolver
{
    private static readonly string[] WindowsExtensions = [".exe", ".cmd", ".bat", ".com"];

    /// <summary>把裸命令解析为绝对路径；找不到时返回原值（由调用方决定如何报错）。</summary>
    public static string Resolve(string command)
        => TryResolve(command, out string? resolved) ? resolved! : command;

    /// <summary>尝试解析命令；带目录分隔符的命令只做存在性检查，不再搜索 PATH。</summary>
    public static bool TryResolve(string command, out string? resolved)
    {
        resolved = null;
        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        string trimmed = command.Trim();
        bool hasDirectory = trimmed.Contains(Path.DirectorySeparatorChar) ||
                            trimmed.Contains(Path.AltDirectorySeparatorChar) ||
                            Path.IsPathRooted(trimmed);
        if (hasDirectory)
        {
            string full = Path.GetFullPath(trimmed);
            if (IsExecutable(full))
            {
                resolved = full;
                return true;
            }

            return false;
        }

        string? pathVariable = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathVariable))
        {
            return false;
        }

        foreach (string directory in pathVariable.Split(
                     Path.PathSeparator,
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (string candidate in Candidates(trimmed))
            {
                string full;
                try
                {
                    full = Path.Combine(directory, candidate);
                }
                catch (ArgumentException)
                {
                    continue;
                }

                if (IsExecutable(full))
                {
                    resolved = Path.GetFullPath(full);
                    return true;
                }
            }
        }

        return false;
    }

    public static bool IsAvailable(string command) => TryResolve(command, out _);

    /// <summary>npx 不可用时的统一提示，管理页与测试连接都复用。</summary>
    public static string DescribeMissing(string command)
    {
        string fileName = Path.GetFileName(command.Trim());
        if (string.Equals(fileName, "npx", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(fileName, "npm", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(fileName, "pnpm", StringComparison.OrdinalIgnoreCase))
        {
            return $"未找到命令 '{command}'：npx/npm 由 Node.js 提供，请安装 Node.js 18+ 并确认已加入 PATH，" +
                   "或在管理页停用此 MCP 服务器。";
        }

        return $"未找到命令 '{command}'：请确认已安装并加入 PATH，或在管理页停用此 MCP 服务器。";
    }

    private static IEnumerable<string> Candidates(string command)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            yield return command;
            yield break;
        }

        string extension = Path.GetExtension(command);
        if (WindowsExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
        {
            yield return command;
            yield break;
        }

        yield return command;
        foreach (string candidateExtension in WindowsExtensions)
        {
            yield return command + candidateExtension;
        }
    }

    private static bool IsExecutable(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return true;
        }

        try
        {
            UnixFileMode mode = File.GetUnixFileMode(path);
            return (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 元数据不可读时交给 Process.Start 判断，避免误判为“命令不存在”。
            return true;
        }
    }
}
