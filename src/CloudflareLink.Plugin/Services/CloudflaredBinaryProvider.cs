using System.Security.Cryptography;
using PCL.Core.App.Tasks;

namespace CloudflareLink.Plugin.Services;

internal sealed class CloudflaredBinaryProvider
{
    internal const string Version = "2026.7.1";
    internal const string Sha256 = "ccb0756de288d3c2c076d19764ca53e0849a10f2dd9c23f8656ac42bdeb45001";

    private const string AssetName = "cloudflared-windows-amd64.exe";
    private static readonly Uri DownloadUri =
        new($"https://github.com/cloudflare/cloudflared/releases/download/{Version}/{AssetName}");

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

            reportStatus?.Invoke($"正在通过 PCL 任务中心下载 cloudflared {Version}...");
            var downloadTask = new CloudflaredDownloadTask(
                DownloadUri,
                _binaryPath + ".download",
                _binaryPath,
                Sha256,
                _log);
            TaskCenter.Register(downloadTask);
            if (await downloadTask.WaitForResultAsync().ConfigureAwait(false))
            {
                reportStatus?.Invoke($"cloudflared {Version} 已准备完成。");
                return _binaryPath;
            }

            throw new InvalidOperationException("无法下载 cloudflared，请检查网络或 GitHub 访问设置。");
        }
        finally
        {
            _ensureLock.Release();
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
