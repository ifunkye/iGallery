using System.Net.Security;
using System.Net.Sockets;
using FluentFTP;
using FluentFTP.Exceptions;
using iGallery.Core.Models;

namespace iGallery.Core.Services;

public sealed class FtpStorageClient : IRemoteStorageClient
{
    private readonly SemaphoreSlim _opLock = new(1, 1);
    private readonly Func<bool>? _isWifiConnectedProvider;
    private AsyncFtpClient? _client;
    private string _activeHost = string.Empty;
    private int _activePort;
    private bool _usedFallback;
    private bool _disposed;

    public ServerConfig Config { get; }

    public FtpStorageClient(ServerConfig config, Func<bool>? isWifiConnectedProvider = null)
    {
        Config = config.Clone();
        _isWifiConnectedProvider = isWifiConnectedProvider;
    }

    private async Task<AsyncFtpClient> EnsureConnectedLockedAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var isWifiConnected = _isWifiConnectedProvider?.Invoke() ?? true;
        var shouldSwitchToFallback = Config.PreferPrimaryHostOnWifiOnly && !isWifiConnected && !_usedFallback;
        var shouldSwitchBackToPrimary = Config.PreferPrimaryHostOnWifiOnly && isWifiConnected && _usedFallback &&
                                        !string.IsNullOrWhiteSpace(Config.Host);

        if (_client is { IsConnected: true } && !shouldSwitchToFallback && !shouldSwitchBackToPrimary)
            return _client;

        await DisposeClientInternalAsync().ConfigureAwait(false);

        var endpoints = Config.GetConnectionEndpoints(isWifiConnected);
        if (endpoints.Count == 0)
            throw new InvalidOperationException("Primärer Host ist auf WLAN beschränkt und es ist kein Ausweich-Host konfiguriert.");

        Exception? lastEx = null;
        foreach (var (host, port, isFallback) in endpoints)
        {
            AsyncFtpClient? candidate = null;
            try
            {
                candidate = new AsyncFtpClient(host, Config.Username, Config.Password, port);
                candidate.Config.ConnectTimeout = Math.Clamp(Config.TimeoutSeconds * 1000, 5000, 120000);
                candidate.Config.ReadTimeout = Math.Clamp(Config.TimeoutSeconds * 3000, 30000, 300000);
                candidate.Config.DataConnectionConnectTimeout = Math.Clamp(Config.TimeoutSeconds * 1000, 5000, 120000);
                candidate.Config.DataConnectionReadTimeout = Math.Clamp(Config.TimeoutSeconds * 3000, 30000, 300000);

                candidate.Config.EncryptionMode = Config.Protocol switch
                {
                    ServerProtocol.FtpsExplicit => FtpEncryptionMode.Explicit,
                    ServerProtocol.FtpsImplicit => FtpEncryptionMode.Implicit,
                    _ => FtpEncryptionMode.None
                };

                candidate.Config.ValidateAnyCertificate = Config.AcceptUntrustedCertificates;
                candidate.ValidateCertificate += (_, e) =>
                {
                    e.Accept = Config.AcceptUntrustedCertificates || e.PolicyErrors == SslPolicyErrors.None;
                };

                await candidate.Connect(ct).ConfigureAwait(false);
                _client = candidate;
                _activeHost = host;
                _activePort = port;
                _usedFallback = isFallback;
                return candidate;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                lastEx = ex;
                await SafeDisposeClientAsync(candidate).ConfigureAwait(false);
            }
            catch
            {
                await SafeDisposeClientAsync(candidate).ConfigureAwait(false);
                throw;
            }
        }

