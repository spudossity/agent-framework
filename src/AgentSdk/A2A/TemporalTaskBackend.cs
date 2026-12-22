using AgentSdk.Contracts;
using AgentSdk.Temporal;
using Temporalio.Api.Enums.V1;
using Temporalio.Client;
using Temporalio.Exceptions;

namespace AgentSdk.A2A;

public static class TaskQueues
{
    public static string For(string agentName) => $"agent.{agentName}";
}

public sealed class TemporalTaskBackend : ITaskBackend
{
    private readonly ITemporalClient _client;
    private readonly string _queue;

    public TemporalTaskBackend(ITemporalClient client, string agentName)
    {
        _client = client;
        _queue = TaskQueues.For(agentName);
    }

    public async Task<AgentTaskResult> SendAsync(AgentTaskRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            await _client.StartWorkflowAsync(
                "AgentRunWorkflow",
                [request],
                new WorkflowOptions(request.TaskId.ToString(), _queue)
                {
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
        _client.GetWorkflowHandle<AgentRunWorkflow, AgentTaskResult>(taskId.ToString());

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
        try
        {
            return await _client.Connection.CheckHealthAsync(options: new RpcOptions { CancellationToken = cancellationToken });
        }
        catch (Exception ex) when (ex is RpcException or HttpRequestException)
        {
            return false;
        }
    }
}
