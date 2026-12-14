using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace HoYoShadeHub.Core.Networking;

public enum DohProvider
{
    Cloudflare = 0,
    Google = 1,
    CleanBrowsing = 2,
    OpenDns = 3,
    Quad9 = 4,
    AdGuard = 5,
    Aliyun = 6,
    Tencent = 7,
}

public enum DohLatencyStatus
{
    Ok,

    /// <summary>No answer in time.</summary>
    Timeout,

    /// <summary>Reachable, but not a working DoH server (TLS failure, HTTP error, invalid answer, ...).</summary>
    Failed,
}

/// <summary>Result of <see cref="DohService.MeasureDohLatencyAsync(DohProvider, CancellationToken)"/>; Milliseconds is -1 unless Status is Ok.</summary>
public readonly record struct DohLatencyResult(DohLatencyStatus Status, long Milliseconds);

public static class DohService
{
    private sealed class DnsCacheItem
    {
        public required IPAddress[] Addresses { get; init; }

        public required DateTimeOffset ExpireAt { get; init; }
    }

    private sealed class DohProviderEndpoint
    {
        public required string DohHost { get; init; }

        public required string DohEndpoint { get; init; }

        public required IPAddress[] BootstrapDnsServers { get; init; }
    }

    private static readonly ConcurrentDictionary<string, DnsCacheItem> _dnsCache = new(StringComparer.OrdinalIgnoreCase);