        throw lastEx ?? new InvalidOperationException("Es konnte keine FTP(S)-Verbindung hergestellt werden.");
    }

    private async Task<T> RunWithRetryAsync<T>(Func<AsyncFtpClient, CancellationToken, Task<T>> action, CancellationToken ct)
    {
        await _opLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var client = await EnsureConnectedLockedAsync(ct).ConfigureAwait(false);
                try
                {
                    return await action(client, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (attempt == 0 && !ct.IsCancellationRequested && IsTransientConnectionException(ex))
                {
                    await DisposeClientInternalAsync().ConfigureAwait(false);
                }
            }

            throw new InvalidOperationException("FTP(S)-Verbindung wurde unterbrochen.");
        }
        finally
        {
            _opLock.Release();
        }
    }

    private static bool IsTransientConnectionException(Exception ex) =>
        ex is FtpException or SocketException or IOException or ObjectDisposedException;

    public async Task<(bool Success, string Message)> TestConnectionAsync(CancellationToken ct = default)
    {
        try
        {
            return await RunWithRetryAsync(async (client, token) =>
            {
                var basePath = MediaFileHelper.NormalizeRemoteBasePath(Config.RemoteBasePath);
                var hostNote = _usedFallback ? $"{_activeHost}:{_activePort} (Ausweich-Host)" : $"{_activeHost}:{_activePort}";

                if (await client.DirectoryExists(basePath, token).ConfigureAwait(false))
                {
                    var items = await client.GetListing(basePath, token).ConfigureAwait(false);
                    var dirCount = items.Count(i => i.Type == FtpObjectType.Directory && i.Name is not "." and not "..");
                    return (true, $"{ServerConfig.GetDisplayName(Config.Protocol)} verbunden ({hostNote}). Hauptverzeichnis '{basePath}' erreichbar ({dirCount} Unterordner).");
                }

                return (true, $"{ServerConfig.GetDisplayName(Config.Protocol)} verbunden ({hostNote}). Du kannst jetzt ein Hauptverzeichnis auswählen oder '{basePath}' beim ersten Upload automatisch anlegen lassen.");
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return (false, "Verbindungstest abgebrochen.");
        }
        catch (Exception ex)
        {
            return (false, $"Verbindung fehlgeschlagen: {ex.Message}");
        }
    }

    public Task<IReadOnlyList<RemoteDirectoryInfo>> ListDirectoriesAsync(CancellationToken ct = default)
    {
        var basePath = MediaFileHelper.NormalizeRemoteBasePath(Config.RemoteBasePath);
        return ListDirectoriesAtPathAsync(basePath, ct);
    }

    public Task<IReadOnlyList<RemoteDirectoryInfo>> ListDirectoriesAtPathAsync(string remotePath, CancellationToken ct = default)
    {
        var normalized = MediaFileHelper.NormalizeRemoteBasePath(remotePath);
        return RunWithRetryAsync<IReadOnlyList<RemoteDirectoryInfo>>(async (client, token) =>
        {
            if (!await client.DirectoryExists(normalized, token).ConfigureAwait(false))
                return Array.Empty<RemoteDirectoryInfo>();

            var listing = await client.GetListing(normalized, token).ConfigureAwait(false);
            return listing
                .Where(item => item.Type == FtpObjectType.Directory && item.Name is not "." and not "..")
                .Select(item => new RemoteDirectoryInfo
                {
                    Name = item.Name,
                    RemotePath = MediaFileHelper.CombineRemotePath(normalized, item.Name),
                    LastModifiedUtc = NormalizeFtpDateUtc(item.Modified)
                })
                .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }, ct);
    }

    public Task CreateDirectoryAtPathAsync(string remotePath, CancellationToken ct = default)
    {
        var normalized = MediaFileHelper.NormalizeRemoteBasePath(remotePath);
        return RunWithRetryAsync(async (client, token) =>
        {
            if (normalized != "/")
                await client.CreateDirectory(normalized, token).ConfigureAwait(false);
            return true;
        }, ct);
    }

    public Task<IReadOnlyList<RemoteFileInfo>> ListFilesAsync(string directoryName, CancellationToken ct = default)
    {
        var basePath = MediaFileHelper.NormalizeRemoteBasePath(Config.RemoteBasePath);
        var folderPath = MediaFileHelper.NormalizeHierarchicalPath(directoryName, null);
        var dirPath = MediaFileHelper.CombineRemotePath(basePath, folderPath);

        return RunWithRetryAsync<IReadOnlyList<RemoteFileInfo>>(async (client, token) =>
        {
            if (!await client.DirectoryExists(dirPath, token).ConfigureAwait(false))
                return Array.Empty<RemoteFileInfo>();

            var listing = await client.GetListing(dirPath, token).ConfigureAwait(false);
            var files = new List<RemoteFileInfo>();
            foreach (var item in listing)
            {
                if (item.Type != FtpObjectType.File)
                    continue;
                if (!MediaFileHelper.TryGetMediaType(item.Name, out var mediaType))
                    continue;

                files.Add(new RemoteFileInfo
                {
                    DirectoryName = folderPath,
                    FileName = item.Name,
                    RemotePath = MediaFileHelper.CombineRemotePath(dirPath, item.Name),
                    SizeBytes = Math.Max(0L, item.Size),
                    LastModifiedUtc = NormalizeFtpDateUtc(item.Modified),
                    MediaType = mediaType
                });
            }

            return files;
        }, ct);
    }

    public Task<Dictionary<string, List<RemoteFileInfo>>> ListAllMediaByDirectoryAsync(CancellationToken ct = default)
    {
        var basePath = MediaFileHelper.NormalizeRemoteBasePath(Config.RemoteBasePath);
        return RunWithRetryAsync(async (client, token) =>
        {
            var result = new Dictionary<string, List<RemoteFileInfo>>(StringComparer.OrdinalIgnoreCase);
            if (!await client.DirectoryExists(basePath, token).ConfigureAwait(false))
                return result;

            async Task WalkAsync(string fullRemoteDir, string relativeDir, int depth)
            {
                if (depth > 8) return;
                token.ThrowIfCancellationRequested();

                FtpListItem[] listing;
                try
                {
                    listing = await client.GetListing(fullRemoteDir, token).ConfigureAwait(false);
                }
                catch (FtpCommandException)
                {
                    return;
                }

                foreach (var item in listing)
                {
                    token.ThrowIfCancellationRequested();
                    if (item.Name is "." or ".." || item.Type == FtpObjectType.Link)
                        continue;

                    var itemFull = MediaFileHelper.CombineRemotePath(fullRemoteDir, item.Name);
                    if (item.Type == FtpObjectType.Directory)
                    {
                        var childRel = string.IsNullOrEmpty(relativeDir) ? item.Name : $"{relativeDir}/{item.Name}";
                        await WalkAsync(itemFull, childRel, depth + 1).ConfigureAwait(false);
                    }
                    else if (item.Type == FtpObjectType.File && MediaFileHelper.TryGetMediaType(item.Name, out var mediaType))
                    {
                        var dirKey = string.IsNullOrEmpty(relativeDir) ? MediaFileHelper.GetLeafFolderName(basePath) : relativeDir;
                        if (string.IsNullOrWhiteSpace(dirKey) || dirKey == "/") dirKey = "Server";
                        if (!result.TryGetValue(dirKey, out var list))
                        {
                            list = new List<RemoteFileInfo>();
                            result[dirKey] = list;
                        }
                        list.Add(new RemoteFileInfo
                        {
                            DirectoryName = dirKey,
                            FileName = item.Name,
                            RemotePath = itemFull,
                            SizeBytes = Math.Max(0L, item.Size),
                            LastModifiedUtc = NormalizeFtpDateUtc(item.Modified),
                            MediaType = mediaType
                        });
                    }
                }
            }

            await WalkAsync(basePath, string.Empty, 0).ConfigureAwait(false);
            return result;
        }, ct);
    }

    public async Task<UploadResult> UploadFileAsync(
        Stream localStream,
        string directoryName,
        string fileName,
        long expectedLength,
        IProgress<TransferProgress>? progress = null,
        CancellationToken ct = default)
    {
        var folderPath = MediaFileHelper.NormalizeHierarchicalPath(directoryName, null);
        var basePath = MediaFileHelper.NormalizeRemoteBasePath(Config.RemoteBasePath);
        var dirPath = MediaFileHelper.CombineRemotePath(basePath, folderPath);
        var remotePath = MediaFileHelper.CombineRemotePath(dirPath, fileName);
        var tempRemotePath = $"{remotePath}.igallery.tmp";

        try
        {
            return await RunWithRetryAsync(async (client, token) =>
            {
                await client.CreateDirectory(dirPath, token).ConfigureAwait(false);

                var startPos = localStream.CanSeek ? localStream.Position : 0L;
                IProgress<FtpProgress>? ftpProgress = progress is null
                    ? null
                    : new Progress<FtpProgress>(p => progress.Report(new TransferProgress
                    {
                        FileName = fileName,
                        BytesTransferred = p.TransferredBytes,
                        TotalBytes = expectedLength
                    }));

                var usedAtomic = true;
                try
                {
                    if (localStream.CanSeek) localStream.Position = startPos;
                    var tmpStatus = await client.UploadStream(localStream, tempRemotePath, FtpRemoteExists.Overwrite, true, ftpProgress, token)
                        .ConfigureAwait(false);
                    if (tmpStatus != FtpStatus.Success)
                    {
                        await TryDeleteQuietAsync(client, tempRemotePath, token).ConfigureAwait(false);
                        return new UploadResult
                        {
                            Success = false,
                            RemotePath = remotePath,
                            ErrorMessage = "FTP-Upload wurde vom Server abgelehnt."
                        };
                    }

                    var (tmpExists, tmpSize) = await VerifyFileInternalAsync(client, tempRemotePath, token).ConfigureAwait(false);
                    if (!tmpExists || (expectedLength > 0 && tmpSize > 0 && tmpSize != expectedLength))
                    {
                        await TryDeleteQuietAsync(client, tempRemotePath, token).ConfigureAwait(false);
                        return new UploadResult
                        {
                            Success = false,
                            RemotePath = remotePath,
                            UploadedBytes = tmpSize,
                            Verified = false,
                            ErrorMessage = "Hochgeladene Dateigröße stimmt nicht überein."
                        };
                    }

                    if (await client.FileExists(remotePath, token).ConfigureAwait(false))
                        await client.DeleteFile(remotePath, token).ConfigureAwait(false);
                    await client.Rename(tempRemotePath, remotePath, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    await TryDeleteQuietAsync(client, tempRemotePath, CancellationToken.None).ConfigureAwait(false);
                    throw;
                }
                catch (FtpCommandException)
                {
                    usedAtomic = false;
                    await TryDeleteQuietAsync(client, tempRemotePath, token).ConfigureAwait(false);
                }

                if (!usedAtomic)
                {
                    if (localStream.CanSeek) localStream.Position = startPos;
                    var status = await client.UploadStream(localStream, remotePath, FtpRemoteExists.Overwrite, true, ftpProgress, token)
                        .ConfigureAwait(false);
                    if (status != FtpStatus.Success)
                    {
                        return new UploadResult
                        {
                            Success = false,
                            RemotePath = remotePath,
                            ErrorMessage = "FTP-Upload wurde vom Server abgelehnt."
                        };
                    }
                }

                var (exists, size) = await VerifyFileInternalAsync(client, remotePath, token).ConfigureAwait(false);
                var verified = exists && (expectedLength <= 0 || size == expectedLength);
                return new UploadResult
                {
                    Success = verified,
                    RemotePath = remotePath,
                    UploadedBytes = size,
                    Verified = verified,
                    ErrorMessage = verified ? null : "Remote-Datei konnte nach dem Upload nicht verifiziert werden."
                };
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new UploadResult
            {
                Success = false,
                RemotePath = remotePath,
                ErrorMessage = ex.Message
            };
        }
    }

    public Task DownloadFileAsync(
        string remotePath,
        Stream destination,
        IProgress<TransferProgress>? progress = null,
        CancellationToken ct = default)
    {
        var fileName = Path.GetFileName(remotePath);
        return RunWithRetryAsync(async (client, token) =>
        {
            var total = await client.GetFileSize(remotePath, -1, token).ConfigureAwait(false);

            IProgress<FtpProgress>? ftpProgress = progress is null
                ? null
                : new Progress<FtpProgress>(p => progress.Report(new TransferProgress
                {
                    FileName = fileName,
                    BytesTransferred = p.TransferredBytes,
                    TotalBytes = total > 0 ? total : p.TransferredBytes
                }));

            var ok = await client.DownloadStream(destination, remotePath, 0, ftpProgress, token).ConfigureAwait(false);
            if (!ok)
                throw new IOException($"Download fehlgeschlagen: {remotePath}");
            return true;
        }, ct);
    }

    public async Task<byte[]> DownloadBytesAsync(string remotePath, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        await DownloadFileAsync(remotePath, ms, null, ct).ConfigureAwait(false);
        return ms.ToArray();
    }

    public Task DeleteFileAsync(string remotePath, CancellationToken ct = default) =>
        RunWithRetryAsync(async (client, token) =>
        {
            if (await client.FileExists(remotePath, token).ConfigureAwait(false))
                await client.DeleteFile(remotePath, token).ConfigureAwait(false);
            return true;
        }, ct);

    public Task<(bool Exists, long Size)> VerifyFileAsync(string remotePath, CancellationToken ct = default) =>
        RunWithRetryAsync(async (client, token) =>
            await VerifyFileInternalAsync(client, remotePath, token).ConfigureAwait(false), ct);

    private static async Task<(bool Exists, long Size)> VerifyFileInternalAsync(AsyncFtpClient client, string remotePath, CancellationToken ct)
    {
        var exists = await client.FileExists(remotePath, ct).ConfigureAwait(false);
        if (!exists) return (false, 0L);

        var size = await client.GetFileSize(remotePath, -1, ct).ConfigureAwait(false);
        if (size < 0)
        {
            try
            {
                var info = await client.GetObjectInfo(remotePath, false, ct).ConfigureAwait(false);
                if (info is not null && info.Size >= 0)
                    size = info.Size;
            }
            catch
            {
                // Keep size unknown (0).
            }
        }

        return (true, Math.Max(0L, size));
    }

    private static async Task TryDeleteQuietAsync(AsyncFtpClient client, string path, CancellationToken ct)
    {
        try
        {
            if (await client.FileExists(path, ct).ConfigureAwait(false))
                await client.DeleteFile(path, ct).ConfigureAwait(false);
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }

    private static DateTime NormalizeFtpDateUtc(DateTime modified)
    {
        if (modified <= DateTime.MinValue.AddDays(1))
            return DateTime.MinValue;
        return modified.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(modified, DateTimeKind.Utc)
            : modified.ToUniversalTime();
    }

    private async Task DisposeClientInternalAsync()
    {
        await SafeDisposeClientAsync(_client).ConfigureAwait(false);
        _client = null;
    }

    private static async Task SafeDisposeClientAsync(AsyncFtpClient? client)
    {
        if (client is null) return;
        try
        {
            if (client.IsConnected)
                await client.Disconnect().ConfigureAwait(false);
        }
        catch
        {
            // Ignore cleanup errors.
        }
        try { client.Dispose(); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        await _opLock.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            await DisposeClientInternalAsync().ConfigureAwait(false);
        }
        finally
        {
            _opLock.Release();
        }
    }
}
