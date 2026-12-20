using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Agent;
using AgentHarness.Core.Sessions;

namespace AgentHarness.Core.Tests;

/// <summary>
/// 第二轮优化项回归：审批作用域、压缩小预算、回滚截断、后台任务持久化。
/// 反问链路的 HTTP 归属校验由 scripts/e2e_full_chain.py 覆盖。
/// </summary>
public sealed class OptimizationRegressionTests
{
    // ---------- 1. 审批“总是允许”改为可控作用域 ----------

    [Fact]
    public void ApprovalRule_SessionScope_OnlyMatchesSameSession()
    {
        var rules = new ApprovalRuleSet();
        rules.Add(new ApprovalRule(
            "write_note",
            null,
            true,
            ApprovalScopes.Session,
            "session-a",
            DateTimeOffset.UtcNow.AddHours(1),
            "tester",
            11));

        AITool tool = TestTools.Writer();
        Assert.Equal(ToolApprovalDecision.Approve, rules.Evaluate(tool, sessionId: "session-a"));
        Assert.Null(rules.Evaluate(tool, sessionId: "session-b"));
        Assert.Null(rules.Evaluate(tool));

        Assert.True(rules.HasRuleFor("write_note", "file", "session-a"));
        Assert.False(rules.HasRuleFor("write_note", "file", "session-b"));
    }

    [Fact]
    public void ApprovalRule_AgentScope_OnlyMatchesSameAgent()
    {
        var rules = new ApprovalRuleSet();
        rules.Add(new ApprovalRule(
            "write_note",
            null,
            true,
            ApprovalScopes.Agent,
            "coder",
            DateTimeOffset.UtcNow.AddHours(1),
            "tester",
            12));

        AITool tool = TestTools.Writer();
        Assert.Equal(ToolApprovalDecision.Approve, rules.Evaluate(tool, sessionId: "s1", agentId: "coder"));
        Assert.Null(rules.Evaluate(tool, sessionId: "s1", agentId: "default"));
        Assert.Null(rules.Evaluate(tool, sessionId: "s1"));
    }

    [Fact]
    public void ApprovalRule_GlobalScope_AppliesEverywhere_ButExpires()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var rules = new ApprovalRuleSet();
        rules.Add(new ApprovalRule("write_note", null, true, ApprovalScopes.Global, null, now.AddMinutes(5)));
        rules.Add(new ApprovalRule("delete_file", null, true, ApprovalScopes.Global, null, now.AddMinutes(-1)));

        AITool writer = TestTools.Writer();
        Assert.Equal(ToolApprovalDecision.Approve, rules.Evaluate(writer, sessionId: "any", agentId: "any"));

