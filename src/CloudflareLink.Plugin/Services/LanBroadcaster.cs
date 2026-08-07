using System.Net;
using System.Net.Sockets;
using System.Text;

namespace CloudflareLink.Plugin.Services;

internal sealed class LanBroadcaster : IAsyncDisposable
{
    private readonly CancellationTokenSource _cancellation = new();
    private readonly UdpClient _client = new(AddressFamily.InterNetwork);
    private readonly byte[] _payload;
    private readonly Task _broadcastTask;

    public LanBroadcaster(string description, int port)
    {
        _payload = Encoding.UTF8.GetBytes($"[MOTD]{description}[/MOTD][AD]{port}[/AD]");
        _broadcastTask = BroadcastLoopAsync(_cancellation.Token);
    }

    private async Task BroadcastLoopAsync(CancellationToken cancellationToken)
    {
        var loopbackEndpoint = new IPEndPoint(IPAddress.Loopback, 4445);
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await _client.SendAsync(_payload, loopbackEndpoint, cancellationToken).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromMilliseconds(1500), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cancellation.Cancel();
        _client.Dispose();
        try
        {
            await _broadcastTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown.
        }

        _cancellation.Dispose();
    }
}

