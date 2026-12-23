using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentRegistry;

public sealed class KubernetesServiceWatcher : IKubernetesServiceWatcher, IDisposable
{
    public const string ServiceAccountDirectory = "/var/run/secrets/kubernetes.io/serviceaccount";

    private readonly HttpClient _http;
    private readonly Uri _apiBase;
    private readonly string _tokenPath;

    public KubernetesServiceWatcher(Uri apiBase, string tokenPath, HttpMessageHandler handler)
    {
        _apiBase = apiBase;
        _tokenPath = tokenPath;
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public static KubernetesServiceWatcher CreateInCluster()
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
        return new KubernetesServiceWatcher(
            new Uri($"https://{Bracket(host)}:{port}"),
            Path.Combine(ServiceAccountDirectory, "token"),
            handler);
    }

    public static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(15);

    internal static string Bracket(string host) =>
        host.Contains(':', StringComparison.Ordinal) && !host.StartsWith('[') ? $"[{host}]" : host;

    public async Task<ServiceList> ListAsync(string labelSelector, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ListTimeout);
        cancellationToken = timeout.Token;
        using var response = await SendAsync(ServicesUrl(labelSelector, null, false), cancellationToken);
        response.EnsureSuccessStatusCode();
        using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        var root = doc.RootElement;
        var services = new List<DiscoveredService>();
        if (root.TryGetProperty("items", out var items))
        {
            foreach (var item in items.EnumerateArray())
            {
                if (ParseService(item) is { } service)
                {
                    services.Add(service);
                }
            }
        }
        var resourceVersion = root.TryGetProperty("metadata", out var metadata) && metadata.TryGetProperty("resourceVersion", out var rv)
            ? rv.GetString() ?? ""
            : "";
        return new ServiceList(services, resourceVersion);
    }

    public async IAsyncEnumerable<ServiceWatchEvent> WatchAsync(
        string labelSelector,
        string resourceVersion,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var response = await SendAsync(ServicesUrl(labelSelector, resourceVersion, true), cancellationToken);
        if (response.StatusCode == HttpStatusCode.Gone)
        {
            yield return new ServiceWatchEvent(ServiceWatchEventType.Gone, null);
            yield break;
        }
        response.EnsureSuccessStatusCode();
        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (!root.TryGetProperty("object", out var obj))
            {
                continue;
            }
            if (type == "ERROR")
            {
                if (obj.TryGetProperty("code", out var code) && code.TryGetInt32(out var status) && status == 410)
                {
                    yield return new ServiceWatchEvent(ServiceWatchEventType.Gone, null);
                    yield break;
                }
                throw new HttpRequestException("kubernetes watch returned an error event");
            }
            var eventType = type switch
            {
                "ADDED" => ServiceWatchEventType.Added,
                "MODIFIED" => ServiceWatchEventType.Modified,
                "DELETED" => ServiceWatchEventType.Deleted,
                _ => (ServiceWatchEventType?)null,
            };
            if (eventType is not { } parsed)
            {
                continue;
            }
            if (parsed != ServiceWatchEventType.Deleted && IsExternalName(obj))
            {
                parsed = ServiceWatchEventType.Deleted;
            }
            if (ParseServiceForEvent(obj) is { } service)
            {
                yield return new ServiceWatchEvent(parsed, service);
            }
        }
    }

    private string ServicesUrl(string labelSelector, string? resourceVersion, bool watch)
    {
        var query = $"labelSelector={Uri.EscapeDataString(labelSelector)}";
        if (watch)
        {
            query += "&watch=true&allowWatchBookmarks=false";
            if (!string.IsNullOrEmpty(resourceVersion))
            {
                query += $"&resourceVersion={Uri.EscapeDataString(resourceVersion)}";
            }
        }
        return new Uri(_apiBase, "/api/v1/services?" + query).ToString();
    }

    private async Task<HttpResponseMessage> SendAsync(string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (File.Exists(_tokenPath))
        {
            var token = (await File.ReadAllTextAsync(_tokenPath, cancellationToken)).Trim();
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        }
        request.Headers.Accept.ParseAdd("application/json");
        return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    internal static DiscoveredService? ParseService(JsonElement item)
    {
        if (!item.TryGetProperty("metadata", out var metadata))
        {
            return null;
        }
        var name = metadata.TryGetProperty("name", out var n) ? n.GetString() : null;
        var ns = metadata.TryGetProperty("namespace", out var nsElement) ? nsElement.GetString() : null;
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(ns) || IsExternalName(item))
        {
            return null;
        }
        var rv = metadata.TryGetProperty("resourceVersion", out var rvElement) ? rvElement.GetString() ?? "" : "";
        return new DiscoveredService(ns, name, CardUri(ns, name, item), rv);
    }

    private static DiscoveredService? ParseServiceForEvent(JsonElement item)
    {
        if (!IsExternalName(item))
        {
            return ParseService(item);
        }
        if (!item.TryGetProperty("metadata", out var metadata))
        {
            return null;
        }
        var name = metadata.TryGetProperty("name", out var n) ? n.GetString() : null;
        var ns = metadata.TryGetProperty("namespace", out var nsElement) ? nsElement.GetString() : null;
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(ns))
        {
            return null;
        }
        var rv = metadata.TryGetProperty("resourceVersion", out var rvElement) && rvElement.ValueKind == JsonValueKind.String
            ? rvElement.GetString() ?? ""
            : "";
        return new DiscoveredService(ns, name, CardUri(ns, name, item), rv);
    }

    internal static bool IsExternalName(JsonElement service) =>
        service.TryGetProperty("spec", out var spec)
        && spec.ValueKind == JsonValueKind.Object
        && spec.TryGetProperty("type", out var type)
        && type.ValueKind == JsonValueKind.String
        && type.GetString() == "ExternalName";

    internal static Uri CardUri(string ns, string name, JsonElement service)
    {
        var port = 80;
        if (service.TryGetProperty("spec", out var spec) && spec.TryGetProperty("ports", out var ports) && ports.ValueKind == JsonValueKind.Array)
        {
            int? named = null;
            int? firstTcp = null;
            foreach (var p in ports.EnumerateArray())
            {
                if (!p.TryGetProperty("port", out var portElement) || !portElement.TryGetInt32(out var number))
                {
                    continue;
                }
                var protocol = p.TryGetProperty("protocol", out var proto) ? proto.GetString() : "TCP";
                if (!string.Equals(protocol, "TCP", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                firstTcp ??= number;
                if (p.TryGetProperty("name", out var portName) && portName.GetString() == "http")
                {
                    named = number;
                    break;
                }
            }
            port = named ?? firstTcp ?? 80;
        }
        return new Uri(string.Create(CultureInfo.InvariantCulture, $"http://{name}.{ns}.svc.cluster.local:{port}/.well-known/agent-card.json"));
    }

    internal static bool HasNameError(SslPolicyErrors sslPolicyErrors) =>
        (sslPolicyErrors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) != 0;

    public void Dispose() => _http.Dispose();
}

public sealed partial class AgentCardFetcher(HttpClient http, ILogger<AgentCardFetcher>? logger = null) : IAgentCardFetcher
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    public const int MaxCardBytes = 256 * 1024;

    public async Task<AgentSdk.Contracts.AgentCard?> FetchAsync(Uri cardUri, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, cardUri);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxCardBytes)
            {
                return null;
            }
            using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var body = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, timeout.Token)) > 0)
            {
                if (body.Length + read > MaxCardBytes)
                {
                    return null;
                }
                body.Write(chunk, 0, read);
            }
            var card = JsonSerializer.Deserialize<AgentSdk.Contracts.AgentCard>(body.GetBuffer().AsSpan(0, (int)body.Length), AgentSdk.Contracts.JsonDefaults.Options);
            if (card is null || string.IsNullOrEmpty(card.Name))
            {
                return null;
            }
            if (!AgentSdk.Discovery.PeerUrl.TryParse(card.Url, out _))
            {
                LogRejectedCardUrl(logger ?? NullLogger<AgentCardFetcher>.Instance, card.Name, card.Url);
                return null;
            }
            return card;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException or IOException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "rejecting agent card {Agent}: url {Url} is not an http(s) *.svc.cluster.local url")]
    private static partial void LogRejectedCardUrl(ILogger logger, string agent, string url);
}
