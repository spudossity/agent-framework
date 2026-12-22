using AgentSdk.A2A;
using AgentSdk.Contracts;
using AgentSdk.Sessions;
using AgentSdk.Temporal;
using Temporalio.Activities;
using Temporalio.Client;
using Temporalio.Common;
using Temporalio.Testing;
using Temporalio.Worker;
using TaskStatus = AgentSdk.Contracts.TaskStatus;

namespace AgentSdk.Tests;

internal sealed class EmptySessions
{
    [Activity("LoadSessionActivity")]
    public static Task<SessionSnapshot> LoadSessionAsync(LoadSessionActivityInput input) =>
        Task.FromResult(new SessionSnapshot { Version = 0 });

    [Activity("AppendSessionActivity")]
    public static Task<SessionAppendResult> AppendSessionAsync(AppendSessionActivityInput input) =>
        Task.FromResult(new SessionAppendResult { NewVersion = 1, Deduplicated = false });
}

[Collection("temporal")]
public class WorkflowIdSearchAttributeTests(TemporalFixture fixture) : IClassFixture<TemporalFixture>
{
    private static readonly SearchAttributeKey<string> AgentNameKey = SearchAttributeKey.CreateKeyword("AgentName");
    private static readonly SearchAttributeKey<string> UserIdKey = SearchAttributeKey.CreateKeyword("UserId");
    private static readonly SearchAttributeKey<string> SessionIdKey = SearchAttributeKey.CreateKeyword("SessionId");
    private static readonly SearchAttributeKey<string> ParentTaskIdKey = SearchAttributeKey.CreateKeyword("ParentTaskId");
    private static readonly SearchAttributeKey<string> SkillIdKey = SearchAttributeKey.CreateKeyword("SkillId");

    private readonly WorkflowEnvironment _env = fixture.Env;

    private static TemporalWorker Worker<TModel, TTools>(ITemporalClient client, string agentName, TModel model, TTools tools) =>
        new(client, new TemporalWorkerOptions(TaskQueues.For(agentName))
            .AddWorkflow<AgentRunWorkflow>()
            .AddAllActivities(model)
            .AddAllActivities(tools)
            .AddAllActivities(new EmptySessions()));

    private static async Task<AgentTaskResult> WaitUntilAsync(TemporalTaskBackend backend, Guid taskId, Func<AgentTaskResult, bool> done)
    {
        AgentTaskResult? result = null;
        for (var i = 0; i < 200; i++)
        {
            result = await backend.GetAsync(taskId);
            if (result is not null && done(result))
            {
                return result;
            }
            await Task.Delay(50);
        }
        throw new TimeoutException($"task {taskId} did not reach the expected state; last status {result?.Status} {result?.Error?.Code} {result?.Error?.Message}");
    }

