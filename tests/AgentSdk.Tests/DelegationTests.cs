using System.Net;
using System.Text.Json;
using AgentSdk.A2A;
using AgentSdk.Contracts;
using AgentSdk.Mcp;
using AgentSdk.Model;
using AgentSdk.Temporal;
using Temporalio.Activities;
using Temporalio.Api.Enums.V1;
using Temporalio.Client;
using Temporalio.Testing;
using Temporalio.Worker;
using TaskStatus = AgentSdk.Contracts.TaskStatus;

namespace AgentSdk.Tests;

internal sealed class FakeA2A(IReadOnlyList<TaskStatus> statuses) : IA2AClient
{
    private readonly List<TaskStatus> _statuses = [.. statuses];

    public List<(Uri Url, AgentTaskRequest Request)> Sent { get; } = [];
    public List<Guid> Canceled { get; } = [];
    public int Gets { get; private set; }

    public Task<AgentTaskResult> SendTaskAsync(Uri agentUrl, AgentTaskRequest request, CancellationToken cancellationToken = default)
    {
        Sent.Add((agentUrl, request));
        return Task.FromResult(Next(request.TaskId));
    }

    public Task<AgentTaskResult> GetTaskAsync(Uri agentUrl, Guid taskId, CancellationToken cancellationToken = default)
    {
        Gets++;
        return Task.FromResult(Next(taskId));
    }

    public Task<AgentTaskResult> CancelTaskAsync(Uri agentUrl, Guid taskId, CancellationToken cancellationToken = default)
    {
        Canceled.Add(taskId);
        return Task.FromResult(TestData.Status(taskId, TaskStatus.Canceled));
    }

    private AgentTaskResult Next(Guid taskId)
    {
        var status = _statuses[0];
        if (_statuses.Count > 1)
        {
            _statuses.RemoveAt(0);
        }
        return TestData.Status(taskId, status);
    }
}

internal sealed class UnusedModel : IModelClient
{
    public Task<ModelTurnResult> CompleteAsync(ModelAlias modelAlias, IReadOnlyList<JsonElement> messages, IReadOnlyList<JsonElement>? tools = null, string? agentName = null, int? maxCompletionTokens = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}

internal sealed class UnusedMcp : IMcpToolClient
{
    public Task<ToolResult> CallToolAsync(string tool, JsonElement arguments, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}

public class DelegationTests
{
    private static AgentActivities Activities(FakeA2A a2a, ToolPolicy? policy = null) =>
        new(new UnusedModel(), new UnusedMcp(), a2a, "orchestrator", policy ?? TestData.Policy,
            new StaticPeerResolver(new Dictionary<string, Uri> { ["specialist"] = new Uri(TestData.PeerUrl) }), TimeSpan.Zero);

    private static DelegateActivityInput Input(string peer = "specialist", int remainingTokens = 100, int remainingTurns = 3, int? childDeadline = null, int? parentDeadline = null)
    {
        var child = JsonDefaults.Deserialize<AgentTaskRequest>(TestData.Json(TestData.ChildRequest()));
        if (childDeadline is not null)
        {
            child = child with { Budget = new TaskBudget(child.Budget.MaxTokens, child.Budget.MaxTurns, childDeadline) };
        }
        return new DelegateActivityInput(
            new Delegation { CallId = "call_b", Peer = peer, Request = child },
            TestData.TaskId,
            "orchestrator",
            remainingTokens,
            remainingTurns,
            parentDeadline);
    }

