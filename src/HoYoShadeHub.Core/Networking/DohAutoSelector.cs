using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace HoYoShadeHub.Core.Networking;

/// <summary>
/// The "Auto" DoH provider: picks the provider <see cref="DohService"/> uses and keeps it current.
/// <para>
/// A provider qualifies when (a) it answers DoH queries, (b) its answer for <see cref="DohService.TamperCheckHost"/>
/// agrees with most other providers and holds no placeholder address (0.0.0.0, 127.0.0.1, private ranges, ...), and
/// (c) with ECH on, it returns the ECH config of <see cref="DohService.EchCheckHost"/>. The qualified providers are
/// ranked by latency; the first one is used, unless the one in use still qualifies and is not clearly slower (see
/// <see cref="PreferCurrent"/>). Latency alone is not enough: in censored networks the nearest providers
/// are often local ones that filter answers or strip ECH records.
/// </para>
/// <para>
/// The choice is saved, and measured again on every start (the network may have changed while the app was closed),
/// every <see cref="CacheLifetime"/> while running and when the network changes, always in the background: until a measurement ends, the cached choice is used, or Cloudflare when there is none.
/// When the provider in use fails <see cref="FailoverThreshold"/> times in a row, the next one in the ranking is used.
/// </para>
/// Only the main app enables this; the RPC process receives the provider that was chosen.
/// </summary>
public static class DohAutoSelector
{
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromHours(6);

    /// <summary>Consecutive failed DoH queries of the provider in use before switching to the next one.</summary>
    public const int FailoverThreshold = 3;

    public const DohProvider FallbackProvider = DohProvider.Cloudflare;

    private static readonly TimeSpan NetworkChangeDelay = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan MinRefreshInterval = TimeSpan.FromMinutes(1);

    private static readonly object _lock = new();

    // All guarded by _lock.
    private static bool _enabled;
    private static bool _active; // _enabled, and DoH is on
    private static DohProvider? _selected;
    private static DateTimeOffset _selectedAt;
    private static IReadOnlyList<DohProvider> _ranking = [];
    private static IReadOnlyDictionary<DohProvider, DohProbeResult>? _lastResults;
    private static DateTimeOffset _lastResultsAt;
    private static int _consecutiveFailures;
    private static Task? _refreshTask;
    private static bool _refreshPending;
    private static DateTimeOffset _lastRefreshStartedAt = DateTimeOffset.MinValue;
    private static CancellationTokenSource? _refreshCts;
    private static Timer? _expiryTimer;
    private static Timer? _networkChangeTimer;

    /// <summary>Replaced by tests: probes one provider.</summary>
    internal static Func<DohProvider, CancellationToken, Task<DohProbeResult>> ProbeFunc = DohService.ProbeProviderAsync;

    /// <summary>Replaced by tests: the current time.</summary>
    internal static Func<DateTimeOffset> Now = () => DateTimeOffset.UtcNow;


    /// <summary>
    /// Raised when the choice, the ranking or the measuring state changed (on a background thread).
    /// The app saves the choice here (see <see cref="Initialize"/>) and refreshes what it shows.
    /// </summary>
    public static event EventHandler? StateChanged;

    /// <summary>Log output (isWarning, message); the Core library has no logger of its own.</summary>
    public static event Action<bool, string>? Log;


    /// <summary>
    /// The Auto setting: while true, the choice drives <see cref="DohService.Provider"/>. Auto is the default, so
    /// providers are only measured while DoH is on as well (<see cref="DohService.Enabled"/>): without DoH the app
    /// has no reason to contact them.
    /// </summary>
    public static bool Enabled
    {
        get { lock (_lock) return _enabled; }
        set
        {
            lock (_lock)
            {
                if (_enabled == value)
                {
                    return;
                }
                _enabled = value;
            }

            if (value)
            {
                // The saved choice is only a starting point, however recent: network changes are not seen while this
                // is off or the app is closed.
                DohService.Provider = Selected ?? FallbackProvider;
            }
            UpdateActive();
            RaiseStateChanged();
        }
    }


    /// <summary>Called by <see cref="DohService.Enabled"/> after it changed.</summary>
    internal static void OnDohEnabledChanged() => UpdateActive();


