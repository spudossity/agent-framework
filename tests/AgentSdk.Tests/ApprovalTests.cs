using System.Diagnostics;
using AgentSdk.A2A;
using AgentSdk.Contracts;
using AgentSdk.Temporal;
using Temporalio.Activities;
using Temporalio.Client;
using Temporalio.Exceptions;
using Temporalio.Worker;
using TaskStatus = AgentSdk.Contracts.TaskStatus;

namespace AgentSdk.Tests;

internal class ApprovalTools
{
    public List<ToolActivityInput> ToolInputs { get; } = [];

    public List<DelegateActivityInput> DelegateInputs { get; } = [];

    public List<ApprovalAuditInput> Audits { get; } = [];

    public bool DelegateNeedsApproval { get; set; }

    [Activity("InvokeToolActivity")]
    public Task<ToolResult> InvokeToolAsync(ToolActivityInput input)
    {
        ToolInputs.Add(input);
        if (!input.Approved)
        {
            throw new ApplicationFailureException("approval required", errorType: nameof(ToolApprovalRequiredException), nonRetryable: true);
        }
        return Task.FromResult(new ToolResult
        {
            Tool = input.Call.Tool,
            Content = [TestData.Json("""{"type": "text", "text": "approved result"}""")],
        });
    }

    [Activity("DelegateAgentActivity")]
    public Task<AgentTaskResult> DelegateAgentAsync(DelegateActivityInput input)
    {
        DelegateInputs.Add(input);
        if (DelegateNeedsApproval && !input.Approved)
        {
            throw new ApplicationFailureException("approval required", errorType: nameof(ToolApprovalRequiredException), nonRetryable: true);
        }
        return Task.FromResult(new AgentTaskResult
        {
            TaskId = input.Delegation.Request.TaskId,
            Status = TaskStatus.Completed,
            Output = TestData.Json("""{"text": "sub done"}"""),
        });
    }

    [Activity("AuditApprovalActivity")]
    public virtual Task AuditApprovalAsync(ApprovalAuditInput input)
    {
        Audits.Add(input);
        using var span = Observability.Telemetry.Source.StartActivity("agent.tool_approval");
        return Task.CompletedTask;
    }
}

[Collection("temporal")]
public class ApprovalTests(TemporalFixture fixture) : IClassFixture<TemporalFixture>
{
    private readonly Temporalio.Testing.WorkflowEnvironment _env = fixture.Env;

    private static AgentTaskRequest Request(int? approvalTimeoutMs = null, int? deadlineMs = null) => new()
    {
        TaskId = Guid.NewGuid(),
        CallerAgent = "orchestrator",
        SkillId = "answer",
        Input = TestData.Json("""{"q": "hello"}"""),
        Budget = new TaskBudget(1000, 5, deadlineMs, approvalTimeoutMs),
    };

    private static readonly ModelTurnResult WriteTurn = new()
    {
        ToolCalls = [new ToolCall { CallId = "call_w", Tool = "search/write", Arguments = TestData.Json("""{"q": "x"}""") }],
        InputTokens = 10,
        OutputTokens = 5,
    };

    private TemporalWorker Worker(string queue, RecordingModel model, ApprovalTools tools) =>
        new(_env.Client, new TemporalWorkerOptions(queue)
            .AddWorkflow<AgentRunWorkflow>()
            .AddAllActivities(model)
            .AddAllActivities(tools));

    private async Task<WorkflowHandle<AgentRunWorkflow, AgentTaskResult>> StartAsync(string queue, AgentTaskRequest request) =>
        await _env.Client.StartWorkflowAsync(
            (AgentRunWorkflow wf) => wf.RunAsync(request),
            new WorkflowOptions(request.TaskId.ToString(), queue));

    private static async Task<WorkflowState> WaitForApprovalAsync(WorkflowHandle<AgentRunWorkflow, AgentTaskResult> handle)
    {
        WorkflowState state = new(TaskStatus.Running, null);
        for (var i = 0; i < 200; i++)
        {
            state = await handle.QueryAsync(wf => wf.GetState());
            if (state.Status == TaskStatus.WaitingApproval)
            {
                return state;
            }
            await Task.Delay(50);
        }
        Assert.Fail($"workflow never reached WaitingApproval (last {state.Status})");
        return state;
    }

