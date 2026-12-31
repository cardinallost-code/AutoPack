using AutoPack;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

public static class ProxyChecks
{
    public static async Task<List<string>> Run(string directory)
    {
        var passed = new List<string>();
        void Check(bool ok, string caption)
        {
            if (!ok) throw new InvalidOperationException("代理检查失败：" + caption);
            passed.Add(caption);
        }

        var sandbox = Path.Combine(directory, "proxy-" + Guid.NewGuid().ToString("N"));
        var root = Directory.CreateDirectory(Path.Combine(sandbox, "打包")).FullName;
        var sibling = Directory.CreateDirectory(Path.Combine(sandbox, "自动解压处理工具")).FullName;
        var config = Path.Combine(sibling, "config.json");
        void WriteConfig(string proxy) =>
            File.WriteAllText(config, JsonSerializer.Serialize(new { naming = new { proxy_url = proxy } }));

        using (var handler = new ProxySettings().CreateHandler(root))
            Check(handler.UseProxy && handler.Proxy == null, "自动模式没有本地配置时沿用系统代理");
        WriteConfig("http://127.0.0.1:10809");
        using (var handler = new ProxySettings().CreateHandler(root))
            Check(handler.UseProxy && handler.Proxy is WebProxy { Address.Port: 10809 },
                "自动模式优先读取同级解压工具的本地代理");
        using (var handler = new ProxySettings("direct").CreateHandler(root))
            Check(!handler.UseProxy && handler.Proxy == null, "直连模式跳过系统代理和解压工具代理");
        WriteConfig("http://external.invalid:8080");
        using (var handler = new ProxySettings().CreateHandler(root))
            Check(handler.UseProxy && handler.Proxy == null, "自动模式忽略非本地代理配置");
        File.WriteAllText(config, "invalid config");
        using (var handler = new ProxySettings().CreateHandler(root))
            Check(handler.UseProxy && handler.Proxy == null, "自动模式兼容损坏的外部配置");

        var sample = new ProxySettings("custom", " 127.0.0.1:7890 ").Validated();
        Check(sample.Address == "http://127.0.0.1:7890" &&
            JsonSerializer.Deserialize<ProxySettings>(JsonSerializer.Serialize(sample)) == sample,
            "省略协议时按 HTTP 处理，代理设置可以保存和还原");
        Check(new ProxySettings("custom", "socks5://[::1]:1080").Validated().Address == "socks5://[::1]:1080" &&
            new ProxySettings("custom", "https://localhost:443/").Validated().Address == "https://localhost:443",
            "兼容 IPv6 本地回环地址和 localhost");
        string[] invalid = ["", "http://10.0.0.8:7890", "ftp://127.0.0.1:7890", "http://localhost:65536",
            "http://localhost:0", "http://localhost:", "http://localhost", "http://name:pw@127.0.0.1:7890", "socks5://127.0.0.1",
            "http://127.0.0.1:7890/not-a-proxy", "http://127.0.0.1:7890/?pw=test", "https://remote.invalid:1080"];
        foreach (var value in invalid)
        {
            try
            {
                using var ignored = new RjLookup(root, new ProxySettings("custom", value));
                throw new InvalidOperationException("无效的自定义代理被接受");
            }
            catch (IOException) { }
            if (new ProxySettings("auto", value).Validated().Address != "")
                throw new InvalidOperationException("切换模式后保存了无效地址");
        }
        Check(true, "自定义代理拒绝非本地地址、登录信息、非法协议和无效端口");

        // Accept only the proxy handshake on a private ephemeral loopback port.
        // Never establish a tunnel or contact an external service in this test.
        foreach (var scheme in new[] { "http", "socks5" })
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var settings = new ProxySettings("custom", $"{scheme}://127.0.0.1:{port}");
            using var handler = settings.CreateHandler(root);
            Check(handler.UseProxy && (handler.Proxy as WebProxy)?.Address == new Uri(settings.Address) &&
                !handler.UseCookies && !handler.AllowAutoRedirect, $"{scheme} 独立指定回环代理且禁用 Cookie 和跳转");
            using var lookup = new RjLookup(root, settings);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var pending = lookup.LookupAsync("RJ01700446", deadline.Token);
            using var peer = await listener.AcceptTcpClientAsync(deadline.Token);
            using var stream = peer.GetStream();
            if (scheme == "http")
            {
                using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
                var line = await reader.ReadLineAsync(deadline.Token);
                Check(line?.StartsWith("CONNECT www.dlsite.com:443 HTTP/", StringComparison.OrdinalIgnoreCase) == true,
                    "HTTP 代理收到指向 DLsite 官方 HTTPS 接口的连接请求");
            }
            else
            {
                var greeting = new byte[3];
                await stream.ReadExactlyAsync(greeting, deadline.Token);
                Check(greeting.SequenceEqual(new byte[] { 5, 1, 0 }), "SOCKS5 代理收到无凭据的连接请求");
            }
            deadline.Cancel();
            try
            {
                await pending.WaitAsync(TimeSpan.FromSeconds(4));
                throw new InvalidOperationException("连接测试未按要求取消");
            }
            catch (OperationCanceledException) { passed.Add($"{scheme} 连接等待时可取消"); }
        }
        return passed;
    }
}