    /// <summary>Starts (with a measurement) or stops keeping the choice current, see <see cref="Enabled"/>.</summary>
    private static void UpdateActive()
    {
        bool active;
        lock (_lock)
        {
            active = _enabled && DohService.Enabled;
            if (_active == active)
            {
                return;
            }

            _active = active;
            if (active)
            {
                NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
                _consecutiveFailures = 0;
                ScheduleExpiryLocked();
            }
            else
            {
                NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
                _refreshCts?.Cancel();
                _expiryTimer?.Dispose();
                _expiryTimer = null;
                _networkChangeTimer?.Dispose();
                _networkChangeTimer = null;
            }
        }

        if (active)
        {
            _ = RefreshAsync();
        }
    }


    /// <summary>
    /// Measures if there is no choice yet, without turning Auto on: lets the network dialog show what Auto would use
    /// before the user confirms.
    /// </summary>
    public static void EnsureMeasured()
    {
        lock (_lock)
        {
            if (_selected is not null || _refreshTask is { IsCompleted: false })
            {
                return;
            }
        }
        _ = RefreshAsync();
    }

    /// <summary>The provider chosen by the last measurement (or the cache), null if there is none yet.</summary>
    public static DohProvider? Selected
    {
        get { lock (_lock) return _selected; }
    }

    /// <summary>The provider in use while enabled: <see cref="Selected"/>, or Cloudflare when there is no choice yet.</summary>
    public static DohProvider CurrentProvider
    {
        get { lock (_lock) return _enabled ? DohService.Provider : _selected ?? FallbackProvider; }
    }

    /// <summary>When <see cref="Selected"/> was measured.</summary>
    public static DateTimeOffset SelectedAt
    {
        get { lock (_lock) return _selectedAt; }
    }

    /// <summary>Qualified providers, the choice first, then by latency. May be empty (nothing qualified, or only a cached choice).</summary>
    public static IReadOnlyList<DohProvider> Ranking
    {
        get { lock (_lock) return _ranking; }
    }

    /// <summary>Results of the last measurement in this run, null before the first one.</summary>
    public static IReadOnlyDictionary<DohProvider, DohProbeResult>? LastResults
    {
        get { lock (_lock) return _lastResults; }
    }

    public static bool IsMeasuring
    {
        get { lock (_lock) return _refreshTask is { IsCompleted: false }; }
    }


    /// <summary>
    /// Restores the choice saved by an earlier run, before <see cref="Enabled"/> is set. It is used, whatever its
    /// age, until the measurement started by <see cref="Enabled"/> ends.
    /// </summary>
    public static void Initialize(DohProvider? selected, DateTimeOffset selectedAt, IReadOnlyList<DohProvider>? ranking)
    {
        lock (_lock)
        {
            _selected = selected is { } p && Enum.IsDefined(p) ? p : null;
            _selectedAt = _selected is null ? DateTimeOffset.MinValue : selectedAt;
            _ranking = ranking?.Where(Enum.IsDefined).Distinct().ToArray() ?? [];
            if (_selected is { } s && (_ranking.Count == 0 || _ranking[0] != s))
            {
                _ranking = [s, .. _ranking.Where(x => x != s)];
            }
        }
    }


    /// <summary>
    /// Measures every provider now and applies the result. If a measurement is already running, another one runs
    /// after it (the network may have changed meanwhile). Never throws.
    /// </summary>
    public static Task RefreshAsync()
    {
        lock (_lock)
        {
            // A measurement cancelled by turning Auto off may still be winding down: it will not run again, so start
            // a new one instead of queueing behind it.
            if (_refreshTask is { IsCompleted: false } && _refreshCts is { IsCancellationRequested: false })
            {
                _refreshPending = true;
                return _refreshTask;
            }

            _refreshPending = false;
            _refreshCts = new CancellationTokenSource();
            _lastRefreshStartedAt = Now();
            _refreshTask = RunRefreshLoopAsync(_refreshCts.Token);
        }
        RaiseStateChanged();
        return _refreshTask;
    }


    /// <summary>Stops a measurement started by <see cref="RefreshAsync"/> while Auto is not in use.</summary>
    internal static void CancelRefreshWhileInactive()
    {
        lock (_lock)
        {
            if (!_active)
            {
                _refreshCts?.Cancel();
            }
        }
    }


