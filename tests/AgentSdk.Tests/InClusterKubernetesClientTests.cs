using AgentSdk.Kubernetes;

namespace AgentSdk.Tests;

public sealed class InClusterKubernetesClientTests : IDisposable
{
    private readonly string? _host = Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST");
    private readonly string? _port = Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_PORT");
    private readonly string _dir = Directory.CreateTempSubdirectory("incluster-k8s-").FullName;

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("KUBERNETES_SERVICE_HOST", _host);
        Environment.SetEnvironmentVariable("KUBERNETES_SERVICE_PORT", _port);
        Directory.Delete(_dir, recursive: true);
    }

    [Theory]
    [InlineData(null, null, "kubernetes.default.svc", 443)]
    [InlineData("10.0.0.1", "6443", "10.0.0.1", 6443)]
    [InlineData("fd00::1", "443", "[fd00::1]", 443)]
    public void CreateBuildsApiBaseFromEnvironment(string? host, string? port, string expectedHost, int expectedPort)
    {
        Environment.SetEnvironmentVariable("KUBERNETES_SERVICE_HOST", host);
        Environment.SetEnvironmentVariable("KUBERNETES_SERVICE_PORT", port);

        var (apiBase, tokenPath, handler) = InClusterKubernetesClient.Create();
        using (handler)
        {
            Assert.Equal("https", apiBase.Scheme);
            Assert.Equal(expectedHost, apiBase.Host);
            Assert.Equal(expectedPort, apiBase.Port);
            Assert.Equal(Path.Combine(InClusterKubernetesClient.ServiceAccountDirectory, "token"), tokenPath);
        }
    }

    [Fact]
    public async Task MissingTokenFileSendsNoAuthorizationHeader()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://kubernetes.test/api");

        await InClusterKubernetesClient.SetTokenAsync(request, Path.Combine(_dir, "missing"), CancellationToken.None);

        Assert.Null(request.Headers.Authorization);
    }

    [Fact]
    public async Task TokenFileIsSentAsTrimmedBearerToken()
    {
        var path = Path.Combine(_dir, "token");
        await File.WriteAllTextAsync(path, "sa-token\n");
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://kubernetes.test/api");

        await InClusterKubernetesClient.SetTokenAsync(request, path, CancellationToken.None);

        Assert.Equal("Bearer sa-token", request.Headers.Authorization?.ToString());
    }

    [Fact]
    public async Task RotatedTokenFileIsSentOnTheNextCall()
    {
        var path = Path.Combine(_dir, "token");
        await File.WriteAllTextAsync(path, "token-a\n");
        using var first = new HttpRequestMessage(HttpMethod.Get, "https://kubernetes.test/api");
        await InClusterKubernetesClient.SetTokenAsync(first, path, CancellationToken.None);
        Assert.Equal("Bearer token-a", first.Headers.Authorization?.ToString());

        await File.WriteAllTextAsync(path, "token-b\n");
        using var second = new HttpRequestMessage(HttpMethod.Get, "https://kubernetes.test/api");
        await InClusterKubernetesClient.SetTokenAsync(second, path, CancellationToken.None);
        Assert.Equal("Bearer token-b", second.Headers.Authorization?.ToString());
    }
}
