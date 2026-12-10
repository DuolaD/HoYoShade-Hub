using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace HoYoShadeHub.Helpers;

/// <summary>
/// Manages cloud proxy selection and fallback logic for downloading
/// </summary>
public class CloudProxyManager
{
    // Cloudflare proxy URLs
    private static readonly string[] CloudflareProxies = new[]
    {
        "https://hoyoshadehub-glasses.pages.dev",
        "https://cdn.autumn.recipe.2dcd.cf.storage.hub.hoyosha.de",
        "https://cdn.delicate.meadow.be18.cf.storage.hub.hoyosha.de",
        "https://cdn.weathered.wave.q2c3.cf.storage.hub.hoyosha.de"
    };

    // Tencent Cloud proxy URLs
    private static readonly string[] TencentCloudProxies = new[]
    {
        "https://cdn.green.sea.12ae.tx.storage.hub.hoyosha.de",
        "https://cdn.jolly.snowflake.cd46.tx.storage.hub.hoyosha.de",
        "https://cdn.bold.wood.c623.tx.storage.hub.hoyosha.de"
    };

    // Alibaba Cloud proxy URLs
    private static readonly string[] AlibabaCloudProxies = new[]
    {
        "https://cdn.bold.wood.c623.ali.storage.hub.hoyosha.de",
        "https://cdn.jolly.snowflake.cd46.ali.storage.hub.hoyosha.de",
        "https://cdn.steep.pond.0c55.ali.storage.hub.hoyosha.de"
    };

    /// <summary>
    /// Get proxy URL prefix for the specified download server
    /// </summary>
    /// <param name="serverIndex">Server index from DownloadServers list (0=GitHub, 1=Cloudflare, 2=Tencent, 3=Alibaba)</param>
    /// <returns>Proxy URL prefix or null if using GitHub direct</returns>
    public static string? GetProxyUrl(int serverIndex)
    {
        return serverIndex switch
        {
            0 => null, // GitHub (Direct)
            1 => GetRandomProxy(CloudflareProxies),
            2 => GetRandomProxy(TencentCloudProxies),
            3 => GetRandomProxy(AlibabaCloudProxies),
            _ => null
        };
    }

    /// <summary>
    /// Apply proxy URL to the original URL
    /// </summary>
    /// <param name="originalUrl">Original URL to download</param>
    /// <param name="proxyUrl">Proxy URL prefix</param>
    /// <returns>Proxied URL or original URL if proxy is null</returns>
    public static string ApplyProxy(string originalUrl, string? proxyUrl)
    {
        if (string.IsNullOrWhiteSpace(proxyUrl))
        {
            return originalUrl;
        }

        return $"{proxyUrl.TrimEnd('/')}/{originalUrl.TrimStart('/')}";
    }

    /// <summary>
    /// Get all proxy URLs for a specific cloud provider
    /// </summary>
    /// <param name="serverIndex">Server index (1=Cloudflare, 2=Tencent, 3=Alibaba)</param>
    /// <returns>Array of proxy URLs</returns>
    public static string[] GetAllProxiesForServer(int serverIndex)
    {
        return serverIndex switch
        {
            1 => CloudflareProxies,
            2 => TencentCloudProxies,
            3 => AlibabaCloudProxies,
            _ => Array.Empty<string>()
        };
    }

    /// <summary>
    /// Get the fallback sequence for Auto Select mode
    /// </summary>
    public static int[] GetAutoSelectFallbackSequence(bool isLauncherUpdate)
    {
        if (isLauncherUpdate)
        {
            // Launcher Update: Cloudflare -> Tencent -> Alibaba
            return new[] { 1, 2, 3 };
        }
        else
        {
            // HoYoShade/ReShade: GitHub -> Tencent -> Random(Cloudflare, Alibaba)
            var sequence = new List<int> { 0, 2 };
            if (Random.Shared.Next(2) == 0)
            {
                sequence.Add(1);
                sequence.Add(3);
            }
            else
            {
                sequence.Add(3);
                sequence.Add(1);
            }
            return sequence.ToArray();
        }
    }

    /// <summary>
    /// Ping the download server to measure latency.
    /// <para>
    /// For a proxy group every node is pinged at the same time and the fastest answer is returned, so the group
    /// counts as reachable as long as one of its nodes is (downloads try all nodes of a group in random order).
    /// Auto Select skips a whole group on -1, which used to happen whenever only the first node was down.
    /// </para>
    /// </summary>
    /// <param name="serverIndex">Server index</param>
    /// <param name="httpClient">HttpClient</param>
    /// <returns>Latency in milliseconds of the fastest node, or -1 if no node answered</returns>
    public static async Task<long> PingServerAsync(int serverIndex, HttpClient httpClient)
    {
        string[] pingUrls;
        if (serverIndex == 0) // GitHub Direct
        {
            pingUrls = ["https://github.com/favicon.ico"];
        }
        else
        {
            // /success.html/ on each proxy node, to avoid 403 Forbidden
            pingUrls = GetAllProxiesForServer(serverIndex)
                .Select(proxy => $"{proxy.TrimEnd('/')}/success.html/")
                .ToArray();
        }

        return await PingFastestAsync(pingUrls, httpClient);
    }

    /// <summary>
    /// Pings all URLs at the same time and returns the latency of the first one that answers, or -1 if none does.
    /// </summary>
    internal static async Task<long> PingFastestAsync(string[] pingUrls, HttpClient httpClient)
    {
        if (pingUrls.Length == 0)
        {
            return -1;
        }

        // The first node that answers is the fastest one: return its latency right away and cancel the others,
        // instead of waiting for the slowest node (or its 10 s timeout).
        using var raceCts = new CancellationTokenSource();
        var pending = pingUrls.Select(url => PingUrlAsync(url, httpClient, raceCts.Token)).ToList();
        try
        {
            while (pending.Count > 0)
            {
                var finished = await Task.WhenAny(pending);
                pending.Remove(finished);
                long ms = await finished; // PingUrlAsync never throws
                if (ms >= 0)
                {
                    return ms;
                }
            }
            return -1;
        }
        finally
        {
            raceCts.Cancel();
        }
    }

    private static async Task<long> PingUrlAsync(string pingUrl, HttpClient httpClient, CancellationToken cancellationToken)
    {
        try
        {
            // GET is safer than HEAD for just a quick success.html
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            using var request = new HttpRequestMessage(HttpMethod.Get, pingUrl);
            // Disable keep-alive to avoid connection reuse skewing the latency
            request.Headers.ConnectionClose = true;
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            stopwatch.Stop();

            if (response.IsSuccessStatusCode || response.StatusCode == System.Net.HttpStatusCode.NotFound || response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                return stopwatch.ElapsedMilliseconds;
            }
            return -1;
        }
        catch
        {
            return -1;
        }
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
