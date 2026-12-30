using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentSdk.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Temporalio.Testing;

namespace DependencySteward.Tests;

[Collection("steward-host")]
public class HostTests
{
    private static async Task<AgentTaskResult> SendAsync(HttpClient client, string skill, string input)
    {
        var taskId = Guid.NewGuid();
        var request = new AgentTaskRequest
        {
            TaskId = taskId,
            CallerAgent = "orchestrator",
            SkillId = skill,
            Input = JsonDocument.Parse(input).RootElement.Clone(),
            Budget = new TaskBudget(1000, 4),
        };
        var body = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tasks/send", ["params"] = JsonNode.Parse(JsonDefaults.Serialize(request)) };
        for (var i = 0; i < 300; i++)
        {
            using var response = await client.PostAsync("/a2a", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
            var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            Assert.False(root.TryGetProperty("error", out _), root.GetRawText());
            var result = JsonDefaults.Deserialize<AgentTaskResult>(root.GetProperty("result"));
            if (result.IsTerminal)
            {
                return result;
            }
            body["method"] = "tasks/get";
            body["params"] = new JsonObject { ["task_id"] = taskId.ToString() };
            await Task.Delay(100);
        }
        throw new TimeoutException("task did not finish");
    }

    [Fact]
    public async Task CardListsBothSkillsAndA2ARunsTriageIdempotentlyOverMcp()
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
        var gateway = new FakeGateway();
        var pull = new FakePull("spudossity/agent-framework", 7, "aaaa1111");
        pull.Files.Add(new PullFile("src/App/App.csproj", "modified", 1, 1, "-    <PackageReference Include=\"Serilog\" Version=\"4.0.0\" />\n+    <PackageReference Include=\"Serilog\" Version=\"4.0.1\" />\n", false));
        gateway.Pulls.Add(pull);
        gateway.Files["mirror/images.yaml"] = "images:\n  - source: quay.io/argoproj/argocd:v3.6.7\n    target: mirror/quay.io/argoproj/argocd:v3.6.7\n";
        await using var mcp = await FakeGatewayHost.StartAsync(gateway);

        var tokenPath = Path.Combine(Path.GetTempPath(), $"steward-token-{Guid.NewGuid():N}");
        await File.WriteAllTextAsync(tokenPath, "steward-projected-token");
        Environment.SetEnvironmentVariable("TEMPORAL_ADDRESS", temporal.Client.Connection.Options.TargetHost);
        Environment.SetEnvironmentVariable("MCP_GATEWAY_URL", mcp.Address.ToString());
        Environment.SetEnvironmentVariable("MCP_TOKEN_PATH", tokenPath);

        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(StewardTestHost.RemoveSchedule));
        using var client = factory.CreateClient();

        var card = JsonDocument.Parse(await client.GetStringAsync("/.well-known/agent-card.json")).RootElement;
        Assert.Equal("dependency-steward", card.GetProperty("name").GetString());
        Assert.Equal("agent.dependency-steward", card.GetProperty("extensions").GetProperty("task_queue").GetString());
        var skills = card.GetProperty("skills").EnumerateArray().Select(s => s.GetProperty("id").GetString()).ToList();
        Assert.Equal(["triage_renovate_prs", "check_acr_mirrors"], skills);

        var first = await SendAsync(client, "triage_renovate_prs", "{}");
        Assert.True(first.Status == AgentSdk.Contracts.TaskStatus.Completed, JsonDefaults.Serialize(first));
        Assert.Equal(1, first.Output!.Value.GetProperty("notes").GetArrayLength());
        Assert.Single(gateway.Posted);
        Assert.StartsWith("<!-- dependency-steward:v1 head=aaaa1111 -->", gateway.Posted[0].Body, StringComparison.Ordinal);

        var second = await SendAsync(client, "triage_renovate_prs", "{}");
        Assert.Equal(AgentSdk.Contracts.TaskStatus.Completed, second.Status);
        Assert.Equal(0, second.Output!.Value.GetProperty("notes").GetArrayLength());
        Assert.Equal("already_noted", second.Output!.Value.GetProperty("skipped")[0].GetProperty("reason").GetString());
        Assert.Single(gateway.Posted);

        var mirrors = await SendAsync(client, "check_acr_mirrors", "{}");
        Assert.Equal(AgentSdk.Contracts.TaskStatus.Completed, mirrors.Status);
        Assert.True(mirrors.Output!.Value.GetProperty("mirrors")[0].GetProperty("in_sync").GetBoolean());

        gateway.Files["mirror/images.yaml"] = "images:\n  - source: quay.io/argoproj/argocd:v3.6.7\n";
        var incomplete = await SendAsync(client, "check_acr_mirrors", "{}");
        Assert.Equal(AgentSdk.Contracts.TaskStatus.Failed, incomplete.Status);
        Assert.Contains("entry 1 (quay.io/argoproj/argocd:v3.6.7) is missing target", incomplete.Error!.Message, StringComparison.Ordinal);

        gateway.Files["mirror/images.yaml"] = ":::not valid yaml[[[\n";
        var malformed = await SendAsync(client, "check_acr_mirrors", "{}");
        Assert.Equal(AgentSdk.Contracts.TaskStatus.Failed, malformed.Status);
        Assert.Contains("mirror/images.yaml is malformed at line 1", malformed.Error!.Message, StringComparison.Ordinal);

        var unknown = await SendAsync(client, "merge_everything", "{}");
        Assert.Equal(AgentSdk.Contracts.TaskStatus.Failed, unknown.Status);
        Assert.Equal("UnknownSkillException", unknown.Error!.Code);
    }
}
