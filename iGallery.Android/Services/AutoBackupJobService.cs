using Android.App;
using Android.App.Job;
using iGallery.Core.Models;
using iGallery.Core.Services;

namespace iGallery.Android.Services;

[Service(Permission = "android.permission.BIND_JOB_SERVICE", Exported = true)]
public sealed class AutoBackupJobService : JobService
{
    private CancellationTokenSource? _cts;

    public override bool OnStartJob(JobParameters? @params)
    {
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await ExecuteAutoBackupAsync(token).ConfigureAwait(false);
            }
            finally
            {
                JobFinished(@params, false);
            }
        }, token);

        return true;
    }

    public override bool OnStopJob(JobParameters? @params)
    {
        _cts?.Cancel();
        return true;
    }

    private async Task ExecuteAutoBackupAsync(CancellationToken ct)
    {
        var store = new SecureSettingsStore(this);
        var settings = store.Load();

        if (!settings.AutoBackupEnabled || !settings.Server.IsConfigured || settings.AutoBackupFolders.Count == 0)
            return;

        if (settings.WifiOnlyUpload && !NetworkHelper.IsWifiConnected(this))
            return;

        if (BackgroundBackupManager.Instance.IsRunning)
            return;

        var localRepo = new LocalMediaRepository(this);
        var catalog = new GalleryCatalogService();
        var backupService = new BackupSyncService();

        var localItems = await localRepo.QueryAllLocalMediaAsync(ct).ConfigureAwait(false);
        await using var client = RemoteStorageClientFactory.Create(settings.Server, () => NetworkHelper.IsWifiConnected(this));

        var remoteMap = await client.ListAllMediaByDirectoryAsync(ct).ConfigureAwait(false);
        var remoteFiles = remoteMap.Values.SelectMany(v => v).ToList();

        var folderSet = new HashSet<string>(settings.AutoBackupFolders, StringComparer.OrdinalIgnoreCase);
        var mergedSettings = settings.Clone();
        mergedSettings.SourceFilter = MediaSourceFilter.LocalAndRemote;

        var folders = catalog.BuildCatalog(localItems, remoteFiles, mergedSettings, applyFolderFilters: false);
        var pendingItems = folders
            .Where(f => folderSet.Contains(f.Name))
            .SelectMany(f => f.Items)
            .Where(i => i.LocationState == MediaLocationState.LocalOnly)
            .ToList();

        if (pendingItems.Count == 0)
            return;

        // Background auto-backup always keeps local copies safely unless user triggers explicit delete.
        var summary = await backupService.UploadItemsAsync(
            client,
            pendingItems,
            item => Task.FromResult(localRepo.OpenReadStream(item)),
            UploadBehavior.KeepLocal,
            null,
            settings.VerifyUploadBeforeLocalDelete,
            null,
            ct).ConfigureAwait(false);

        if (summary.UploadedCount > 0 || summary.FailedCount > 0)
        {
            BackupForegroundService.PostSummaryNotification(this, summary);
        }
    }
}
