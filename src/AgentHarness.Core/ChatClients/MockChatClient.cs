using System.Text;
using System.Text.Json;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;

namespace AgentHarness.Core.ChatClients;

/// <summary>
/// 离线 Mock 模型：不访问网络，用确定性规则驱动工具调用，用于演示与自测整个 harness 链路
/// （模型 -> 工具 -> 结果回填 -> 最终回答）。真实场景请配置 HARNESS_MODEL_PROVIDER=openai。
/// </summary>
public sealed class MockChatClient : IChatClient
{
    public string ProviderName => "mock(offline)";

    public Task<ChatResponse> GetResponseAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ChatMessage? last = messages.Count > 0 ? messages[^1] : null;
        string lastUserText = messages.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? string.Empty;

        // 多模态演示：仅当本轮用户消息（最后一条用户消息）带图片时说明收到图片；
        // 历史里存在图片不应影响后续无关轮次（否则同一会话之后的提问都会被当成图片消息）。
        ChatMessage? imageMessage = last is { Role: ChatRole.User, HasImages: true } ? last : null;
        if (imageMessage is not null && last is not null && last.Role != ChatRole.Tool)
        {
            List<ImageContent> images = imageMessage.Images.ToList();
            string detail = string.Join("\n", images.Select(image =>
                $"  - {(string.IsNullOrWhiteSpace(image.Name) ? "图片" : image.Name)}：{image.InferMediaType()}" +
                (image.SizeBytes is int size ? $"，{Math.Round(size / 1024d, 1)} KB" : "（远端地址）")));

            var message = new ChatMessage(ChatRole.Assistant);
            message.Contents.Add(new ReasoningContent(
                "（离线 Mock 模型的思考过程）这条用户消息带有图片。我先统计图片数量、MIME 与体积，确认校验链路通过，" +
                "再给出演示回答；真实模型会直接理解图像内容。"));
            message.Contents.Add(new TextContent(
                $"（离线 Mock 模型）已收到 {images.Count} 张图片：\n{detail}\n\n" +
                "这条链路演示了：前端选择/粘贴图片 → /api/chat 校验（MIME/单张/总量/数量）→ " +
                "消息 content array → 会话持久化（刷新后缩略图可恢复）。\n" +
                "接入真实视觉模型（models.<name>.supportsVision=true）后即可让模型理解图片内容。"));
            return Task.FromResult(new ChatResponse(message, ChatFinishReason.Stop));
        }

