using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentSdk.Contracts;

public enum TaskStatus
{
    Running,
    Completed,
    Failed,
    Canceled,
    WaitingApproval,
}

public enum ModelAlias
{
    Fast,
    Reasoning,
    Cheap,
}

public sealed record AgentSkill
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Description { get; init; } = "";
    public IReadOnlyList<string> Tags { get; init; } = [];
    public JsonElement InputSchema { get; init; } = JsonDefaults.ToElement(new Dictionary<string, string>());
    public JsonElement OutputSchema { get; init; } = JsonDefaults.ToElement(new Dictionary<string, string>());
}

public sealed record AgentCapabilities
{
    public bool Streaming { get; init; }
    public bool PushNotifications { get; init; }
}

public sealed record AgentExtensions
{
    public required string TaskQueue { get; init; }
}

public sealed record AgentCard
{
    public required string Name { get; init; }
    public string Description { get; init; } = "";
    public required string Url { get; init; }
    public required string Version { get; init; }
    public IReadOnlyList<AgentSkill> Skills { get; init; } = [];
    public AgentCapabilities Capabilities { get; init; } = new();
    public required AgentExtensions Extensions { get; init; }
}

public sealed record TaskBudget
{
    public TaskBudget(int maxTokens, int maxTurns, int? deadlineMs = null, int? approvalTimeoutMs = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxTokens, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxTurns, 1);
        if (deadlineMs is { } deadline)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(deadline, 1);
        }
        if (approvalTimeoutMs is { } approvalTimeout)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(approvalTimeout, 1);
        }
        MaxTokens = maxTokens;
        MaxTurns = maxTurns;
        DeadlineMs = deadlineMs;
        ApprovalTimeoutMs = approvalTimeoutMs;
    }

    public int MaxTokens { get; }
    public int MaxTurns { get; }
    public int? DeadlineMs { get; }
    public int? ApprovalTimeoutMs { get; }
}

public sealed record PendingApproval(
    string CallId,
    string Tool,
    JsonElement Arguments,
    DateTimeOffset RequestedAtUtc,
    DateTimeOffset ExpiresAtUtc);

public sealed record ApprovalDecision(string CallId, bool Approved, string? Approver = null, string? Reason = null);

public sealed record WorkflowState(TaskStatus Status, PendingApproval? PendingApproval);

public sealed record TaskUsage
{
    public TaskUsage(int inputTokens = 0, int outputTokens = 0, int toolCalls = 0, int durationMs = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(inputTokens);
        ArgumentOutOfRangeException.ThrowIfNegative(outputTokens);
        ArgumentOutOfRangeException.ThrowIfNegative(toolCalls);
        ArgumentOutOfRangeException.ThrowIfNegative(durationMs);
        InputTokens = inputTokens;
        OutputTokens = outputTokens;
        ToolCalls = toolCalls;
        DurationMs = durationMs;
    }

    public int InputTokens { get; }
    public int OutputTokens { get; }
    public int ToolCalls { get; }
    public int DurationMs { get; }

    [JsonIgnore]
    public int TotalTokens => InputTokens + OutputTokens;

    public TaskUsage AddModelTurn(int inputTokens, int outputTokens) =>
        new(InputTokens + inputTokens, OutputTokens + outputTokens, ToolCalls, DurationMs);

    public TaskUsage AddToolCall() => new(InputTokens, OutputTokens, ToolCalls + 1, DurationMs);

    public TaskUsage WithDuration(int durationMs) => new(InputTokens, OutputTokens, ToolCalls, durationMs);
}

public sealed record AgentTaskRequest
{
    public required Guid TaskId { get; init; }
    public Guid? ParentTaskId { get; init; }
    public string? SessionId { get; init; }
    public string? UserId { get; init; }
    public required string CallerAgent { get; init; }
    public required string SkillId { get; init; }
    public JsonElement Input { get; init; } = JsonDefaults.ToElement(new Dictionary<string, string>());
    public required TaskBudget Budget { get; init; }
    public string? Traceparent { get; init; }
    public ModelAlias Model { get; init; } = ModelAlias.Fast;
}

public sealed record TaskError(string Code, string Message, bool Retryable = false);

public sealed record AgentTaskResult
{
    public required Guid TaskId { get; init; }
    public required TaskStatus Status { get; init; }
    public JsonElement? Output { get; init; }
    public TaskError? Error { get; init; }
    public TaskUsage Usage { get; init; } = new();

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PendingApproval? PendingApproval { get; init; }

    [JsonIgnore]
    public bool IsTerminal => Status is TaskStatus.Completed or TaskStatus.Failed or TaskStatus.Canceled;

    public static AgentTaskResult Running(Guid taskId) => new() { TaskId = taskId, Status = TaskStatus.Running };
}

public sealed record AgentToolRules
{
    public IReadOnlyList<string> AllowTools { get; init; } = [];
    public IReadOnlyList<string> RequireApproval { get; init; } = [];
}

public sealed record ToolPolicy
{
    public IReadOnlyDictionary<string, AgentToolRules> Agents { get; init; } =
        new Dictionary<string, AgentToolRules>();

    public bool IsAllowed(string agent, string tool) =>
        Agents.TryGetValue(agent, out var rules) && rules.AllowTools.Contains(tool);

    public bool RequiresApproval(string agent, string tool) =>
        Agents.TryGetValue(agent, out var rules) && rules.RequireApproval.Contains(tool);
}

public sealed record ToolCall
{
    public required string CallId { get; init; }
    public required string Tool { get; init; }
    public JsonElement Arguments { get; init; } = JsonDefaults.ToElement(new Dictionary<string, string>());
}

public sealed record Delegation
{
    public required string CallId { get; init; }
    public required string Peer { get; init; }
    public required AgentTaskRequest Request { get; init; }
}

public sealed record ToolResult
{
    public required string Tool { get; init; }
    public IReadOnlyList<JsonElement> Content { get; init; } = [];
    public bool IsError { get; init; }
}

public sealed record ModelTurnResult
{
    public string? Text { get; init; }
    public IReadOnlyList<ToolCall> ToolCalls { get; init; } = [];
    public IReadOnlyList<Delegation> Delegations { get; init; } = [];
    public JsonElement? Output { get; init; }
    public int InputTokens { get; init; }
    public int OutputTokens { get; init; }

    [JsonIgnore]
    public bool IsFinal => ToolCalls.Count == 0 && Delegations.Count == 0;
}