    [Theory]
    [InlineData(TaskStatus.Completed)]
    [InlineData(TaskStatus.Failed)]
    [InlineData(TaskStatus.Canceled)]
    public async Task PollsUntilTerminalAndHeartbeats(TaskStatus terminal)
    {
        var a2a = new FakeA2A([TaskStatus.Running, TaskStatus.Running, TaskStatus.WaitingApproval, terminal]);
        var beats = new List<object?>();
        var env = new ActivityEnvironment { Heartbeater = details => beats.Add(details.FirstOrDefault()) };
        var result = await env.RunAsync(() => Activities(a2a).DelegateAgentAsync(Input()));
        Assert.Equal(terminal, result.Status);
        Assert.Equal(3, a2a.Gets);
        Assert.Equal(["Running", "Running", "WaitingApproval"], beats.Select(b => b?.ToString()));
        Assert.Equal(TestData.PeerUrl, a2a.Sent[0].Url.GetLeftPart(UriPartial.Authority));
    }

    [Fact]
    public async Task ClampsChildBudgetAndOverridesParentAndCaller()
    {
        var a2a = new FakeA2A([TaskStatus.Completed]);
        await new ActivityEnvironment().RunAsync(() => Activities(a2a).DelegateAgentAsync(Input(remainingTokens: 40, remainingTurns: 2, childDeadline: 9000, parentDeadline: 3000)));
        var sent = a2a.Sent[0].Request;
        Assert.Equal(40, sent.Budget.MaxTokens);
        Assert.Equal(2, sent.Budget.MaxTurns);
        Assert.Equal(3000, sent.Budget.DeadlineMs);
        Assert.Equal(TestData.TaskId, sent.ParentTaskId);
        Assert.Equal("orchestrator", sent.CallerAgent);

        a2a = new FakeA2A([TaskStatus.Completed]);
        await new ActivityEnvironment().RunAsync(() => Activities(a2a).DelegateAgentAsync(Input(remainingTokens: 9000, remainingTurns: 90)));
        Assert.Equal(5000, a2a.Sent[0].Request.Budget.MaxTokens);
        Assert.Equal(50, a2a.Sent[0].Request.Budget.MaxTurns);
    }

    [Theory]
    [InlineData(0, 3)]
    [InlineData(100, 0)]
    public async Task FailsClosedWhenParentBudgetExhausted(int tokens, int turns)
    {
        var a2a = new FakeA2A([TaskStatus.Completed]);
        var error = await Assert.ThrowsAsync<Temporalio.Exceptions.ApplicationFailureException>(() =>
            new ActivityEnvironment().RunAsync(() => Activities(a2a).DelegateAgentAsync(Input(remainingTokens: tokens, remainingTurns: turns))));
        Assert.Contains("budget exhausted", error.Message);
        Assert.Empty(a2a.Sent);
    }

    [Fact]
    public async Task UnknownPeerRejectedWithoutNetwork()
    {
        var a2a = new FakeA2A([TaskStatus.Completed]);
        await Assert.ThrowsAsync<UnknownPeerException>(() =>
            new ActivityEnvironment().RunAsync(() => Activities(a2a).DelegateAgentAsync(Input(peer: "http://evil"))));
        Assert.Empty(a2a.Sent);
    }

    [Fact]
    public async Task PolicyIsCheckedBeforePeerLookup()
    {
        var a2a = new FakeA2A([TaskStatus.Completed]);
        var policy = new ToolPolicy { Agents = new Dictionary<string, AgentToolRules> { ["orchestrator"] = new() { AllowTools = ["search/query"] } } };
        await Assert.ThrowsAsync<ToolNotAllowedException>(() =>
            new ActivityEnvironment().RunAsync(() => Activities(a2a, policy).DelegateAgentAsync(Input(peer: "http://evil"))));
        Assert.Empty(a2a.Sent);
    }

    [Fact]
    public async Task ApprovalRequiredBlocksDelegation()
    {
        var a2a = new FakeA2A([TaskStatus.Completed]);
        var policy = new ToolPolicy
        {
            Agents = new Dictionary<string, AgentToolRules>
            {
                ["orchestrator"] = new() { AllowTools = ["delegate_agent"], RequireApproval = ["delegate_agent"] },
            },
        };
        await Assert.ThrowsAsync<ToolApprovalRequiredException>(() =>
            new ActivityEnvironment().RunAsync(() => Activities(a2a, policy).DelegateAgentAsync(Input())));
        Assert.Empty(a2a.Sent);
    }

