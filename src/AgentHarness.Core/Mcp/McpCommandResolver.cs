using System.Runtime.InteropServices;

namespace AgentHarness.Core.Mcp;

/// <summary>
/// stdio 可执行文件解析。
/// Windows 上的 npx / npm / pnpm 是 .cmd 垫片，ProcessStartInfo 不会自动补 PATHEXT，
/// 直接以 "npx" 启动会得到 "The specified executable is not a valid application for this OS platform"；
/// 这里按 PATH + PATHEXT 解析为绝对路径，并优先返回带扩展名的 .cmd/.exe 而不是无扩展名的同名字节。
/// 解析失败时保留原始命令，由传输层给出可读的安装提示。
/// </summary>
public static class McpCommandResolver
{
    private static readonly string[] DefaultWindowsPathExtensions = [".COM", ".EXE", ".BAT", ".CMD"];

    /// <summary>把裸命令解析为绝对路径；找不到时返回原值（由调用方决定如何报错）。</summary>
    public static string Resolve(string command)
        => TryResolve(command, out string? resolved) ? resolved! : command;

    /// <summary>尝试解析命令；带目录分隔符的命令只做存在性检查，不再搜索 PATH。</summary>
    public static bool TryResolve(string command, out string? resolved)
        => TryResolveOnPlatform(
            command,
            Environment.GetEnvironmentVariable("PATH"),
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows),
            Environment.GetEnvironmentVariable("PATHEXT"),
            File.Exists,
            out resolved);

    /// <summary>
    /// 平台可注入的解析实现，便于在任意宿主上单测 Windows 语义（含空格路径、.cmd 优先级）。
    /// Windows 下候选顺序：命令本身已带可执行扩展名 → 按 PATHEXT 补全 → 无扩展名兜底。
    /// 非 Windows 只接受原样命令。
    /// </summary>
    public static bool TryResolveOnPlatform(
        string command,
        string? pathVariable,
        bool isWindows,
        string? pathExtensions,
        Func<string, bool> exists,
        out string? resolved)
    {
        ArgumentNullException.ThrowIfNull(exists);
        resolved = null;
        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        string trimmed = command.Trim();
        bool hasDirectory = trimmed.Contains('\\') ||
                            trimmed.Contains('/') ||
                            Path.IsPathRooted(trimmed);
        if (hasDirectory)
        {
            // 显式路径：Windows 上允许省略扩展名，按 PATHEXT 补齐后检查。
            foreach (string candidate in isWindows ? ExplicitPathCandidates(trimmed, pathExtensions) : [trimmed])
            {
                if (exists(candidate))
                {
                    resolved = candidate;
                    return true;
                }
            }

            return false;
        }

        if (string.IsNullOrWhiteSpace(pathVariable))
        {
            return false;
        }

        // Windows 语义下单测可能跑在 Linux 宿主上，PATH 分隔符与路径拼接都必须按 isWindows 处理。
        char separator = isWindows ? ';' : Path.PathSeparator;
        foreach (string directory in pathVariable.Split(
                     separator,
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string normalized = isWindows ? directory.Trim('"') : directory;
            foreach (string candidate in Candidates(trimmed, isWindows, pathExtensions))
            {
                string full;
                try
                {
                    full = isWindows
                        ? normalized.TrimEnd('\\', '/') + '\\' + candidate
                        : Path.Combine(normalized, candidate);
                }
                catch (ArgumentException)
                {
                    continue;
                }

                if (exists(full))
                {
                    resolved = full;
                    return true;
                }
            }
        }

        return false;
    }

    public static bool IsAvailable(string command) => TryResolve(command, out _);

    /// <summary>
    /// 该可执行文件是否必须经 cmd.exe 启动。Windows 的 .cmd/.bat 是批处理脚本，
    /// CreateProcess 不能直接执行，必须由命令解释器读取。
    /// </summary>
    public static bool RequiresCommandShell(string? executable)
        => RequiresCommandShell(executable, RuntimeInformation.IsOSPlatform(OSPlatform.Windows));

    public static bool RequiresCommandShell(string? executable, bool isWindows)
    {
        if (!isWindows || string.IsNullOrWhiteSpace(executable))
        {
            return false;
        }

        string extension = Path.GetExtension(executable.Trim());
        return string.Equals(extension, ".cmd", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(extension, ".bat", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 构造 cmd.exe 的参数串：/d 跳过 AutoRun，/v:off 关闭延迟展开（避免 ! 被吞），
    /// /s 保留最外层引号内的原始语义，最后一个 /c 后的整段交给 cmd 解析。
    /// 输出形如：/d /v:off /s /c ""C:\Program Files\nodejs\npx.cmd" "-y" "pkg""
    /// </summary>
    public static string BuildCommandShellArguments(string executable, IEnumerable<string> arguments)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(arguments);

        // cmd 会在引号内展开 %VAR%，引号本身会终止引用段，二者都无法安全转义，直接拒绝并给出可读原因。
        if (executable.Contains('"') || executable.Contains('%'))
        {
            throw new InvalidOperationException(
                $"无法通过 cmd.exe 启动 '{executable}'：路径不能包含双引号或百分号。");
        }

        var builder = new System.Text.StringBuilder("/d /v:off /s /c \"\"");
        builder.Append(executable).Append('"');

        foreach (string argument in arguments)
        {
            string value = argument ?? string.Empty;
            if (value.Contains('"') || value.Contains('%'))
            {
                throw new InvalidOperationException(
                    $"无法通过 cmd.exe 传递参数 '{value}'：批处理启动不支持双引号或百分号，请改为直接指向可执行文件的完整路径。");
            }

            if (value.Contains('\0') || value.Contains('\r') || value.Contains('\n'))
            {
                throw new InvalidOperationException("无法通过 cmd.exe 传递包含换行或 NUL 的参数。");
            }

            builder.Append(" \"").Append(value).Append('"');
        }

        builder.Append('"');
        return builder.ToString();
    }

    /// <summary>是否属于 Node 包管理器命令（错误信息里补充安装提示）。</summary>
    public static bool IsMissingHint(string command)
    {
        string fileName = Path.GetFileName(command.Trim());
        return string.Equals(fileName, "npx", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(fileName, "npm", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(fileName, "pnpm", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>npx 不可用时的统一提示，管理页与测试连接都复用。</summary>
    public static string DescribeMissing(string command)
    {
        if (IsMissingHint(command))
        {
            return $"未找到命令 '{command}'：npx/npm 由 Node.js 提供，请安装 Node.js 18+ 并确认已加入 PATH，" +
                   "或在管理页停用此 MCP 服务器。";
        }

        return $"未找到命令 '{command}'：请确认已安装并加入 PATH，或在管理页停用此 MCP 服务器。";
    }

    private static IEnumerable<string> Candidates(string command, bool isWindows, string? pathExtensions)
    {
        if (!isWindows)
        {
            yield return command;
            yield break;
        }

        string extension = Path.GetExtension(command);
        List<string> extensions = ParsePathExtensions(pathExtensions);
        if (extensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
        {
            // 已显式指定扩展名：只认这一个，避免 npx.cmd 被解析成 npx.exe。
            yield return command;
            yield break;
        }

        // 关键修复：先按 PATHEXT 找 npx.cmd / npx.exe 等真实可执行文件，最后才回退到无扩展名。
        // 旧顺序先返回 "npx"，命中 Node 安装目录下的无扩展名文件，导致 CreateProcess 报平台不匹配。
        foreach (string candidateExtension in extensions)
        {
            yield return command + candidateExtension;
        }

        yield return command;
    }

    private static IEnumerable<string> ExplicitPathCandidates(string path, string? pathExtensions)
    {
        if (Path.HasExtension(path))
        {
            yield return path;
            yield break;
        }

        foreach (string candidateExtension in ParsePathExtensions(pathExtensions))
        {
            yield return path + candidateExtension;
        }

        yield return path;
    }

    private static List<string> ParsePathExtensions(string? pathExtensions)
    {
        if (string.IsNullOrWhiteSpace(pathExtensions))
        {
            return [.. DefaultWindowsPathExtensions];
        }

        // 只保留能被 CreateProcess / cmd.exe 直接执行的扩展名；
        // PATHEXT 里的 .VBS/.JS/.WSH 需要额外的宿主，纳入候选反而会把 MCP 启动引向错误文件。
        List<string> parsed = pathExtensions
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(item => item.StartsWith('.') && DefaultWindowsPathExtensions.Contains(item, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return parsed.Count > 0 ? parsed : [.. DefaultWindowsPathExtensions];
    }
}
