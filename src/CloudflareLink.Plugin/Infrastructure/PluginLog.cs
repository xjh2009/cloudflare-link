using PCL.Core.Logging;

namespace CloudflareLink.Plugin.Infrastructure;

internal sealed class PluginLog
{
    public const string ModuleName = "CloudflareLink";

    public void Info(string message) => LogWrapper.Info(ModuleName, message);

    public void Warning(string message) => LogWrapper.Warn(ModuleName, message);

    public void Error(string message, Exception? exception = null)
    {
        LogWrapper.Error(exception, ModuleName, message);
    }

    public void ProcessLine(string stream, string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;

        var message = $"[cloudflared/{stream}] {line.Trim()}";
        if (line.Contains(" ERR ", StringComparison.OrdinalIgnoreCase)
            || line.StartsWith("ERR ", StringComparison.OrdinalIgnoreCase))
        {
            LogWrapper.Warn(ModuleName, message);
            return;
        }

        LogWrapper.Debug(ModuleName, message);
    }
}
