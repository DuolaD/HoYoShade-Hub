using System.Diagnostics;
using System.Net;
using System.Net.Http;

namespace HoYoShadeHub.Core.Networking;

/// <summary>
/// What <see cref="DohService.ProbeProviderAsync"/> found out about one DoH provider.
/// </summary>
/// <param name="Latency">Same result as <see cref="DohService.MeasureDohLatencyAsync(DohProvider, CancellationToken)"/>.</param>
/// <param name="TamperCheckAddresses">
/// The provider's A records for <see cref="DohService.TamperCheckHost"/> (empty when the query failed or the name
/// was not resolved). Compared between providers to find the ones that filter or rewrite answers.
/// </param>
/// <param name="HasEchConfig">
/// True if the provider returned the HTTPS record of <see cref="DohService.EchCheckHost"/> with its ech parameter.
/// Some providers drop HTTPS records or strip the ech parameter, which turns ECH off for every site.
/// </param>
public readonly record struct DohProbeResult(DohLatencyResult Latency, IPAddress[] TamperCheckAddresses, bool HasEchConfig)
{
    public static DohProbeResult Failed(DohLatencyStatus status) => new(new DohLatencyResult(status, -1), [], false);
}


public static partial class DohService
{
    /// <summary>Name every honest provider resolves to the same addresses; censors filter or poison it.</summary>
    public const string TamperCheckHost = "raw.githubusercontent.com";

    /// <summary>Name that always publishes an ECH config in its HTTPS record.</summary>
    public const string EchCheckHost = "crypto.cloudflare.com";

    private static readonly TimeSpan DohCheckQueryTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Queries timed per measurement, after the first one. On a new connection the first few often take two round
    /// trips instead of one, so with only a couple of samples the result says more about luck than about the provider.
    /// </summary>
    private const int DohLatencySamples = 10;

    /// <summary>No new query is started after this long, so slow providers do not hold up the result.</summary>
    private static readonly TimeSpan DohLatencySamplingTime = TimeSpan.FromSeconds(6);


    /// <summary>
    /// Measures <paramref name="provider"/> like <see cref="MeasureDohLatencyAsync(DohProvider, CancellationToken)"/>, then,
    /// on the same connection, asks it for <see cref="TamperCheckHost"/> (A) and <see cref="EchCheckHost"/> (HTTPS).
    /// Never touches the shared DoH connection, the DoH server address cache or the DNS cache.
    /// Only the caller's cancellation is thrown.
    /// </summary>
    public static async Task<DohProbeResult> ProbeProviderAsync(DohProvider provider, CancellationToken cancellationToken = default)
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
            return DohProbeResult.Failed(DohLatencyStatus.Timeout);
        }
        catch
        {
            return DohProbeResult.Failed(DohLatencyStatus.Failed);
        }

        if (addresses.Length == 0)
        {
            return DohProbeResult.Failed(DohLatencyStatus.Failed);
        }

        return await ProbeDohEndpointAsync(endpoint.DohEndpoint, OrderAddressesByPreference(addresses), DohLatencyTimeout, includeChecks: true, cancellationToken);
    }


    /// <summary>
    /// Sends up to 1 + <see cref="DohLatencySamples"/> DoH queries to <paramref name="dohEndpoint"/> over one connection
    /// to <paramref name="addresses"/> and keeps the fastest, without the first one (it includes the TLS handshake). With <paramref name="includeChecks"/>,
    /// then asks for the tamper check and ECH check names (each with its own timeout; a failure there only leaves the
    /// matching field empty).
    /// </summary>
    internal static async Task<DohProbeResult> ProbeDohEndpointAsync(string dohEndpoint, IPAddress[] addresses, TimeSpan timeout, bool includeChecks, CancellationToken cancellationToken)
    {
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

        DohLatencyResult latency;
        using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeoutCts.CancelAfter(timeout);
            long best = long.MaxValue;
            try
            {
                var sampling = Stopwatch.StartNew();
                for (int i = 0; i <= DohLatencySamples && (i < 3 || sampling.Elapsed < DohLatencySamplingTime); i++)
                {
                    var stopwatch = Stopwatch.StartNew();
                    await SendDohLatencyQueryAsync(client, dohEndpoint, timeoutCts.Token);
                    stopwatch.Stop();
                    if (i > 0)
                    {
                        best = Math.Min(best, stopwatch.ElapsedMilliseconds);
                    }
                }
                latency = new(DohLatencyStatus.Ok, best);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Only the caller's cancellation propagates.
                throw;
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
            {
                if (best == long.MaxValue)
                {
                    return DohProbeResult.Failed(DohLatencyStatus.Timeout);
                }
                // Slow, but it did answer.
                latency = new(DohLatencyStatus.Ok, best);
            }
            catch
            {
                return DohProbeResult.Failed(DohLatencyStatus.Failed);
            }
        }

        if (!includeChecks)
        {
            return new(latency, [], false);
        }

        IPAddress[] tamperCheckAddresses = [];
        byte[]? echConfig = null;
        try
        {
            using var checkCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            checkCts.CancelAfter(DohCheckQueryTimeout);
            byte[] query = BuildDnsQueryMessage(TamperCheckHost, 1);
            byte[] answer = await SendDohProbeQueryAsync(client, dohEndpoint, query, checkCts.Token);
            tamperCheckAddresses = ParseDnsResponse(answer, 1, query).Addresses;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
        }

        try
        {
            using var checkCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            checkCts.CancelAfter(DohCheckQueryTimeout);
            byte[] query = BuildDnsQueryMessage(EchCheckHost, 65);
            byte[] answer = await SendDohProbeQueryAsync(client, dohEndpoint, query, checkCts.Token);
            echConfig = ParseDnsResponse65(answer, query);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
        }

        return new(latency, tamperCheckAddresses, echConfig != null);
    }


    private static async Task<byte[]> SendDohProbeQueryAsync(HttpClient client, string dohEndpoint, byte[] queryMessage, CancellationToken cancellationToken)
    {
        string dnsParam = Convert.ToBase64String(queryMessage).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        using var request = CreateDohRequest($"{dohEndpoint}?dns={dnsParam}");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }
}
