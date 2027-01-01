using iGallery.Core.Services;

namespace iGallery.Core.Models;

public sealed class MediaItem
{
    public string Id { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string DirectoryName { get; set; } = string.Empty;
    public string RelativeDirectoryPath { get; set; } = string.Empty;
    public string? LocalPath { get; set; }
    public string? ContentUri { get; set; }
    public string? RemotePath { get; set; }
    public MediaType MediaType { get; set; } = MediaType.Image;
    public MediaLocationState LocationState { get; set; } = MediaLocationState.LocalOnly;
    public DateTime DateTakenUtc { get; set; } = DateTime.UtcNow;
    public long SizeBytes { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public long DurationMs { get; set; }
    public string MimeType { get; set; } = "image/jpeg";
    public bool IsFavorite { get; set; }

    public bool IsImage => MediaType == MediaType.Image;
    public bool IsVideo => MediaType == MediaType.Video;
    public bool HasLocalCopy => LocationState is MediaLocationState.LocalOnly or MediaLocationState.BothLocalAndRemote;
    public bool HasRemoteCopy => LocationState is MediaLocationState.RemoteOnly or MediaLocationState.BothLocalAndRemote;

    public string Key => MediaFileHelper.BuildMediaKey(
        MediaFileHelper.NormalizeHierarchicalPath(RelativeDirectoryPath, DirectoryName),
        FileName);
    public string FormattedSize => MediaFileHelper.FormatBytes(SizeBytes);
    public string FormattedDuration => MediaFileHelper.FormatDuration(DurationMs);

    public MediaItem Clone() => new()
    {
        Id = Id,
        FileName = FileName,
        DirectoryName = DirectoryName,
        RelativeDirectoryPath = RelativeDirectoryPath,
        LocalPath = LocalPath,
        ContentUri = ContentUri,
        RemotePath = RemotePath,
        MediaType = MediaType,
        LocationState = LocationState,
        DateTakenUtc = DateTakenUtc,
        SizeBytes = SizeBytes,
        Width = Width,
        Height = Height,
        DurationMs = DurationMs,
        MimeType = MimeType,
        IsFavorite = IsFavorite
    };
}
