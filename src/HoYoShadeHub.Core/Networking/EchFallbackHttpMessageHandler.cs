using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace HoYoShadeHub.Core.Networking;

public class EchFallbackHttpMessageHandler : DelegatingHandler
{
    // Upper bound for the whole header section (all redirect hops included) read from curl's stdout.
    private const int MaxHeaderBytes = 256 * 1024;

    // Upper bound for the stderr text kept for error messages.
    private const int MaxStderrChars = 4096;

    // Request headers that must not be forwarded to curl:
    // - Accept-Encoding: curl would not decompress the body, but the caller expects decoded content
    //   (SocketsHttpHandler.AutomaticDecompression). Without it the server sends identity encoding,
    //   which also keeps Range/Content-Range offsets meaningful.
    // - Content-Length / Transfer-Encoding / Host / Connection: framing is curl's job.
    private static readonly HashSet<string> SkippedRequestHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Accept-Encoding",
        "Content-Length",
        "Transfer-Encoding",
        "Connection",
        "Host",
    };

    // Response headers describing curl's own framing, which no longer applies to the stream we hand back.
    private static readonly HashSet<string> SkippedResponseHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Transfer-Encoding",
        "Connection",
        "Keep-Alive",
    };

    private readonly bool? _enableEchOverride;
    private readonly DohProvider? _dohProviderOverride;

    public EchFallbackHttpMessageHandler(HttpMessageHandler innerHandler)
        : base(innerHandler)
    {
    }

    public EchFallbackHttpMessageHandler(HttpMessageHandler innerHandler, bool? enableEch, DohProvider? dohProvider)
        : base(innerHandler)
    {
        _enableEchOverride = enableEch;
        _dohProviderOverride = dohProvider;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        bool enableEch = _enableEchOverride ?? DohService.EnableEch;
        if (enableEch && request.RequestUri != null)
        {
            var host = request.RequestUri.Host;
            byte[]? echConfig = null;
            try
            {
                echConfig = await DohService.GetEchConfigAsync(host, cancellationToken, _dohProviderOverride, enableEch);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Ignored
            }

            if (echConfig != null)
            {
                // Fast path: hand curl the ECH config and the host's addresses we already resolved (and cached),
                // so the curl process does not repeat the DoH lookups itself (about half of each request's time).
                string? targetResolve = await TryGetCurlResolveArgumentAsync(request.RequestUri, cancellationToken);
                var response = await TryCurlExecuteAsync(request, echConfig, targetResolve, cancellationToken);
                if (response != null)
                {
                    return response;
                }

                // No response: most likely the cached ECH config is stale (Cloudflare rotates its keys and curl then
                // fails with "ECH required" instead of falling back to a plain SNI) or the pinned address stopped
                // answering. Refresh the cached config for later requests and retry the old way, with curl doing
                // its own DoH lookups.
                DohService.InvalidateEchConfig(host);
                try
                {
                    await DohService.GetEchConfigAsync(host, cancellationToken, _dohProviderOverride, enableEch);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // Ignored
                }

                response = await TryCurlExecuteAsync(request, null, null, cancellationToken);
                if (response != null)
                {
                    return response;
                }
            }
        }

        // Default path: standard TLS
        return await base.SendAsync(request, cancellationToken);
    }

    private async Task<string?> TryGetCurlResolveArgumentAsync(Uri uri, CancellationToken cancellationToken)
    {
        try
        {
            // The ECH path only runs with DoH on (no ECH config without DoH), so resolve through DoH.
            return await DohService.GetCurlResolveArgumentAsync(uri.Host, uri.Port, cancellationToken, _dohProviderOverride, enabledOverride: true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }


    private async Task<HttpResponseMessage?> TryCurlExecuteAsync(HttpRequestMessage request, byte[]? echConfig, string? targetResolve, CancellationToken cancellationToken)
    {
        try
        {
            return await CurlExecuteAsync(request, echConfig, targetResolve, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }


    /// <summary>
    /// Sends the request through curl with ECH enabled.
    /// Returns null when curl could not produce a response (missing binary, DNS/TLS/connect failure, ...),
    /// so the caller falls back to the standard TLS path. Once a status line and headers have been received
    /// the real status code and headers are returned, including 4xx/5xx and 206.
    /// </summary>
    /// <param name="echConfig">ECHConfigList to use (<c>--ech ecl:</c>); null lets curl look it up through DoH.</param>
    /// <param name="targetResolve"><c>--resolve</c> value pinning the request's host; null lets curl resolve it through DoH.</param>
    private async Task<HttpResponseMessage?> CurlExecuteAsync(HttpRequestMessage request, byte[]? echConfig, string? targetResolve, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        string curlPath = Path.Combine(AppContext.BaseDirectory, "curl.exe");
        if (!File.Exists(curlPath))
        {
            return null;
        }

        var url = request.RequestUri!.AbsoluteUri;
        var dohUrl = _dohProviderOverride.HasValue
            ? DohService.GetProviderEndpointUrl(_dohProviderOverride.Value)
            : DohService.GetCurrentDohUrl();
        bool isHead = request.Method == HttpMethod.Head;

        var startInfo = new ProcessStartInfo
        {
            FileName = curlPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        startInfo.ArgumentList.Add("--ech");
        startInfo.ArgumentList.Add("true");
        if (echConfig != null)
        {
            startInfo.ArgumentList.Add("--ech");
            startInfo.ArgumentList.Add($"ecl:{Convert.ToBase64String(echConfig)}");
        }
        startInfo.ArgumentList.Add("--ca-native");

        if (targetResolve != null)
        {
            startInfo.ArgumentList.Add("--resolve");
            startInfo.ArgumentList.Add(targetResolve);
        }

        if (!string.IsNullOrWhiteSpace(dohUrl))
        {
            startInfo.ArgumentList.Add("--doh-url");
            startInfo.ArgumentList.Add(dohUrl);

            // curl resolves the DoH server's own name with the system DNS; pin it to the bootstrap IPs instead.
            string? dohResolve = await DohService.GetCurlDohResolveArgumentAsync(dohUrl, cancellationToken);
            if (dohResolve != null)
            {
                startInfo.ArgumentList.Add("--resolve");
                startInfo.ArgumentList.Add(dohResolve);
            }
        }

        // -s: no progress meter; -S: still print errors to stderr (used in exception messages).
        // No -f: HTTP errors must reach the caller as real status codes instead of being turned into a curl failure.
        startInfo.ArgumentList.Add("-sS");
        startInfo.ArgumentList.Add("-L");
        startInfo.ArgumentList.Add("--suppress-connect-headers");

        if (isHead)
        {
            // -I writes the response headers to stdout and sends no body.
            startInfo.ArgumentList.Add("-I");
        }
        else
        {
            // Write the response headers to stdout in front of the body so they can be parsed.
            startInfo.ArgumentList.Add("-D");
            startInfo.ArgumentList.Add("-");
        }

        foreach (var header in request.Headers)
        {
            if (SkippedRequestHeaders.Contains(header.Key))
            {
                continue;
            }

            foreach (var val in header.Value)
            {
                startInfo.ArgumentList.Add("-H");
                startInfo.ArgumentList.Add($"{header.Key}: {val}");
            }
        }

        string? tempFile = null;
        Process? process = null;
        try
        {
            if (request.Content != null && !isHead)
            {
                // Bytes as-is: --data-binary keeps CR/LF and binary data, unlike -d which strips newlines.
                byte[] body = await request.Content.ReadAsByteArrayAsync(cancellationToken);
                tempFile = Path.Combine(Path.GetTempPath(), $"curl_body_{Guid.NewGuid():N}.bin");
                await File.WriteAllBytesAsync(tempFile, body, cancellationToken);

                foreach (var header in request.Content.Headers)
                {
                    if (SkippedRequestHeaders.Contains(header.Key))
                    {
                        continue;
                    }

                    foreach (var val in header.Value)
                    {
                        startInfo.ArgumentList.Add("-H");
                        startInfo.ArgumentList.Add($"{header.Key}: {val}");
                    }
                }

                startInfo.ArgumentList.Add("--data-binary");
                startInfo.ArgumentList.Add($"@{tempFile}");

                if (request.Method != HttpMethod.Post)
                {
                    startInfo.ArgumentList.Add("-X");
                    startInfo.ArgumentList.Add(request.Method.Method);
                }
            }
            else if (request.Method != HttpMethod.Get && !isHead)
            {
                startInfo.ArgumentList.Add("-X");
                startInfo.ArgumentList.Add(request.Method.Method);
            }

            startInfo.ArgumentList.Add(url);

            process = new Process { StartInfo = startInfo };

            if (!process.Start())
            {
                process.Dispose();
                process = null;
                DeleteTempFile(tempFile);
                return null;
            }

            // Drain stderr in the background so curl never blocks on a full pipe; keep the text for error messages.
            Task<string> stderrTask = ReadStderrAsync(process.StandardError);

            Stream stdout = process.StandardOutput.BaseStream;
            var parsed = await ReadFinalResponseHeadAsync(stdout, cancellationToken);
            if (parsed == null)
            {
                // curl exited (or produced garbage) before a final response head arrived:
                // DNS/TLS/connect failure, ECH unsupported by this curl build, too many redirects, ...
                KillQuietly(process);
                process.Dispose();
                process = null;
                DeleteTempFile(tempFile);
                return null;
            }

            var head = parsed.Value;
            var content = new StreamContent(new ProcessStream(stdout, process, tempFile, head.Leftover, stderrTask, cancellationToken));
            var responseMessage = new HttpResponseMessage(head.StatusCode)
            {
                Version = head.Version,
                ReasonPhrase = head.ReasonPhrase,
                RequestMessage = request,
                Content = content,
            };

            foreach (var (name, value) in head.Headers)
            {
                if (SkippedResponseHeaders.Contains(name))
                {
                    continue;
                }

                // Response headers go to Headers; Content-* and other content headers are rejected there
                // and belong to Content.Headers.
                if (!responseMessage.Headers.TryAddWithoutValidation(name, value))
                {
                    content.Headers.TryAddWithoutValidation(name, value);
                }
            }

            // From here on ProcessStream owns the process and the temp file.
            process = null;
            tempFile = null;
            return responseMessage;
        }
        catch (OperationCanceledException)
        {
            if (process != null)
            {
                KillQuietly(process);
                process.Dispose();
            }
            DeleteTempFile(tempFile);
            throw;
        }
        catch
        {
            if (process != null)
            {
                KillQuietly(process);
                process.Dispose();
            }
            DeleteTempFile(tempFile);
            return null;
        }
    }

    internal readonly record struct CurlResponseHead(
        HttpStatusCode StatusCode,
        Version Version,
        string? ReasonPhrase,
        List<(string Name, string Value)> Headers,
        byte[] Leftover);

    /// <summary>
    /// Reads header blocks written by curl (-D - / -I) until the final response:
    /// skips 1xx interim responses and 3xx responses with a Location header (curl -L follows them).
    /// Returns the final status/headers plus any body bytes that were already read past the header end,
    /// or null if the stream ended or was malformed before a final response head was complete.
    /// </summary>
    internal static async Task<CurlResponseHead?> ReadFinalResponseHeadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var reader = new HeaderLineReader(stream, MaxHeaderBytes);

        while (true)
        {
            string? statusLine = await reader.ReadLineAsync(cancellationToken);
            if (statusLine == null)
            {
                return null;
            }

            if (statusLine.Length == 0)
            {
                // Tolerate blank lines between blocks.
                continue;
            }

            if (!TryParseStatusLine(statusLine, out var version, out int statusCode, out var reason))
            {
                return null;
            }

            var headers = new List<(string Name, string Value)>();
            bool hasLocation = false;
            while (true)
            {
                string? line = await reader.ReadLineAsync(cancellationToken);
                if (line == null)
                {
                    return null;
                }

                if (line.Length == 0)
                {
                    break;
                }

                int colon = line.IndexOf(':');
                if (colon <= 0)
                {
                    continue;
                }

                string name = line.Substring(0, colon).Trim();
                string value = line.Substring(colon + 1).Trim();
                headers.Add((name, value));
                if (name.Equals("Location", StringComparison.OrdinalIgnoreCase))
                {
                    hasLocation = true;
                }
            }

            if (statusCode < 200)
            {
                continue;
            }

            if (statusCode >= 300 && statusCode < 400 && hasLocation)
            {
                continue;
            }

            return new CurlResponseHead((HttpStatusCode)statusCode, version, reason, headers, reader.GetRemainingBytes());
        }
    }

    internal static bool TryParseStatusLine(string line, out Version version, out int statusCode, out string? reasonPhrase)
    {
        // "HTTP/1.1 200 OK", "HTTP/2 206 ", "HTTP/3 404"
        version = HttpVersion.Version11;
        statusCode = 0;
        reasonPhrase = null;

        if (!line.StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string[] parts = line.Split(' ', 3);
        if (parts.Length < 2)
        {
            return false;
        }

        string versionText = parts[0].Substring("HTTP/".Length);
        if (!versionText.Contains('.'))
        {
            versionText += ".0";
        }

        if (!Version.TryParse(versionText, out var parsedVersion))
        {
            return false;
        }

        if (!int.TryParse(parts[1], out statusCode) || statusCode < 100 || statusCode > 999)
        {
            return false;
        }

        version = parsedVersion;
        reasonPhrase = parts.Length > 2 && !string.IsNullOrWhiteSpace(parts[2]) ? parts[2].Trim() : null;
        return true;
    }

    private static async Task<string> ReadStderrAsync(StreamReader reader)
    {
        var sb = new StringBuilder();
        try
        {
            var buffer = new char[1024];
            int read;
            while ((read = await reader.ReadAsync(buffer, 0, buffer.Length)) > 0)
            {
                int room = MaxStderrChars - sb.Length;
                if (room > 0)
                {
                    sb.Append(buffer, 0, Math.Min(room, read));
                }
            }
        }
        catch
        {
        }
        return sb.ToString().Trim();
    }

    private static void KillQuietly(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill();
            }
        }
        catch
        {
        }
    }

    private static void DeleteTempFile(string? tempFile)
    {
        if (tempFile != null && File.Exists(tempFile))
        {
            try { File.Delete(tempFile); } catch { }
        }
    }

    /// <summary>
    /// Minimal buffered line reader over a byte stream, so that body bytes read past the header end are not lost.
    /// Header bytes are decoded as Latin-1 (HTTP header octets).
    /// </summary>
    private sealed class HeaderLineReader
    {
        private readonly Stream _stream;
        private readonly int _maxBytes;
        private byte[] _buffer = new byte[8192];
        private int _start;
        private int _end;
        private int _totalConsumed;

        public HeaderLineReader(Stream stream, int maxBytes)
        {
            _stream = stream;
            _maxBytes = maxBytes;
        }

        public async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                int lf = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
                if (lf >= 0)
                {
                    int lineEnd = lf > _start && _buffer[lf - 1] == (byte)'\r' ? lf - 1 : lf;
                    string line = Encoding.Latin1.GetString(_buffer, _start, lineEnd - _start);
                    _totalConsumed += lf + 1 - _start;
                    _start = lf + 1;
                    return line;
                }

                if (_totalConsumed + (_end - _start) >= _maxBytes)
                {
                    return null;
                }

                if (_start > 0)
                {
                    Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
                    _end -= _start;
                    _start = 0;
                }

                if (_end == _buffer.Length)
                {
                    Array.Resize(ref _buffer, _buffer.Length * 2);
                }

                int read = await _stream.ReadAsync(_buffer.AsMemory(_end, _buffer.Length - _end), cancellationToken);
                if (read == 0)
                {
                    return null;
                }

                _end += read;
            }
        }

        public byte[] GetRemainingBytes()
        {
            return _buffer.AsSpan(_start, _end - _start).ToArray();
        }
    }
}