        // 工具结果回填：决定是继续调用工具，还是给出最终回答。
        if (last is not null && last.Role == ChatRole.Tool)
        {
            FunctionResultContent? result = last.FunctionResults.FirstOrDefault();
            string previousToolName = FindPreviousCallName(messages, result?.CallId);

            if (previousToolName == "list_skills" && result is not null)
            {
                string? firstName = TryGetFirstSkillName(result.Result);
                if (firstName is not null && FindTool(options, "load_skill") is AITool skillTool)
                {
                    return Task.FromResult(ToolCall(skillTool.Name, JsonSerializer.Serialize(new { name = firstName })));
                }
            }

            // 离线演示渐进披露的后续步骤：加载技能后按需读取资源、运行脚本。
            if (result is not null &&
                previousToolName is "load_skill" or "read_skill_resource" &&
                Contains(lastUserText, "资源", "脚本", "resource", "script"))
            {
                (string? skillName, string? resource, string? script) = ParseSkillTrace(messages, result.Result);

                if (previousToolName == "load_skill" &&
                    Contains(lastUserText, "资源", "resource") &&
                    skillName is not null && resource is not null &&
                    FindTool(options, "read_skill_resource") is AITool readTool)
                {
                    return Task.FromResult(ToolCall(
                        readTool.Name,
                        JsonSerializer.Serialize(new { skill = skillName, path = resource })));
                }

                if (Contains(lastUserText, "脚本", "script") &&
                    skillName is not null && script is not null &&
                    FindTool(options, "run_skill_script") is AITool scriptTool)
                {
                    return Task.FromResult(ToolCall(
                        scriptTool.Name,
                        JsonSerializer.Serialize(new { skill = skillName, script, arguments = "--help" })));
                }
            }

            if (previousToolName.Contains("background_spawn", StringComparison.OrdinalIgnoreCase) &&
                result is not null &&
                TryGetJsonString(result.Result, "taskId") is string taskId &&
                FindTool(options, "background_result") is AITool backgroundResult)
            {
                return Task.FromResult(ToolCall(
                    backgroundResult.Name,
                    JsonSerializer.Serialize(new { task_id = taskId, wait_seconds = 10 })));
            }

            if (previousToolName.Contains("background_result", StringComparison.OrdinalIgnoreCase) && result is not null)
            {
                string status = TryGetJsonString(result.Result, "status") ?? "unknown";
                string content = TryGetJsonString(result.Result, "result") ?? result.Result;
                return Task.FromResult(new ChatResponse(
                    ChatMessage.Assistant(
                        $"（离线 Mock 模型）后台任务状态：{status}\n\n{Truncate(content, 1200)}\n\n" +
                        "这条链路演示了：父智能体派生后台任务 → 后台并发执行 → 结果回读。"),
                    ChatFinishReason.Stop));
            }

            if (previousToolName == "ask_user" && result is not null)
            {
                string answer = result.Result;
                return Task.FromResult(new ChatResponse(
                    ChatMessage.Assistant(
                        $"（离线 Mock 模型）已收到你的澄清：{answer}\n\n" +
                        "我会按这个范围继续执行。这条链路演示了：模型调用 ask_user → 运行挂起 → 用户回答 → " +
                        "回答作为工具结果回填 → 同一轮继续生成最终回答。"),
                    ChatFinishReason.Stop));
            }

            string summary = result is null ? "（没有结果）" : Truncate(result.Result, 1200);
            return Task.FromResult(new ChatResponse(
                ChatMessage.Assistant(
                    $"（离线 Mock 模型）工具 `{previousToolName}` 已执行完毕，结果如下：\n\n{summary}\n\n" +
                    "这条链路演示了：模型请求工具 → harness 审批/执行 → 结果回填 → 模型总结。配置真实模型后即可获得自然语言推理。"),
                ChatFinishReason.Stop));
        }

        // 根据用户意图选择工具。
        string text = lastUserText;

        // 通用工具调用演示：`调用工具 <名称> [JSON 参数]`。
        // 用于离线确定性验证任意工具（MCP 远端工具、大输出落盘、read_tool_result 回读等），
        // 不依赖真实模型的函数调用能力；未匹配到工具时继续走下面的关键词规则。
        if (TryParseExplicitToolCall(text, options, out AITool? explicitTool, out string explicitArgs))
        {
            return Task.FromResult(ToolCall(explicitTool.Name, explicitArgs));
        }

