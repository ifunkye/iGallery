using System.Buffers;
using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace iGallery.Core.Services;

public sealed record CastMessage(
    string SourceId,
    string DestinationId,
    string Namespace,
    string PayloadUtf8);

/// <summary>
/// Standards-compliant encoder/decoder for Google Cast v2 CastMessage protobuf framing.
/// </summary>
public static class CastV2Protocol
{
    public const string DefaultMediaReceiverAppId = "CC1AD845";
    public const string NsConnection = "urn:x-cast:com.google.cast.tp.connection";
    public const string NsHeartbeat = "urn:x-cast:com.google.cast.tp.heartbeat";
    public const string NsReceiver = "urn:x-cast:com.google.cast.receiver";
    public const string NsMedia = "urn:x-cast:com.google.cast.media";

    public static byte[] EncodeMessage(CastMessage message)
    {
        using var body = new MemoryStream();
        WriteVarintField(body, 1, 0);
        WriteStringField(body, 2, message.SourceId);
        WriteStringField(body, 3, message.DestinationId);
        WriteStringField(body, 4, message.Namespace);
        WriteVarintField(body, 5, 0);
        WriteStringField(body, 6, message.PayloadUtf8);

        var bodyBytes = body.ToArray();
        var frame = new byte[4 + bodyBytes.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(0, 4), (uint)bodyBytes.Length);
        Buffer.BlockCopy(bodyBytes, 0, frame, 4, bodyBytes.Length);
        return frame;
    }

    public static CastMessage DecodeMessageBody(ReadOnlySpan<byte> body)
    {
        var sourceId = string.Empty;
        var destId = string.Empty;
        var ns = string.Empty;
        var payload = string.Empty;
        var pos = 0;

        while (pos < body.Length)
        {
            var tag = ReadVarint(body, ref pos);
            var fieldNumber = (int)(tag >> 3);
            var wireType = (int)(tag & 0x07);

            switch (wireType)
            {
                case 0: // varint
                    _ = ReadVarint(body, ref pos);
                    break;
                case 1: // 64-bit fixed
                    if (body.Length - pos < 8)
                        throw new InvalidDataException("Invalid CastMessage 64-bit field.");
                    pos += 8;
                    break;
                case 2: // length-delimited
                    var rawLen = ReadVarint(body, ref pos);
                    if (rawLen > (ulong)(body.Length - pos))
                        throw new InvalidDataException("Invalid CastMessage protobuf length.");
                    var len = (int)rawLen;
                    var slice = body.Slice(pos, len);
                    pos += len;
                    if (fieldNumber is 2 or 3 or 4 or 6)
                    {
                        var str = Encoding.UTF8.GetString(slice);
                        switch (fieldNumber)
                        {
                            case 2: sourceId = str; break;
                            case 3: destId = str; break;
                            case 4: ns = str; break;
                            case 6: payload = str; break;
                        }
                    }
                    break;
                case 5: // 32-bit fixed
                    if (body.Length - pos < 4)
                        throw new InvalidDataException("Invalid CastMessage 32-bit field.");
                    pos += 4;
                    break;
                default:
                    throw new InvalidDataException($"Unsupported CastMessage wire type: {wireType}");
            }
        }

        return new CastMessage(sourceId, destId, ns, payload);
    }

    public static string BuildConnectPayload() =>
        "{\"type\":\"CONNECT\",\"origin\":{}}";

    public static string BuildClosePayload() =>
        "{\"type\":\"CLOSE\"}";

    public static string BuildPingPayload() =>
        "{\"type\":\"PING\"}";

    public static string BuildPongPayload() =>
        "{\"type\":\"PONG\"}";

    public static string BuildLaunchPayload(int requestId, string appId = DefaultMediaReceiverAppId) =>
        JsonSerializer.Serialize(new { type = "LAUNCH", appId, requestId });

    public static string BuildLoadPayload(
        int requestId,
        string contentUrl,
        string contentType,
        string title,
        bool isVideo,
        double startTimeSec = 0) =>
        JsonSerializer.Serialize(new
        {
            type = "LOAD",
            requestId,
            autoplay = true,
            currentTime = Math.Max(0, startTimeSec),
            media = new
            {
                contentId = contentUrl,
                streamType = isVideo ? "BUFFERED" : "NONE",
                contentType,
                metadata = new
                {
                    metadataType = isVideo ? 0 : 4,
                    title
                }
            }
        });

    public static string BuildSimpleMediaPayload(string type, int requestId, long mediaSessionId) =>
        JsonSerializer.Serialize(new { type, requestId, mediaSessionId });

