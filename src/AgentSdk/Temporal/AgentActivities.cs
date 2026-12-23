using AgentSdk.A2A;
using AgentSdk.Contracts;
using AgentSdk.Discovery;
using AgentSdk.Mcp;
using AgentSdk.Model;
using AgentSdk.Sessions;
using Temporalio.Activities;
using Temporalio.Exceptions;

namespace AgentSdk.Temporal;

public sealed class AgentActivities
{
    private readonly IModelClient _model;
    private readonly IMcpToolClient _mcp;
    private readonly IA2AClient _a2a;
    private readonly string _agentName;
    private readonly ToolPolicy _policy;
    private readonly IPeerResolver _peers;
    private readonly TimeSpan _pollInterval;
    private readonly ISessionStore? _sessionStore;
    private readonly SessionStoreOptions _sessionOptions;

    public AgentActivities(
        IModelClient model,
        IMcpToolClient mcp,
        IA2AClient a2a,
        string agentName,
        ToolPolicy policy,
        IPeerResolver? peers = null,
        TimeSpan? pollInterval = null,
        ISessionStore? sessionStore = null,
        SessionStoreOptions? sessionOptions = null)
    {
        _model = model;
        _mcp = mcp;
        _a2a = a2a;
        _agentName = agentName;
        _policy = policy;
        _peers = peers ?? new StaticPeerResolver(new Dictionary<string, Uri>());
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(1);
        _sessionStore = sessionStore;
        _sessionOptions = sessionOptions ?? new SessionStoreOptions();
    }

    [Activity("InvokeModelActivity")]
    public Task<ModelTurnResult> InvokeModelAsync(ModelActivityInput input) =>
        _model.CompleteAsync(
            input.Request.Model,
            input.Messages,
            agentName: _agentName,
            maxCompletionTokens: input.MaxCompletionTokens,
            cancellationToken: ActivityCancellationToken);

    [Activity("InvokeToolActivity")]
    public Task<ToolResult> InvokeToolAsync(ToolActivityInput input) =>
        _mcp.CallToolAsync(input.Call.Tool, input.Call.Arguments, input.Approved, ActivityCancellationToken);

    [Activity("DelegateAgentActivity")]
    public async Task<AgentTaskResult> DelegateAgentAsync(DelegateActivityInput input)
    {
        const string tool = AgentRunWorkflow.DelegateTool;
        if (!_policy.IsAllowed(_agentName, tool))
        {
            throw new ToolNotAllowedException(_agentName, tool);
        }
        if (!input.Approved && _policy.RequiresApproval(_agentName, tool))
        {
            throw new ToolApprovalRequiredException(_agentName, tool);
        }

        var peer = input.Delegation.Peer;
        var ct = ActivityCancellationToken;
        if (await _peers.ResolveAsync(peer, ct) is not PeerResolution.Found(var url, var source))
        {
            throw new UnknownPeerException(peer);
        }
        System.Diagnostics.Activity.Current?.SetTag(Observability.Telemetry.PeerSource, source == PeerSource.LastKnownGood ? "last_known_good" : source.ToString().ToLowerInvariant());
        if (input.RemainingTokens < 1 || input.RemainingTurns < 1)
        {
            throw new ApplicationFailureException(
                "parent budget exhausted before delegation",
                errorType: nameof(DelegationBudgetExhaustedException),
                nonRetryable: true);
        }

        var child = input.Delegation.Request;
        var budget = child.Budget;
        var deadline = budget.DeadlineMs;
        if (input.ParentDeadlineMs is { } parentDeadline)
        {
            deadline = deadline is { } d ? Math.Min(d, parentDeadline) : parentDeadline;
        }
        child = child with
        {
            ParentTaskId = input.ParentTaskId,
            CallerAgent = _agentName,
            Budget = new TaskBudget(
                Math.Min(budget.MaxTokens, input.RemainingTokens),
                Math.Min(budget.MaxTurns, input.RemainingTurns),
                deadline,
                budget.ApprovalTimeoutMs),
            SessionId = null,
            UserId = null,
        };

        try
        {
            var result = await _a2a.SendTaskAsync(url, child, ct);
            while (!result.IsTerminal)
            {
                if (ActivityExecutionContext.HasCurrent)
                {
                    ActivityExecutionContext.Current.Heartbeat(result.Status.ToString());
                }
                await Task.Delay(_pollInterval > TimeSpan.Zero ? _pollInterval : TimeSpan.FromMilliseconds(1), ct);
                result = await _a2a.GetTaskAsync(url, child.TaskId, ct);
            }
            return result;
        }
        catch (OperationCanceledException)
        {
            try
            {
                await _a2a.CancelTaskAsync(url, child.TaskId, CancellationToken.None);
            }
            catch (Exception ex) when (ex is HttpRequestException or A2AException)
            {
            }
            throw;
        }
    }

    [Activity("LoadSessionActivity")]
    public Task<SessionSnapshot> LoadSessionAsync(LoadSessionActivityInput input) =>
        SessionStore.LoadAsync(
            new SessionKey(_agentName, input.UserId, input.SessionId),
            _sessionOptions.MaxLoadedMessages,
            _sessionOptions.MaxLoadedBytes,
            ActivityCancellationToken);

    [Activity("AppendSessionActivity")]
    public Task<SessionAppendResult> AppendSessionAsync(AppendSessionActivityInput input) =>
        SessionStore.AppendAsync(
            new SessionAppendRequest
            {
                Key = new SessionKey(_agentName, input.UserId, input.SessionId),
                ExpectedVersion = input.ExpectedVersion,
                IdempotencyKey = input.IdempotencyKey,
                Messages = input.Messages,
            },
            ActivityCancellationToken);

    [Activity("AuditApprovalActivity")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Temporal activity registered on the activities instance")]
    public Task AuditApprovalAsync(ApprovalAuditInput input)
    {
        using var span = Observability.Telemetry.Source.StartActivity("agent.tool_approval");
        span?.SetTag(Observability.Telemetry.ApprovalRequired, true);
        span?.SetTag(Observability.Telemetry.ApprovalDecision, input.Decision);
        span?.SetTag(Observability.Telemetry.ApprovalCallId, input.CallId);
        span?.SetTag(Observability.Telemetry.ApprovalApprover, input.Approver);
        span?.SetTag(Observability.Telemetry.McpToolName, input.Tool);
        return Task.CompletedTask;
    }

    private ISessionStore SessionStore => _sessionStore ?? throw new SessionStoreNotConfiguredException();

    private static CancellationToken ActivityCancellationToken =>
        ActivityExecutionContext.HasCurrent ? ActivityExecutionContext.Current.CancellationToken : CancellationToken.None;
}

public sealed class StaticPeerResolver(IReadOnlyDictionary<string, Uri> peers) : IPeerResolver
{
    public ValueTask<PeerResolution> ResolveAsync(string peer, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<PeerResolution>(peers.TryGetValue(peer, out var url)
            ? new PeerResolution.Found(url, PeerSource.Static)
            : new PeerResolution.NotFound(peer));
}
