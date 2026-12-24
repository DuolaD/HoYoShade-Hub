using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;

namespace HoYoShadeHub.Core.Networking;

public enum NetworkInterferenceAction
{
    None,

    /// <summary>Suggest DoH + ECH, do not change anything.</summary>
    Suggest,

    /// <summary>Use DoH + ECH for this run, then ask whether to keep it.</summary>
    Switch,

    /// <summary>The network is likely censored and GitHub cannot be reached, but DoH + ECH does not help: only tell the user.</summary>
    Unresolved,
}


public enum DnsCheckResult
{
    /// <summary>Not checked (the site was reachable, or a proxy resolves names) or no conclusion.</summary>
    Unknown,

    Genuine,

    /// <summary>The system DNS gives no answer, a placeholder, or another network than the DoH providers.</summary>
    Tampered,
}


/// <summary>What was found out about the system and the network. Input of <see cref="NetworkInterferenceDetector.Evaluate"/>.</summary>
public sealed record NetworkInterferenceSignals
{
    /// <summary>Windows ID of the local time zone.</summary>
    public string? TimeZoneId { get; init; }

    /// <summary>"Country or region" of the Windows settings.</summary>
    public string? SystemRegion { get; init; }

    /// <summary>Region of the address the app reaches the internet from; null if the lookup failed.</summary>
    public string? ExitRegion { get; init; }

    public bool HasSystemProxy { get; init; }

    /// <summary>
    /// The system DNS maps GitHub to a local address: a proxy in TUN mode (fake IP) or a local accelerator
    /// (hosts file). Only means something while GitHub is reachable: a filtering DNS returns such addresses too.
    /// </summary>
    public bool HasLocalRedirect { get; init; }

    /// <summary>Every GitHub site answered over the normal connection.</summary>
    public bool IsGitHubReachable { get; init; }

    public DnsCheckResult GitHubDns { get; init; }
}


/// <param name="Reasons">The parts of <paramref name="Score"/>, for the log.</param>
public sealed record NetworkInterferenceScore(int Score, NetworkInterferenceAction Action, IReadOnlyList<string> Reasons);


/// <param name="Provider">
/// A provider confirmed to work, for <see cref="NetworkInterferenceAction.Suggest"/> and
/// <see cref="NetworkInterferenceAction.Switch"/>; otherwise null.
/// </param>
public sealed record NetworkInterferenceResult(NetworkInterferenceAction Action, DohProvider? Provider)
{
    public static readonly NetworkInterferenceResult None = new(NetworkInterferenceAction.None, null);

    /// <summary>Every GitHub site answered over the normal connection. False too if the check did not run.</summary>
    public bool IsGitHubReachable { get; init; }
}


/// <summary>
/// Finds out whether the user is likely on a censored network without a proxy, and whether DoH + ECH helps there.
/// <para>
/// The time zone and the region setting tell where the user is: hardly anyone changes them, even with a proxy on.
/// The exit address, the proxy and the GitHub test tell what the connection looks like now. Only both together
/// tell apart a user who needs help from one who already has a proxy.
/// </para>
/// </summary>
public static class NetworkInterferenceDetector
{
    public const int SuggestScore = 50;

    public const int SwitchScore = 80;

    private const string ExitRegionUrl = "https://www.cloudflare.com/cdn-cgi/trace";

    // The page Windows itself uses to tell whether there is internet access. Plain HTTP, reachable on censored networks.
    private const string ConnectivityUrl = "http://www.msftconnecttest.com/connecttest.txt";

    private const string ConnectivityAnswer = "Microsoft Connect Test";

    // raw.githubusercontent.com is DohService.TamperCheckHost: the providers' answers for it are known.
    private static readonly string[] GitHubUrls =
    [
        "https://github.com/favicon.ico",
        $"https://{DohService.TamperCheckHost}/favicon.ico",
    ];

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