    public static string BuildSeekPayload(int requestId, long mediaSessionId, double currentTimeSec) =>
        JsonSerializer.Serialize(new { type = "SEEK", requestId, mediaSessionId, currentTime = currentTimeSec });

    private static void WriteVarintField(Stream s, int fieldNumber, ulong value)
    {
        WriteVarint(s, (ulong)((fieldNumber << 3) | 0));
        WriteVarint(s, value);
    }

    private static void WriteStringField(Stream s, int fieldNumber, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
        WriteVarint(s, (ulong)((fieldNumber << 3) | 2));
        WriteVarint(s, (ulong)bytes.Length);
        s.Write(bytes, 0, bytes.Length);
    }

    private static void WriteVarint(Stream s, ulong value)
    {
        while (value >= 0x80)
        {
            s.WriteByte((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }
        s.WriteByte((byte)value);
    }

    private static ulong ReadVarint(ReadOnlySpan<byte> data, ref int pos)
    {
        ulong result = 0;
        var shift = 0;
        while (pos < data.Length)
        {
            var b = data[pos++];
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                return result;
            shift += 7;
            if (shift >= 64)
                throw new InvalidDataException("Protobuf varint overflow.");
        }
        throw new EndOfStreamException("Unexpected end of protobuf varint.");
    }
}

public sealed class CastV2Session : IAsyncDisposable
{
    private const string ReceiverId = "receiver-0";

    private readonly string _host;
    private readonly int _port;
    private readonly string _senderId = $"sender-igallery-{Guid.NewGuid():N}"[..24];
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private TcpClient? _tcp;
    private SslStream? _ssl;
    private CancellationTokenSource? _cts;
    private Task? _readLoop;
    private Task? _heartbeatLoop;

    private int _requestId;
    private int _launchRequestId;
    private int _loadRequestId;
    private string? _transportId;
    private long _mediaSessionId;
    private long _lastTrafficUtcTicks;
    private volatile bool _intentionalDispose;

    private TaskCompletionSource<string>? _launchTcs;
    private TaskCompletionSource<long>? _mediaSessionTcs;

    public bool IsConnected => !_intentionalDispose && _ssl is not null && _tcp?.Connected == true;
    public event Action? Disconnected;

    public CastV2Session(string host, int port = 8009)
    {
        _host = host;
        _port = port > 0 ? port : 8009;
    }

    public async Task ConnectAndLaunchAsync(CancellationToken ct = default)
    {
        try
        {
            _tcp = new TcpClient();
            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
                await _tcp.ConnectAsync(_host, _port, timeoutCts.Token).ConfigureAwait(false);
            }

            _ssl = new SslStream(
                _tcp.GetStream(),
                leaveInnerStreamOpen: false,
                userCertificateValidationCallback: (_, _, _, _) => true);

            using (var tlsTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                tlsTimeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
                await _ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = _host
                }, tlsTimeoutCts.Token).ConfigureAwait(false);
            }

            Interlocked.Exchange(ref _lastTrafficUtcTicks, DateTime.UtcNow.Ticks);
            _cts = new CancellationTokenSource();
            _readLoop = Task.Run(() => ReadLoopAsync(_cts.Token));
            _heartbeatLoop = Task.Run(() => HeartbeatLoopAsync(_cts.Token));

            await SendAsync(ReceiverId, CastV2Protocol.NsConnection, CastV2Protocol.BuildConnectPayload(), ct).ConfigureAwait(false);

            var launchTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _launchTcs, launchTcs);
            var reqId = NextRequestId();
            Volatile.Write(ref _launchRequestId, reqId);

            await SendAsync(ReceiverId, CastV2Protocol.NsReceiver, CastV2Protocol.BuildLaunchPayload(reqId), ct).ConfigureAwait(false);

            using (var launchTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                launchTimeout.CancelAfter(TimeSpan.FromSeconds(15));
                var transport = await launchTcs.Task.WaitAsync(launchTimeout.Token).ConfigureAwait(false);
                Volatile.Write(ref _transportId, transport);
            }

            await SendAsync(Volatile.Read(ref _transportId)!, CastV2Protocol.NsConnection, CastV2Protocol.BuildConnectPayload(), ct).ConfigureAwait(false);
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public Task LoadMediaAsync(string url, string contentType, string title, bool isVideo, CancellationToken ct = default) =>
        LoadMediaAsync(url, contentType, title, isVideo, 0, ct);

    public async Task LoadMediaAsync(
        string url,
        string contentType,
        string title,
        bool isVideo,
        double startTimeSec,
        CancellationToken ct = default)
    {
        var transportId = Volatile.Read(ref _transportId);
        if (string.IsNullOrWhiteSpace(transportId))
            throw new InvalidOperationException("Cast-Empfänger ist nicht gestartet.");

        var mediaTcs = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _mediaSessionTcs, mediaTcs);
        var reqId = NextRequestId();
        Volatile.Write(ref _loadRequestId, reqId);

