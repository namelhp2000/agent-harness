using System.Text.Json;
using AgentHarness.Core.Agent;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Mcp;
using AgentHarness.Data;
using AgentHarness.Hosting;
using AgentHarness.Hosting.Configuration;
using AgentHarness.Hosting.Mcp;
using AgentHarness.Hosting.Security;
using AgentHarness.Hosting.Seed;

namespace AgentHarness.Web;

public static partial class AdminApi
{
    private sealed record McpRuntimeStatus(
        string Status,
        int ToolCount,
        string? LastError,
        DateTimeOffset? LastConnectedAt,
        int ReconnectAttempts);

    private static void MapMcp(WebApplication app, WebHostState state)
    {
        app.MapGet("/api/admin/mcp-servers", async () =>
        {
            if (state.Database is null)
            {
                return Results.Ok(new
                {
                    enabled = false,
                    running = Array.Empty<string>(),
                    npxAvailable = McpCommandResolver.IsAvailable("npx"),
                    npxPath = ResolveNpxPath(),
                    servers = Array.Empty<AdminMcpServerDto>(),
                });
            }

            List<McpServerConfigEntity> rows = await new McpServerConfigRepository(state.Database).GetAllAsync();
            (Dictionary<string, McpRuntimeStatus> statuses, List<string> running) = BuildMcpStatuses(state);
            return Results.Ok(new
            {
                enabled = true,
                running,
                npxAvailable = McpCommandResolver.IsAvailable("npx"),
                npxPath = ResolveNpxPath(),
                servers = rows.Select(row => ToDto(row, state, statuses)).ToList(),
            });
        });

        app.MapPost("/api/admin/mcp-servers", async (McpServerUpsertRequest request, AuthService auth, HttpContext context) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法管理配置。" });
            }

            string name = (request.Name ?? string.Empty).Trim();
            if (!IsValidMcpName(name))
            {
                return Invalid("name 只能包含字母、数字、下划线、点、星号与短横线（1-64），且不能以点/星号开头。");
            }

            var repo = new McpServerConfigRepository(state.Database);
            if (await repo.ExistsAsync(name))
            {
                return Results.Conflict(new { error = $"MCP 服务器 '{name}' 已存在。" });
            }

            List<string> errors = ValidateMcp(request, existing: null, name, state.RepoRoot);
            if (errors.Count > 0)
            {
                return Invalid(errors);
            }

            McpServerConfigEntity entity = BuildMcpEntity(request, existing: null, name, state.RepoRoot, "manual");
            await repo.InsertAsync(entity);
            IResult result = await ApplyWithRollbackAsync(
                state,
                "MCP 服务器已创建",
                ToDto(entity, state),
                async () =>
                {
                    await repo.DeleteAsync(name);
                    state.McpHost.ClearFailures(name);
                    state.McpTools.Remove(name);
                });
            await AuditConfigChangeAsync(auth, context, "mcp", "server.create", "mcp_server", name, $"transport={entity.Transport}; enabled={entity.Enabled}");
            return result;
        });

        app.MapPut("/api/admin/mcp-servers/{name}", async (string name, McpServerUpsertRequest request, AuthService auth, HttpContext context) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法管理配置。" });
            }

            var repo = new McpServerConfigRepository(state.Database);
            McpServerConfigEntity? existing = await repo.FindAsync(name);
            if (existing is null)
            {
                return Results.NotFound(new { error = $"MCP 服务器 '{name}' 不存在。" });
            }

            List<string> errors = ValidateMcp(request, existing, name, state.RepoRoot);
            if (errors.Count > 0)
            {
                return Invalid(errors);
            }

            int? expectedVersion = ExpectedVersion(context, request.Version);
            McpServerConfigEntity snapshot = CloneEntity(existing);
            McpServerConfigEntity entity = BuildMcpEntity(request, existing, name, state.RepoRoot, existing.Source);
            if (!await repo.UpdateAsync(entity, expectedVersion).ConfigureAwait(false))
            {
                HarnessMetrics.Count("config.version.conflict");
                return VersionConflict(context, existing.Version, $"MCP 服务器 '{name}' ");
            }

            SetETag(context, entity.Version);
            state.McpHost.ClearFailures(name);
            state.McpTools.Remove(name);
            IResult result = await ApplyWithRollbackAsync(
                state,
                "MCP 服务器已更新",
                ToDto(entity, state),
                async () =>
                {
                    // 回滚同样带版本条件：若其他实例已写入更高版本，不覆盖新值。
                    await repo.UpdateAsync(snapshot, entity.Version);
                    state.McpHost.ClearFailures(name);
                    state.McpTools.Remove(name);
                });
            await AuditConfigChangeAsync(auth, context, "mcp", "server.update", "mcp_server", name, $"transport={entity.Transport}; enabled={entity.Enabled}");
            return result;
        });

        // 删除 MCP 服务器：先从数据库智能体的白名单移除，再删配置并热重载，
        // 保证连接与工具在运行时立即消失；系统内置服务器只允许停用。
        app.MapDelete("/api/admin/mcp-servers/{name}", async (string name, AuthService auth, HttpContext context) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法管理配置。" });
            }

            var repo = new McpServerConfigRepository(state.Database);
            McpServerConfigEntity? existing = await repo.FindAsync(name);
            if (existing is null)
            {
                return Results.NotFound(new { error = $"MCP 服务器 '{name}' 不存在。" });
            }

            if (existing.IsSystem)
            {
                return Invalid($"「{name}」是内置演示 MCP 服务器，不允许删除；需要从运行时移除请改用停用。");
            }

            var agentRepo = new AgentConfigRepository(state.Database);
            var databaseAgentIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var unbound = new List<string>();
            var bindingSnapshots = new List<AgentConfigEntity>();
            McpServerConfigEntity deletedSnapshot = CloneEntity(existing);
            foreach (AgentConfigEntity row in await agentRepo.GetAllAsync())
            {
                databaseAgentIds.Add(row.Id);
                List<string> servers = Deserialize(row.McpServersJson, new List<string>());
                int removed = servers.Count(item =>
                    string.Equals(item, name, StringComparison.OrdinalIgnoreCase));
                if (removed == 0)
                {
                    continue;
                }

                // 先留存原始绑定，运行期失败时连同服务器配置一起恢复。
                bindingSnapshots.Add(CloneEntity(row));
                servers.RemoveAll(item =>
                    string.Equals(item, name, StringComparison.OrdinalIgnoreCase));
                row.McpServersJson = JsonSerializer.Serialize(servers, JsonOptions);
                await agentRepo.UpdateAsync(row);
                unbound.Add($"{row.Name}({row.Id})");
            }

            // appsettings 智能体无法在页面修改，保留拒绝语义并给出明确指引。
            List<string> configOnly = state.Config.Agents
                .Where(pair => !databaseAgentIds.Contains(pair.Key) &&
                               pair.Value.McpServers?.Contains(name, StringComparer.OrdinalIgnoreCase) == true)
                .Select(pair => string.IsNullOrWhiteSpace(pair.Value.Name) ? pair.Key : pair.Value.Name)
                .ToList();
            if (configOnly.Count > 0)
            {
                return Invalid(
                    $"MCP 服务器仍被 appsettings 智能体 {string.Join("、", configOnly)} 引用，请先在配置文件中解除引用后重试。");
            }

            await repo.DeleteAsync(name);
            state.McpHost.ClearFailures(name);
            string message = unbound.Count > 0
                ? $"MCP 服务器已删除，并解除 {unbound.Count} 个智能体绑定，进程已释放"
                : "MCP 服务器已删除，进程已释放";
            IResult result = await ApplyWithRollbackAsync(
                state,
                message,
                new { name, unboundAgents = unbound },
                async () =>
                {
                    await repo.InsertAsync(deletedSnapshot);
                    foreach (AgentConfigEntity snapshotRow in bindingSnapshots)
                    {
                        await agentRepo.UpdateAsync(snapshotRow);
                    }

                    state.McpHost.ClearFailures(name);
                    state.McpTools.Remove(name);
                });
            await AuditConfigChangeAsync(auth, context, "mcp", "server.delete", "mcp_server", name, $"unbound={unbound.Count}");
            return result;
        });

        app.MapPost("/api/admin/mcp-servers/{name}/toggle", async (string name, ToggleRequest request, AuthService auth, HttpContext context) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法管理配置。" });
            }

            var repo = new McpServerConfigRepository(state.Database);
            McpServerConfigEntity? existing = await repo.FindAsync(name);
            if (existing is null)
            {
                return Results.NotFound(new { error = $"MCP 服务器 '{name}' 不存在。" });
            }

            bool target = request.Enabled ?? !existing.Enabled;
            if (target)
            {
                // 缺必需环境变量时不允许启用：否则每次热重载都会拉起子进程并失败，状态与日志都不可读。
                string? missingEnv = McpEnvironmentInspector.DescribeMissing(ToClientConfig(existing, state.RepoRoot));
                if (missingEnv is not null)
                {
                    return Invalid(new List<string> { missingEnv, "请先在服务器配置中填写环境变量，或改回停用。" });
                }
            }

            bool previousEnabled = existing.Enabled;
            existing.Enabled = target;
            int? expectedVersion = ExpectedVersion(context, null);
            if (!await repo.UpdateAsync(existing, expectedVersion).ConfigureAwait(false))
            {
                HarnessMetrics.Count("config.version.conflict");
                return VersionConflict(context, existing.Version, $"MCP 服务器 '{name}' ");
            }

            SetETag(context, existing.Version);
            if (existing.Enabled)
            {
                state.McpHost.ClearFailures(name);
            }
            else
            {
                state.McpTools.Remove(name);
            }

            IResult result = await ApplyWithRollbackAsync(
                state,
                existing.Enabled ? "MCP 服务器已启用，正在建立连接" : "MCP 服务器已禁用，连接与工具已释放",
                ToDto(existing, state),
                async () =>
                {
                    existing.Enabled = previousEnabled;
                    existing.UpdatedAt = DateTime.UtcNow;
                    await repo.UpdateAsync(existing, existing.Version);
                    state.McpHost.ClearFailures(name);
                    state.McpTools.Remove(name);
                });
            await AuditConfigChangeAsync(auth, context, "mcp", "server.toggle", "mcp_server", name, $"enabled={existing.Enabled}");
            return result;
        });

        // 测试已保存配置：直接建立一次连接并拉取工具清单，不写库。
        app.MapPost("/api/admin/mcp-servers/{name}/debug", async (string name, CancellationToken cancellationToken) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法测试连接。" });
            }

            McpServerConfigEntity? existing = await new McpServerConfigRepository(state.Database).FindAsync(name);
            if (existing is null)
            {
                return Results.NotFound(new { error = $"MCP 服务器 '{name}' 不存在。" });
            }

            // 优先复用运行时配置：其中的相对 dll / cwd 已解析为绝对路径。
            McpServerConfig config = state.Config.McpServers.FirstOrDefault(item =>
                string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)) ??
                ToClientConfig(existing, state.RepoRoot);
            state.McpHost.ClearFailures(name);
            return await TestMcpConnectionAsync(state, config, state.Logger, cancellationToken);
        });

        // 表单草稿测试：保存前验证 command/args/cwd，不落库、不改变运行中的连接。
        app.MapPost("/api/admin/mcp-servers/test", async (McpServerUpsertRequest request, CancellationToken cancellationToken) =>
        {
            string name = (request.Name ?? "test").Trim();
            if (!IsValidMcpName(name))
            {
                return Invalid("name 只能包含字母、数字、下划线、点、星号与短横线（1-64）。");
            }

            List<string> errors = ValidateMcp(request, existing: null, name, state.RepoRoot);
            if (errors.Count > 0)
            {
                return Invalid(errors);
            }

            McpServerConfig config = ToClientConfig(BuildDraftEntity(request, name, state.RepoRoot), state.RepoRoot);
            state.McpHost.ClearFailures(name);
            return await TestMcpConnectionAsync(state, config, state.Logger, cancellationToken);
        });

        // mcpServers JSON 导入：先预览（校验名称/命令/参数/重名），确认后再批量写入。
        app.MapPost("/api/admin/mcp-servers/import/preview", async (McpImportRequest request) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法导入配置。" });
            }

            McpImportPreview preview = await PreviewMcpImportAsync(state, request);
            // 即使存在不合规项也返回 200，让管理页逐行展示错误；真正导入时会再次校验并拒绝。
            return Results.Ok(preview);
        });

        app.MapPost("/api/admin/mcp-servers/import", async (McpImportRequest request) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法导入配置。" });
            }

            McpImportPreview preview = await PreviewMcpImportAsync(state, request);
            if (!preview.Ok)
            {
                return Results.BadRequest(preview);
            }

            string mode = NormalizeImportMode(request.Mode);
            // 预览返回掩码；真正写库前重新解析一次原始 JSON，拿到未脱敏的 env/headers。
            var rawItems = new List<McpImportPreviewItem>();
            string? rawError = ParseMcpImportJson(request.Json, rawItems, maskSecrets: false);
            if (rawError is not null)
            {
                return Invalid(rawError);
            }

            var rawByName = rawItems
                .GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Last(), StringComparer.OrdinalIgnoreCase);
            List<McpImportPreviewItem> importable = preview.Items
                .Where(item => item.Errors.Count == 0 &&
                               (mode == "overwrite" || item.Action != "conflict"))
                .ToList();
            if (importable.Count == 0)
            {
                return Invalid("没有可导入的服务器：请修正校验错误，或把冲突处理方式改为覆盖。");
            }

            var repo = new McpServerConfigRepository(state.Database);
            var protector = SecretProtector.Create(state.RepoRoot);
            var created = new List<string>();
            var updated = new List<string>();
            var skipped = new List<string>();
            foreach (McpImportPreviewItem item in preview.Items)
            {
                if (item.Errors.Count > 0)
                {
                    skipped.Add(item.Name);
                    continue;
                }

                if (item.Action == "conflict" && mode != "overwrite")
                {
                    skipped.Add(item.Name);
                    continue;
                }

                McpServerConfigEntity? existing = await repo.FindAsync(item.Name);
                McpImportPreviewItem source = rawByName.TryGetValue(item.Name, out McpImportPreviewItem? raw)
                    ? raw
                    : item;
                if (existing is not null)
                {
                    if (existing.IsSystem)
                    {
                        skipped.Add(item.Name);
                        continue;
                    }

                    var parsed = ParseImportedServer(source);
                    McpServerConfigEntity entity = BuildMcpEntity(
                        parsed,
                        existing,
                        item.Name,
                        state.RepoRoot,
                        "import");
                    entity.IsSystem = existing.IsSystem;
                    await repo.UpdateAsync(entity);
                    updated.Add(item.Name);
                }
                else
                {
                    var parsed = ParseImportedServer(source);
                    McpServerConfigEntity entity = BuildMcpEntity(
                        parsed,
                        existing: null,
                        item.Name,
                        state.RepoRoot,
                        "import");
                    await repo.InsertAsync(entity);
                    created.Add(item.Name);
                }
            }

            foreach (string importedName in created.Concat(updated))
            {
                state.McpHost.ClearFailures(importedName);
            }

            string message = $"MCP 导入完成：新增 {created.Count}，覆盖 {updated.Count}，跳过 {skipped.Count}";
            object payload = new { created, updated, skipped };
            return await ApplyAndRespondAsync(state, message, payload);
        });
    }

    private static string? ResolveNpxPath()
        => McpCommandResolver.TryResolve("npx", out string? path) ? path : null;

    private static async Task<IResult> TestMcpConnectionAsync(
        WebHostState state,
        McpServerConfig config,
        AgentHarness.Core.Diagnostics.IHarnessLogger logger,
        CancellationToken cancellationToken)
    {
        int timeoutSeconds = Math.Clamp(config.TimeoutSeconds, 1, 3600);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        // 缺必需环境变量时直接返回可读错误，不拉进程。
        string? missingEnv = McpEnvironmentInspector.DescribeMissing(config);
        if (missingEnv is not null)
        {
            return Results.Json(new
            {
                ok = false,
                configured = false,
                server = config.Name,
                error = missingEnv,
                missingEnv = McpEnvironmentInspector.FindMissing(config).Select(item => item.Key).ToList(),
                durationMs = 0,
            }, statusCode: StatusCodes.Status400BadRequest);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            await using McpClient client = await McpClient.ConnectAsync(config, logger, timeout.Token);
            IReadOnlyList<McpToolInfo> tools = await client.ListToolsAsync(timeout.Token);
            stopwatch.Stop();
            state.McpTools.Update(config.Name, tools);
            return Results.Ok(new
            {
                ok = true,
                server = config.Name,
                transport = config.Transport,
                durationMs = (int)stopwatch.ElapsedMilliseconds,
                toolCount = tools.Count,
                tools = BuildToolDtos(config.Name, tools),
                serverName = client.ServerNameFromServer,
                serverVersion = client.ServerVersion,
                protocolVersion = client.ProtocolVersion,
            });
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            stopwatch.Stop();
            return Results.Json(new
            {
                ok = false,
                error = $"连接或读取工具超时（{timeoutSeconds}s）。",
                durationMs = (int)stopwatch.ElapsedMilliseconds,
            }, statusCode: StatusCodes.Status400BadRequest);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            stopwatch.Stop();
            return Results.Json(new
            {
                ok = false,
                error = ex.Message,
                durationMs = (int)stopwatch.ElapsedMilliseconds,
            }, statusCode: StatusCodes.Status400BadRequest);
        }
    }

    /// <summary>与运行时一致的暴露名 + 说明 + 输入 schema，供管理页展开查看。</summary>
    private static List<AdminMcpToolDto> BuildToolDtos(string serverName, IEnumerable<McpToolInfo> tools)
        => tools
            .OrderBy(tool => tool.Name, StringComparer.OrdinalIgnoreCase)
            .Select(tool => new AdminMcpToolDto(
                tool.Name,
                McpToolLoader.ExposedName(serverName, tool.Name),
                tool.Description,
                tool.InputSchema?.GetRawText()))
            .ToList();

    private static List<AdminMcpToolDto> BuildToolDtos(IEnumerable<McpToolSnapshot> tools)
        => tools
            .Select(tool => new AdminMcpToolDto(tool.Name, tool.ExposedName, tool.Description, tool.InputSchema))
            .ToList();

    /// <summary>聚合所有档案与共享宿主里的连接，得到每个服务器的运行状态。</summary>
    private static (Dictionary<string, McpRuntimeStatus> Statuses, List<string> Running) BuildMcpStatuses(WebHostState state)
    {
        var statuses = new Dictionary<string, McpRuntimeStatus>(StringComparer.OrdinalIgnoreCase);
        var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string name, McpClient client)
        {
            // 连接存活时同步工具清单到展示缓存；断线后仍能看到“上次发现的方法”。
            if (client.Tools.Count > 0)
            {
                state.McpTools.Update(name, client.Tools);
            }

            if (!statuses.TryGetValue(name, out McpRuntimeStatus? current) ||
                current.Status != "connected")
            {
                string status = client.State switch
                {
                    McpConnectionState.Connected => "connected",
                    McpConnectionState.Connecting or McpConnectionState.Reconnecting => "connecting",
                    McpConnectionState.Failed => "error",
                    McpConnectionState.Disposed => "stopped",
                    _ => client.IsAlive ? "connected" : "disconnected",
                };
                statuses[name] = new McpRuntimeStatus(
                    status,
                    client.ToolCount,
                    client.LastError,
                    client.LastConnectedAt,
                    client.ReconnectAttempts);
            }

            if (client.IsAlive)
            {
                running.Add(name);
            }
        }

        foreach (AgentRuntimeEntry entry in state.Entries)
        {
            foreach (McpToolset toolset in entry.Runtime.McpToolsets)
            {
                Add(toolset.Client.ServerName, toolset.Client);
            }

            foreach (McpClient client in entry.Runtime.McpClients?.Clients ?? [])
            {
                Add(client.ServerName, client);
            }

            foreach (RuntimeIssue issue in entry.RuntimeIssues)
            {
                if (!issue.DedupKey.StartsWith("mcp-failure:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string name = issue.DedupKey["mcp-failure:".Length..];
                if (!statuses.TryGetValue(name, out McpRuntimeStatus? existing) || existing.Status != "connected")
                {
                    statuses[name] = new McpRuntimeStatus("error", 0, issue.Message, null, 0);
                }
            }
        }

        foreach ((string key, McpClient client, _) in state.McpHost.Snapshot())
        {
            _ = key;
            Add(client.ServerName, client);
        }

        foreach ((string key, (string message, _)) in state.McpHost.Failures())
        {
            int index = key.IndexOf('#', StringComparison.Ordinal);
            string name = index > 0 ? key[..index] : key;
            if (!statuses.TryGetValue(name, out McpRuntimeStatus? existing) || existing.Status != "connected")
            {
                statuses[name] = new McpRuntimeStatus("error", 0, message, null, 0);
            }
        }

        // 没有被任何运行时引用的已启用服务器，明确标记为未连接，避免管理员误以为已生效。
        foreach (McpServerConfig server in state.Config.McpServers.Where(server => server.Enabled))
        {
            if (!statuses.ContainsKey(server.Name))
            {
                statuses[server.Name] = new McpRuntimeStatus("disconnected", 0, null, null, 0);
            }
        }

        return (statuses, running.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <summary>数据库实体 → MCP 客户端配置（与运行时加载口径一致，含 cwd / 重连 / 脱敏字段解密）。</summary>
    private static McpServerConfig ToClientConfig(McpServerConfigEntity entity, string repoRoot)
    {
        var protector = SecretProtector.Create(repoRoot);
        return new McpServerConfig
        {
            Name = entity.Name,
            Transport = entity.Transport,
            Command = entity.Command ?? "dotnet",
            Args = Deserialize(entity.ArgsJson, new List<string>())
                .Select(argument => ConfigLoader.ResolveMcpArgument(repoRoot, argument))
                .ToList(),
            Env = McpSecretProtector.Unprotect(
                Deserialize(entity.EnvJson, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)),
                protector),
            Cwd = ResolveCwd(repoRoot, entity.Cwd),
            Description = entity.Description,
            Url = entity.Url ?? string.Empty,
            Headers = McpSecretProtector.Unprotect(
                Deserialize(entity.HeadersJson, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)),
                protector),
            Enabled = entity.Enabled,
            RequireApproval = entity.RequireApproval,
            Required = entity.Required,
            TimeoutSeconds = entity.TimeoutSeconds,
            ReconnectEnabled = entity.ReconnectEnabled,
            MaxReconnectAttempts = entity.MaxReconnectAttempts,
            ReconnectBaseDelayMs = entity.ReconnectBaseDelayMs,
            ReconnectMaxDelayMs = entity.ReconnectMaxDelayMs,
            MaxOutputChars = entity.MaxOutputChars,
            ToolAllow = Deserialize(entity.ToolAllowJson, new List<string>()),
            ToolDeny = Deserialize(entity.ToolDenyJson, new List<string>()),
            ExposeResourcesAsTools = entity.ExposeResourcesAsTools,
            ExposePromptsAsTools = entity.ExposePromptsAsTools,
        };
    }

    private static List<string> ValidateMcp(
        McpServerUpsertRequest request,
        McpServerConfigEntity? existing,
        string name,
        string repoRoot)
    {
        var errors = new List<string>();
        if (!IsValidMcpName(name))
        {
            errors.Add("name 只能包含字母、数字、下划线、点、星号与短横线（1-64），且不能以点/星号开头。");
        }

        // 部分更新时沿用已有传输配置，避免仅修改超时等字段被误判为缺少 command/url。
        string transport = (request.Transport ?? existing?.Transport ?? "stdio").Trim().ToLowerInvariant();
        if (transport is not ("stdio" or "http"))
        {
            errors.Add("transport 只能是 stdio 或 http。");
        }

        if (transport == "http")
        {
            string? url = request.Url ?? existing?.Url;
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                errors.Add("http 传输需要合法的 http/https URL。");
            }
        }
        else if (string.IsNullOrWhiteSpace(request.Command ?? existing?.Command))
        {
            errors.Add("stdio 传输需要 command。");
        }
        else
        {
            string command = (request.Command ?? existing?.Command ?? string.Empty).Trim();
            try
            {
                McpCommandValidator.ValidateToken(command, name, "command");
                List<string> args = request.Args ?? Deserialize(existing?.ArgsJson, new List<string>());
                if (args.Count > McpCommandValidator.MaxArgs)
                {
                    errors.Add($"参数最多 {McpCommandValidator.MaxArgs} 个。");
                }

                foreach (string argument in args)
                {
                    McpCommandValidator.ValidateToken(argument, name, "args");
                }

                McpCommandValidator.RejectShellWrapping(command, args, name);
            }
            catch (InvalidOperationException ex)
            {
                errors.Add(ex.Message);
            }
        }

        string? cwd = request.Cwd ?? existing?.Cwd;
        if (!string.IsNullOrWhiteSpace(cwd))
        {
            try
            {
                string full = ResolveCwd(repoRoot, cwd);
                if (!Directory.Exists(full))
                {
                    errors.Add($"工作目录不存在：{cwd}");
                }
                else if (!IsWithin(repoRoot, full))
                {
                    errors.Add("工作目录必须位于仓库根目录内，避免把子进程工作目录指向任意路径。");
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                errors.Add($"工作目录不是合法路径：{cwd}");
            }
        }

        CheckRange(errors, "timeoutSeconds", request.TimeoutSeconds ?? existing?.TimeoutSeconds, 1, 3600);
        CheckRange(errors, "maxReconnectAttempts", request.MaxReconnectAttempts ?? existing?.MaxReconnectAttempts, 0, 50);
        CheckRange(errors, "reconnectBaseDelayMs", request.ReconnectBaseDelayMs ?? existing?.ReconnectBaseDelayMs, 200, 60000);
        CheckRange(errors, "reconnectMaxDelayMs", request.ReconnectMaxDelayMs ?? existing?.ReconnectMaxDelayMs, 200, 300000);
        CheckRange(errors, "maxOutputChars", request.MaxOutputChars ?? existing?.MaxOutputChars, 1000, 10_000_000);

        int baseDelay = request.ReconnectBaseDelayMs ?? existing?.ReconnectBaseDelayMs ?? 1000;
        int maxDelay = request.ReconnectMaxDelayMs ?? existing?.ReconnectMaxDelayMs ?? 30000;
        if (baseDelay > maxDelay)
        {
            errors.Add("reconnectBaseDelayMs 不能大于 reconnectMaxDelayMs。");
        }

        ValidateMcpMap(errors, "env", request.Env ?? Deserialize(existing?.EnvJson, new Dictionary<string, string>()));
        ValidateMcpMap(errors, "headers", request.Headers ?? Deserialize(existing?.HeadersJson, new Dictionary<string, string>()));
        return errors;
    }

    private static void ValidateMcpMap(List<string> errors, string field, Dictionary<string, string> values)
    {
        if (values.Count > 64)
        {
            errors.Add($"{field} 最多 64 项。");
        }

        foreach ((string key, string value) in values)
        {
            if (string.IsNullOrWhiteSpace(key) || key.Length > 128 ||
                key.Any(character => char.IsControl(character) || character == '='))
            {
                errors.Add($"{field} 的键 '{key}' 不合法（不能为空、含控制字符或 '='，最多 128 字符）。");
            }

            if (value.Length > 8192 || value.Contains('\0') || value.Contains('\n') || value.Contains('\r'))
            {
                errors.Add($"{field}.{key} 的值不合法（不能含换行/NUL，最多 8192 字符）。");
            }
        }
    }

    private static McpServerConfigEntity BuildMcpEntity(
        McpServerUpsertRequest request,
        McpServerConfigEntity? existing,
        string name,
        string repoRoot,
        string source)
    {
        var protector = SecretProtector.Create(repoRoot);
        string transport = (request.Transport ?? existing?.Transport ?? "stdio").Trim().ToLowerInvariant();
        Dictionary<string, string> existingEnv = Deserialize(
            existing?.EnvJson,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        Dictionary<string, string> existingHeaders = Deserialize(
            existing?.HeadersJson,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        Dictionary<string, string> env = request.Env is null
            ? existingEnv
            : McpSecretProtector.MergeMasked(request.Env, existingEnv);
        Dictionary<string, string> headers = request.Headers is null
            ? existingHeaders
            : McpSecretProtector.MergeMasked(request.Headers, existingHeaders);
        string cwd = request.Cwd ?? existing?.Cwd ?? string.Empty;

        return new McpServerConfigEntity
        {
            Name = name,
            Transport = transport,
            Command = request.Command ?? existing?.Command ?? "dotnet",
            ArgsJson = request.Args is null ? existing?.ArgsJson ?? "[]" : JsonSerializer.Serialize(request.Args, JsonOptions),
            EnvJson = JsonSerializer.Serialize(McpSecretProtector.Protect(env, protector), JsonOptions),
            Cwd = NormalizeCwd(repoRoot, cwd),
            Description = request.Description ?? existing?.Description,
            Source = string.IsNullOrWhiteSpace(source) ? "manual" : source,
            Url = request.Url ?? existing?.Url ?? string.Empty,
            HeadersJson = JsonSerializer.Serialize(McpSecretProtector.Protect(headers, protector), JsonOptions),
            Enabled = request.Enabled ?? existing?.Enabled ?? true,
            RequireApproval = request.RequireApproval ?? existing?.RequireApproval ?? false,
            Required = request.Required ?? existing?.Required ?? false,
            TimeoutSeconds = request.TimeoutSeconds ?? existing?.TimeoutSeconds ?? 60,
            ReconnectEnabled = request.ReconnectEnabled ?? existing?.ReconnectEnabled ?? true,
            MaxReconnectAttempts = request.MaxReconnectAttempts ?? existing?.MaxReconnectAttempts ?? 5,
            ReconnectBaseDelayMs = request.ReconnectBaseDelayMs ?? existing?.ReconnectBaseDelayMs ?? 1000,
            ReconnectMaxDelayMs = request.ReconnectMaxDelayMs ?? existing?.ReconnectMaxDelayMs ?? 30000,
            MaxOutputChars = request.MaxOutputChars ?? existing?.MaxOutputChars ?? 100000,
            ToolAllowJson = request.ToolAllow is null ? existing?.ToolAllowJson ?? "[]" : JsonSerializer.Serialize(request.ToolAllow, JsonOptions),
            ToolDenyJson = request.ToolDeny is null ? existing?.ToolDenyJson ?? "[]" : JsonSerializer.Serialize(request.ToolDeny, JsonOptions),
            ExposeResourcesAsTools = request.ExposeResourcesAsTools ?? existing?.ExposeResourcesAsTools ?? false,
            ExposePromptsAsTools = request.ExposePromptsAsTools ?? existing?.ExposePromptsAsTools ?? false,
            IsSystem = existing?.IsSystem ?? false,
            SeedSource = existing?.SeedSource,
            Version = existing?.Version ?? 0,
            UpdatedAt = DateTime.UtcNow,
        };
    }

    private static McpServerConfigEntity BuildDraftEntity(McpServerUpsertRequest request, string name, string repoRoot)
        => BuildMcpEntity(request, existing: null, name, repoRoot, "manual");

    private static AdminMcpServerDto ToDto(McpServerConfigEntity entity, WebHostState state)
        => ToDto(entity, state, BuildMcpStatuses(state).Statuses);

    private static AdminMcpServerDto ToDto(
        McpServerConfigEntity entity,
        WebHostState state,
        IReadOnlyDictionary<string, McpRuntimeStatus> statuses)
    {
        Dictionary<string, string> env = Deserialize(
            entity.EnvJson,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        Dictionary<string, string> headers = Deserialize(
            entity.HeadersJson,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        statuses.TryGetValue(entity.Name, out McpRuntimeStatus? status);

        // 缺必需环境变量的服务器统一显示“待配置”，并给出缺哪个变量，而不是进程启动失败。
        McpServerConfig config = ToClientConfig(entity, state.RepoRoot);
        IReadOnlyList<McpEnvironmentInspector.MissingEnv> missing = McpEnvironmentInspector.FindMissing(config);
        List<string> missingKeys = missing.Select(item => item.Key).ToList();
        string? missingMessage = missing.Count == 0 ? null : McpEnvironmentInspector.DescribeMissing(config);
        string statusText = status?.Status ?? (entity.Enabled ? "disconnected" : "stopped");
        if (missing.Count > 0 && statusText != "connected")
        {
            statusText = "needs_config";
        }

        // 工具清单：优先进程内缓存（活着时每次列表都会刷新），其次运行状态里的数量。
        List<AdminMcpToolDto> tools = BuildToolDtos(state.McpTools.Get(entity.Name));
        int toolCount = status?.ToolCount ?? 0;
        if (tools.Count > 0)
        {
            toolCount = tools.Count;
        }

        return new AdminMcpServerDto(
            entity.Name,
            entity.Transport,
            entity.Command,
            Deserialize(entity.ArgsJson, new List<string>()),
            McpSecretProtector.Mask(env),
            entity.Url,
            McpSecretProtector.Mask(headers),
            entity.Enabled,
            entity.RequireApproval,
            entity.Required,
            entity.TimeoutSeconds,
            Deserialize(entity.ToolAllowJson, new List<string>()),
            Deserialize(entity.ToolDenyJson, new List<string>()),
            entity.ExposeResourcesAsTools,
            entity.ExposePromptsAsTools,
            entity.UpdatedAt,
            entity.IsSystem,
            entity.Cwd,
            entity.Source,
            entity.ReconnectEnabled,
            entity.MaxReconnectAttempts,
            entity.ReconnectBaseDelayMs,
            entity.ReconnectMaxDelayMs,
            entity.MaxOutputChars,
            statusText,
            toolCount,
            status?.LastError ?? missingMessage,
            status?.LastConnectedAt,
            status?.ReconnectAttempts ?? 0,
            entity.Description,
            missingKeys,
            tools,
            state.McpTools.GetUpdatedAt(entity.Name),
            entity.Version);
    }

    private static async Task<McpImportPreview> PreviewMcpImportAsync(WebHostState state, McpImportRequest request)
    {
        var items = new List<McpImportPreviewItem>();
        string? error = ParseMcpImportJson(request.Json, items, maskSecrets: true);
        if (error is not null)
        {
            return new McpImportPreview(false, 0, 0, 0, 0, [], error);
        }

        var repo = new McpServerConfigRepository(state.Database!);
        var duplicates = items
            .GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < items.Count; index++)
        {
            McpImportPreviewItem item = items[index];
            var errors = item.Errors.ToList();
            if (duplicates.Contains(item.Name))
            {
                errors.Add("JSON 内存在同名服务器，请先去重。");
            }

            if (errors.Count == 0)
            {
                errors.AddRange(ValidateMcp(ParseImportedServer(item), existing: null, item.Name, state.RepoRoot));
            }

            if (errors.Count > 0)
            {
                items[index] = item with { Action = "invalid", Errors = errors };
                continue;
            }

            bool exists = await repo.ExistsAsync(item.Name);
            if (exists)
            {
                McpServerConfigEntity? existing = await repo.FindAsync(item.Name);
                if (existing?.IsSystem == true)
                {
                    errors = item.Errors.ToList();
                    errors.Add("与内置服务器重名：内置服务器不允许通过导入覆盖，请改名或直接编辑内置项。");
                    items[index] = item with { Action = "invalid", Errors = errors };
                }
                else
                {
                    items[index] = item with { Action = "conflict" };
                }
            }
        }

        int creatable = items.Count(item => item.Errors.Count == 0 && item.Action == "create");
        int conflicts = items.Count(item => item.Errors.Count == 0 && item.Action == "conflict");
        int invalid = items.Count(item => item.Errors.Count > 0);
        return new McpImportPreview(invalid == 0, items.Count, creatable, conflicts, invalid, items);
    }

    /// <summary>
    /// 解析 mcpServers JSON。兼容：
    /// {"mcpServers":{"demo":{"command":"npx","args":[...],"env":{...},"cwd":"..."}}}
    /// 以及直接传服务器字典；也兼容 args/arguments、type/transport 与 url。
    /// </summary>
    private static string? ParseMcpImportJson(string? json, List<McpImportPreviewItem> items, bool maskSecrets)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return "JSON 不能为空。请粘贴 mcpServers 配置。";
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            return "JSON 解析失败：" + ex.Message;
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return "根节点必须是 JSON 对象（建议使用 {\"mcpServers\": {...}}）。";
            }

            JsonElement servers = root;
            if (TryGetProperty(root, "mcpServers", out JsonElement wrapped))
            {
                if (wrapped.ValueKind != JsonValueKind.Object)
                {
                    return "mcpServers 必须是对象（服务器名 → 配置）。";
                }

                servers = wrapped;
            }

            int count = 0;
            foreach (JsonProperty property in servers.EnumerateObject())
            {
                count++;
                items.Add(ParseMcpImportItem(property.Name, property.Value, maskSecrets));
            }

            return count == 0 ? "没有找到任何 MCP 服务器配置。" : null;
        }
    }

    private static McpImportPreviewItem ParseMcpImportItem(string rawName, JsonElement value, bool maskSecrets)
    {
        string name = rawName.Trim();
        var errors = new List<string>();
        var args = new List<string>();
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string command = string.Empty;
        string url = string.Empty;
        string cwd = string.Empty;
        string transport = string.Empty;
        int timeoutSeconds = 60;
        bool enabled = true;

        if (!IsValidMcpName(name))
        {
            errors.Add("服务器名只能包含字母、数字、下划线、点、星号与短横线（1-64）。");
        }

        if (value.ValueKind != JsonValueKind.Object)
        {
            errors.Add("服务器配置必须是对象。");
            return new McpImportPreviewItem(
                name,
                "stdio",
                null,
                args,
                env,
                null,
                null,
                timeoutSeconds,
                enabled,
                "invalid",
                errors,
                headers);
        }

        if (TryGetProperty(value, "command", out JsonElement commandElement) &&
            commandElement.ValueKind == JsonValueKind.String)
        {
            command = commandElement.GetString()?.Trim() ?? string.Empty;
        }

        if (TryGetProperty(value, "args", out JsonElement argsElement) ||
            TryGetProperty(value, "arguments", out argsElement))
        {
            if (argsElement.ValueKind != JsonValueKind.Array)
            {
                errors.Add("args 必须是字符串数组。");
            }
            else
            {
                foreach (JsonElement argument in argsElement.EnumerateArray())
                {
                    if (argument.ValueKind != JsonValueKind.String)
                    {
                        errors.Add("args 中存在非字符串项。");
                        continue;
                    }

                    args.Add(argument.GetString() ?? string.Empty);
                }
            }
        }

        if (TryGetProperty(value, "env", out JsonElement envElement))
        {
            if (envElement.ValueKind != JsonValueKind.Object)
            {
                errors.Add("env 必须是对象。");
            }
            else
            {
                foreach (JsonProperty variable in envElement.EnumerateObject())
                {
                    if (variable.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Object or JsonValueKind.Array)
                    {
                        errors.Add($"env.{variable.Name} 必须是字符串/数字/布尔值。");
                        continue;
                    }

                    env[variable.Name] = variable.Value.ValueKind == JsonValueKind.String
                        ? variable.Value.GetString() ?? string.Empty
                        : variable.Value.GetRawText();
                }
            }
        }

        if (TryGetProperty(value, "headers", out JsonElement headersElement) &&
            headersElement.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty header in headersElement.EnumerateObject())
            {
                if (header.Value.ValueKind == JsonValueKind.String)
                {
                    headers[header.Name] = header.Value.GetString() ?? string.Empty;
                }
            }
        }

        if (TryGetProperty(value, "url", out JsonElement urlElement) && urlElement.ValueKind == JsonValueKind.String)
        {
            url = urlElement.GetString()?.Trim() ?? string.Empty;
        }

        if (TryGetProperty(value, "cwd", out JsonElement cwdElement) && cwdElement.ValueKind == JsonValueKind.String)
        {
            cwd = cwdElement.GetString()?.Trim() ?? string.Empty;
        }

        if (TryGetProperty(value, "transport", out JsonElement transportElement) ||
            TryGetProperty(value, "type", out transportElement))
        {
            if (transportElement.ValueKind == JsonValueKind.String)
            {
                transport = (transportElement.GetString() ?? string.Empty).Trim().ToLowerInvariant();
            }
        }

        if (TryGetProperty(value, "timeoutSeconds", out JsonElement timeoutElement) ||
            TryGetProperty(value, "timeout", out timeoutElement))
        {
            if (timeoutElement.ValueKind == JsonValueKind.Number && timeoutElement.TryGetInt32(out int parsedTimeout))
            {
                timeoutSeconds = parsedTimeout;
            }
            else
            {
                errors.Add("timeoutSeconds 必须是数字。");
            }
        }

        if (TryGetProperty(value, "enabled", out JsonElement enabledElement) &&
            enabledElement.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            enabled = enabledElement.GetBoolean();
        }

        if (string.IsNullOrEmpty(transport))
        {
            transport = !string.IsNullOrWhiteSpace(url) && string.IsNullOrWhiteSpace(command) ? "http" : "stdio";
        }
        else if (transport is "sse" or "streamable-http" or "streamablehttp" or "http-sse")
        {
            // 现有运行时只有 Streamable HTTP；SSE 端点也走同一条 JSON/SSE 响应通道。
            transport = "http";
        }

        if (transport is not ("stdio" or "http"))
        {
            errors.Add("transport 只能是 stdio 或 http（sse/streamable-http 会映射为 http）。");
        }

        if (transport == "http")
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                errors.Add("http 传输需要合法的 http/https URL。");
            }
        }
        else
        {
            if (string.IsNullOrWhiteSpace(command))
            {
                errors.Add("stdio 传输缺少 command。");
            }
            else
            {
                try
                {
                    McpCommandValidator.ValidateToken(command, name, "command");
                    foreach (string argument in args)
                    {
                        McpCommandValidator.ValidateToken(argument, name, "args");
                    }

                    McpCommandValidator.RejectShellWrapping(command, args, name);
                }
                catch (InvalidOperationException ex)
                {
                    errors.Add(ex.Message);
                }
            }
        }

        if (timeoutSeconds is < 1 or > 3600)
        {
            errors.Add("timeoutSeconds 必须在 1-3600 之间。");
        }

        return new McpImportPreviewItem(
            name,
            transport,
            string.IsNullOrWhiteSpace(command) ? null : command,
            args,
            maskSecrets ? McpSecretProtector.Mask(env) : env,
            string.IsNullOrWhiteSpace(cwd) ? null : cwd,
            string.IsNullOrWhiteSpace(url) ? null : url,
            timeoutSeconds,
            enabled,
            errors.Count > 0 ? "invalid" : "create",
            errors,
            maskSecrets ? McpSecretProtector.Mask(headers) : headers);
    }

    private static McpServerUpsertRequest ParseImportedServer(McpImportPreviewItem item) => new(
        Name: item.Name,
        Transport: item.Transport,
        Command: item.Command,
        Args: item.Args.ToList(),
        Env: item.Env,
        Url: item.Url,
        Headers: item.Headers,
        Enabled: item.Enabled,
        RequireApproval: null,
        Required: null,
        TimeoutSeconds: item.TimeoutSeconds,
        ToolAllow: null,
        ToolDeny: null,
        ExposeResourcesAsTools: null,
        ExposePromptsAsTools: null,
        Cwd: item.Cwd);

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string NormalizeImportMode(string? mode)
        => string.Equals(mode, "overwrite", StringComparison.OrdinalIgnoreCase) ? "overwrite" : "skip";

    private static bool IsValidMcpName(string name)
        => name.Length is >= 1 and <= 64 &&
           (char.IsLetterOrDigit(name[0]) || name[0] == '_') &&
           name.All(character => char.IsLetterOrDigit(character) || character is '_' or '-' or '.' or '*');

    private static string ResolveCwd(string repoRoot, string? cwd)
    {
        if (string.IsNullOrWhiteSpace(cwd))
        {
            return string.Empty;
        }

        string expanded = ConfigLoader.ExpandMcpPath(repoRoot, cwd.Trim());
        return Path.IsPathRooted(expanded)
            ? Path.GetFullPath(expanded)
            : Path.GetFullPath(Path.Combine(repoRoot, expanded));
    }

    /// <summary>工作目录落库为仓库相对路径，便于迁移；绝对路径若在仓库内也转成相对路径。</summary>
    private static string? NormalizeCwd(string repoRoot, string? cwd)
    {
        if (string.IsNullOrWhiteSpace(cwd))
        {
            return null;
        }

        string full = ResolveCwd(repoRoot, cwd);
        if (!IsWithin(repoRoot, full))
        {
            return cwd.Trim();
        }

        string relative = Path.GetRelativePath(repoRoot, full).Replace('\\', '/');
        return relative == "." ? string.Empty : relative;
    }

    private static bool IsWithin(string root, string path)
    {
        string normalizedRoot = Path.GetFullPath(root)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string normalized = Path.GetFullPath(path)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return normalized.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
    }
}