    [Fact]
    public async Task CancellationCancelsChild()
    {
        var a2a = new FakeA2A([TaskStatus.Running]);
        var env = new ActivityEnvironment();
        var run = env.RunAsync(() => Activities(a2a).DelegateAgentAsync(Input()));
        await Task.Delay(50);
        env.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal([TestData.ChildId], a2a.Canceled);
    }

    [Fact]
    public void NonRetryableErrorTypesMatchExceptionNames()
    {
        var types = AgentRunWorkflow.Retry.NonRetryableErrorTypes!;
        Assert.Contains(nameof(ToolApprovalRequiredException), types);
        Assert.Contains(nameof(UnknownPeerException), types);
        Assert.Contains(nameof(ModelNonRetryableException), types);
        Assert.Contains(nameof(DelegationBudgetExhaustedException), types);
        Assert.Equal(3, AgentRunWorkflow.Retry.MaximumAttempts);
    }
}

public class RetryTests(TemporalFixture fixture) : IClassFixture<TemporalFixture>
{
    private async Task<(AgentTaskResult Result, int Calls)> RunWithStatusesAsync(IReadOnlyList<int> statuses)
    {
        var calls = 0;
        var handler = new StubHandler(_ =>
        {
            var status = statuses[Math.Min(calls, statuses.Count - 1)];
            calls++;
            return status == 200
                ? Http.JsonResponse("""{"choices":[{"message":{"role":"assistant","content":"done"}}],"usage":{"prompt_tokens":3,"completion_tokens":2}}""")
                : Http.JsonResponse("""{"error":"boom"}""", (HttpStatusCode)status);
        });
        var http = Http.Client(handler);
        var config = new ModelConfig
        {
            Endpoint = "https://foundry.example/v1",
            ApiKey = new SecretString("secret"),
            Deployments = new Dictionary<ModelAlias, string> { [ModelAlias.Fast] = "gpt-fast" },
        };
        await using var mcp = new McpToolClient(new Dictionary<string, Uri>(), TestData.Policy, "orchestrator", http);
        var activities = new AgentActivities(new FoundryModelClient(config, http), mcp, new A2AClient(http), "orchestrator", TestData.Policy);
        var request = TestData.Request(Guid.NewGuid());
        var queue = "q-" + Guid.NewGuid();
        using var worker = new TemporalWorker(fixture.Env.Client, new TemporalWorkerOptions(queue)
            .AddWorkflow<AgentRunWorkflow>()
            .AddAllActivities(activities));
        var result = await worker.ExecuteAsync(() => fixture.Env.Client.ExecuteWorkflowAsync(
            (AgentRunWorkflow wf) => wf.RunAsync(request),
            new WorkflowOptions(request.TaskId.ToString(), queue)));
        return (result, calls);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    public async Task NonRetryableModelErrorsFailOnFirstAttempt(int status)
    {
        var (result, calls) = await RunWithStatusesAsync([status]);
        Assert.Equal(1, calls);
        Assert.Equal(TaskStatus.Failed, result.Status);
        Assert.Equal("activity_failed", result.Error!.Code);
    }

    [Theory]
    [InlineData(408)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(503)]
    public async Task RetryableModelErrorsRetryAndSucceed(int status)
    {
        var (result, calls) = await RunWithStatusesAsync([status, 200]);
        Assert.Equal(2, calls);
        Assert.Equal(TaskStatus.Completed, result.Status);
    }

    [Fact]
    public async Task RetryableModelErrorGivesUpAfterMaxAttempts()
    {
        var (result, calls) = await RunWithStatusesAsync([503]);
        Assert.Equal(3, calls);
        Assert.Equal(TaskStatus.Failed, result.Status);
    }
}