    [Fact]
    public async Task ApproveSignalResumesAndCompletesWithApprovedTag()
    {
        var model = new RecordingModel([WriteTurn, TestData.Final]);
        var tools = new ApprovalTools();
        var queue = "q-" + Guid.NewGuid();
        var request = Request(approvalTimeoutMs: 600_000);
        using var worker = Worker(queue, model, tools);
        await worker.ExecuteAsync(async () =>
        {
            var handle = await StartAsync(queue, request);
            var waiting = await WaitForApprovalAsync(handle);
            Assert.Equal("call_w", waiting.PendingApproval!.CallId);
            Assert.Equal("search/write", waiting.PendingApproval.Tool);
            Assert.Equal("""{"q":"x"}""", waiting.PendingApproval.Arguments.GetRawText());
            Assert.Equal(waiting.PendingApproval.RequestedAtUtc + TimeSpan.FromMinutes(10), waiting.PendingApproval.ExpiresAtUtc);

            await handle.SignalAsync(wf => wf.ApproveToolCallAsync("call_w", "justin"));
            var result = await handle.GetResultAsync();
            Assert.Equal(TaskStatus.Completed, result.Status);
            Assert.Equal(1, result.Usage.ToolCalls);
        });

        Assert.Equal([false, true], tools.ToolInputs.Select(i => i.Approved));
        var audit = Assert.Single(tools.Audits);
        Assert.Equal(("call_w", "search/write", "approved", "justin"), (audit.CallId, audit.Tool, audit.Decision, audit.Approver));
    }

    [Fact]
    public async Task AuditApprovalActivityEmitsApprovalSpanTags()
    {
        using var spans = new SpanCapture();
        var activities = new AgentActivities(null!, null!, null!, "orchestrator", new ToolPolicy());
        await activities.AuditApprovalAsync(new ApprovalAuditInput("call_w", "search/write", "approved", "justin"));
        var span = Assert.Single(spans.Spans, s => s.OperationName == "agent.tool_approval");
        Assert.Equal(true, span.GetTagItem("agent.approval.required"));
        Assert.Equal("approved", span.GetTagItem("agent.approval.decision"));
        Assert.Equal("call_w", span.GetTagItem("agent.approval.call_id"));
        Assert.Equal("justin", span.GetTagItem("agent.approval.approver"));
        Assert.Equal("search/write", span.GetTagItem("mcp.tool.name"));
    }

    [Fact]
    public async Task BackendGetAndCancelObserveWaitingApproval()
    {
        var model = new RecordingModel([WriteTurn, TestData.Final]);
        var tools = new ApprovalTools();
        var backend = new TemporalTaskBackend(_env.Client, "approval-backend");
        var request = Request(approvalTimeoutMs: 600_000);
        using var worker = new TemporalWorker(_env.Client, new TemporalWorkerOptions(TaskQueues.For("approval-backend"))
            .AddWorkflow<AgentRunWorkflow>()
            .AddAllActivities(model)
            .AddAllActivities(tools));
        await worker.ExecuteAsync(async () =>
        {
            await backend.SendAsync(request);
            var handle = _env.Client.GetWorkflowHandle<AgentRunWorkflow, AgentTaskResult>($"agent:approval-backend:{request.TaskId}");
            await WaitForApprovalAsync(handle);

            var got = await backend.GetAsync(request.TaskId);
            Assert.Equal(TaskStatus.WaitingApproval, got!.Status);
            Assert.Equal("call_w", got.PendingApproval!.CallId);
            var json = JsonDefaults.Serialize(got);
            Assert.Contains("\"pending_approval\"", json);
            Assert.Contains("\"waiting_approval\"", json);

            await backend.CancelAsync(request.TaskId);
            AgentTaskResult? canceled = null;
            for (var i = 0; i < 100; i++)
            {
                canceled = await backend.GetAsync(request.TaskId);
                if (canceled!.Status == TaskStatus.Canceled)
                {
                    break;
                }
                await Task.Delay(50);
            }
            Assert.Equal(TaskStatus.Canceled, canceled!.Status);
        });
        Assert.Single(tools.ToolInputs);
        Assert.Empty(tools.Audits);
    }

