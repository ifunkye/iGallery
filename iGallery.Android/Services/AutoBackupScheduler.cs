using Android.App.Job;
using Android.Content;
using iGallery.Core.Models;

namespace iGallery.Android.Services;

public static class AutoBackupScheduler
{
    public const int JobId = 9401;

    public static void ScheduleOrCancel(Context context, AppSettings settings)
    {
        var scheduler = context.GetSystemService(Context.JobSchedulerService) as JobScheduler;
        if (scheduler is null) return;

        if (!settings.AutoBackupEnabled || !settings.Server.IsConfigured || settings.AutoBackupFolders.Count == 0)
        {
            scheduler.Cancel(JobId);
            return;
        }

        var intervalMs = Math.Max(15, settings.AutoBackupIntervalMinutes) * 60L * 1000L;
        var networkType = settings.WifiOnlyUpload ? NetworkType.Unmetered : NetworkType.Any;

        // Avoid resetting the periodic countdown if an identical job is already scheduled.
        var existing = scheduler.GetPendingJob(JobId);
        if (existing is not null &&
            existing.IntervalMillis == intervalMs &&
            existing.NetworkType == networkType)
        {
            return;
        }

        var component = new ComponentName(context, Java.Lang.Class.FromType(typeof(AutoBackupJobService)));
        var jobInfo = new JobInfo.Builder(JobId, component)!
            .SetPeriodic(intervalMs)!
            .SetRequiredNetworkType(networkType)!
            .SetRequiresBatteryNotLow(true)!
            .SetPersisted(true)!
            .Build()!;

        scheduler.Schedule(jobInfo);
    }
}
