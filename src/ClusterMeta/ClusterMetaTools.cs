using System.ComponentModel;
using System.Text.Json.Serialization;
using ModelContextProtocol.Server;

namespace ClusterMeta;

[McpServerToolType]
public sealed class ClusterMetaTools
{
    [McpServerTool(Name = "get_cluster_info", ReadOnly = true)]
    [Description("Returns cluster, namespace, pod, and node names from the downward API.")]
    public ClusterInfo GetClusterInfo() => new(
        Environment.GetEnvironmentVariable("CLUSTER_NAME"),
        Environment.GetEnvironmentVariable("POD_NAMESPACE"),
        Environment.GetEnvironmentVariable("POD_NAME"),
        Environment.GetEnvironmentVariable("NODE_NAME"),
        "dotnet",
        DateTimeOffset.UtcNow);

    [McpServerTool(Name = "health_check", ReadOnly = true)]
    [Description("Returns ok when the server is running.")]
    public HealthStatus HealthCheck() => new("ok", DateTimeOffset.UtcNow);
}

public sealed record ClusterInfo(
    [property: JsonPropertyName("cluster")] string? Cluster,
    [property: JsonPropertyName("namespace")] string? Namespace,
    [property: JsonPropertyName("pod")] string? Pod,
    [property: JsonPropertyName("node")] string? Node,
    [property: JsonPropertyName("framework")] string Framework,
    [property: JsonPropertyName("utc_now")] DateTimeOffset UtcNow);

public sealed record HealthStatus(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("utc_now")] DateTimeOffset UtcNow);
