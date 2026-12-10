using System;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;

namespace HoYoShadeHub.Helpers;

/// <summary>
/// Manages launcher update proxy server selection.
/// <para>
/// Server indexes (same numbering as the launcher update download server list, which has no GitHub entry):
/// 1 = Cloudflare (direct, <see cref="CloudflareDirectHost"/>), 2 = Tencent Cloud proxies, 3 = Alibaba Cloud proxies.
/// </para>
/// </summary>
public class LauncherUpdateProxyManager
{
    /// <summary>
    /// Origin the launcher update files are served from (server 1, used without a proxy).
    /// </summary>
    public const string CloudflareDirectHost = "https://cdn.cf.storage.hub.hoyosha.de";

    // Tencent Cloud proxy URLs.
    // Proxied download links; the backend they proxy is https://cdn.cf.storage.hub.hoyosha.de/release
    private static readonly string[] TencentCloudProxies = new[]
    {
        "https://cdn.green.sea.12ae.tx.storage.hub.hoyosha.de",
        "https://cdn.jolly.snowflake.cd46.tx.storage.hub.hoyosha.de",
        "https://cdn.bold.wood.c623.tx.storage.hub.hoyosha.de"
    };

    // Alibaba Cloud proxy URLs.
    // Proxied download links; the backend they proxy is https://cdn.cf.storage.hub.hoyosha.de/release
    private static readonly string[] AlibabaCloudProxies = new[]
    {
        "https://cdn.bold.wood.c623.ali.storage.hub.hoyosha.de",
        "https://cdn.jolly.snowflake.cd46.ali.storage.hub.hoyosha.de",
        "https://cdn.steep.pond.0c55.ali.storage.hub.hoyosha.de"
    };


    /// <summary>
    /// Get proxy URL for the specified download server
    /// </summary>
    /// <param name="serverIndex">Server index from the launcher update DownloadServers list (1 = Cloudflare direct, 2 = Tencent, 3 = Alibaba)</param>
    /// <returns>Proxy URL, or null for Cloudflare direct (and for unknown indexes)</returns>
    public static string? GetProxyUrl(int serverIndex)
    {
        return serverIndex switch
        {
            1 => null, // Cloudflare (Direct)
            2 => GetRandomProxy(TencentCloudProxies),
            3 => GetRandomProxy(AlibabaCloudProxies),
            _ => null
        };
    }

    /// <summary>
    /// Get all proxy URLs for a specific cloud provider
    /// </summary>
    /// <param name="serverIndex">2 = Tencent, 3 = Alibaba; any other index (including 1, Cloudflare direct) has no proxies</param>
    public static string[] GetAllProxiesForServer(int serverIndex)
    {
        return serverIndex switch
        {
            2 => TencentCloudProxies,
            3 => AlibabaCloudProxies,
            _ => Array.Empty<string>()
        };
    }

    /// <summary>
    /// Ping a launcher update download server to measure latency, checking the hosts the launcher update really
    /// downloads from: the Cloudflare origin for server 1, every proxy node of the group for servers 2 and 3
    /// (fastest answer wins, see <see cref="CloudProxyManager"/>).
    /// </summary>
    /// <param name="serverIndex">1 = Cloudflare direct, 2 = Tencent, 3 = Alibaba</param>
    /// <param name="httpClient">HttpClient</param>
    /// <returns>Latency in milliseconds of the fastest host, or -1 if none answered</returns>
    public static Task<long> PingServerAsync(int serverIndex, HttpClient httpClient)
    {
        string[] pingUrls = serverIndex == 1
            ? [$"{CloudflareDirectHost}/success.html"]
            : GetAllProxiesForServer(serverIndex).Select(proxy => $"{proxy.TrimEnd('/')}/success.html/").ToArray();
        return CloudProxyManager.PingFastestAsync(pingUrls, httpClient);
    }

    /// <summary>
    /// Get a random proxy from the array
    /// </summary>
    private static string? GetRandomProxy(string[] proxies)
    {
        if (proxies.Length == 0)
        {
            return null;
        }

        int index = Random.Shared.Next(proxies.Length);
        return proxies[index];
    }
}