    private static async Task<Dictionary<string, string>> DescribeAttributesAsync(ITemporalClient client, string workflowId)
    {
        var description = await client.GetWorkflowHandle(workflowId).DescribeAsync();
        var values = new Dictionary<string, string>();
        foreach (var key in new[] { AgentNameKey, UserIdKey, SessionIdKey, ParentTaskIdKey, SkillIdKey })
        {
            if (description.TypedSearchAttributes.TryGetValue(key, out var value))
            {
                values[key.Name] = value;
            }
        }
        return values;
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void ConstructorRejectsBlankAgentName(string agentName)
    {
        Assert.Throws<ArgumentException>(() => new TemporalTaskBackend(null!, agentName));
    }

    [Fact]
    public void WorkflowIdForPrefixesAgentName()
    {
        var taskId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        Assert.Equal("agent:orchestrator:11111111-1111-1111-1111-111111111111", TemporalTaskBackend.WorkflowIdFor("orchestrator", taskId));
    }

    [Fact]
    public async Task StartAttachesAllSearchAttributesUnderPrefixedWorkflowId()
    {
        const string agent = "sa-full";
        var backend = new TemporalTaskBackend(_env.Client, agent);
        var parent = Guid.NewGuid();
        var request = TestData.Request(Guid.NewGuid()) with
        {
            UserId = "justin",
            SessionId = "sess-1",
            ParentTaskId = parent,
            SkillId = "answer",
        };
        using var worker = Worker(_env.Client, agent, new RecordingModel([TestData.Final]), new RecordingTools());
        await worker.ExecuteAsync(async () =>
        {
            await backend.SendAsync(request);
            await WaitUntilAsync(backend, request.TaskId, r => r.Status == TaskStatus.Completed);
        });

        var workflowId = $"agent:{agent}:{request.TaskId}";
        Assert.Equal(workflowId, (await _env.Client.GetWorkflowHandle(workflowId).DescribeAsync()).Id);
        await Assert.ThrowsAsync<Temporalio.Exceptions.RpcException>(() => _env.Client.GetWorkflowHandle(request.TaskId.ToString()).DescribeAsync());
        var attributes = await DescribeAttributesAsync(_env.Client, workflowId);
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["AgentName"] = agent,
                ["UserId"] = "justin",
                ["SessionId"] = "sess-1",
                ["ParentTaskId"] = parent.ToString(),
                ["SkillId"] = "answer",
            },
            attributes);
    }

    [Fact]
    public async Task StartOmitsNullAndBlankSearchAttributes()
    {
        const string agent = "sa-omit";
        var backend = new TemporalTaskBackend(_env.Client, agent);
        var request = TestData.Request(Guid.NewGuid()) with { UserId = null, SessionId = null, ParentTaskId = null, SkillId = " " };
        using var worker = Worker(_env.Client, agent, new RecordingModel([TestData.Final]), new RecordingTools());
        await worker.ExecuteAsync(async () =>
        {
            await backend.SendAsync(request);
            await WaitUntilAsync(backend, request.TaskId, r => r.Status == TaskStatus.Completed);
        });

        var attributes = await DescribeAttributesAsync(_env.Client, $"agent:{agent}:{request.TaskId}");
        Assert.Equal(new Dictionary<string, string> { ["AgentName"] = agent }, attributes);
    }

    [Fact]
    public async Task CancelAddressesPrefixedWorkflowId()
    {
        const string agent = "sa-cancel";
        var started = new TaskCompletionSource();
        var backend = new TemporalTaskBackend(_env.Client, agent);
        var request = TestData.Request(Guid.NewGuid());
        using var worker = Worker(_env.Client, agent, new BlockingModel(started), new RecordingTools());
        await worker.ExecuteAsync(async () =>
        {
            await backend.SendAsync(request);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(TaskStatus.Running, (await backend.GetAsync(request.TaskId))!.Status);
            await backend.CancelAsync(request.TaskId);
            var canceled = await WaitUntilAsync(backend, request.TaskId, r => r.Status == TaskStatus.Canceled);
            Assert.Equal(TaskStatus.Canceled, canceled.Status);
        });
        var description = await _env.Client.GetWorkflowHandle($"agent:{agent}:{request.TaskId}").DescribeAsync();
        Assert.Equal($"agent:{agent}:{request.TaskId}", description.Id);
    }

    [Fact]
    public async Task ApprovalSignalsReachWorkflowUnderPrefixedWorkflowId()
    {
        const string agent = "sa-approval";
        var backend = new TemporalTaskBackend(_env.Client, agent);
        var request = TestData.Request(Guid.NewGuid()) with { Budget = new TaskBudget(1000, 5, approvalTimeoutMs: 600_000) };
        var tools = new ApprovalTools();
        using var worker = Worker(_env.Client, agent, new RecordingModel([ApprovalWriteTurn, TestData.Final]), tools);
        await worker.ExecuteAsync(async () =>
        {
            await backend.SendAsync(request);
            await WaitUntilAsync(backend, request.TaskId, r => r.Status == TaskStatus.WaitingApproval);
            var handle = _env.Client.GetWorkflowHandle<AgentRunWorkflow, AgentTaskResult>(TemporalTaskBackend.WorkflowIdFor(agent, request.TaskId));
            await handle.SignalAsync(wf => wf.ApproveToolCallAsync("call_w", "justin"));
            var result = await WaitUntilAsync(backend, request.TaskId, r => r.Status == TaskStatus.Completed);
            Assert.Equal(TaskStatus.Completed, result.Status);
        });
        Assert.Equal([false, true], tools.ToolInputs.Select(i => i.Approved));
    }

    private static readonly ModelTurnResult ApprovalWriteTurn = new()
    {
        ToolCalls = [new ToolCall { CallId = "call_w", Tool = "search/write", Arguments = TestData.Json("""{"q": "x"}""") }],
        InputTokens = 10,
        OutputTokens = 5,
    };

    [Fact]
    public async Task LocalServerFiltersWorkflowsBySearchAttributes()
    {
        const string agent = "sa-list";
        await using var local = await WorkflowEnvironment.StartLocalAsync(new WorkflowEnvironmentStartLocalOptions
        {
            DataConverter = TemporalDataConverter.Instance,
            SearchAttributes = [AgentNameKey, UserIdKey, SessionIdKey, ParentTaskIdKey, SkillIdKey],
        });
        var backend = new TemporalTaskBackend(local.Client, agent);
        var parent = Guid.NewGuid();
        var mine = TestData.Request(Guid.NewGuid()) with { UserId = "justin", SessionId = "sess-a" };
        var child = TestData.Request(Guid.NewGuid()) with { UserId = "justin", SessionId = "sess-b", ParentTaskId = parent };
        var other = TestData.Request(Guid.NewGuid()) with { UserId = "someone", SessionId = "sess-a" };
        using var worker = Worker(local.Client, agent, new RecordingModel([TestData.Final]), new RecordingTools());
        await worker.ExecuteAsync(async () =>
        {
            foreach (var request in new[] { mine, child, other })
            {
                await backend.SendAsync(request);
                await WaitUntilAsync(backend, request.TaskId, r => r.Status == TaskStatus.Completed);
            }
        });

        Assert.Equal(
            new[] { $"agent:{agent}:{mine.TaskId}", $"agent:{agent}:{child.TaskId}" }.Order(),
            (await ListIdsAsync(local.Client, "UserId = \"justin\"", 2)).Order());
        Assert.Equal([$"agent:{agent}:{child.TaskId}"], await ListIdsAsync(local.Client, $"SessionId = \"sess-b\" AND AgentName = \"{agent}\"", 1));
        Assert.Equal([$"agent:{agent}:{child.TaskId}"], await ListIdsAsync(local.Client, $"ParentTaskId = \"{parent}\"", 1));
        Assert.Equal(3, (await ListIdsAsync(local.Client, "SkillId = \"answer\"", 3)).Count);
    }

    private static async Task<List<string>> ListIdsAsync(ITemporalClient client, string query, int expected)
    {
        var ids = new List<string>();
        for (var i = 0; i < 50 && ids.Count != expected; i++)
        {
            ids.Clear();
            await foreach (var execution in client.ListWorkflowsAsync(query))
            {
                ids.Add(execution.Id);
            }
            await Task.Delay(100);
        }
        return ids;
    }
}
