namespace iGallery.Core.Models;

public sealed class RemoteFileInfo
{
    public string DirectoryName { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string RemotePath { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public DateTime LastModifiedUtc { get; set; } = DateTime.UtcNow;
    public MediaType MediaType { get; set; } = MediaType.Image;
}

public sealed class RemoteDirectoryInfo
{
    public string Name { get; set; } = string.Empty;
    public string RemotePath { get; set; } = string.Empty;
    public DateTime LastModifiedUtc { get; set; } = DateTime.UtcNow;
}

public sealed class TransferProgress
{
    public string FileName { get; set; } = string.Empty;
    public long BytesTransferred { get; set; }
    public long TotalBytes { get; set; }

    public int Percent => TotalBytes <= 0
        ? 0
        : (int)Math.Clamp(BytesTransferred * 100L / TotalBytes, 0, 100);
}

public sealed class BackupProgress
{
    public int CurrentIndex { get; set; }
    public int TotalItems { get; set; }
    public string CurrentFileName { get; set; } = string.Empty;
    public int CurrentFilePercent { get; set; }
    public string StatusMessage { get; set; } = string.Empty;
}

public sealed class UploadResult
{
    public bool Success { get; set; }
    public string RemotePath { get; set; } = string.Empty;
    public long UploadedBytes { get; set; }
    public bool Verified { get; set; }
    public bool LocalDeleted { get; set; }
    public string? ErrorMessage { get; set; }
}

public sealed class BackupSummary
{
    public int TotalCandidates { get; set; }
    public int UploadedCount { get; set; }
    public int SkippedAlreadySyncedCount { get; set; }
    public int LocalDeletedCount { get; set; }
    public int FailedCount { get; set; }
    public List<MediaItem> PendingLocalDeleteItems { get; set; } = new();
    public List<string> Errors { get; set; } = new();

    public bool HasErrors => FailedCount > 0 || Errors.Count > 0;
}
