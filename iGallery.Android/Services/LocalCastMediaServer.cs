using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using Android.Content;
using AndroidUri = Android.Net.Uri;

namespace iGallery.Android.Services;

/// <summary>
/// Lightweight LAN HTTP server supporting HEAD/GET/Range (206 Partial Content) for Chromecast media streaming.
/// </summary>
public sealed class LocalCastMediaServer : IDisposable
{
    private readonly Context _context;
    private readonly object _lock = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private int _port;

    private string _currentToken = string.Empty;
    private string? _currentFilePath;
    private string? _currentContentUri;
    private string _currentContentType = "application/octet-stream";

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
            _currentToken = token;
            _currentFilePath = localFilePath;
            _currentContentUri = contentUri;
            _currentContentType = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType;
        }

        var ip = GetLocalWifiIpAddress() ?? "127.0.0.1";
        return $"http://{ip}:{_port}/media/{token}";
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

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 15_000;
                client.SendTimeout = 30_000;
                await using var netStream = client.GetStream();
                using var reader = new StreamReader(netStream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);

                var requestLine = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(requestLine))
                    return;

                string? rangeHeader = null;
                string? line;
                var headerCount = 0;
                while (headerCount < 64 && !string.IsNullOrEmpty(line = await reader.ReadLineAsync(ct).ConfigureAwait(false)))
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

                string expectedToken;
                string? filePath;
                string? contentUri;
                string contentType;
                lock (_lock)
                {
                    expectedToken = _currentToken;
                    filePath = _currentFilePath;
                    contentUri = _currentContentUri;
                    contentType = _currentContentType;
                }

                if (!path.Equals($"/media/{expectedToken}", StringComparison.Ordinal))
                {
                    await WriteStatusAsync(netStream, "404 Not Found", "text/plain", 0, ct).ConfigureAwait(false);
                    return;
                }

                Stream? source = OpenSourceStream(filePath, contentUri);
                if (source is null)
                {
                    await WriteStatusAsync(netStream, "404 Not Found", "text/plain", 0, ct).ConfigureAwait(false);
                    return;
                }

                await using (source)
                {
                    long totalLength;
                    try
                    {
                        totalLength = source.CanSeek ? source.Length : -1;
                    }
                    catch
                    {
                        totalLength = -1;
                    }

                    long start = 0;
                    long end = totalLength > 0 ? totalLength - 1 : -1;
                    var isPartial = false;

                    if (totalLength > 0 && !string.IsNullOrWhiteSpace(rangeHeader) &&
                        rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                    {
                        var rangeSpec = rangeHeader["bytes=".Length..].Split(',')[0].Trim();
                        var dash = rangeSpec.IndexOf('-');
                        if (dash >= 0)
                        {
                            var startStr = rangeSpec[..dash].Trim();
                            var endStr = rangeSpec[(dash + 1)..].Trim();
                            if (long.TryParse(startStr, out var s))
                                start = Math.Clamp(s, 0, totalLength - 1);
                            if (long.TryParse(endStr, out var e))
                                end = Math.Clamp(e, start, totalLength - 1);
                            isPartial = true;
                        }
                    }

                    var sb = new StringBuilder();
                    sb.Append(isPartial ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
                    sb.Append($"Content-Type: {contentType}\r\n");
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
                    var buffer = new byte[64 * 1024];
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
            }
            catch
            {
                // Ignore client abort / socket disconnect during seeking.
            }
        }
    }

    private Stream? OpenSourceStream(string? localFilePath, string? contentUri)
    {
        if (!string.IsNullOrWhiteSpace(localFilePath) && File.Exists(localFilePath))
            return File.OpenRead(localFilePath);

        if (!string.IsNullOrWhiteSpace(contentUri))
        {
            var uri = AndroidUri.Parse(contentUri);
            if (uri is not null)
                return _context.ContentResolver?.OpenInputStream(uri);
        }

        return null;
    }

    private static async Task WriteStatusAsync(Stream s, string status, string contentType, int contentLen, CancellationToken ct)
    {
        var resp = $"HTTP/1.1 {status}\r\nContent-Type: {contentType}\r\nContent-Length: {contentLen}\r\nConnection: close\r\n\r\n";
        var bytes = Encoding.ASCII.GetBytes(resp);
        await s.WriteAsync(bytes, ct).ConfigureAwait(false);
        await s.FlushAsync(ct).ConfigureAwait(false);
    }

    public static string? GetLocalWifiIpAddress()
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;

                var props = ni.GetIPProperties();
                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                    {
                        var ip = ua.Address.ToString();
                        if (ip.StartsWith("192.168.", StringComparison.Ordinal) ||
                            ip.StartsWith("10.", StringComparison.Ordinal) ||
                            ip.StartsWith("172.", StringComparison.Ordinal))
                            return ip;
                    }
                }
            }
        }
        catch { }
        return null;
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _listener = null;
        _cts?.Dispose();
    }
}
