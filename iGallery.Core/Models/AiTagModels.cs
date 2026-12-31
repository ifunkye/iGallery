namespace iGallery.Core.Models;

public sealed class AiTag
{
    public string Label { get; set; } = string.Empty;
    public string EnglishLabel { get; set; } = string.Empty;
    public float Confidence { get; set; }
    public string Category { get; set; } = string.Empty;
}

public sealed class MediaAiAnalysis
{
    public string MediaKey { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string DirectoryName { get; set; } = string.Empty;
    public DateTime AnalyzedUtc { get; set; }
    public string ModelVersion { get; set; } = string.Empty;
    public List<AiTag> Tags { get; set; } = new();
    public List<string> SearchTokens { get; set; } = new();
    public string? DominantColorHex { get; set; }
}

public sealed class AiAnalysisProgress
{
    public int Processed { get; set; }
    public int Total { get; set; }
    public int AnalyzedCount { get; set; }
    public int FailedCount { get; set; }
    public string CurrentFileName { get; set; } = string.Empty;
    public bool IsRunning { get; set; }
}

public sealed class AiSearchResult
{
    public MediaItem Item { get; set; } = null!;
    public MediaAiAnalysis? Analysis { get; set; }
    public double Score { get; set; }
    public List<string> MatchedTags { get; set; } = new();
}
