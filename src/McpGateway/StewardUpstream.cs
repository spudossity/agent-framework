using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentSdk.Observability;
using McpGateway.Security;

namespace McpGateway;

public sealed record UpstreamResponse(int? Status, string Body, bool HasNext, string? Error)
{
    public bool Ok => Status is >= 200 and < 300;
}

internal sealed record Cached<T>(T Value, DateTimeOffset FreshUntil);

public sealed class StewardUpstream : IDisposable
{
    public const string AppIdVariable = "DEPENDENCY_STEWARD_GITHUB_APP_ID";
    public const string InstallationIdVariable = "DEPENDENCY_STEWARD_GITHUB_APP_INSTALLATION_ID";
    public const string PrivateKeyVariable = "DEPENDENCY_STEWARD_GITHUB_APP_PRIVATE_KEY";
    public const string NotConfigured = "github app not configured";
    public const string RequestFailed = "upstream request failed";

    private const string GitHub = "https://api.github.com";
    private const string Osv = "https://api.osv.dev";
    private const int MaxRetries = 2;
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RefreshBefore = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RepositoriesTtl = TimeSpan.FromMinutes(5);
    private const int MaxResponseBytes = 2 * 1024 * 1024;

    private readonly HttpClient _http;
    private readonly TimeProvider _time;
    private readonly string? _appId;
    private readonly string? _installationId;
    private readonly RSA? _key;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly SemaphoreSlim _repositoriesLock = new(1, 1);
    private Cached<string>? _token;
    private Cached<HashSet<string>>? _repositories;

    public StewardUpstream(SsrfGuard guard, TimeProvider time)
        : this(time, CreateHandler(guard), Environment.GetEnvironmentVariable(AppIdVariable), Environment.GetEnvironmentVariable(InstallationIdVariable), Environment.GetEnvironmentVariable(PrivateKeyVariable))
    {
    }

    internal StewardUpstream(TimeProvider time, HttpMessageHandler handler, string? appId, string? installationId, string? privateKey)
    {
        _time = time;
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _appId = Blank(appId) ? null : appId!.Trim();
        _installationId = Blank(installationId) || !installationId!.Trim().All(char.IsAsciiDigit) ? null : installationId.Trim();
        if (!Blank(privateKey))
        {
            var rsa = RSA.Create();
            try
            {
                rsa.ImportFromPem(privateKey!.Replace("\\n", "\n", StringComparison.Ordinal));
                _key = rsa;
            }
            catch (Exception ex) when (ex is ArgumentException or CryptographicException)
            {
                rsa.Dispose();
            }
        }
    }

    public bool Configured => _appId is not null && _installationId is not null && _key is not null;

    private static bool Blank(string? value) => string.IsNullOrWhiteSpace(value);

