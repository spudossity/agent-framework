extern alias McpGatewayHost;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using McpGatewayHost::McpGateway;
using McpGatewayHost::McpGateway.Security;
using Microsoft.Extensions.Logging;

namespace VerticalSlice.Tests;

internal sealed class ListLogger<T> : ILogger<T>
{
    public List<string> Lines { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Lines.Add(formatter(state, exception));
}

public class SsrfGuardTests
{
    [Theory]
    [InlineData("169.254.169.254")]
    [InlineData("169.254.0.1")]
    [InlineData("127.0.0.1")]
    [InlineData("127.8.8.8")]
    [InlineData("10.0.0.1")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.1.1")]
    [InlineData("100.64.0.1")]
    [InlineData("100.127.255.254")]
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]
    [InlineData("240.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::1")]
    [InlineData("::")]
    [InlineData("fe80::1")]
    [InlineData("fc00::1")]
    [InlineData("fd12::1")]
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:10.0.0.1")]
    [InlineData("64:ff9b::169.254.169.254")]
    [InlineData("64:ff9b::10.0.0.1")]
    [InlineData("64:ff9b::1.1.1.1")]
    public void BlocksPrivateAndReservedAddresses(string address) =>
        Assert.True(SsrfGuard.IsBlocked(IPAddress.Parse(address)), address);

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("100.63.255.255")]
    [InlineData("100.128.0.0")]
    [InlineData("172.15.255.255")]
    [InlineData("172.32.0.1")]
    [InlineData("169.253.255.255")]
    [InlineData("2606:4700:4700::1111")]
    [InlineData("::ffff:8.8.8.8")]
    [InlineData("64:ff9b:1::1.1.1.1")]
    public void AllowsPublicAddresses(string address) =>
        Assert.False(SsrfGuard.IsBlocked(IPAddress.Parse(address)), address);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void EmptyAllowlistDeniesAll(string? allowed)
    {
        var guard = new SsrfGuard(allowed);
        Assert.Throws<SsrfBlockedException>(() => guard.Validate("https://example.com/"));
    }

    [Fact]
    public void AllowlistMatchesExactAndSuffix()
    {
        var guard = new SsrfGuard("example.com, .trusted.org");
        Assert.Equal("example.com", guard.Validate("https://Example.com/x").IdnHost);
        Assert.Throws<SsrfBlockedException>(() => guard.Validate("https://api.example.com/"));
        Assert.Throws<SsrfBlockedException>(() => guard.Validate("https://notexample.com/"));
        guard.Validate("https://api.trusted.org/");
        guard.Validate("https://trusted.org/");
        Assert.Throws<SsrfBlockedException>(() => guard.Validate("https://eviltrusted.org/"));
    }

    [Theory]
    [InlineData("http://example.com/")]
    [InlineData("ftp://example.com/")]
    [InlineData("file:///etc/passwd")]
    [InlineData("/relative")]
    [InlineData("https://user:pw@example.com/")]
    public void RejectsNonHttpsSchemes(string url) =>
        Assert.Throws<SsrfBlockedException>(() => new SsrfGuard("example.com").Validate(url));

    [Fact]
    public async Task ConnectCallbackBlocksLiteralAndResolvedPrivateAddresses()
    {
        var guard = new SsrfGuard("localhost");
        foreach (var host in new[] { "127.0.0.1", "169.254.169.254", "[::1]", "localhost" })
        {
            using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, ConnectCallback = guard.ConnectAsync });
            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync($"https://{host}/"));
            Assert.IsType<SsrfBlockedException>(ex.InnerException);
        }
    }

    [Fact]
    public async Task FetcherAuditsAndBlocksDisallowedTargets()
    {
        var logger = new ListLogger<GatewayFetcher>();
        using var fetcher = new GatewayFetcher(new SsrfGuard("example.com"), new CredentialMap(null), logger);
        var result = await fetcher.GetAsync("https://169.254.169.254/metadata/instance?api-version=1", CancellationToken.None);
        Assert.NotNull(result.Error);
        Assert.Contains(logger.Lines, l => l.Contains("allowed=False", StringComparison.Ordinal) && !l.Contains("api-version", StringComparison.Ordinal));

        var unlisted = await fetcher.GetAsync("https://other.example.net/", CancellationToken.None);
        Assert.Contains("not allowlisted", unlisted.Error);
    }
}

public class GatewayFetchTests : IAsyncLifetime
{
    private Upstream _upstream = null!;

    public async Task InitializeAsync() => _upstream = await Upstream.StartAsync();

    public async Task DisposeAsync() => await _upstream.DisposeAsync();

    private static GatewayFetcher Fetcher(ListLogger<GatewayFetcher> logger, string? credentials = null) =>
        new(new SsrfGuard(null, allowInsecureLoopbackForTesting: true), new CredentialMap(credentials), logger);

