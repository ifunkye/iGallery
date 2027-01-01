using System.Net.Sockets;
using iGallery.Core.Models;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace iGallery.Core.Services;

public sealed class SftpStorageClient : IRemoteStorageClient
{
    private readonly SemaphoreSlim _opLock = new(1, 1);
    private readonly Func<bool>? _isWifiConnectedProvider;
    private SftpClient? _client;
    private string _activeHost = string.Empty;
    private int _activePort;
    private bool _usedFallback;
    private bool _disposed;

    public ServerConfig Config { get; }

    public SftpStorageClient(ServerConfig config, Func<bool>? isWifiConnectedProvider = null)
    {
        Config = config.Clone();
        _isWifiConnectedProvider = isWifiConnectedProvider;
    }

    private async Task<SftpClient> EnsureConnectedLockedAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var isWifiConnected = _isWifiConnectedProvider?.Invoke() ?? true;
        var shouldSwitchToFallback = Config.PreferPrimaryHostOnWifiOnly && !isWifiConnected && !_usedFallback;
        var shouldSwitchBackToPrimary = Config.PreferPrimaryHostOnWifiOnly && isWifiConnected && _usedFallback &&
                                        !string.IsNullOrWhiteSpace(Config.Host);

        if (_client is { IsConnected: true } && !shouldSwitchToFallback && !shouldSwitchBackToPrimary)
            return _client;

        DisposeClientInternal();

        var endpoints = Config.GetConnectionEndpoints(isWifiConnected);
        if (endpoints.Count == 0)
            throw new InvalidOperationException("Primärer Host ist auf WLAN beschränkt und es ist kein Ausweich-Host konfiguriert.");

        Exception? lastEx = null;
        foreach (var (host, port, isFallback) in endpoints)
        {
            SftpClient? candidate = null;
            try
            {
                var authMethods = new List<AuthenticationMethod>
                {
                    new PasswordAuthenticationMethod(Config.Username, Config.Password)
                };
                var kiAuth = new KeyboardInteractiveAuthenticationMethod(Config.Username);
                kiAuth.AuthenticationPrompt += (_, args) =>
                {
                    foreach (var prompt in args.Prompts)
                        prompt.Response = Config.Password;
                };
                authMethods.Add(kiAuth);

                var connInfo = new ConnectionInfo(host, port, Config.Username, authMethods.ToArray())
                {
                    Timeout = TimeSpan.FromSeconds(Math.Clamp(Config.TimeoutSeconds, 5, 120))
                };

                candidate = new SftpClient(connInfo)
                {
                    OperationTimeout = TimeSpan.FromSeconds(Math.Clamp(Config.TimeoutSeconds * 3, 30, 300)),
                    KeepAliveInterval = TimeSpan.FromSeconds(30)
                };

                await candidate.ConnectAsync(ct).ConfigureAwait(false);
                _client = candidate;
                _activeHost = host;
                _activePort = port;
                _usedFallback = isFallback;
                return candidate;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                lastEx = ex;
                SafeDisposeClient(candidate);
            }
            catch
            {
                SafeDisposeClient(candidate);
                throw;
            }
        }

