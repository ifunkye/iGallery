using iGallery.Core.Models;

namespace iGallery.Core.Services;

public interface IRemoteStorageClient : IAsyncDisposable
{
    ServerConfig Config { get; }

    Task<(bool Success, string Message)> TestConnectionAsync(CancellationToken ct = default);
    Task<IReadOnlyList<RemoteDirectoryInfo>> ListDirectoriesAsync(CancellationToken ct = default);
    Task<IReadOnlyList<RemoteDirectoryInfo>> ListDirectoriesAtPathAsync(string remotePath, CancellationToken ct = default);
    Task CreateDirectoryAtPathAsync(string remotePath, CancellationToken ct = default);
    Task<IReadOnlyList<RemoteFileInfo>> ListFilesAsync(string directoryName, CancellationToken ct = default);
    Task<Dictionary<string, List<RemoteFileInfo>>> ListAllMediaByDirectoryAsync(CancellationToken ct = default);

    Task<UploadResult> UploadFileAsync(
        Stream localStream,
        string directoryName,
        string fileName,
        long expectedLength,
        IProgress<TransferProgress>? progress = null,
        CancellationToken ct = default);

    Task DownloadFileAsync(
        string remotePath,
        Stream destination,
        IProgress<TransferProgress>? progress = null,
        CancellationToken ct = default);

    Task<byte[]> DownloadBytesAsync(string remotePath, CancellationToken ct = default);
    Task DeleteFileAsync(string remotePath, CancellationToken ct = default);
    Task<(bool Exists, long Size)> VerifyFileAsync(string remotePath, CancellationToken ct = default);
}
