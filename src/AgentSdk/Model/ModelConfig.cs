using AgentSdk.Contracts;

namespace AgentSdk.Model;

public enum AuthMode
{
    ApiKey,
    Bearer,
}

public sealed record ModelConfig
{
    public required string Endpoint { get; init; }
    public required SecretString ApiKey { get; init; }
    public IReadOnlyDictionary<ModelAlias, string> Deployments { get; init; } = new Dictionary<ModelAlias, string>();
    public AuthMode AuthMode { get; init; } = AuthMode.ApiKey;
    public string? ApiVersion { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(60);

    public static ModelConfig FromEnvironment(IReadOnlyDictionary<string, string?>? env = null)
    {
        string? Get(string name) => env is null ? Environment.GetEnvironmentVariable(name) : env.GetValueOrDefault(name);

        var deployments = new Dictionary<ModelAlias, string>();
        foreach (var (alias, variable) in new[]
        {
            (ModelAlias.Fast, "MODEL_ALIAS_FAST"),
            (ModelAlias.Reasoning, "MODEL_ALIAS_REASONING"),
            (ModelAlias.Cheap, "MODEL_ALIAS_CHEAP"),
        })
        {
            if (Get(variable) is { } deployment)
            {
                deployments[alias] = deployment;
            }
        }

        return new ModelConfig
        {
            Endpoint = Get("FOUNDRY_ENDPOINT") ?? throw new InvalidOperationException("FOUNDRY_ENDPOINT is not set"),
            ApiKey = new SecretString(Get("FOUNDRY_API_KEY") ?? throw new InvalidOperationException("FOUNDRY_API_KEY is not set")),
            Deployments = deployments,
            AuthMode = Get("FOUNDRY_AUTH_MODE") == "bearer" ? AuthMode.Bearer : AuthMode.ApiKey,
            ApiVersion = Get("FOUNDRY_API_VERSION"),
        };
    }
}