    private static SocketsHttpHandler CreateHandler(SsrfGuard guard) => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectCallback = guard.ConnectAsync,
    };

    public async Task<UpstreamResponse> GitHubAsync(HttpMethod method, string path, string? json, bool retry, CancellationToken cancellationToken)
    {
        if (!Configured)
        {
            return Failed(NotConfigured);
        }
        var (token, error) = await TokenAsync(false, cancellationToken);
        if (token is null)
        {
            return error!;
        }
        var response = await SendAsync(method, GitHub + path, token, json, retry, cancellationToken);
        if (response.Status != 401)
        {
            return response;
        }
        if (_token?.Value == token)
        {
            _token = null;
        }
        if (!retry)
        {
            return response;
        }
        (token, error) = await TokenAsync(true, cancellationToken, token);
        if (token is null)
        {
            return error!;
        }
        return await SendAsync(method, GitHub + path, token, json, false, cancellationToken);
    }

    public Task<UpstreamResponse> OsvQueryAsync(string json, CancellationToken cancellationToken) =>
        Configured ? SendAsync(HttpMethod.Post, Osv + "/v1/query", null, json, true, cancellationToken) : Task.FromResult(Failed(NotConfigured));

    public async Task<(bool Allowed, UpstreamResponse? Error)> RepoAllowedAsync(string repo, CancellationToken cancellationToken)
    {
        if (_repositories is { } cached && _time.GetUtcNow() < cached.FreshUntil)
        {
            return (cached.Value.Contains(repo), null);
        }
        await _repositoriesLock.WaitAsync(cancellationToken);
        try
        {
            if (_repositories is not { } current || _time.GetUtcNow() >= current.FreshUntil)
            {
                var response = await GitHubAsync(HttpMethod.Get, "/installation/repositories?per_page=100", null, true, cancellationToken);
                if (!response.Ok)
                {
                    return (false, response);
                }
                var repos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using var doc = JsonDocument.Parse(response.Body);
                foreach (var item in doc.RootElement.GetProperty("repositories").EnumerateArray())
                {
                    repos.Add(item.GetProperty("full_name").GetString() ?? "");
                }
                current = new Cached<HashSet<string>>(repos, _time.GetUtcNow() + RepositoriesTtl);
                _repositories = current;
            }
            return (current.Value.Contains(repo), null);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return (false, Failed(RequestFailed));
        }
        finally
        {
            _repositoriesLock.Release();
        }
    }

    private async Task<(string? Token, UpstreamResponse? Error)> TokenAsync(bool forceRefresh, CancellationToken cancellationToken, string? stale = null)
    {
        if (!forceRefresh && Fresh(_token) is { } fresh)
        {
            return (fresh, null);
        }
        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (Fresh(_token) is { } cached && !(forceRefresh && cached == stale))
            {
                return (cached, null);
            }
            var response = await SendAsync(HttpMethod.Post, $"{GitHub}/app/installations/{Uri.EscapeDataString(_installationId!)}/access_tokens", AppJwt(), null, true, cancellationToken);
            if (!response.Ok)
            {
                return (null, response.Status is null ? response : Failed($"upstream status {response.Status}"));
            }
            using var doc = JsonDocument.Parse(response.Body);
            var token = doc.RootElement.GetProperty("token").GetString();
            if (string.IsNullOrWhiteSpace(token))
            {
                return (null, Failed(RequestFailed));
            }
            var expires = doc.RootElement.GetProperty("expires_at").GetDateTimeOffset();
            _token = new Cached<string>(token, expires - RefreshBefore);
            return (token, null);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return (null, Failed(RequestFailed));
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private string? Fresh(Cached<string>? cached) => cached is not null && _time.GetUtcNow() < cached.FreshUntil ? cached.Value : null;

    private string AppJwt()
    {
        var now = _time.GetUtcNow().ToUnixTimeSeconds();
        var header = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", typ = "JWT" }));
        var payload = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { iat = now - 60, exp = now + 540, iss = _appId }));
        var signature = _key!.SignData(Encoding.ASCII.GetBytes($"{header}.{payload}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return $"{header}.{payload}.{Base64Url(signature)}";
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private async Task<UpstreamResponse> SendAsync(HttpMethod method, string url, string? bearer, string? json, bool retry, CancellationToken cancellationToken)
    {
        var attempts = retry ? MaxRetries + 1 : 1;
        for (var attempt = 0; ; attempt++)
        {
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attemptCts.CancelAfter(AttemptTimeout);
            try
            {
                using var request = new HttpRequestMessage(method, url);
                request.Headers.UserAgent.ParseAdd("spudossity-mcp-gateway");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(url.StartsWith(GitHub, StringComparison.Ordinal) ? "application/vnd.github+json" : "application/json"));
                if (bearer is not null)
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                }
                if (json is not null)
                {
                    request.Content = new StringContent(json, Encoding.UTF8, "application/json");
                }
                Telemetry.Inject(request);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, attemptCts.Token);
                var status = (int)response.StatusCode;
                if (attempt + 1 < attempts && response.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
                {
                    continue;
                }
                if (await ReadCappedAsync(response.Content, attemptCts.Token) is not { } body)
                {
                    return Failed(RequestFailed);
                }
                var hasNext = response.Headers.TryGetValues("Link", out var links) && links.Any(l => l.Contains("rel=\"next\"", StringComparison.Ordinal));
                return new UpstreamResponse(status, body, hasNext, null);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                if (attempt + 1 >= attempts)
                {
                    return Failed(RequestFailed);
                }
            }
        }
    }

    private static async Task<string?> ReadCappedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes)
            {
                return null;
            }
            buffer.Write(chunk, 0, read);
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    internal static UpstreamResponse Failed(string error) => new(null, "", false, error);

    public static string? ErrorFor(UpstreamResponse response) =>
        response.Error ?? (response.Ok ? null : response.Status == 404 ? "not_found" : $"upstream status {response.Status}");

    public void Dispose()
    {
        _http.Dispose();
        _key?.Dispose();
        _tokenLock.Dispose();
        _repositoriesLock.Dispose();
    }
}