    [Fact]
    public async Task RejectSignalFailsClosed()
    {
        var model = new RecordingModel([WriteTurn, TestData.Final]);
        var tools = new ApprovalTools();
        var queue = "q-" + Guid.NewGuid();
        var request = Request(approvalTimeoutMs: 600_000);
        using var worker = Worker(queue, model, tools);
        await worker.ExecuteAsync(async () =>
        {
            var handle = await StartAsync(queue, request);
            await WaitForApprovalAsync(handle);
            await handle.SignalAsync(wf => wf.RejectToolCallAsync("call_w", "justin", "nope"));
            var result = await handle.GetResultAsync();
            Assert.Equal(TaskStatus.Failed, result.Status);
            Assert.Equal("approval_rejected", result.Error!.Code);
        });
        Assert.Single(tools.ToolInputs);
        Assert.Equal("rejected", Assert.Single(tools.Audits).Decision);
        Assert.Single(model.Inputs);
    }

    [Fact]
    public async Task SignalForDifferentCallIdDoesNotResolvePendingApproval()
    {
        var model = new RecordingModel([WriteTurn, TestData.Final]);
        var tools = new ApprovalTools();
        var queue = "q-" + Guid.NewGuid();
        var request = Request(approvalTimeoutMs: 600_000);
        using var worker = Worker(queue, model, tools);
        await worker.ExecuteAsync(async () =>
        {
            var handle = await StartAsync(queue, request);
            await WaitForApprovalAsync(handle);
            await handle.SignalAsync(wf => wf.ApproveToolCallAsync("other_call", "justin"));
            await Task.Delay(500);
            Assert.Equal(TaskStatus.WaitingApproval, (await handle.QueryAsync(wf => wf.GetState())).Status);
            await handle.SignalAsync(wf => wf.ApproveToolCallAsync("call_w", "justin"));
            Assert.Equal(TaskStatus.Completed, (await handle.GetResultAsync()).Status);
        });
    }

    [Fact]
    public async Task ApprovalTimeoutFailsClosed()
    {
        var model = new RecordingModel([WriteTurn, TestData.Final]);
        var tools = new ApprovalTools();
        var queue = "q-" + Guid.NewGuid();
        var request = Request(approvalTimeoutMs: 60_000);
        using var worker = Worker(queue, model, tools);
        var result = await worker.ExecuteAsync(() => _env.Client.ExecuteWorkflowAsync(
            (AgentRunWorkflow wf) => wf.RunAsync(request),
            new WorkflowOptions(request.TaskId.ToString(), queue)));
        Assert.Equal(TaskStatus.Failed, result.Status);
        Assert.Equal("approval_timeout", result.Error!.Code);
        Assert.Single(tools.ToolInputs);
        Assert.Equal("timed_out", Assert.Single(tools.Audits).Decision);
    }

    [Fact]
    public async Task ApprovedDelegationRerunsWithApprovedFlag()
    {
        var model = new RecordingModel([TestData.DelegateTurn, TestData.Final]);
        var tools = new ApprovalTools { DelegateNeedsApproval = true };
        var queue = "q-" + Guid.NewGuid();
        var request = Request(approvalTimeoutMs: 600_000);
        using var worker = Worker(queue, model, tools);
        await worker.ExecuteAsync(async () =>
        {
            var handle = await StartAsync(queue, request);
            var waiting = await WaitForApprovalAsync(handle);
            Assert.Equal("call_b", waiting.PendingApproval!.CallId);
            Assert.Equal(AgentRunWorkflow.DelegateTool, waiting.PendingApproval.Tool);
            await handle.SignalAsync(wf => wf.ApproveToolCallAsync("call_b", null));
            Assert.Equal(TaskStatus.Completed, (await handle.GetResultAsync()).Status);
        });
        Assert.Equal([false, true], tools.DelegateInputs.Select(i => i.Approved));
        Assert.Equal("approved", Assert.Single(tools.Audits).Decision);
    }

    [Fact]
    public async Task CancellationWhileWaitingApprovalReturnsCanceled()
    {
        var model = new RecordingModel([WriteTurn, TestData.Final]);
        var tools = new ApprovalTools();
        var queue = "q-" + Guid.NewGuid();
        var request = Request(approvalTimeoutMs: 600_000);
        using var worker = Worker(queue, model, tools);
        await worker.ExecuteAsync(async () =>
        {
            var handle = await StartAsync(queue, request);
            await WaitForApprovalAsync(handle);
            await handle.CancelAsync();
            Assert.Equal(TaskStatus.Canceled, (await handle.GetResultAsync()).Status);
        });
    }
}
