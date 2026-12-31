namespace iGallery.Core.Models;

public sealed class VideoPlaylistEntry
{
    public string MediaKey { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string DirectoryName { get; set; } = string.Empty;
    public string? ContentUri { get; set; }
    public string? LocalPath { get; set; }
    public string? RemotePath { get; set; }
    public long DurationMs { get; set; }

    public VideoPlaylistEntry Clone() => new()
    {
        MediaKey = MediaKey,
        FileName = FileName,
        DirectoryName = DirectoryName,
        ContentUri = ContentUri,
        LocalPath = LocalPath,
        RemotePath = RemotePath,
        DurationMs = DurationMs
    };
}

public sealed class VideoPlaylist
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public List<VideoPlaylistEntry> Items { get; set; } = new();

    public VideoPlaylist Clone() => new()
    {
        Id = Id,
        Name = Name,
        CreatedUtc = CreatedUtc,
        Items = Items.Select(i => i.Clone()).ToList()
    };
}