        var payload = CastV2Protocol.BuildLoadPayload(reqId, url, contentType, title, isVideo, startTimeSec);
        await SendAsync(transportId, CastV2Protocol.NsMedia, payload, ct).ConfigureAwait(false);

        try
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            waitCts.CancelAfter(TimeSpan.FromSeconds(8));
            var msId = await mediaTcs.Task.WaitAsync(waitCts.Token).ConfigureAwait(false);
            Interlocked.Exchange(ref _mediaSessionId, msId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch
        {
            // Media may still display (especially static images) even if status reply timed out.
        }
    }

    public Task PlayAsync(CancellationToken ct = default) =>
        SendMediaControlAsync("PLAY", ct);

    public Task PauseAsync(CancellationToken ct = default) =>
        SendMediaControlAsync("PAUSE", ct);

    public Task StopAsync(CancellationToken ct = default) =>
        SendMediaControlAsync("STOP", ct);

    public async Task SeekAsync(double currentTimeSec, CancellationToken ct = default)
    {
        var transportId = Volatile.Read(ref _transportId);
        var sessionId = Interlocked.Read(ref _mediaSessionId);
        if (string.IsNullOrWhiteSpace(transportId) || sessionId <= 0) return;

        await SendAsync(
            transportId,
            CastV2Protocol.NsMedia,
            CastV2Protocol.BuildSeekPayload(NextRequestId(), sessionId, Math.Max(0, currentTimeSec)),
            ct).ConfigureAwait(false);
    }

    private async Task SendMediaControlAsync(string type, CancellationToken ct)
    {
        var transportId = Volatile.Read(ref _transportId);
        var sessionId = Interlocked.Read(ref _mediaSessionId);
        if (string.IsNullOrWhiteSpace(transportId) || sessionId <= 0) return;

        await SendAsync(
            transportId,
            CastV2Protocol.NsMedia,
            CastV2Protocol.BuildSimpleMediaPayload(type, NextRequestId(), sessionId),
            ct).ConfigureAwait(false);
    }

    private async Task SendAsync(string destinationId, string ns, string payloadUtf8, CancellationToken ct)
    {
        var ssl = _ssl;
        if (ssl is null) throw new InvalidOperationException("Cast-Verbindung nicht aktiv.");

        var frame = CastV2Protocol.EncodeMessage(new CastMessage(_senderId, destinationId, ns, payloadUtf8));
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ssl = _ssl;
            if (ssl is null) throw new InvalidOperationException("Cast-Verbindung nicht aktiv.");
            await ssl.WriteAsync(frame, ct).ConfigureAwait(false);
            await ssl.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        var lenBuf = new byte[4];
        try
        {
            while (!ct.IsCancellationRequested && _ssl is not null)
            {
                await ReadExactAsync(_ssl, lenBuf, ct).ConfigureAwait(false);
                var bodyLen = (int)BinaryPrimitives.ReadUInt32BigEndian(lenBuf);
                if (bodyLen <= 0 || bodyLen > 1024 * 1024)
                    break;

                var bodyBuf = ArrayPool<byte>.Shared.Rent(bodyLen);
                try
                {
                    await ReadExactAsync(_ssl, bodyBuf.AsMemory(0, bodyLen), ct).ConfigureAwait(false);
                    Interlocked.Exchange(ref _lastTrafficUtcTicks, DateTime.UtcNow.Ticks);
                    var msg = CastV2Protocol.DecodeMessageBody(bodyBuf.AsSpan(0, bodyLen));
                    HandleIncomingMessage(msg);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(bodyBuf);
                }
            }
        }
        catch
        {
            // Connection closed.
        }
        finally
        {
            Volatile.Read(ref _launchTcs)?.TrySetCanceled();
            Volatile.Read(ref _mediaSessionTcs)?.TrySetCanceled();
            if (!_intentionalDispose)
                Disconnected?.Invoke();
        }
    }

