using System.Net.Http.Headers;
using System.Security.Cryptography;
using PCL.Core.App.Tasks;

namespace CloudflareLink.Plugin.Services;

internal sealed class CloudflaredDownloadTask : ITask, ITaskProgressive, ITaskCancelable
{
    public string Title { get; } = $"下载 cloudflared {CloudflaredBinaryProvider.Version}";

    public event TaskStateEvent StateChanged;
    public event TaskProgressEvent ProgressChanged;

    private readonly Uri _uri;
    private readonly string _temporaryPath;
    private readonly string _destinationPath;
    private readonly string _expectedSha256;
    private readonly Infrastructure.PluginLog _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource<bool> _completed =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public CloudflaredDownloadTask(
        Uri uri,
        string temporaryPath,
        string destinationPath,
        string expectedSha256,
        Infrastructure.PluginLog log)
    {
        _uri = uri;
        _temporaryPath = temporaryPath;
        _destinationPath = destinationPath;
        _expectedSha256 = expectedSha256;
        _log = log;
    }

    public async Task ExecuteAsync(CancellationToken cancelToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancelToken, _cts.Token);
        linked.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            Report(TaskState.Running, $"正在从 {_uri.Host} 下载 cloudflared...");
            TryDeleteFile(_temporaryPath);
            await DownloadAsync(linked.Token).ConfigureAwait(false);

            Report(TaskState.Running, "正在校验 SHA-256...");
            if (!await HasExpectedHashAsync(_temporaryPath, linked.Token).ConfigureAwait(false))
                throw new InvalidDataException("cloudflared SHA-256 校验失败，已删除下载文件。");

            File.Move(_temporaryPath, _destinationPath, overwrite: true);
            _log.Info($"cloudflared {CloudflaredBinaryProvider.Version} 下载并校验完成。");
            Report(TaskState.Success, "下载完成");
            _completed.TrySetResult(true);
        }
        catch (OperationCanceledException)
        {
            Report(TaskState.Canceled, "下载已取消");
            TryDeleteFile(_temporaryPath);
            _completed.TrySetResult(false);
        }
        catch (Exception exception)
        {
            _log.Warning($"从 {_uri.Host} 下载 cloudflared 失败: {exception.Message}");
            Report(TaskState.Failed, exception.Message);
            TryDeleteFile(_temporaryPath);
            _completed.TrySetResult(false);
        }
    }

    public void Cancel()
    {
        _cts.Cancel();
    }

    public Task<bool> WaitForResultAsync() => _completed.Task;

    private async Task DownloadAsync(CancellationToken cancellationToken)
    {
        using var httpClient = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("CloudflareLink", "1.0"));
        using var response = await httpClient
            .GetAsync(_uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var totalLength = response.Content.Headers.ContentLength;
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var destination = new FileStream(
            _temporaryPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            1024 * 128,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[1024 * 128];
        long downloaded = 0;
        var lastReportedPercent = -1;
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
                break;

            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            downloaded += read;
            if (totalLength is > 0)
            {
                var percent = (int)(downloaded * 100 / totalLength.Value);
                if (percent >= lastReportedPercent + 5)
                {
                    lastReportedPercent = percent;
                    ProgressChanged?.Invoke(percent / 100D);
                }
            }
        }

        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> HasExpectedHashAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            1024 * 128,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).Equals(_expectedSha256, StringComparison.OrdinalIgnoreCase);
    }

    private void Report(TaskState state, string message)
    {
        StateChanged?.Invoke(state, message);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
