using System.Text.Json;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Cli.ConsoleUi;
using AgentHarness.Core.Agent;
using AgentHarness.Core.Diagnostics;

namespace AgentHarness.Cli;

/// <summary>评测用例：输入 + 期望工具轨迹 + 期望文本。</summary>
public sealed class EvalCase
{
    public string Name { get; set; } = "case";

    public string Input { get; set; } = string.Empty;

    public List<string> ExpectTools { get; set; } = [];

    public List<string> ForbidTools { get; set; } = [];

    public string? ExpectText { get; set; }
}

public sealed class EvalSuite
{
    public List<EvalCase> Cases { get; set; } = [];
}

public sealed record EvalCaseResult(string Name, bool Passed, string Detail, IReadOnlyList<string> Tools, string Text);

/// <summary>
/// 本地评测器（对应 agent-framework 的 Evaluation / LocalEvaluator）：
/// 对每个用例运行一次 Agent，核对工具轨迹与最终文本。
/// </summary>
public static class EvaluationRunner
{
    public static async Task<int> RunAsync(
        string suitePath,
        HarnessRuntime runtime,
        IHarnessLogger logger,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(suitePath))
        {
            Console.Error.WriteLine($"评测文件不存在：{suitePath}");
            return 2;
        }

        EvalSuite suite;
        try
        {
            suite = JsonSerializer.Deserialize<EvalSuite>(File.ReadAllText(suitePath), new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            }) ?? new EvalSuite();
        }
        catch (JsonException ex)
        {
            Console.Error.WriteLine($"评测文件解析失败：{ex.Message}");
            return 2;
        }

        if (suite.Cases.Count == 0)
        {
            Console.Error.WriteLine("评测套件没有用例。");
            return 2;
        }

        Ansi.Line($"== 评测：{Path.GetFileName(suitePath)}（{suite.Cases.Count} 个用例）==", ConsoleColor.Cyan);
        var results = new List<EvalCaseResult>();

        foreach (EvalCase testCase in suite.Cases)
        {
            var session = new AgentSession();
            var tools = new List<string>();
            string text = string.Empty;
            bool passed;
            string detail = string.Empty;

            try
            {
                AgentResponse response = await runtime.Agent
                    .RunAsync([ChatMessage.User(testCase.Input)], session, null, cancellationToken)
                    .ConfigureAwait(false);

                foreach (ChatMessage message in response.Messages)
                {
                    foreach (FunctionCallContent call in message.FunctionCalls)
                    {
                        tools.Add(call.Name);
                    }
                }

                text = response.Text;
                var problems = new List<string>();

                foreach (string expected in testCase.ExpectTools)
                {
                    if (!tools.Contains(expected, StringComparer.OrdinalIgnoreCase))
                    {
                        problems.Add($"未调用期望工具 {expected}");
                    }
                }

                foreach (string forbidden in testCase.ForbidTools)
                {
                    if (tools.Contains(forbidden, StringComparer.OrdinalIgnoreCase))
                    {
                        problems.Add($"调用了禁止工具 {forbidden}");
                    }
                }

                if (!string.IsNullOrWhiteSpace(testCase.ExpectText) &&
                    !text.Contains(testCase.ExpectText, StringComparison.OrdinalIgnoreCase))
                {
                    problems.Add($"最终文本未包含 '{testCase.ExpectText}'");
                }

                passed = problems.Count == 0;
                detail = problems.Count == 0 ? "通过" : string.Join("；", problems);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                passed = false;
                detail = $"{ex.GetType().Name}: {ex.Message}";
                logger.Debug("eval", ex.ToString());
            }

            results.Add(new EvalCaseResult(testCase.Name, passed, detail, tools, text));
            Ansi.Line(
                $"  {(passed ? "✓" : "✗")} {testCase.Name}  [工具: {(tools.Count == 0 ? "无" : string.Join(", ", tools))}]",
                passed ? ConsoleColor.Green : ConsoleColor.Red);
            if (!passed)
            {
                Ansi.Line($"    {detail}", ConsoleColor.DarkRed);
            }
        }

        int passedCount = results.Count(r => r.Passed);
        Ansi.Line($"\n评测结果：{passedCount}/{results.Count} 通过", passedCount == results.Count ? ConsoleColor.Green : ConsoleColor.Red);
        return passedCount == results.Count ? 0 : 1;
    }
}
