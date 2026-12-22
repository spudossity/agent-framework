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

public sealed record ToolActivityInput(ToolCall Call);

public sealed record DelegateActivityInput(
    Delegation Delegation,
    Guid ParentTaskId,
    string CallerAgent,
    int RemainingTokens,
    int RemainingTurns,
    int? ParentDeadlineMs);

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
                    var result = await Workflow.ExecuteActivityAsync<ToolResult>(
                        "InvokeToolActivity",
                        [new ToolActivityInput(call)],
                        new ActivityOptions { StartToCloseTimeout = ActivityTimeout, RetryPolicy = Retry });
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
                    var sub = await Workflow.ExecuteActivityAsync<AgentTaskResult>(
                        "DelegateAgentActivity",
                        [
                            new DelegateActivityInput(
                                child,
                                request.TaskId,
                                request.CallerAgent,
                                budget.MaxTokens - usage.TotalTokens,
                                budget.MaxTurns - turns,
                                budget.DeadlineMs),
                        ],
                        new ActivityOptions
                        {
                            StartToCloseTimeout = ActivityTimeout,
                            HeartbeatTimeout = TimeSpan.FromSeconds(30),
                            RetryPolicy = Retry,
                        });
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
        catch (ActivityFailureException ex)
        {
            return Done(TaskStatus.Failed, error: new TaskError("activity_failed", ex.Message));
        }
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
