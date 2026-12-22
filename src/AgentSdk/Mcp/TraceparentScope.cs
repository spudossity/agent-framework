namespace AgentSdk.Mcp;

internal static class TraceparentScope
{
    private static readonly AsyncLocal<string?> Current = new();

    public static string? Value => Current.Value;

    public static IDisposable Push(string? traceparent)
    {
        var previous = Current.Value;
        Current.Value = traceparent;
        return new Pop(previous);
    }

    private sealed class Pop(string? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}

internal sealed class ForwardingHandler(HttpClient client) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var forwarded = new HttpRequestMessage(request.Method, request.RequestUri) { Version = request.Version };
        if (request.Content is not null)
        {
            var bytes = await request.Content.ReadAsByteArrayAsync(cancellationToken);
            forwarded.Content = new ByteArrayContent(bytes);
            foreach (var header in request.Content.Headers)
            {
                forwarded.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }
        foreach (var header in request.Headers)
        {
            forwarded.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        if (TraceparentScope.Value is { } traceparent)
        {
            forwarded.Headers.Remove("traceparent");
            forwarded.Headers.TryAddWithoutValidation("traceparent", traceparent);
        }

        var response = await client.SendAsync(forwarded, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        foreach (var header in request.Headers)
        {
            response.RequestMessage?.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        return response;
    }
}
