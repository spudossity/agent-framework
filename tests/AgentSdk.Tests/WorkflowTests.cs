using System.Text.Json;
using AgentSdk.A2A;
using AgentSdk.Contracts;
using AgentSdk.Mcp;
using AgentSdk.Model;
using AgentSdk.Temporal;
using Temporalio.Activities;
using Temporalio.Api.Enums.V1;
using Temporalio.Api.OperatorService.V1;
using Temporalio.Client;
using Temporalio.Exceptions;
using Temporalio.Testing;
using Temporalio.Worker;
using TaskStatus = AgentSdk.Contracts.TaskStatus;

namespace AgentSdk.Tests;

public sealed class TemporalFixture : IAsyncLifetime
{
    public WorkflowEnvironment Env { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        Env = await WorkflowEnvironment.StartTimeSkippingAsync(new WorkflowEnvironmentStartTimeSkippingOptions
        {
            DataConverter = TemporalDataConverter.Instance,
        });
        await Env.Client.Connection.OperatorService.AddSearchAttributesAsync(new AddSearchAttributesRequest
        {
            Namespace = Env.Client.Options.Namespace,
            SearchAttributes =
            {
                ["AgentName"] = IndexedValueType.Keyword,
                ["UserId"] = IndexedValueType.Keyword,
                ["SessionId"] = IndexedValueType.Keyword,
                ["ParentTaskId"] = IndexedValueType.Keyword,
                ["SkillId"] = IndexedValueType.Keyword,
            },
        });
    }

    public async Task DisposeAsync() => await Env.DisposeAsync();
}

internal sealed class RecordingModel(IReadOnlyList<ModelTurnResult> turns)
{
    public List<ModelActivityInput> Inputs { get; } = [];

    [Activity("InvokeModelActivity")]
    public Task<ModelTurnResult> InvokeModelAsync(ModelActivityInput input)
    {
        Inputs.Add(input);
        return Task.FromResult(turns[Math.Min(Inputs.Count - 1, turns.Count - 1)]);
    }
}

internal sealed class RecordingTools
{
    public List<DelegateActivityInput> Delegations { get; } = [];
    public DelegateActivityInput? Delegated => Delegations.LastOrDefault();
    public int FailDelegationsBefore { get; set; }
    public List<string> ToolCalls { get; } = [];
    public Func<Task>? OnModel { get; set; }
    public int ModelCalls { get; set; }

    [Activity("InvokeToolActivity")]
    public Task<ToolResult> InvokeToolAsync(ToolActivityInput input)
    {
        ToolCalls.Add(input.Call.Tool);
        return Task.FromResult(new ToolResult
        {
            Tool = input.Call.Tool,
            Content = [TestData.Json("""{"type": "text", "text": "42"}""")],
        });
    }

    [Activity("DelegateAgentActivity")]
    public Task<AgentTaskResult> DelegateAgentAsync(DelegateActivityInput input)
    {
        Delegations.Add(input);
        if (Delegations.Count <= FailDelegationsBefore)
        {
            throw new ApplicationFailureException("transient delegation failure");
        }
        return Task.FromResult(new AgentTaskResult
        {
            TaskId = input.Delegation.Request.TaskId,
            Status = TaskStatus.Completed,
            Output = TestData.Json("""{"text": "sub done"}"""),
            Usage = new TaskUsage(inputTokens: 30, outputTokens: 20),
        });
    }
}

[Collection("temporal")]
public class WorkflowTests(TemporalFixture fixture) : IClassFixture<TemporalFixture>
{
    private readonly WorkflowEnvironment _env = fixture.Env;

    private async Task<(AgentTaskResult Result, RecordingModel Model, RecordingTools Tools)> RunAsync(
        IReadOnlyList<ModelTurnResult> turns, int maxTurns = 5, int maxTokens = 1000)
    {
        var model = new RecordingModel(turns);
        var tools = new RecordingTools();
        var queue = "q-" + Guid.NewGuid();
        var request = TestData.Request(Guid.NewGuid(), maxTurns, maxTokens);
        using var worker = new TemporalWorker(_env.Client, new TemporalWorkerOptions(queue)
            .AddWorkflow<AgentRunWorkflow>()
            .AddAllActivities(model)
            .AddAllActivities(tools));
        var result = await worker.ExecuteAsync(() => _env.Client.ExecuteWorkflowAsync(
            (AgentRunWorkflow wf) => wf.RunAsync(request),
            new WorkflowOptions(request.TaskId.ToString(), queue)));
        return (result, model, tools);
    }

    [Fact]
    public async Task CompletesAfterToolRoundTrip()
    {
        var toolTurn = new ModelTurnResult
        {
            ToolCalls = [new ToolCall { CallId = "call_t1", Tool = "search/query", Arguments = TestData.Json("""{"q": "x"}""") }],
            InputTokens = 10,
            OutputTokens = 5,
        };
        var (result, _, tools) = await RunAsync([toolTurn, TestData.Final]);
        Assert.Equal(TaskStatus.Completed, result.Status);
        Assert.Equal("""{"text":"done"}""", result.Output!.Value.GetRawText());
        Assert.Equal(["search/query"], tools.ToolCalls);
        Assert.Equal(1, result.Usage.ToolCalls);
        Assert.Equal((20, 10), (result.Usage.InputTokens, result.Usage.OutputTokens));
    }

