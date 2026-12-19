using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentHarness.DemoMcpServer;

/// <summary>
/// 最小可用的 MCP 服务器：实现 initialize / tools / resources / prompts，
/// 传输方式为 stdio + 换行分隔的 JSON-RPC 2.0。
/// 只依赖 BCL，方便 harness 端到端验证 MCP 集成。
/// </summary>
internal static class Program
{
    private const string ProtocolVersion = "2024-11-05";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
    };

    private static async Task<int> Main()
    {
        using var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        await using var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false))
        {
            AutoFlush = true,
        };

        Log("demo-mcp-server 已启动，等待 JSON-RPC 请求...");

        while (true)
        {
            string? line = await stdin.ReadLineAsync().ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            JsonObject? request;
            try
            {
                request = JsonNode.Parse(line) as JsonObject;
            }
            catch (JsonException)
            {
                Log($"收到非法 JSON：{line}");
                continue;
            }

            if (request is null)
            {
                continue;
            }

            JsonNode? id = request["id"];
            string? method = request["method"]?.GetValue<string>();
            JsonObject? parameters = request["params"] as JsonObject;

            if (method is null)
            {
                continue;
            }

            Log($"<- {method}");

            try
            {
                (JsonObject? result, JsonObject? error) = Dispatch(method, parameters);

                // 通知（无 id）不需要响应
                if (id is null)
                {
                    continue;
                }

                var response = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id.DeepClone(),
                };

                if (error is not null)
                {
                    response["error"] = error;
                }
                else
                {
                    response["result"] = result ?? new JsonObject();
                }

                await stdout.WriteLineAsync(response.ToJsonString(JsonOptions)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (id is not null)
                {
                    var response = new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = id.DeepClone(),
                        ["error"] = new JsonObject
                        {
                            ["code"] = -32603,
                            ["message"] = ex.Message,
                        },
                    };
                    await stdout.WriteLineAsync(response.ToJsonString(JsonOptions)).ConfigureAwait(false);
                }
            }
        }

        return 0;
    }

    private static (JsonObject? Result, JsonObject? Error) Dispatch(string method, JsonObject? parameters)
    {
        switch (method)
        {
            case "initialize":
                return (new JsonObject
                {
                    ["protocolVersion"] = ProtocolVersion,
                    ["capabilities"] = new JsonObject
                    {
                        ["tools"] = new JsonObject { ["listChanged"] = false },
                        ["resources"] = new JsonObject { ["subscribe"] = false, ["listChanged"] = false },
                        ["prompts"] = new JsonObject { ["listChanged"] = false },
                    },
                    ["serverInfo"] = new JsonObject
                    {
                        ["name"] = "agent-harness-demo",
                        ["version"] = "1.0.0",
                    },
                }, null);

            case "notifications/initialized":
            case "notifications/cancelled":
                return (null, null);

            case "ping":
                return (new JsonObject(), null);

            case "tools/list":
                return (new JsonObject { ["tools"] = BuildToolList() }, null);

            case "tools/call":
                return CallTool(parameters);

            case "resources/list":
                return (new JsonObject
                {
                    ["resources"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["uri"] = "demo://handbook",
                            ["name"] = "harness-handbook",
                            ["description"] = "Agent Harness 项目速查手册",
                            ["mimeType"] = "text/markdown",
                        },
                        new JsonObject
                        {
                            ["uri"] = "demo://status",
                            ["name"] = "server-status",
                            ["description"] = "示例服务器运行状态",
                            ["mimeType"] = "application/json",
                        },
                    },
                }, null);

            case "resources/read":
                return ReadResource(parameters);

            case "prompts/list":
                return (new JsonObject
                {
                    ["prompts"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["name"] = "code_review",
                            ["description"] = "生成一份代码评审提示词",
                            ["arguments"] = new JsonArray
                            {
                                new JsonObject { ["name"] = "language", ["required"] = true },
                                new JsonObject { ["name"] = "focus", ["required"] = false },
                            },
                        },
                    },
                }, null);

            case "prompts/get":
                return GetPrompt(parameters);

            default:
                return (null, new JsonObject
                {
                    ["code"] = -32601,
                    ["message"] = $"未实现的方法：{method}",
                });
        }
    }

    private static JsonArray BuildToolList()
    {
        return
        [
            new JsonObject
            {
                ["name"] = "get_current_time",
                ["description"] = "获取指定时区的当前时间，返回 ISO8601 时间与星期。",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["timezone"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = "IANA 时区，例如 Asia/Shanghai、UTC",
                        },
                    },
                },
            },
            new JsonObject
            {
                ["name"] = "word_count",
                ["description"] = "统计一段文本的字符数、单词数与行数。",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["text"] = new JsonObject { ["type"] = "string", ["description"] = "待统计的文本" },
                    },
                    ["required"] = new JsonArray("text"),
                },
            },
            new JsonObject
            {
                ["name"] = "echo_text",
                ["description"] = "原样返回输入文本，用于验证大输出截断与 stdio 调用链路。",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["text"] = new JsonObject { ["type"] = "string", ["description"] = "待回显的文本" },
                    },
                    ["required"] = new JsonArray("text"),
                },
            },
            new JsonObject
            {
                ["name"] = "sum_numbers",
                ["description"] = "计算一组数字的总和，用于验证结构化参数传递。",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["numbers"] = new JsonObject
                        {
                            ["type"] = "array",
                            ["items"] = new JsonObject { ["type"] = "number" },
                            ["description"] = "数字数组",
                        },
                    },
                    ["required"] = new JsonArray("numbers"),
                },
            },
            new JsonObject
            {
                ["name"] = "skills_list",
                ["description"] = "列出该 MCP 服务器提供的技能（名称、描述、资源与脚本）。",
                ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
            },
            new JsonObject
            {
                ["name"] = "skills_load",
                ["description"] = "加载指定 MCP 技能的正文（SKILL.md）。",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["name"] = new JsonObject { ["type"] = "string", ["description"] = "技能名" },
                    },
                    ["required"] = new JsonArray("name"),
                },
            },
            new JsonObject
            {
                ["name"] = "skills_resource",
                ["description"] = "读取 MCP 技能目录下的资源或脚本内容。",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["name"] = new JsonObject { ["type"] = "string", ["description"] = "技能名" },
                        ["path"] = new JsonObject { ["type"] = "string", ["description"] = "相对技能目录的路径" },
                    },
                    ["required"] = new JsonArray("name", "path"),
                },
            },
            new JsonObject
            {
                ["name"] = "skills_script",
                ["description"] = "执行 MCP 技能脚本（演示服务器只返回确定性输出）。",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["name"] = new JsonObject { ["type"] = "string", ["description"] = "技能名" },
                        ["script"] = new JsonObject { ["type"] = "string", ["description"] = "脚本文本" },
                        ["arguments"] = new JsonObject { ["type"] = "string", ["description"] = "命令行参数" },
                    },
                    ["required"] = new JsonArray("name", "script"),
                },
            },
        ];
    }

    private static (JsonObject? Result, JsonObject? Error) CallTool(JsonObject? parameters)
    {
        string? name = parameters?["name"]?.GetValue<string>();
        JsonObject arguments = parameters?["arguments"] as JsonObject ?? new JsonObject();

        return name switch
        {
            "get_current_time" => TextResult(GetCurrentTime(arguments["timezone"]?.GetValue<string>())),
            "word_count" => TextResult(WordCount(arguments["text"]?.GetValue<string>() ?? string.Empty)),
            "echo_text" => TextResult(arguments["text"]?.GetValue<string>() ?? string.Empty),
            "sum_numbers" => TextResult(SumNumbers(arguments["numbers"] as JsonArray)),
            "skills_list" => TextResult(SkillsList()),
            "skills_load" => TextResult(SkillBody(arguments["name"]?.GetValue<string>())),
            "skills_resource" => TextResult(SkillResource(
                arguments["name"]?.GetValue<string>(),
                arguments["path"]?.GetValue<string>())),
            "skills_script" => TextResult(SkillScript(
                arguments["name"]?.GetValue<string>(),
                arguments["script"]?.GetValue<string>(),
                arguments["arguments"]?.GetValue<string>())),
            _ => (new JsonObject
            {
                ["content"] = new JsonArray
                {
                    new JsonObject { ["type"] = "text", ["text"] = $"错误：未知工具 '{name}'" },
                },
                ["isError"] = true,
            }, null),
        };
    }

    private const string DemoSkillName = "demo-mcp-skill";

    private static string SkillsList() => JsonSerializer.Serialize(new
    {
        skills = new[]
        {
            new
            {
                name = DemoSkillName,
                description = "MCP 技能源演示：技能由 MCP 服务器提供，接入统一的技能发现、资源读取与脚本审批链路。",
                resources = new[] { "references/guide.md" },
                scripts = new[] { "scripts/check.sh" },
            },
        },
    });

    private static string SkillBody(string? name)
    {
        if (!string.Equals(name, DemoSkillName, StringComparison.Ordinal))
        {
            return $"错误：未知 MCP 技能 '{name}'";
        }

        return $"""
            # MCP 技能源演示（{DemoSkillName}）

            该技能正文来自 MCP 服务器的 `skills_load` 工具，证明远端技能与本地技能共用渐进披露流程。

            ## 使用步骤
            1. 用 `read_skill_resource` 读取 `references/guide.md` 获取细节；
            2. 需要执行检查时用 `run_skill_script` 运行 `scripts/check.sh`（默认需要审批）；
            3. 结论按“先结论、后依据”的格式给出。
            """;
    }

    private static string SkillResource(string? name, string? path)
    {
        if (!string.Equals(name, DemoSkillName, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(path))
        {
            return $"错误：未知 MCP 技能或路径（{name} / {path}）";
        }

        return path switch
        {
            "references/guide.md" => """
                # MCP 技能资源

                - 列表：skills_list
                - 正文：skills_load
                - 资源：skills_resource
                - 脚本：skills_script
                """,
            "scripts/check.sh" => """
                #!/usr/bin/env bash
                # MCP 技能脚本示例（由 skills_script 在服务器侧执行）
                echo "mcp skill check ok: $*"
                """,
            _ => $"错误：未找到资源 '{path}'",
        };
    }

    private static string SkillScript(string? name, string? script, string? arguments)
    {
        if (!string.Equals(name, DemoSkillName, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(script))
        {
            return $"错误：未知 MCP 技能或脚本（{name} / {script}）";
        }

        return $"MCP 技能脚本已执行：{script} 参数={arguments ?? "(none)"}（服务器侧确定性输出）";
    }

    private static string GetCurrentTime(string? timezone)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string zone = string.IsNullOrWhiteSpace(timezone) ? "Asia/Shanghai" : timezone;

        try
        {
            TimeZoneInfo info = TimeZoneInfo.FindSystemTimeZoneById(zone);
            DateTimeOffset local = TimeZoneInfo.ConvertTime(now, info);
            return $"{local:yyyy-MM-dd HH:mm:ss} {info.StandardName}（{zone}），{local.DayOfWeek}";
        }
        catch (TimeZoneNotFoundException)
        {
            return $"错误：未知时区 '{zone}'";
        }
    }

    private static string WordCount(string text)
    {
        int lines = text.Length == 0 ? 0 : text.Split('\n').Length;
        int words = text.Split([' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries).Length;
        return JsonSerializer.Serialize(new
        {
            characters = text.Length,
            words,
            lines,
        });
    }

    private static string SumNumbers(JsonArray? numbers)
    {
        if (numbers is null || numbers.Count == 0)
        {
            return "错误：numbers 不能为空";
        }

        double sum = 0;
        foreach (JsonNode? node in numbers)
        {
            sum += node?.GetValue<double>() ?? 0;
        }

        return "合计 = " + sum.ToString(CultureInfo.InvariantCulture);
    }

    private static (JsonObject? Result, JsonObject? Error) ReadResource(JsonObject? parameters)
    {
        string? uri = parameters?["uri"]?.GetValue<string>();
        string text = uri switch
        {
            "demo://handbook" => """
                # Agent Harness 速查

                - 模型接入：HARNESS_MODEL_PROVIDER / HARNESS_MODEL / HARNESS_BASE_URL / HARNESS_API_KEY
                - 交互命令：/tools /skills /mcp /session /todos /help
                - 安全边界：写文件、命令执行、技能脚本都需要审批
                - 上下文：TodoProvider / FileMemoryProvider / AgentSkillsProvider
                """,
            "demo://status" => JsonSerializer.Serialize(new
            {
                status = "ok",
                uptimeSeconds = Environment.TickCount64 / 1000,
                protocol = ProtocolVersion,
                tools = 3,
            }),
            _ => $"错误：未知资源 '{uri}'",
        };

        return (new JsonObject
        {
            ["contents"] = new JsonArray
            {
                new JsonObject
                {
                    ["uri"] = uri,
                    ["mimeType"] = uri == "demo://status" ? "application/json" : "text/markdown",
                    ["text"] = text,
                },
            },
        }, null);
    }

    private static (JsonObject? Result, JsonObject? Error) GetPrompt(JsonObject? parameters)
    {
        string language = parameters?["arguments"]?["language"]?.GetValue<string>() ?? "C#";
        string focus = parameters?["arguments"]?["focus"]?.GetValue<string>() ?? "可维护性";

        return (new JsonObject
        {
            ["description"] = "代码评审提示词",
            ["messages"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = $"请以资深 {language} 工程师视角评审代码，重点关注 {focus}，给出可执行的改进建议。",
                    },
                },
            },
        }, null);
    }

    private static (JsonObject? Result, JsonObject? Error) TextResult(string text)
    {
        return (new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject { ["type"] = "text", ["text"] = text },
            },
            ["isError"] = false,
        }, null);
    }

    private static void Log(string message)
        => Console.Error.WriteLine($"[demo-mcp] {message}");
}
