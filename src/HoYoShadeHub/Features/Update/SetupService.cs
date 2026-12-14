using Microsoft.Extensions.Logging;
using HoYoShadeHub.Core.Networking;
using HoYoShadeHub.Helpers;
using HoYoShadeHub.RPC.Update;
using HoYoShadeHub.RPC.Update.Metadata;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace HoYoShadeHub.Features.Update;

internal class SetupService
{

    private readonly ILogger<SetupService> _logger;

    private readonly HttpClient _httpClient;

    private readonly MetadataClient _metadataClient;


    public SetupService(ILogger<SetupService> logger, HttpClient httpClient, MetadataClient metadataClient)
    {
        _logger = logger;
        _httpClient = httpClient;
        _metadataClient = metadataClient;
    }


    public long SetupTotalBytes { get; private set; }

    public long SetupDownloadBytes { get; private set; }



    private async Task<ReleaseInfoDetail> GetReleaseInfoDetailAsync(CancellationToken cancellationToken = default)
    {
        return await _metadataClient.GetReleaseInfoAsync(AppConfig.EnablePreviewRelease, RuntimeInformation.ProcessArchitecture, AppConfig.InstallType, cancellationToken);
    }



    public Task<string?> DownloadSetupAsync(ReleaseInfoDetail? detail, CancellationToken cancellationToken = default)
    {
        return DownloadSetupAsync(detail, -1, cancellationToken);
    }

    public async Task<string?> DownloadSetupAsync(ReleaseInfoDetail? detail, int serverIndex, CancellationToken cancellationToken = default)
    {
        detail ??= await GetReleaseInfoDetailAsync(cancellationToken);

        if (detail?.Setup is null)
        {
            return null;
        }

        // The file name comes from unsigned release info and the file is later started as administrator:
        // only accept a plain file name, so it is always saved inside the cache folder.
        string setupPath = Path.Combine(AppConfig.CacheFolder, UpdatePathGuard.GetFileNameOnly(detail.Setup.FileName, "setup file name"));
        string rawUrl = detail.Setup.Url;
        long size = detail.Setup.Size;
        string hash = detail.Setup.Hash;

        if (File.Exists(setupPath))
        {
            if (await CheckSHA256Async(setupPath, size, hash, cancellationToken))
            {
                return setupPath;
            }
            if (new FileInfo(setupPath).Length >= size)
            {
                // Complete (or oversized) but wrong: start over.
                File.Delete(setupPath);
            }
            // Otherwise it is a partial download from an earlier attempt; DownloadFileAsync resumes it with a Range request.
        }

        SetupTotalBytes = detail.Setup.Size;

        int[] serverSequence = serverIndex == -1
            ? CloudProxyManager.GetAutoSelectFallbackSequence(true) // [1, 2, 3] -> Cloudflare, Tencent, Alibaba
            : new[] { serverIndex };

        Exception? lastFallbackException = null;

        foreach (var currentServerIndex in serverSequence)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string?[] proxies = currentServerIndex == 1
                ? new string?[] { null }
                : LauncherUpdateProxyManager.GetAllProxiesForServer(currentServerIndex).OrderBy(_ => Random.Shared.Next()).ToArray();

            if (proxies.Length == 0)
            {
                proxies = new string?[] { null };
            }

            foreach (var proxy in proxies)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string currentUrl = string.IsNullOrWhiteSpace(proxy)
                    ? rawUrl
                    : $"{proxy}/{rawUrl}";

                try
                {
                    await DownloadFileAsync(setupPath, currentUrl, size, hash, cancellationToken);
                    if (File.Exists(setupPath) && await CheckSHA256Async(setupPath, size, hash, cancellationToken))
                    {
                        return setupPath;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Includes HttpClient timeouts (TaskCanceledException without our token cancelled): try the next proxy.
                    lastFallbackException = ex;
                    _logger.LogWarning(ex, "Failed to download setup from server {ServerIndex} (proxy: {ProxyUrl}), switching to next available option.", currentServerIndex, proxy ?? "Direct");
                    if (ex is InvalidDataException && File.Exists(setupPath))
                    {
                        // Checksum mismatch: the data is bad, start the next proxy from scratch.
                        try { File.Delete(setupPath); } catch { }
                    }
                    // On a network error the downloaded part is kept, and the next proxy resumes it (same file behind every proxy;
                    // the SHA256 check at the end still catches a bad mix).
                }
            }
        }

