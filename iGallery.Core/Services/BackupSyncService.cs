using iGallery.Core.Models;

namespace iGallery.Core.Services;

public sealed class BackupSyncService
{
    private sealed class DirectProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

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

        var targetDir = MediaFileHelper.NormalizeHierarchicalPath(item.RelativeDirectoryPath, item.DirectoryName);
        UploadResult uploadResult;
        long expectedLength = item.SizeBytes;

        await using (var stream = await openLocalStream(item).ConfigureAwait(false))
        {
            if (stream.CanSeek && stream.Length > 0)
                expectedLength = stream.Length;

            uploadResult = await client.UploadFileAsync(
                stream,
                targetDir,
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
                isVerified = exists && expectedLength > 0 && remoteSize == expectedLength;
                uploadResult.Verified = isVerified;
            }

            if (verifySizeBeforeDelete && !isVerified)
            {
                uploadResult.Success = false;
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
            var currentIdx = idx + 1;

            try
            {
                // Skip items that are already synced when keeping local copies.
                if (item.LocationState == MediaLocationState.BothLocalAndRemote && behavior == UploadBehavior.KeepLocal)
                {
                    summary.SkippedAlreadySyncedCount++;
                    progress?.Report(new BackupProgress
                    {
                        CurrentIndex = currentIdx,
                        TotalItems = candidates.Count,
                        CurrentFileName = item.FileName,
                        CurrentFilePercent = 100,
                        StatusMessage = $"Bereits gesichert: {item.FileName}"
                    });
                    continue;
                }

                // In DeleteLocalAfterUpload mode, verify existing remote copy before re-uploading.
                if (item.LocationState == MediaLocationState.BothLocalAndRemote &&
                    behavior == UploadBehavior.DeleteLocalAfterUpload &&
                    !string.IsNullOrWhiteSpace(item.RemotePath))
                {
                    var (exists, remoteSize) = await client.VerifyFileAsync(item.RemotePath, ct).ConfigureAwait(false);
                    var alreadyIntact = exists && (!verifySizeBeforeDelete || (item.SizeBytes > 0 && remoteSize == item.SizeBytes));
                    if (alreadyIntact)
                    {
                        progress?.Report(new BackupProgress
                        {
                            CurrentIndex = currentIdx,
                            TotalItems = candidates.Count,
                            CurrentFileName = item.FileName,
                            CurrentFilePercent = 100,
                            StatusMessage = $"Verifiziert ({currentIdx}/{candidates.Count}): {item.FileName}"
                        });

                        var deleted = deleteLocalCallback is not null && await deleteLocalCallback(item).ConfigureAwait(false);
                        summary.SkippedAlreadySyncedCount++;
                        if (deleted)
                        {
                            summary.LocalDeletedCount++;
                            item.LocationState = MediaLocationState.RemoteOnly;
                        }
                        else
                        {
                            summary.PendingLocalDeleteItems.Add(item);
                        }
                        continue;
                    }
                }

                var fileProgress = progress is null
                    ? null
                    : new DirectProgress<TransferProgress>(tp =>
                    {
                        progress.Report(new BackupProgress
                        {
                            CurrentIndex = currentIdx,
                            TotalItems = candidates.Count,
                            CurrentFileName = item.FileName,
                            CurrentFilePercent = tp.Percent,
                            StatusMessage = $"Lade hoch ({currentIdx}/{candidates.Count}): {item.FileName}"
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
                        summary.PendingLocalDeleteItems.Add(item);
                        item.LocationState = MediaLocationState.BothLocalAndRemote;
                    }
                    else
                    {
                        summary.FailedCount++;
                        summary.Errors.Add($"{item.FileName}: {result.ErrorMessage ?? "Verifizierung fehlgeschlagen"}");
                    }
                }
                else
                {
                    item.LocationState = MediaLocationState.BothLocalAndRemote;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                summary.FailedCount++;
                summary.Errors.Add($"{item.FileName}: {ex.Message}");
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