    // DoH + ECH needs more round trips (DoH lookups, then a curl process), and must not be rejected for being slow.
    private static readonly TimeSpan VerifyTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Log output (isWarning, message); the Core library has no logger of its own.</summary>
    public static event Action<bool, string>? Log;


    /// <summary>
    /// Runs the whole check. Contacts GitHub and Cloudflare, and the DoH providers only if the score calls for it.
    /// Changes no setting.
    /// </summary>
    /// <param name="preferredProvider">The provider the user chose; null to take the best one.</param>
    public static async Task<NetworkInterferenceResult> DetectAsync(DohProvider? preferredProvider, CancellationToken cancellationToken = default)
    {
        string? exitRegion;
        bool[] reachable;
        using (var client = CreateClient(DohService.CreateSocketsHttpHandler(enabled: false, enableEch: false)))
        {
            var exitRegionTask = GetExitRegionAsync(client, cancellationToken);
            reachable = await Task.WhenAll(GitHubUrls.Select(url => IsReachableTwiceAsync(client, url, cancellationToken)));
            exitRegion = await exitRegionTask;
        }

        bool hasSystemProxy = HasSystemProxy();
        IPAddress[] systemAddresses = await ResolveBySystemDnsAsync(cancellationToken);
        var signals = new NetworkInterferenceSignals
        {
            TimeZoneId = TimeZoneInfo.Local.Id,
            SystemRegion = GetSystemRegion(),
            ExitRegion = exitRegion,
            HasSystemProxy = hasSystemProxy,
            HasLocalRedirect = systemAddresses.Any(IsLocalRedirectAddress),
            IsGitHubReachable = reachable.All(x => x),
        };

        // Best case for the DNS check: without it there is no need to contact the providers when nothing would come of it.
        if (Evaluate(signals with { GitHubDns = DnsCheckResult.Tampered }).Action is NetworkInterferenceAction.None)
        {
            WriteResult(signals, Evaluate(signals), "no action");
            return new(NetworkInterferenceAction.None, null) { IsGitHubReachable = signals.IsGitHubReachable };
        }

        var refresh = DohAutoSelector.RefreshAsync();
        using (cancellationToken.Register(DohAutoSelector.CancelRefreshWhileInactive))
        {
            await refresh.WaitAsync(cancellationToken);
        }
        var results = DohAutoSelector.LastResults;
        IReadOnlyList<DohProvider> ranking = results is null ? [] : DohAutoSelector.Rank(results, requireEch: true, out _);

        // With a valid certificate from the site, the address was right: only check the DNS when the site failed.
        // Behind a system proxy the proxy resolves names, so the system DNS does not matter.
        if (!reachable[1] && !hasSystemProxy && ranking.Count > 0)
        {
            var genuine = ranking.SelectMany(p => results![p].TamperCheckAddresses).ToArray();
            signals = signals with { GitHubDns = CompareDns(systemAddresses, genuine) };
        }

        var score = Evaluate(signals);
        if (score.Action is NetworkInterferenceAction.None)
        {
            WriteResult(signals, score, "no action");
            return new(NetworkInterferenceAction.None, null) { IsGitHubReachable = signals.IsGitHubReachable };
        }

        // Never offer something that does not work, or does not help, on this network.
        var candidates = preferredProvider is { } p0 ? ranking.Where(p => p == p0).Concat(ranking.Where(p => p != p0)) : ranking;
        string[] targets = signals.IsGitHubReachable ? GitHubUrls : GitHubUrls.Where((_, i) => !reachable[i]).ToArray();
        foreach (var provider in candidates.Take(3))
        {
            using var client = CreateClient(DohService.CreateSocketsHttpHandler(provider, enabled: true, enableEch: true));
            var works = await Task.WhenAll(targets.Select(url => IsReachableAsync(client, url, VerifyTimeout, cancellationToken)));
            // GitHub reachable: nothing may break. GitHub not reachable: at least one blocked site must work now.
            if (signals.IsGitHubReachable ? works.All(x => x) : works.Any(x => x))
            {
                WriteResult(signals, score, $"{score.Action} with {provider}");
                return new(score.Action, provider) { IsGitHubReachable = signals.IsGitHubReachable };
            }
        }

        if (signals.IsGitHubReachable)
        {
            WriteResult(signals, score, "no action: DoH + ECH does not work on this network, but GitHub does");
            return new(NetworkInterferenceAction.None, null) { IsGitHubReachable = true };
        }

        // Without any internet access GitHub cannot be reached either: that is not censorship.
        bool isOnline = exitRegion is not null
            || results?.Values.Any(x => x.Latency.Status is DohLatencyStatus.Ok) is true
            || await HasInternetAccessAsync(cancellationToken);
        if (!isOnline)
        {
            WriteResult(signals, score, "no action: no internet access");
            return NetworkInterferenceResult.None;
        }

        WriteResult(signals, score, "tell the user: DoH + ECH does not help on this network");
        return new(NetworkInterferenceAction.Unresolved, null);
    }


