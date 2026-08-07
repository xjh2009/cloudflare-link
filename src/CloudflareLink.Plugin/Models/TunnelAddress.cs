using System.Text.RegularExpressions;

namespace CloudflareLink.Plugin.Models;

internal sealed record TunnelAddress(string Code)
{
    private static readonly Regex CodePattern = new(
        "^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public string Hostname => $"{Code}.trycloudflare.com";

    public static TunnelAddress Parse(string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
            throw new ArgumentException("请输入联机码。", nameof(rawValue));

        var value = rawValue.Trim().ToLowerInvariant();
        if (Uri.TryCreate(value, UriKind.Absolute, out var absoluteUri))
            value = absoluteUri.Host;

        value = value.TrimEnd('.');
        const string suffix = ".trycloudflare.com";
        if (value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            value = value[..^suffix.Length];

        if (!CodePattern.IsMatch(value))
            throw new ArgumentException("联机码格式无效，只需填写 xxx.trycloudflare.com 中的 xxx。", nameof(rawValue));

        return new TunnelAddress(value);
    }

    public static bool TryParse(string? rawValue, out TunnelAddress? address)
    {
        try
        {
            address = Parse(rawValue);
            return true;
        }
        catch (ArgumentException)
        {
            address = null;
            return false;
        }
    }
}

