using System.Net.Http.Headers;

namespace AgentSdk.Mcp;

public sealed class ProjectedTokenHandler : DelegatingHandler
{
    private readonly Func<CancellationToken, Task<string?>>? _tokenProvider;
    private readonly string? _tokenPath;
    private readonly Uri? _gateway;

    public ProjectedTokenHandler(Func<CancellationToken, Task<string?>>? tokenProvider = null, string? tokenPath = null, Uri? gateway = null)
    {
        _tokenProvider = tokenProvider;
        _tokenPath = tokenPath;
        _gateway = gateway;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (IsGateway(request.RequestUri))
        {
            var token = await ReadTokenAsync(cancellationToken);
            request.Headers.Authorization = string.IsNullOrEmpty(token) ? null : new AuthenticationHeaderValue("Bearer", token);
        }
        else
        {
            request.Headers.Authorization = null;
        }
        return await base.SendAsync(request, cancellationToken);
    }

    private bool IsGateway(Uri? uri) =>
        _gateway is not null
        && uri is { IsAbsoluteUri: true }
        && string.Equals(uri.Scheme, _gateway.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(uri.IdnHost, _gateway.IdnHost, StringComparison.OrdinalIgnoreCase)
        && uri.Port == _gateway.Port;

    private async Task<string?> ReadTokenAsync(CancellationToken cancellationToken)
    {
        if (_tokenProvider is not null)
        {
            return (await _tokenProvider(cancellationToken))?.Trim();
        }
        if (_tokenPath is not null)
        {
            return (await File.ReadAllTextAsync(_tokenPath, cancellationToken)).Trim();
        }
        return null;
    }
}