    [Fact]
    public async Task StopsAtMaxTurns()
    {
        var (result, model, _) = await RunAsync([TestData.ToolTurn], maxTurns: 3, maxTokens: 10_000);
        Assert.Equal(TaskStatus.Failed, result.Status);
        Assert.Equal("budget_max_turns", result.Error!.Code);
        Assert.Equal(3, model.Inputs.Count);
    }

    [Fact]
    public async Task StopsWhenMaxTokensExceeded()
    {
        var (result, model, _) = await RunAsync([TestData.ToolTurn], maxTurns: 100, maxTokens: 40);
        Assert.Equal(TaskStatus.Failed, result.Status);
        Assert.Equal("budget_max_tokens", result.Error!.Code);
        Assert.Equal(3, model.Inputs.Count);
        Assert.Equal(45, result.Usage.TotalTokens);
    }

    [Fact]
    public async Task ToolAndDelegationHistoryFollowsOpenAiFormat()
    {
        var (result, model, _) = await RunAsync([TestData.ToolTurn, TestData.DelegateTurn, TestData.Final]);
        Assert.Equal(TaskStatus.Completed, result.Status);
        var third = model.Inputs[2].Messages;
        Assert.Equal("user", third[0].GetProperty("role").GetString());

        var toolResult = AssertToolExchange(third, 1, "call_a", "search/query");
        Assert.False(toolResult.GetProperty("is_error").GetBoolean());
        var content = Assert.Single(toolResult.GetProperty("content").EnumerateArray());
        Assert.Equal("text", content.GetProperty("type").GetString());
        Assert.Equal("42", content.GetProperty("text").GetString());

        var sub = AssertToolExchange(third, 3, "call_b", "delegate_agent");
        Assert.Equal("completed", sub.GetProperty("status").GetString());
        Assert.Equal("""{"text":"sub done"}""", sub.GetProperty("output").GetRawText());
        var args = JsonDocument.Parse(third[3].GetProperty("tool_calls")[0].GetProperty("function").GetProperty("arguments").GetString()!).RootElement;
        Assert.Equal("specialist", args.GetProperty("peer").GetString());
    }

    private static JsonElement AssertToolExchange(IReadOnlyList<JsonElement> messages, int index, string callId, string name)
    {
        var assistant = messages[index];
        var tool = messages[index + 1];
        Assert.Equal("assistant", assistant.GetProperty("role").GetString());
        var call = Assert.Single(assistant.GetProperty("tool_calls").EnumerateArray(), c => c.GetProperty("id").GetString() == callId);
        Assert.Equal("function", call.GetProperty("type").GetString());
        Assert.Equal(name, call.GetProperty("function").GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Object, JsonDocument.Parse(call.GetProperty("function").GetProperty("arguments").GetString()!).RootElement.ValueKind);
        Assert.Equal("tool", tool.GetProperty("role").GetString());
        Assert.Equal(callId, tool.GetProperty("tool_call_id").GetString());
        Assert.Equal(JsonValueKind.String, tool.GetProperty("content").ValueKind);
        return JsonDocument.Parse(tool.GetProperty("content").GetString()!).RootElement.Clone();
    }

    [Fact]
    public async Task ModelCallsGetRemainingTokenBudget()
    {
        var (_, model, _) = await RunAsync([TestData.ToolTurn, TestData.Final], maxTokens: 1000);
        Assert.Equal([1000, 985], model.Inputs.Select(i => i.MaxCompletionTokens));
    }

    [Fact]
    public async Task DelegationGetsRemainingParentBudgetAndUsageRollsUp()
    {
        var (result, _, tools) = await RunAsync([TestData.ToolTurn, TestData.DelegateTurn, TestData.Final], maxTurns: 5);
        Assert.Equal(TaskStatus.Completed, result.Status);
        Assert.Equal(1000 - 30, tools.Delegated!.RemainingTokens);
        Assert.Equal(5 - 2, tools.Delegated.RemainingTurns);
        Assert.Equal((60, 35), (result.Usage.InputTokens, result.Usage.OutputTokens));
        Assert.Equal(2, result.Usage.ToolCalls);
    }

    [Fact]
    public async Task ModelSuppliedChildTaskIdIsReplacedByWorkflowGeneratedId()
    {
        var (result, _, tools) = await RunAsync([TestData.DelegateTurn, TestData.Final]);
        Assert.Equal(TaskStatus.Completed, result.Status);
        var childId = tools.Delegated!.Delegation.Request.TaskId;
        Assert.Equal(TestData.ChildId, TestData.DelegateTurn.Delegations[0].Request.TaskId);
        Assert.NotEqual(TestData.ChildId, childId);
        Assert.NotEqual(Guid.Empty, childId);
        Assert.NotEqual(tools.Delegated.ParentTaskId, childId);
    }

