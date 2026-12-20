using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Agent;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.MultiAgent;
using AgentHarness.Hosting;

namespace AgentHarness.Web;

/// <summary>
/// 成员执行器：为每个子运行创建独立会话与收窄运行时，复用现有工具/审批/事件链路。
/// 父会话历史不回灌；只传编排器生成的简报。
/// </summary>
public sealed class TeamMemberAgentExecutor : ITeamAgentExecutor
{
    private readonly TeamRunManager _manager;
    private readonly WebHostState _state;
    private readonly TeamRuntimeFactory _runtimeFactory;
    private readonly string _runId;
    private readonly string? _ownerUserId;
    private readonly string? _parentAgentId;

    public TeamMemberAgentExecutor(
        TeamRunManager manager,
        WebHostState state,
        TeamRuntimeFactory runtimeFactory,
        string runId,
        string? ownerUserId,
        string? parentAgentId)
    {
        this._manager = manager;
        this._state = state;
        this._runtimeFactory = runtimeFactory;
        this._runId = runId;
        this._ownerUserId = ownerUserId;
        this._parentAgentId = parentAgentId;
    }

    /// <summary>嵌套团队成员：同步执行子团队，用量与结果回传给父成员。</summary>
    private async Task<TeamAgentResult> ExecuteNestedAsync(
        TeamAgentExecutionContext context,
        TeamAgentResult result,
        CancellationToken cancellationToken)
    {
        int childDepth = context.Depth + 1;
        int allowedDepth = Math.Min(context.Team.MaxDepth, context.MaxDepthCeiling);
        if (childDepth > allowedDepth)
        {
            result.Status = TeamAgentStatus.Failed;
            result.Error = $"嵌套深度 {childDepth} 超过允许上限 {allowedDepth}（父链与团队 MaxDepth 取小）。";
            return result;
        }

        await this._manager.PersistEventAsync(
            this._runId,
            "team_nested_start",
            new
            {
                runId = this._runId,
                agentRunId = context.AgentRunId,
                memberId = context.Member.MemberId,
                childTeamId = context.Member.TeamId,
                depth = childDepth,
            },
            cancellationToken).ConfigureAwait(false);

        TeamRunResult child;
        long reserved = 0;
        long? childCeiling = null;
        if (context.Budget.AvailableTokens is { } available)
        {
            // 同批嵌套成员按剩余额度均分预留：并行 fan-out 时不会各自拿走“全部剩余 token”而超支。
            long share = Math.Max(1, available / Math.Max(1, context.NestedSiblingCount));
            if (!context.Budget.TryReserveTokens(share, out reserved))
            {
                result.Status = TeamAgentStatus.BudgetExhausted;
                result.Error = "父团队 token 预算已耗尽，嵌套子团队未启动。";
                return result;
            }

            childCeiling = reserved;
        }

        try
        {
            child = await this._manager.RunNestedAsync(
                context.Member.TeamId!,
                context.Brief,
                null,
                this._runId,
                string.IsNullOrWhiteSpace(context.Member.AgentId) ? null : context.Member.AgentId,
                childDepth,
                this._ownerUserId,
                childCeiling,
                cancellationToken,
                context.MaxDepthCeiling).ConfigureAwait(false);
        }
        finally
        {
            context.Budget.ReleaseReservation(reserved);
        }

        result.ChildTeamRunId = string.IsNullOrWhiteSpace(child.RunId) ? null : child.RunId;
        result.InputTokens = child.Usage.InputTokens;
        result.OutputTokens = child.Usage.OutputTokens;
        result.Status = child.Status switch
        {
            TeamRunStatus.Completed => TeamAgentStatus.Completed,
            TeamRunStatus.Partial => TeamAgentStatus.Completed,
            TeamRunStatus.Cancelled => TeamAgentStatus.Cancelled,
            TeamRunStatus.TimedOut => TeamAgentStatus.TimedOut,
            TeamRunStatus.BudgetExhausted => TeamAgentStatus.BudgetExhausted,
            TeamRunStatus.Interrupted => TeamAgentStatus.Interrupted,
            _ => TeamAgentStatus.Failed,
        };
        result.Text = string.IsNullOrWhiteSpace(child.Summary)
            ? string.Join("\n", child.Outputs
                .Where(item => !string.IsNullOrWhiteSpace(item.Text))
                .Select(item => $"【{item.MemberId}】{item.Text}"))
            : child.Summary;
        if (child.Status == TeamRunStatus.Partial)
        {
            result.Error = child.Error ?? "子团队部分成功。";
        }
        else if (result.Status == TeamAgentStatus.Failed)
        {
            result.Error = child.Error ?? "嵌套团队运行失败。";
        }

        await this._manager.PersistEventAsync(
            this._runId,
            "team_nested_complete",
            new
            {
                runId = this._runId,
                agentRunId = context.AgentRunId,
                memberId = context.Member.MemberId,
                childTeamId = context.Member.TeamId,
                childRunId = result.ChildTeamRunId,
                status = child.Status.ToString().ToLowerInvariant(),
                inputTokens = child.Usage.InputTokens,
                outputTokens = child.Usage.OutputTokens,
            },
            cancellationToken).ConfigureAwait(false);

        return result;
    }

