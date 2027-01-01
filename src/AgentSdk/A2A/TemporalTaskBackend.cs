using AgentSdk.Contracts;
using AgentSdk.Temporal;
using Temporalio.Api.Enums.V1;
using Temporalio.Client;
using Temporalio.Common;
using Temporalio.Exceptions;

namespace AgentSdk.A2A;

public static class TaskQueues
{
    public static string For(string agentName) => $"agent.{agentName}";
}

public sealed class TemporalTaskBackend : ITaskBackend
{
    private static readonly SearchAttributeKey<string> AgentNameAttribute = SearchAttributeKey.CreateKeyword("AgentName");
    private static readonly SearchAttributeKey<string> UserIdAttribute = SearchAttributeKey.CreateKeyword("UserId");
    private static readonly SearchAttributeKey<string> SessionIdAttribute = SearchAttributeKey.CreateKeyword("SessionId");
    private static readonly SearchAttributeKey<string> ParentTaskIdAttribute = SearchAttributeKey.CreateKeyword("ParentTaskId");
    private static readonly SearchAttributeKey<string> SkillIdAttribute = SearchAttributeKey.CreateKeyword("SkillId");

    private readonly ITemporalClient _client;
    private readonly string _agentName;
    private readonly string _queue;

    internal const int FailuresBeforeNotReady = 2;

    // Kept well under kubelet's default 1s readiness probe timeout.
    internal static readonly TimeSpan CheckTimeout = TimeSpan.FromMilliseconds(500);

    private readonly Func<CancellationToken, Task<bool>> _healthCheck;
    private int _consecutiveFailures;

    public TemporalTaskBackend(ITemporalClient client, string agentName)
        : this(client, agentName, healthCheck: null)
    {
    }

    internal TemporalTaskBackend(ITemporalClient client, string agentName, Func<CancellationToken, Task<bool>>? healthCheck)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentName);
        _client = client;
        _healthCheck = healthCheck ?? (ct => client.Connection.CheckHealthAsync(options: new RpcOptions { CancellationToken = ct }));
        _agentName = agentName;
        _queue = TaskQueues.For(agentName);
    }

    public static string WorkflowIdFor(string agentName, Guid taskId) => $"agent:{agentName}:{taskId}";

    private SearchAttributeCollection SearchAttributesFor(AgentTaskRequest request)
    {
        var attributes = new SearchAttributeCollection.Builder().Set(AgentNameAttribute, _agentName);
        SetIfPresent(attributes, UserIdAttribute, request.UserId);
        SetIfPresent(attributes, SessionIdAttribute, request.SessionId);
        SetIfPresent(attributes, ParentTaskIdAttribute, request.ParentTaskId?.ToString());
        SetIfPresent(attributes, SkillIdAttribute, request.SkillId);
        return attributes.ToSearchAttributeCollection();
    }

    private static void SetIfPresent(SearchAttributeCollection.Builder attributes, SearchAttributeKey<string> key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            attributes.Set(key, value);
        }
    }

    public async Task<AgentTaskResult> SendAsync(AgentTaskRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            await _client.StartWorkflowAsync(
                "AgentRunWorkflow",
                [request],
                new WorkflowOptions(WorkflowIdFor(_agentName, request.TaskId), _queue)
                {
                    TypedSearchAttributes = SearchAttributesFor(request),
                    IdReusePolicy = Temporalio.Api.Enums.V1.WorkflowIdReusePolicy.RejectDuplicate,
                    ExecutionTimeout = request.Budget.DeadlineMs is { } ms ? TimeSpan.FromMilliseconds(ms) : null,
                    Rpc = new RpcOptions { CancellationToken = cancellationToken },
                });
        }
        catch (WorkflowAlreadyStartedException)
        {
        }
        return await GetAsync(request.TaskId, cancellationToken) ?? AgentTaskResult.Running(request.TaskId);
    }

    private WorkflowHandle<AgentRunWorkflow, AgentTaskResult> Handle(Guid taskId) =>
        _client.GetWorkflowHandle<AgentRunWorkflow, AgentTaskResult>(WorkflowIdFor(_agentName, taskId));

    public async Task<AgentTaskResult?> GetAsync(Guid taskId, CancellationToken cancellationToken = default)
    {
        var handle = Handle(taskId);
        WorkflowExecutionDescription description;
        try
        {
            description = await handle.DescribeAsync(new WorkflowDescribeOptions { Rpc = new RpcOptions { CancellationToken = cancellationToken } });
        }
        catch (RpcException ex) when (ex.Code == RpcException.StatusCode.NotFound)
        {
            return null;
        }

        switch (description.Status)
        {
            case WorkflowExecutionStatus.Running:
                try
                {
                    var state = await handle.QueryAsync(
                        wf => wf.GetState(),
                        new WorkflowQueryOptions { Rpc = new RpcOptions { CancellationToken = cancellationToken } });
                    if (state.Status == Contracts.TaskStatus.WaitingApproval)
                    {
                        return new AgentTaskResult
                        {
                            TaskId = taskId,
                            Status = Contracts.TaskStatus.WaitingApproval,
                            PendingApproval = state.PendingApproval,
                        };
                    }
                }
                catch (Exception ex) when (ex is RpcException or TemporalException)
                {
                }
                return AgentTaskResult.Running(taskId);
            case WorkflowExecutionStatus.Completed:
                return await handle.GetResultAsync();
            case WorkflowExecutionStatus.Canceled:
                return new AgentTaskResult
                {
                    TaskId = taskId,
                    Status = Contracts.TaskStatus.Canceled,
                    Error = new TaskError("canceled", "task canceled"),
                };
            default:
                try
                {
                    await handle.GetResultAsync();
                }
                catch (WorkflowFailedException ex)
                {
                    return new AgentTaskResult
                    {
                        TaskId = taskId,
                        Status = Contracts.TaskStatus.Failed,
                        Error = new TaskError("workflow_failed", (ex.InnerException ?? ex).Message),
                    };
                }
                return new AgentTaskResult { TaskId = taskId, Status = Contracts.TaskStatus.Failed };
        }
    }

    public async Task<AgentTaskResult?> CancelAsync(Guid taskId, CancellationToken cancellationToken = default)
    {
        var current = await GetAsync(taskId, cancellationToken);
        if (current is null)
        {
            return null;
        }
        if (current.Status is Contracts.TaskStatus.Running or Contracts.TaskStatus.WaitingApproval)
        {
            await Handle(taskId).CancelAsync();
        }
        return await GetAsync(taskId, cancellationToken);
    }

    public async Task<bool> ReadyAsync(CancellationToken cancellationToken = default)
    {
        bool healthy;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(CheckTimeout);
        try
        {
            healthy = await _healthCheck(deadline.Token);
        }
        catch (Exception ex) when (ex is RpcException or HttpRequestException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // A hung Check (deadline hit) counts as one failure, same as any other failed Check.
            healthy = false;
        }

        // One transient failed Check must not flap readiness; only sustained failure is not ready.
        if (healthy)
        {
            Interlocked.Exchange(ref _consecutiveFailures, 0);
            return true;
        }
        return Interlocked.Increment(ref _consecutiveFailures) < FailuresBeforeNotReady;
    }
}
