using AgentHarness.Abstractions.Agent;

namespace AgentHarness.Core.Agent;

/// <summary>
/// 确定性反问判定：只处理「动作明确、对象缺失」这类可枚举的歧义，
/// 规则是数据（可由 elicitation.rules 覆盖），不把判断散落成 if。
/// 更细的语义歧义交给模型调用 ask_user 工具处理。
/// </summary>
public static class ElicitationDetector
{
    /// <summary>未配置规则时使用的内置规则；刻意保守，避免打断正常请求。</summary>
    public static IReadOnlyList<ElicitationRule> DefaultRules { get; } =
    [
        new ElicitationRule(
            "write-file-target",
            ["写入文件", "保存到文件", "创建文件", "新建文件", "把这段内容写到"],
            [".txt", ".md", ".json", ".csv", ".cs", ".py", ".js", ".yaml", ".yml", "/", "\\", "路径", "文件名", "命名为"],
            "要把内容写入哪个文件？可以给出文件名或路径。",
            ["mock-demo.txt", "notes.md"]),
        new ElicitationRule(
            "delete-target",
            ["删除文件", "删掉文件", "删除目录", "清理文件"],
            [".txt", ".md", ".json", ".csv", ".cs", ".py", ".js", "/", "\\", "路径", "文件名"],
            "要删除哪个文件或目录？请给出明确路径。",
            []),
        new ElicitationRule(
            "summarize-target",
            ["总结一下", "分析一下", "优化一下", "改一下", "整理一下"],
            ["这份", "这个文件", "这段", "以下", "上面", "代码", "文档", "日志", "链接", "http", "工作目录",
             "readme", "文件", "目录", "章节", "页面", "函数", "接口", "模块", "配置", "计划"],
            "要处理的具体对象是什么？可以给出文件路径、粘贴内容，或说明范围。",
            ["当前工作目录", "我下一条消息里给出"],
            AllowFreeText: true,
            MaxLength: 20),
    ];

    /// <summary>命中规则时返回反问请求；未命中返回 null。同一轮只取第一条命中的规则。</summary>
    public static ElicitationRequest? Detect(
        string text,
        IReadOnlyList<ElicitationRule>? rules,
        int timeoutSeconds = 300)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        IReadOnlyList<ElicitationRule> effective = rules is { Count: > 0 } ? rules : DefaultRules;
        string normalized = text.Trim();
        foreach (ElicitationRule rule in effective)
        {
            if (rule.Keywords.Count == 0 || string.IsNullOrWhiteSpace(rule.Question))
            {
                continue;
            }

            if (rule.MaxLength is int maxLength && normalized.Length > maxLength)
            {
                continue;
            }

            bool matchesIntent = rule.Keywords.Any(keyword =>
                !string.IsNullOrWhiteSpace(keyword) &&
                normalized.Contains(keyword, StringComparison.OrdinalIgnoreCase));
            if (!matchesIntent)
            {
                continue;
            }

            // RequireAny 表示「必须至少出现一个才说明信息完整」；为空表示不做缺槽判断。
            bool hasSlot = rule.RequireAny.Any(token =>
                !string.IsNullOrWhiteSpace(token) &&
                normalized.Contains(token, StringComparison.OrdinalIgnoreCase));
            if (hasSlot)
            {
                continue;
            }

            string id = "elicit_" + Guid.NewGuid().ToString("N")[..12];
            IReadOnlyList<ElicitationOption> options = rule.Options
                .Select(option => new ElicitationOption(option))
                .ToList();
            return new ElicitationRequest(
                id,
                rule.Question,
                options,
                rule.AllowFreeText,
                timeoutSeconds)
            {
                Source = "preflight",
                Reason = rule.Id,
                Title = "需要补充信息",
                Questions =
                [
                    new ElicitationQuestion(
                        "q1",
                        rule.Question,
                        options.Count > 0 ? ElicitationTypes.Single : ElicitationTypes.Text,
                        options,
                        Required: true,
                        MaxLength: rule.MaxLength,
                        AllowFreeText: rule.AllowFreeText),
                ],
            };
        }

        return null;
    }
}
