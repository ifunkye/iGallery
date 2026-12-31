using iGallery.Core.Services;
using Xunit;

namespace iGallery.Tests;

public sealed class RemotePathAndDownloadHelperTests
{
    [Theory]
    [InlineData(null, false, "Urlaub", "Pictures/Urlaub/")]
    [InlineData(null, true, "Clips", "Movies/Clips/")]
    [InlineData("Urlaub/2026", false, "Fallback", "Pictures/Urlaub/2026/")]
    [InlineData("DCIM/Camera", false, "Fallback", "DCIM/Camera/")]
    [InlineData("Download/Backup", false, "Fallback", "Download/Backup/")]
    [InlineData("Downloads/Test", true, "Fallback", "Download/Test/")]
    [InlineData("Pictures/../DCIM/Reise", false, "Fallback", "Pictures/DCIM/Reise/")]
    [InlineData("Movies/Ferien", true, "Fallback", "Movies/Ferien/")]
    public void NormalizeLocalTargetPath_ProducesScopedStorageSafePath(
        string? input,
        bool isVideo,
        string fallback,
        string expected)
    {
        var actual = MediaFileHelper.NormalizeLocalTargetPath(input, isVideo, fallback);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("Pictures/pr0gramm/", "2026/Januar", "Pictures/pr0gramm/2026/Januar/")]
    [InlineData("Pictures/pr0gramm", null, "Pictures/pr0gramm/")]
    [InlineData("DCIM/Urlaub/", "../Tag1/./Strand", "DCIM/Urlaub/Tag1/Strand/")]
    public void CombineLocalRelativePath_JoinsCleanly(string baseRel, string? sub, string expected)
    {
        Assert.Equal(expected, MediaFileHelper.CombineLocalRelativePath(baseRel, sub));
    }
}
