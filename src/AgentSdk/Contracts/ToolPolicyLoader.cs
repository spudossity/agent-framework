using System.Text.Json;

namespace AgentSdk.Contracts;

public static class ToolPolicyLoader
{
    public static ToolPolicy LoadFromFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException("tool policy path is not set");
        }
        if (!File.Exists(path))
        {
            throw new InvalidOperationException($"tool policy file '{path}' does not exist");
        }
        ToolPolicy policy;
        try
        {
            policy = JsonSerializer.Deserialize<ToolPolicy>(File.ReadAllBytes(path), JsonDefaults.Options)
                ?? throw new InvalidOperationException($"tool policy file '{path}' is empty");
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"tool policy file '{path}' is malformed: {ex.Message}", ex);
        }
        foreach (var (agent, rules) in policy.Agents)
        {
            var missing = rules.RequireApproval.Where(tool => !rules.AllowTools.Contains(tool)).ToList();
            if (missing.Count > 0)
            {
                throw new InvalidOperationException(
                    $"tool policy file '{path}': agent '{agent}' requires approval for tools not in allow_tools: {string.Join(", ", missing)}");
            }
        }
        return policy;
    }
}
