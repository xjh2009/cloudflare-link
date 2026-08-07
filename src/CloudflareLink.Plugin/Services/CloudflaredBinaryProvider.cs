using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace CloudflareLink.Plugin.Services;

internal sealed class CloudflaredBinaryProvider
{
    internal const string Version = "2026.7.1";
    internal const string Sha256 = "ccb0756de288d3c2c076d19764ca53e0849a10f2dd9c23f8656ac42bdeb45001";

    private const string AssetName = "cloudflared-windows-amd64.exe";
    private static readonly Uri[] DownloadUris =
    [
        new($"https://github.com/cloudflare/cloudflared/releases/download/{Version}/{AssetName}"),
        new($"https://gh-proxy.org/https://github.com/cloudflare/cloudflared/releases/download/{Version}/{AssetName}")
    ];

    private readonly string _binaryPath;
    private readonly SemaphoreSlim _ensureLock = new(1, 1);
    private readonly Infrastructure.PluginLog _log;

    public CloudflaredBinaryProvider(string dataDirectory, Infrastructure.PluginLog log)
    {
        var toolDirectory = Path.Combine(dataDirectory, "tools", Version);
        Directory.CreateDirectory(toolDirectory);
        _binaryPath = Path.Combine(toolDirectory, "cloudflared.exe");
        _log = log;
    }

    public async Task<string> EnsureAsync(Action<string>? reportStatus, CancellationToken cancellationToken)
    {
        if (!Environment.Is64BitOperatingSystem)
            throw new PlatformNotSupportedException("cloudflared 官方 Windows 构建需要 64 位系统。");

        await _ensureLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            reportStatus?.Invoke($"正在检查 cloudflared {Version}...");
            if (await HasExpectedHashAsync(_binaryPath, cancellationToken).ConfigureAwait(false))
            {
                reportStatus?.Invoke($"cloudflared {Version} 已准备完成。");
                return _binaryPath;
            }

            foreach (var candidate in FindInstalledCandidates())
            {
                if (!await HasExpectedHashAsync(candidate, cancellationToken).ConfigureAwait(false))
                    continue;

                reportStatus?.Invoke("正在使用电脑中已有的 cloudflared...");
                var copyPath = _binaryPath + ".copying";
                File.Copy(candidate, copyPath, overwrite: true);
                File.Move(copyPath, _binaryPath, overwrite: true);
                _log.Info($"复用已安装的 cloudflared {Version}: {candidate}");
                reportStatus?.Invoke($"cloudflared {Version} 已准备完成。");
                return _binaryPath;
            }

            Exception? lastException = null;
            foreach (var uri in DownloadUris)
            {
                try
                {
                    await DownloadAsync(uri, reportStatus, cancellationToken).ConfigureAwait(false);
                    return _binaryPath;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    lastException = exception;
                    _log.Warning($"从 {uri.Host} 下载 cloudflared 失败: {exception.Message}");
                }
            }

            throw new InvalidOperationException("无法下载 cloudflared，请检查网络或 GitHub 访问设置。", lastException);
        }
        finally
        {
            _ensureLock.Release();
        }
    }

    private async Task DownloadAsync(Uri uri, Action<string>? reportStatus, CancellationToken cancellationToken)
    {
        reportStatus?.Invoke($"正在下载 cloudflared {Version}...");
        var temporaryPath = _binaryPath + ".download";
        TryDeleteFile(temporaryPath);
        var installed = false;
        try
        {
            using var httpClient = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("CloudflareLink", "1.0"));
            using var response = await httpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var totalLength = response.Content.Headers.ContentLength;
            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (var destination = new FileStream(
                             temporaryPath,
                             FileMode.Create,
                             FileAccess.Write,
                             FileShare.None,
                             1024 * 128,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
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
                            reportStatus?.Invoke($"正在下载 cloudflared {Version}... {percent}%");
                        }
                    }
                }

                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            reportStatus?.Invoke($"正在校验 cloudflared {Version}...");
            if (!await HasExpectedHashAsync(temporaryPath, cancellationToken).ConfigureAwait(false))
                throw new InvalidDataException("cloudflared SHA-256 校验失败，已删除下载文件。");

            File.Move(temporaryPath, _binaryPath, overwrite: true);
            installed = true;
            reportStatus?.Invoke($"cloudflared {Version} 已准备完成。");
            _log.Info($"cloudflared {Version} 下载并校验完成。");
        }
        finally
        {
            if (!installed)
                TryDeleteFile(temporaryPath);
        }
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
            // A later download attempt will retry cleanup.
        }
        catch (UnauthorizedAccessException)
        {
            // The original download error is more actionable than cleanup failure.
        }
    }

    private static IEnumerable<string> FindInstalledCandidates()
    {
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var explicitPath = Environment.GetEnvironmentVariable("CLOUDFLARED_PATH");
        if (!string.IsNullOrWhiteSpace(explicitPath))
            candidates.Add(explicitPath.Trim('"'));

        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "cloudflared", "cloudflared.exe"));
        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "cloudflared", "cloudflared.exe"));

        foreach (var pathDirectory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                candidates.Add(Path.Combine(pathDirectory.Trim('"'), "cloudflared.exe"));
            }
            catch (ArgumentException)
            {
                // Ignore malformed PATH entries.
            }
        }

        return candidates.Where(File.Exists);
    }

    private static async Task<bool> HasExpectedHashAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
            return false;

        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            1024 * 128,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).Equals(Sha256, StringComparison.OrdinalIgnoreCase);
    }
}
