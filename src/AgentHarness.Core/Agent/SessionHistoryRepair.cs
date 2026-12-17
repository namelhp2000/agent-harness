using AgentHarness.Abstractions.Chat;

namespace AgentHarness.Core.Agent;

/// <summary>
/// 会话历史修复：为「携带工具调用但没有对应结果」的助手消息补齐错误结果。
/// 触发场景：单轮工具调用数超过 <c>maxToolCalls</c>、运行被取消、进程在工具执行过程中退出。
/// OpenAI 兼容接口要求每个 tool_call 都有对应的 tool 消息，否则整段历史会被服务端拒绝，
/// 会话从此不可重放——因此这里必须保证「有调用就有结果」的不变式。
/// </summary>
public static class SessionHistoryRepair
{
    public const string MissingResultText =
        "错误：该工具调用没有执行（上一轮运行被中断或超过工具调用上限），结果缺失。请根据当前情况重新判断是否需要再次调用。";

    /// <summary>修复历史，返回补齐的结果条数。</summary>
    public static int Repair(IList<ChatMessage> history)
    {
        ArgumentNullException.ThrowIfNull(history);
        int repaired = 0;

        for (int index = 0; index < history.Count; index++)
        {
            List<FunctionCallContent> calls = history[index].FunctionCalls.ToList();
            if (calls.Count == 0)
            {
                continue;
            }

            var answered = new HashSet<string>(StringComparer.Ordinal);
            int insertAt = index + 1;
            for (; insertAt < history.Count && history[insertAt].Role == ChatRole.Tool; insertAt++)
            {
                foreach (FunctionResultContent result in history[insertAt].FunctionResults)
                {
                    answered.Add(result.CallId);
                }
            }

            List<FunctionCallContent> missing = calls
                .Where(call => !answered.Contains(call.CallId))
                .ToList();
            if (missing.Count == 0)
            {
                continue;
            }

            var toolMessage = new ChatMessage(ChatRole.Tool);
            foreach (FunctionCallContent call in missing)
            {
                toolMessage.Contents.Add(new FunctionResultContent(
                    call.CallId,
                    call.Name,
                    MissingResultText,
                    isError: true));
            }

            // 插到已有的工具结果之后，保持「助手调用 → 全部工具结果」的连续结构。
            history.Insert(insertAt, toolMessage);
            repaired += missing.Count;
        }

        return repaired;
    }
}
