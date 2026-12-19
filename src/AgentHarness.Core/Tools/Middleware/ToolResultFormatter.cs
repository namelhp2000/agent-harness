using System.Text.Json;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;

namespace AgentHarness.Core.Tools.Middleware;

/// <summary>工具结果的格式化与解包：终端只负责拿到原始返回值，格式化统一放在投影阶段。</summary>
internal static class ToolResultFormatter
{
    public static string Format(object? value)
    {
        return value switch
        {
            null => "(工具执行成功，无返回内容)",
            string text => text,
            JsonElement element => element.ValueKind == JsonValueKind.String ? element.GetString() ?? string.Empty : element.GetRawText(),
            _ => JsonSerializer.Serialize(value, AgentJson.Indented),
        };
    }

    public static async Task<object?> UnwrapAsync(object? result)
    {
        switch (result)
        {
            case null:
                return null;
            case Task task:
                await task.ConfigureAwait(false);
                return task.GetType().GetProperty("Result")?.GetValue(task);
            case ValueTask valueTask:
                await valueTask.ConfigureAwait(false);
                return null;
            default:
                return result;
        }
    }

    public static string? TryGetString(AIFunctionArguments arguments, string key)
    {
        if (!arguments.TryGetValue(key, out object? value) || value is null)
        {
            return null;
        }

        return value switch
        {
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            _ => null,
        };
    }
}
