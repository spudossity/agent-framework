using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using AgentSdk.A2A;
using AgentSdk.Contracts;
using AgentSdk.Model;
using TaskStatus = AgentSdk.Contracts.TaskStatus;

namespace AgentSdk.Tests;

internal static class TestData
{
    public static readonly Guid TaskId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    public static readonly Guid ChildId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    public const string PeerUrl = "http://specialist.specialist-dev.svc:8080";

    public static readonly AgentCard Card = new()
    {
        Name = "specialist",
        Url = PeerUrl,
        Version = "0.1.0",
        Extensions = new AgentExtensions { TaskQueue = "agent.specialist" },
    };

    public static readonly ToolPolicy Policy = new()
    {
        Agents = new Dictionary<string, AgentToolRules>
        {
            ["orchestrator"] = new()
            {
                AllowTools = ["search/query", "search/write", "delegate_agent"],
                RequireApproval = ["search/write"],
            },
        },
    };

    public static readonly ModelConfig Config = new()
    {
        Endpoint = "https://foundry.example/openai/v1/",
        ApiKey = new SecretString("secret"),
        Deployments = new Dictionary<ModelAlias, string>
        {
            [ModelAlias.Fast] = "gpt-fast",
            [ModelAlias.Reasoning] = "gpt-reason",
            [ModelAlias.Cheap] = "gpt-mini",
        },
    };

    public static AgentTaskRequest Request(Guid? taskId = null, int maxTurns = 5, int maxTokens = 1000, int? deadlineMs = null) => new()
    {
        TaskId = taskId ?? TaskId,
        CallerAgent = "orchestrator",
        SkillId = "answer",
        Input = Json("""{"q": "hello"}"""),
        Budget = new TaskBudget(maxTokens, maxTurns, deadlineMs),
    };

    public static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    public static string ChildRequest(int maxTokens = 5000, int maxTurns = 50) =>
        $$$"""{"task_id": "{{{ChildId}}}", "caller_agent": "orchestrator", "skill_id": "answer", "input": {"q": "sub"}, "budget": {"max_tokens": {{{maxTokens}}}, "max_turns": {{{maxTurns}}}}}""";

    public static object RawCall(string callId, string name, string arguments) => new
    {
        id = callId,
        type = "function",
        function = new { name, arguments },
    };

    public static string Completion(string? text = "hi", IEnumerable<object>? toolCalls = null)
    {
        var message = new Dictionary<string, object?> { ["role"] = "assistant", ["content"] = text };
        if (toolCalls is not null)
        {
            message["tool_calls"] = toolCalls.ToList();
        }
        return JsonSerializer.Serialize(new
        {
            choices = new[] { new { message } },
            usage = new { prompt_tokens = 12, completion_tokens = 7 },
        });
    }

    public static ModelTurnResult Final { get; } = new()
    {
        Text = "done",
        Output = Json("""{"text": "done"}"""),
        InputTokens = 10,
        OutputTokens = 5,
    };

    public static ModelTurnResult ToolTurn { get; } = new()
    {
        ToolCalls = [new ToolCall { CallId = "call_a", Tool = "search/query", Arguments = Json("""{"q": "x"}""") }],
        InputTokens = 10,
        OutputTokens = 5,
    };

    public static ModelTurnResult DelegateTurn { get; } = new()
    {
        Delegations =
        [
            new Delegation
            {
                CallId = "call_b",
                Peer = "specialist",
                Request = JsonDefaults.Deserialize<AgentTaskRequest>(Json(ChildRequest())),
            },
        ],
        InputTokens = 10,
        OutputTokens = 5,
    };

    public static AgentTaskResult Status(Guid taskId, TaskStatus status) => new() { TaskId = taskId, Status = status };
}

internal sealed class StubHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _respond;

    public StubHandler(Func<HttpRequestMessage, string, HttpResponseMessage> respond) => _respond = respond;

    public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        : this((request, _) => respond(request))
    {
    }

    public List<(HttpRequestMessage Request, string Body)> Seen { get; } = [];

    public int Calls => Seen.Count;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        Seen.Add((request, body));
        return _respond(request, body);
    }
}

internal static class Http
{
    public static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpClient Client(HttpMessageHandler handler) => new(handler, disposeHandler: false);
}

internal sealed class SpanCapture : IDisposable
{
    private readonly ActivityListener _listener;

    public SpanCapture()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == Observability.Telemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = span => Spans.Add(span),
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public List<Activity> Spans { get; } = [];

    public void Dispose() => _listener.Dispose();
}

internal sealed class FakeBackend : ITaskBackend
{
    public Dictionary<Guid, AgentTaskResult> Tasks { get; } = [];
    public int Starts { get; private set; }
    public bool Ready { get; set; } = true;

    public Task<AgentTaskResult> SendAsync(AgentTaskRequest request, CancellationToken cancellationToken = default)
    {
        if (!Tasks.TryGetValue(request.TaskId, out _))
        {
            Starts++;
            Tasks[request.TaskId] = AgentTaskResult.Running(request.TaskId);
        }
        return Task.FromResult(Tasks[request.TaskId]);
    }

    public Task<AgentTaskResult?> GetAsync(Guid taskId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Tasks.GetValueOrDefault(taskId));

    public Task<AgentTaskResult?> CancelAsync(Guid taskId, CancellationToken cancellationToken = default)
    {
        if (!Tasks.TryGetValue(taskId, out var current))
        {
            return Task.FromResult<AgentTaskResult?>(null);
        }
        if (current.Status == TaskStatus.Running)
        {
            current = new AgentTaskResult
            {
                TaskId = taskId,
                Status = TaskStatus.Canceled,
                Error = new TaskError("canceled", "task canceled"),
            };
            Tasks[taskId] = current;
        }
        return Task.FromResult<AgentTaskResult?>(current);
    }

    public Task<bool> ReadyAsync(CancellationToken cancellationToken = default) => Task.FromResult(Ready);
}