        var deleteTool = new AIFunction(
            "delete_file",
            "删除",
            JsonSchemaFactory.EmptyObjectSchema,
            (_, _) => new ValueTask<object?>("deleted"),
            requiresApproval: true,
            category: "file");
        Assert.Null(rules.Evaluate(deleteTool, sessionId: "any", agentId: "any"));
        Assert.False(rules.HasRuleFor("delete_file", "file", "any", "any"));
    }

    [Fact]
    public void ApprovalRule_DenyWins_AndCanBeRevokedById()
    {
        var rules = new ApprovalRuleSet();
        rules.Add(new ApprovalRule("*", null, true, ApprovalScopes.Global, null, null, "tester", 21));
        rules.Add(new ApprovalRule("write_note", null, false, ApprovalScopes.Session, "s1", null, "tester", 22));

        AITool tool = TestTools.Writer();
        Assert.Equal(ToolApprovalDecision.Deny, rules.Evaluate(tool, sessionId: "s1"));
        Assert.Equal(ToolApprovalDecision.Approve, rules.Evaluate(tool, sessionId: "s2"));

        Assert.True(rules.RemoveById(22));
        Assert.Equal(ToolApprovalDecision.Approve, rules.Evaluate(tool, sessionId: "s1"));
        Assert.False(rules.RemoveById(9999));
    }

    [Fact]
    public void ApprovalScopes_Normalize_DefaultsToGlobal()
    {
        Assert.Equal(ApprovalScopes.Session, ApprovalScopes.Normalize(" SESSION "));
        Assert.Equal(ApprovalScopes.Agent, ApprovalScopes.Normalize("Agent"));
        Assert.Equal(ApprovalScopes.Global, ApprovalScopes.Normalize("unknown"));
        Assert.Equal(ApprovalScopes.Global, ApprovalScopes.Normalize(null));
    }

    // ---------- 2. 压缩小预算：目标不高于预算且不死循环 ----------

    [Fact]
    public async Task SummarizeCompaction_SmallBudget_TargetNeverExceedsBudget()
    {
        // 预算都小于 2000：旧实现 Max(1000, budget/2) 在 200-1000 区间会高于预算。
        foreach (int budget in new[] { 200, 300, 500, 800, 1999 })
        {
            AgentSession session = BuildSession(messages: 40, charsPerMessage: 300);
            int before = session.EstimateTokenCount();
            Assert.True(before > budget, $"测试数据需先超预算：budget={budget}, tokens={before}");

            var strategy = new SummarizingCompactionStrategy();
            Task<CompactionOutcome> running = strategy.CompactAsync(
                session,
                new ScriptedChatClient().ThenText("摘要正文"),
                new CompactionPreferences { TokenBudget = budget, MinRetainedMessages = 2 });

            CompactionOutcome outcome = await running.WaitAsync(TimeSpan.FromSeconds(5));
            int after = session.EstimateTokenCount();
            Assert.True(outcome.RemovedMessages > 0, $"预算 {budget} 时应移除旧消息");
            Assert.InRange(outcome.TargetTokens, 1, budget);
            Assert.True(
                after <= budget,
                $"小预算 {budget} 压缩后仍超预算：{after} tokens（目标不得高于预算）");
        }
    }

    [Fact]
    public async Task SlidingCompaction_TinyBudget_TerminatesWithoutInfiniteLoop()
    {
        AgentSession session = BuildSession(messages: 200, charsPerMessage: 400);
        var strategy = new SlidingWindowCompactionStrategy();
        CompactionOutcome outcome = await strategy
            .CompactAsync(
                session,
                new ScriptedChatClient(),
                new CompactionPreferences { TokenBudget = 1, MinRetainedMessages = 1 })
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(outcome.RemovedMessages > 0);
        Assert.Equal(1, outcome.TargetTokens);
        Assert.Single(session.ChatHistory);
    }

    // ---------- 3. 回滚截断：目标之后的事件与快照必须失效 ----------

    [Fact]
    public async Task SessionEvents_TruncateAfter_RemovesLaterEventsAndSnapshot()
    {
        var store = new InMemorySessionEventStore();
        for (int index = 1; index <= 5; index++)
        {
            await store.AppendAsync("s-rollback", index - 1, [
                new SessionEventDraft(
                    SessionEventTypes.UserMessage,
                    SessionEventPayloads.Message(ChatMessage.User($"第{index}条")),
                    $"k{index}"),
            ]);
        }

        await store.SaveSnapshotAsync("s-rollback", 5, "{}", 5, "step");
        Assert.Equal(5, await store.GetLastSeqAsync("s-rollback"));
        Assert.NotNull(await store.ReadLatestSnapshotAsync("s-rollback"));

        int removedEvents = await store.TruncateAfterAsync("s-rollback", 2);
        Assert.Equal(3, removedEvents);
        Assert.Equal(2, await store.GetLastSeqAsync("s-rollback"));
        Assert.Equal(2, (await store.ReadAsync("s-rollback", 0)).Count);
        Assert.Null(await store.ReadLatestSnapshotAsync("s-rollback"));

        // 截断后仍可继续追加，且不能“回滚到未来”的事件（旧 Seq 已被回收）。
        SessionEventAppendResult appended = await store.AppendAsync("s-rollback", 2, [
            new SessionEventDraft(
                SessionEventTypes.AssistantMessage,
                SessionEventPayloads.Message(ChatMessage.Assistant("截断后的新回答")),
                "k-new"),
        ]);
        Assert.True(appended.Ok);
        Assert.Equal(3, appended.LastSeq);
    }

    // ---------- 4. 后台任务持久化：重启后可见，运行中标记中断 ----------

    [Fact]
    public async Task BackgroundTasks_LoadPersisted_MarksRunningAsInterrupted()
    {
        var store = new MemoryBackgroundTaskStore();
        store.Rows["bg-0001"] = TaskInfo("bg-0001", BackgroundTaskStatus.Running, owner: "s-owner");
        store.Rows["bg-0002"] = TaskInfo("bg-0002", BackgroundTaskStatus.Completed, owner: "s-owner", result: "已完成结果");

        await using var manager = NewManager(store);
        await manager.LoadPersistedAsync();

        BackgroundTaskInfo? interrupted = manager.Get("bg-0001");
        Assert.NotNull(interrupted);
        Assert.Equal(BackgroundTaskStatus.Interrupted, interrupted!.Status);
        Assert.False(string.IsNullOrWhiteSpace(interrupted.Error));
        Assert.Equal(BackgroundTaskStatus.Interrupted, store.Rows["bg-0001"].Status);

        BackgroundTaskInfo? completed = manager.Get("bg-0002");
        Assert.Equal(BackgroundTaskStatus.Completed, completed!.Status);
        Assert.Equal("已完成结果", completed.Result);
        Assert.Equal(2, manager.List("s-owner").Count);

        // 新 ID 使用时间戳+随机后缀，避免多实例同时派生时主键冲突。
        BackgroundTaskInfo spawned = await manager.SpawnAsync(new BackgroundTaskRequest
        {
            Prompt = "重启后再派生",
            OwnerSessionId = "s-owner",
        });
        Assert.StartsWith("bg-", spawned.Id, StringComparison.Ordinal);
        Assert.NotEqual("bg-0001", spawned.Id);
        Assert.NotEqual("bg-0002", spawned.Id);
        await manager.WaitAsync(spawned.Id, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task BackgroundTasks_CompletedState_SurvivesNewManager()
    {
        var store = new MemoryBackgroundTaskStore();
        string id;
        await using (var first = NewManager(store))
        {
            BackgroundTaskInfo spawned = await first.SpawnAsync(new BackgroundTaskRequest { Prompt = "持久化任务" });
            id = spawned.Id;
            BackgroundTaskInfo done = await first.WaitAsync(id, TimeSpan.FromSeconds(10))
                ?? throw new InvalidOperationException("任务快照为空。");
            Assert.Equal(BackgroundTaskStatus.Completed, done.Status);
            Assert.Equal("后台完成", done.Result);
        }

        Assert.Equal(BackgroundTaskStatus.Completed, store.Rows[id].Status);
        Assert.Equal("后台完成", store.Rows[id].Result);

        await using var second = NewManager(store);
        await second.LoadPersistedAsync();
        BackgroundTaskInfo? reloaded = second.Get(id);
        Assert.NotNull(reloaded);
        Assert.Equal(BackgroundTaskStatus.Completed, reloaded!.Status);
        Assert.Equal("后台完成", reloaded.Result);
    }

    private static BackgroundAgentManager NewManager(MemoryBackgroundTaskStore store)
        => new(
            (_, _) => Task.FromResult<AIAgent>(
                new ChatClientAgent(
                    new ScriptedChatClient().ThenText("后台完成"),
                    new ChatClientAgentOptions
                    {
                        Instructions = "后台测试",
                        EnableCompaction = false,
                        MaxIterations = 2,
                    })),
            new BackgroundAgentOptions
            {
                MaxConcurrent = 2,
                TimeoutSeconds = 15,
                MaxTasksPerSession = 8,
                MaxDepth = 1,
                MaxRetainedTasks = 50,
            },
            new SilentLogger(),
            approvalProvider: null,
            store: store);

    private static BackgroundTaskInfo TaskInfo(
        string id,
        BackgroundTaskStatus status,
        string? owner = null,
        string? result = null)
        => new()
        {
            Id = id,
            Title = "历史任务 " + id,
            Prompt = "历史提示词",
            OwnerSessionId = owner,
            Status = status,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-4),
            CompletedAt = status == BackgroundTaskStatus.Running ? null : DateTimeOffset.UtcNow.AddMinutes(-3),
            Result = result,
            Depth = 1,
        };

    private static AgentSession BuildSession(int messages, int charsPerMessage)
    {
        var session = new AgentSession { SessionId = "compact-" + Guid.NewGuid().ToString("N")[..8] };
        for (int index = 0; index < messages; index++)
        {
            session.ChatHistory.Add(ChatMessage.User(new string('a', charsPerMessage) + index));
        }

        return session;
    }

    /// <summary>内存版后台任务存储，用于验证加载/合并/中断标记。</summary>
    private sealed class MemoryBackgroundTaskStore : IBackgroundTaskStore
    {
        public Dictionary<string, BackgroundTaskInfo> Rows { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task<IReadOnlyList<BackgroundTaskInfo>> LoadAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<BackgroundTaskInfo>>(
                this.Rows.Values.Select(row => row.Snapshot()).ToList());

        public Task SaveAsync(BackgroundTaskInfo info, CancellationToken cancellationToken = default)
        {
            this.Rows[info.Id] = info.Snapshot();
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string id, CancellationToken cancellationToken = default)
        {
            lock (this.Rows)
            {
                this.Rows.Remove(id);
            }

            return Task.CompletedTask;
        }

        public Task<bool> TryClaimAsync(
            string id,
            string owner,
            DateTimeOffset now,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken = default)
        {
            lock (this.Rows)
            {
                if (!this.Rows.TryGetValue(id, out BackgroundTaskInfo? row) ||
                    row.Status != BackgroundTaskStatus.Queued)
                {
                    return Task.FromResult(false);
                }

                row.Status = BackgroundTaskStatus.Running;
                row.StartedAt = now;
                row.LeaseOwner = owner;
                row.LeaseUntil = now + leaseDuration;
                row.HeartbeatAt = now;
                row.Attempt += 1;
                return Task.FromResult(true);
            }
        }

        public Task<bool> RenewLeaseAsync(
            string id,
            string owner,
            DateTimeOffset leaseUntil,
            CancellationToken cancellationToken = default)
        {
            lock (this.Rows)
            {
                if (!this.Rows.TryGetValue(id, out BackgroundTaskInfo? row) ||
                    row.Status != BackgroundTaskStatus.Running ||
                    !string.Equals(row.LeaseOwner, owner, StringComparison.Ordinal))
                {
                    return Task.FromResult(false);
                }

                row.LeaseUntil = leaseUntil;
                row.HeartbeatAt = DateTimeOffset.UtcNow;
                return Task.FromResult(true);
            }
        }

        public Task<IReadOnlyList<BackgroundTaskInfo>> ListClaimableAsync(
            DateTimeOffset now,
            int limit,
            CancellationToken cancellationToken = default)
        {
            lock (this.Rows)
            {
                return Task.FromResult<IReadOnlyList<BackgroundTaskInfo>>(
                    this.Rows.Values
                        .Where(row => row.Status == BackgroundTaskStatus.Queued)
                        .OrderBy(row => row.CreatedAt)
                        .Take(limit)
                        .Select(row => row.Snapshot())
                        .ToList());
            }
        }

        public Task<int> ReclaimExpiredAsync(
            DateTimeOffset now,
            string reason,
            CancellationToken cancellationToken = default)
        {
            lock (this.Rows)
            {
                List<BackgroundTaskInfo> expired = this.Rows.Values
                    .Where(row => row.Status == BackgroundTaskStatus.Running &&
                                  (row.LeaseUntil is null || row.LeaseUntil < now))
                    .ToList();
                foreach (BackgroundTaskInfo row in expired)
                {
                    row.Status = BackgroundTaskStatus.Interrupted;
                    row.Error = reason;
                    row.CompletedAt = now;
                    row.LeaseOwner = null;
                    row.LeaseUntil = null;
                }

                return Task.FromResult(expired.Count);
            }
        }

        public Task<bool> UpdateLeasedAsync(
            BackgroundTaskInfo info,
            string owner,
            CancellationToken cancellationToken = default)
        {
            lock (this.Rows)
            {
                if (!this.Rows.TryGetValue(info.Id, out BackgroundTaskInfo? row))
                {
                    return Task.FromResult(false);
                }

                if (row.Status != BackgroundTaskStatus.Queued &&
                    !string.Equals(row.LeaseOwner, owner, StringComparison.Ordinal))
                {
                    return Task.FromResult(false);
                }

                this.Rows[info.Id] = info.Snapshot();
                return Task.FromResult(true);
            }
        }
    }
}
