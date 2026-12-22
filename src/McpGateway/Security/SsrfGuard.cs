using System.Net;
using System.Net.Sockets;

namespace McpGateway.Security;

public sealed class SsrfGuard
{
    private readonly string[] _allowedHosts;

    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;

    public SsrfGuard(string? allowedHosts, bool allowInsecureLoopbackForTesting = false)
        : this(allowedHosts, allowInsecureLoopbackForTesting, Dns.GetHostAddressesAsync)
    {
    }

    internal SsrfGuard(
        string? allowedHosts,
        bool allowInsecureLoopbackForTesting,
        Func<string, CancellationToken, Task<IPAddress[]>> resolve)
    {
        _resolve = resolve;
        _allowedHosts = [.. (allowedHosts ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(h => h.ToLowerInvariant())];
        AllowInsecureLoopbackForTesting = allowInsecureLoopbackForTesting;
    }

    public bool AllowInsecureLoopbackForTesting { get; }

    public Uri Validate(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            throw new SsrfBlockedException("url must be absolute");
        }
        var loopbackTest = AllowInsecureLoopbackForTesting && uri.IsLoopback;
        if (uri.Scheme != Uri.UriSchemeHttps && !(loopbackTest && uri.Scheme == Uri.UriSchemeHttp))
        {
            throw new SsrfBlockedException("only https urls are allowed");
        }
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new SsrfBlockedException("urls with user info are not allowed");
        }
        if (!loopbackTest && !IsHostAllowed(uri.IdnHost))
        {
            throw new SsrfBlockedException($"host '{uri.IdnHost}' is not allowlisted");
        }
        return uri;
    }

    public bool IsHostAllowed(string host)
    {
        host = host.TrimEnd('.').ToLowerInvariant();
        foreach (var entry in _allowedHosts)
        {
            if (entry.StartsWith('.'))
            {
                if (host.EndsWith(entry, StringComparison.Ordinal) || host == entry[1..])
                {
                    return true;
                }
            }
            else if (host == entry)
            {
                return true;
            }
        }
        return false;
    }

    public async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host, out var literal)
            ? [literal]
            : await _resolve(host, cancellationToken);
        if (addresses.Length == 0)
        {
            throw new SsrfBlockedException($"host '{host}' did not resolve");
        }
        foreach (var address in addresses)
        {
            if (IsBlocked(address) && !(AllowInsecureLoopbackForTesting && IPAddress.IsLoopback(address)))
            {
                throw new SsrfBlockedException($"host '{host}' resolves to a blocked address");
            }
        }

        Exception? lastError = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(address, context.DnsEndPoint.Port, cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                socket.Dispose();
                lastError = ex;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        throw lastError!;
    }

    public static bool IsBlocked(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = address.GetAddressBytes();
            return IsNat64(b)
                || address.Equals(IPAddress.IPv6Loopback)
                || address.Equals(IPAddress.IPv6Any)
                || address.IsIPv6LinkLocal
                || address.IsIPv6SiteLocal
                || address.IsIPv6Multicast
                || (b[0] & 0xfe) == 0xfc;
        }
        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return true;
        }

        var o = address.GetAddressBytes();
        return o[0] switch
        {
            0 => true,
            10 => true,
            127 => true,
            100 when (o[1] & 0xc0) == 0x40 => true,
            169 when o[1] == 254 => true,
            172 when (o[1] & 0xf0) == 16 => true,
            192 when o[1] == 168 => true,
            >= 224 => true,
            _ => false,
        };
    }

    private static bool IsNat64(byte[] b) =>
        b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b && b[4..12].All(x => x == 0);
}

public sealed class SsrfBlockedException(string message) : Exception(message);
