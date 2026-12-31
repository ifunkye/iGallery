using iGallery.Core.Models;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace iGallery.Core.Services;

public sealed class SftpStorageClient : IRemoteStorageClient
{
    private readonly SemaphoreSlim _connLock = new(1, 1);
    private readonly Func<bool>? _isWifiConnectedProvider;
    private SftpClient? _client;
    private string _activeHost = string.Empty;
    private int _activePort;
    private bool _usedFallback;

    public ServerConfig Config { get; }

    public SftpStorageClient(ServerConfig config, Func<bool>? isWifiConnectedProvider = null)
    {
        Config = config.Clone();
        _isWifiConnectedProvider = isWifiConnectedProvider;
    }

    private async Task<SftpClient> GetConnectedClientAsync(CancellationToken ct)
    {
        await _connLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var isWifiConnected = _isWifiConnectedProvider?.Invoke() ?? true;
            if (_client is { IsConnected: true } && !(Config.PreferPrimaryHostOnWifiOnly && !isWifiConnected && !_usedFallback))
                return _client;

            DisposeClientInternal();

            var endpoints = Config.GetConnectionEndpoints(isWifiConnected);
            if (endpoints.Count == 0)
                throw new InvalidOperationException("Primärer Host ist auf WLAN beschränkt und es ist kein Ausweich-Host konfiguriert.");

            Exception? lastEx = null;
            foreach (var (host, port, isFallback) in endpoints)
            {
                try
                {
                    var authMethod = new PasswordAuthenticationMethod(Config.Username, Config.Password);
                    var connInfo = new ConnectionInfo(host, port, Config.Username, authMethod)
                    {
                        Timeout = TimeSpan.FromSeconds(Math.Clamp(Config.TimeoutSeconds, 5, 120))
                    };

                    var client = new SftpClient(connInfo)
                    {
                        OperationTimeout = TimeSpan.FromSeconds(Math.Clamp(Config.TimeoutSeconds * 3, 30, 300))
                    };

                    await client.ConnectAsync(ct).ConfigureAwait(false);
                    _client = client;
                    _activeHost = host;
                    _activePort = port;
                    _usedFallback = isFallback;
                    return client;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    lastEx = ex;
                    DisposeClientInternal();
                }
            }

            throw lastEx ?? new InvalidOperationException("Es konnte keine SFTP-Verbindung hergestellt werden.");
        }
        finally
        {
            _connLock.Release();
        }
    }

    public async Task<(bool Success, string Message)> TestConnectionAsync(CancellationToken ct = default)
    {
        try
        {
            var client = await GetConnectedClientAsync(ct).ConfigureAwait(false);
            var basePath = MediaFileHelper.NormalizeRemoteBasePath(Config.RemoteBasePath);
            var hostNote = _usedFallback ? $"{_activeHost}:{_activePort} (Ausweich-Host)" : $"{_activeHost}:{_activePort}";

            var exists = await Task.Run(() => client.Exists(basePath), ct).ConfigureAwait(false);
            if (exists)
            {
                var entries = await Task.Run(() => client.ListDirectory(basePath).ToList(), ct).ConfigureAwait(false);
                var dirCount = entries.Count(e => e.IsDirectory && e.Name is not "." and not "..");
                return (true, $"SFTP verbunden ({hostNote}). Hauptverzeichnis '{basePath}' erreichbar ({dirCount} Unterordner).");
            }

            return (true, $"SFTP verbunden ({hostNote}). Du kannst jetzt ein Hauptverzeichnis auswählen oder '{basePath}' beim ersten Upload automatisch anlegen lassen.");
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

    public async Task<IReadOnlyList<RemoteDirectoryInfo>> ListDirectoriesAtPathAsync(string remotePath, CancellationToken ct = default)
    {
        var client = await GetConnectedClientAsync(ct).ConfigureAwait(false);
        var normalized = MediaFileHelper.NormalizeRemoteBasePath(remotePath);

        return await Task.Run(() =>
        {
            if (!client.Exists(normalized))
                return (IReadOnlyList<RemoteDirectoryInfo>)Array.Empty<RemoteDirectoryInfo>();

            var result = new List<RemoteDirectoryInfo>();
            foreach (var entry in client.ListDirectory(normalized))
            {
                ct.ThrowIfCancellationRequested();
                if (!entry.IsDirectory || entry.Name is "." or "..")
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
        }, ct).ConfigureAwait(false);
    }

    public async Task CreateDirectoryAtPathAsync(string remotePath, CancellationToken ct = default)
    {
        var client = await GetConnectedClientAsync(ct).ConfigureAwait(false);
        var normalized = MediaFileHelper.NormalizeRemoteBasePath(remotePath);
        await Task.Run(() => EnsureDirectoryExists(client, normalized), ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RemoteFileInfo>> ListFilesAsync(string directoryName, CancellationToken ct = default)
    {
        var client = await GetConnectedClientAsync(ct).ConfigureAwait(false);
        var basePath = MediaFileHelper.NormalizeRemoteBasePath(Config.RemoteBasePath);
        var folderPath = MediaFileHelper.NormalizeHierarchicalPath(directoryName, null);
        var dirPath = MediaFileHelper.CombineRemotePath(basePath, folderPath);

        return await Task.Run(() =>
        {
            if (!client.Exists(dirPath))
                return (IReadOnlyList<RemoteFileInfo>)Array.Empty<RemoteFileInfo>();

            var files = new List<RemoteFileInfo>();
            foreach (var entry in client.ListDirectory(dirPath))
            {
                ct.ThrowIfCancellationRequested();
                if (entry.IsDirectory || entry.Name is "." or "..")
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
        }, ct).ConfigureAwait(false);
    }

    public async Task<Dictionary<string, List<RemoteFileInfo>>> ListAllMediaByDirectoryAsync(CancellationToken ct = default)
    {
        var result = new Dictionary<string, List<RemoteFileInfo>>(StringComparer.OrdinalIgnoreCase);
        var client = await GetConnectedClientAsync(ct).ConfigureAwait(false);
        var basePath = MediaFileHelper.NormalizeRemoteBasePath(Config.RemoteBasePath);

        await Task.Run(() =>
        {
            if (!client.Exists(basePath))
                return;

            void Walk(string fullRemoteDir, string relativeDir, int depth)
            {
                if (depth > 5) return;
                ct.ThrowIfCancellationRequested();

                foreach (var entry in client.ListDirectory(fullRemoteDir))
                {
                    ct.ThrowIfCancellationRequested();
                    if (entry.Name is "." or "..")
                        continue;

                    var entryFull = MediaFileHelper.CombineRemotePath(fullRemoteDir, entry.Name);
                    if (entry.IsDirectory)
                    {
                        var childRel = string.IsNullOrEmpty(relativeDir) ? entry.Name : $"{relativeDir}/{entry.Name}";
                        Walk(entryFull, childRel, depth + 1);
                    }
                    else if (!string.IsNullOrEmpty(relativeDir) && MediaFileHelper.TryGetMediaType(entry.Name, out var mediaType))
                    {
                        if (!result.TryGetValue(relativeDir, out var list))
                        {
                            list = new List<RemoteFileInfo>();
                            result[relativeDir] = list;
                        }
                        list.Add(new RemoteFileInfo
                        {
                            DirectoryName = relativeDir,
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
        }, ct).ConfigureAwait(false);

        return result;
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

        try
        {
            var client = await GetConnectedClientAsync(ct).ConfigureAwait(false);
            await Task.Run(() =>
            {
                EnsureDirectoryExists(client, dirPath);

                client.UploadFile(localStream, remotePath, canOverride: true, uploaded =>
                {
                    progress?.Report(new TransferProgress
                    {
                        FileName = fileName,
                        BytesTransferred = (long)uploaded,
                        TotalBytes = expectedLength
                    });
                });
            }, ct).ConfigureAwait(false);

            var (exists, size) = await VerifyFileAsync(remotePath, ct).ConfigureAwait(false);
            return new UploadResult
            {
                Success = exists,
                RemotePath = remotePath,
                UploadedBytes = size,
                Verified = exists && (expectedLength <= 0 || size == expectedLength)
            };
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

    public async Task DownloadFileAsync(
        string remotePath,
        Stream destination,
        IProgress<TransferProgress>? progress = null,
        CancellationToken ct = default)
    {
        var client = await GetConnectedClientAsync(ct).ConfigureAwait(false);
        var fileName = Path.GetFileName(remotePath);

        await Task.Run(() =>
        {
            var attrs = client.GetAttributes(remotePath);
            var total = attrs.Size;

            client.DownloadFile(remotePath, destination, downloaded =>
            {
                progress?.Report(new TransferProgress
                {
                    FileName = fileName,
                    BytesTransferred = (long)downloaded,
                    TotalBytes = total
                });
            });
        }, ct).ConfigureAwait(false);
    }

    public async Task<byte[]> DownloadBytesAsync(string remotePath, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        await DownloadFileAsync(remotePath, ms, null, ct).ConfigureAwait(false);
        return ms.ToArray();
    }

    public async Task DeleteFileAsync(string remotePath, CancellationToken ct = default)
    {
        var client = await GetConnectedClientAsync(ct).ConfigureAwait(false);
        await Task.Run(() =>
        {
            if (client.Exists(remotePath))
                client.DeleteFile(remotePath);
        }, ct).ConfigureAwait(false);
    }

    public async Task<(bool Exists, long Size)> VerifyFileAsync(string remotePath, CancellationToken ct = default)
    {
        var client = await GetConnectedClientAsync(ct).ConfigureAwait(false);
        return await Task.Run(() =>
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
        }, ct).ConfigureAwait(false);
    }

    private static void EnsureDirectoryExists(SftpClient client, string remoteDirectoryPath)
    {
        var normalized = MediaFileHelper.NormalizeRemoteBasePath(remoteDirectoryPath);
        if (normalized == "/") return;

        var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = "";
        foreach (var part in parts)
        {
            current = $"{current}/{part}";
            if (!client.Exists(current))
            {
                client.CreateDirectory(current);
            }
        }
    }

    private void DisposeClientInternal()
    {
        if (_client is null) return;
        try
        {
            if (_client.IsConnected)
                _client.Disconnect();
        }
        catch
        {
            // Ignore disconnect errors during cleanup.
        }
        _client.Dispose();
        _client = null;
    }

    public ValueTask DisposeAsync()
    {
        DisposeClientInternal();
        _connLock.Dispose();
        return ValueTask.CompletedTask;
    }
}
