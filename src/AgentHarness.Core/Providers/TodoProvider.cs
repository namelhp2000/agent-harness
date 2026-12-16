using System.Text.Json;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Tools;

namespace AgentHarness.Core.Providers;

public sealed class TodoItem
{
    public string Id { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string? Description { get; set; }

    public bool Completed { get; set; }

    public string? CompletionReason { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>会话级待办清单状态。</summary>
public sealed class TodoState
{
    public List<TodoItem> Items { get; set; } = [];

    public int NextId { get; set; } = 1;
}

public sealed class TodoProviderOptions
{
    public string? Instructions { get; set; }

    public bool IncludeStateInInstructions { get; set; } = true;
}

/// <summary>
/// TodoProvider：给模型一套待办工具 + 状态注入，用于多步骤任务的计划跟踪。
/// 状态保存在会话 StateBag 中，因此可随会话序列化持久化。
/// </summary>
public sealed class TodoProvider : AIContextProvider
{
    public const string StateKey = "todo_state";

    private readonly TodoProviderOptions _options;
    private readonly object _gate = new();

    public TodoProvider(TodoProviderOptions? options = null) => this._options = options ?? new TodoProviderOptions();

    public override IReadOnlyList<string> StateKeys => [StateKey];

    public const string DefaultInstructions = """
        ## 待办清单（Todo）
        你可以使用待办工具管理多步骤任务：
        - `todos_add`：添加一条或多条待办（复杂任务先拆解再执行）
        - `todos_complete`：完成待办并说明完成原因
        - `todos_remove`：删除不再需要的待办
        - `todos_get_remaining`：查看尚未完成的待办
        简单任务无需创建待办，直接完成即可。用户改变需求时，同步更新待办列表。
        """;

    public IReadOnlyList<TodoItem> GetItems(AgentSession session)
    {
        lock (this._gate)
        {
            return this.GetState(session).Items.ToList();
        }
    }

    protected override ValueTask<AIContext> InvokingCoreAsync(InvokingContext context, CancellationToken cancellationToken = default)
    {
        var tools = new List<AITool>
        {
            AIFunctionFactory.Create(
                (string[] items) => this.AddItems(context.Session, items),
                "todos_add",
                "添加待办事项。items 为待办标题数组，一次可添加多条。"),
            AIFunctionFactory.Create(
                (string[] ids, string reason) => this.CompleteItems(context.Session, ids, reason),
                "todos_complete",
                "把指定 id 的待办标记为完成，并提供完成原因。"),
            AIFunctionFactory.Create(
                (string[] ids) => this.RemoveItems(context.Session, ids),
                "todos_remove",
                "按 id 删除待办事项。"),
            AIFunctionFactory.Create(
                () => this.GetRemaining(context.Session),
                "todos_get_remaining",
                "获取所有未完成的待办事项。"),
        };

        string instructions = this._options.Instructions ?? DefaultInstructions;
        if (this._options.IncludeStateInInstructions)
        {
            string snapshot = this.RenderSnapshot(context.Session);
            if (snapshot.Length > 0)
            {
                instructions += "\n\n当前待办状态：\n" + snapshot;
            }
        }

        return new ValueTask<AIContext>(new AIContext
        {
            Instructions = instructions,
            Tools = tools,
        });
    }

    private string RenderSnapshot(AgentSession session)
    {
        IReadOnlyList<TodoItem> items = this.GetItems(session);
        if (items.Count == 0)
        {
            return "(空)";
        }

        return string.Join("\n", items.Select(i => $"- [{i.Id}] {(i.Completed ? "已完成" : "未完成")} {i.Title}"));
    }

    private string AddItems(AgentSession session, string[] items)
    {
        if (items.Length == 0)
        {
            return "未提供任何待办标题。";
        }

        lock (this._gate)
        {
            TodoState state = this.GetState(session);
            var added = new List<TodoItem>();
            foreach (string title in items)
            {
                if (string.IsNullOrWhiteSpace(title))
                {
                    continue;
                }

                var item = new TodoItem
                {
                    Id = (state.NextId++).ToString(),
                    Title = title.Trim(),
                };

                state.Items.Add(item);
                added.Add(item);
            }

            this.SaveState(session, state);
            return "已添加待办：\n" + string.Join("\n", added.Select(i => $"- [{i.Id}] {i.Title}"));
        }
    }

    private string CompleteItems(AgentSession session, string[] ids, string reason)
    {
        lock (this._gate)
        {
            TodoState state = this.GetState(session);
            var completed = new List<TodoItem>();
            foreach (string id in ids)
            {
                TodoItem? item = state.Items.FirstOrDefault(i => i.Id == id.Trim());
                if (item is not null)
                {
                    item.Completed = true;
                    item.CompletionReason = reason;
                    item.CompletedAt = DateTimeOffset.UtcNow;
                    completed.Add(item);
                }
            }

            this.SaveState(session, state);
            return completed.Count == 0
                ? "没有找到匹配的待办 id。"
                : "已完成待办：\n" + string.Join("\n", completed.Select(i => $"- [{i.Id}] {i.Title}（{reason}）"));
        }
    }

    private string RemoveItems(AgentSession session, string[] ids)
    {
        lock (this._gate)
        {
            TodoState state = this.GetState(session);
            int removed = state.Items.RemoveAll(i => ids.Any(id => string.Equals(id.Trim(), i.Id, StringComparison.Ordinal)));
            this.SaveState(session, state);
            return $"已删除 {removed} 条待办。";
        }
    }

    private string GetRemaining(AgentSession session)
    {
        lock (this._gate)
        {
            List<TodoItem> remaining = this.GetState(session).Items.Where(i => !i.Completed).ToList();
            return remaining.Count == 0
                ? "没有未完成的待办。"
                : "未完成待办：\n" + string.Join("\n", remaining.Select(i => $"- [{i.Id}] {i.Title}"));
        }
    }

    private TodoState GetState(AgentSession session)
    {
        if (session.StateBag.TryGetValue(StateKey, out JsonElement element) && element.ValueKind == JsonValueKind.Object)
        {
            try
            {
                return element.Deserialize<TodoState>(AgentJson.Options) ?? new TodoState();
            }
            catch (JsonException)
            {
                return new TodoState();
            }
        }

        return new TodoState();
    }

    private void SaveState(AgentSession session, TodoState state)
        => session.StateBag.SetValue(StateKey, state);
}