        throw lastEx ?? new InvalidOperationException("Es konnte keine SFTP-Verbindung hergestellt werden.");
    }

    private async Task<T> RunWithRetryAsync<T>(Func<SftpClient, CancellationToken, Task<T>> action, CancellationToken ct)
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
                    DisposeClientInternal();
                }
            }

            throw new InvalidOperationException("SFTP-Verbindung wurde unterbrochen.");
        }
        finally
        {
            _opLock.Release();
        }
    }

    private static bool IsTransientConnectionException(Exception ex) =>
        ex is SshConnectionException or SocketException or IOException or ObjectDisposedException;

    public async Task<(bool Success, string Message)> TestConnectionAsync(CancellationToken ct = default)
    {
        try
        {
            return await RunWithRetryAsync(async (client, token) =>
            {
                var basePath = MediaFileHelper.NormalizeRemoteBasePath(Config.RemoteBasePath);
                var hostNote = _usedFallback ? $"{_activeHost}:{_activePort} (Ausweich-Host)" : $"{_activeHost}:{_activePort}";

                var exists = await Task.Run(() => client.Exists(basePath), token).ConfigureAwait(false);
                if (exists)
                {
                    var entries = await Task.Run(() => client.ListDirectory(basePath).ToList(), token).ConfigureAwait(false);
                    var dirCount = entries.Count(e => e.IsDirectory && !e.IsSymbolicLink && e.Name is not "." and not "..");
                    return (true, $"SFTP verbunden ({hostNote}). Hauptverzeichnis '{basePath}' erreichbar ({dirCount} Unterordner).");
                }

                return (true, $"SFTP verbunden ({hostNote}). Du kannst jetzt ein Hauptverzeichnis auswählen oder '{basePath}' beim ersten Upload automatisch anlegen lassen.");
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return (false, "SFTP-Verbindungstest abgebrochen.");
        }
        catch (Exception ex)
        {
            return (false, $"SFTP-Verbindung fehlgeschlagen: {ex.Message}");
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
        return RunWithRetryAsync(async (client, token) =>
            await Task.Run(() =>
            {
                if (!client.Exists(normalized))
                    return (IReadOnlyList<RemoteDirectoryInfo>)Array.Empty<RemoteDirectoryInfo>();

                var result = new List<RemoteDirectoryInfo>();
                foreach (var entry in client.ListDirectory(normalized))
                {
                    token.ThrowIfCancellationRequested();
                    if (!entry.IsDirectory || entry.IsSymbolicLink || entry.Name is "." or "..")
                        continue;

                    result.Add(new RemoteDirectoryInfo
                    {
                        Name = entry.Name,
                        RemotePath = MediaFileHelper.CombineRemotePath(normalized, entry.Name),
                        LastModifiedUtc = entry.LastWriteTimeUtc
                    });
                }

                return (IReadOnlyList<RemoteDirectoryInfo>)result
                    .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }, token).ConfigureAwait(false), ct);
    }

    public Task CreateDirectoryAtPathAsync(string remotePath, CancellationToken ct = default)
    {
        var normalized = MediaFileHelper.NormalizeRemoteBasePath(remotePath);
        return RunWithRetryAsync(async (client, token) =>
        {
            await Task.Run(() => EnsureDirectoryExists(client, normalized), token).ConfigureAwait(false);
            return true;
        }, ct);
    }

    public Task<IReadOnlyList<RemoteFileInfo>> ListFilesAsync(string directoryName, CancellationToken ct = default)
    {
        var basePath = MediaFileHelper.NormalizeRemoteBasePath(Config.RemoteBasePath);
        var folderPath = MediaFileHelper.NormalizeHierarchicalPath(directoryName, null);
        var dirPath = MediaFileHelper.CombineRemotePath(basePath, folderPath);

        return RunWithRetryAsync(async (client, token) =>
            await Task.Run(() =>
            {
                if (!client.Exists(dirPath))
                    return (IReadOnlyList<RemoteFileInfo>)Array.Empty<RemoteFileInfo>();

                var files = new List<RemoteFileInfo>();
                foreach (var entry in client.ListDirectory(dirPath))
                {
                    token.ThrowIfCancellationRequested();
                    if (entry.IsDirectory || entry.IsSymbolicLink || entry.Name is "." or "..")
                        continue;

                    if (!MediaFileHelper.TryGetMediaType(entry.Name, out var mediaType))
                        continue;

                    files.Add(new RemoteFileInfo
                    {
                        DirectoryName = folderPath,
                        FileName = entry.Name,
                        RemotePath = MediaFileHelper.CombineRemotePath(dirPath, entry.Name),
                        SizeBytes = entry.Length,
                        LastModifiedUtc = entry.LastWriteTimeUtc,
                        MediaType = mediaType
                    });
                }

                return (IReadOnlyList<RemoteFileInfo>)files;
            }, token).ConfigureAwait(false), ct);
    }

    public Task<Dictionary<string, List<RemoteFileInfo>>> ListAllMediaByDirectoryAsync(CancellationToken ct = default)
    {
        var basePath = MediaFileHelper.NormalizeRemoteBasePath(Config.RemoteBasePath);
        return RunWithRetryAsync(async (client, token) =>
        {
            var result = new Dictionary<string, List<RemoteFileInfo>>(StringComparer.OrdinalIgnoreCase);
            await Task.Run(() =>
            {
                if (!client.Exists(basePath))
                    return;

                void Walk(string fullRemoteDir, string relativeDir, int depth)
                {
                    if (depth > 8) return;
                    token.ThrowIfCancellationRequested();

                    IEnumerable<Renci.SshNet.Sftp.ISftpFile> entries;
                    try
                    {
                        entries = client.ListDirectory(fullRemoteDir);
                    }
                    catch (Exception ex) when (ex is SftpPermissionDeniedException or SftpPathNotFoundException)
                    {
                        return;
                    }

                    foreach (var entry in entries)
                    {
                        token.ThrowIfCancellationRequested();
                        if (entry.Name is "." or ".." || entry.IsSymbolicLink)
                            continue;

                        var entryFull = MediaFileHelper.CombineRemotePath(fullRemoteDir, entry.Name);
                        if (entry.IsDirectory)
                        {
                            var childRel = string.IsNullOrEmpty(relativeDir) ? entry.Name : $"{relativeDir}/{entry.Name}";
                            Walk(entryFull, childRel, depth + 1);
                        }
                        else if (MediaFileHelper.TryGetMediaType(entry.Name, out var mediaType))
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
                                FileName = entry.Name,
                                RemotePath = entryFull,
                                SizeBytes = entry.Length,
                                LastModifiedUtc = entry.LastWriteTimeUtc,
                                MediaType = mediaType
                            });
                        }
                    }
                }

                Walk(basePath, string.Empty, 0);
            }, token).ConfigureAwait(false);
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
                await Task.Run(() => EnsureDirectoryExists(client, dirPath), token).ConfigureAwait(false);

                var startPos = localStream.CanSeek ? localStream.Position : 0L;
                async Task WriteStreamAsync(string targetPath)
                {
                    if (localStream.CanSeek)
                        localStream.Position = startPos;

                    using var remoteStream = client.Open(targetPath, FileMode.Create, FileAccess.Write);
                    var buffer = new byte[64 * 1024];
                    long totalWritten = 0;
                    int read;
                    while ((read = await localStream.ReadAsync(buffer.AsMemory(0, buffer.Length), token).ConfigureAwait(false)) > 0)
                    {
                        await remoteStream.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                        totalWritten += read;
                        progress?.Report(new TransferProgress
                        {
                            FileName = fileName,
                            BytesTransferred = totalWritten,
                            TotalBytes = expectedLength
                        });
                    }
                    await remoteStream.FlushAsync(token).ConfigureAwait(false);
                }

                var usedAtomic = true;
                try
                {
                    await WriteStreamAsync(tempRemotePath).ConfigureAwait(false);
                    var (tmpExists, tmpSize) = GetFileStatus(client, tempRemotePath);
                    if (tmpExists && (expectedLength <= 0 || tmpSize == expectedLength))
                    {
                        if (client.Exists(remotePath))
                            client.DeleteFile(remotePath);
                        client.RenameFile(tempRemotePath, remotePath);
                    }
                    else
                    {
                        TryDeleteQuiet(client, tempRemotePath);
                        return new UploadResult
                        {
                            Success = false,
                            RemotePath = remotePath,
                            UploadedBytes = tmpSize,
                            Verified = false,
                            ErrorMessage = "Hochgeladene Dateigröße stimmt nicht überein."
                        };
                    }
                }
                catch (OperationCanceledException)
                {
                    TryDeleteQuiet(client, tempRemotePath);
                    throw;
                }
                catch (SshException)
                {
                    usedAtomic = false;
                    TryDeleteQuiet(client, tempRemotePath);
                }

                if (!usedAtomic)
                    await WriteStreamAsync(remotePath).ConfigureAwait(false);

                var (exists, size) = GetFileStatus(client, remotePath);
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
            var attrs = await Task.Run(() => client.GetAttributes(remotePath), token).ConfigureAwait(false);
            var total = attrs.Size;

            using var remoteStream = client.OpenRead(remotePath);
            var buffer = new byte[64 * 1024];
            long totalRead = 0;
            int read;
            while ((read = await remoteStream.ReadAsync(buffer.AsMemory(0, buffer.Length), token).ConfigureAwait(false)) > 0)
            {
                await destination.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                totalRead += read;
                progress?.Report(new TransferProgress
                {
                    FileName = fileName,
                    BytesTransferred = totalRead,
                    TotalBytes = total
                });
            }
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
            await Task.Run(() =>
            {
                if (client.Exists(remotePath))
                    client.DeleteFile(remotePath);
            }, token).ConfigureAwait(false);
            return true;
        }, ct);

    public Task<(bool Exists, long Size)> VerifyFileAsync(string remotePath, CancellationToken ct = default) =>
        RunWithRetryAsync(async (client, token) =>
            await Task.Run(() => GetFileStatus(client, remotePath), token).ConfigureAwait(false), ct);

    private static (bool Exists, long Size) GetFileStatus(SftpClient client, string remotePath)
    {
        try
        {
            if (!client.Exists(remotePath))
                return (false, 0L);

            var attrs = client.GetAttributes(remotePath);
            return (true, attrs.Size);
        }
        catch (SftpPathNotFoundException)
        {
            return (false, 0L);
        }
    }

    private static void TryDeleteQuiet(SftpClient client, string path)
    {
        try
        {
            if (client.Exists(path))
                client.DeleteFile(path);
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }

    private static void EnsureDirectoryExists(SftpClient client, string remoteDirectoryPath)
    {
        var normalized = MediaFileHelper.NormalizeRemoteBasePath(remoteDirectoryPath);
        if (normalized == "/") return;

        // Fast path: directory already exists (avoids stat'ing parent dirs on chrooted servers).
        try
        {
            if (client.Exists(normalized))
                return;
        }
        catch
        {
            // Fall through to segment creation.
        }

        var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = "";
        foreach (var part in parts)
        {
            current = $"{current}/{part}";
            try
            {
                if (!client.Exists(current))
                    client.CreateDirectory(current);
            }
            catch (SftpPermissionDeniedException)
            {
                // Parent segment may be restricted on chrooted servers; keep walking to deeper writable segments.
            }
        }
    }

    private void DisposeClientInternal()
    {
        SafeDisposeClient(_client);
        _client = null;
    }

    private static void SafeDisposeClient(SftpClient? client)
    {
        if (client is null) return;
        try
        {
            if (client.IsConnected)
                client.Disconnect();
        }
        catch
        {
            // Ignore disconnect errors during cleanup.
        }
        try { client.Dispose(); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        await _opLock.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            DisposeClientInternal();
        }
        finally
        {
            _opLock.Release();
        }
    }
}
