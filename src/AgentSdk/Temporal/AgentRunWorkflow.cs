using System.Text.Json;
using System.Text.Json.Nodes;
using AgentSdk.Contracts;
using AgentSdk.Sessions;
using Temporalio.Common;
using Temporalio.Exceptions;
using Temporalio.Workflows;
using TaskStatus = AgentSdk.Contracts.TaskStatus;

namespace AgentSdk.Temporal;

public sealed record ModelActivityInput(AgentTaskRequest Request, IReadOnlyList<JsonElement> Messages, int? MaxCompletionTokens);

public sealed record ToolActivityInput(ToolCall Call, bool Approved = false);

public sealed record DelegateActivityInput(
    Delegation Delegation,
    Guid ParentTaskId,
    string CallerAgent,
    int RemainingTokens,
    int RemainingTurns,
    int? ParentDeadlineMs,
    bool Approved = false);

public sealed record ApprovalAuditInput(string CallId, string Tool, string Decision, string? Approver);

public sealed record LoadSessionActivityInput(string UserId, string SessionId);

public sealed record AppendSessionActivityInput(
    string UserId,
    string SessionId,
    long ExpectedVersion,
    Guid IdempotencyKey,
    IReadOnlyList<JsonElement> Messages);

[Workflow("AgentRunWorkflow")]
public sealed class AgentRunWorkflow
{
    public const string DelegateTool = "delegate_agent";

    private static readonly TimeSpan ActivityTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan DefaultApprovalTimeout = TimeSpan.FromMinutes(15);

    private readonly Dictionary<string, ApprovalDecision> _decisions = new(StringComparer.Ordinal);
    private TaskStatus _status = TaskStatus.Running;
    private PendingApproval? _pendingApproval;

    public static readonly RetryPolicy Retry = new()
    {
        MaximumAttempts = 3,
        NonRetryableErrorTypes =
        [
            nameof(ModelNonRetryableException),
            nameof(ToolNotAllowedException),
            nameof(ToolApprovalRequiredException),
            nameof(UnknownModelAliasException),
            nameof(UnknownPeerException),
            nameof(DelegationBudgetExhaustedException),
            nameof(SessionConflictException),
            nameof(SessionStoreNotConfiguredException),
        ],
    };

    [WorkflowSignal("ApproveToolCall")]
    public Task ApproveToolCallAsync(string callId, string? approver = null)
    {
        if (AcceptsDecision(callId))
        {
            _decisions.TryAdd(callId, new ApprovalDecision(callId, true, approver));
        }
        return Task.CompletedTask;
    }

    [WorkflowSignal("RejectToolCall")]
    public Task RejectToolCallAsync(string callId, string? approver = null, string? reason = null)
    {
        if (AcceptsDecision(callId))
        {
            _decisions.TryAdd(callId, new ApprovalDecision(callId, false, approver, reason));
        }
        return Task.CompletedTask;
    }

    private bool AcceptsDecision(string? callId) =>
        !string.IsNullOrEmpty(callId) && _pendingApproval?.CallId == callId;

    [WorkflowQuery("GetState")]
    public WorkflowState GetState() => new(_status, _pendingApproval);

