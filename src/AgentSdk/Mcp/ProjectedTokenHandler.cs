using System.Net.Http.Headers;

namespace AgentSdk.Mcp;

public sealed class ProjectedTokenHandler : DelegatingHandler
{
    private readonly Func<CancellationToken, Task<string?>>? _tokenProvider;
    private readonly string? _tokenPath;

    public ProjectedTokenHandler(Func<CancellationToken, Task<string?>>? tokenProvider = null, string? tokenPath = null)
    {
        _tokenProvider = tokenProvider;
        _tokenPath = tokenPath;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var token = await ReadTokenAsync(cancellationToken);
        request.Headers.Authorization = string.IsNullOrEmpty(token) ? null : new AuthenticationHeaderValue("Bearer", token);
        return await base.SendAsync(request, cancellationToken);
    }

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
