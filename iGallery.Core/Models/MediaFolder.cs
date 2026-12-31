using iGallery.Core.Services;

namespace iGallery.Core.Models;

public sealed class MediaFolder
{
    public string Name { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;
    public string? LocalPath { get; set; }
    public string? RemotePath { get; set; }
    public MediaItem? CoverItem { get; set; }
    public DateTime LatestDateUtc { get; set; } = DateTime.MinValue;
    public int TotalCount { get; set; }
    public int SubfolderCount { get; set; }
    public int LocalCount { get; set; }
    public int RemoteCount { get; set; }
    public int SyncedCount { get; set; }
    public long TotalSizeBytes { get; set; }
    public bool IsRemoteOnly { get; set; }
    public bool IsExcluded { get; set; }
    public List<MediaFolder> Subfolders { get; set; } = new();
    public List<MediaItem> Items { get; set; } = new();

    public string FormattedSize => MediaFileHelper.FormatBytes(TotalSizeBytes);
}
