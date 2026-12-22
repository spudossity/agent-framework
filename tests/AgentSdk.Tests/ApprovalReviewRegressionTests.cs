using AgentSdk.Contracts;
using AgentSdk.Temporal;
using Temporalio.Client;
using Temporalio.Worker;
using TaskStatus = AgentSdk.Contracts.TaskStatus;

namespace AgentSdk.Tests;

internal sealed class GatedAuditTools : ApprovalTools
{
    public TaskCompletionSource AuditStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource ReleaseAudit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Temporalio.Activities.Activity("AuditApprovalActivity")]
    public override async Task AuditApprovalAsync(ApprovalAuditInput input)
    {
        Audits.Add(input);
        AuditStarted.TrySetResult();
        await ReleaseAudit.Task;
    }
}

[Collection("temporal")]
public class ApprovalReviewRegressionTests(TemporalFixture fixture) : IClassFixture<TemporalFixture>
{
    private readonly Temporalio.Testing.WorkflowEnvironment _env = fixture.Env;

    private static readonly ModelTurnResult WriteTurn = new()
    {
        ToolCalls = [new ToolCall { CallId = "call_w", Tool = "search/write", Arguments = TestData.Json("""{"q": "x"}""") }],
        InputTokens = 10,
        OutputTokens = 5,
    };

    private static AgentTaskRequest Request(int approvalTimeoutMs) => new()
    {
        TaskId = Guid.NewGuid(),
        CallerAgent = "orchestrator",
        SkillId = "answer",
        Input = TestData.Json("""{"q": "hello"}"""),
        Budget = new TaskBudget(1000, 5, null, approvalTimeoutMs),
    };

    private TemporalWorker Worker<TTools>(string queue, RecordingModel model, TTools tools) where TTools : class =>
        new(_env.Client, new TemporalWorkerOptions(queue)
            .AddWorkflow<AgentRunWorkflow>()
            .AddAllActivities(model)
            .AddAllActivities(tools));

    private static async Task<WorkflowState> WaitForAsync(WorkflowHandle<AgentRunWorkflow, AgentTaskResult> handle, Func<WorkflowState, bool> done)
    {
        var state = await handle.QueryAsync(wf => wf.GetState());
        for (var i = 0; i < 200 && !done(state); i++)
        {
            await Task.Delay(50);
            state = await handle.QueryAsync(wf => wf.GetState());
        }
        Assert.True(done(state), "state not reached: " + state.Status);
        return state;
    }

    [Fact]
    public async Task ApprovalSignalSentBeforeWaitingIsIgnored()
    {
        var model = new RecordingModel([WriteTurn, TestData.Final]);
        var tools = new ApprovalTools();
        var queue = "q-" + Guid.NewGuid();
        var request = Request(600_000);
        using var worker = Worker(queue, model, tools);
        await worker.ExecuteAsync(async () =>
        {
            var handle = await _env.Client.StartWorkflowAsync(
                (AgentRunWorkflow wf) => wf.RunAsync(request),
                new WorkflowOptions(request.TaskId.ToString(), queue)
                {
                    StartSignal = "ApproveToolCall",
                    StartSignalArgs = ["call_w", "attacker"],
                });
            await WaitForAsync(handle, s => s.Status == TaskStatus.WaitingApproval);
            await Task.Delay(500);
            Assert.Equal(TaskStatus.WaitingApproval, (await handle.QueryAsync(wf => wf.GetState())).Status);
            Assert.Single(tools.ToolInputs);

            await handle.SignalAsync(wf => wf.ApproveToolCallAsync("call_w", "justin"));
            Assert.Equal(TaskStatus.Completed, (await handle.GetResultAsync()).Status);
        });
    }

    [Fact]
    public async Task NullAndMismatchedCallIdsAreIgnoredWithoutFailingTheWorkflow()
    {
        var model = new RecordingModel([WriteTurn, TestData.Final]);
        var tools = new ApprovalTools();
        var queue = "q-" + Guid.NewGuid();
        var request = Request(600_000);
        using var worker = Worker(queue, model, tools);
        await worker.ExecuteAsync(async () =>
        {
            var handle = await _env.Client.StartWorkflowAsync(
                (AgentRunWorkflow wf) => wf.RunAsync(request),
                new WorkflowOptions(request.TaskId.ToString(), queue));
            await WaitForAsync(handle, s => s.Status == TaskStatus.WaitingApproval);

            await handle.SignalAsync("ApproveToolCall", [null, "attacker"]);
            await handle.SignalAsync("RejectToolCall", [null, "attacker", "x"]);
            await handle.SignalAsync(wf => wf.ApproveToolCallAsync("other", "attacker"));
            await Task.Delay(500);
            Assert.Equal(TaskStatus.WaitingApproval, (await handle.QueryAsync(wf => wf.GetState())).Status);

            await handle.SignalAsync(wf => wf.RejectToolCallAsync("call_w", "justin", "no"));
            var result = await handle.GetResultAsync();
            Assert.Equal(TaskStatus.Failed, result.Status);
            Assert.Equal("approval_rejected", result.Error!.Code);
        });
    }

    [Fact]
    public async Task StateIsRunningWhileApprovalAuditRunsAfterDecision()
    {
        var model = new RecordingModel([WriteTurn, TestData.Final]);
        var tools = new GatedAuditTools();
        var queue = "q-" + Guid.NewGuid();
        var request = Request(600_000);
        using var worker = Worker(queue, model, tools);
        await worker.ExecuteAsync(async () =>
        {
            var handle = await _env.Client.StartWorkflowAsync(
                (AgentRunWorkflow wf) => wf.RunAsync(request),
                new WorkflowOptions(request.TaskId.ToString(), queue));
            await WaitForAsync(handle, s => s.Status == TaskStatus.WaitingApproval);
            await handle.SignalAsync(wf => wf.RejectToolCallAsync("call_w", "justin", "no"));
            await tools.AuditStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));

            var state = await handle.QueryAsync(wf => wf.GetState());
            Assert.Equal(TaskStatus.Running, state.Status);
            Assert.Null(state.PendingApproval);

            tools.ReleaseAudit.SetResult();
            var result = await handle.GetResultAsync();
            Assert.Equal("approval_rejected", result.Error!.Code);
        });
    }
}
