using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace McpGateway.Security;

public sealed class KubernetesTokenReviewer : ITokenReviewer, IDisposable
{
    public const string ServiceAccountDirectory = "/var/run/secrets/kubernetes.io/serviceaccount";
    public const string AudienceVariable = "MCP_GATEWAY_TOKEN_AUDIENCE";
    public const string DefaultAudience = "mcp-gateway";
    public static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(60);

    private readonly HttpClient _http;
    private readonly Uri _reviewUri;
    private readonly string _tokenPath;
    private readonly string _audience;
    private readonly TimeProvider _timeProvider;
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = CacheSizeLimit });

    public const int CacheSizeLimit = 1024;

    public KubernetesTokenReviewer(Uri apiBase, string tokenPath, string audience, HttpMessageHandler handler, TimeProvider timeProvider)
    {
        _reviewUri = new Uri(apiBase, "/apis/authentication.k8s.io/v1/tokenreviews");
        _tokenPath = tokenPath;
        _audience = audience;
        _timeProvider = timeProvider;
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
    }

    public static KubernetesTokenReviewer CreateInCluster(TimeProvider timeProvider)
    {
        var host = Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST") ?? "kubernetes.default.svc";
        var port = Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_PORT") ?? "443";
        var audience = Environment.GetEnvironmentVariable(AudienceVariable) is { Length: > 0 } configured ? configured : DefaultAudience;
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
        return new KubernetesTokenReviewer(
            new Uri($"https://{Bracket(host)}:{port}"),
            Path.Combine(ServiceAccountDirectory, "token"),
            audience,
            handler,
            timeProvider);
    }

    public async Task<TokenReviewResult> ReviewAsync(string bearerToken, CancellationToken cancellationToken)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(bearerToken)));
        var now = _timeProvider.GetUtcNow();
        if (_cache.TryGetValue(key, out CacheEntry? cached) && cached is not null)
        {
            if (cached.ExpiresAtUtc > now)
            {
                return cached.Result;
            }
            _cache.Remove(key);
        }

        var result = await ReviewUncachedAsync(bearerToken, cancellationToken);
        if (result.Authenticated)
        {
            _cache.Set(key, new CacheEntry(result, now + CacheTtl), new MemoryCacheEntryOptions { Size = 1 });
        }
        return result;
    }

    private async Task<TokenReviewResult> ReviewUncachedAsync(string bearerToken, CancellationToken cancellationToken)
    {
        try
        {
            var body = JsonSerializer.Serialize(new
            {
                apiVersion = "authentication.k8s.io/v1",
                kind = "TokenReview",
                spec = new { token = bearerToken, audiences = new[] { _audience } },
            });
            using var request = new HttpRequestMessage(HttpMethod.Post, _reviewUri)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            if (File.Exists(_tokenPath))
            {
                var token = (await File.ReadAllTextAsync(_tokenPath, cancellationToken)).Trim();
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
            using var response = await _http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return TokenReviewResult.Unauthenticated;
            }
            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            if (!doc.RootElement.TryGetProperty("status", out var status)
                || !status.TryGetProperty("authenticated", out var authenticated)
                || authenticated.ValueKind != JsonValueKind.True)
            {
                return TokenReviewResult.Unauthenticated;
            }
            if (status.TryGetProperty("audiences", out var audiences)
                && audiences.ValueKind == JsonValueKind.Array
                && !audiences.EnumerateArray().Any(a => a.ValueKind == JsonValueKind.String && a.GetString() == _audience))
            {
                return TokenReviewResult.Unauthenticated;
            }
            var username = status.TryGetProperty("user", out var user) && user.TryGetProperty("username", out var name)
                ? name.GetString()
                : null;
            return CallerIdentity.TryParse(username) is { } identity
                ? new TokenReviewResult(identity)
                : TokenReviewResult.Unauthenticated;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return TokenReviewResult.Unauthenticated;
        }
    }

    internal static string Bracket(string host) =>
        host.Contains(':', StringComparison.Ordinal) && !host.StartsWith('[') ? '[' + host + ']' : host;

    internal static bool HasNameError(SslPolicyErrors sslPolicyErrors) =>
        (sslPolicyErrors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) != 0;

    public void Dispose()
    {
        _http.Dispose();
        _cache.Dispose();
    }

    internal int CachedTokenCount => _cache.Count;

    private sealed record CacheEntry(TokenReviewResult Result, DateTimeOffset ExpiresAtUtc);
}