/// <summary>
/// Read-only stream over curl's stdout (after the header section).
/// Serves bytes already buffered during header parsing first, and throws <see cref="IOException"/> at the end
/// of the stream when curl exited with a non-zero code, so a truncated body is never mistaken for a complete one.
/// </summary>
public class ProcessStream : Stream
{
    private readonly Stream _innerStream;
    private readonly Process _process;
    private readonly string? _tempFile;
    private readonly Task<string>? _stderrTask;
    private readonly CancellationToken _requestCancellationToken;
    private readonly CancellationTokenRegistration _cancellationRegistration;
    private byte[] _prefix;
    private int _prefixOffset;
    private bool _exitChecked;
    private bool _disposed;

    public ProcessStream(Stream innerStream, Process process, string? tempFile, byte[] prefix, Task<string>? stderrTask, CancellationToken cancellationToken)
    {
        _innerStream = innerStream;
        _process = process;
        _tempFile = tempFile;
        _prefix = prefix;
        _stderrTask = stderrTask;
        _requestCancellationToken = cancellationToken;

        if (cancellationToken.CanBeCanceled)
        {
            _cancellationRegistration = cancellationToken.Register(() =>
            {
                try
                {
                    if (!_process.HasExited)
                    {
                        _process.Kill();
                    }
                }
                catch { }
            });
        }
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() { }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (TryReadPrefix(buffer, out int fromPrefix))
        {
            return fromPrefix;
        }

        int read = _innerStream.Read(buffer);
        if (read == 0 && buffer.Length > 0)
        {
            EnsureSuccessfulExitAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        }
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (TryReadPrefix(buffer.Span, out int fromPrefix))
        {
            return fromPrefix;
        }

        int read = await _innerStream.ReadAsync(buffer, cancellationToken);
        if (read == 0 && buffer.Length > 0)
        {
            await EnsureSuccessfulExitAsync(cancellationToken);
        }
        return read;
    }