    [Fact]
    public async Task FetchesCapsBodyAndDoesNotFollowRedirects()
    {
        var logger = new ListLogger<GatewayFetcher>();
        using var fetcher = Fetcher(logger);

        var ok = await fetcher.GetAsync(_upstream.Address + "ok", CancellationToken.None);
        Assert.Equal(200, ok.StatusCode);
        Assert.Equal("hello from upstream", ok.Body);
        Assert.False(ok.Truncated);
        Assert.StartsWith("text/plain", ok.ContentType);

        var big = await fetcher.GetAsync(_upstream.Address + "big", CancellationToken.None);
        Assert.True(big.Truncated);
        Assert.Equal(GatewayFetcher.MaxBodyBytes, big.Body.Length);

        var redirect = await fetcher.GetAsync(_upstream.Address + "redirect", CancellationToken.None);
        Assert.Equal(302, redirect.StatusCode);
        Assert.DoesNotContain(_upstream.Requests, r => r.Path.StartsWith("/metadata", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RetriesTransient503TwiceAtMost()
    {
        using var fetcher = Fetcher(new ListLogger<GatewayFetcher>());
        var result = await fetcher.GetAsync(_upstream.Address + "flaky", CancellationToken.None);
        Assert.Equal(200, result.StatusCode);
        Assert.Equal("recovered", result.Body);
        Assert.Equal(2, _upstream.Requests.Count(r => r.Path == "/flaky"));
    }

    [Fact]
    public async Task InjectsHostScopedCredentialWithoutLeakingIt()
    {
        const string secret = "Bearer super-secret-token";
        var credentials = JsonSerializer.Serialize(new Dictionary<string, Dictionary<string, string>>
        {
            ["127.0.0.1"] = new() { ["Authorization"] = secret },
        });
        var logger = new ListLogger<GatewayFetcher>();
        using var fetcher = Fetcher(logger, credentials);
        var result = await fetcher.GetAsync(_upstream.Address + "ok", CancellationToken.None);
        Assert.Equal(200, result.StatusCode);
        Assert.Equal(secret, Assert.Single(_upstream.Requests, r => r.Path == "/ok").Authorization);
        Assert.DoesNotContain("super-secret-token", JsonSerializer.Serialize(result));
        Assert.DoesNotContain(logger.Lines, l => l.Contains("super-secret-token", StringComparison.Ordinal));

        var before = _upstream.Requests.Count(r => r.Path == "/ok");
        var otherHost = $"http://127.0.0.2:{_upstream.Port}/";
        var other = await fetcher.GetAsync(otherHost + "other", CancellationToken.None);
        Assert.True(other.StatusCode == 200, other.Error);
        Assert.Equal(before, _upstream.Requests.Count(r => r.Path == "/ok"));
        Assert.Null(Assert.Single(_upstream.Requests, r => r.Path == "/other").Authorization);
    }

    [Fact]
    public async Task LoopbackOptInStillRequiresLoopbackTargetForHttp()
    {
        using var fetcher = Fetcher(new ListLogger<GatewayFetcher>());
        var result = await fetcher.GetAsync("http://example.com/", CancellationToken.None);
        Assert.Contains("https", result.Error);
    }
}

public class ConnectFallbackTests
{
    [Fact]
    public async Task FallsBackToNextValidatedAddressWhenFirstRefuses()
    {
        var listener = new TcpListener(IPAddress.Parse("127.0.0.2"), 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var accepted = 0;
        var server = Task.Run(async () =>
        {
            using var socket = await listener.AcceptSocketAsync();
            Interlocked.Increment(ref accepted);
            var buffer = new byte[4096];
            await socket.ReceiveAsync(buffer);
            await socket.SendAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"));
        });

        var resolved = 0;
        var guard = new SsrfGuard(
            null,
            allowInsecureLoopbackForTesting: true,
            (_, _) =>
            {
                resolved++;
                return Task.FromResult(new[] { IPAddress.Loopback, IPAddress.Parse("127.0.0.2") });
            });
        using var http = new HttpClient(new SocketsHttpHandler { ConnectCallback = guard.ConnectAsync });
        try
        {
            var body = await http.GetStringAsync($"http://localhost:{port}/");
            Assert.Equal("ok", body);
            await server.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, accepted);
            Assert.Equal(1, resolved);
        }
        finally
        {
            listener.Stop();
        }
    }
}

public class AttemptTimeoutTests : IAsyncLifetime
{
    private Upstream _upstream = null!;

    public async Task InitializeAsync() => _upstream = await Upstream.StartAsync();

    public async Task DisposeAsync() => await _upstream.DisposeAsync();

    [Fact]
    public async Task StalledResponseBodyTimesOutWithinAttemptTimeout()
    {
        var logger = new ListLogger<GatewayFetcher>();
        using var fetcher = new GatewayFetcher(
            new SsrfGuard(null, allowInsecureLoopbackForTesting: true),
            new CredentialMap(null),
            logger,
            TimeSpan.FromMilliseconds(250));
        var started = Stopwatch.GetTimestamp();
        var result = await fetcher.GetAsync(_upstream.Address + "slow", CancellationToken.None);
        var elapsed = Stopwatch.GetElapsedTime(started);
        Assert.Equal("upstream request failed", result.Error);
        Assert.True(elapsed < TimeSpan.FromSeconds(5), $"took {elapsed}");
    }

    [Fact]
    public async Task CallerCancellationPropagatesImmediately()
    {
        var logger = new ListLogger<GatewayFetcher>();
        using var fetcher = new GatewayFetcher(
            new SsrfGuard(null, allowInsecureLoopbackForTesting: true),
            new CredentialMap(null),
            logger,
            TimeSpan.FromSeconds(15));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var started = Stopwatch.GetTimestamp();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetcher.GetAsync(_upstream.Address + "slow", cts.Token));
        var elapsed = Stopwatch.GetElapsedTime(started);
        Assert.True(elapsed < TimeSpan.FromSeconds(5), $"took {elapsed}");
    }
}