        // 消息里带 URL 时走 HTTP 抓取，便于离线验证网络工具链路（真实主机由配置白名单约束）。
        string? url = text
            .Split([' ', '\n', '\r', '\t', '"', '，', '。'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(part => part.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                    part.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
        if (url is not null && FindTool(options, "http_get") is AITool httpTool)
        {
            return Task.FromResult(ToolCall(httpTool.Name, JsonSerializer.Serialize(new { url })));
        }

        // 真实技能端到端演示：直接运行 web-search 脚本（离线 Mock 也能验证脚本 → spill → 模型回填链路）。
        if (Contains(text, "网络搜索", "联网搜索", "web-search", "websearch") &&
            FindTool(options, "run_skill_script") is AITool webSearchTool)
        {
            string query = Contains(text, "北京") ? "北京 人工智能 最新进展" : "AI 最新资讯";
            return Task.FromResult(ToolCall(
                webSearchTool.Name,
                JsonSerializer.Serialize(new
                {
                    skill = "web-search",
                    script = "scripts/search.py",
                    arguments = $"\"{query}\" --limit 5 --timeout 8",
                })));
        }

        if (Contains(text, "时间", "几点", "time", "date", "日期"))
        {
            AITool? tool = FindTool(options, "time") ?? FindTool(options, "now");
            if (tool is not null)
            {
                return Task.FromResult(ToolCall(tool.Name, tool.Name.Contains("time", StringComparison.OrdinalIgnoreCase)
                    ? "{\"timezone\":\"Asia/Shanghai\"}"
                    : "{}"));
            }
        }

        if (Contains(text, "后台任务", "后台智能体", "background agent", "background task"))
        {
            AITool? spawnTool = FindTool(options, "background_spawn");
            if (spawnTool is not null)
            {
                return Task.FromResult(ToolCall(spawnTool.Name, JsonSerializer.Serialize(new
                {
                    prompt = "用一句话说明你已经完成了这项工作。",
                    title = "Mock 后台任务",
                })));
            }
        }

        // 四形态演示钩子（仅当运行时装了 ask_user 工具时触发），用于离线验证：
        // 纯文本 / 单选 / 多选 / 单选（多选）+「其他」。
        if (FindTool(options, "ask_user") is AITool formAskTool)
        {
            // 多题表单：单选 + 多选 + 文本 + 确认，用于离线验证内置 user input 契约。
            if (Contains(text, "多题澄清"))
            {
                return Task.FromResult(ToolCall(formAskTool.Name, JsonSerializer.Serialize(new
                {
                    title = "发布前确认",
                    questions = new object[]
                    {
                        new
                        {
                            id = "goal",
                            question = "本次发布的主要目标？",
                            type = "single",
                            options = new object[]
                            {
                                new { value = "fix", label = "修缺陷", description = "只修问题，不加功能" },
                                new { value = "feature", label = "加功能" },
                            },
                            required = true,
                        },
                        new
                        {
                            id = "modules",
                            question = "涉及哪些模块？（可多选）",
                            type = "multi",
                            options = new object[]
                            {
                                new { value = "front", label = "前端" },
                                new { value = "back", label = "后端" },
                                new { value = "db", label = "数据库" },
                            },
                            minSelections = 1,
                            maxSelections = 2,
                            required = true,
                        },
                        new
                        {
                            id = "note",
                            question = "补充说明（可留空）",
                            type = "text",
                            required = false,
                            placeholder = "例如：本次只灰度 10%",
                            maxLength = 100,
                        },
                        new
                        {
                            id = "confirm",
                            question = "确认按以上范围发布？",
                            type = "confirm",
                            required = true,
                        },
                    },
                })));
            }

            if (Contains(text, "纯文本澄清"))
            {
                return Task.FromResult(ToolCall(formAskTool.Name, JsonSerializer.Serialize(new
                {
                    question = "请用一句话描述这次要优化的范围（不少于 6 个字）",
                    allowFreeText = true,
                    maxLength = 120,
                    placeholder = "例如：登录页的表单校验",
                })));
            }

            if (Contains(text, "单选澄清"))
            {
                return Task.FromResult(ToolCall(formAskTool.Name, JsonSerializer.Serialize(new
                {
                    question = "请选择本次改动的主目标",
                    options = new[] { "修缺陷", "加功能", "重构" },
                    allowFreeText = false,
                    multiple = false,
                })));
            }

            if (Contains(text, "多选其他", "多选+其他"))
            {
                return Task.FromResult(ToolCall(formAskTool.Name, JsonSerializer.Serialize(new
                {
                    question = "请选择受影响的模块（可多选，可自定义）",
                    options = new[] { "前端", "后端", "数据库" },
                    multiple = true,
                    allowFreeText = false,
                    allowOther = true,
                    otherLabel = "其他模块",
                })));
            }

            if (Contains(text, "其他澄清", "单选其他", "单选+其他"))
            {
                return Task.FromResult(ToolCall(formAskTool.Name, JsonSerializer.Serialize(new
                {
                    question = "请选择部署环境",
                    options = new[] { "测试", "预发", "生产" },
                    multiple = false,
                    allowFreeText = false,
                    allowOther = true,
                    otherLabel = "Other",
                })));
            }
        }

        // 多选 + 约束演示：用于离线验证结构化问题契约（多选、默认值、长度上限）。
        if (FindTool(options, "ask_user") is AITool multiAskTool && Contains(text, "多选澄清"))
        {
            return Task.FromResult(ToolCall(multiAskTool.Name, JsonSerializer.Serialize(new
            {
                question = "请选择要包含的章节（可多选）",
                options = new[] { "安装", "配置", "使用", "FAQ" },
                allowFreeText = true,
                multiple = true,
                maxLength = 20,
                defaultValue = "安装",
                placeholder = "也可以补充说明",
            })));
        }

        // 反问 / 澄清演示：仅当运行时装了 ask_user 工具时触发，便于离线验证挂起-回答-恢复链路。
        if (FindTool(options, "ask_user") is AITool askTool &&
            Contains(text, "信息不全", "先问我", "向我提问", "澄清一下"))
        {
            return Task.FromResult(ToolCall(askTool.Name, JsonSerializer.Serialize(new
            {
                question = "请补充这个任务的目标与范围？",
                options = new[] { "只做演示", "按默认范围处理" },
                allowFreeText = true,
            })));
        }

        if (Contains(text, "技能", "skill"))
        {
            AITool? listTool = FindTool(options, "list_skills");
            if (listTool is not null)
            {
                return Task.FromResult(ToolCall(listTool.Name, "{}"));
            }
        }

        // 会话记忆写入：便于离线验证 FileMemoryProvider 的工具注入与执行。
        if (Contains(text, "记住", "记忆", "memory") && FindTool(options, "memory_write") is AITool memoryTool)
        {
            return Task.FromResult(ToolCall(
                memoryTool.Name,
                JsonSerializer.Serialize(new { name = "mock-note", content = text })));
        }

        if (Contains(text, "待办", "todo", "计划"))
        {
            AITool? todoTool = FindTool(options, "todos_add");
            if (todoTool is not null)
            {
                return Task.FromResult(ToolCall(todoTool.Name, JsonSerializer.Serialize(new
                {
                    items = new[] { "分析需求", "执行任务" },
                })));
            }
        }

        // 精确替换：先执行“写文件”生成 mock-demo.txt，再发“演示精确替换”即可验证 edit_file 与 diff 链路。
        if (Contains(text, "精确替换", "编辑文件", "edit file", "替换文件"))
        {
            AITool? editTool = FindTool(options, "edit_file");
            if (editTool is not null)
            {
                return Task.FromResult(ToolCall(editTool.Name, JsonSerializer.Serialize(new
                {
                    path = "mock-demo.txt",
                    oldString = "离线 Mock",
                    newString = "离线 Mock（已精确替换）",
                })));
            }
        }

        if (Contains(text, "写文件", "写入文件", "保存文件", "写个文件", "写一个文件", "创建文件", "新建文件", "write file"))
        {
            AITool? writeTool = FindTool(options, "write_file");
            if (writeTool is not null)
            {
                return Task.FromResult(ToolCall(writeTool.Name, JsonSerializer.Serialize(new
                {
                    path = "mock-demo.txt",
                    content = $"这是由离线 Mock 模型写入的演示文件。\n时间：{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}",
                })));
            }
        }

        if (Contains(text, "单词", "词数", "字数", "word count", "word_count"))
        {
            AITool? wordCount = FindTool(options, "word_count");
            if (wordCount is not null)
            {
                return Task.FromResult(ToolCall(wordCount.Name, JsonSerializer.Serialize(new { text })));
            }
        }

        if (Contains(text, "目录", "文件", "file", "list", "ls"))
        {
            AITool? listDir = FindTool(options, "list_directory");
            if (listDir is not null)
            {
                return Task.FromResult(ToolCall(listDir.Name, "{\"path\":\".\"}"));
            }
        }

        if (Contains(text, "mcp", "服务器"))
        {
            List<string> mcpTools = (options?.Tools ?? new List<AITool>())
                .Where(t => t.Category == "mcp")
                .Select(t => t.Name)
                .ToList();

            string answer = mcpTools.Count > 0
                ? "已连接的 MCP 工具：\n" + string.Join("\n", mcpTools.Select(t => "  - " + t))
                : "当前没有已连接的 MCP 工具。";
            return Task.FromResult(new ChatResponse(ChatMessage.Assistant(answer), ChatFinishReason.Stop));
        }

        string toolList = string.Join("\n", (options?.Tools ?? new List<AITool>()).Take(40).Select(t => $"  - {t.Name}: {t.Description}"));
        string greeting = $"""
            （离线 Mock 模型）我收到了你的消息："{Truncate(text, 200)}"

            当前可用工具（{options?.Tools.Count ?? 0} 个）：
            {toolList}

            可以试试这些指令来验证 harness 能力：
              - "现在几点了"        -> 触发工具调用（MCP/本地时间）
              - "列出技能"          -> 技能渐进披露：list_skills -> load_skill
              - "帮我列个待办"      -> TodoProvider 状态注入
              - "看看工作目录文件"  -> 文件工具
              - "帮我写个文件"      -> 写文件（触发审批交互）
              - "有哪些 mcp 工具"   -> MCP 工具发现

            注意：这是离线 Mock，接入真实模型请设置 HARNESS_MODEL_PROVIDER 等环境变量。
            """;

        return Task.FromResult(new ChatResponse(BuildGreeting(greeting), ChatFinishReason.Stop));
    }

    /// <summary>给默认回答加上一段思考过程，便于离线验证 reasoning 解析 / 推送 / 持久化链路。</summary>
    private static ChatMessage BuildGreeting(string text)
    {
        var message = new ChatMessage(ChatRole.Assistant);
        message.Contents.Add(new ReasoningContent(
            "（离线 Mock 模型的思考过程）用户在和我打招呼或提出通用问题。当前是离线演示，没有真实模型推理，" +
            "我按可用工具清单给出一份能力说明，并附上可直接验证的示例指令。"));
        message.Contents.Add(new TextContent(text));
        return message;
    }

    private static bool Contains(string text, params string[] keywords)
        => keywords.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase));

