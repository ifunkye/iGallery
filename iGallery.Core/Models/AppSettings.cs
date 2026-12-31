namespace iGallery.Core.Models;

public sealed class AppSettings
{
    public FolderViewMode FolderViewMode { get; set; } = FolderViewMode.LargeGrid;
    public MediaSourceFilter SourceFilter { get; set; } = MediaSourceFilter.LocalAndRemote;
    public SortOrder FolderSortOrder { get; set; } = SortOrder.DateDescending;
    public SortOrder MediaSortOrder { get; set; } = SortOrder.DateDescending;
    public int MediaGridColumns { get; set; } = 3;

    public FolderFilterMode FolderFilterMode { get; set; } = FolderFilterMode.ExcludeSelected;
    public List<string> ExcludedFolders { get; set; } = new();
    public List<string> IncludedFolders { get; set; } = new();

    public bool ShowVideos { get; set; } = true;
    public bool ShowHiddenFolders { get; set; }
    public bool ShowFileNamesInGrid { get; set; }

    public UploadBehavior DefaultUploadBehavior { get; set; } = UploadBehavior.KeepLocal;
    public bool WifiOnlyUpload { get; set; } = true;
    public bool VerifyUploadBeforeLocalDelete { get; set; } = true;
    public bool ConfirmBeforeLocalDelete { get; set; } = true;
    public bool AutoBackupEnabled { get; set; } = true;
    public List<string> AutoBackupFolders { get; set; } = new();
    public int AutoBackupIntervalMinutes { get; set; } = 30;

    public int SlideshowIntervalSeconds { get; set; } = 5;
    public bool SlideshowShuffle { get; set; }
    public bool SlideshowLoop { get; set; } = true;
    public bool SlideshowIncludeVideos { get; set; } = true;

    public List<string> PrivateFolders { get; set; } = new();
    public List<string> FlattenedParentFolders { get; set; } = new();
    public List<VideoPlaylist> VideoPlaylists { get; set; } = new();

    public int ThumbnailCacheMaxMb { get; set; } = 250;
    public HashSet<string> FavoriteKeys { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool AiAnalysisEnabled { get; set; } = true;
    public bool AiAutoAnalyzeNewMedia { get; set; }
    public bool AiIncludeVideos { get; set; } = true;
    public bool AiIncludeRemoteMedia { get; set; }
    public float AiMinConfidence { get; set; } = 0.12f;
    public int AiMaxTagsPerMedia { get; set; } = 6;

    public ServerConfig Server { get; set; } = new();

    public AppSettings Clone() => new()
    {
        FolderViewMode = FolderViewMode,
        SourceFilter = SourceFilter,
        FolderSortOrder = FolderSortOrder,
        MediaSortOrder = MediaSortOrder,
        MediaGridColumns = MediaGridColumns,
        FolderFilterMode = FolderFilterMode,
        ExcludedFolders = new List<string>(ExcludedFolders),
        IncludedFolders = new List<string>(IncludedFolders),
        ShowVideos = ShowVideos,
        ShowHiddenFolders = ShowHiddenFolders,
        ShowFileNamesInGrid = ShowFileNamesInGrid,
        DefaultUploadBehavior = DefaultUploadBehavior,
        WifiOnlyUpload = WifiOnlyUpload,
        VerifyUploadBeforeLocalDelete = VerifyUploadBeforeLocalDelete,
        ConfirmBeforeLocalDelete = ConfirmBeforeLocalDelete,
        AutoBackupEnabled = AutoBackupEnabled,
        AutoBackupFolders = new List<string>(AutoBackupFolders),
        AutoBackupIntervalMinutes = AutoBackupIntervalMinutes,
        SlideshowIntervalSeconds = SlideshowIntervalSeconds,
        SlideshowShuffle = SlideshowShuffle,
        SlideshowLoop = SlideshowLoop,
        SlideshowIncludeVideos = SlideshowIncludeVideos,
        PrivateFolders = new List<string>(PrivateFolders),
        FlattenedParentFolders = new List<string>(FlattenedParentFolders),
        VideoPlaylists = VideoPlaylists.Select(p => p.Clone()).ToList(),
        ThumbnailCacheMaxMb = ThumbnailCacheMaxMb,
        FavoriteKeys = new HashSet<string>(FavoriteKeys, StringComparer.OrdinalIgnoreCase),
        AiAnalysisEnabled = AiAnalysisEnabled,
        AiAutoAnalyzeNewMedia = AiAutoAnalyzeNewMedia,
        AiIncludeVideos = AiIncludeVideos,
        AiIncludeRemoteMedia = AiIncludeRemoteMedia,
        AiMinConfidence = AiMinConfidence,
        AiMaxTagsPerMedia = AiMaxTagsPerMedia,
        Server = Server.Clone()
    };
}
