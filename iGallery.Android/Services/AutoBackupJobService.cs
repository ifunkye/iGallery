using Android.App;
using Android.App.Job;
using iGallery.Core.Models;
using iGallery.Core.Services;

namespace iGallery.Android.Services;

[Service(Permission = "android.permission.BIND_JOB_SERVICE", Exported = true)]
public sealed class AutoBackupJobService : JobService
{
    private CancellationTokenSource? _cts;
    private volatile bool _stopped;

    public override bool OnStartJob(JobParameters? @params)
    {
        _stopped = false;
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        _ = Task.Run(async () =>
        {
            var needsReschedule = false;
            try
            {
                await ExecuteAutoBackupAsync(token).ConfigureAwait(false);
            }
            catch (System.OperationCanceledException)
            {
                needsReschedule = _stopped;
            }
            catch
            {
                needsReschedule = true;
            }
            finally
            {
                if (!_stopped)
                    JobFinished(@params, needsReschedule);
            }
        });

        return true;
    }

    public override bool OnStopJob(JobParameters? @params)
    {
        _stopped = true;
        try { _cts?.Cancel(); } catch { }
        return true;
    }

    public override void OnDestroy()
    {
        try { _cts?.Cancel(); } catch { }
        _cts?.Dispose();
        _cts = null;
        base.OnDestroy();
    }

    private async Task ExecuteAutoBackupAsync(CancellationToken ct)
    {
        var state = GalleryAppState.Get(this);
        var settings = state.GetSettingsSnapshot();

        if (!settings.AutoBackupEnabled || !settings.Server.IsConfigured || settings.AutoBackupFolders.Count == 0)
            return;

        if (settings.WifiOnlyUpload && !NetworkHelper.IsWifiConnected(this))
            return;

        if (BackgroundBackupManager.Instance.IsRunning)
            return;

        var localItems = await state.LocalMedia.QueryAllLocalMediaAsync(ct).ConfigureAwait(false);
        await using var client = RemoteStorageClientFactory.Create(settings.Server, () => NetworkHelper.IsWifiConnected(this));

        var remoteMap = await client.ListAllMediaByDirectoryAsync(ct).ConfigureAwait(false);
        var remoteFiles = remoteMap.Values.SelectMany(v => v).ToList();

        var folderRules = GalleryCatalogService.NormalizeRuleSet(settings.AutoBackupFolders);
        var mergedSettings = settings.Clone();
        mergedSettings.SourceFilter = MediaSourceFilter.LocalAndRemote;

        var mergedItems = state.CatalogService.BuildMergedSnapshot(localItems, remoteFiles, mergedSettings);
        var pendingItems = mergedItems
            .Where(i => i.LocationState == MediaLocationState.LocalOnly &&
                        GalleryCatalogService.MatchesPathOrAncestor(
                            MediaFileHelper.NormalizeHierarchicalPath(i.RelativeDirectoryPath, i.DirectoryName),
                            folderRules))
            .ToList();

        if (pendingItems.Count == 0)
            return;

        var summary = await state.BackupService.UploadItemsAsync(
            client,
            pendingItems,
            item => Task.FromResult(state.LocalMedia.OpenReadStream(item)),
            UploadBehavior.KeepLocal,
            null,
            settings.VerifyUploadBeforeLocalDelete,
            null,
            ct).ConfigureAwait(false);

        var uploadedInfos = pendingItems
            .Where(i => !string.IsNullOrWhiteSpace(i.RemotePath) && i.HasRemoteCopy)
            .Select(i => new RemoteFileInfo
            {
                DirectoryName = i.DirectoryName,
                FileName = i.FileName,
                RemotePath = i.RemotePath!,
                SizeBytes = i.SizeBytes,
                LastModifiedUtc = i.DateTakenUtc,
                MediaType = i.MediaType
            })
            .ToList();
        if (uploadedInfos.Count > 0)
            state.UpsertRemoteFiles(uploadedInfos);

        if (summary.UploadedCount > 0 || summary.FailedCount > 0)
            BackupForegroundService.PostSummaryNotification(this, summary);
    }
}
