using System.Text.Json;
using AgentSdk.Contracts;
using AgentSdk.Model;
using TaskStatus = AgentSdk.Contracts.TaskStatus;

namespace AgentSdk.Tests;

public class ContractsTests
{
    [Fact]
    public void SerializesSnakeCaseAndEnums()
    {
        var json = JsonDefaults.Serialize(TestData.Status(TestData.TaskId, TaskStatus.WaitingApproval));
        Assert.Contains("\"task_id\"", json);
        Assert.Contains("\"waiting_approval\"", json);
        Assert.Contains("\"status\":\"waiting_approval\"", json.Replace(" ", ""));
    }

    [Fact]
    public void RejectsUnknownFields()
    {
        var json = $$"""{"task_id": "{{TestData.TaskId}}", "caller_agent": "a", "skill_id": "s", "budget": {"max_tokens": 1, "max_turns": 1}, "agent_url": "http://evil"}""";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<AgentTaskRequest>(json, JsonDefaults.Options));
    }

    [Theory]
    [InlineData(0, 1, null)]
    [InlineData(1, 0, null)]
    [InlineData(1, 1, 0)]
    public void BudgetRejectsNonPositiveValues(int tokens, int turns, int? deadline) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new TaskBudget(tokens, turns, deadline));

    [Fact]
    public void UsageRejectsNegativeAndAccumulates()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TaskUsage(inputTokens: -1));
        var usage = new TaskUsage().AddModelTurn(3, 4).AddToolCall();
        Assert.Equal(7, usage.TotalTokens);
        Assert.Equal(1, usage.ToolCalls);
    }

    [Fact]
    public void ToolPolicyIsDefaultDeny()
    {
        Assert.True(TestData.Policy.IsAllowed("orchestrator", "search/query"));
        Assert.False(TestData.Policy.IsAllowed("orchestrator", "search/delete"));
        Assert.False(TestData.Policy.IsAllowed("stranger", "search/query"));
        Assert.True(TestData.Policy.RequiresApproval("orchestrator", "search/write"));
        Assert.False(TestData.Policy.RequiresApproval("stranger", "search/write"));
    }

    [Fact]
    public void ModelTurnIsFinalWithoutCalls()
    {
        Assert.True(TestData.Final.IsFinal);
        Assert.False(TestData.ToolTurn.IsFinal);
        Assert.False(TestData.DelegateTurn.IsFinal);
    }

    [Fact]
    public void SecretStringIsRedactedAndNotSerializable()
    {
        var secret = new SecretString("hunter2");
        Assert.Equal("[REDACTED]", secret.ToString());
        Assert.DoesNotContain("hunter2", TestData.Config.ToString());
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(secret));
        Assert.Equal("hunter2", secret.Reveal());
    }

    [Fact]
    public void ModelConfigReadsEnvironment()
    {
        var config = ModelConfig.FromEnvironment(new Dictionary<string, string?>
        {
            ["FOUNDRY_ENDPOINT"] = "https://f",
            ["FOUNDRY_API_KEY"] = "k",
            ["MODEL_ALIAS_FAST"] = "a",
            ["MODEL_ALIAS_CHEAP"] = "c",
        });
        Assert.Equal(new Dictionary<ModelAlias, string> { [ModelAlias.Fast] = "a", [ModelAlias.Cheap] = "c" }, config.Deployments);
        Assert.Equal(AuthMode.ApiKey, config.AuthMode);
    }
}
