using System.Text;
using System.Text.Json.Nodes;

namespace MatAi.Web.Api;

/// <summary>
/// Writes server-sent events: the headers once (no caching, no buffering by a proxy), then one <c>data:</c> line per event, flushed at once. A write after the
/// caller went away is ignored (the answer is still recorded and, in the chat, saved).
/// </summary>
public sealed class Sse
{
    private readonly HttpResponse _response;

    public Sse(HttpResponse response)
    {
        _response = response;
    }

    public bool Started { get; private set; }

    public Task StartAsync()
    {
        if (Started)
        {
            return Task.CompletedTask;
        }

        Started = true;
        _response.StatusCode = StatusCodes.Status200OK;
        _response.ContentType = "text/event-stream; charset=utf-8";
        _response.Headers.CacheControl = "no-cache, no-store";
        _response.Headers["X-Accel-Buffering"] = "no";
        return _response.Body.FlushAsync(CancellationToken.None);
    }

    public Task WriteAsync(JsonNode data) => WriteRawAsync(data.ToJsonString(MatAi.Core.Providers.ProviderHttp.Output));

    public async Task WriteRawAsync(string data)
    {
        await StartAsync();
        try
        {
            await _response.Body.WriteAsync(Encoding.UTF8.GetBytes("data: " + data + "\n\n"), CancellationToken.None);
            await _response.Body.FlushAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
        {
            // The caller is gone.
        }
    }
}
