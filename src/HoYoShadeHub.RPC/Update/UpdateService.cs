using Microsoft.Extensions.Logging;
using Polly;
using Polly.Retry;
using Snap.HPatch;
using HoYoShadeHub.RPC.GameInstall;
using HoYoShadeHub.RPC.Update.Metadata;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace HoYoShadeHub.RPC.Update;

internal class UpdateService
{

    private readonly ILogger<UpdateService> _logger;

    private readonly HttpClient _httpClient;

    private readonly ResiliencePipeline _polly;



    public UpdateService(ILogger<UpdateService> logger, HttpClient httpClient)
    {
        _logger = logger;
        _httpClient = httpClient;
        _polly = new ResiliencePipelineBuilder().AddRetry(new RetryStrategyOptions
        {
            MaxRetryAttempts = 5,
            BackoffType = DelayBackoffType.Linear
        }).Build();
    }



    private string targetPath;

    private string updateCacheFolder;

    private ReleaseManifest releaseManifest;

    private string? proxyUrl;

    private ConcurrentDictionary<string, string> currentVersionFilesHash;



    public UpdateState State { get; private set; }

    private int progress_TotalFileCount;
    public int Progress_TotalFileCount => progress_TotalFileCount;

    private int progress_DownloadFileCount;
    public int Progress_DownloadFileCount => progress_DownloadFileCount;

    private long progress_TotalBytes;
    public long Progress_TotalBytes => progress_TotalBytes;

    /// <summary>
    /// Files being downloaded again while verifying; the state is <see cref="UpdateState.Downloading"/> while this is above 0.
    /// </summary>
    private int activeRedownloads;


    private long progress_DownloadBytes;
    public long Progress_DownloadBytes => progress_DownloadBytes;


    public string ErrorMessage { get; set; }




    public UpdateProgress GetUpdateProgress()
    {
        return new UpdateProgress
        {
            State = (int)State,
            TotalFile = Progress_TotalFileCount,
            DownloadFile = Progress_DownloadFileCount,
            TotalBytes = Progress_TotalBytes,
            DownloadBytes = Progress_DownloadBytes,
            ErrorMessage = ErrorMessage,
        };
    }




    #region Prepare




    public async Task PrepareForUpdateAsync(ReleaseManifest manifest, string targetPath, string? proxyUrl, CancellationToken cancellationToken = default)
    {
        try
        {
            _logger.LogInformation("Prepare for update HoYoShade Hub");
            State = UpdateState.Pending;
            this.targetPath = targetPath;
            this.proxyUrl = proxyUrl;
            releaseManifest = manifest;
            updateCacheFolder = Path.Combine(AppConfig.CacheFolder, "HoYoShadeHub\\update");
            Directory.CreateDirectory(updateCacheFolder);
            await GetCurrentVersionFilesHashAsync(cancellationToken);
            await UpdateAsync(cancellationToken);
            _logger.LogInformation("Update finished");
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Prepare for update canceled");
            State = UpdateState.Stop;
        }
        catch (Exception ex)
        {
            // Stop means "cancelled by the user" to the client, so a real failure must be reported as Error.
            _logger.LogError(ex, "Prepare for update");
            ErrorMessage = ex.Message;
            State = UpdateState.Error;
        }
    }