    private static async Task RunRefreshLoopAsync(CancellationToken cancellationToken)
    {
        // Leave the caller's thread (UI or app startup) before doing anything.
        await Task.Yield();
        while (true)
        {
            try
            {
                await MeasureAndApplyAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                WriteLog(true, $"DoH auto select: measurement failed: {ex}");
            }

            lock (_lock)
            {
                if (!_refreshPending || cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                _refreshPending = false;
                _lastRefreshStartedAt = Now();
            }
        }

        // Runs before the task is marked completed: let it finish first, so IsMeasuring reads false in the handlers.
        _ = Task.Run(RaiseStateChanged, CancellationToken.None);
    }


    private static async Task MeasureAndApplyAsync(CancellationToken cancellationToken)
    {
        var providers = Enum.GetValues<DohProvider>();
        var probes = providers.Select(async p =>
        {
            try
            {
                return (Provider: p, Result: await ProbeFunc(p, cancellationToken));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return (Provider: p, Result: DohProbeResult.Failed(DohLatencyStatus.Failed));
            }
        });
        var results = (await Task.WhenAll(probes)).ToDictionary(x => x.Provider, x => x.Result);
        cancellationToken.ThrowIfCancellationRequested();
        Apply(results, Now());
    }


    /// <summary>Ranks <paramref name="results"/> with the current ECH setting and makes the best provider the choice.</summary>
    private static void Apply(IReadOnlyDictionary<DohProvider, DohProbeResult> results, DateTimeOffset measuredAt)
    {
        var ranking = Rank(results, DohService.EnableEch, out var exclusions);
        DohProvider? current;
        lock (_lock)
        {
            // Not a choice if nothing was measured or nothing qualified: that is only the fallback.
            current = _selected is null || _ranking.Count == 0 ? null : _enabled ? DohService.Provider : _selected;
        }
        DohProvider? fastest = ranking.Count > 0 ? ranking[0] : null;
        ranking = PreferCurrent(ranking, results, current);
        DohProvider selected = ranking.Count > 0 ? ranking[0] : FallbackProvider;

        var summary = string.Join(", ", results.OrderBy(x => x.Key).Select(x =>
            $"{x.Key}={(x.Value.Latency.Status == DohLatencyStatus.Ok ? $"{x.Value.Latency.Milliseconds}ms" : x.Value.Latency.Status.ToString())}"
            + (exclusions.TryGetValue(x.Key, out var reason) ? $" (excluded: {reason})" : "")));
        if (ranking.Count == 0)
        {
            WriteLog(true, $"DoH auto select: no provider qualified (ECH required: {DohService.EnableEch}), falling back to {FallbackProvider}. {summary}");
        }
        else
        {
            string kept = selected != fastest ? $" (kept, {fastest} is not clearly faster)" : "";
            WriteLog(false, $"DoH auto select: chose {selected}{kept}, ranking [{string.Join(", ", ranking)}] (ECH required: {DohService.EnableEch}). {summary}");
        }

        bool apply;
        lock (_lock)
        {
            _lastResults = results;
            _lastResultsAt = measuredAt;
            _ranking = ranking;
            _selected = selected;
            _selectedAt = measuredAt;
            _consecutiveFailures = 0;
            apply = _enabled;
            if (_active)
            {
                ScheduleExpiryLocked();
            }
        }

        if (apply)
        {
            DohService.Provider = selected;
        }
        RaiseStateChanged();
    }


    /// <summary>Called by <see cref="DohService.EnableEch"/>: ranks the last results again with the new ECH requirement.</summary>
    internal static void OnEchSettingChanged()
    {
        IReadOnlyDictionary<DohProvider, DohProbeResult>? results;
        DateTimeOffset measuredAt;
        bool active;
        lock (_lock)
        {
            if (!_enabled)
            {
                return;
            }

            results = _lastResults;
            measuredAt = _lastResultsAt;
            active = _active;
        }

        if (results is not null)
        {
            Apply(results, measuredAt);
        }
        else if (active)
        {
            // Only a cached choice, which may not return ECH configs: measure.
            _ = RefreshAsync();
        }
    }


    /// <summary>
    /// Called by <see cref="DohService"/> after each DoH query made with the shared provider. After
    /// <see cref="FailoverThreshold"/> failures in a row of the provider in use, switches to the next one in the
    /// ranking; past the end of the ranking, measures again (at most once a minute).
    /// </summary>
    internal static void ReportQueryResult(DohProvider provider, bool success)
    {
        DohProvider? next = null;
        bool refresh = false;
        lock (_lock)
        {
            if (!_active || provider != DohService.Provider)
            {
                return;
            }

            if (success)
            {
                _consecutiveFailures = 0;
                return;
            }

            if (++_consecutiveFailures < FailoverThreshold)
            {
                return;
            }

            _consecutiveFailures = 0;
            int index = -1;
            for (int i = 0; i < _ranking.Count; i++)
            {
                if (_ranking[i] == provider)
                {
                    index = i;
                    break;
                }
            }

            if (index >= 0 && index + 1 < _ranking.Count)
            {
                next = _ranking[index + 1];
            }
            else if (_refreshTask is not { IsCompleted: false } && Now() - _lastRefreshStartedAt >= MinRefreshInterval)
            {
                refresh = true;
            }
        }

        if (next is { } n)
        {
            WriteLog(true, $"DoH auto select: {provider} failed {FailoverThreshold} times in a row, switching to {n}.");
            DohService.Provider = n;
            RaiseStateChanged();
        }
        else if (refresh)
        {
            WriteLog(true, $"DoH auto select: {provider} failed {FailoverThreshold} times in a row and no other provider is ranked, measuring again.");
            _ = RefreshAsync();
        }
    }


    /// <summary>
    /// Ranks the providers. Pure function of its input, so it can be tested without a network.
    /// </summary>
    /// <param name="exclusions">Why each excluded provider was excluded.</param>
    /// <returns>Qualified providers, lowest latency first (ties: enum order).</returns>
    public static IReadOnlyList<DohProvider> Rank(IReadOnlyDictionary<DohProvider, DohProbeResult> results, bool requireEch, out IReadOnlyDictionary<DohProvider, string> exclusions)
    {
        var excluded = new Dictionary<DohProvider, string>();
        exclusions = excluded;

        // (a) answers DoH queries
        var answering = new List<DohProvider>();
        foreach (var (provider, result) in results.OrderBy(x => x.Key))
        {
            if (result.Latency.Status != DohLatencyStatus.Ok)
            {
                excluded[provider] = result.Latency.Status == DohLatencyStatus.Timeout ? "timeout" : "no DoH answer";
            }
            else
            {
                answering.Add(provider);
            }
        }

        // (b) answer not tampered with: no placeholder address, and agrees with the largest group of providers.
        var networks = new Dictionary<DohProvider, HashSet<string>>();
        foreach (var provider in answering)
        {
            var addresses = results[provider].TamperCheckAddresses;
            if (addresses.Length == 0)
            {
                excluded[provider] = $"no address for {DohService.TamperCheckHost}";
            }
            else if (addresses.FirstOrDefault(IsPlaceholderAddress) is { } bogus)
            {
                excluded[provider] = $"placeholder address {bogus} for {DohService.TamperCheckHost}";
            }
            else
            {
                networks[provider] = addresses.Select(GetNetworkKey).ToHashSet();
            }
        }

        var trusted = FindLargestAgreeingGroup(networks);
        foreach (var provider in networks.Keys.Where(p => !trusted.Contains(p)))
        {
            excluded[provider] = $"answer for {DohService.TamperCheckHost} ({string.Join(" ", results[provider].TamperCheckAddresses.Select(a => a.ToString()))}) differs from most providers";
        }

        // (c) ECH config returned
        var qualified = new List<DohProvider>();
        foreach (var provider in trusted)
        {
            if (requireEch && !results[provider].HasEchConfig)
            {
                excluded[provider] = $"no ECH config for {DohService.EchCheckHost}";
            }
            else
            {
                qualified.Add(provider);
            }
        }

        // (d) lowest latency first
        return qualified.OrderBy(p => results[p].Latency.Milliseconds).ThenBy(p => p).ToArray();
    }


    /// <summary>
    /// Moves <paramref name="current"/> to the front of <paramref name="ranking"/> if it is in it, unless the fastest
    /// provider takes over 30 % less time. Keeps small differences between measurements from switching providers
    /// (every switch drops the DNS cache and the DoH connection).
    /// </summary>
    public static IReadOnlyList<DohProvider> PreferCurrent(IReadOnlyList<DohProvider> ranking, IReadOnlyDictionary<DohProvider, DohProbeResult> results, DohProvider? current)
    {
        if (current is not { } c || !ranking.Contains(c)
            || results[ranking[0]].Latency.Milliseconds * 10 < results[c].Latency.Milliseconds * 7)
        {
            return ranking;
        }
        return [c, .. ranking.Where(p => p != c)];
    }


    /// <summary>
    /// Groups providers whose answers share a network (directly or through other providers) and returns the largest
    /// group. Ties go to the group holding the provider earliest in enum order (Cloudflare first).
    /// </summary>
    private static HashSet<DohProvider> FindLargestAgreeingGroup(Dictionary<DohProvider, HashSet<string>> networks)
    {
        var providers = networks.Keys.OrderBy(p => p).ToList();
        var groupOf = new Dictionary<DohProvider, int>();
        var groups = new List<HashSet<DohProvider>>();
        foreach (var provider in providers)
        {
            if (groupOf.ContainsKey(provider))
            {
                continue;
            }

            var group = new HashSet<DohProvider> { provider };
            var queue = new Queue<DohProvider>();
            queue.Enqueue(provider);
            groupOf[provider] = groups.Count;
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                foreach (var other in providers)
                {
                    if (!groupOf.ContainsKey(other) && networks[current].Overlaps(networks[other]))
                    {
                        groupOf[other] = groups.Count;
                        group.Add(other);
                        queue.Enqueue(other);
                    }
                }
            }
            groups.Add(group);
        }

        // Groups are in enum order of their first member, and MaxBy keeps the first of equal ones.
        return groups.MaxBy(g => g.Count) ?? [];
    }


