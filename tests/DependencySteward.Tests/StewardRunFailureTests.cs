using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentSdk.A2A;
using AgentSdk.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Temporalio.Client;
using Temporalio.Testing;

namespace DependencySteward.Tests;

[Collection("steward-host")]
public class StewardRunFailureTests
{
    private const string ValidMirrors = "images:\n  - source: quay.io/argoproj/argocd:v3.6.7\n    target: mirror/quay.io/argoproj/argocd:v3.6.7\n";

    private static async Task<(AgentTaskResult Result, Guid TaskId)> SendAsync(HttpClient client, string skill)
    {
        var taskId = Guid.NewGuid();
        var request = new AgentTaskRequest
        {
            TaskId = taskId,
            CallerAgent = "orchestrator",
            SkillId = skill,
            Input = JsonDocument.Parse("{}").RootElement.Clone(),
            Budget = new TaskBudget(1000, 4),
        };
        var body = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tasks/send", ["params"] = JsonNode.Parse(JsonDefaults.Serialize(request)) };
        for (var i = 0; i < 600; i++)
        {
            using var response = await client.PostAsync("/a2a", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
            var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            Assert.False(root.TryGetProperty("error", out _), root.GetRawText());
            var result = JsonDefaults.Deserialize<AgentTaskResult>(root.GetProperty("result"));
            if (result.IsTerminal)
            {
                return (result, taskId);
            }
            body["method"] = "tasks/get";
            body["params"] = new JsonObject { ["task_id"] = taskId.ToString() };
            await Task.Delay(100);
        }
        throw new TimeoutException("task did not finish");
    }

    private static int FileReads(FakeGateway gateway) =>
        gateway.ToolsCalled.Count(t => t == "mcp-gateway/github_get_file");

    private static Task<WorkflowState> StateAsync(WorkflowEnvironment temporal, Guid taskId) =>
        temporal.Client
            .GetWorkflowHandle<StewardRunWorkflow, AgentTaskResult>(TemporalTaskBackend.WorkflowIdFor("dependency-steward", taskId))
            .QueryAsync(wf => wf.GetState());

    private static async Task RunAsync(FakeGateway gateway, Func<HttpClient, WorkflowEnvironment, Task> test)
    {
        await using var temporal = await WorkflowEnvironment.StartLocalAsync(new WorkflowEnvironmentStartLocalOptions
        {
            SearchAttributes =
            [
                Temporalio.Common.SearchAttributeKey.CreateKeyword("AgentName"),
                Temporalio.Common.SearchAttributeKey.CreateKeyword("UserId"),
                Temporalio.Common.SearchAttributeKey.CreateKeyword("SessionId"),
                Temporalio.Common.SearchAttributeKey.CreateKeyword("ParentTaskId"),
                Temporalio.Common.SearchAttributeKey.CreateKeyword("SkillId"),
            ],
        });
        await using var mcp = await FakeGatewayHost.StartAsync(gateway);
        var tokenPath = Path.Combine(Path.GetTempPath(), $"steward-token-{Guid.NewGuid():N}");
        await File.WriteAllTextAsync(tokenPath, "steward-projected-token");
        Environment.SetEnvironmentVariable("TEMPORAL_ADDRESS", temporal.Client.Connection.Options.TargetHost);
        Environment.SetEnvironmentVariable("MCP_GATEWAY_URL", mcp.Address.ToString());
        Environment.SetEnvironmentVariable("MCP_TOKEN_PATH", tokenPath);

        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(StewardTestHost.RemoveSchedule));
        using var client = factory.CreateClient();
        await test(client, temporal);
    }

    [Fact]
    public async Task MalformedMirrorConfigFailsOnFirstAttemptAndMarksRunFailed()
    {
        var gateway = new FakeGateway();
        gateway.Files["mirror/images.yaml"] = ":::not valid yaml[[[\n";
        await RunAsync(gateway, async (client, temporal) =>
        {
            var (result, taskId) = await SendAsync(client, "check_acr_mirrors");

            Assert.Equal(AgentSdk.Contracts.TaskStatus.Failed, result.Status);
            Assert.Equal("MirrorConfigException", result.Error!.Code);
            Assert.Equal(1, FileReads(gateway));
            Assert.Equal(AgentSdk.Contracts.TaskStatus.Failed, (await StateAsync(temporal, taskId)).Status);
        });
    }

    [Fact]
    public async Task ApplicationFailureMarksRunFailed()
    {
        var gateway = new FakeGateway();
        await RunAsync(gateway, async (client, temporal) =>
        {
            var (result, taskId) = await SendAsync(client, "merge_everything");

            Assert.Equal(AgentSdk.Contracts.TaskStatus.Failed, result.Status);
            Assert.Equal("UnknownSkillException", result.Error!.Code);
            Assert.Equal(AgentSdk.Contracts.TaskStatus.Failed, (await StateAsync(temporal, taskId)).Status);
        });
    }

    [Fact]
    public async Task TransientGatewayErrorRetriesAndSucceeds()
    {
        var gateway = new FakeGateway { FileFailures = 1 };
        gateway.Files["mirror/images.yaml"] = ValidMirrors.Replace("\\n", "\n", StringComparison.Ordinal);
        await RunAsync(gateway, async (client, temporal) =>
        {
            var (result, taskId) = await SendAsync(client, "check_acr_mirrors");

            Assert.True(result.Status == AgentSdk.Contracts.TaskStatus.Completed, JsonDefaults.Serialize(result));
            Assert.Equal(2, FileReads(gateway));
            Assert.Equal(AgentSdk.Contracts.TaskStatus.Completed, (await StateAsync(temporal, taskId)).Status);
        });
    }
}

[CollectionDefinition("steward-host")]
public class StewardHostGroup;