    /// <summary>Scores the signals. Pure function of its input, so it can be tested without a network.</summary>
    public static NetworkInterferenceScore Evaluate(NetworkInterferenceSignals signals)
    {
        int score = 0;
        var reasons = new List<string>();
        void Add(int points, string reason)
        {
            score += points;
            reasons.Add($"{points:+0;-0} {reason}");
        }

        var region = CensorshipRegions.Locate(signals.TimeZoneId, signals.SystemRegion, out bool isSharedOnly);
        if (region is not null)
        {
            Add(region.Level is CensorshipLevel.Severe ? 40 : 25, "time zone");
        }
        else if (isSharedOnly)
        {
            Add(10, "shared time zone");
        }

        var exitLevel = CensorshipRegions.GetLevel(signals.ExitRegion);
        if (string.IsNullOrWhiteSpace(signals.ExitRegion))
        {
            Add(10, "exit region unknown");
        }
        else if (exitLevel is not CensorshipLevel.None)
        {
            Add(exitLevel is CensorshipLevel.Severe ? 30 : 20, "exit region");
        }
        else if (region is not null)
        {
            Add(-60, "exit region differs from time zone (proxy or VPN)");
        }

        if (signals.IsGitHubReachable && (signals.HasSystemProxy || signals.HasLocalRedirect))
        {
            // Split tunneling: only blocked sites go through the proxy, so the exit region still looks local.
            Add(-60, "GitHub works through a proxy");
        }
        else if (signals.HasSystemProxy)
        {
            Add(-20, "system proxy");
        }

        if (!signals.IsGitHubReachable)
        {
            Add(25, "GitHub unreachable");
            if (signals.GitHubDns is DnsCheckResult.Tampered)
            {
                Add(40, "GitHub DNS answer tampered");
            }
        }

        var action = score switch
        {
            >= SwitchScore => NetworkInterferenceAction.Switch,
            >= SuggestScore => NetworkInterferenceAction.Suggest,
            _ => NetworkInterferenceAction.None,
        };
        return new(score, action, reasons);
    }


    /// <param name="genuine">Addresses the DoH providers agree on.</param>
    public static DnsCheckResult CompareDns(IReadOnlyCollection<IPAddress> systemAddresses, IReadOnlyCollection<IPAddress> genuine)
    {
        if (genuine.Count == 0)
        {
            return DnsCheckResult.Unknown;
        }
        if (systemAddresses.Count == 0 || systemAddresses.Any(DohAutoSelector.IsPlaceholderAddress))
        {
            return DnsCheckResult.Tampered;
        }

        // The providers were only asked for IPv4 addresses.
        var ipv4 = systemAddresses.Select(a => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a)
            .Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            .ToArray();
        if (ipv4.Length == 0)
        {
            return DnsCheckResult.Unknown;
        }

        var networks = genuine.Select(DohAutoSelector.GetNetworkKey).ToHashSet();
        return ipv4.Any(a => networks.Contains(DohAutoSelector.GetNetworkKey(a))) ? DnsCheckResult.Genuine : DnsCheckResult.Tampered;
    }


