using iGallery.Core.Models;
using iGallery.Core.Services;
using Xunit;

namespace iGallery.Tests;

public sealed class AiSearchAndLabelCatalogTests
{
    [Fact]
    public void LabelCatalog_LoadsAll1000ImageNetClasses()
    {
        var catalog = AiLabelCatalog.Default;
        Assert.Equal(1000, catalog.Count);
        Assert.Equal("brown bear", catalog.GetEntry(294)?.EnglishLabel);
        Assert.Equal("Braunbär", catalog.GetEntry(294)?.GermanLabel);
        Assert.Equal("Eisbär", catalog.GetEntry(296)?.GermanLabel);
        Assert.Equal("Großer Panda", catalog.GetEntry(388)?.GermanLabel);
    }

    [Fact]
    public void BuildTagsFromLogits_AppliesSoftmaxAndReturnsBearTags()
    {
        var logits = new float[1000];
        logits[294] = 8.5f; // brown bear
        logits[295] = 6.2f; // black bear
        logits[296] = 4.0f; // ice bear

        var (tags, tokens) = AiLabelCatalog.Default.BuildTagsFromProbabilities(logits, minConfidence: 0.05f, maxTags: 5);

        Assert.NotEmpty(tags);
        Assert.Equal("Braunbär", tags[0].Label);
        Assert.True(tags[0].Confidence > 0.7f);
        Assert.Contains(tokens, t => t.Equals("Bär", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(tokens, t => t.Equals("bear", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("bär")]
    [InlineData("bären")]
    [InlineData("baer")]
    [InlineData("bear")]
    [InlineData("BRAUNBÄR")]
    public void Search_FindsBearsWithGermanAndEnglishQueries(string query)
    {
        var brownBearItem = new MediaItem { FileName = "IMG_001.jpg", DirectoryName = "Urlaub", DateTakenUtc = DateTime.UtcNow };
        var pandaItem = new MediaItem { FileName = "IMG_002.jpg", DirectoryName = "Zoo", DateTakenUtc = DateTime.UtcNow.AddDays(-1) };
        var carItem = new MediaItem { FileName = "IMG_003.jpg", DirectoryName = "Auto", DateTakenUtc = DateTime.UtcNow.AddDays(-2) };

        var bearLogits = new float[1000];
        bearLogits[294] = 9.0f;
        var (bearTags, bearTokens) = AiLabelCatalog.Default.BuildTagsFromProbabilities(bearLogits, 0.1f, 5);

        var pandaLogits = new float[1000];
        pandaLogits[388] = 8.0f;
        var (pandaTags, pandaTokens) = AiLabelCatalog.Default.BuildTagsFromProbabilities(pandaLogits, 0.1f, 5);

        var carLogits = new float[1000];
        carLogits[817] = 9.0f;
        var (carTags, carTokens) = AiLabelCatalog.Default.BuildTagsFromProbabilities(carLogits, 0.1f, 5);

        var analyses = new Dictionary<string, MediaAiAnalysis>(StringComparer.OrdinalIgnoreCase)
        {
            [brownBearItem.Key] = new MediaAiAnalysis { MediaKey = brownBearItem.Key, Tags = bearTags, SearchTokens = bearTokens },
            [pandaItem.Key] = new MediaAiAnalysis { MediaKey = pandaItem.Key, Tags = pandaTags, SearchTokens = pandaTokens },
            [carItem.Key] = new MediaAiAnalysis { MediaKey = carItem.Key, Tags = carTags, SearchTokens = carTokens }
        };

        var results = AiSearchService.Search([brownBearItem, pandaItem, carItem], analyses, query);

        Assert.Contains(results, r => r.Item.FileName == "IMG_001.jpg");
        Assert.DoesNotContain(results, r => r.Item.FileName == "IMG_003.jpg");
        Assert.Equal("IMG_001.jpg", results[0].Item.FileName);
    }

    [Fact]
    public void Search_MultiWordQueryAndOtherCategoriesWork()
    {
        var dogItem = new MediaItem { FileName = "PIC_1.jpg", DirectoryName = "Garten", DateTakenUtc = DateTime.UtcNow };
        var beachItem = new MediaItem { FileName = "PIC_2.jpg", DirectoryName = "Sommer", DateTakenUtc = DateTime.UtcNow };

        var dogScores = new float[1000];
        dogScores[207] = 9.0f; // golden retriever
        var (dogTags, dogTokens) = AiLabelCatalog.Default.BuildTagsFromProbabilities(dogScores, 0.1f, 5);

        var beachScores = new float[1000];
        beachScores[978] = 9.0f; // seashore
        var (beachTags, beachTokens) = AiLabelCatalog.Default.BuildTagsFromProbabilities(beachScores, 0.1f, 5);

        var analyses = new Dictionary<string, MediaAiAnalysis>(StringComparer.OrdinalIgnoreCase)
        {
            [dogItem.Key] = new MediaAiAnalysis { MediaKey = dogItem.Key, Tags = dogTags, SearchTokens = dogTokens },
            [beachItem.Key] = new MediaAiAnalysis { MediaKey = beachItem.Key, Tags = beachTags, SearchTokens = beachTokens }
        };

        Assert.Single(AiSearchService.Search([dogItem, beachItem], analyses, "hund"));
        Assert.Single(AiSearchService.Search([dogItem, beachItem], analyses, "strand"));
        Assert.Single(AiSearchService.Search([dogItem, beachItem], analyses, "hund retriever"));
        Assert.Empty(AiSearchService.Search([dogItem, beachItem], analyses, "hund strand"));
    }

    [Fact]
    public void AppSettingsClone_CopiesAiProperties()
    {
        var orig = new AppSettings
        {
            AiAnalysisEnabled = false,
            AiAutoAnalyzeNewMedia = true,
            AiIncludeVideos = false,
            AiIncludeRemoteMedia = true,
            AiMinConfidence = 0.25f,
            AiMaxTagsPerMedia = 8
        };

        var copy = orig.Clone();
        Assert.Equal(orig.AiAnalysisEnabled, copy.AiAnalysisEnabled);
        Assert.Equal(orig.AiAutoAnalyzeNewMedia, copy.AiAutoAnalyzeNewMedia);
        Assert.Equal(orig.AiIncludeVideos, copy.AiIncludeVideos);
        Assert.Equal(orig.AiIncludeRemoteMedia, copy.AiIncludeRemoteMedia);
        Assert.Equal(orig.AiMinConfidence, copy.AiMinConfidence);
        Assert.Equal(orig.AiMaxTagsPerMedia, copy.AiMaxTagsPerMedia);
    }

    [Theory]
    [InlineData("katze", "katzen")]
    [InlineData("blume", "blumen")]
    [InlineData("pflanze", "pflanzen")]
    [InlineData("baeren", "bär")]
    [InlineData("voegel", "vögel")]
    [InlineData("u\u0308bung", "übung")]
    public void NormalizeToken_MatchesGermanPluralsAndNfdUmlauts(string a, string b)
    {
        Assert.Equal(AiSearchService.NormalizeToken(a), AiSearchService.NormalizeToken(b));
    }

    [Fact]
    public void EnsureProbabilities_HandlesNaNAndAllZerosSafely()
    {
        float[] withNaN = [-8f, -5f, float.NaN, 2f];
        var probs = AiLabelCatalog.EnsureProbabilities(withNaN);
        Assert.Equal(0f, probs[2]);
        Assert.True(probs[3] > 0.9f);

        float[] allZero = [0f, 0f, 0f];
        var zeroProbs = AiLabelCatalog.EnsureProbabilities(allZero);
        Assert.All(zeroProbs, p => Assert.Equal(0f, p));
    }
}
