using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using AndroidX.Core.App;
using iGallery.Android.Activities;
using iGallery.Core.Models;
using iGallery.Core.Services;

namespace iGallery.Android.Services;

[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeDataSync)]
public sealed class BackupForegroundService : Service
{
    public const string ChannelId = "igallery_backup_channel_v2";
    public const string ActionCancelUpload = "com.igallery.app.ACTION_CANCEL_UPLOAD";
    private const int NotificationId = 4101;
    private const int SummaryNotificationId = 4102;

    private bool _isProcessing;
    private DateTime _lastNotifyUtc = DateTime.MinValue;
    private int _lastNotifyIndex = -1;

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        EnsureNotificationChannel(this);

        if (intent?.Action == ActionCancelUpload)
        {
            BackgroundBackupManager.Instance.CancelAll();
            StopForeground(StopForegroundFlags.Remove);
            StopSelf();
            return StartCommandResult.NotSticky;
        }

        var initialNotification = BuildProgressNotification("iGallery Sicherung", "Vorbereitung…", 0, true);
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Q)
            StartForeground(NotificationId, initialNotification, ForegroundService.TypeDataSync);
        else
            StartForeground(NotificationId, initialNotification);

        if (!_isProcessing)
        {
            _isProcessing = true;
            _ = ProcessQueueAsync();
        }

        return StartCommandResult.NotSticky;
    }

    private async Task ProcessQueueAsync()
    {
        var manager = BackgroundBackupManager.Instance;
        var state = GalleryAppState.Get(this);
        var ct = manager.BeginRun();
        var combinedSummary = new BackupSummary();
        var processedSoFar = 0;

        try
        {
            await using var client = RemoteStorageClientFactory.Create(state.Settings.Server);

            while (!ct.IsCancellationRequested && manager.TryDequeue(out var job) && job is not null)
            {
                var folderName = job.FolderName ?? job.Items.FirstOrDefault()?.DirectoryName ?? string.Empty;
                combinedSummary.TotalCandidates += job.Items.Count;

                var progress = new Progress<BackupProgress>(p =>
                {
                    var overallTotal = Math.Max(combinedSummary.TotalCandidates, manager.TotalItems);
                    var currentIdx = processedSoFar + p.CurrentIndex;
                    var msg = $"Sichere ({currentIdx}/{overallTotal}): {p.CurrentFileName} · {p.CurrentFilePercent}%";
                    manager.ReportProgress(folderName, p.CurrentIndex, processedSoFar, overallTotal, p.CurrentFileName, p.CurrentFilePercent, msg);

                    var now = DateTime.UtcNow;
                    if (currentIdx != _lastNotifyIndex || (now - _lastNotifyUtc).TotalMilliseconds >= 400 || p.CurrentFilePercent >= 100)
                    {
                        _lastNotifyIndex = currentIdx;
                        _lastNotifyUtc = now;
                        UpdateProgressNotification($"iGallery Sicherung ({currentIdx}/{overallTotal})", msg, p.CurrentFilePercent, false);
                    }
                });

                var jobSummary = await state.BackupService.UploadItemsAsync(
                    client,
                    job.Items,
                    item => Task.FromResult(state.LocalMedia.OpenReadStream(item)),
                    job.Behavior,
                    item => state.LocalMedia.TryDeleteLocalDirectAsync(item),
                    state.Settings.VerifyUploadBeforeLocalDelete,
                    progress,
                    ct).ConfigureAwait(false);

                processedSoFar += job.Items.Count;
                combinedSummary.UploadedCount += jobSummary.UploadedCount;
                combinedSummary.SkippedAlreadySyncedCount += jobSummary.SkippedAlreadySyncedCount;
                combinedSummary.LocalDeletedCount += jobSummary.LocalDeletedCount;
                combinedSummary.FailedCount += jobSummary.FailedCount;
                combinedSummary.PendingLocalDeleteItems.AddRange(jobSummary.PendingLocalDeleteItems);
                combinedSummary.Errors.AddRange(jobSummary.Errors);

                var uploadedInfos = new List<RemoteFileInfo>(job.Items.Count);
                foreach (var item in job.Items)
                {
                    if (!string.IsNullOrWhiteSpace(item.RemotePath))
                    {
                        uploadedInfos.Add(new RemoteFileInfo
                        {
                            DirectoryName = item.DirectoryName,
                            FileName = item.FileName,
                            RemotePath = item.RemotePath!,
                            SizeBytes = item.SizeBytes,
                            LastModifiedUtc = item.DateTakenUtc,
                            MediaType = item.MediaType
                        });
                    }
                }
                if (uploadedInfos.Count > 0)
                    state.UpsertRemoteFiles(uploadedInfos);
                manager.MarkItemsFinished(job.Items);

                var directlyDeleted = job.Items
                    .Where(i => i.LocationState == MediaLocationState.RemoteOnly)
                    .ToList();
                if (directlyDeleted.Count > 0)
                    state.MarkLocalDeleted(directlyDeleted);

                manager.FinishJobFolderIfIdle(folderName);
            }
        }
        catch (System.OperationCanceledException)
        {
            combinedSummary.Errors.Add("Upload abgebrochen.");
        }
        catch (Exception ex)
        {
            combinedSummary.FailedCount++;
            combinedSummary.Errors.Add(ex.Message);
        }
        finally
        {
            _isProcessing = false;
            manager.CompleteRun(combinedSummary);
            PostSummaryNotification(this, combinedSummary);
            StopForeground(StopForegroundFlags.Remove);
            StopSelf();
        }
    }

    public static void EnsureNotificationChannel(Context context)
    {
        if (Build.VERSION.SdkInt < BuildVersionCodes.O) return;
        var nm = context.GetSystemService(Context.NotificationService) as NotificationManager;
        if (nm is null) return;

        var existing = nm.GetNotificationChannel(ChannelId);
        if (existing is not null) return;

        var channel = new NotificationChannel(ChannelId, "iGallery Hintergrund-Sicherung", NotificationImportance.Default)
        {
            Description = "Zeigt den Fortschritt von automatischen und manuellen Server-Sicherungen mit Stopp-Schaltfläche an."
        };
        channel.SetSound(null, null);
        channel.EnableVibration(false);
        nm.CreateNotificationChannel(channel);
    }

    private Notification BuildProgressNotification(string title, string text, int percent, bool indeterminate)
    {
        var openIntent = new Intent(this, typeof(MainActivity));
        var pendingIntent = PendingIntent.GetActivity(
            this, 0, openIntent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);

        var cancelIntent = new Intent(this, typeof(BackupForegroundService));
        cancelIntent.SetAction(ActionCancelUpload);
        var cancelPendingIntent = PendingIntent.GetService(
            this, 2, cancelIntent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);

        return new NotificationCompat.Builder(this, ChannelId)!
            .SetContentTitle(title)!
            .SetContentText(text)!
            .SetSmallIcon(Resource.Drawable.ic_cloud_upload)!
            .SetOngoing(true)!
            .SetSilent(true)!
            .SetOnlyAlertOnce(true)!
            .SetForegroundServiceBehavior(NotificationCompat.ForegroundServiceImmediate)!
            .SetContentIntent(pendingIntent)!
            .AddAction(Resource.Drawable.ic_delete, "Stopp", cancelPendingIntent)!
            .SetProgress(100, Math.Clamp(percent, 0, 100), indeterminate)!
            .Build()!;
    }

    private void UpdateProgressNotification(string title, string text, int percent, bool indeterminate)
    {
        var nm = GetSystemService(Context.NotificationService) as NotificationManager;
        nm?.Notify(NotificationId, BuildProgressNotification(title, text, percent, indeterminate));
    }

    public static void PostSummaryNotification(Context context, BackupSummary summary)
    {
        if (summary.UploadedCount == 0 && summary.FailedCount == 0)
            return;

        EnsureNotificationChannel(context);
        var nm = context.GetSystemService(Context.NotificationService) as NotificationManager;
        if (nm is null) return;

        var title = summary.HasErrors ? "iGallery Sicherung mit Hinweisen" : "iGallery Sicherung abgeschlossen";
        var text = $"Hochgeladen: {summary.UploadedCount} · Übersprungen: {summary.SkippedAlreadySyncedCount}";
        if (summary.LocalDeletedCount > 0)
            text += $" · Lokal gelöscht: {summary.LocalDeletedCount}";
        if (summary.FailedCount > 0)
            text += $" · Fehler: {summary.FailedCount}";

        var openIntent = new Intent(context, typeof(MainActivity));
        var pendingIntent = PendingIntent.GetActivity(
            context, 1, openIntent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);

        var notification = new NotificationCompat.Builder(context, ChannelId)!
            .SetContentTitle(title)!
            .SetContentText(text)!
            .SetSmallIcon(summary.HasErrors ? Resource.Drawable.ic_cloud_upload : Resource.Drawable.ic_cloud_done)!
            .SetAutoCancel(true)!
            .SetContentIntent(pendingIntent)!
            .Build()!;

        nm.Notify(SummaryNotificationId, notification);
    }
}
