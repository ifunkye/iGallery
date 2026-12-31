using iGallery.Core.Models;

namespace iGallery.Core.Services;

public sealed class BackupSyncService
{
    public async Task<UploadResult> UploadItemAsync(
        IRemoteStorageClient client,
        MediaItem item,
        Func<MediaItem, Task<Stream>> openLocalStream,
        UploadBehavior behavior,
        Func<MediaItem, Task<bool>>? deleteLocalCallback = null,
        bool verifySizeBeforeDelete = true,
        IProgress<TransferProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!item.HasLocalCopy)
        {
            return new UploadResult
            {
                Success = false,
                ErrorMessage = $"'{item.FileName}' besitzt keine lokale Kopie."
            };
        }

        UploadResult uploadResult;
        await using (var stream = await openLocalStream(item).ConfigureAwait(false))
        {
            var expectedLength = item.SizeBytes > 0
                ? item.SizeBytes
                : (stream.CanSeek ? stream.Length : 0L);

            uploadResult = await client.UploadFileAsync(
                stream,
                item.DirectoryName,
                item.FileName,
                expectedLength,
                progress,
                ct).ConfigureAwait(false);
        }

        if (!uploadResult.Success)
            return uploadResult;

        if (behavior == UploadBehavior.DeleteLocalAfterUpload)
        {
            var isVerified = uploadResult.Verified;
            if (verifySizeBeforeDelete && !isVerified)
            {
                var (exists, remoteSize) = await client.VerifyFileAsync(uploadResult.RemotePath, ct).ConfigureAwait(false);
                isVerified = exists && (item.SizeBytes <= 0 || remoteSize == item.SizeBytes);
                uploadResult.Verified = isVerified;
            }

            if (verifySizeBeforeDelete && !isVerified)
            {
                uploadResult.ErrorMessage = "Remote-Verifizierung fehlgeschlagen – lokale Datei wurde sicherheitshalber nicht gelöscht.";
                return uploadResult;
            }

            if (deleteLocalCallback is not null)
            {
                uploadResult.LocalDeleted = await deleteLocalCallback(item).ConfigureAwait(false);
            }
        }

        return uploadResult;
    }

    public async Task<BackupSummary> UploadItemsAsync(
        IRemoteStorageClient client,
        IReadOnlyList<MediaItem> items,
        Func<MediaItem, Task<Stream>> openLocalStream,
        UploadBehavior behavior,
        Func<MediaItem, Task<bool>>? deleteLocalCallback = null,
        bool verifySizeBeforeDelete = true,
        IProgress<BackupProgress>? progress = null,
        CancellationToken ct = default)
    {
        var summary = new BackupSummary();
        var candidates = items.Where(i => i.HasLocalCopy).ToList();
        summary.TotalCandidates = candidates.Count;

        for (var idx = 0; idx < candidates.Count; idx++)
        {
            ct.ThrowIfCancellationRequested();
            var item = candidates[idx];

            // Skip items that are already synced when keeping local copies.
            if (item.LocationState == MediaLocationState.BothLocalAndRemote && behavior == UploadBehavior.KeepLocal)
            {
                summary.SkippedAlreadySyncedCount++;
                progress?.Report(new BackupProgress
                {
                    CurrentIndex = idx + 1,
                    TotalItems = candidates.Count,
                    CurrentFileName = item.FileName,
                    CurrentFilePercent = 100,
                    StatusMessage = $"Bereits gesichert: {item.FileName}"
                });
                continue;
            }

            var fileProgress = new Progress<TransferProgress>(tp =>
            {
                progress?.Report(new BackupProgress
                {
                    CurrentIndex = idx + 1,
                    TotalItems = candidates.Count,
                    CurrentFileName = item.FileName,
                    CurrentFilePercent = tp.Percent,
                    StatusMessage = $"Lade hoch ({idx + 1}/{candidates.Count}): {item.FileName}"
                });
            });

            var result = await UploadItemAsync(
                client,
                item,
                openLocalStream,
                behavior,
                deleteLocalCallback,
                verifySizeBeforeDelete,
                fileProgress,
                ct).ConfigureAwait(false);

            if (!result.Success)
            {
                summary.FailedCount++;
                summary.Errors.Add($"{item.FileName}: {result.ErrorMessage ?? "Unbekannter Fehler"}");
                continue;
            }

            summary.UploadedCount++;
            item.RemotePath = result.RemotePath;

            if (behavior == UploadBehavior.DeleteLocalAfterUpload)
            {
                if (result.LocalDeleted)
                {
                    summary.LocalDeletedCount++;
                    item.LocationState = MediaLocationState.RemoteOnly;
                }
                else if (!verifySizeBeforeDelete || result.Verified)
                {
                    // On Android 11+ MediaStore deletion can be batched via a single user confirmation prompt.
                    summary.PendingLocalDeleteItems.Add(item);
                    item.LocationState = MediaLocationState.BothLocalAndRemote;
                }
                else
                {
                    summary.Errors.Add($"{item.FileName}: {result.ErrorMessage}");
                }
            }
            else
            {
                item.LocationState = MediaLocationState.BothLocalAndRemote;
            }
        }

        return summary;
    }

    public Task<BackupSummary> UploadFolderAsync(
        IRemoteStorageClient client,
        MediaFolder folder,
        Func<MediaItem, Task<Stream>> openLocalStream,
        UploadBehavior behavior,
        Func<MediaItem, Task<bool>>? deleteLocalCallback = null,
        bool verifySizeBeforeDelete = true,
        IProgress<BackupProgress>? progress = null,
        CancellationToken ct = default)
    {
        return UploadItemsAsync(
            client,
            folder.Items,
            openLocalStream,
            behavior,
            deleteLocalCallback,
            verifySizeBeforeDelete,
            progress,
            ct);
    }
}
