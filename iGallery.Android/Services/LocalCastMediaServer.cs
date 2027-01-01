using System.Buffers;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using Android.Content;
using Android.Net;
using Android.OS;
using Java.IO;
using AndroidUri = Android.Net.Uri;

namespace iGallery.Android.Services;

/// <summary>
/// Lightweight LAN HTTP server supporting HEAD/GET/OPTIONS/Range (206/416) for Chromecast streaming.
/// Uses AssetFileDescriptor for seekable ContentUri streaming on Android 10+ Scoped Storage.
/// </summary>
public sealed class LocalCastMediaServer : IDisposable
{
    private readonly Context _context;
    private readonly object _lock = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private int _port;

    private readonly Dictionary<string, (string? LocalPath, string? ContentUri, string ContentType)> _entries = new(StringComparer.Ordinal);
    private readonly Queue<string> _tokenOrder = new();

    public LocalCastMediaServer(Context context)
    {
        _context = context.ApplicationContext!;
    }

    public string RegisterMedia(string? localFilePath, string? contentUri, string contentType)
    {
        EnsureStarted();

        var token = Guid.NewGuid().ToString("N");
        lock (_lock)
        {
            _entries[token] = (
                localFilePath,
                contentUri,
                string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType);
            _tokenOrder.Enqueue(token);
            while (_tokenOrder.Count > 8)
                _entries.Remove(_tokenOrder.Dequeue());
        }

        var ip = GetLocalWifiIpAddress(_context) ?? "127.0.0.1";
        return $"http://{ip}:{_port}/media/{token}";
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        TcpListener? listener;
        lock (_lock)
        {
            cts = _cts;
            listener = _listener;
            _cts = null;
            _listener = null;
            _entries.Clear();
            _tokenOrder.Clear();
        }
        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }
        cts?.Dispose();
    }

    private void EnsureStarted()
    {
        lock (_lock)
        {
            if (_listener is not null)
                return;

            _cts = new CancellationTokenSource();
            _listener = new TcpListener(IPAddress.Any, 0);
            _listener.Start();
            _port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            var token = _cts.Token;
            _ = Task.Run(() => AcceptLoopAsync(_listener, token));
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(client, ct));
            }
            catch
            {
                if (ct.IsCancellationRequested)
                    break;
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken serverCt)
    {
        using (client)
        using (var reqCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt))
        {
            try
            {
                reqCts.CancelAfter(TimeSpan.FromMinutes(15));
                var ct = reqCts.Token;

                await using var netStream = client.GetStream();
                using var reader = new StreamReader(netStream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);

                using var headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                headerTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                var requestLine = await reader.ReadLineAsync(headerTimeout.Token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(requestLine))
                    return;

                string? rangeHeader = null;
                string? line;
                var headerCount = 0;
                while (headerCount < 64 && !string.IsNullOrEmpty(line = await reader.ReadLineAsync(headerTimeout.Token).ConfigureAwait(false)))
                {
                    headerCount++;
                    if (line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase))
                        rangeHeader = line["Range:".Length..].Trim();
                }

                var parts = requestLine.Split(' ');
                if (parts.Length < 2)
                    return;

                var method = parts[0].ToUpperInvariant();
                var path = parts[1].Split('?')[0];

                if (method == "OPTIONS")
                {
                    const string optResp =
                        "HTTP/1.1 204 No Content\r\n" +
                        "Access-Control-Allow-Origin: *\r\n" +
                        "Access-Control-Allow-Methods: GET, HEAD, OPTIONS\r\n" +
                        "Access-Control-Allow-Headers: Range\r\n" +
                        "Connection: close\r\n\r\n";
                    var optBytes = Encoding.ASCII.GetBytes(optResp);
                    await netStream.WriteAsync(optBytes, ct).ConfigureAwait(false);
                    await netStream.FlushAsync(ct).ConfigureAwait(false);
                    return;
                }

                const string prefix = "/media/";
                if (!path.StartsWith(prefix, StringComparison.Ordinal))
                {
                    await WriteStatusAsync(netStream, "404 Not Found", "text/plain", 0, null, ct).ConfigureAwait(false);
                    return;
                }

                var reqToken = path[prefix.Length..];
                (string? LocalPath, string? ContentUri, string ContentType) entry;
                lock (_lock)
                {
                    if (!_entries.TryGetValue(reqToken, out entry))
                    {
                        entry = default;
                    }
                }

                if (string.IsNullOrWhiteSpace(entry.LocalPath) && string.IsNullOrWhiteSpace(entry.ContentUri))
                {
                    await WriteStatusAsync(netStream, "404 Not Found", "text/plain", 0, null, ct).ConfigureAwait(false);
                    return;
                }

                using var opened = OpenSource(entry.LocalPath, entry.ContentUri);
                if (opened is null)
                {
                    await WriteStatusAsync(netStream, "404 Not Found", "text/plain", 0, null, ct).ConfigureAwait(false);
                    return;
                }

                var source = opened.Stream;
                var totalLength = opened.Length;

                long start = 0;
                long end = totalLength > 0 ? totalLength - 1 : -1;
                var isPartial = false;

                if (totalLength > 0 && !string.IsNullOrWhiteSpace(rangeHeader) &&
                    rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                {
                    if (!TryParseByteRange(rangeHeader["bytes=".Length..], totalLength, out start, out end))
                    {
                        await WriteStatusAsync(
                            netStream,
                            "416 Range Not Satisfiable",
                            "text/plain",
                            0,
                            $"Content-Range: bytes */{totalLength}\r\n",
                            ct).ConfigureAwait(false);
                        return;
                    }
                    isPartial = true;
                }

                var sb = new StringBuilder();
                sb.Append(isPartial ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
                sb.Append($"Content-Type: {entry.ContentType}\r\n");
                sb.Append("Access-Control-Allow-Origin: *\r\n");
                sb.Append("Accept-Ranges: bytes\r\n");
                if (totalLength > 0)
                {
                    var chunkLen = end - start + 1;
                    sb.Append($"Content-Length: {chunkLen}\r\n");
                    if (isPartial)
                        sb.Append($"Content-Range: bytes {start}-{end}/{totalLength}\r\n");
                }
                sb.Append("Connection: close\r\n\r\n");

                var headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
                await netStream.WriteAsync(headerBytes, ct).ConfigureAwait(false);

                if (method == "HEAD")
                {
                    await netStream.FlushAsync(ct).ConfigureAwait(false);
                    return;
                }

                if (source.CanSeek && start > 0)
                    source.Seek(start, SeekOrigin.Begin);

                var remaining = totalLength > 0 ? end - start + 1 : long.MaxValue;
                var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
                try
                {
                    while (remaining > 0 && !ct.IsCancellationRequested)
                    {
                        var toRead = (int)Math.Min(buffer.Length, remaining);
                        var read = await source.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
                        if (read <= 0) break;
                        await netStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        remaining -= read;
                    }
                    await netStream.FlushAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
            catch
            {
                // Ignore client abort / socket disconnect during seeking.
            }
        }
    }

    private static bool TryParseByteRange(string specRaw, long totalLength, out long start, out long end)
    {
        start = 0;
        end = totalLength - 1;
        var spec = specRaw.Split(',')[0].Trim();
        var dash = spec.IndexOf('-');
        if (dash < 0) return false;

        var startStr = spec[..dash].Trim();
        var endStr = spec[(dash + 1)..].Trim();

        if (string.IsNullOrEmpty(startStr))
        {
            // Suffix range: bytes=-500
            if (!long.TryParse(endStr, out var suffix) || suffix <= 0)
                return false;
            start = Math.Max(0, totalLength - suffix);
            end = totalLength - 1;
            return true;
        }

        if (!long.TryParse(startStr, out start) || start < 0 || start >= totalLength)
            return false;

        if (string.IsNullOrEmpty(endStr))
        {
            end = totalLength - 1;
            return true;
        }

        if (!long.TryParse(endStr, out end) || end < start)
            return false;

        end = Math.Min(end, totalLength - 1);
        return true;
    }

    private sealed class OpenedSource(Stream stream, long length, IDisposable? extra = null) : IDisposable
    {
        public Stream Stream { get; } = stream;
        public long Length { get; } = length;

        public void Dispose()
        {
            try { Stream.Dispose(); } catch { }
            try { extra?.Dispose(); } catch { }
        }
    }

    private OpenedSource? OpenSource(string? localFilePath, string? contentUri)
    {
        if (!string.IsNullOrWhiteSpace(localFilePath) && System.IO.File.Exists(localFilePath))
        {
            var fs = System.IO.File.OpenRead(localFilePath);
            return new OpenedSource(fs, fs.Length);
        }

        if (!string.IsNullOrWhiteSpace(contentUri))
        {
            var uri = AndroidUri.Parse(contentUri);
            if (uri is not null)
            {
                try
                {
                    var afd = _context.ContentResolver?.OpenAssetFileDescriptor(uri, "r");
                    if (afd is not null)
                    {
                        var pfd = afd.ParcelFileDescriptor;
                        if (pfd is not null)
                        {
                            var safeHandle = new Microsoft.Win32.SafeHandles.SafeFileHandle((nint)pfd.Fd, ownsHandle: false);
                            var fs = new System.IO.FileStream(safeHandle, FileAccess.Read);
                            var len = afd.Length >= 0 ? afd.Length : -1L;
                            return new OpenedSource(fs, len, afd);
                        }
                        afd.Dispose();
                    }
                }
                catch { }

                var fallback = _context.ContentResolver?.OpenInputStream(uri);
                if (fallback is not null)
                {
                    long len = -1;
                    try { len = fallback.CanSeek ? fallback.Length : -1; } catch { }
                    return new OpenedSource(fallback, len);
                }
            }
        }

        return null;
    }

    private static async Task WriteStatusAsync(Stream s, string status, string contentType, int contentLen, string? extraHeaders, CancellationToken ct)
    {
        var resp = $"HTTP/1.1 {status}\r\nContent-Type: {contentType}\r\nContent-Length: {contentLen}\r\n{extraHeaders ?? string.Empty}Connection: close\r\n\r\n";
        var bytes = Encoding.ASCII.GetBytes(resp);
        await s.WriteAsync(bytes, ct).ConfigureAwait(false);
        await s.FlushAsync(ct).ConfigureAwait(false);
    }

    public static string? GetLocalWifiIpAddress(Context? context = null)
    {
        // Prefer active Wi-Fi LinkProperties via ConnectivityManager (avoids picking cellular rmnet IP).
        try
        {
            if (context?.GetSystemService(Context.ConnectivityService) is ConnectivityManager cm)
            {
                var network = cm.ActiveNetwork;
                if (network is not null)
                {
                    var caps = cm.GetNetworkCapabilities(network);
                    if (caps is not null && caps.HasTransport(TransportType.Wifi))
                    {
                        var lp = cm.GetLinkProperties(network);
                        if (lp?.LinkAddresses is not null)
                        {
                            foreach (var la in lp.LinkAddresses)
                            {
                                if (la.Address is Java.Net.Inet4Address inet4 && !inet4.IsLoopbackAddress)
                                {
                                    var ip = inet4.HostAddress;
                                    if (!string.IsNullOrWhiteSpace(ip))
                                        return ip;
                                }
                            }
                        }
                    }
                }
            }
        }
        catch { }

        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;

                var name = ni.Name?.ToLowerInvariant() ?? string.Empty;
                if (name.Contains("rmnet") || name.Contains("ccmni") || name.Contains("tun"))
                    continue;

                var props = ni.GetIPProperties();
                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                    {
                        var bytes = ua.Address.GetAddressBytes();
                        var isPrivate =
                            (bytes[0] == 192 && bytes[1] == 168) ||
                            bytes[0] == 10 ||
                            (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31);
                        if (isPrivate)
                            return ua.Address.ToString();
                    }
                }
            }
        }
        catch { }
        return null;
    }

    public void Dispose() => Stop();
}
