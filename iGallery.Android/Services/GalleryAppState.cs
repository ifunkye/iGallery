using Android.Content;
using iGallery.Core.Models;
using iGallery.Core.Services;

namespace iGallery.Android.Services;

public sealed class GalleryAppState
{
    private static readonly object InitLock = new();
    private static GalleryAppState? _instance;

    public SecureSettingsStore SettingsStore { get; }
    public LocalMediaRepository LocalMedia { get; }
    public ThumbnailCacheService Thumbnails { get; }
    public LocalAiAnalyzerService AiAnalyzer { get; }
    public CastManager Cast { get; }
    public GalleryCatalogService CatalogService { get; } = new();
    public BackupSyncService BackupService { get; } = new();

    public AppSettings Settings { get; set; }
    public IReadOnlyList<MediaItem> LocalItems => GetLocalItemsSnapshot();
    public IReadOnlyList<RemoteFileInfo> RemoteFiles => GetRemoteFilesSnapshot();
    public IReadOnlyList<MediaFolder> Folders => GetFoldersSnapshot();
    public string? LastRemoteWarning { get; private set; }
    public bool IsPrivateMode { get; set; }
    public bool IsFavoritesOnly { get; set; }
    public bool HasLoadedCatalogOnce { get; private set; }
    public DateTime LastRemoteRefreshUtc { get; private set; } = DateTime.MinValue;

    private readonly object _dataLock = new();
    private readonly object _snapshotLock = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly Task _remoteCacheLoadTask;

    private List<MediaItem> _localItems = new();
    private List<RemoteFileInfo> _remoteFiles = new();
    private List<MediaFolder> _folders = new();
    private List<MediaItem> _mergedSnapshot = new();
    private bool _snapshotDirty = true;
    private volatile bool _foldersDirty;

    public bool NeedsFolderRebuild => _foldersDirty;

