using iGallery.Core.Models;

namespace iGallery.Core.Services;

public static class AiSearchService
{
    private static readonly Dictionary<string, string> SpecialSingularMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["baeren"] = "baer",
        ["bären"] = "bär",
        ["voegel"] = "vogel",
        ["vögel"] = "vogel",
        ["haeuser"] = "haus",
        ["häuser"] = "haus",
        ["baeume"] = "baum",
        ["bäume"] = "baum",
        ["hunde"] = "hund",
        ["katzen"] = "katze",
        ["autos"] = "auto",
        ["berge"] = "berg",
        ["blumen"] = "blume",
        ["pferde"] = "pferd",
        ["fische"] = "fisch",
        ["pilze"] = "pilz",
        ["staedte"] = "stadt",
        ["städte"] = "stadt",
        ["straende"] = "strand",
        ["strände"] = "strand",
        ["schiffe"] = "schiff",
        ["boote"] = "boot",
        ["zuege"] = "zug",
        ["züge"] = "zug",
        ["woelfe"] = "wolf",
        ["wölfe"] = "wolf",
        ["fuechse"] = "fuchs",
        ["füchse"] = "fuchs",
        ["tiere"] = "tier",
        ["wildtiere"] = "wildtier",
        ["haustiere"] = "haustier",
        ["pflanzen"] = "pflanze",
        ["buecher"] = "buch",
        ["bücher"] = "buch",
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

    public static string NormalizeToken(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var s = text.Trim().ToLowerInvariant()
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

                if (analysis is not null)
                {
                    foreach (var tag in analysis.Tags)
                    {
                        var deLower = tag.Label.ToLowerInvariant();
                        var deNorm = NormalizeToken(tag.Label);
                        var enLower = tag.EnglishLabel.ToLowerInvariant();
                        var catLower = tag.Category.ToLowerInvariant();
                        var catNorm = NormalizeToken(tag.Category);

                        var confWeight = 0.5 + tag.Confidence * 1.5;

                        if (deLower == raw || deNorm == norm || enLower == raw)
                        {
                            termScore = Math.Max(termScore, 100.0 * confWeight);
                            matchedTags.Add(tag.Label);
                        }
                        else if (deLower.Contains(raw, StringComparison.Ordinal) ||
                                 deNorm.Contains(norm, StringComparison.Ordinal) ||
                                 enLower.Contains(raw, StringComparison.Ordinal))
                        {
                            termScore = Math.Max(termScore, 80.0 * confWeight);
                            matchedTags.Add(tag.Label);
                        }
                        else if (catLower == raw || catNorm == norm)
                        {
                            termScore = Math.Max(termScore, 65.0 * confWeight);
                            matchedTags.Add(tag.Category);
                        }
                        else if (catLower.Contains(raw, StringComparison.Ordinal) ||
                                 catNorm.Contains(norm, StringComparison.Ordinal))
                        {
                            termScore = Math.Max(termScore, 50.0 * confWeight);
                            matchedTags.Add(tag.Category);
                        }
                    }

                    if (termScore < 55.0)
                    {
                        foreach (var tok in analysis.SearchTokens)
                        {
                            var tokLower = tok.ToLowerInvariant();
                            var tokNorm = NormalizeToken(tok);
                            if (tokLower == raw || tokNorm == norm)
                            {
                                termScore = Math.Max(termScore, 60.0);
                                var bestTag = analysis.Tags.FirstOrDefault()?.Label;
                                matchedTags.Add(bestTag ?? tok);
                                break;
                            }
                            if (tokLower.Contains(raw, StringComparison.Ordinal) ||
                                (norm.Length >= 3 && tokNorm.Contains(norm, StringComparison.Ordinal)))
                            {
                                termScore = Math.Max(termScore, 42.0);
                                var bestTag = analysis.Tags.FirstOrDefault()?.Label;
                                matchedTags.Add(bestTag ?? tok);
                            }
                        }
                    }
                }

                // Secondary match against filename / directory name.
                if (fileLower.Contains(raw, StringComparison.Ordinal) ||
                    (norm.Length >= 3 && fileNorm.Contains(norm, StringComparison.Ordinal)))
                {
                    termScore = Math.Max(termScore, 28.0);
                }
                else if (dirLower.Contains(raw, StringComparison.Ordinal) ||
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