    public async Task<TeamAgentResult> ExecuteAsync(
        TeamAgentExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        TeamAgentResult result = TeamAgentResult.Create(context);
        if (!string.IsNullOrWhiteSpace(context.Member.TeamId))
        {
            return await this.ExecuteNestedAsync(context, result, cancellationToken).ConfigureAwait(false);
        }

        if (!this._state.HasEntry(context.Member.AgentId))
        {
            result.Status = TeamAgentStatus.Failed;
            result.Error = $"Agent '{context.Member.AgentId}' 不存在或已禁用。";
            return result;
        }

        AgentRuntimeEntry entry = this._state.GetEntry(context.Member.AgentId);
        MemberToolScope scope = this._runtimeFactory.ResolveScope(context.Member, entry);
        if (context.Member.ToolAllow is not null)
        {
            var missing = context.Member.ToolAllow
                .Where(name => !scope.EffectiveToolNames.Contains(name) && !TeamRuntimeFactory.IsSkillSystemTool(name))
                .ToList();
            if (missing.Count > 0)
            {
                result.Status = TeamAgentStatus.Failed;
                result.Error = $"成员声明的工具不在运行时有效范围内：{string.Join(", ", missing)}。";
                return result;
            }
        }

        HarnessRuntime? runtime = null;
        SessionEntry? sessionEntry = null;
        try
        {
            runtime = await this._runtimeFactory
                .CreateRuntimeAsync(context.Member, entry, cancellationToken)
                .ConfigureAwait(false);
            sessionEntry = await this._state.Sessions.GetOrCreateAsync(null, cancellationToken).ConfigureAwait(false);
            sessionEntry.Session.StateBag.SetValue("web_owner", this._ownerUserId ?? string.Empty);
            sessionEntry.Session.StateBag.SetValue(ApprovalBroker.AgentStateKey, context.Member.AgentId);
            sessionEntry.Session.StateBag.SetValue("team_run_id", this._runId);
            sessionEntry.Session.StateBag.SetValue("team_agent_run_id", context.AgentRunId);
            sessionEntry.Session.StateBag.SetValue("team_member_id", context.Member.MemberId);
            if (!string.IsNullOrWhiteSpace(this._parentAgentId))
            {
                sessionEntry.Session.StateBag.SetValue("team_parent_agent_id", this._parentAgentId);
            }

            result.ChildSessionId = sessionEntry.Session.SessionId;
            string childSessionId = sessionEntry.Session.SessionId;
            var sessionSink = new SessionEventSink(
                draft => this._state.Sessions.EnqueueEvent(sessionEntry, draft),
                this._state.ResolveToolCategory);

            UsageDetails? usage = null;
            RunCompletedEvent? completed = null;
            var teamSink = new DelegateAgentEventSink(agentEvent =>
            {
                sessionSink.Emit(agentEvent);
                switch (agentEvent)
                {
                    case TextDeltaEvent delta:
                        this._manager.PublishTransient(
                            this._runId,
                            "team_agent_delta",
                            new
                            {
                                runId = this._runId,
                                agentRunId = context.AgentRunId,
                                memberId = context.Member.MemberId,
                                text = delta.Delta,
                            });
                        break;

                    case ReasoningDeltaEvent reasoning:
                        this._manager.PublishTransient(
                            this._runId,
                            "team_agent_reasoning",
                            new
                            {
                                runId = this._runId,
                                agentRunId = context.AgentRunId,
                                memberId = context.Member.MemberId,
                                text = reasoning.Delta,
                            });
                        break;

                    case ToolCallStartedEvent started:
                        _ = this._manager.PersistEventAsync(
                            this._runId,
                            "tool_start",
                            new
                            {
                                runId = this._runId,
                                agentRunId = context.AgentRunId,
                                memberId = context.Member.MemberId,
                                callId = started.CallId,
                                name = started.ToolName,
                                category = this._state.ResolveToolCategory(started.ToolName),
                                argumentsPreview = TeamRunManager.Truncate(started.ArgumentsJson, 600),
                            });
                        break;

                    case ToolCallCompletedEvent ended:
                        _ = this._manager.PersistEventAsync(
                            this._runId,
                            "tool_end",
                            new
                            {
                                runId = this._runId,
                                agentRunId = context.AgentRunId,
                                memberId = context.Member.MemberId,
                                callId = ended.CallId,
                                name = ended.ToolName,
                                status = ended.Status.ToString().ToLowerInvariant(),
                                isError = ended.IsError,
                                errorCode = ended.ErrorCode,
                                durationMs = Math.Round(ended.Duration.TotalMilliseconds, 1),
                                preview = TeamRunManager.Truncate(ended.ResultPreview, 600),
                            });
                        break;

                    case ApprovalRequestedEvent approval:
                        _ = this._manager.PersistEventAsync(
                            this._runId,
                            "approval_required",
                            new
                            {
                                runId = this._runId,
                                agentRunId = context.AgentRunId,
                                memberId = context.Member.MemberId,
                                callId = approval.CallId,
                                name = approval.ToolName,
                                argumentsPreview = TeamRunManager.Truncate(approval.ArgumentsJson, 600),
                                timeoutSeconds = this._state.Config.Web.ApprovalTimeoutSeconds,
                            });
                        break;

                    case ApprovalDecidedEvent decided:
                        _ = this._manager.PersistEventAsync(
                            this._runId,
                            "approval_decided",
                            new
                            {
                                runId = this._runId,
                                agentRunId = context.AgentRunId,
                                memberId = context.Member.MemberId,
                                name = decided.ToolName,
                                approved = decided.Approved,
                            });
                        break;

                    // 反问与单智能体同构：团队事件流里给出问题与子会话 ID，
                    // 前端据此渲染问题卡片，回答走 /api/sessions/{sessionId}/elicitations/{id}。
                    case UserInputRequestedEvent asked:
                        _ = this._manager.PersistEventAsync(
                            this._runId,
                            "user_input_required",
                            new
                            {
                                runId = this._runId,
                                agentRunId = context.AgentRunId,
                                memberId = context.Member.MemberId,
                                sessionId = childSessionId,
                                id = asked.Id,
                                title = asked.Title,
                                source = asked.Source,
                                callId = asked.CallId,
                                timeoutSeconds = asked.TimeoutSeconds,
                                question = asked.Question,
                                questions = asked.Questions.Select(question => new
                                {
                                    id = question.Id,
                                    question = question.Question,
                                    type = question.Type,
                                    options = question.Options.Select(option => new
                                    {
                                        value = option.Value,
                                        label = option.Label,
                                        description = option.Description,
                                    }),
                                    required = question.Required,
                                    allowFreeText = question.AllowFreeText,
                                    allowOther = question.AllowOther,
                                }),
                            });
                        break;

                    case UserInputResolvedEvent answered:
                        _ = this._manager.PersistEventAsync(
                            this._runId,
                            "user_input_resolved",
                            new
                            {
                                runId = this._runId,
                                agentRunId = context.AgentRunId,
                                memberId = context.Member.MemberId,
                                sessionId = childSessionId,
                                id = answered.Id,
                                answer = answered.Answer,
                            });
                        break;

                    case UserInputCancelledEvent cancelled:
                        _ = this._manager.PersistEventAsync(
                            this._runId,
                            "user_input_cancelled",
                            new
                            {
                                runId = this._runId,
                                agentRunId = context.AgentRunId,
                                memberId = context.Member.MemberId,
                                sessionId = childSessionId,
                                id = cancelled.Id,
                                reason = cancelled.Reason,
                            });
                        break;

                    case WarningEvent warning:
                        this._manager.PublishTransient(
                            this._runId,
                            "warning",
                            new
                            {
                                runId = this._runId,
                                agentRunId = context.AgentRunId,
                                memberId = context.Member.MemberId,
                                message = warning.Message,
                            });
                        break;

                    case RunCompletedEvent runCompleted:
                        completed = runCompleted;
                        usage = runCompleted.Usage ?? usage;
                        break;
                }
            });

            TimeSpan? remaining = context.Budget.RemainingTime;
            var options = new AgentRunOptions
            {
                EventSink = teamSink,
                ApprovalPolicy = new TeamToolBoundaryPolicy(this._state.Approvals, scope.EffectiveToolNames),
                MaxDuration = remaining is { } left && left < TimeSpan.FromDays(1)
                    ? (left <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1) : left)
                    : null,
                CheckpointAsync = (_, token) => this._state.Sessions.SaveWithCheckpointAsync(sessionEntry, "team_agent", token),
                // 团队子运行与单智能体共享同一套反问能力：成员缺信息时同样可以 ask_user，
                // 问题通过团队事件流暴露给前端，回答走会话反问接口（子会话 owner 即运行发起人）。
                Elicitation = this._state.Config.Elicitation.Enabled
                    ? new ElicitationRunOptions
                    {
                        Broker = this._state.Elicitations,
                        Preflight = false,
                        Rules = HarnessRuntimeBuilder.BuildElicitationRules(this._state.Config),
                        TimeoutSeconds = this._state.Config.Elicitation.TimeoutSeconds,
                    }
                    : null,
            };

            AgentResponse response = await runtime.Agent
                .RunAsync([ChatMessage.User(context.Brief)], sessionEntry.Session, options, cancellationToken)
                .ConfigureAwait(false);

            result.Text = response.Text;
            if (response.Usage is { } responseUsage)
            {
                usage = responseUsage;
            }

            result.InputTokens = usage?.InputTokens ?? 0;
            result.OutputTokens = usage?.OutputTokens ?? 0;
            result.Status = completed?.TimedOut == true
                ? TeamAgentStatus.TimedOut
                : completed is { Succeeded: false } && RunTerminationReasons.IsCancellation(completed.TerminationReason)
                    ? TeamAgentStatus.Cancelled
                    : TeamAgentStatus.Completed;
            if (result.Status == TeamAgentStatus.TimedOut)
            {
                result.Error = "成员运行超过预算或墙钟限制。";
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            result.Status = TeamAgentStatus.Failed;
            result.Error = ex.Message;
            return result;
        }
        finally
        {
            if (sessionEntry is not null)
            {
                try
                {
                    await this._state.Sessions.SaveAsync(sessionEntry, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    this._state.Logger.Warn("team", $"子会话保存失败（{sessionEntry.Session.SessionId}）：{ex.Message}");
                }
            }

            if (runtime is not null)
            {
                try
                {
                    await runtime.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    this._state.Logger.Warn("team", $"成员运行时释放失败：{ex.Message}");
                }
            }
        }
    }
}
