using AgentSdk.Contracts;
using Temporalio.Activities;
using Temporalio.Common;
using Temporalio.Exceptions;
using Temporalio.Workflows;
using TaskStatus = AgentSdk.Contracts.TaskStatus;

namespace DependencySteward;

internal sealed class StewardActivities(StewardSkills skills)
{
    [Activity("RunStewardSkillActivity")]
    public async Task<AgentTaskResult> RunSkillAsync(AgentTaskRequest request)
    {
        var ct = ActivityExecutionContext.Current.CancellationToken;
        try
        {
            var output = await skills.RunAsync(request.SkillId, request.Input, ct);
            return new AgentTaskResult
            {
                TaskId = request.TaskId,
                Status = TaskStatus.Completed,
                Output = JsonDefaults.ToElement(output),
            };
        }
        catch (Exception ex) when (ex is UnknownSkillException or InvalidSkillInputException or MirrorConfigException)
        {
            throw new ApplicationFailureException(ex.Message, errorType: ex.GetType().Name, nonRetryable: true);
        }
    }
}

[Workflow("AgentRunWorkflow")]
internal sealed class StewardRunWorkflow
{
    private TaskStatus _status = TaskStatus.Running;

    [WorkflowRun]
    public async Task<AgentTaskResult> RunAsync(AgentTaskRequest request)
    {
        try
        {
            var result = await Workflow.ExecuteActivityAsync(
                (StewardActivities a) => a.RunSkillAsync(request),
                new ActivityOptions
                {
                    StartToCloseTimeout = TimeSpan.FromMinutes(10),
                    RetryPolicy = new RetryPolicy { MaximumAttempts = 3 },
                });
            _status = result.Status;
            return result;
        }
        catch (ActivityFailureException ex) when (ex.InnerException is ApplicationFailureException failure)
        {
            _status = TaskStatus.Failed;
            return new AgentTaskResult
            {
                TaskId = request.TaskId,
                Status = TaskStatus.Failed,
                Error = new TaskError(failure.ErrorType ?? "skill_failed", failure.Message),
            };
        }
    }

    [WorkflowQuery]
    public WorkflowState GetState() => new(_status, null);
}
