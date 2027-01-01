using iGallery.Core.Models;
using iGallery.Core.Services;
using Xunit;

namespace iGallery.Tests;

public class BackupSyncServiceTests
{
    private readonly BackupSyncService _sut = new();

    private static MediaItem MakeLocalItem(string dir, string name, long size = 4, MediaLocationState state = MediaLocationState.LocalOnly) => new()
    {
        Id = $"local:{name}",
        DirectoryName = dir,
        FileName = name,
        SizeBytes = size,
        LocationState = state
    };

    [Fact]
    public async Task UploadItem_KeepLocal_DoesNotCallDeleteCallback()
    {
        var fakeClient = new FakeRemoteClient();
        var item = MakeLocalItem("Camera", "photo.jpg", 4);
        var deleted = false;

        var result = await _sut.UploadItemAsync(
            fakeClient,
            item,
            _ => Task.FromResult<Stream>(new MemoryStream([1, 2, 3, 4])),
            UploadBehavior.KeepLocal,
            _ => { deleted = true; return Task.FromResult(true); },
            verifySizeBeforeDelete: true);

        Assert.True(result.Success);
        Assert.False(result.LocalDeleted);
        Assert.False(deleted);
        Assert.Single(fakeClient.UploadedFiles);
    }

    [Fact]
    public async Task UploadItem_DeleteLocalAfterUpload_DeletesOnlyWhenVerified()
    {
        var fakeClient = new FakeRemoteClient { ReportedVerifySize = 4 };
        var item = MakeLocalItem("Camera", "photo.jpg", 4);
        var deleted = false;

        var result = await _sut.UploadItemAsync(
            fakeClient,
            item,
            _ => Task.FromResult<Stream>(new MemoryStream([1, 2, 3, 4])),
            UploadBehavior.DeleteLocalAfterUpload,
            _ => { deleted = true; return Task.FromResult(true); },
            verifySizeBeforeDelete: true);

        Assert.True(result.Success);
        Assert.True(result.Verified);
        Assert.True(result.LocalDeleted);
        Assert.True(deleted);
    }

    [Fact]
    public async Task UploadItem_DeleteLocalAfterUpload_BlocksDeleteIfVerifyFails()
    {
        var fakeClient = new FakeRemoteClient { ReportedVerifySize = 2 }; // mismatch!
        var item = MakeLocalItem("Camera", "photo.jpg", 4);
        var deleted = false;

        var result = await _sut.UploadItemAsync(
            fakeClient,
            item,
            _ => Task.FromResult<Stream>(new MemoryStream([1, 2, 3, 4])),
            UploadBehavior.DeleteLocalAfterUpload,
            _ => { deleted = true; return Task.FromResult(true); },
            verifySizeBeforeDelete: true);

        Assert.False(result.Success);
        Assert.False(result.Verified);
        Assert.False(result.LocalDeleted);
        Assert.False(deleted);
    }

    [Fact]
    public async Task UploadItem_DeleteLocalAfterUpload_ZeroItemSizeBytes_BlocksDeleteOnTruncatedUpload()
    {
        var fakeClient = new FakeRemoteClient { ReportedVerifySize = 2 };
        var item = MakeLocalItem("Camera", "photo.jpg", size: 0);
        var deleted = false;

        var result = await _sut.UploadItemAsync(
            fakeClient,
            item,
            _ => Task.FromResult<Stream>(new MemoryStream([1, 2, 3, 4])),
            UploadBehavior.DeleteLocalAfterUpload,
            _ => { deleted = true; return Task.FromResult(true); },
            verifySizeBeforeDelete: true);

        Assert.False(result.Success);
        Assert.False(result.Verified);
        Assert.False(result.LocalDeleted);
        Assert.False(deleted);
    }

    [Fact]
    public async Task UploadItems_BothLocalAndRemote_DeleteLocalAfterUpload_VerifiesWithoutReupload()
    {
        var fakeClient = new FakeRemoteClient { ReportedVerifySize = 4 };
        var item = MakeLocalItem("Camera", "synced.jpg", size: 4, MediaLocationState.BothLocalAndRemote);
        item.RemotePath = "/iGallery/Camera/synced.jpg";
        var deleted = false;

        var summary = await _sut.UploadItemsAsync(
            fakeClient,
            [item],
            _ => Task.FromResult<Stream>(new MemoryStream([1, 2, 3, 4])),
            UploadBehavior.DeleteLocalAfterUpload,
            _ => { deleted = true; return Task.FromResult(true); },
            verifySizeBeforeDelete: true);

        Assert.Empty(fakeClient.UploadedFiles);
        Assert.True(deleted);
        Assert.Equal(1, summary.LocalDeletedCount);
        Assert.Equal(1, summary.SkippedAlreadySyncedCount);
        Assert.Equal(MediaLocationState.RemoteOnly, item.LocationState);
    }