    /// <summary>/24 for IPv4, /48 for IPv6: CDNs hand out different addresses of the same network.</summary>
    internal static string GetNetworkKey(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        byte[] bytes = address.GetAddressBytes();
        return address.AddressFamily == AddressFamily.InterNetwork
            ? $"{bytes[0]}.{bytes[1]}.{bytes[2]}"
            : Convert.ToHexString(bytes, 0, 6);
    }


    /// <summary>
    /// Addresses a public name never resolves to, but that filtering resolvers return instead of the real answer:
    /// unspecified, loopback, private, link-local, CGNAT, multicast and reserved ranges.
    /// </summary>
    public static bool IsPlaceholderAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        byte[] b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return b[0] == 0                                  // 0.0.0.0/8
                || b[0] == 10                                 // 10.0.0.0/8
                || b[0] == 127                                // 127.0.0.0/8
                || (b[0] == 100 && (b[1] & 0xC0) == 64)       // 100.64.0.0/10
                || (b[0] == 169 && b[1] == 254)               // 169.254.0.0/16
                || (b[0] == 172 && (b[1] & 0xF0) == 16)       // 172.16.0.0/12
                || (b[0] == 192 && b[1] == 168)               // 192.168.0.0/16
                || b[0] >= 224;                               // multicast, reserved, broadcast
        }

        return address.Equals(IPAddress.IPv6Any)
            || address.Equals(IPAddress.IPv6Loopback)
            || (b[0] & 0xFE) == 0xFC                          // fc00::/7
            || address.IsIPv6LinkLocal
            || address.IsIPv6Multicast;
    }


    private static void ScheduleExpiryLocked()
    {
        _expiryTimer?.Dispose();
        TimeSpan due = _selected is null ? TimeSpan.Zero : _selectedAt + CacheLifetime - Now();
        if (due < MinRefreshInterval)
        {
            due = MinRefreshInterval;
        }
        _expiryTimer = new Timer(static _ => _ = RefreshAsync(), null, due, Timeout.InfiniteTimeSpan);
    }


    private static void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        lock (_lock)
        {
            if (!_active)
            {
                return;
            }

            // Address changes come in bursts (adapter down, up, DHCP, VPN): measure once things settle.
            _networkChangeTimer?.Dispose();
            _networkChangeTimer = new Timer(static _ =>
            {
                WriteLog(false, "DoH auto select: network changed, measuring again.");
                _ = RefreshAsync();
            }, null, NetworkChangeDelay, Timeout.InfiniteTimeSpan);
        }
    }


    private static void RaiseStateChanged()
    {
        try
        {
            StateChanged?.Invoke(null, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            WriteLog(true, $"DoH auto select: StateChanged handler failed: {ex}");
        }
    }


    private static void WriteLog(bool isWarning, string message)
    {
        try
        {
            Log?.Invoke(isWarning, message);
        }
        catch
        {
        }
    }
}
