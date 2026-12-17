namespace AgentHarness.Core.Commands;

/// <summary>一条自定义斜杠命令：只负责把输入展开成提示词，不直接执行任何外部命令。</summary>
public sealed class CommandDefinition
{
    public string Name { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    /// <summary>提示词模板；<c>{args}</c> 会被替换为用户输入，模板不含占位符时参数追加到末尾。</summary>
    public string Template { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    /// <summary>是否允许携带参数；为 false 时带参数会被拒绝。</summary>
    public bool AllowArguments { get; set; } = true;
}

/// <summary>
/// 斜杠命令解析：只在「第一段命令名与已配置命令完全匹配」时展开，
/// 因此以 <c>/</c> 开头的绝对路径等普通文本不会被误判。
/// </summary>
public static class CommandCatalog
{
    public static bool TryMatch(
        string? input,
        IReadOnlyList<CommandDefinition> commands,
        out CommandDefinition? command,
        out string arguments)
    {
        command = null;
        arguments = string.Empty;
        if (string.IsNullOrWhiteSpace(input) || commands.Count == 0)
        {
            return false;
        }

        string text = input.TrimStart();
        if (text.Length < 2 || text[0] != '/')
        {
            return false;
        }

        int space = text.IndexOfAny([' ', '\t', '\r', '\n']);
        string name = (space < 0 ? text[1..] : text[1..space]).Trim();
        if (name.Length == 0)
        {
            return false;
        }

        CommandDefinition? match = commands.FirstOrDefault(item =>
            item.Enabled && item.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            return false;
        }

        command = match;
        arguments = space < 0 ? string.Empty : text[(space + 1)..].Trim();
        return true;
    }

    /// <summary>展开提示词；参数为空时保留模板原文（避免出现空的「用户输入：」段落）。</summary>
    public static string Expand(CommandDefinition command, string arguments)
    {
        if (!command.AllowArguments && arguments.Length > 0)
        {
            throw new InvalidOperationException($"命令 /{command.Name} 不接受参数。");
        }

        const string placeholder = "{args}";
        string template = command.Template ?? string.Empty;
        bool hasPlaceholder = template.Contains(placeholder, StringComparison.OrdinalIgnoreCase);
        string prompt = hasPlaceholder
            ? template.Replace(placeholder, arguments, StringComparison.OrdinalIgnoreCase)
            : template;

        if (arguments.Length > 0 && !hasPlaceholder)
        {
            prompt = prompt.TrimEnd() + "\n\n" + arguments;
        }

        return prompt.Trim();
    }
}