    [WorkflowRun]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Temporal requires an instance workflow run method")]
    public async Task<AgentTaskResult> RunAsync(AgentTaskRequest request)
    {
        var started = Workflow.UtcNow;
        var usage = new TaskUsage();
        var turns = 0;
        var initialMessage = InitialMessage(request);
        var messages = new List<JsonElement> { initialMessage };
        var budget = request.Budget;
        var sessionId = request.SessionId;
        var userId = request.UserId;
        SessionSnapshot? session = null;

        AgentTaskResult Done(TaskStatus status, JsonElement? output = null, TaskError? error = null)
        {
            _status = status;
            var elapsed = (int)Math.Max((Workflow.UtcNow - started).TotalMilliseconds, 0);
            return new AgentTaskResult
            {
                TaskId = request.TaskId,
                Status = status,
                Output = output,
                Error = error,
                Usage = usage.WithDuration(elapsed),
            };
        }

        try
        {
            if (sessionId is not null || userId is not null)
            {
                if (!SessionIds.IsValid(sessionId) || !SessionIds.IsValid(userId))
                {
                    return Done(TaskStatus.Failed, error: new TaskError("invalid_session", "session_id and user_id must both be set and match " + SessionIds.Pattern));
                }
                session = await Workflow.ExecuteActivityAsync<SessionSnapshot>(
                    "LoadSessionActivity",
                    [new LoadSessionActivityInput(userId!, sessionId!)],
                    new ActivityOptions { StartToCloseTimeout = ActivityTimeout, RetryPolicy = Retry });
                messages.InsertRange(0, session.Messages);
            }

            while (true)
            {
                if (turns >= budget.MaxTurns)
                {
                    return Done(TaskStatus.Failed, error: new TaskError("budget_max_turns", "max_turns exhausted"));
                }
                if (usage.TotalTokens >= budget.MaxTokens)
                {
                    return Done(TaskStatus.Failed, error: new TaskError("budget_max_tokens", "max_tokens exhausted"));
                }

                var turn = await Workflow.ExecuteActivityAsync<ModelTurnResult>(
                    "InvokeModelActivity",
                    [new ModelActivityInput(request, [.. messages], budget.MaxTokens - usage.TotalTokens)],
                    new ActivityOptions { StartToCloseTimeout = ActivityTimeout, RetryPolicy = Retry });
                turns++;
                usage = usage.AddModelTurn(turn.InputTokens, turn.OutputTokens);
                if (usage.TotalTokens > budget.MaxTokens)
                {
                    return Done(TaskStatus.Failed, error: new TaskError("budget_max_tokens", "max_tokens exceeded"));
                }
                if (turn.IsFinal)
                {
                    if (session is not null)
                    {
                        await Workflow.ExecuteActivityAsync<SessionAppendResult>(
                            "AppendSessionActivity",
                            [
                                new AppendSessionActivityInput(
                                    userId!,
                                    sessionId!,
                                    session.Version,
                                    request.TaskId,
                                    [initialMessage, FinalAssistantMessage(turn)]),
                            ],
                            new ActivityOptions { StartToCloseTimeout = ActivityTimeout, RetryPolicy = Retry });
                    }
                    return Done(TaskStatus.Completed, turn.Output ?? TextOutput(turn.Text));
                }

                messages.Add(AssistantMessage(turn));
                foreach (var call in turn.ToolCalls)
                {
                    var result = await RunWithApprovalAsync(
                        call.CallId,
                        call.Tool,
                        call.Arguments,
                        approved => Workflow.ExecuteActivityAsync<ToolResult>(
                            "InvokeToolActivity",
                            [new ToolActivityInput(call, approved)],
                            new ActivityOptions { StartToCloseTimeout = ActivityTimeout, RetryPolicy = Retry }),
                        budget,
                        started);
                    usage = usage.AddToolCall();
                    messages.Add(ToolMessage(call.CallId, new JsonObject
                    {
                        ["content"] = new JsonArray([.. result.Content.Select(c => JsonNode.Parse(c.GetRawText()))]),
                        ["is_error"] = result.IsError,
                    }));
                }
                foreach (var delegation in turn.Delegations)
                {
                    var child = delegation with
                    {
                        Request = delegation.Request with { TaskId = Workflow.NewGuid() },
                    };
                    var sub = await RunWithApprovalAsync(
                        delegation.CallId,
                        DelegateTool,
                        JsonDefaults.ToElement(new Dictionary<string, string> { ["peer"] = delegation.Peer }),
                        approved => Workflow.ExecuteActivityAsync<AgentTaskResult>(
                            "DelegateAgentActivity",
                            [
                                new DelegateActivityInput(
                                    child,
                                    request.TaskId,
                                    request.CallerAgent,
                                    budget.MaxTokens - usage.TotalTokens,
                                    budget.MaxTurns - turns,
                                    budget.DeadlineMs,
                                    approved),
                            ],
                            new ActivityOptions
                            {
                                StartToCloseTimeout = ActivityTimeout,
                                HeartbeatTimeout = TimeSpan.FromSeconds(30),
                                RetryPolicy = Retry,
                            }),
                        budget,
                        started);
                    usage = usage.AddToolCall().AddModelTurn(sub.Usage.InputTokens, sub.Usage.OutputTokens);
                    messages.Add(ToolMessage(delegation.CallId, JsonNode.Parse(JsonDefaults.Serialize(sub))));
                }
            }
        }
        catch (OperationCanceledException)
        {
            return Done(TaskStatus.Canceled, error: new TaskError("canceled", "task canceled"));
        }
        catch (ActivityFailureException ex) when (ex.InnerException is CanceledFailureException)
        {
            return Done(TaskStatus.Canceled, error: new TaskError("canceled", "task canceled"));
        }
        catch (CanceledFailureException)
        {
            return Done(TaskStatus.Canceled, error: new TaskError("canceled", "task canceled"));
        }
        catch (ApprovalDeniedException ex)
        {
            return Done(TaskStatus.Failed, error: ex.Error);
        }
        catch (ActivityFailureException ex)
        {
            return Done(TaskStatus.Failed, error: new TaskError("activity_failed", ex.Message));
        }
    }