    /// <summary>Loopback (local accelerators), or 198.18.0.0/15 (the usual fake IP range of proxies in TUN mode).</summary>
    public static bool IsLocalRedirectAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        if (IPAddress.IsLoopback(address))
        {
            return true;
        }
        byte[] b = address.GetAddressBytes();
        return b.Length == 4 && b[0] == 198 && (b[1] & 0xFE) == 18;
    }


    private static HttpClient CreateClient(HttpMessageHandler handler)
    {
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.Add("User-Agent", "HoYoShadeHub");
        return client;
    }


    /// <summary>One failure may be chance: only two in a row count.</summary>
    private static async Task<bool> IsReachableTwiceAsync(HttpClient client, string url, CancellationToken cancellationToken)
    {
        return await IsReachableAsync(client, url, RequestTimeout, cancellationToken)
            || await IsReachableAsync(client, url, RequestTimeout, cancellationToken);
    }


    /// <summary>Any HTTP answer counts, whatever its status: the certificate proves it came from the site.</summary>
    private static async Task<bool> IsReachableAsync(HttpClient client, string url, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        try
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            return true;
        }
        catch when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }


    private static async Task<bool> HasInternetAccessAsync(CancellationToken cancellationToken)
    {
        using var client = CreateClient(DohService.CreateSocketsHttpHandler(enabled: false, enableEch: false));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(RequestTimeout);
        try
        {
            // The text is compared because the login page of a public Wi-Fi answers any address.
            return (await client.GetStringAsync(ConnectivityUrl, cts.Token)).Contains(ConnectivityAnswer, StringComparison.Ordinal);
        }
        catch when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }


    private static async Task<string?> GetExitRegionAsync(HttpClient client, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(RequestTimeout);
        try
        {
            return ParseExitRegion(await client.GetStringAsync(ExitRegionUrl, cts.Token));
        }
        catch when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }


    /// <summary>Only takes the region (loc=XX) from the answer; the address in it is neither kept nor logged.</summary>
    internal static string? ParseExitRegion(string trace)
    {
        string? region = trace.Split('\n').Select(x => x.Trim())
            .FirstOrDefault(x => x.StartsWith("loc=", StringComparison.Ordinal))?["loc=".Length..].ToUpperInvariant();
        // XX: unknown to Cloudflare.
        return region is { Length: 2 } and not "XX" ? region : null;
    }


    private static bool HasSystemProxy()
    {
        try
        {
            var uri = new Uri(GitHubUrls[0]);
            return HttpClient.DefaultProxy.GetProxy(uri) is { } proxy && proxy != uri;
        }
        catch
        {
            return false;
        }
    }


    private static async Task<IPAddress[]> ResolveBySystemDnsAsync(CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(RequestTimeout);
        try
        {
            return await Dns.GetHostAddressesAsync(DohService.TamperCheckHost, cts.Token);
        }
        catch when (!cancellationToken.IsCancellationRequested)
        {
            return [];
        }
    }


    private static string? GetSystemRegion()
    {
        try
        {
            var buffer = new char[16];
            int length = GetUserDefaultGeoName(buffer, buffer.Length);
            return length > 1 ? new string(buffer, 0, length - 1) : null;
        }
        catch
        {
            return null;
        }
    }


    /// <summary>The "country or region" setting (not the regional format, which follows the display language).</summary>
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int GetUserDefaultGeoName([Out] char[] geoName, int geoNameCount);


    private static void WriteResult(NetworkInterferenceSignals signals, NetworkInterferenceScore score, string conclusion)
    {
        try
        {
            Log?.Invoke(false, $"Network check: score {score.Score} ({string.Join(", ", score.Reasons)}), system proxy: {signals.HasSystemProxy}, "
                + $"local redirect: {signals.HasLocalRedirect}, GitHub reachable: {signals.IsGitHubReachable}, GitHub DNS: {signals.GitHubDns}. Result: {conclusion}.");
        }
        catch
        {
        }
    }
}
