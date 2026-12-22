using System.Text.Json;
using System.Text.Json.Nodes;
using AgentSdk.Contracts;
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
        ],
    };

    [WorkflowRun]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Temporal requires an instance workflow run method")]
    public async Task<AgentTaskResult> RunAsync(AgentTaskRequest request)
    {
        var started = Workflow.UtcNow;
        var usage = new TaskUsage();
        var turns = 0;
        var messages = new List<JsonElement> { InitialMessage(request) };
        var budget = request.Budget;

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