    private async Task<T> RunWithApprovalAsync<T>(
        string callId,
        string tool,
        JsonElement arguments,
        Func<bool, Task<T>> invoke,
        TaskBudget budget,
        DateTimeOffset started)
    {
        try
        {
            return await invoke(false);
        }
        catch (ActivityFailureException ex) when (IsApprovalRequired(ex))
        {
            var timeout = ApprovalTimeout(budget, started);
            var requestedAt = new DateTimeOffset(Workflow.UtcNow, TimeSpan.Zero);
            _status = TaskStatus.WaitingApproval;
            _pendingApproval = new PendingApproval(callId, tool, arguments, requestedAt, requestedAt + timeout);

            var signaled = await Workflow.WaitConditionAsync(() => _decisions.ContainsKey(callId), timeout);
            _pendingApproval = null;
            _status = TaskStatus.Running;
            var decision = signaled ? _decisions[callId] : null;
            _decisions.Remove(callId);

            var outcome = !signaled ? "timed_out" : decision!.Approved ? "approved" : "rejected";
            await Workflow.ExecuteActivityAsync(
                "AuditApprovalActivity",
                [new ApprovalAuditInput(callId, tool, outcome, decision?.Approver)],
                new ActivityOptions { StartToCloseTimeout = ActivityTimeout, RetryPolicy = Retry });

            if (!signaled)
            {
                throw new ApprovalDeniedException(new TaskError("approval_timeout", $"approval for '{tool}' timed out"));
            }
            if (!decision!.Approved)
            {
                throw new ApprovalDeniedException(new TaskError("approval_rejected", decision.Reason ?? $"approval for '{tool}' rejected"));
            }
            return await invoke(true);
        }
    }

    private static TimeSpan ApprovalTimeout(TaskBudget budget, DateTimeOffset started)
    {
        var timeout = budget.ApprovalTimeoutMs is { } ms ? TimeSpan.FromMilliseconds(ms) : DefaultApprovalTimeout;
        if (budget.DeadlineMs is { } deadline)
        {
            var remaining = TimeSpan.FromMilliseconds(deadline) - (Workflow.UtcNow - started);
            if (remaining < timeout)
            {
                timeout = remaining;
            }
        }
        return timeout < TimeSpan.Zero ? TimeSpan.Zero : timeout;
    }

    private static bool IsApprovalRequired(ActivityFailureException ex) =>
        ex.InnerException is ApplicationFailureException { ErrorType: nameof(ToolApprovalRequiredException) };

    private sealed class ApprovalDeniedException(TaskError error) : Exception(error.Message)
    {
        public TaskError Error { get; } = error;
    }

    private static JsonElement TextOutput(string? text) =>
        text is null ? JsonDefaults.ToElement(new Dictionary<string, string>()) : JsonDefaults.ToElement(new Dictionary<string, string> { ["text"] = text });

    private static JsonElement InitialMessage(AgentTaskRequest request) =>
        JsonDefaults.ToElement(new JsonObject { ["role"] = "user", ["content"] = JsonDefaults.Canonical(request.Input) });

    private static JsonElement FinalAssistantMessage(ModelTurnResult turn) =>
        JsonDefaults.ToElement(new JsonObject
        {
            ["role"] = "assistant",
            ["content"] = turn.Text ?? (turn.Output is { } output ? JsonDefaults.Canonical(output) : null),
        });

    private static JsonElement AssistantMessage(ModelTurnResult turn)
    {
        var calls = new JsonArray();
        foreach (var call in turn.ToolCalls)
        {
            calls.Add(FunctionCall(call.CallId, call.Tool, JsonNode.Parse(call.Arguments.GetRawText())));
        }
        foreach (var delegation in turn.Delegations)
        {
            calls.Add(FunctionCall(delegation.CallId, DelegateTool, new JsonObject
            {
                ["peer"] = delegation.Peer,
                ["request"] = JsonNode.Parse(JsonDefaults.Serialize(delegation.Request)),
            }));
        }
        return JsonDefaults.ToElement(new JsonObject
        {
            ["role"] = "assistant",
            ["content"] = turn.Text,
            ["tool_calls"] = calls,
        });
    }

    private static JsonObject FunctionCall(string callId, string name, JsonNode? arguments) => new()
    {
        ["id"] = callId,
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = name,
            ["arguments"] = JsonDefaults.Canonical(JsonSerializer.SerializeToElement(arguments)),
        },
    };

    private static JsonElement ToolMessage(string callId, JsonNode? content) =>
        JsonDefaults.ToElement(new JsonObject
        {
            ["role"] = "tool",
            ["tool_call_id"] = callId,
            ["content"] = JsonDefaults.Canonical(JsonSerializer.SerializeToElement(content)),
        });
}