    [Fact]
    public async Task DelegationRetriesReuseTheSameWorkflowGeneratedChildTaskId()
    {
        var model = new RecordingModel([TestData.DelegateTurn, TestData.Final]);
        var tools = new RecordingTools { FailDelegationsBefore = 2 };
        var queue = "q-" + Guid.NewGuid();
        var request = TestData.Request(Guid.NewGuid());
        using var worker = new TemporalWorker(_env.Client, new TemporalWorkerOptions(queue)
            .AddWorkflow<AgentRunWorkflow>()
            .AddAllActivities(model)
            .AddAllActivities(tools));
        var result = await worker.ExecuteAsync(() => _env.Client.ExecuteWorkflowAsync(
            (AgentRunWorkflow wf) => wf.RunAsync(request),
            new WorkflowOptions(request.TaskId.ToString(), queue)));
        Assert.Equal(TaskStatus.Completed, result.Status);
        Assert.Equal(3, tools.Delegations.Count);
        var ids = tools.Delegations.Select(d => d.Delegation.Request.TaskId).Distinct().ToList();
        Assert.Single(ids);
        Assert.NotEqual(TestData.ChildId, ids[0]);
    }

    [Fact]
    public async Task MultipleDelegationsGetDistinctWorkflowGeneratedChildTaskIds()
    {
        var two = TestData.DelegateTurn with
        {
            Delegations = [TestData.DelegateTurn.Delegations[0], TestData.DelegateTurn.Delegations[0] with { CallId = "call_c" }],
        };
        var (result, _, tools) = await RunAsync([two, TestData.DelegateTurn, TestData.Final]);
        Assert.Equal(TaskStatus.Completed, result.Status);
        var ids = tools.Delegations.Select(d => d.Delegation.Request.TaskId).ToList();
        Assert.Equal(3, ids.Count);
        Assert.Equal(3, ids.Distinct().Count());
        Assert.DoesNotContain(TestData.ChildId, ids);
    }

    [Fact]
    public async Task CancellationReturnsCanceled()
    {
        var started = new TaskCompletionSource();
        var model = new BlockingModel(started);
        var tools = new RecordingTools();
        var queue = "q-" + Guid.NewGuid();
        var request = TestData.Request(Guid.NewGuid());
        using var worker = new TemporalWorker(_env.Client, new TemporalWorkerOptions(queue)
            .AddWorkflow<AgentRunWorkflow>()
            .AddAllActivities(model)
            .AddAllActivities(tools));
        await worker.ExecuteAsync(async () =>
        {
            var handle = await _env.Client.StartWorkflowAsync(
                (AgentRunWorkflow wf) => wf.RunAsync(request),
                new WorkflowOptions(request.TaskId.ToString(), queue));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await handle.CancelAsync();
            var result = await handle.GetResultAsync();
            Assert.Equal(TaskStatus.Canceled, result.Status);
        });
    }

    [Fact]
    public async Task BackendMapsTaskIdToWorkflowId()
    {
        var model = new RecordingModel([TestData.Final]);
        var tools = new RecordingTools();
        var backend = new TemporalTaskBackend(_env.Client, "specialist");
        var request = TestData.Request(Guid.NewGuid());
        using var worker = new TemporalWorker(_env.Client, new TemporalWorkerOptions(TaskQueues.For("specialist"))
            .AddWorkflow<AgentRunWorkflow>()
            .AddAllActivities(model)
            .AddAllActivities(tools));
        AgentTaskResult? got = null;
        await worker.ExecuteAsync(async () =>
        {
            await backend.SendAsync(request);
            await backend.SendAsync(request);
            for (var i = 0; i < 100; i++)
            {
                got = await backend.GetAsync(request.TaskId);
                if (got is not null && got.Status != TaskStatus.Running)
                {
                    break;
                }
                await Task.Delay(100);
            }
            var again = await backend.SendAsync(request);
            Assert.Equal(TaskStatus.Completed, again.Status);
        });
        Assert.NotNull(got);
        Assert.Equal(TaskStatus.Completed, got!.Status);
        Assert.Single(model.Inputs);
        var description = await _env.Client.GetWorkflowHandle($"agent:specialist:{request.TaskId}").DescribeAsync();
        Assert.Equal($"agent:specialist:{request.TaskId}", description.Id);
        Assert.Null(await backend.GetAsync(Guid.NewGuid()));
        Assert.Null(await backend.CancelAsync(Guid.NewGuid()));
    }
}

internal sealed class BlockingModel(TaskCompletionSource started)
{
    [Activity("InvokeModelActivity")]
    public async Task<ModelTurnResult> InvokeModelAsync(ModelActivityInput input)
    {
        started.TrySetResult();
        await Task.Delay(Timeout.Infinite, ActivityExecutionContext.Current.CancellationToken);
        return TestData.Final;
    }
}
