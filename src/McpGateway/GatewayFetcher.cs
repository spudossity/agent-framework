using System.Diagnostics;
using System.Net;
using System.Text.Json.Serialization;
using AgentSdk.Observability;
using McpGateway.Security;

namespace McpGateway;

public sealed record HttpGetResult(
    [property: JsonPropertyName("status_code")] int? StatusCode,
    [property: JsonPropertyName("content_type")] string? ContentType,
    [property: JsonPropertyName("body")] string Body,
    [property: JsonPropertyName("truncated")] bool Truncated,
    [property: JsonPropertyName("error")] string? Error);

public sealed partial class GatewayFetcher : IDisposable
{
    public const int MaxBodyBytes = 64 * 1024;
    private const int MaxRetries = 2;

    private readonly SsrfGuard _guard;
    private readonly CredentialMap _credentials;
    private readonly HttpClient _http;
    private readonly ILogger<GatewayFetcher> _logger;
    private readonly TimeSpan _attemptTimeout;

    public GatewayFetcher(SsrfGuard guard, CredentialMap credentials, ILogger<GatewayFetcher> logger)
        : this(guard, credentials, logger, TimeSpan.FromSeconds(15))
    {
    }

    internal GatewayFetcher(SsrfGuard guard, CredentialMap credentials, ILogger<GatewayFetcher> logger, TimeSpan attemptTimeout)
    {
        _attemptTimeout = attemptTimeout;
        _guard = guard;
        _credentials = credentials;
        _logger = logger;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectCallback = guard.ConnectAsync,
        };
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public async Task<HttpGetResult> GetAsync(string url, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        string host = "";
        var allowed = false;
        int? status = null;
        try
        {
            Uri uri;
            try
            {
                uri = _guard.Validate(url);
                host = uri.IdnHost;
                allowed = true;
            }
            catch (SsrfBlockedException ex)
            {
                host = Uri.TryCreate(url, UriKind.Absolute, out var parsed) ? parsed.IdnHost : "";
                return new HttpGetResult(null, null, "", false, ex.Message);
            }

            for (var attempt = 0; ; attempt++)
            {
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                attemptCts.CancelAfter(_attemptTimeout);
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                    _credentials.Apply(request);
                    Telemetry.Inject(request);
                    using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, attemptCts.Token);
                    status = (int)response.StatusCode;
                    if (attempt < MaxRetries && response.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
                    {
                        continue;
                    }
                    var (body, truncated) = await ReadCappedAsync(response.Content, attemptCts.Token);
                    return new HttpGetResult(status, response.Content.Headers.ContentType?.ToString(), body, truncated, null);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
                {
                    if (ex is HttpRequestException { InnerException: SsrfBlockedException blocked })
                    {
                        allowed = false;
                        return new HttpGetResult(null, null, "", false, blocked.Message);
                    }
                    if (attempt >= MaxRetries)
                    {
                        return new HttpGetResult(null, null, "", false, "upstream request failed");
                    }
                }
            }
        }
        finally
        {
            var durationMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var traceId = Activity.Current?.TraceId.ToHexString();
            LogCall(
                _logger,
                host,
                allowed,
                status,
                durationMs,
                traceId);
        }
    }

    private static async Task<(string Body, bool Truncated)> ReadCappedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        var buffer = new byte[MaxBodyBytes + 1];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read), cancellationToken);
            if (n == 0)
            {
                break;
            }
            read += n;
        }
        var truncated = read > MaxBodyBytes;
        return (System.Text.Encoding.UTF8.GetString(buffer, 0, Math.Min(read, MaxBodyBytes)), truncated);
    }

    public void Dispose() => _http.Dispose();

    [LoggerMessage(Level = LogLevel.Information, Message = "mcp-gateway http_get host={Host} allowed={Allowed} status_code={StatusCode} duration_ms={DurationMs} trace_id={TraceId}")]
    private static partial void LogCall(ILogger logger, string host, bool allowed, int? statusCode, long durationMs, string? traceId);
}