    private void HandleIncomingMessage(CastMessage msg)
    {
        if (string.IsNullOrWhiteSpace(msg.PayloadUtf8))
            return;

        if (msg.Namespace == CastV2Protocol.NsHeartbeat)
        {
            if (msg.PayloadUtf8.Contains("\"PING\"", StringComparison.Ordinal))
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        if (IsConnected)
                            await SendAsync(msg.SourceId, CastV2Protocol.NsHeartbeat, CastV2Protocol.BuildPongPayload(), CancellationToken.None).ConfigureAwait(false);
                    }
                    catch { }
                });
            }
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(msg.PayloadUtf8);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var tProp) ? tProp.GetString() : null;
            var reqId = 0;
            if (root.TryGetProperty("requestId", out var rProp) && rProp.TryGetInt32(out var parsedReqId))
                reqId = parsedReqId;

            if (msg.Namespace == CastV2Protocol.NsReceiver)
            {
                if (type == "LAUNCH_ERROR" && (reqId == 0 || reqId == Volatile.Read(ref _launchRequestId)))
                {
                    var reason = root.TryGetProperty("reason", out var reasonProp) ? reasonProp.GetString() : "Unbekannt";
                    Volatile.Read(ref _launchTcs)?.TrySetException(new InvalidOperationException($"Cast-Launch fehlgeschlagen: {reason}"));
                }
                else if (type == "RECEIVER_STATUS")
                {
                    if (root.TryGetProperty("status", out var status) &&
                        status.TryGetProperty("applications", out var apps) &&
                        apps.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var app in apps.EnumerateArray())
                        {
                            var appId = app.TryGetProperty("appId", out var idProp) ? idProp.GetString() : null;
                            var transport = app.TryGetProperty("transportId", out var trProp) ? trProp.GetString() : null;
                            if (appId == CastV2Protocol.DefaultMediaReceiverAppId && !string.IsNullOrWhiteSpace(transport))
                            {
                                Volatile.Write(ref _transportId, transport);
                                Volatile.Read(ref _launchTcs)?.TrySetResult(transport);
                                break;
                            }
                        }
                    }
                }
            }
            else if (msg.Namespace == CastV2Protocol.NsMedia)
            {
                if (type is "LOAD_FAILED" or "INVALID_REQUEST" && (reqId == 0 || reqId == Volatile.Read(ref _loadRequestId)))
                {
                    Volatile.Read(ref _mediaSessionTcs)?.TrySetException(new InvalidOperationException($"Cast konnte Medium nicht laden ({type})."));
                }
                else if (type == "MEDIA_STATUS")
                {
                    if (root.TryGetProperty("status", out var statuses) &&
                        statuses.ValueKind == JsonValueKind.Array &&
                        statuses.GetArrayLength() > 0)
                    {
                        var first = statuses[0];
                        if (first.TryGetProperty("mediaSessionId", out var msProp) && msProp.TryGetInt64(out var msId))
                        {
                            Interlocked.Exchange(ref _mediaSessionId, msId);
                            if (reqId == 0 || reqId == Volatile.Read(ref _loadRequestId))
                                Volatile.Read(ref _mediaSessionTcs)?.TrySetResult(msId);
                        }
                    }
                }
            }
        }
        catch
        {
            // Ignore malformed JSON payloads.
        }
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                if (!IsConnected) break;

                var lastTicks = Interlocked.Read(ref _lastTrafficUtcTicks);
                if (DateTime.UtcNow - new DateTime(lastTicks, DateTimeKind.Utc) > TimeSpan.FromSeconds(22))
                {
                    try { _cts?.Cancel(); } catch { }
                    break;
                }

                await SendAsync(ReceiverId, CastV2Protocol.NsHeartbeat, CastV2Protocol.BuildPingPayload(), ct).ConfigureAwait(false);
            }
        }
        catch
        {
            // Stop heartbeat on disconnect.
        }
    }

    private static async Task ReadExactAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer[offset..], ct).ConfigureAwait(false);
            if (read <= 0)
                throw new EndOfStreamException();
            offset += read;
        }
    }

    private int NextRequestId() => Interlocked.Increment(ref _requestId);

    public async ValueTask DisposeAsync()
    {
        if (_intentionalDispose) return;
        _intentionalDispose = true;

        var transport = Volatile.Read(ref _transportId);
        if (_ssl is not null && !string.IsNullOrWhiteSpace(transport))
        {
            try
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                await SendAsync(transport, CastV2Protocol.NsConnection, CastV2Protocol.BuildClosePayload(), closeCts.Token).ConfigureAwait(false);
            }
            catch { }
        }

        try { _cts?.Cancel(); } catch { }
        try { _ssl?.Dispose(); } catch { }
        try { _tcp?.Dispose(); } catch { }
        _ssl = null;
        _tcp = null;

        if (_readLoop is not null)
        {
            try { await _readLoop.ConfigureAwait(false); } catch { }
        }
        if (_heartbeatLoop is not null)
        {
            try { await _heartbeatLoop.ConfigureAwait(false); } catch { }
        }
        _cts?.Dispose();
    }
}