    /// <summary>解析 `调用工具 名称 {json}`；名称必须精确匹配当前可用工具。</summary>
    private static bool TryParseExplicitToolCall(
        string text,
        ChatOptions? options,
        out AITool tool,
        out string argumentsJson)
    {
        tool = null!;
        argumentsJson = "{}";
        const string marker = "调用工具";
        int index = text.IndexOf(marker, StringComparison.Ordinal);
        if (index < 0)
        {
            return false;
        }

        string rest = text[(index + marker.Length)..].Trim();
        if (rest.Length == 0)
        {
            return false;
        }

        int split = rest.IndexOfAny([' ', '\n', '\r', '\t']);
        string name = split < 0 ? rest : rest[..split];
        string arguments = split < 0 ? "{}" : rest[split..].Trim();
        if (arguments.Length == 0)
        {
            arguments = "{}";
        }

        AITool? matched = (options?.Tools ?? new List<AITool>())
            .FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
        if (matched is null)
        {
            return false;
        }

        tool = matched;
        argumentsJson = arguments.StartsWith('{') ? arguments : "{}";
        return true;
    }

    private static AITool? FindTool(ChatOptions? options, string nameFragment)
        => (options?.Tools ?? new List<AITool>())
            .FirstOrDefault(t => t.Name.Contains(nameFragment, StringComparison.OrdinalIgnoreCase));