    private bool TryReadPrefix(Span<byte> buffer, out int count)
    {
        count = 0;
        if (_prefixOffset >= _prefix.Length || buffer.Length == 0)
        {
            return false;
        }

        count = Math.Min(buffer.Length, _prefix.Length - _prefixOffset);
        _prefix.AsSpan(_prefixOffset, count).CopyTo(buffer);
        _prefixOffset += count;
        if (_prefixOffset >= _prefix.Length)
        {
            _prefix = Array.Empty<byte>();
            _prefixOffset = 0;
        }
        return true;
    }

    private async ValueTask EnsureSuccessfulExitAsync(CancellationToken cancellationToken)
    {
        if (_exitChecked)
        {
            return;
        }
        _exitChecked = true;

        await _process.WaitForExitAsync(cancellationToken);
        int exitCode = _process.ExitCode;
        if (exitCode == 0)
        {
            return;
        }

        // curl was killed because the request was cancelled: report cancellation, not an I/O error.
        _requestCancellationToken.ThrowIfCancellationRequested();
        cancellationToken.ThrowIfCancellationRequested();

        string stderr = string.Empty;
        if (_stderrTask != null)
        {
            try
            {
                stderr = await _stderrTask.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
            }
        }

        throw new IOException(string.IsNullOrEmpty(stderr)
            ? $"curl exited with code {exitCode} before the response body was complete."
            : $"curl exited with code {exitCode} before the response body was complete: {stderr}");
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            if (disposing)
            {
                _cancellationRegistration.Dispose();
                _innerStream.Dispose();
                try
                {
                    if (!_process.HasExited)
                    {
                        _process.Kill();
                    }
                }
                catch { }
                _process.Dispose();
                if (_tempFile != null && File.Exists(_tempFile))
                {
                    try { File.Delete(_tempFile); } catch { }
                }
            }
            _disposed = true;
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _cancellationRegistration.Dispose();
            await _innerStream.DisposeAsync();
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill();
                }
            }
            catch { }
            _process.Dispose();
            if (_tempFile != null && File.Exists(_tempFile))
            {
                try { File.Delete(_tempFile); } catch { }
            }
            _disposed = true;
        }
        await base.DisposeAsync();
    }
}