    [Fact]
    public async Task UploadItems_ContinuesBatchWhenSingleStreamThrows()
    {
        var fakeClient = new FakeRemoteClient { ReportedVerifySize = 4 };
        var bad = MakeLocalItem("Camera", "missing.jpg", size: 4);
        var good = MakeLocalItem("Camera", "ok.jpg", size: 4);

        var summary = await _sut.UploadItemsAsync(
            fakeClient,
            [bad, good],
            i => i.FileName == "missing.jpg"
                ? Task.FromException<Stream>(new FileNotFoundException("gone"))
                : Task.FromResult<Stream>(new MemoryStream([1, 2, 3, 4])),
            UploadBehavior.KeepLocal);

        Assert.Equal(1, summary.FailedCount);
        Assert.Equal(1, summary.UploadedCount);
        Assert.Single(fakeClient.UploadedFiles);
    }

    [Fact]
    public async Task UploadFolder_SkipsAlreadySyncedItemsWhenKeepingLocal()
    {
        var fakeClient = new FakeRemoteClient();
        var folder = new MediaFolder
        {
            Name = "Camera",
            Items =
            [
                MakeLocalItem("Camera", "already.jpg", 4, MediaLocationState.BothLocalAndRemote),
                MakeLocalItem("Camera", "new.jpg", 4, MediaLocationState.LocalOnly),
                new MediaItem
                {
                    Id = "remote:only",
                    DirectoryName = "Camera",
                    FileName = "remote.jpg",
                    LocationState = MediaLocationState.RemoteOnly
                }
            ]
        };

        var summary = await _sut.UploadFolderAsync(
            fakeClient,
            folder,
            _ => Task.FromResult<Stream>(new MemoryStream([1, 2, 3, 4])),
            UploadBehavior.KeepLocal);

        Assert.Equal(2, summary.TotalCandidates);
        Assert.Equal(1, summary.UploadedCount);
        Assert.Equal(1, summary.SkippedAlreadySyncedCount);
        Assert.Equal(0, summary.FailedCount);
        Assert.Single(fakeClient.UploadedFiles);
    }

    private sealed class FakeRemoteClient : IRemoteStorageClient
    {
        public ServerConfig Config { get; } = new();
        public List<string> UploadedFiles { get; } = new();
        public long? ReportedVerifySize { get; set; }

        public Task<(bool Success, string Message)> TestConnectionAsync(CancellationToken ct = default) =>
            Task.FromResult((true, "OK"));

        public Task<IReadOnlyList<RemoteDirectoryInfo>> ListDirectoriesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RemoteDirectoryInfo>>([]);

        public Task<IReadOnlyList<RemoteDirectoryInfo>> ListDirectoriesAtPathAsync(string remotePath, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RemoteDirectoryInfo>>([]);

        public Task CreateDirectoryAtPathAsync(string remotePath, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<RemoteFileInfo>> ListFilesAsync(string directoryName, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RemoteFileInfo>>([]);

        public Task<Dictionary<string, List<RemoteFileInfo>>> ListAllMediaByDirectoryAsync(CancellationToken ct = default) =>
            Task.FromResult(new Dictionary<string, List<RemoteFileInfo>>());

        public Task<UploadResult> UploadFileAsync(
            Stream localStream,
            string directoryName,
            string fileName,
            long expectedLength,
            IProgress<TransferProgress>? progress = null,
            CancellationToken ct = default)
        {
            using var ms = new MemoryStream();
            localStream.CopyTo(ms);
            var remotePath = MediaFileHelper.CombineRemotePath("/iGallery", directoryName, fileName);
            UploadedFiles.Add(remotePath);
            var actualSize = ReportedVerifySize ?? ms.Length;
            return Task.FromResult(new UploadResult
            {
                Success = true,
                RemotePath = remotePath,
                UploadedBytes = actualSize,
                Verified = actualSize == expectedLength
            });
        }

        public Task DownloadFileAsync(string remotePath, Stream destination, IProgress<TransferProgress>? progress = null, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task<byte[]> DownloadBytesAsync(string remotePath, CancellationToken ct = default) =>
            Task.FromResult(Array.Empty<byte>());

        public Task DeleteFileAsync(string remotePath, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task<(bool Exists, long Size)> VerifyFileAsync(string remotePath, CancellationToken ct = default) =>
            Task.FromResult((true, ReportedVerifySize ?? 4L));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
