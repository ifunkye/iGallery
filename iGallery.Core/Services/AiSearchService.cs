using System.Runtime.CompilerServices;
using System.Text;
using iGallery.Core.Models;

namespace iGallery.Core.Services;

public static class AiSearchService
{
    private static readonly Dictionary<string, string> SpecialSingularMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["baeren"] = "baer",
        ["voegel"] = "vogel",
        ["haeuser"] = "haus",
        ["baeume"] = "baum",
        ["hunde"] = "hund",
        ["katzen"] = "katz",
        ["katze"] = "katz",
        ["autos"] = "auto",
        ["berge"] = "berg",
        ["blumen"] = "blum",
        ["blume"] = "blum",
        ["pferde"] = "pferd",
        ["fische"] = "fisch",
        ["pilze"] = "pilz",
        ["staedte"] = "stadt",
        ["straende"] = "strand",
        ["schiffe"] = "schiff",
        ["boote"] = "boot",
        ["zuege"] = "zug",
        ["woelfe"] = "wolf",
        ["fuechse"] = "fuchs",
        ["tiere"] = "tier",
        ["wildtiere"] = "wildtier",
        ["haustiere"] = "haustier",
        ["pflanzen"] = "pflanz",
        ["pflanze"] = "pflanz",
        ["buecher"] = "buch",
        ["menschen"] = "mensch",
        ["bears"] = "bear",
        ["dogs"] = "dog",
        ["cats"] = "cat",
        ["birds"] = "bird",
        ["cars"] = "car",
        ["mountains"] = "mountain",
        ["flowers"] = "flower",
        ["trees"] = "tree",
        ["animals"] = "animal"
    };

    private sealed record NormalizedTag(
        string Label,
        string DeLower,
        string DeNorm,
        string EnLower,
        string EnNorm,
        string Category,
        string CatLower,
        string CatNorm,
        double ConfWeight);

    private sealed record NormalizedToken(string Raw, string Lower, string Norm);

    private sealed record NormalizedAnalysisCache(
        int TagCount,
        int TokenCount,
        NormalizedTag[] Tags,
        NormalizedToken[] Tokens);

    private static readonly ConditionalWeakTable<MediaAiAnalysis, NormalizedAnalysisCache> AnalysisCache = new();

    private static NormalizedAnalysisCache GetOrBuildCache(MediaAiAnalysis analysis)
    {
        if (AnalysisCache.TryGetValue(analysis, out var existing) &&
            existing.TagCount == analysis.Tags.Count &&
            existing.TokenCount == analysis.SearchTokens.Count)
        {
            return existing;
        }

        var tags = new NormalizedTag[analysis.Tags.Count];
        for (var i = 0; i < analysis.Tags.Count; i++)
        {
            var tag = analysis.Tags[i];
            tags[i] = new NormalizedTag(
                tag.Label,
                tag.Label.ToLowerInvariant(),
                NormalizeToken(tag.Label),
                tag.EnglishLabel.ToLowerInvariant(),
                NormalizeToken(tag.EnglishLabel),
                tag.Category,
                tag.Category.ToLowerInvariant(),
                NormalizeToken(tag.Category),
                0.5 + tag.Confidence * 1.5);
        }

        var tokens = new NormalizedToken[analysis.SearchTokens.Count];
        for (var i = 0; i < analysis.SearchTokens.Count; i++)
        {
            var tok = analysis.SearchTokens[i];
            tokens[i] = new NormalizedToken(tok, tok.ToLowerInvariant(), NormalizeToken(tok));
        }

        var built = new NormalizedAnalysisCache(analysis.Tags.Count, analysis.SearchTokens.Count, tags, tokens);
        AnalysisCache.Remove(analysis);
        AnalysisCache.Add(analysis, built);
        return built;
    }

    public static string NormalizeToken(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var s = text.Trim()
            .Normalize(NormalizationForm.FormC)
            .ToLowerInvariant()
            .Replace("ä", "ae")
            .Replace("ö", "oe")
            .Replace("ü", "ue")
            .Replace("ß", "ss");

        if (SpecialSingularMap.TryGetValue(s, out var mapped))
            return mapped;

        if (s.Length >= 5 && s.EndsWith("en", StringComparison.Ordinal))
            return s[..^2];
        if (s.Length >= 4 && s.EndsWith("e", StringComparison.Ordinal))
            return s[..^1];
        if (s.Length >= 5 && s.EndsWith("s", StringComparison.Ordinal))
            return s[..^1];

        return s;
    }

    public static List<AiSearchResult> Search(
        IEnumerable<MediaItem> allMedia,
        IReadOnlyDictionary<string, MediaAiAnalysis> analyses,
        string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return new List<AiSearchResult>();

        var rawTerms = query
            .Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (rawTerms.Length == 0)
            return new List<AiSearchResult>();

        var termPairs = rawTerms
            .Select(t => (Raw: t.ToLowerInvariant(), Norm: NormalizeToken(t)))
            .ToArray();

        var results = new List<AiSearchResult>();

        foreach (var item in allMedia)
        {
            analyses.TryGetValue(item.Key, out var analysis);
            var cached = analysis is not null ? GetOrBuildCache(analysis) : null;

            var totalScore = 0.0;
            var allMatched = true;
            var matchedTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var fileLower = item.FileName.ToLowerInvariant();
            var fileNorm = NormalizeToken(item.FileName);
            var dirLower = item.DirectoryName.ToLowerInvariant();
            var dirNorm = NormalizeToken(item.DirectoryName);

            foreach (var (raw, norm) in termPairs)
            {
                var termScore = 0.0;
                var allowSubstring = raw.Length >= 2;

                if (cached is not null)
                {
                    foreach (var tag in cached.Tags)
                    {
                        if (tag.DeLower == raw || tag.DeNorm == norm || tag.EnLower == raw || tag.EnNorm == norm)
                        {
                            termScore = Math.Max(termScore, 100.0 * tag.ConfWeight);
                            matchedTags.Add(tag.Label);
                        }
                        else if (allowSubstring && (
                            tag.DeLower.Contains(raw, StringComparison.Ordinal) ||
                            (norm.Length >= 2 && tag.DeNorm.Contains(norm, StringComparison.Ordinal)) ||
                            tag.EnLower.Contains(raw, StringComparison.Ordinal) ||
                            (norm.Length >= 2 && tag.EnNorm.Contains(norm, StringComparison.Ordinal))))
                        {
                            termScore = Math.Max(termScore, 80.0 * tag.ConfWeight);
                            matchedTags.Add(tag.Label);
                        }
                        else if (tag.CatLower == raw || tag.CatNorm == norm)
                        {
                            termScore = Math.Max(termScore, 65.0 * tag.ConfWeight);
                            matchedTags.Add(tag.Category);
                        }
                        else if (allowSubstring && (
                            tag.CatLower.Contains(raw, StringComparison.Ordinal) ||
                            (norm.Length >= 2 && tag.CatNorm.Contains(norm, StringComparison.Ordinal))))
                        {
                            termScore = Math.Max(termScore, 50.0 * tag.ConfWeight);
                            matchedTags.Add(tag.Category);
                        }
                    }

                    if (termScore < 55.0)
                    {
                        foreach (var tok in cached.Tokens)
                        {
                            if (tok.Lower == raw || tok.Norm == norm)
                            {
                                termScore = Math.Max(termScore, 60.0);
                                var bestTag = FindBestMatchingTagLabel(cached.Tags, raw, norm)
                                    ?? cached.Tags.FirstOrDefault()?.Label;
                                matchedTags.Add(bestTag ?? tok.Raw);
                                break;
                            }
                            if (allowSubstring && (
                                tok.Lower.Contains(raw, StringComparison.Ordinal) ||
                                (norm.Length >= 3 && tok.Norm.Contains(norm, StringComparison.Ordinal))))
                            {
                                termScore = Math.Max(termScore, 42.0);
                                var bestTag = FindBestMatchingTagLabel(cached.Tags, raw, norm)
                                    ?? cached.Tags.FirstOrDefault()?.Label;
                                matchedTags.Add(bestTag ?? tok.Raw);
                            }
                        }
                    }
                }

                // Secondary match against filename / directory name.
                if ((allowSubstring && fileLower.Contains(raw, StringComparison.Ordinal)) ||
                    (norm.Length >= 3 && fileNorm.Contains(norm, StringComparison.Ordinal)))
                {
                    termScore = Math.Max(termScore, 28.0);
                }
                else if ((allowSubstring && dirLower.Contains(raw, StringComparison.Ordinal)) ||
                         (norm.Length >= 3 && dirNorm.Contains(norm, StringComparison.Ordinal)))
                {
                    termScore = Math.Max(termScore, 18.0);
                }

                if (termScore <= 0)
                {
                    allMatched = false;
                    break;
                }

                totalScore += termScore;
            }

            if (!allMatched)
                continue;

            results.Add(new AiSearchResult
            {
                Item = item,
                Analysis = analysis,
                Score = totalScore,
                MatchedTags = matchedTags.Take(3).ToList()
            });
        }

        return results
            .OrderByDescending(r => r.Score)
            .ThenByDescending(r => r.Item.DateTakenUtc)
            .ToList();
    }

    private static string? FindBestMatchingTagLabel(NormalizedTag[] tags, string raw, string norm)
    {
        foreach (var t in tags)
        {
            if (t.DeLower.Contains(raw, StringComparison.Ordinal) ||
                t.EnLower.Contains(raw, StringComparison.Ordinal) ||
                t.CatLower.Contains(raw, StringComparison.Ordinal) ||
                (norm.Length >= 2 && (
                    t.DeNorm.Contains(norm, StringComparison.Ordinal) ||
                    t.EnNorm.Contains(norm, StringComparison.Ordinal) ||
                    t.CatNorm.Contains(norm, StringComparison.Ordinal))))
            {
                return t.Label;
            }
        }
        return null;
    }

    public static List<(string Label, int Count)> GetTopTags(
        IReadOnlyDictionary<string, MediaAiAnalysis> analyses,
        int limit = 16)
    {
        var counts = new Dictionary<string, (string Display, int Count)>(StringComparer.OrdinalIgnoreCase);

        foreach (var analysis in analyses.Values)
        {
            var seenInMedia = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var tag in analysis.Tags)
            {
                if (!string.IsNullOrWhiteSpace(tag.Label) && seenInMedia.Add(tag.Label))
                {
                    if (counts.TryGetValue(tag.Label, out var cur))
                        counts[tag.Label] = (cur.Display, cur.Count + 1);
                    else
                        counts[tag.Label] = (tag.Label, 1);
                }

                if (!string.IsNullOrWhiteSpace(tag.Category) &&
                    !tag.Category.Equals("Objekt", StringComparison.OrdinalIgnoreCase) &&
                    !tag.Category.Equals("Sonstiges", StringComparison.OrdinalIgnoreCase) &&
                    seenInMedia.Add(tag.Category))
                {
                    if (counts.TryGetValue(tag.Category, out var curCat))
                        counts[tag.Category] = (curCat.Display, curCat.Count + 1);
                    else
                        counts[tag.Category] = (tag.Category, 1);
                }
            }
        }

        return counts.Values
            .OrderByDescending(v => v.Count)
            .ThenBy(v => v.Display, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Max(1, limit))
            .Select(v => (v.Display, v.Count))
            .ToList();
    }
}