    private static ChatResponse ToolCall(string name, string argumentsJson)
    {
        JsonElement args;
        try
        {
            args = JsonDocument.Parse(argumentsJson).RootElement.Clone();
        }
        catch (JsonException)
        {
            args = JsonDocument.Parse("{}").RootElement.Clone();
        }

        var message = new ChatMessage(ChatRole.Assistant);
        message.Contents.Add(new FunctionCallContent("call_" + Guid.NewGuid().ToString("N")[..8], name, args, argumentsJson));
        return new ChatResponse(message, ChatFinishReason.ToolCalls);
    }

    private static string FindPreviousCallName(IReadOnlyList<ChatMessage> messages, string? callId)
    {
        for (int i = messages.Count - 1; i >= 0; i--)
        {
            foreach (FunctionCallContent call in messages[i].FunctionCalls)
            {
                if (callId is null || call.CallId == callId)
                {
                    return call.Name;
                }
            }
        }

        return string.Empty;
    }

    /// <summary>从 load_skill 结果中解析技能名、首个资源与首个脚本，供 Mock 演示资源/脚本链路。</summary>
    private static (string? Skill, string? Resource, string? Script) ParseSkillTrace(
        IReadOnlyList<ChatMessage> messages,
        string current)
    {
        string? text = current.Contains("<skill name=", StringComparison.Ordinal) ? current : null;
        if (text is null)
        {
            for (int i = messages.Count - 1; i >= 0 && text is null; i--)
            {
                foreach (FunctionResultContent result in messages[i].FunctionResults)
                {
                    if (result.Result.Contains("<skill name=", StringComparison.Ordinal))
                    {
                        text = result.Result;
                        break;
                    }
                }
            }
        }

        if (text is null)
        {
            return (null, null, null);
        }

        int start = text.IndexOf("<skill name=\"", StringComparison.Ordinal);
        string? skill = null;
        if (start >= 0)
        {
            start += "<skill name=\"".Length;
            int end = text.IndexOf('"', start);
            if (end > start)
            {
                skill = text[start..end];
            }
        }

        return (skill, FirstListValue(text, "资源文件："), FirstListValue(text, "脚本："));
    }

