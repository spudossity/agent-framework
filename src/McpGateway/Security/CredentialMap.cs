using System.Text.Json;
using AgentSdk.Model;

namespace McpGateway.Security;

public sealed class CredentialMap
{
    public const string EnvironmentVariable = "MCP_GATEWAY_HOST_HEADERS_JSON";

    private readonly Dictionary<string, Dictionary<string, SecretString>> _hosts = new(StringComparer.OrdinalIgnoreCase);

    public CredentialMap(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return;
        }
        using var document = JsonDocument.Parse(json);
        foreach (var host in document.RootElement.EnumerateObject())
        {
            var headers = new Dictionary<string, SecretString>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in host.Value.EnumerateObject())
            {
                headers[header.Name] = new SecretString(header.Value.GetString() ?? throw new InvalidOperationException($"{EnvironmentVariable}: header values must be strings"));
            }
            _hosts[host.Name] = headers;
        }
    }

    public void Apply(HttpRequestMessage request)
    {
        if (!_hosts.TryGetValue(request.RequestUri!.IdnHost, out var headers))
        {
            return;
        }
        foreach (var (name, value) in headers)
        {
            request.Headers.Remove(name);
            request.Headers.TryAddWithoutValidation(name, value.Reveal());
        }
    }
}