    // ECH support per host, with the ECHConfigList from the host's HTTPS record (null when not supported).
    private static readonly ConcurrentDictionary<string, (bool Supported, byte[]? EchConfig, DateTimeOffset ExpireAt)> _echCache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly HttpClient _dohHttpClient = new HttpClient(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        EnableMultipleHttp2Connections = true,
        AllowAutoRedirect = false,
        ConnectCallback = ConnectDohEndpointAsync,
    })
    {
        // Same policy as CreateDohRequest, for any future GetAsync-style call on this client.
        DefaultRequestVersion = HttpVersion.Version20,
        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
    };

    private static readonly Dictionary<DohProvider, DohProviderEndpoint> _providerEndpoints = new()
    {
        [DohProvider.Cloudflare] = new DohProviderEndpoint
        {
            DohHost = "cloudflare-dns.com",
            DohEndpoint = "https://cloudflare-dns.com/dns-query",
            BootstrapDnsServers = ParseIpAddresses("1.1.1.1", "1.0.0.1", "2606:4700:4700::1111", "2606:4700:4700::1001"),
        },
        [DohProvider.Google] = new DohProviderEndpoint
        {
            DohHost = "dns.google",
            DohEndpoint = "https://dns.google/dns-query",
            BootstrapDnsServers = ParseIpAddresses("8.8.8.8", "8.8.4.4", "2001:4860:4860::8888", "2001:4860:4860::8844"),
        },
        [DohProvider.CleanBrowsing] = new DohProviderEndpoint
        {
            DohHost = "doh.cleanbrowsing.org",
            DohEndpoint = "https://doh.cleanbrowsing.org/doh/security-filter",
            BootstrapDnsServers = ParseIpAddresses("185.228.168.9", "185.228.169.9", "2a0d:2a00:1::2", "2a0d:2a00:2::2"),
        },
        [DohProvider.OpenDns] = new DohProviderEndpoint
        {
            DohHost = "doh.opendns.com",
            DohEndpoint = "https://doh.opendns.com/dns-query",
            BootstrapDnsServers = ParseIpAddresses("208.67.222.222", "208.67.220.220", "2620:119:35::35", "2620:119:53::53"),
        },
        [DohProvider.Quad9] = new DohProviderEndpoint
        {
            DohHost = "dns.quad9.net",
            DohEndpoint = "https://dns.quad9.net/dns-query",
            BootstrapDnsServers = ParseIpAddresses("9.9.9.9", "149.112.112.112", "2620:fe::fe", "2620:fe::9"),
        },
        [DohProvider.AdGuard] = new DohProviderEndpoint
        {
            DohHost = "dns.adguard-dns.com",
            DohEndpoint = "https://dns.adguard-dns.com/dns-query",
            BootstrapDnsServers = ParseIpAddresses("94.140.14.14", "94.140.15.15", "2a10:50c0::ad1:ff", "2a10:50c0::ad2:ff"),
        },
        [DohProvider.Aliyun] = new DohProviderEndpoint
        {
            DohHost = "dns.alidns.com",
            DohEndpoint = "https://dns.alidns.com/dns-query",
            BootstrapDnsServers = ParseIpAddresses("223.5.5.5", "223.6.6.6", "2400:3200::1", "2400:3200:baba::1"),
        },
        [DohProvider.Tencent] = new DohProviderEndpoint
        {
            DohHost = "doh.pub",
            DohEndpoint = "https://doh.pub/dns-query",
            BootstrapDnsServers = ParseIpAddresses("119.29.29.29", "182.254.116.116", "2402:4e00::", "2402:4e00:1::"),
        },
    };

    /// <summary>
    /// Resolved IPs of the DoH server itself. Tagged with the DoH host so a lookup that finished for a
    /// previous provider can never be used for the current one, and with an expiry so the IPs are re-resolved.
    /// </summary>
    private sealed record DohServerAddressCache(string DohHost, IPAddress[] Addresses, DateTimeOffset ExpireAt);

    private static readonly TimeSpan DohServerAddressTtl = TimeSpan.FromMinutes(30);

    private static readonly object _lock = new();

    // Guarded by _lock.
    private static DohServerAddressCache? _dohServerAddressCache;

    private static readonly object _networkCapabilityLock = new();

    private static DateTimeOffset _localIPv4LastCheckedAt = DateTimeOffset.MinValue;

    private static bool _hasLocalIPv4 = true;

    private static bool _enabled;

    private static bool _enableEch;

    private static DohProvider _provider = DohProvider.Cloudflare;



    public static bool EnableEch
    {
        get => _enableEch;
        set => _enableEch = value;
    }



    public static bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value)
            {
                return;
            }

            _enabled = value;
            ClearDnsCache(flushSystemDnsCache: false);
            if (value)
            {
                _ = RefreshDohServerAddressesAsync();
            }
        }
    }



    public static void SetProviderByUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        foreach (var kvp in _providerEndpoints)
        {
            if (url.Contains(kvp.Value.DohHost, System.StringComparison.OrdinalIgnoreCase))
            {
                Provider = kvp.Key;
                return;
            }
        }
    }



    public static DohProvider Provider
    {
        get => _provider;
        set
        {
            if (_provider == value)
            {
                return;
            }

            lock (_lock)
            {
                _provider = value;
                _dohServerAddressCache = null;
            }
            ClearDnsCache(flushSystemDnsCache: false);
            if (_enabled)
            {
                _ = RefreshDohServerAddressesAsync();
            }
        }
    }



    public static HttpMessageHandler CreateSocketsHttpHandler()
    {
        return CreateSocketsHttpHandler(provider: null, enabled: null, enableEch: null);
    }

    public static HttpMessageHandler CreateSocketsHttpHandler(DohProvider? provider = null, bool? enabled = null, bool? enableEch = null)
    {
        var socketsHandler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            EnableMultipleHttp2Connections = true,
            EnableMultipleHttp3Connections = true,
            ConnectCallback = (context, cancellationToken) => ConnectWithDohAsync(context, cancellationToken, provider, enabled),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(15),
        };

        // GitHub rate-limit marker (outermost, so it also sees curl's responses) -> ECH (curl)
        // -> HTTP version limit while DoH is on (no HTTP/3, see DohHttpVersionLimitHandler) -> sockets.
        return new GitHubRateLimitMarkerHandler(
            new EchFallbackHttpMessageHandler(new DohHttpVersionLimitHandler(socketsHandler, enabled), enableEch, provider));
    }



    public static async Task RefreshDohServerAddressesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var endpoint = GetProviderEndpoint(_provider);
            var addresses = await ResolveByBootstrapDnsAsync(endpoint.DohHost, endpoint.BootstrapDnsServers, cancellationToken);
            // Dropped by SetCachedDohServerAddresses if the provider was switched while this lookup ran.
            SetCachedDohServerAddresses(endpoint.DohHost, addresses);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
        }
    }



    // Name looked up by the DoH latency test. Any stable, unfiltered name works; filtering providers
    // (CleanBrowsing, AdGuard, ...) answer it normally.
    private const string DohLatencyProbeHost = "example.com";

    private static readonly TimeSpan DohLatencyTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Measures a DoH provider the way it is really used: resolves the DoH server through the bootstrap DNS,
    /// then sends real DoH queries (TLS, HTTP, a valid DNS answer) over one fresh connection.
    /// Returns the faster of the two queries made after the first one (the first one includes the TLS handshake;
    /// DoH connections are reused in normal use). Any failure after the TCP connect (TLS, an HTTP error such as
    /// Quad9's 505 on HTTP/1.1, an invalid answer) is reported as <see cref="DohLatencyStatus.Failed"/>, so a
    /// provider that only accepts TCP no longer looks healthy.
    /// <para>
    /// Uses its own short-lived HttpClient, so testing a provider never touches the shared DoH connection,
    /// the DoH server address cache or the DNS cache.
    /// </para>
    /// </summary>
    public static async Task<DohLatencyResult> MeasureDohLatencyAsync(DohProvider provider, CancellationToken cancellationToken = default)
    {
        var endpoint = GetProviderEndpoint(provider);
        IPAddress[] addresses;
        try
        {
            addresses = await ResolveByBootstrapDnsAsync(endpoint.DohHost, endpoint.BootstrapDnsServers, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new(DohLatencyStatus.Timeout, -1);
        }
        catch
        {
            return new(DohLatencyStatus.Failed, -1);
        }

        if (addresses.Length == 0)
        {
            return new(DohLatencyStatus.Failed, -1);
        }

        return await MeasureDohLatencyAsync(endpoint.DohEndpoint, OrderAddressesByPreference(addresses), DohLatencyTimeout, cancellationToken);
    }


    /// <summary>
    /// Sends three DoH queries to <paramref name="dohEndpoint"/> over one connection to <paramref name="addresses"/>.
    /// Separate from the provider overload so it can be pointed at any endpoint (tests use local fake servers).
    /// </summary>
    internal static async Task<DohLatencyResult> MeasureDohLatencyAsync(string dohEndpoint, IPAddress[] addresses, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        using var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = false,
            ConnectCallback = async (context, ct) =>
            {
                var (stream, error) = await TryConnectAsync(addresses, context.DnsEndPoint.Port, ct);
                if (stream is null)
                {
                    ThrowConnectFailure(error);
                }
                return stream!;
            },
        };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };

        try
        {
            long best = long.MaxValue;
            for (int i = 0; i < 3; i++)
            {
                var stopwatch = Stopwatch.StartNew();
                await SendDohLatencyQueryAsync(client, dohEndpoint, timeoutCts.Token);
                stopwatch.Stop();
                if (i > 0)
                {
                    best = Math.Min(best, stopwatch.ElapsedMilliseconds);
                }
            }
            return new(DohLatencyStatus.Ok, best);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Only the caller's cancellation propagates.
            throw;
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            return new(DohLatencyStatus.Timeout, -1);
        }
        catch
        {
            return new(DohLatencyStatus.Failed, -1);
        }
    }


    private static async Task SendDohLatencyQueryAsync(HttpClient client, string dohEndpoint, CancellationToken cancellationToken)
    {
        byte[] queryMessage = BuildDnsQueryMessage(DohLatencyProbeHost, 1);
        string dnsParam = Convert.ToBase64String(queryMessage).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        using var request = CreateDohRequest($"{dohEndpoint}?dns={dnsParam}");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        byte[] responseMessage = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        if (ParseDnsResponse(responseMessage, 1, queryMessage).Addresses.Length == 0)
        {
            throw new InvalidDataException("The DoH server did not return a valid answer.");
        }
    }



    public static void ClearDnsCache(bool flushSystemDnsCache = false)
    {
        _dnsCache.Clear();
        _echCache.Clear();
        if (!flushSystemDnsCache)
        {
            return;
        }
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "ipconfig",
                Arguments = "/flushdns",
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            process?.WaitForExit(3000);
        }
        catch
        {
        }
    }



    private static DohProviderEndpoint GetProviderEndpoint(DohProvider provider)
    {
        if (_providerEndpoints.TryGetValue(provider, out var endpoint))
        {
            return endpoint;
        }

        return _providerEndpoints[DohProvider.Cloudflare];
    }

    public static string GetProviderEndpointUrl(DohProvider provider)
    {
        return GetProviderEndpoint(provider).DohEndpoint;
    }

    public static string GetCurrentDohUrl()
    {
        return GetProviderEndpoint(_provider).DohEndpoint;
    }

    /// <summary>
    /// Value for curl's <c>--resolve</c> option that pins the host of <paramref name="dohUrl"/> to the IPs found
    /// through the bootstrap DNS (the same IPs DohService itself connects to), e.g.
    /// <c>cloudflare-dns.com:443:104.16.248.249,[2606:4700::6810:f8f9]</c>.
    /// <para>
    /// curl's <c>--doh-url</c> resolves the DoH server's own host name with its normal resolver, i.e. the system DNS.
    /// Passing this keeps curl's DoH working where the system DNS blocks or poisons the DoH server's name.
    /// </para>
    /// Returns null when the URL is not one of the known providers or the bootstrap lookup found nothing;
    /// curl then resolves the DoH server itself as before.
    /// </summary>
    public static async Task<string?> GetCurlDohResolveArgumentAsync(string? dohUrl, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(dohUrl) || !Uri.TryCreate(dohUrl, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var endpoint = _providerEndpoints.Values.FirstOrDefault(e => string.Equals(e.DohHost, uri.Host, StringComparison.OrdinalIgnoreCase));
        if (endpoint == null)
        {
            return null;
        }

        IPAddress[] addresses = GetCachedDohServerAddresses(endpoint.DohHost);
        if (addresses.Length == 0)
        {
            try
            {
                addresses = await ResolveByBootstrapDnsAsync(endpoint.DohHost, endpoint.BootstrapDnsServers, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return null;
            }

            // Stored only if this is the current provider (see SetCachedDohServerAddresses).
            SetCachedDohServerAddresses(endpoint.DohHost, addresses);
        }

        if (addresses.Length == 0)
        {
            return null;
        }

        string list = string.Join(",", OrderAddressesByPreference(addresses)
            .Select(ip => ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{ip}]" : ip.ToString()));
        return $"{uri.Host}:{uri.Port}:{list}";
    }



    private static async ValueTask<Stream> ConnectWithDohAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken, DohProvider? providerOverride = null, bool? enabledOverride = null)
    {
        string host = context.DnsEndPoint.Host;
        int port = context.DnsEndPoint.Port;
        var addresses = await ResolveHostAddressesAsync(host, cancellationToken, providerOverride, enabledOverride);
        addresses = OrderAddressesByPreference(addresses);

        var primary = await TryConnectAsync(addresses, port, cancellationToken);
        if (primary.Stream != null)
        {
            return primary.Stream;
        }

        var fallbackFamilyAddresses = await ResolveFallbackFamilyAddressesAsync(host, addresses, cancellationToken, providerOverride, enabledOverride);
        fallbackFamilyAddresses = OrderAddressesByPreference(fallbackFamilyAddresses);

        var fallback = await TryConnectAsync(fallbackFamilyAddresses, port, cancellationToken);
        if (fallback.Stream != null)
        {
            return fallback.Stream;
        }

        ThrowConnectFailure(fallback.Error ?? primary.Error);
        return null!; // unreachable
    }

    /// <summary>
    /// Rethrows the real reason the connection failed (refused, timed out, unreachable, ...) with its original
    /// stack trace, so it reaches the caller and the logs instead of a generic "host not found".
    /// HostNotFound is only used when there was no address to connect to at all.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void ThrowConnectFailure(Exception? error)
    {
        if (error != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
        }

        throw new SocketException((int)SocketError.HostNotFound);
    }



    private static async ValueTask<Stream> ConnectDohEndpointAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        string host = context.DnsEndPoint.Host;
        int port = context.DnsEndPoint.Port;
        var endpoint = GetProviderEndpoint(_provider);

        // Only returns IPs recorded for this exact host (and not expired).
        IPAddress[] cached = GetCachedDohServerAddresses(host);
        Exception? cachedError = null;
        if (cached.Length > 0)
        {
            var cachedAttempt = await TryConnectAsync(OrderAddressesByPreference(cached), port, cancellationToken);
            if (cachedAttempt.Stream != null)
            {
                return cachedAttempt.Stream;
            }

            // The cached IPs stopped answering (server moved, route blocked, ...): forget them and resolve again.
            cachedError = cachedAttempt.Error;
            InvalidateDohServerAddresses(host, cached);
        }

        var addresses = await ResolveByBootstrapDnsAsync(host, endpoint.BootstrapDnsServers, cancellationToken);
        SetCachedDohServerAddresses(host, addresses);

        addresses = OrderAddressesByPreference(addresses);
        var attempt = await TryConnectAsync(addresses, port, cancellationToken);
        if (attempt.Stream != null)
        {
            return attempt.Stream;
        }

        ThrowConnectFailure(attempt.Error ?? cachedError);
        return null!; // unreachable
    }

    private static IPAddress[] GetCachedDohServerAddresses(string dohHost)
    {
        lock (_lock)
        {
            var cache = _dohServerAddressCache;
            if (cache != null
                && cache.ExpireAt > DateTimeOffset.UtcNow
                && string.Equals(cache.DohHost, dohHost, StringComparison.OrdinalIgnoreCase))
            {
                return cache.Addresses;
            }

            return [];
        }
    }

    private static void SetCachedDohServerAddresses(string dohHost, IPAddress[] addresses)
    {
        if (addresses.Length == 0)
        {
            return;
        }

        lock (_lock)
        {
            // Only the current provider's server is cached. A lookup that started before a provider switch
            // (or one made for a provider override) is not stored.
            if (!string.Equals(GetProviderEndpoint(_provider).DohHost, dohHost, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _dohServerAddressCache = new DohServerAddressCache(dohHost, addresses, DateTimeOffset.UtcNow + DohServerAddressTtl);
        }
    }

    private static void InvalidateDohServerAddresses(string dohHost, IPAddress[] failedAddresses)
    {
        lock (_lock)
        {
            // Only drop the entry that actually failed, not one another thread has refreshed meanwhile.
            if (_dohServerAddressCache is { } cache
                && string.Equals(cache.DohHost, dohHost, StringComparison.OrdinalIgnoreCase)
                && ReferenceEquals(cache.Addresses, failedAddresses))
            {
                _dohServerAddressCache = null;
            }
        }
    }

    /// <summary>
    /// Drops the cached IPs of <paramref name="dohHost"/>, whichever entry is cached. Used when the failure is only
    /// seen after the connection was handed over (TLS / HTTP transport), so the IPs that were used are not known here.
    /// </summary>
    private static void InvalidateDohServerAddresses(string dohHost)
    {
        lock (_lock)
        {
            if (_dohServerAddressCache is { } cache
                && string.Equals(cache.DohHost, dohHost, StringComparison.OrdinalIgnoreCase))
            {
                _dohServerAddressCache = null;
            }
        }
    }

    /// <summary>
    /// Delay before the next address is tried while earlier attempts are still pending
    /// ("Connection Attempt Delay", RFC 8305 section 5).
    /// </summary>
    private static readonly TimeSpan ConnectionAttemptDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Connects to the first address that answers. Attempts are started in order, one every
    /// <see cref="ConnectionAttemptDelay"/> (or immediately after the previous attempt failed), and run
    /// side by side, so an address that silently drops packets no longer blocks the next ones for the
    /// OS connect timeout (~21 s on Windows).
    /// Returns the stream, or null and the last connect error when every address failed.
    /// Only the caller's cancellation is thrown.
    /// </summary>
    private static async Task<(Stream? Stream, Exception? Error)> TryConnectAsync(IPAddress[] addresses, int port, CancellationToken cancellationToken)
    {
        if (addresses.Length == 0)
        {
            return (null, null);
        }

        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pending = new List<Task<Socket>>();
        Exception? lastError = null;
        int next = 0;

        try
        {
            pending.Add(ConnectSocketAsync(addresses[next++], port, raceCts.Token));

            while (pending.Count > 0)
            {
                Task? delay = next < addresses.Length ? Task.Delay(ConnectionAttemptDelay, raceCts.Token) : null;
                var waitFor = delay == null ? pending.ToArray<Task>() : [.. pending, delay];
                var finished = await Task.WhenAny(waitFor);

                if (finished == delay)
                {
                    // Nothing answered yet: start the next address alongside the pending ones.
                    pending.Add(ConnectSocketAsync(addresses[next++], port, raceCts.Token));
                    continue;
                }

                var attempt = (Task<Socket>)finished;
                pending.Remove(attempt);

                if (attempt.IsCompletedSuccessfully)
                {
                    var socket = attempt.Result;
                    // Same as the default SocketsHttpHandler connect: no Nagle delay for small writes (HTTP/2 frames, TLS).
                    socket.NoDelay = true;
                    return (new NetworkStream(socket, ownsSocket: true), null);
                }

                cancellationToken.ThrowIfCancellationRequested();
                lastError = attempt.Exception?.InnerException ?? lastError;

                // This address failed: start the next one right away instead of waiting for the delay.
                if (next < addresses.Length)
                {
                    pending.Add(ConnectSocketAsync(addresses[next++], port, raceCts.Token));
                }
            }

            return (null, lastError);
        }
        finally
        {
            raceCts.Cancel();
            foreach (var loser in pending)
            {
                // An attempt may still complete between the winner and the cancellation: close that socket.
                _ = loser.ContinueWith(
                    static t =>
                    {
                        if (t.IsCompletedSuccessfully)
                        {
                            t.Result.Dispose();
                        }
                        else
                        {
                            _ = t.Exception; // observed: a late failure of a losing attempt is expected
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
    }

    private static async Task<Socket> ConnectSocketAsync(IPAddress address, int port, CancellationToken cancellationToken)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(address, port, cancellationToken);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }



    private static async Task<IPAddress[]> ResolveHostAddressesAsync(string host, CancellationToken cancellationToken, DohProvider? providerOverride = null, bool? enabledOverride = null)
    {
        if (IPAddress.TryParse(host, out var ipAddress))
        {
            return [ipAddress];
        }

        bool isEnabled = enabledOverride ?? _enabled;
        if (!isEnabled)
        {
            return OrderAddressesByPreference(await Dns.GetHostAddressesAsync(host, cancellationToken));
        }

        if (providerOverride == null && _dnsCache.TryGetValue(host, out var cacheItem) && cacheItem.ExpireAt > DateTimeOffset.UtcNow)
        {
            return cacheItem.Addresses;
        }

        var endpoint = GetProviderEndpoint(providerOverride ?? _provider);

        IPAddress[] addresses;
        TimeSpan ttl;

        if (string.Equals(host, endpoint.DohHost, StringComparison.OrdinalIgnoreCase))
        {
            addresses = GetCachedDohServerAddresses(endpoint.DohHost);
            if (addresses.Length == 0)
            {
                addresses = await ResolveByBootstrapDnsAsync(endpoint.DohHost, endpoint.BootstrapDnsServers, cancellationToken);
                SetCachedDohServerAddresses(endpoint.DohHost, addresses);
            }

            ttl = TimeSpan.FromMinutes(5);
        }
        else
        {
            try
            {
                (addresses, ttl) = await ResolveViaDohAsync(host, cancellationToken, providerOverride);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                addresses = [];
                ttl = TimeSpan.Zero;
            }

            if (addresses.Length == 0)
            {
                addresses = await Dns.GetHostAddressesAsync(host, cancellationToken);
                ttl = TimeSpan.FromMinutes(1);
            }
        }

        addresses = OrderAddressesByPreference(addresses);

        if (addresses.Length > 0 && providerOverride == null)
        {
            _dnsCache[host] = new DnsCacheItem
            {
                Addresses = addresses,
                ExpireAt = DateTimeOffset.UtcNow + ttl,
            };
        }

        return addresses;
    }



    private static async Task<(IPAddress[] Addresses, TimeSpan Ttl)> ResolveViaDohAsync(string host, CancellationToken cancellationToken, DohProvider? providerOverride = null)
    {
        bool hasLocalIPv4 = HasLocalIPv4();
        var primaryType = hasLocalIPv4 ? "A" : "AAAA";
        var secondaryType = hasLocalIPv4 ? "AAAA" : "A";

        var primaryResult = await QueryDohRecordSafeAsync(host, primaryType, cancellationToken, providerOverride);

        IPAddress[] addresses = primaryResult.Addresses;
        long minTtl = primaryResult.MinTtl;

        if (addresses.Length == 0)
        {
            var fallbackResult = await QueryDohRecordSafeAsync(host, secondaryType, cancellationToken, providerOverride);
            addresses = fallbackResult.Addresses;
            minTtl = fallbackResult.MinTtl;
        }

        if (minTtl <= 0)
        {
            minTtl = 60;
        }

        return (OrderAddressesByPreference(addresses), TimeSpan.FromSeconds(minTtl));
    }



    private static async Task<IPAddress[]> ResolveFallbackFamilyAddressesAsync(string host, IPAddress[] primaryAddresses, CancellationToken cancellationToken, DohProvider? providerOverride = null, bool? enabledOverride = null)
    {
        if (IPAddress.TryParse(host, out _))
        {
            return [];
        }

        // DoH disabled: the primary addresses already come from Dns.GetHostAddressesAsync, which returns
        // every address family the system resolver knows. Asking again cannot find more, and asking the
        // DoH provider would ignore the user's setting (and stall for seconds where DoH is blocked).
        bool isEnabled = enabledOverride ?? _enabled;
        if (!isEnabled)
        {
            return [];
        }

        bool hasLocalIPv4 = HasLocalIPv4();
        AddressFamily secondaryFamily = hasLocalIPv4 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;

        if (primaryAddresses.Any(ip => ip.AddressFamily == secondaryFamily))
        {
            return [];
        }

        var endpoint = GetProviderEndpoint(providerOverride ?? _provider);
        IPAddress[] fallbackAddresses;
        if (string.Equals(host, endpoint.DohHost, StringComparison.OrdinalIgnoreCase))
        {
            fallbackAddresses = GetCachedDohServerAddresses(host)
                .Where(ip => ip.AddressFamily == secondaryFamily)
                .ToArray();

            if (fallbackAddresses.Length == 0)
            {
                fallbackAddresses = (await ResolveByBootstrapDnsAsync(host, endpoint.BootstrapDnsServers, cancellationToken))
                    .Where(ip => ip.AddressFamily == secondaryFamily)
                    .ToArray();
            }
        }
        else
        {
            string fallbackType = hasLocalIPv4 ? "AAAA" : "A";
            var fallbackResult = await QueryDohRecordSafeAsync(host, fallbackType, cancellationToken, providerOverride);
            fallbackAddresses = fallbackResult.Addresses;

            if (fallbackAddresses.Length == 0)
            {
                fallbackAddresses = await Dns.GetHostAddressesAsync(host, cancellationToken);
            }

            fallbackAddresses = fallbackAddresses.Where(ip => ip.AddressFamily == secondaryFamily).ToArray();
        }

        if (fallbackAddresses.Length > 0 && providerOverride == null)
        {
            var merged = primaryAddresses.Concat(fallbackAddresses).Distinct().ToArray();
            _dnsCache[host] = new DnsCacheItem
            {
                Addresses = OrderAddressesByPreference(merged),
                ExpireAt = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(1),
            };
        }

        return fallbackAddresses;
    }



    private static bool HasLocalIPv4()
    {
        if (!Socket.OSSupportsIPv4)
        {
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        lock (_networkCapabilityLock)
        {
            if (now - _localIPv4LastCheckedAt <= TimeSpan.FromSeconds(30))
            {
                return _hasLocalIPv4;
            }

            try
            {
                _hasLocalIPv4 = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(nic => nic.OperationalStatus == OperationalStatus.Up)
                    .Where(nic => nic.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                    .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
                    .Any(ip => ip.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip.Address));
            }
            catch
            {
                _hasLocalIPv4 = Socket.OSSupportsIPv4;
            }

            _localIPv4LastCheckedAt = now;
            return _hasLocalIPv4;
        }
    }



    private static IPAddress[] OrderAddressesByPreference(IPAddress[] addresses)
    {
        if (addresses.Length <= 1)
        {
            return addresses;
        }

        bool hasLocalIPv4 = HasLocalIPv4();
        if (hasLocalIPv4)
        {
            return addresses
                .OrderByDescending(ip => ip.AddressFamily == AddressFamily.InterNetwork)
                .ToArray();
        }

        return addresses
            .OrderByDescending(ip => ip.AddressFamily == AddressFamily.InterNetworkV6)
            .ToArray();
    }



    private static async Task<IPAddress[]> ResolveByBootstrapDnsAsync(string host, IPAddress[] dnsServers, CancellationToken cancellationToken)
    {
        bool hasLocalIPv4 = HasLocalIPv4();
        string primaryType = hasLocalIPv4 ? "A" : "AAAA";
        string secondaryType = hasLocalIPv4 ? "AAAA" : "A";

        var primary = await QueryBootstrapServersForTypeAsync(host, primaryType, dnsServers, cancellationToken);
        if (primary.Length > 0)
        {
            return primary;
        }

        return await QueryBootstrapServersForTypeAsync(host, secondaryType, dnsServers, cancellationToken);
    }



    /// <summary>
    /// Queries all bootstrap servers at the same time and returns the first non-empty answer.
    /// A server that does not answer (3 s timeout) or fails only removes itself from the race,
    /// so the worst case is one timeout instead of one per server.
    /// </summary>
    private static async Task<IPAddress[]> QueryBootstrapServersForTypeAsync(string host, string type, IPAddress[] dnsServers, CancellationToken cancellationToken)
    {
        if (dnsServers.Length == 0)
        {
            return [];
        }

        // Cancelled once a winner is found, so the remaining queries stop waiting for their timeout.
        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pending = dnsServers
            .Select(server => QueryDnsServerRecordSafeAsync(host, type, server, raceCts.Token))
            .ToList();

        try
        {
            while (pending.Count > 0)
            {
                var finished = await Task.WhenAny(pending);
                pending.Remove(finished);

                // Throws only if the caller cancelled: QueryDnsServerRecordSafeAsync turns everything else
                // (timeout, unreachable server, bad response) into an empty result.
                var query = await finished;
                if (query.Addresses.Length > 0)
                {
                    return query.Addresses;
                }
            }

            return [];
        }
        finally
        {
            // Stop the losers; their tasks end as cancelled and are not observed (no unobserved-exception noise).
            raceCts.Cancel();
        }
    }



    private static async Task<(IPAddress[] Addresses, long MinTtl)> QueryDohRecordSafeAsync(string host, string type, CancellationToken cancellationToken, DohProvider? providerOverride = null)
    {
        try
        {
            return await QueryDohRecordAsync(host, type, cancellationToken, providerOverride);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return ([], 0);
        }
    }



    private static async Task<(IPAddress[] Addresses, long MinTtl)> QueryDnsServerRecordSafeAsync(string host, string type, IPAddress dnsServer, CancellationToken cancellationToken)
    {
        try
        {
            return await QueryDnsServerRecordAsync(host, type, dnsServer, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return ([], 0);
        }
    }



    private static async Task<(IPAddress[] Addresses, long MinTtl)> QueryDnsServerRecordAsync(string host, string type, IPAddress dnsServer, CancellationToken cancellationToken)
    {
        ushort queryType = type switch
        {
            "A" => 1,
            "AAAA" => 28,
            _ => throw new ArgumentOutOfRangeException(nameof(type)),
        };

        byte[] queryMessage = BuildDnsQueryMessage(host, queryType);

        using var socket = new Socket(dnsServer.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        await socket.ConnectAsync(new IPEndPoint(dnsServer, 53), cancellationToken);
        await socket.SendAsync(queryMessage, SocketFlags.None, cancellationToken);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
        return await ReceiveDnsResponseAsync(
            (buffer, ct) => socket.ReceiveAsync(buffer, SocketFlags.None, ct),
            queryMessage, queryType, timeoutCts.Token);
    }



    /// <summary>
    /// Waits for the answer to <paramref name="query"/> among the datagrams received. A packet that is not an answer
    /// to this query (another ID, not a response, another question) is a stray or forged packet: it is ignored and
    /// the wait goes on until the real answer arrives or the timeout cancels <paramref name="cancellationToken"/>.
    /// (Before, the first packet was taken as is, so any such packet made the lookup fail or answer wrongly.)
    /// </summary>
    internal static async Task<(IPAddress[] Addresses, long MinTtl)> ReceiveDnsResponseAsync(
        Func<Memory<byte>, CancellationToken, ValueTask<int>> receive, byte[] query, ushort queryType, CancellationToken cancellationToken)
    {
        var buffer = new byte[2048];
        while (true)
        {
            int received = await receive(buffer, cancellationToken);
            byte[] packet = buffer.AsSpan(0, received).ToArray();
            if (!IsResponseTo(packet, query))
            {
                continue;
            }

            return ParseDnsResponse(packet, queryType, query);
        }
    }



    /// <summary>
    /// True if <paramref name="response"/> is a DNS response to <paramref name="query"/> (a message built by
    /// <see cref="BuildDnsQueryMessage"/>, i.e. a header and exactly one question): same ID, QR bit set,
    /// one question, and that question is the one asked (name compared case-insensitively, type and class).
    /// </summary>
    internal static bool IsResponseTo(ReadOnlySpan<byte> response, ReadOnlySpan<byte> query)
    {
        if (response.Length < 12 || query.Length < 12)
        {
            return false;
        }

        // ID
        if (response[0] != query[0] || response[1] != query[1])
        {
            return false;
        }

        // QR = 1: a response, not a query
        if ((response[2] & 0x80) == 0)
        {
            return false;
        }

        // Exactly one question, echoing ours
        if (BinaryPrimitives.ReadUInt16BigEndian(response.Slice(4, 2)) != 1)
        {
            return false;
        }

        ReadOnlySpan<byte> askedQuestion = query[12..];
        if (response.Length < 12 + askedQuestion.Length)
        {
            return false;
        }

        ReadOnlySpan<byte> echoedQuestion = response.Slice(12, askedQuestion.Length);
        for (int i = 0; i < askedQuestion.Length; i++)
        {
            byte a = echoedQuestion[i], b = askedQuestion[i];
            if (a != b && ToLowerAscii(a) != ToLowerAscii(b))
            {
                return false;
            }
        }

        return true;

        static byte ToLowerAscii(byte c) => c is >= (byte)'A' and <= (byte)'Z' ? (byte)(c + 32) : c;
    }



    private static async Task<(IPAddress[] Addresses, long MinTtl)> QueryDohRecordAsync(string host, string type, CancellationToken cancellationToken, DohProvider? providerOverride = null)
    {
        ushort queryType = type switch
        {
            "A" => 1,
            "AAAA" => 28,
            _ => throw new ArgumentOutOfRangeException(nameof(type)),
        };

        byte[] queryMessage = BuildDnsQueryMessage(host, queryType);
        string dnsParam = Convert.ToBase64String(queryMessage).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        var endpoint = GetProviderEndpoint(providerOverride ?? _provider);
        string url = $"{endpoint.DohEndpoint}?dns={dnsParam}";

        using var request = CreateDohRequest(url);

        using var response = await SendDohRequestAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();

        byte[] responseMessage = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        return ParseDnsResponse(responseMessage, queryType, queryMessage);
    }



    /// <summary>
    /// Builds a DoH GET request. RFC 8484 recommends HTTP/2 and some providers (Quad9) answer HTTP/1.1 with
    /// 505, so HTTP/2 is requested, with HTTP/1.1 still allowed for servers that do not offer h2.
    /// HTTP/3 is not allowed: QUIC connections bypass ConnectDohEndpointAsync (they would resolve the DoH
    /// host through the system DNS).
    /// The version must be set on the message itself: HttpClient.DefaultRequestVersion/DefaultVersionPolicy
    /// only apply to requests created by GetAsync and friends, not to a message passed to SendAsync.
    /// </summary>
    /// <summary>
    /// Sends a DoH request. When it fails below HTTP (TLS handshake, connection reset: an HttpRequestException
    /// without a status code), the cached IPs of the DoH server are dropped, so the next query resolves the DoH
    /// server again through the bootstrap DNS.
    /// <para>
    /// ConnectDohEndpointAsync only sees TCP connect failures. An IP that accepts TCP but is not the DoH server
    /// (e.g. a poisoned bootstrap answer pointing at another site: the certificate does not match) used to stay
    /// cached for the whole TTL (30 min), with every DoH query failing over to the system DNS meanwhile.
    /// A failure with an HTTP status code (e.g. 505) means the server was reached: the IPs are kept.
    /// </para>
    /// </summary>
    private static async Task<HttpResponseMessage> SendDohRequestAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await _dohHttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is null && request.RequestUri is not null)
        {
            InvalidateDohServerAddresses(request.RequestUri.Host);
            throw;
        }
    }

    private static HttpRequestMessage CreateDohRequest(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        request.Headers.Accept.ParseAdd("application/dns-message");
        return request;
    }



    private static byte[] BuildDnsQueryMessage(string host, ushort queryType)
    {
        var labels = host.Trim('.').Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (labels.Length == 0)
        {
            throw new ArgumentException("Invalid host.", nameof(host));
        }

        int qnameLength = labels.Sum(x => x.Length + 1) + 1;
        byte[] message = new byte[12 + qnameLength + 4];
        // Transaction ID from a cryptographic RNG: Random.Shared is not meant to be unpredictable, and the ID is
        // (with the source port) what an off-path attacker has to guess to forge a UDP answer.
        ushort id = (ushort)System.Security.Cryptography.RandomNumberGenerator.GetInt32(0, 0x10000);
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(0, 2), id);
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(2, 2), 0x0100);
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(4, 2), 1);

        int offset = 12;
        foreach (var label in labels)
        {
            int byteCount = Encoding.ASCII.GetByteCount(label);
            if (byteCount == 0 || byteCount > 63)
            {
                throw new ArgumentException("Invalid host.", nameof(host));
            }

            message[offset++] = (byte)byteCount;
            Encoding.ASCII.GetBytes(label, message.AsSpan(offset, byteCount));
            offset += byteCount;
        }

        message[offset++] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(offset, 2), queryType);
        offset += 2;
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(offset, 2), 1);

        return message;
    }



    private static (IPAddress[] Addresses, long MinTtl) ParseDnsResponse(byte[] message, ushort expectedType, byte[] query)
    {
        // Answer to this exact query: same ID, QR set, our question echoed.
        if (!IsResponseTo(message, query))
        {
            return ([], 0);
        }

        ushort flags = BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(2, 2));

        // TC = 1: the answer was truncated, so its answer section is incomplete; do not use a partial address list.
        if ((flags & 0x0200) != 0)
        {
            return ([], 0);
        }

        int rcode = flags & 0x000F;
        if (rcode != 0)
        {
            return ([], 0);
        }

        ushort questionCount = BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(4, 2));
        ushort answerCount = BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(6, 2));

        int offset = 12;
        for (int i = 0; i < questionCount; i++)
        {
            if (!TrySkipDnsName(message, ref offset) || offset + 4 > message.Length)
            {
                return ([], 0);
            }

            offset += 4;
        }

        List<IPAddress> addresses = [];
        long minTtl = 0;

        for (int i = 0; i < answerCount; i++)
        {
            if (!TrySkipDnsName(message, ref offset) || offset + 10 > message.Length)
            {
                return (addresses.ToArray(), minTtl);
            }

            ushort type = BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(offset, 2));
            offset += 2;
            _ = BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(offset, 2));
            offset += 2;
            uint ttl = BinaryPrimitives.ReadUInt32BigEndian(message.AsSpan(offset, 4));
            offset += 4;
            ushort rdLength = BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(offset, 2));
            offset += 2;

            if (offset + rdLength > message.Length)
            {
                return (addresses.ToArray(), minTtl);
            }

            if (type == expectedType)
            {
                if (type == 1 && rdLength == 4)
                {
                    addresses.Add(new IPAddress(message.AsSpan(offset, 4)));
                    minTtl = minTtl == 0 ? ttl : Math.Min(minTtl, ttl);
                }
                else if (type == 28 && rdLength == 16)
                {
                    addresses.Add(new IPAddress(message.AsSpan(offset, 16)));
                    minTtl = minTtl == 0 ? ttl : Math.Min(minTtl, ttl);
                }
            }

            offset += rdLength;
        }

        return (addresses.ToArray(), minTtl);
    }



    private static bool TrySkipDnsName(byte[] message, ref int offset)
    {
        int index = offset;
        while (index < message.Length)
        {
            byte length = message[index];

            if (length == 0)
            {
                index++;
                offset = index;
                return true;
            }

            if ((length & 0xC0) == 0xC0)
            {
                if (index + 1 >= message.Length)
                {
                    return false;
                }

                index += 2;
                offset = index;
                return true;
            }

            index++;
            if (index + length > message.Length)
            {
                return false;
            }

            index += length;
        }

        return false;
    }



    public static async Task<bool> DetectEchSupportAsync(string host, CancellationToken cancellationToken = default, DohProvider? providerOverride = null, bool? enabledOverride = null)
    {
        return await GetEchConfigAsync(host, cancellationToken, providerOverride, enabledOverride) != null;
    }


    /// <summary>
    /// Returns the ECHConfigList published in <paramref name="host"/>'s HTTPS record (looked up through DoH),
    /// or null when the host does not support ECH, DoH is off or the lookup failed.
    /// Cached for 5 minutes (30 seconds after a failure) unless a provider override is given.
    /// Passing it to curl (<c>--ech ecl:</c>) spares every curl process its own DoH lookup.
    /// </summary>
    public static async Task<byte[]?> GetEchConfigAsync(string host, CancellationToken cancellationToken = default, DohProvider? providerOverride = null, bool? enabledOverride = null)
    {
        bool isEnabled = enabledOverride ?? _enabled;
        if (!isEnabled)
        {
            return null;
        }

        if (providerOverride == null && _echCache.TryGetValue(host, out var cacheItem) && cacheItem.ExpireAt > DateTimeOffset.UtcNow)
        {
            return cacheItem.EchConfig;
        }

        try
        {
            byte[] queryMessage = BuildDnsQueryMessage(host, 65);
            string dnsParam = Convert.ToBase64String(queryMessage).TrimEnd('=').Replace('+', '-').Replace('/', '_');

            var endpoint = GetProviderEndpoint(providerOverride ?? _provider);
            string url = $"{endpoint.DohEndpoint}?dns={dnsParam}";

            using var request = CreateDohRequest(url);

            using var response = await SendDohRequestAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();

            byte[] responseMessage = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            byte[]? echConfig = ParseDnsResponse65(responseMessage, queryMessage);

            if (providerOverride == null)
            {
                _echCache[host] = (echConfig != null, echConfig, DateTimeOffset.UtcNow.AddMinutes(5));
            }
            return echConfig;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Cache failure briefly to avoid hammer if DNS fails
            if (providerOverride == null)
            {
                _echCache[host] = (false, null, DateTimeOffset.UtcNow.AddSeconds(30));
            }
            return null;
        }
    }


    /// <summary>
    /// Forgets the cached ECH config of <paramref name="host"/>, e.g. after the server rejected it
    /// (Cloudflare rotates its ECH keys), so the next lookup fetches the current one.
    /// </summary>
    public static void InvalidateEchConfig(string host)
    {
        _echCache.TryRemove(host, out _);
    }


    /// <summary>
    /// Value for curl's <c>--resolve</c> option that pins <paramref name="host"/> to the addresses DohService
    /// resolves for it (DoH, with the DNS cache), e.g. <c>example.com:443:1.2.3.4,[2606:4700::1]</c>.
    /// Spares curl its own DoH lookup for the request's host; hosts reached through redirects still go through
    /// <c>--doh-url</c>. Returns null when nothing was found; curl then resolves the host itself as before.
    /// </summary>
    public static async Task<string?> GetCurlResolveArgumentAsync(string host, int port, CancellationToken cancellationToken = default, DohProvider? providerOverride = null, bool? enabledOverride = null)
    {
        IPAddress[] addresses;
        try
        {
            addresses = await ResolveHostAddressesAsync(host, cancellationToken, providerOverride, enabledOverride);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }

        if (addresses.Length == 0)
        {
            return null;
        }

        string list = string.Join(",", OrderAddressesByPreference(addresses)
            .Select(ip => ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{ip}]" : ip.ToString()));
        return $"{host}:{port}:{list}";
    }

    /// <summary>Returns the ech parameter (ECHConfigList) of the first HTTPS record that has one, or null.</summary>
    private static byte[]? ParseDnsResponse65(byte[] message, byte[] query)
    {
        // Same checks as ParseDnsResponse: answer to this exact query, not truncated.
        if (!IsResponseTo(message, query))
        {
            return null;
        }

        ushort flags = BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(2, 2));
        if ((flags & 0x0200) != 0)
        {
            return null;
        }

        int rcode = flags & 0x000F;
        if (rcode != 0)
        {
            return null;
        }

        ushort questionCount = BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(4, 2));
        ushort answerCount = BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(6, 2));

        int offset = 12;
        for (int i = 0; i < questionCount; i++)
        {
            if (!TrySkipDnsName(message, ref offset) || offset + 4 > message.Length)
            {
                return null;
            }

            offset += 4;
        }

        for (int i = 0; i < answerCount; i++)
        {
            if (!TrySkipDnsName(message, ref offset) || offset + 10 > message.Length)
            {
                return null;
            }

            ushort type = BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(offset, 2));
            offset += 2;
            _ = BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(offset, 2));
            offset += 2;
            uint ttl = BinaryPrimitives.ReadUInt32BigEndian(message.AsSpan(offset, 4));
            offset += 4;
            ushort rdLength = BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(offset, 2));
            offset += 2;

            if (offset + rdLength > message.Length)
            {
                return null;
            }

            if (type == 65)
            {
                byte[]? echConfig = GetEchParam(message, offset, rdLength);
                if (echConfig != null)
                {
                    return echConfig;
                }
            }

            offset += rdLength;
        }

        return null;
    }

    private static byte[]? GetEchParam(byte[] message, int rdataStart, int rdLength)
    {
        if (rdLength < 2)
        {
            return null;
        }

        ushort priority = BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(rdataStart, 2));
        if (priority == 0)
        {
            return null;
        }

        int offset = rdataStart + 2;
        if (!TrySkipDnsName(message, ref offset))
        {
            return null;
        }

        int rdataEnd = rdataStart + rdLength;
        while (offset + 4 <= rdataEnd)
        {
            ushort paramKey = BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(offset, 2));
            offset += 2;
            ushort paramLength = BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(offset, 2));
            offset += 2;

            if (offset + paramLength > rdataEnd)
            {
                break;
            }

            if (paramKey == 5) // ech (RFC 9460)
            {
                return paramLength > 0 ? message.AsSpan(offset, paramLength).ToArray() : null;
            }

            offset += paramLength;
        }

        return null;
    }

    private static IPAddress[] ParseIpAddresses(params string[] rawAddresses)
    {
        var list = new List<IPAddress>();
        foreach (var raw in rawAddresses)
        {
            if (IPAddress.TryParse(raw, out var ip))
            {
                list.Add(ip);
            }
        }
        return list.ToArray();
    }
}
