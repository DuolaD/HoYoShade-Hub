using HoYoShadeHub.Helpers;
using HoYoShadeHub.RPC.Update;
using HoYoShadeHub.RPC.Update.Metadata;
using Microsoft.Extensions.Logging;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace HoYoShadeHub.Features.Update;

internal enum PortableUpdateOutcome
{
    /// <summary>The update finished.</summary>
    Finished,

    /// <summary>The window was closed, the user cancelled, or the user declined the UAC prompt for the RPC process.</summary>
    Cancelled,

    /// <summary>This installation cannot be updated automatically.</summary>
    NotSupported,

    /// <summary>Every server and proxy failed.</summary>
    Failed,
}

internal readonly record struct PortableUpdateResult(PortableUpdateOutcome Outcome, string? ErrorMessage);

/// <summary>
/// Runs a portable update, falling back across launcher update servers and their proxy nodes.
/// Kept apart from UpdateWindow so the fallback rules can be tested without UI.
/// </summary>
internal static class PortableUpdateRunner
{
    /// <param name="updateService">The service that runs one update attempt through the RPC process.</param>
    /// <param name="release">The release to update to.</param>
    /// <param name="selectedServerIndex">-1 for Auto Select, otherwise the server index (1 = Cloudflare, 2 = Tencent Cloud, 3 = Alibaba Cloud).</param>
    /// <param name="pingServerAsync">Pings a server in Auto Select mode; a negative result means unreachable.</param>
    /// <param name="beforeEachAttempt">Called before each update attempt (the window uses it to reset the error and restart its progress timer).</param>
    /// <param name="logger">Logger.</param>
    /// <param name="cancellationToken">Cancelled when the window closes; once cancelled, no further server or proxy is tried.</param>
    public static async Task<PortableUpdateResult> RunAsync(
        UpdateService updateService,
        ReleaseInfoDetail release,
        int selectedServerIndex,
        Func<int, CancellationToken, Task<long>> pingServerAsync,
        Action? beforeEachAttempt,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        int[] serverSequence = selectedServerIndex == -1
            ? CloudProxyManager.GetAutoSelectFallbackSequence(true)
            : [selectedServerIndex];

        bool attempted = false;
        string? lastError = null;

        foreach (var serverIndex in serverSequence)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return new(PortableUpdateOutcome.Cancelled, null);
            }

            if (selectedServerIndex == -1)
            {
                long ping;
                try
                {
                    ping = await pingServerAsync(serverIndex, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return new(PortableUpdateOutcome.Cancelled, null);
                }
                if (ping < 0)
                {
                    logger.LogWarning("Server {ServerIndex} ping failed, skipping.", serverIndex);
                    continue;
                }
            }

            string?[] proxies = serverIndex == 1
                ? new string?[] { null }
                : LauncherUpdateProxyManager.GetAllProxiesForServer(serverIndex).OrderBy(_ => Random.Shared.Next()).ToArray();
            if (proxies.Length == 0)
            {
                proxies = [null];
            }

            foreach (var proxyUrl in proxies)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return new(PortableUpdateOutcome.Cancelled, null);
                }

                beforeEachAttempt?.Invoke();
                attempted = true;
                await updateService.StartUpdateAsync(release, proxyUrl, cancellationToken);

                if (cancellationToken.IsCancellationRequested)
                {
                    return new(PortableUpdateOutcome.Cancelled, null);
                }

                switch (updateService.State)
                {
                    case UpdateState.Finish:
                        return new(PortableUpdateOutcome.Finished, null);
                    case UpdateState.NotSupport:
                        // Switching servers cannot help.
                        return new(PortableUpdateOutcome.NotSupported, updateService.ErrorMessage);
                    case UpdateState.Stop:
                        // The user cancelled, e.g. declined the UAC prompt for the RPC process.
                        logger.LogInformation("Update stopped by the user (proxy: {ProxyUrl}).", proxyUrl ?? "Direct");
                        return new(PortableUpdateOutcome.Cancelled, null);
                    default:
                        if (!string.IsNullOrWhiteSpace(updateService.ErrorMessage))
                        {
                            lastError = updateService.ErrorMessage;
                        }
                        logger.LogWarning("Update failed on server {ServerIndex} (proxy: {ProxyUrl}): {Error}", serverIndex, proxyUrl ?? "Direct", updateService.ErrorMessage);
                        break;
                }
            }
        }

        logger.LogError("All servers failed for update.");
        string errorMessage = lastError
            ?? (attempted ? Lang.DownloadGamePage_UnknownError : Lang.UpdateService_AllUpdateServersUnreachable);
        return new(PortableUpdateOutcome.Failed, errorMessage);
    }
}
