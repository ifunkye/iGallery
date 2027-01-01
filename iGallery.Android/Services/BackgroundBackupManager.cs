using System.Collections.Concurrent;
using Android.Content;
using Android.OS;
using AndroidX.Core.Content;
using iGallery.Core.Models;

namespace iGallery.Android.Services;

public sealed class BackgroundUploadJob
{
    public List<MediaItem> Items { get; init; } = new();
    public UploadBehavior Behavior { get; init; }
    public string? FolderName { get; init; }
}

public sealed class BackgroundBackupManager
{
    public static BackgroundBackupManager Instance { get; } = new();

    private readonly object _stateLock = new();
    private readonly ConcurrentQueue<BackgroundUploadJob> _queue = new();
    private readonly HashSet<string> _activeFolders = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _activeItemKeys = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _activeCts;
    private bool _serviceLoopActive;

    public bool IsRunning { get; private set; }
    public int ActiveSetVersion { get; private set; }
    public string CurrentFolderName { get; private set; } = string.Empty;
    public string CurrentFileName { get; private set; } = string.Empty;
    public int CurrentIndex { get; private set; }
    public int TotalItems { get; private set; }
    public int CurrentPercent { get; private set; }
    public string StatusText { get; private set; } = string.Empty;
    public BackupSummary? LastSummary { get; private set; }
    public List<MediaItem> PendingDeleteItems { get; private set; } = new();

    public event Action? StateChanged;
    public event Action? ProgressChanged;
    public event Action<BackupSummary>? Completed;

    private BackgroundBackupManager() { }

    public bool IsFolderUploading(string folderName)
    {
        lock (_stateLock)
        {
            return IsRunning && _activeFolders.Contains(folderName);
        }
    }

    public bool IsItemUploading(string itemKey)
    {
        lock (_stateLock)
        {
            return IsRunning && _activeItemKeys.Contains(itemKey);
        }
    }

    public void EnqueueUpload(Context context, IReadOnlyList<MediaItem> items, UploadBehavior behavior, string? folderName = null)
    {
        List<MediaItem> candidates;
        lock (_stateLock)
        {
            // Deduplicate against already queued/active items so double-enqueue never inflates TotalItems.
            candidates = items
                .Where(i => i.HasLocalCopy && !_activeItemKeys.Contains(i.Key))
                .GroupBy(i => i.Key, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First().Clone())
                .ToList();

            if (candidates.Count == 0)
                return;

            foreach (var item in candidates)
            {
                _activeFolders.Add(item.DirectoryName);
                _activeItemKeys.Add(item.Key);
            }
            if (!string.IsNullOrWhiteSpace(folderName))
                _activeFolders.Add(folderName);

            TotalItems += candidates.Count;
            IsRunning = true;
            ActiveSetVersion++;
            if (string.IsNullOrWhiteSpace(StatusText))
                StatusText = $"Starte Hintergrund-Sicherung ({TotalItems})…";

            _queue.Enqueue(new BackgroundUploadJob
            {
                Items = candidates,
                Behavior = behavior,
                FolderName = folderName
            });
        }

        NotifyStateChanged();

        var appCtx = context.ApplicationContext!;
        var intent = new Intent(appCtx, typeof(BackupForegroundService));
        if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
            ContextCompat.StartForegroundService(appCtx, intent);
        else
            appCtx.StartService(intent);
    }

    public bool TryDequeue(out BackgroundUploadJob? job) => _queue.TryDequeue(out job);

    public bool TryBeginServiceLoop(out CancellationToken ct)
    {
        lock (_stateLock)
        {
            if (_serviceLoopActive)
            {
                ct = CancellationToken.None;
                return false;
            }
            _activeCts?.Dispose();
            _activeCts = new CancellationTokenSource();
            _serviceLoopActive = true;
            IsRunning = true;
            ct = _activeCts.Token;
            return true;
        }
    }

    /// <summary>
    /// Atomically finishes the service loop only if no new jobs raced into the queue.
    /// Returns true if the run completed and the service should stop.
    /// </summary>
    public bool TryFinishServiceLoopIfEmpty(BackupSummary summary)
    {
        lock (_stateLock)
        {
            if (!_queue.IsEmpty && _activeCts is { IsCancellationRequested: false })
                return false;

            _serviceLoopActive = false;
            IsRunning = false;
            CurrentFolderName = string.Empty;
            CurrentFileName = string.Empty;
            CurrentIndex = 0;
            TotalItems = 0;
            CurrentPercent = 0;
            StatusText = string.Empty;
            _activeFolders.Clear();
            _activeItemKeys.Clear();
            ActiveSetVersion++;
            LastSummary = summary;
            if (summary.PendingLocalDeleteItems.Count > 0)
                PendingDeleteItems.AddRange(summary.PendingLocalDeleteItems);
        }

        NotifyStateChanged();
        Completed?.Invoke(summary);
        return true;
    }

    public void CancelAll()
    {
        lock (_stateLock)
        {
            while (_queue.TryDequeue(out _)) { }
            _activeCts?.Cancel();
            StatusText = "Sicherung wird abgebrochen…";
        }
        NotifyStateChanged();
    }

    public void ReportProgress(string folderName, int indexInJob, int completedBefore, int totalOverall, string fileName, int percent, string message)
    {
        lock (_stateLock)
        {
            CurrentFolderName = folderName;
            CurrentFileName = fileName;
            CurrentIndex = completedBefore + indexInJob;
            TotalItems = Math.Max(TotalItems, totalOverall);
            CurrentPercent = percent;
            StatusText = message;
        }
        ProgressChanged?.Invoke();
    }

    public void MarkItemFinished(MediaItem item) => MarkItemsFinished([item]);

    public void MarkItemsFinished(IEnumerable<MediaItem> items)
    {
        var changed = false;
        lock (_stateLock)
        {
            foreach (var item in items)
            {
                if (_activeItemKeys.Remove(item.Key))
                    changed = true;
            }
            if (changed)
                ActiveSetVersion++;
        }
        if (changed)
            NotifyStateChanged();
    }

    public void FinishJobFolderIfIdle(string? folderName)
    {
        if (string.IsNullOrWhiteSpace(folderName)) return;
        bool changed = false;
        lock (_stateLock)
        {
            var prefix = folderName.ToLowerInvariant() + "/";
            if (!_activeItemKeys.Any(k => k.StartsWith(prefix, StringComparison.Ordinal)))
            {
                changed = _activeFolders.Remove(folderName);
                if (changed)
                    ActiveSetVersion++;
            }
        }
        if (changed)
            NotifyStateChanged();
    }

    public List<MediaItem> ConsumePendingDeleteItems()
    {
        lock (_stateLock)
        {
            var copy = new List<MediaItem>(PendingDeleteItems);
            PendingDeleteItems.Clear();
            return copy;
        }
    }

    private void NotifyStateChanged()
    {
        StateChanged?.Invoke();
    }
}