    public async Task GetCurrentVersionFilesHashAsync(CancellationToken cancellationToken = default)
    {
        if (currentVersionFilesHash is null)
        {
            var files = Directory.GetFiles(AppContext.BaseDirectory, "*", SearchOption.AllDirectories);
            var releaseFiles = new ConcurrentDictionary<string, string>();
            await Parallel.ForEachAsync(files, cancellationToken, async (file, token) =>
            {
                try
                {
                    using var fs = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    var sha256 = await SHA256.HashDataAsync(fs, cancellationToken);
                    lock (releaseFiles)
                    {
                        releaseFiles[Convert.ToHexStringLower(sha256)] = file;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Calculate file hash failed: {file}", file);
                }
            });
            currentVersionFilesHash = releaseFiles;
        }
    }





    #endregion




    #region Update





    public async Task UpdateAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            // Check every path in the manifest before anything is downloaded, written or deleted.
            ValidateManifestPaths();
            BackupVersionIni();
            State = UpdateState.Downloading;
            await DownloadFilesAsync(cancellationToken);
            State = UpdateState.Pending;
            await PatchAndVerifyAsync(cancellationToken);
            DeleteOldFiles();
            DeleteUpdateCacheFolder();
            await Task.Delay(1000, cancellationToken);
            State = UpdateState.Finish;
            _logger.LogInformation("Update HoYoShadeHub finished");
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Update HoYoShadeHub canceled, restore version.ini");
            State = UpdateState.Stop;
            RestoreVersionIni();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Update HoYoShadeHub failed, restore version.ini");
            State = UpdateState.Error;
            ErrorMessage = ex.Message;
            RestoreVersionIni();
        }
    }



    /// <summary>
    /// The manifest is not signed and this process runs as administrator: make sure every path it names stays
    /// inside the install folder, and every file id is a plain file name inside the update cache folder.
    /// </summary>
    private void ValidateManifestPaths()
    {
        foreach (var file in releaseManifest.Files ?? [])
        {
            UpdatePathGuard.GetPathInside(targetPath, file.Path, "file path");
            if (file.Id is not null)
            {
                UpdatePathGuard.GetFileNameOnly(file.Id, "file id");
            }
            if (file.Patch?.Id is not null)
            {
                UpdatePathGuard.GetFileNameOnly(file.Patch.Id, "patch id");
            }
        }
        foreach (var item in releaseManifest.DeleteFiles ?? [])
        {
            UpdatePathGuard.GetPathInside(targetPath, item, "path to delete");
        }
    }



    private void BackupVersionIni()
    {
        var ini = Path.Combine(targetPath, "version.ini");
        var backup = Path.Combine(updateCacheFolder, "version.ini");
        if (File.Exists(backup))
        {
            File.Delete(backup);
        }
        if (File.Exists(ini))
        {
            File.Copy(ini, Path.Combine(updateCacheFolder, "version.ini"), true);
        }
    }



    private void RestoreVersionIni()
    {
        var ini = Path.Combine(updateCacheFolder, "version.ini");
        if (File.Exists(ini))
        {
            File.Copy(ini, Path.Combine(targetPath, "version.ini"), true);
        }
    }



    private async Task DownloadFilesAsync(CancellationToken cancellationToken = default)
    {
        progress_DownloadBytes = 0;
        progress_DownloadFileCount = 0;
        progress_TotalBytes = 0;
        progress_TotalFileCount = 0;
        if (releaseManifest.DiffVersion is null)
        {
            foreach (var item in releaseManifest.Files)
            {
                if (!(currentVersionFilesHash?.TryGetValue(item.Hash, out var value) ?? false))
                {
                    progress_TotalBytes += item.CompressedSize;
                    progress_TotalFileCount += 1;
                }
            }
        }
        else
        {
            progress_TotalBytes = releaseManifest.DiffSize;
            progress_TotalFileCount = releaseManifest.DiffFileCount;
        }

        List<(string Id, long Size, string Hash)> list = new();
        foreach (var item in releaseManifest.Files)
        {
            if (item.Patch is null && !currentVersionFilesHash!.ContainsKey(item.Hash))
            {
                list.Add((item.Id, item.CompressedSize, item.CompressedHash));
            }
            else if (item.Patch?.Id is not null && item.Patch?.PatchHash is not null)
            {
                list.Add((item.Patch.Id, item.Patch.PatchSize, item.Patch.PatchHash));
            }
        }
        list = list.DistinctBy(x => x.Id).ToList();

        _logger.LogInformation("Update HoYoShadeHub, downloading {count} files, file size: {size}", Progress_TotalFileCount, Progress_TotalBytes);
        await Parallel.ForEachAsync(list, cancellationToken, async (item, token) =>
        {
            await _polly.ExecuteAsync(async (pollyToken) => await DownloadReleaseFileAsync(item, pollyToken), token);
        });
        _logger.LogInformation("Update HoYoShadeHub, downloading files finished");
    }



    private async Task PatchAndVerifyAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Update HoYoShadeHub, patching and verifying files");
        await Parallel.ForEachAsync(releaseManifest.Files, cancellationToken, async (releaseFile, token) =>
        {
            try
            {
                await DecompressOrPatchFileAsync(releaseFile, token);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Decompress or patch file failed: {file}", releaseFile.Path);
            }
            await _polly.ExecuteAsync(async (pollyToken) => await VerifyAndDownloadFileAsync(releaseFile, pollyToken), token);
        });
    }



    private async Task DownloadReleaseFileAsync((string Id, long Size, string Hash) item, CancellationToken cancellationToken = default)
    {
        string url = releaseManifest.UrlPrefix + item.Id;
        
        // Apply proxy if provided
        if (!string.IsNullOrWhiteSpace(proxyUrl))
        {
            url = $"{proxyUrl.TrimEnd('/')}/{url.TrimStart('/')}";
        }
        
        string path = Path.Combine(updateCacheFolder, UpdatePathGuard.GetFileNameOnly(item.Id, "file id"));

        using var fs = File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        long initialBytes = fs.Length;
        long sessionDownloadedBytes = 0;
        Interlocked.Add(ref progress_DownloadBytes, initialBytes);
        if (fs.Length < item.Size)
        {
            try
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url) { VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher };
                if (fs.Length > 0)
                {
                    request.Headers.Range = new RangeHeaderValue(fs.Length, null);
                }
                using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                response.EnsureSuccessStatusCode();
                if (response.StatusCode == System.Net.HttpStatusCode.PartialContent && response.Content.Headers.ContentRange?.From is not null)
                {
                    fs.Position = response.Content.Headers.ContentRange.From.Value;
                }
                else
                {
                    fs.SetLength(0);
                    fs.Position = 0;
                    Interlocked.Add(ref progress_DownloadBytes, -initialBytes);
                    initialBytes = 0;
                }
                using var hs = await response.Content.ReadAsStreamAsync(cancellationToken);
                var buffer = new byte[1 << 16];
                int length;
                while ((length = await hs.ReadAsync(buffer, cancellationToken)) != 0)
                {
                    await fs.WriteAsync(buffer.AsMemory(0, length), cancellationToken);
                    sessionDownloadedBytes += length;
                    Interlocked.Add(ref progress_DownloadBytes, length);
                }
            }
            catch
            {
                Interlocked.Add(ref progress_DownloadBytes, -(initialBytes + sessionDownloadedBytes));
                throw;
            }
        }
        await fs.FlushAsync(cancellationToken);
        Interlocked.Increment(ref progress_DownloadFileCount);

        fs.Position = 0;
        var sha256 = await SHA256.HashDataAsync(fs, cancellationToken);
        if (string.Equals(Convert.ToHexString(sha256), item.Hash, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        _logger.LogWarning("Checksum failed: {path}", path);
        fs.Dispose();
        File.Delete(path);
        Interlocked.Add(ref progress_DownloadBytes, -(initialBytes + sessionDownloadedBytes));
        Interlocked.Decrement(ref progress_DownloadFileCount);
        throw new Exception($"Checksum failed: {path}");
    }


    private async Task DecompressOrPatchFileAsync(ReleaseFile releaseFile, CancellationToken cancellationToken = default)
    {
        string path = UpdatePathGuard.GetPathInside(targetPath, releaseFile.Path, "file path");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (releaseFile.Patch is null && currentVersionFilesHash.TryGetValue(releaseFile.Hash, out string? oldPath))
        {
            File.Copy(oldPath, path, true);
        }
        else if (releaseFile.Patch is null)
        {
            string downloadPath = Path.Combine(updateCacheFolder, UpdatePathGuard.GetFileNameOnly(releaseFile.Id, "file id"));
            if (File.Exists(downloadPath))
            {
                using var zstdFs = File.OpenRead(downloadPath);
                using var fs = File.Open(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                using var decompressionStream = new ZstdSharp.DecompressionStream(zstdFs);
                await decompressionStream.CopyToAsync(fs, cancellationToken);
            }
        }
        else if (currentVersionFilesHash.TryGetValue(releaseFile.Patch.OldFileHash, out string? oldPath2) && new FileInfo(oldPath2).Length == releaseFile.Patch.OldFileSize)
        {
            if (releaseFile.Patch.Id is null)
            {
                File.Copy(oldPath2, path, true);
            }
            else
            {
                string patchPath = Path.Combine(updateCacheFolder, UpdatePathGuard.GetFileNameOnly(releaseFile.Patch.Id, "patch id"));
                if (File.Exists(patchPath))
                {
                    using var oldFs = File.Open(oldPath2, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var newFs = File.Open(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    using var patchFs = new FileSliceStream(patchPath, releaseFile.Patch.Offset, releaseFile.Patch.Length == 0 ? releaseFile.Patch.PatchSize : releaseFile.Patch.Length);
                    HPatch.PatchZstandard(oldFs, patchFs, newFs);
                }
            }
        }
    }


    private async Task VerifyAndDownloadFileAsync(ReleaseFile releaseFile, CancellationToken cancellationToken = default)
    {
        string path = UpdatePathGuard.GetPathInside(targetPath, releaseFile.Path, "file path");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var fs = File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        bool redownloaded = false;
        long redownloadedBytes = 0;
        if (fs.Length != releaseFile.Size)
        {
            // Decompressing or patching did not produce the file (for example the old file a patch needs was missing
            // or changed), so the whole file is downloaded again. Count it in the progress, otherwise the progress bar
            // sits still (often at 100 %) while a possibly large file is downloading.
            string url = releaseManifest.UrlPrefix + releaseFile.Id;
            if (!string.IsNullOrWhiteSpace(proxyUrl))
            {
                url = $"{proxyUrl.TrimEnd('/')}/{url.TrimStart('/')}";
            }
            redownloaded = true;
            Interlocked.Add(ref progress_TotalBytes, releaseFile.CompressedSize);
            Interlocked.Increment(ref progress_TotalFileCount);
            if (Interlocked.Increment(ref activeRedownloads) == 1)
            {
                State = UpdateState.Downloading;
            }
            try
            {
                using var hs = await _httpClient.GetStreamAsync(url, cancellationToken);
                using var countingStream = new ReadProgressStream(hs, read =>
                {
                    redownloadedBytes += read;
                    Interlocked.Add(ref progress_DownloadBytes, read);
                });
                fs.SetLength(0);
                using var zstdStream = new ZstdSharp.DecompressionStream(countingStream);
                await zstdStream.CopyToAsync(fs, cancellationToken);
                fs.Position = 0;
                Interlocked.Increment(ref progress_DownloadFileCount);
            }
            catch
            {
                RollBackRedownloadProgress(releaseFile, redownloadedBytes, fileCounted: false);
                throw;
            }
            finally
            {
                if (Interlocked.Decrement(ref activeRedownloads) == 0)
                {
                    State = UpdateState.Pending;
                }
            }
        }
        var sha256 = await SHA256.HashDataAsync(fs, cancellationToken);
        if (!string.Equals(Convert.ToHexStringLower(sha256), releaseFile.Hash, StringComparison.OrdinalIgnoreCase))
        {
            fs.Dispose();
            File.Delete(path);
            if (redownloaded)
            {
                // The retry downloads it again and counts it again.
                RollBackRedownloadProgress(releaseFile, redownloadedBytes, fileCounted: true);
            }
            throw new Exception($"Checksum failed: {path}");
        }
    }


    private void RollBackRedownloadProgress(ReleaseFile releaseFile, long downloadedBytes, bool fileCounted)
    {
        Interlocked.Add(ref progress_DownloadBytes, -downloadedBytes);
        Interlocked.Add(ref progress_TotalBytes, -releaseFile.CompressedSize);
        Interlocked.Decrement(ref progress_TotalFileCount);
        if (fileCounted)
        {
            Interlocked.Decrement(ref progress_DownloadFileCount);
        }
    }


    /// <summary>
    /// Read-only pass-through stream that reports how many bytes were read from the inner stream.
    /// </summary>
    private sealed class ReadProgressStream(Stream inner, Action<int> onRead) : Stream
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = inner.Read(buffer, offset, count);
            onRead(read);
            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            int read = inner.Read(buffer);
            onRead(read);
            return read;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            int read = await inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken);
            onRead(read);
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await inner.ReadAsync(buffer, cancellationToken);
            onRead(read);
            return read;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }



    private void DeleteOldFiles()
    {
        try
        {
            if (releaseManifest.DeleteFiles is null)
            {
                return;
            }
            foreach (var item in releaseManifest.DeleteFiles)
            {
                string path = UpdatePathGuard.GetPathInside(targetPath, item, "path to delete");
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Delete old files");
        }
    }


    private void DeleteUpdateCacheFolder()
    {
        try
        {
            Directory.Delete(updateCacheFolder, true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Delete update cache folder");
        }
    }




    #endregion



}
