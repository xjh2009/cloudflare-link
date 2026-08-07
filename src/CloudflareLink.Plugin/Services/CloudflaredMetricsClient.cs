using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace CloudflareLink.Plugin.Services;

internal sealed class CloudflaredMetricsClient : IDisposable
{
    private readonly HttpClient _httpClient;

    public CloudflaredMetricsClient(int port)
    {
        _httpClient = new HttpClient(new SocketsHttpHandler { UseProxy = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/")
        };
    }

    public async Task<string?> GetQuickTunnelHostnameAsync(CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            var status = await _httpClient.GetFromJsonAsync<QuickTunnelStatus>("quicktunnel", timeoutSource.Token)
                .ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(status?.Hostname) ? null : status.Hostname;
        }
        catch (Exception exception) when (IsTransient(exception, cancellationToken))
        {
            return null;
        }
    }

    public async Task<bool> IsReadyAsync(CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            using var response = await _httpClient.GetAsync("ready", timeoutSource.Token).ConfigureAwait(false);
            return response.StatusCode == HttpStatusCode.OK;
        }
        catch (Exception exception) when (IsTransient(exception, cancellationToken))
        {
            return false;
        }
    }

    private static bool IsTransient(Exception exception, CancellationToken cancellationToken)
    {
        return exception is HttpRequestException
               || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested;
    }

    public void Dispose() => _httpClient.Dispose();

    private sealed record QuickTunnelStatus(
        [property: JsonPropertyName("hostname")] string? Hostname);
}
