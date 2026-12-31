using System.Net.Security;
using FluentFTP;
using iGallery.Core.Models;

namespace iGallery.Core.Services;

public sealed class FtpStorageClient : IRemoteStorageClient
{
    private readonly SemaphoreSlim _connLock = new(1, 1);
    private readonly Func<bool>? _isWifiConnectedProvider;
    private AsyncFtpClient? _client;
    private string _activeHost = string.Empty;
    private int _activePort;
    private bool _usedFallback;

    public ServerConfig Config { get; }

    public FtpStorageClient(ServerConfig config, Func<bool>? isWifiConnectedProvider = null)
    {
        Config = config.Clone();
        _isWifiConnectedProvider = isWifiConnectedProvider;
    }

    private async Task<AsyncFtpClient> GetConnectedClientAsync(CancellationToken ct)
    {
        await _connLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var isWifiConnected = _isWifiConnectedProvider?.Invoke() ?? true;
            if (_client is { IsConnected: true } && !(Config.PreferPrimaryHostOnWifiOnly && !isWifiConnected && !_usedFallback))
                return _client;

            await DisposeClientInternalAsync().ConfigureAwait(false);

            var endpoints = Config.GetConnectionEndpoints(isWifiConnected);
            if (endpoints.Count == 0)
                throw new InvalidOperationException("Primärer Host ist auf WLAN beschränkt und es ist kein Ausweich-Host konfiguriert.");

            Exception? lastEx = null;
            foreach (var (host, port, isFallback) in endpoints)
            {
                try
                {
                    var client = new AsyncFtpClient(host, Config.Username, Config.Password, port);
                    client.Config.ConnectTimeout = Math.Clamp(Config.TimeoutSeconds * 1000, 5000, 120000);
                    client.Config.ReadTimeout = Math.Clamp(Config.TimeoutSeconds * 3000, 30000, 300000);
                    client.Config.DataConnectionConnectTimeout = Math.Clamp(Config.TimeoutSeconds * 1000, 5000, 120000);
                    client.Config.DataConnectionReadTimeout = Math.Clamp(Config.TimeoutSeconds * 3000, 30000, 300000);

                    client.Config.EncryptionMode = Config.Protocol switch
                    {
                        ServerProtocol.FtpsExplicit => FtpEncryptionMode.Explicit,
                        ServerProtocol.FtpsImplicit => FtpEncryptionMode.Implicit,
                        _ => FtpEncryptionMode.None
                    };

                    client.Config.ValidateAnyCertificate = Config.AcceptUntrustedCertificates;
                    client.ValidateCertificate += (_, e) =>
                    {
                        e.Accept = Config.AcceptUntrustedCertificates || e.PolicyErrors == SslPolicyErrors.None;
                    };

                    await client.Connect(ct).ConfigureAwait(false);
                    _client = client;
                    _activeHost = host;
                    _activePort = port;
                    _usedFallback = isFallback;
                    return client;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    lastEx = ex;
                    await DisposeClientInternalAsync().ConfigureAwait(false);
                }
            }

            throw lastEx ?? new InvalidOperationException("Es konnte keine FTP(S)-Verbindung hergestellt werden.");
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

            if (await client.DirectoryExists(basePath, ct).ConfigureAwait(false))
            {
                var items = await client.GetListing(basePath, ct).ConfigureAwait(false);
                var dirCount = items.Count(i => i.Type == FtpObjectType.Directory && i.Name is not "." and not "..");
                return (true, $"{ServerConfig.GetDisplayName(Config.Protocol)} verbunden ({hostNote}). Hauptverzeichnis '{basePath}' erreichbar ({dirCount} Unterordner).");
            }

            return (true, $"{ServerConfig.GetDisplayName(Config.Protocol)} verbunden ({hostNote}). Du kannst jetzt ein Hauptverzeichnis auswählen oder '{basePath}' beim ersten Upload automatisch anlegen lassen.");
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

    public async Task<IReadOnlyList<RemoteDirectoryInfo>> ListDirectoriesAtPathAsync(string remotePath, CancellationToken ct = default)
    {
        var client = await GetConnectedClientAsync(ct).ConfigureAwait(false);
        var normalized = MediaFileHelper.NormalizeRemoteBasePath(remotePath);

        if (!await client.DirectoryExists(normalized, ct).ConfigureAwait(false))
            return Array.Empty<RemoteDirectoryInfo>();

        var listing = await client.GetListing(normalized, ct).ConfigureAwait(false);
        return listing
            .Where(item => item.Type == FtpObjectType.Directory && item.Name is not "." and not "..")
            .Select(item => new RemoteDirectoryInfo
            {
                Name = item.Name,
                RemotePath = MediaFileHelper.CombineRemotePath(normalized, item.Name),
                LastModifiedUtc = item.Modified == DateTime.MinValue ? DateTime.UtcNow : item.Modified.ToUniversalTime()
            })
            .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task CreateDirectoryAtPathAsync(string remotePath, CancellationToken ct = default)
    {
        var client = await GetConnectedClientAsync(ct).ConfigureAwait(false);
        var normalized = MediaFileHelper.NormalizeRemoteBasePath(remotePath);
        if (normalized == "/") return;
        await client.CreateDirectory(normalized, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RemoteFileInfo>> ListFilesAsync(string directoryName, CancellationToken ct = default)
    {
        var client = await GetConnectedClientAsync(ct).ConfigureAwait(false);
        var basePath = MediaFileHelper.NormalizeRemoteBasePath(Config.RemoteBasePath);
        var folderPath = MediaFileHelper.NormalizeHierarchicalPath(directoryName, null);
        var dirPath = MediaFileHelper.CombineRemotePath(basePath, folderPath);

        if (!await client.DirectoryExists(dirPath, ct).ConfigureAwait(false))
            return Array.Empty<RemoteFileInfo>();

        var listing = await client.GetListing(dirPath, ct).ConfigureAwait(false);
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
                SizeBytes = item.Size,
                LastModifiedUtc = item.Modified == DateTime.MinValue ? DateTime.UtcNow : item.Modified.ToUniversalTime(),
                MediaType = mediaType
            });
        }

        return files;
    }

    public async Task<Dictionary<string, List<RemoteFileInfo>>> ListAllMediaByDirectoryAsync(CancellationToken ct = default)
    {
        var result = new Dictionary<string, List<RemoteFileInfo>>(StringComparer.OrdinalIgnoreCase);
        var client = await GetConnectedClientAsync(ct).ConfigureAwait(false);
        var basePath = MediaFileHelper.NormalizeRemoteBasePath(Config.RemoteBasePath);

        if (!await client.DirectoryExists(basePath, ct).ConfigureAwait(false))
            return result;

        async Task WalkAsync(string fullRemoteDir, string relativeDir, int depth)
        {
            if (depth > 5) return;
            ct.ThrowIfCancellationRequested();

            var listing = await client.GetListing(fullRemoteDir, ct).ConfigureAwait(false);
            foreach (var item in listing)
            {
                ct.ThrowIfCancellationRequested();
                if (item.Name is "." or "..")
                    continue;

                var itemFull = MediaFileHelper.CombineRemotePath(fullRemoteDir, item.Name);
                if (item.Type == FtpObjectType.Directory)
                {
                    var childRel = string.IsNullOrEmpty(relativeDir) ? item.Name : $"{relativeDir}/{item.Name}";
                    await WalkAsync(itemFull, childRel, depth + 1).ConfigureAwait(false);
                }
                else if (item.Type == FtpObjectType.File && !string.IsNullOrEmpty(relativeDir) && MediaFileHelper.TryGetMediaType(item.Name, out var mediaType))
                {
                    if (!result.TryGetValue(relativeDir, out var list))
                    {
                        list = new List<RemoteFileInfo>();
                        result[relativeDir] = list;
                    }
                    list.Add(new RemoteFileInfo
                    {
                        DirectoryName = relativeDir,
                        FileName = item.Name,
                        RemotePath = itemFull,
                        SizeBytes = item.Size,
                        LastModifiedUtc = item.Modified == DateTime.MinValue ? DateTime.UtcNow : item.Modified.ToUniversalTime(),
                        MediaType = mediaType
                    });
                }
            }
        }

        await WalkAsync(basePath, string.Empty, 0).ConfigureAwait(false);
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
            await client.CreateDirectory(dirPath, ct).ConfigureAwait(false);

            IProgress<FtpProgress>? ftpProgress = progress is null
                ? null
                : new Progress<FtpProgress>(p => progress.Report(new TransferProgress
                {
                    FileName = fileName,
                    BytesTransferred = p.TransferredBytes,
                    TotalBytes = expectedLength
                }));

            var status = await client.UploadStream(localStream, remotePath, FtpRemoteExists.Overwrite, true, ftpProgress, ct)
                .ConfigureAwait(false);

            if (status == FtpStatus.Failed)
            {
                return new UploadResult
                {
                    Success = false,
                    RemotePath = remotePath,
                    ErrorMessage = "FTP-Upload wurde vom Server abgelehnt."
                };
            }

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
        var total = await client.GetFileSize(remotePath, -1, ct).ConfigureAwait(false);

        IProgress<FtpProgress>? ftpProgress = progress is null
            ? null
            : new Progress<FtpProgress>(p => progress.Report(new TransferProgress
            {
                FileName = fileName,
                BytesTransferred = p.TransferredBytes,
                TotalBytes = total > 0 ? total : p.TransferredBytes
            }));

        var ok = await client.DownloadStream(destination, remotePath, 0, ftpProgress, ct).ConfigureAwait(false);
        if (!ok)
            throw new IOException($"Download fehlgeschlagen: {remotePath}");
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
        if (await client.FileExists(remotePath, ct).ConfigureAwait(false))
            await client.DeleteFile(remotePath, ct).ConfigureAwait(false);
    }

    public async Task<(bool Exists, long Size)> VerifyFileAsync(string remotePath, CancellationToken ct = default)
    {
        var client = await GetConnectedClientAsync(ct).ConfigureAwait(false);
        var exists = await client.FileExists(remotePath, ct).ConfigureAwait(false);
        if (!exists) return (false, 0L);

        var size = await client.GetFileSize(remotePath, -1, ct).ConfigureAwait(false);
        return (true, Math.Max(0L, size));
    }

    private async Task DisposeClientInternalAsync()
    {
        if (_client is null) return;
        try
        {
            if (_client.IsConnected)
                await _client.Disconnect().ConfigureAwait(false);
        }
        catch
        {
            // Ignore cleanup errors.
        }
        _client.Dispose();
        _client = null;
    }

    public async ValueTask DisposeAsync()
    {
        await DisposeClientInternalAsync().ConfigureAwait(false);
        _connLock.Dispose();
    }
}
