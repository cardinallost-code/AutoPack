using System.Net;
using System.Text.Json;

namespace AutoPack;

public sealed record ProxySettings(string Mode = "auto", string Address = "")
{
    public ProxySettings Validated()
    {
        if (Mode is not ("auto" or "direct" or "custom"))
            throw new IOException("代理模式无效，请在网络设置中重新选择。");
        var endpoint = LocalEndpoint(Address);
        if (Mode == "custom" && endpoint == null)
            throw new IOException("请填写本机 HTTP 或 SOCKS5 地址和有效端口，不能包含账号、密码或路径。");

        // Retain the last valid local endpoint when switching modes. Never save arbitrary input.
        return this with { Address = endpoint == null ? "" : $"{endpoint.Scheme}://{endpoint.Host}:{endpoint.Port}" };
    }

    public HttpClientHandler CreateHandler(string root)
    {
        var settings = Validated();
        var endpoint = settings.Mode switch
        {
            "auto" => ReadSiblingProxy(root),
            "custom" => new Uri(settings.Address),
            _ => null
        };
        return new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
            // A null proxy alone would still allow the OS proxy in direct mode.
            UseProxy = settings.Mode != "direct",
            Proxy = endpoint == null ? null : new WebProxy(endpoint)
        };
    }

    private static Uri? LocalEndpoint(string? value, bool fromConfig = false)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var address = value.Trim();
        if (!fromConfig && !address.Contains("://", StringComparison.Ordinal)) address = "http://" + address;
        // Check the raw authority too. Uri normalizes a trailing colon to the default HTTP port.
        if (!fromConfig)
        {
            var endpoint = address.AsSpan().TrimEnd('/');
            int colon = endpoint.LastIndexOf(':');
            if (colon < 0 || !ushort.TryParse(endpoint[(colon + 1)..], out var port) || port == 0) return null;
        }
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https" or "socks5") || !uri.IsLoopback ||
            uri.Port <= 0 || uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0) return null;
        if (uri.HostNameType == UriHostNameType.Dns && !uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return null;
        return uri;
    }

    private static Uri? ReadSiblingProxy(string root)
    {
        var parent = Directory.GetParent(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)));
        if (parent == null) return null;
        string config = Path.Combine(parent.FullName, "自动解压处理工具", "config.json");
        if (!File.Exists(config)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(config));
            if (doc.RootElement.TryGetProperty("naming", out var naming)
                && naming.TryGetProperty("proxy_url", out var field) && field.ValueKind == JsonValueKind.String)
                return LocalEndpoint(field.GetString(), fromConfig: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
        return null; // Auto mode falls back to the system proxy.
    }
}