    private static string? FirstListValue(string text, string label)
    {
        int index = text.IndexOf(label, StringComparison.Ordinal);
        if (index < 0)
        {
            return null;
        }

        string rest = text[(index + label.Length)..];
        int newline = rest.IndexOf('\n');
        string line = (newline >= 0 ? rest[..newline] : rest).Trim();
        string? first = line.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        return string.IsNullOrWhiteSpace(first) ? null : first;
    }

    private static string? TryGetFirstSkillName(string json)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            JsonElement array = root.ValueKind == JsonValueKind.Array
                ? root
                : root.TryGetProperty("skills", out JsonElement skills) ? skills : default;

            if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() == 0)
            {
                return null;
            }

            JsonElement first = array[0];
            return first.ValueKind == JsonValueKind.String
                ? first.GetString()
                : first.TryGetProperty("name", out JsonElement name) ? name.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? TryGetJsonString(string json, string property)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty(property, out JsonElement value) &&
                   value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max] + "…";

    public void Dispose()
    {
    }
}

/// <summary>脚本化模型：按预设步骤返回响应，用于自测（不依赖任何网络）。</summary>
public sealed class ScriptedChatClient : IChatClient
{
    private readonly Queue<Func<IReadOnlyList<ChatMessage>, ChatOptions?, ChatResponse>> _steps = new();

    public List<IReadOnlyList<ChatMessage>> Requests { get; } = [];

    public string ProviderName => "scripted";

    public ScriptedChatClient Then(Func<IReadOnlyList<ChatMessage>, ChatOptions?, ChatResponse> step)
    {
        this._steps.Enqueue(step);
        return this;
    }

    public ScriptedChatClient ThenText(string text)
        => this.Then((_, _) => new ChatResponse(ChatMessage.Assistant(text), ChatFinishReason.Stop));

    public ScriptedChatClient ThenCallTool(string toolName, string argumentsJson = "{}")
    {
        return this.Then((_, _) =>
        {
            var message = new ChatMessage(ChatRole.Assistant);
            message.Contents.Add(new FunctionCallContent(
                "call_" + Guid.NewGuid().ToString("N")[..8],
                toolName,
                JsonUtils.ParseSafe(argumentsJson),
                argumentsJson));
            return new ChatResponse(message, ChatFinishReason.ToolCalls);
        });
    }

    /// <summary>在同一轮助手消息中返回多个工具调用，用于验证并行批次。</summary>
    public ScriptedChatClient ThenCallTools(params (string ToolName, string ArgumentsJson)[] calls)
    {
        return this.Then((_, _) =>
        {
            var message = new ChatMessage(ChatRole.Assistant);
            foreach ((string toolName, string argumentsJson) in calls)
            {
                message.Contents.Add(new FunctionCallContent(
                    "call_" + Guid.NewGuid().ToString("N")[..8],
                    toolName,
                    JsonUtils.ParseSafe(argumentsJson),
                    argumentsJson));
            }

            return new ChatResponse(message, ChatFinishReason.ToolCalls);
        });
    }

    public Task<ChatResponse> GetResponseAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        this.Requests.Add(messages.Select(m => m.Clone()).ToList());

        if (this._steps.Count == 0)
        {
            throw new InvalidOperationException("ScriptedChatClient 脚本已耗尽，但模型仍被调用。");
        }

        return Task.FromResult(this._steps.Dequeue()(messages, options));
    }

    public void Dispose()
    {
    }
}

internal static class JsonUtils
{
    public static JsonElement ParseSafe(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return JsonDocument.Parse("{}").RootElement.Clone();
        }

        try
        {
            return JsonDocument.Parse(json).RootElement.Clone();
        }
        catch (JsonException)
        {
            return JsonDocument.Parse("{}").RootElement.Clone();
        }
    }
}
