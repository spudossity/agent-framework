using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace AgentSdk.Kubernetes;

public static class InClusterKubernetesClient
{
    public const string ServiceAccountDirectory = "/var/run/secrets/kubernetes.io/serviceaccount";

    public static (Uri ApiBase, string TokenPath, HttpMessageHandler Handler) Create()
    {
        var host = Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST") ?? "kubernetes.default.svc";
        var port = Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_PORT") ?? "443";
        var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
        var caPath = Path.Combine(ServiceAccountDirectory, "ca.crt");
        if (File.Exists(caPath))
        {
            var roots = new X509Certificate2Collection();
            roots.ImportFromPemFile(caPath);
            handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, sslPolicyErrors) =>
            {
                if (certificate is null || HasNameError(sslPolicyErrors))
                {
                    return false;
                }
                using var chain = new X509Chain();
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.AddRange(roots);
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                using var cert = new X509Certificate2(certificate);
                return chain.Build(cert);
            };
        }
        return (new Uri($"https://{Bracket(host)}:{port}"), Path.Combine(ServiceAccountDirectory, "token"), handler);
    }

    public static async Task SetTokenAsync(HttpRequestMessage request, string tokenPath, CancellationToken cancellationToken)
    {
        if (File.Exists(tokenPath))
        {
            var token = (await File.ReadAllTextAsync(tokenPath, cancellationToken)).Trim();
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
    }

    public static string Bracket(string host) =>
        host.Contains(':', StringComparison.Ordinal) && !host.StartsWith('[') ? $"[{host}]" : host;

    public static bool HasNameError(SslPolicyErrors sslPolicyErrors) =>
        (sslPolicyErrors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) != 0;
}