    private GalleryAppState(Context context)
    {
        var appCtx = context.ApplicationContext!;
        RemoteStorageClientFactory.IsWifiConnectedProvider = () => NetworkHelper.IsWifiConnected(appCtx);
        SettingsStore = new SecureSettingsStore(appCtx);
        Settings = SettingsStore.Load();
        LocalMedia = new LocalMediaRepository(appCtx);
        Thumbnails = new ThumbnailCacheService(appCtx, () => Settings.Server);
        AiAnalyzer = new LocalAiAnalyzerService(appCtx, () => Settings, LocalMedia, Thumbnails);
        Cast = new CastManager(appCtx, this);

        // Load cached remote index off the UI thread so cold start stays instant.
        _remoteCacheLoadTask = Task.Run(() =>
        {
            var cached = Thumbnails.LoadRemoteIndexCache();
            if (cached.Count == 0) return;
            lock (_dataLock)
            {
                if (_remoteFiles.Count == 0)
                {
                    _remoteFiles = cached;
                    InvalidateMergedSnapshot();
                }
            }
        });

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(8000).ConfigureAwait(false);
                await Thumbnails.EnforceDiskCacheLimitAsync(Settings.ThumbnailCacheMaxMb).ConfigureAwait(false);
            }
            catch { }
        });
    }

    private List<MediaItem> GetLocalItemsSnapshot()
    {
        lock (_dataLock) return _localItems;
    }

    private List<RemoteFileInfo> GetRemoteFilesSnapshot()
    {
        lock (_dataLock) return _remoteFiles;
    }

    private List<MediaFolder> GetFoldersSnapshot()
    {
        lock (_dataLock) return _folders;
    }

    public static GalleryAppState Get(Context context)
    {
        if (_instance is not null) return _instance;
        lock (InitLock)
        {
            _instance ??= new GalleryAppState(context);
        }
        return _instance;
    }

    public void SaveSettings(bool allowClearPassword = false)
    {
        SettingsStore.Save(Settings, allowClearPassword);
    }

    public void ToggleFavorite(MediaItem item)
    {
        var key = item.Key;
        if (Settings.FavoriteKeys.Contains(key))
        {
            Settings.FavoriteKeys.Remove(key);
            item.IsFavorite = false;
        }
        else
        {
            Settings.FavoriteKeys.Add(key);
            item.IsFavorite = true;
        }
        InvalidateMergedSnapshot();
        SaveSettings();
    }

    public void InvalidateMergedSnapshot()
    {
        lock (_snapshotLock)
            _snapshotDirty = true;
        _foldersDirty = true;
    }

    private List<MediaItem> GetOrBuildMergedSnapshot()
    {
        List<MediaItem> localSnap;
        List<RemoteFileInfo> remoteSnap;
        lock (_dataLock)
        {
            localSnap = _localItems;
            remoteSnap = _remoteFiles;
        }

        lock (_snapshotLock)
        {
            if (!_snapshotDirty)
                return _mergedSnapshot;

            _mergedSnapshot = CatalogService.BuildMergedSnapshot(localSnap, remoteSnap, Settings);
            _snapshotDirty = false;
            return _mergedSnapshot;
        }
    }

    public async Task<(IReadOnlyList<MediaFolder> Folders, string? Warning)> RefreshCatalogAsync(
        bool includeRemote,
        bool forceRemoteRefresh = false,
        CancellationToken ct = default)
    {
        await _remoteCacheLoadTask.WaitAsync(ct).ConfigureAwait(false);
        await _refreshGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            LastRemoteWarning = null;

            var queriedLocal = await LocalMedia.QueryAllLocalMediaAsync(ct).ConfigureAwait(false);
            lock (_dataLock)
                _localItems = queriedLocal;
            InvalidateMergedSnapshot();

            var remoteCount = GetRemoteFilesSnapshot().Count;
            var shouldQueryRemote = includeRemote
                && Settings.SourceFilter != MediaSourceFilter.LocalOnly
                && (forceRemoteRefresh || (DateTime.UtcNow - LastRemoteRefreshUtc) > TimeSpan.FromMinutes(2) || remoteCount == 0);

            if (shouldQueryRemote)
            {
                if (Settings.Server.IsConfigured)
                {
                    try
                    {
                        await using var client = RemoteStorageClientFactory.Create(Settings.Server);
                        var map = await client.ListAllMediaByDirectoryAsync(ct).ConfigureAwait(false);
                        var freshRemote = map.Values.SelectMany(v => v).ToList();
                        lock (_dataLock)
                            _remoteFiles = freshRemote;
                        LastRemoteRefreshUtc = DateTime.UtcNow;
                        Thumbnails.SaveRemoteIndexCache(freshRemote);
                        InvalidateMergedSnapshot();
                    }
                    catch (Exception ex)
                    {
                        LastRemoteWarning = $"Server nicht erreichbar: {ex.Message}";
                    }
                }
                else if (Settings.SourceFilter == MediaSourceFilter.RemoteOnly)
                {
                    lock (_dataLock)
                        _remoteFiles = new List<RemoteFileInfo>();
                    InvalidateMergedSnapshot();
                    LastRemoteWarning = "Kein SFTP/FTP-Server konfiguriert. Bitte in den Einstellungen einrichten.";
                }
            }

            RebuildFolders();
            HasLoadedCatalogOnce = true;

            if (Settings.AiAnalysisEnabled && Settings.AiAutoAnalyzeNewMedia && !AiAnalyzer.IsBatchRunning)
            {
                var autoItems = GetAllAccessibleMedia(includePrivate: false);
                AiAnalyzer.StartBatchAnalysis(autoItems, reanalyzeAll: false);
            }

            return (GetFoldersSnapshot(), LastRemoteWarning);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    public int GetCachedTotalMediaCount()
    {
        lock (_snapshotLock)
        {
            if (!_snapshotDirty && _mergedSnapshot.Count > 0)
                return _mergedSnapshot.Count;
        }
        lock (_dataLock)
            return _localItems.Count + _remoteFiles.Count;
    }

    public List<MediaItem> GetAllAccessibleMedia(bool includePrivate = false, MediaSourceFilter? sourceFilterOverride = null)
    {
        var merged = GetOrBuildMergedSnapshot();
        IEnumerable<MediaItem> items = merged;

        if (sourceFilterOverride.HasValue)
            items = items.Where(i => GalleryCatalogService.MatchesSourceFilter(i, sourceFilterOverride.Value));
        else
            items = items.Where(i => GalleryCatalogService.MatchesSourceFilter(i, Settings.SourceFilter));

        if (!Settings.ShowHiddenFolders)
            items = items.Where(i => !i.DirectoryName.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(MediaFileHelper.IsHiddenFolder));

        if (Settings.FolderFilterMode == FolderFilterMode.ExcludeSelected && Settings.ExcludedFolders.Count > 0)
        {
            var exSet = new HashSet<string>(Settings.ExcludedFolders, StringComparer.OrdinalIgnoreCase);
            items = items.Where(i => !exSet.Contains(i.DirectoryName) && !exSet.Contains(MediaFileHelper.GetTopLevelFolderName(i.DirectoryName)));
        }
        else if (Settings.FolderFilterMode == FolderFilterMode.IncludeOnlySelected && Settings.IncludedFolders.Count > 0)
        {
            var inSet = new HashSet<string>(Settings.IncludedFolders, StringComparer.OrdinalIgnoreCase);
            items = items.Where(i => inSet.Contains(i.DirectoryName) || inSet.Contains(MediaFileHelper.GetTopLevelFolderName(i.DirectoryName)));
        }

        if (!includePrivate && Settings.PrivateFolders.Count > 0)
        {
            var privSet = new HashSet<string>(Settings.PrivateFolders, StringComparer.OrdinalIgnoreCase);
            items = items.Where(i =>
            {
                var dir = i.DirectoryName;
                if (privSet.Contains(dir)) return false;
                var top = MediaFileHelper.GetTopLevelFolderName(dir);
                return !privSet.Contains(top);
            });
        }

        return items.OrderByDescending(i => i.DateTakenUtc).ToList();
    }

    public List<MediaItem> FindMediaByKeys(IEnumerable<string> keys)
    {
        var all = GetAllAccessibleMedia(includePrivate: true, sourceFilterOverride: MediaSourceFilter.LocalAndRemote);
        var byKey = all.ToDictionary(i => i.Key, StringComparer.OrdinalIgnoreCase);
        var result = new List<MediaItem>();
        foreach (var k in keys)
        {
            if (byKey.TryGetValue(k, out var item))
                result.Add(item);
        }
        return result;
    }

    public void RebuildFolders()
    {
        var merged = GetOrBuildMergedSnapshot();
        var (folders, _) = CatalogService.BuildHierarchyLevelFromMerged(
            merged,
            Settings,
            parentPath: null,
            applyFolderFilters: true,
            privateModeOnly: IsPrivateMode,
            favoritesOnly: IsFavoritesOnly);
        lock (_dataLock)
            _folders = folders;
        _foldersDirty = false;
    }

    public Task RebuildFoldersAsync() => Task.Run(RebuildFolders);

    public (List<MediaFolder> Subfolders, List<MediaItem> DirectItems) GetHierarchyLevel(
        string? parentPath,
        MediaSourceFilter? sourceFilterOverride = null,
        bool favoritesOnly = false,
        MediaType? mediaTypeFilter = null)
    {
        var merged = GetOrBuildMergedSnapshot();
        var effectiveSettings = sourceFilterOverride.HasValue
            ? Settings.Clone()
            : Settings;
        if (sourceFilterOverride.HasValue)
            effectiveSettings.SourceFilter = sourceFilterOverride.Value;

        var applyFilters = string.IsNullOrWhiteSpace(parentPath);
        return CatalogService.BuildHierarchyLevelFromMerged(
            merged,
            effectiveSettings,
            parentPath: parentPath,
            applyFolderFilters: applyFilters,
            privateModeOnly: applyFilters && IsPrivateMode,
            favoritesOnly: favoritesOnly,
            mediaTypeFilter: mediaTypeFilter);
    }

    public List<MediaItem> GetItemsUnderPath(
        string? folderPath,
        MediaSourceFilter? sourceFilterOverride = null,
        bool favoritesOnly = false,
        MediaType? mediaTypeFilter = null)
    {
        var merged = GetOrBuildMergedSnapshot();
        var effectiveSettings = sourceFilterOverride.HasValue
            ? Settings.Clone()
            : Settings;
        if (sourceFilterOverride.HasValue)
            effectiveSettings.SourceFilter = sourceFilterOverride.Value;

        return CatalogService.GetItemsUnderPathFromMerged(merged, effectiveSettings, folderPath, favoritesOnly, mediaTypeFilter);
    }

    public Task<(List<MediaFolder> Subfolders, List<MediaItem> DirectItems, List<MediaItem> AllRecursive)> GetFolderViewDataAsync(
        string? folderPath,
        MediaSourceFilter sourceFilter,
        bool favoritesOnly = false,
        MediaType? mediaTypeFilter = null)
    {
        return Task.Run(() =>
        {
            var merged = GetOrBuildMergedSnapshot();
            var effectiveSettings = Settings.Clone();
            effectiveSettings.SourceFilter = sourceFilter;
            var applyFilters = string.IsNullOrWhiteSpace(folderPath);
            var (subs, direct) = CatalogService.BuildHierarchyLevelFromMerged(
                merged,
                effectiveSettings,
                parentPath: folderPath,
                applyFolderFilters: applyFilters,
                privateModeOnly: applyFilters && IsPrivateMode,
                favoritesOnly: favoritesOnly,
                mediaTypeFilter: mediaTypeFilter);
            var allRec = subs.Count == 0
                ? direct
                : GalleryCatalogService.SortMediaItems(
                    subs.SelectMany(s => s.Items).Concat(direct).ToList(),
                    effectiveSettings.MediaSortOrder);
            return (subs, direct, allRec);
        });
    }

    public bool IsFolderFlattened(string folderPath) =>
        Settings.FlattenedParentFolders.Any(f => f.Equals(folderPath, StringComparison.OrdinalIgnoreCase));

    public void ToggleFlattenedParentFolder(string folderPath)
    {
        var norm = MediaFileHelper.NormalizeHierarchicalPath(folderPath, null);
        if (IsFolderFlattened(norm))
            Settings.FlattenedParentFolders.RemoveAll(f => f.Equals(norm, StringComparison.OrdinalIgnoreCase));
        else
            Settings.FlattenedParentFolders.Add(norm);

        SaveSettings();
        RebuildFolders();
    }

    public List<string> GetAllParentFoldersWithSubfolders() =>
        CatalogService.GetAllParentFoldersWithSubfolders(GetLocalItemsSnapshot(), GetRemoteFilesSnapshot(), includeHidden: Settings.ShowHiddenFolders);

    public bool IsFolderPrivate(string folderName) =>
        Settings.PrivateFolders.Any(f => f.Equals(folderName, StringComparison.OrdinalIgnoreCase));

    public void TogglePrivateFolder(string folderName)
    {
        if (IsFolderPrivate(folderName))
            Settings.PrivateFolders.RemoveAll(f => f.Equals(folderName, StringComparison.OrdinalIgnoreCase));
        else
            Settings.PrivateFolders.Add(folderName);

        SaveSettings();
        RebuildFolders();
    }

    public void ApplyBatchPrivate(IEnumerable<string> folderPaths, bool makePrivate)
    {
        foreach (var path in folderPaths)
        {
            Settings.PrivateFolders.RemoveAll(f => f.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (makePrivate)
                Settings.PrivateFolders.Add(path);
        }
        SaveSettings();
        RebuildFolders();
    }

    public void ApplyBatchExclude(IEnumerable<string> folderPaths)
    {
        foreach (var path in folderPaths)
        {
            if (Settings.FolderFilterMode == FolderFilterMode.IncludeOnlySelected)
                Settings.IncludedFolders.RemoveAll(f => f.Equals(path, StringComparison.OrdinalIgnoreCase));
            else if (!Settings.ExcludedFolders.Any(f => f.Equals(path, StringComparison.OrdinalIgnoreCase)))
                Settings.ExcludedFolders.Add(path);
        }
        SaveSettings();
        RebuildFolders();
    }

    public void ApplyBatchAutoBackup(IEnumerable<string> folderPaths, bool enable)
    {
        foreach (var path in folderPaths)
        {
            Settings.AutoBackupFolders.RemoveAll(f => f.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (enable)
                Settings.AutoBackupFolders.Add(path);
        }
        SaveSettings();
    }

    public void AddVideosToPlaylist(VideoPlaylist playlist, IEnumerable<MediaItem> videos)
    {
        var existingKeys = new HashSet<string>(playlist.Items.Select(i => i.MediaKey), StringComparer.OrdinalIgnoreCase);
        foreach (var v in videos.Where(i => i.IsVideo))
        {
            if (!existingKeys.Add(v.Key))
                continue;

            playlist.Items.Add(new VideoPlaylistEntry
            {
                MediaKey = v.Key,
                FileName = v.FileName,
                DirectoryName = v.DirectoryName,
                ContentUri = v.ContentUri,
                LocalPath = v.LocalPath,
                RemotePath = v.RemotePath,
                DurationMs = v.DurationMs
            });
        }
        SaveSettings();
    }

    public List<MediaItem> GetAllVideoItems()
    {
        var temp = Settings.Clone();
        temp.SourceFilter = MediaSourceFilter.LocalAndRemote;
        temp.ShowVideos = true;
        return CatalogService
            .BuildCatalog(GetLocalItemsSnapshot(), GetRemoteFilesSnapshot(), temp, applyFolderFilters: false)
            .SelectMany(f => f.Items)
            .Where(i => i.IsVideo)
            .OrderByDescending(i => i.DateTakenUtc)
            .ToList();
    }

    public MediaFolder? FindFolder(string folderName) =>
        GetFoldersSnapshot().FirstOrDefault(f => f.Name.Equals(folderName, StringComparison.OrdinalIgnoreCase));

    public List<string> GetAllDiscoveredFolderNames() =>
        CatalogService.GetAllDiscoveredFolderNames(GetLocalItemsSnapshot(), GetRemoteFilesSnapshot(), includeHidden: Settings.ShowHiddenFolders);

    public void ExcludeFolder(string folderName)
    {
        if (Settings.FolderFilterMode == FolderFilterMode.IncludeOnlySelected)
        {
            Settings.IncludedFolders.RemoveAll(f => f.Equals(folderName, StringComparison.OrdinalIgnoreCase));
        }
        else if (!Settings.ExcludedFolders.Any(f => f.Equals(folderName, StringComparison.OrdinalIgnoreCase)))
        {
            Settings.ExcludedFolders.Add(folderName);
        }

        SaveSettings();
        RebuildFolders();
    }

    public void MarkLocalDeleted(IEnumerable<MediaItem> deletedItems)
    {
        var keys = new HashSet<string>(deletedItems.Select(i => i.Key), StringComparer.OrdinalIgnoreCase);
        if (keys.Count == 0) return;
        lock (_dataLock)
        {
            _localItems = _localItems.Where(i => !keys.Contains(i.Key)).ToList();
        }
        InvalidateMergedSnapshot();
        RebuildFolders();
    }

    public void MarkRemoteDeleted(MediaItem item)
    {
        lock (_dataLock)
        {
            _remoteFiles = _remoteFiles.Where(r =>
                !r.RemotePath.Equals(item.RemotePath, StringComparison.OrdinalIgnoreCase) &&
                !MediaFileHelper.BuildMediaKey(r.DirectoryName, r.FileName).Equals(item.Key, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        InvalidateMergedSnapshot();
        RebuildFolders();
    }

    public void UpsertRemoteFile(RemoteFileInfo info) => UpsertRemoteFiles([info]);

    public void UpsertRemoteFiles(IEnumerable<RemoteFileInfo> infos)
    {
        var incoming = infos.ToList();
        if (incoming.Count == 0) return;

        var incomingKeys = new HashSet<string>(
            incoming.Select(i => MediaFileHelper.BuildMediaKey(i.DirectoryName, i.FileName)),
            StringComparer.OrdinalIgnoreCase);

        lock (_dataLock)
        {
            var next = _remoteFiles
                .Where(r => !incomingKeys.Contains(MediaFileHelper.BuildMediaKey(r.DirectoryName, r.FileName)))
                .ToList();
            next.AddRange(incoming);
            _remoteFiles = next;
        }
        InvalidateMergedSnapshot();
        RebuildFolders();
    }
}