        throw lastFallbackException ?? new HttpRequestException("Failed to download setup from all fallback servers.");
    }


    private async Task DownloadFileAsync(string path, string url, long size, string hash, CancellationToken cancellationToken = default)
    {
        using var fs = File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        await DownloadFileAsync(fs, url, size, hash, cancellationToken);
    }


    private async Task DownloadFileAsync(Stream stream, string url, long size, string hash, CancellationToken cancellationToken = default)
    {
        bool success = false;
        for (int i = 0; i < 3; i++)
        {
            SetupDownloadBytes = stream.Length;
            if (stream.Length < SetupTotalBytes)
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher;
                request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(stream.Length, null);
                using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentRange?.From is not null)
                {
                    stream.Position = response.Content.Headers.ContentRange.From.Value;
                    SetupDownloadBytes = stream.Position;
                }
                else
                {
                    stream.Position = 0;
                    stream.SetLength(0);
                    SetupDownloadBytes = 0;
                }
                using var hs = await response.Content.ReadAsStreamAsync(cancellationToken);
                int read = 0;
                Memory<byte> buffer = new byte[8192];
                while ((read = await hs.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await stream.WriteAsync(buffer[..read], cancellationToken);
                    SetupDownloadBytes += read;
                }
                SetupDownloadBytes = stream.Length;
            }
            stream.Position = 0;
            if (await CheckSHA256Async(stream, hash, cancellationToken))
            {
                success = true;
                break;
            }
            stream.SetLength(0);
        }
        if (!success)
        {
            throw new InvalidDataException("Setup file checksum mismatched.");
        }
    }


    private async Task<bool> CheckSHA256Async(string path, long size, string hash, CancellationToken cancellationToken)
    {
        try
        {
            if (new FileInfo(path).Length != size)
            {
                return false;
            }
            using var fs = File.OpenRead(path);
            return await CheckSHA256Async(fs, hash, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A cancelled check is not a mismatch: do not let the caller delete the file.
            throw;
        }
        catch
        {
            return false;
        }
    }

    private async Task<bool> CheckSHA256Async(Stream stream, string hash, CancellationToken cancellationToken)
    {
        try
        {
            using var sha256 = System.Security.Cryptography.SHA256.Create();
            var result = await sha256.ComputeHashAsync(stream, cancellationToken);
            return string.Equals(Convert.ToHexString(result), hash, StringComparison.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }


    public Task UpdateAsync(ReleaseInfoDetail detail, CancellationToken cancellationToken = default)
    {
        return UpdateAsync(detail, -1, cancellationToken);
    }

    public async Task UpdateAsync(ReleaseInfoDetail detail, int serverIndex, CancellationToken cancellationToken = default)
    {
        string? setupPath = await DownloadSetupAsync(detail, serverIndex, cancellationToken);
        if (setupPath is null || !File.Exists(setupPath))
        {
            throw new NotSupportedException("Update is not supported.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        Process.Start(new ProcessStartInfo
        {
            FileName = setupPath,
            UseShellExecute = true,
            Verb = "runas",
            Arguments = $"""
                update --InstallFolder "{AppContext.BaseDirectory.TrimEnd('\\')}" --OldVersion "{AppConfig.AppVersion}" --NewVersion "{detail.Version}" --Preview "{AppConfig.EnablePreviewRelease}" --pid {Environment.ProcessId}
                """,
        });
    }

}
