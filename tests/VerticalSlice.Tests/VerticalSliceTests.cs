extern alias ClusterMetaHost;
extern alias McpGatewayHost;
extern alias OrchestratorHost;
extern alias SpecialistHost;

using System.Text.Json;
using System.Text.Json.Nodes;
using AgentSdk.Contracts;
using AgentSdk.Model;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Temporalio.Client;
using Temporalio.Extensions.OpenTelemetry;
using Temporalio.Testing;
using TaskStatus = AgentSdk.Contracts.TaskStatus;

namespace VerticalSlice.Tests;

public class VerticalSliceTests
{
    private const string TraceId = "4bf92f3577b34da6a3ce929d0e0e4736";
    private const string Traceparent = "00-" + TraceId + "-00f067aa0ba902b7-01";

    [Fact]
    public async Task OrchestratorDelegatesToSpecialistWhichCallsBothMcpServersInOneTrace()
    {
        await using var temporal = await WorkflowEnvironment.StartLocalAsync(new WorkflowEnvironmentStartLocalOptions
        {
            DataConverter = AgentSdk.Temporal.TemporalDataConverter.Instance,
            SearchAttributes =
            [
                Temporalio.Common.SearchAttributeKey.CreateKeyword("AgentName"),
                Temporalio.Common.SearchAttributeKey.CreateKeyword("UserId"),
                Temporalio.Common.SearchAttributeKey.CreateKeyword("SessionId"),
                Temporalio.Common.SearchAttributeKey.CreateKeyword("ParentTaskId"),
                Temporalio.Common.SearchAttributeKey.CreateKeyword("SkillId"),
            ],
        });
        await using var upstream = await Upstream.StartAsync();
        var target = temporal.Client.Connection.Options.TargetHost!;

        var orchestratorModel = new ScriptedModel(messages =>
            Slice.HasToolResult(messages, "call_delegate")
                ? Slice.Final("orchestrated")
                : new ModelTurnResult
                {
                    Delegations =
                    [
                        new Delegation
                        {
                            CallId = "call_delegate",
                            Peer = "specialist",
                            Request = new AgentTaskRequest
                            {
                                TaskId = Guid.NewGuid(),
                                CallerAgent = "orchestrator",
                                SkillId = "inspect_and_fetch",
                                Input = Slice.Json("""{"task": "inspect"}"""),
                                Budget = new TaskBudget(1000, 6),
                                SessionId = "model-supplied",
                                UserId = "model-supplied",
                            },
                        },
                    ],
                    InputTokens = 3,
                    OutputTokens = 2,
                });

        var specialistModel = new ScriptedModel(messages =>
            !Slice.HasToolResult(messages, "call_meta")
                ? Slice.Tool("call_meta", "cluster-meta/get_cluster_info", "{}")
                : !Slice.HasToolResult(messages, "call_get")
                    ? Slice.Tool("call_get", "mcp-gateway/http_get", JsonSerializer.Serialize(new { url = upstream.Address + "ok" }))
                    : Slice.Final("specialist done"));

        await using var clusterMeta = new ServiceHost<ClusterMetaHost::Program>();
        var clusterMetaAddress = clusterMeta.StartAndGetAddress();

        var policyPath = Path.Combine(Path.GetTempPath(), $"tool-policy-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(policyPath, """{"agents":{"system:serviceaccount:specialist-dev:specialist":{"allow_tools":["mcp-gateway/http_get"],"require_approval":[]}}}""");
        var tokenPath = Path.Combine(Path.GetTempPath(), $"mcp-token-{Guid.NewGuid():N}");
        await File.WriteAllTextAsync(tokenPath, "specialist-projected-token");
        Environment.SetEnvironmentVariable("TOOL_POLICY_PATH", policyPath);
        await using var gateway = new ServiceHost<McpGatewayHost::Program>(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<McpGatewayHost::GatewaySecurityOptions>();
                services.AddSingleton(new McpGatewayHost::GatewaySecurityOptions { AllowInsecureLoopbackForTesting = true });
                services.RemoveAll<McpGatewayHost::McpGateway.Security.ITokenReviewer>();
                services.AddSingleton<McpGatewayHost::McpGateway.Security.ITokenReviewer>(new SliceTokenReviewer());
            }));
        var gatewayAddress = gateway.StartAndGetAddress();

        Environment.SetEnvironmentVariable("CLUSTER_NAME", "aks-eastus2-01");
        await using var specialist = new ServiceHost<SpecialistHost::Program>(builder =>
        {
            builder.UseSetting("TEMPORAL_ADDRESS", target);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IModelClient>();
                services.AddSingleton<IModelClient>(specialistModel);
            });
        });
        Environment.SetEnvironmentVariable("TEMPORAL_ADDRESS", target);
        Environment.SetEnvironmentVariable("CLUSTER_META_URL", clusterMetaAddress.ToString());
        Environment.SetEnvironmentVariable("MCP_GATEWAY_URL", gatewayAddress.ToString());
        Environment.SetEnvironmentVariable("MCP_TOKEN_PATH", tokenPath);
        var specialistAddress = specialist.StartAndGetAddress();

        Environment.SetEnvironmentVariable("SPECIALIST_URL", specialistAddress.ToString());
        await using var orchestrator = new ServiceHost<OrchestratorHost::Program>(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IModelClient>();
                services.AddSingleton<IModelClient>(orchestratorModel);
            }));
        var orchestratorAddress = orchestrator.StartAndGetAddress();
        Assert.NotEqual(orchestratorAddress, specialistAddress);

        using var client = new HttpClient { BaseAddress = orchestratorAddress };
        var first = await Slice.SendAsync(client, Request("session-a", "user-a", "turn one"), Traceparent);
        Assert.Equal(TaskStatus.Completed, first.Status);
        Assert.Equal("orchestrated", first.Output!.Value.GetProperty("text").GetString());

        var specialistRequests = specialist.Capture.Requests.Where(r => r.Path == "/a2a" && r.Body.Contains("tasks/send", StringComparison.Ordinal)).ToList();
        var childSend = Assert.Single(specialistRequests);
        var childParams = JsonDocument.Parse(childSend.Body).RootElement.GetProperty("params");
        Assert.False(childParams.TryGetProperty("session_id", out _));
        Assert.False(childParams.TryGetProperty("user_id", out _));
        Assert.Equal("orchestrator", childParams.GetProperty("caller_agent").GetString());

        var specialistTools = specialistModel.Calls.Last();
        var toolText = string.Join("\n", specialistTools.Select(m => m.GetRawText()));
        Assert.Contains("aks-eastus2-01", toolText);
        Assert.Contains("hello from upstream", toolText);

        foreach (var (name, capture, path) in new[]
        {
            ("orchestrator", orchestrator.Capture, "/a2a"),
            ("specialist", specialist.Capture, "/a2a"),
            ("cluster-meta", clusterMeta.Capture, "/mcp"),
            ("mcp-gateway", gateway.Capture, "/mcp"),
        })
        {
            var hits = capture.Requests.Where(r => r.Path == path).ToList();
            Assert.True(hits.Count > 0, $"{name} saw no {path} requests");
            Assert.All(hits, hit => Assert.Equal(TraceId, hit.TraceId));
        }
        Assert.Contains(upstream.Requests, r => r.Path == "/ok" && r.Traceparent?.Split('-')[1] == TraceId);

        var gatewayMcp = gateway.Capture.Requests.Where(r => r.Path == "/mcp").ToList();
        Assert.NotEmpty(gatewayMcp);
        Assert.All(gatewayMcp, r => Assert.Equal("Bearer specialist-projected-token", r.Authorization));
        var clusterMetaMcp = clusterMeta.Capture.Requests.Where(r => r.Path == "/mcp").ToList();
        Assert.NotEmpty(clusterMetaMcp);
        Assert.All(clusterMetaMcp, r => Assert.Null(r.Authorization));

        var second = await Slice.SendAsync(client, Request("session-a", "user-a", "turn two"), Traceparent);
        Assert.Equal(TaskStatus.Completed, second.Status);
        var turnTwo = orchestratorModel.Calls.Last();
        var history = string.Join("\n", turnTwo.Select(m => m.GetRawText()));
        Assert.Contains("turn one", history);
        Assert.Contains("orchestrated", history);
        Assert.Contains("turn two", history);

        var other = await Slice.SendAsync(client, Request("session-b", "user-a", "turn other"));
        Assert.Equal(TaskStatus.Completed, other.Status);
        Assert.DoesNotContain("turn one", string.Join("\n", orchestratorModel.Calls.Last().Select(m => m.GetRawText())));
    }

    private static AgentTaskRequest Request(string sessionId, string userId, string text) => new()
    {
        TaskId = Guid.NewGuid(),
        CallerAgent = "user",
        SkillId = "orchestrate",
        Input = JsonSerializer.SerializeToElement(new { text }),
        Budget = new TaskBudget(4000, 8),
        SessionId = sessionId,
        UserId = userId,
    };
}

internal sealed class SliceTokenReviewer : McpGatewayHost::McpGateway.Security.ITokenReviewer
{
    public Task<McpGatewayHost::McpGateway.Security.TokenReviewResult> ReviewAsync(string bearerToken, CancellationToken cancellationToken) =>
        Task.FromResult(bearerToken == "specialist-projected-token"
            ? new McpGatewayHost::McpGateway.Security.TokenReviewResult(
                McpGatewayHost::McpGateway.Security.CallerIdentity.TryParse("system:serviceaccount:specialist-dev:specialist"))
            : McpGatewayHost::McpGateway.Security.TokenReviewResult.Unauthenticated);
}
