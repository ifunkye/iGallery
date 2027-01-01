using System.Reflection;
using System.Text;
using iGallery.Core.Models;

namespace iGallery.Core.Services;

public sealed record AiLabelEntry(int Index, string EnglishLabel, string GermanLabel, string[] Categories);

public sealed class AiLabelCatalog
{
    private const string ResourceName = "iGallery.Core.Resources.imagenet_labels_de.tsv";
    private readonly Dictionary<int, AiLabelEntry> _entriesByIndex;

    private static readonly Lazy<AiLabelCatalog> SharedInstance = new(() => new AiLabelCatalog());
    public static AiLabelCatalog Default => SharedInstance.Value;

    public int Count => _entriesByIndex.Count;

    private AiLabelCatalog()
    {
        var assembly = Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded resource '{ResourceName}' not found.");
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var map = new Dictionary<int, AiLabelEntry>(1024);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var parts = line.Split('\t');
            if (parts.Length < 4 || !int.TryParse(parts[0], out var index)) continue;

            var en = parts[1].Trim();
            var de = parts[2].Trim();
            var cats = parts[3]
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            map[index] = new AiLabelEntry(index, en, de, cats);
        }

        _entriesByIndex = map;
    }

    public AiLabelEntry? GetEntry(int classIndex) =>
        _entriesByIndex.TryGetValue(classIndex, out var entry) ? entry : null;

    public (List<AiTag> Tags, List<string> SearchTokens) BuildTagsFromProbabilities(
        ReadOnlySpan<float> scores,
        float minConfidence = 0.12f,
        int maxTags = 6)
    {
        if (scores.Length == 0)
            return (new List<AiTag>(), new List<string>());

        var probs = EnsureProbabilities(scores);
        var limit = Math.Clamp(maxTags, 1, 20);
        var threshold = Math.Clamp(minConfidence, 0.01f, 0.99f);

        // Single-pass top-K selection without sorting all 1,000 classes.
        var topIdx = new int[Math.Min(limit, probs.Length)];
        var topVal = new float[topIdx.Length];
        var filled = 0;

        for (var i = 0; i < probs.Length; i++)
        {
            var val = probs[i];
            if (val <= 0f || float.IsNaN(val)) continue;

            if (filled < topIdx.Length)
            {
                var pos = filled++;
                while (pos > 0 && topVal[pos - 1] < val)
                {
                    topVal[pos] = topVal[pos - 1];
                    topIdx[pos] = topIdx[pos - 1];
                    pos--;
                }
                topVal[pos] = val;
                topIdx[pos] = i;
            }
            else if (val > topVal[filled - 1])
            {
                var pos = filled - 1;
                while (pos > 0 && topVal[pos - 1] < val)
                {
                    topVal[pos] = topVal[pos - 1];
                    topIdx[pos] = topIdx[pos - 1];
                    pos--;
                }
                topVal[pos] = val;
                topIdx[pos] = i;
            }
        }

        var tags = new List<AiTag>(filled);
        var tokenSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddSearchToken(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            var clean = raw.Trim();
            tokenSet.Add(clean);
            var norm = AiSearchService.NormalizeToken(clean);
            if (!string.IsNullOrWhiteSpace(norm))
                tokenSet.Add(norm);
        }

        for (var i = 0; i < filled; i++)
        {
            var idx = topIdx[i];
            var conf = topVal[i];
            if (i > 0 && conf < threshold)
                break;

            // Include top-1 if it reaches at least 40% of threshold so valid images aren't blank.
            if (i == 0 && conf < threshold * 0.4f)
                break;

            var entry = GetEntry(idx);
            if (entry is null) continue;

            var primaryCat = entry.Categories.FirstOrDefault() ?? "Objekt";
            tags.Add(new AiTag
            {
                Label = entry.GermanLabel,
                EnglishLabel = entry.EnglishLabel,
                Confidence = MathF.Round(conf, 4),
                Category = primaryCat
            });

            AddSearchToken(entry.GermanLabel);
            AddSearchToken(entry.EnglishLabel);
            foreach (var part in entry.GermanLabel.Split([' ', '-', '/'], StringSplitOptions.RemoveEmptyEntries))
                AddSearchToken(part);
            foreach (var part in entry.EnglishLabel.Split([' ', '-', '/'], StringSplitOptions.RemoveEmptyEntries))
                AddSearchToken(part);
            foreach (var cat in entry.Categories)
                AddSearchToken(cat);
        }

        return (tags, tokenSet.ToList());
    }

    public static float[] EnsureProbabilities(ReadOnlySpan<float> values)
    {
        var result = new float[values.Length];
        if (values.Length == 0) return result;

        var hasNegative = false;
        var hasOverOne = false;
        var finiteCount = 0;
        var anyNonZero = false;
        var sum = 0.0;
        var max = float.NegativeInfinity;

        for (var i = 0; i < values.Length; i++)
        {
            var v = values[i];
            if (float.IsNaN(v) || float.IsInfinity(v))
            {
                result[i] = float.NegativeInfinity;
                continue;
            }

            finiteCount++;
            if (v != 0f) anyNonZero = true;
            if (v < 0f) hasNegative = true;
            if (v > 1.001f) hasOverOne = true;
            if (v > max) max = v;
            sum += v;
            result[i] = v;
        }

        // Degenerate all-NaN / all-zero input yields zeros (never emits a bogus top class).
        if (finiteCount == 0 || !anyNonZero)
        {
            Array.Clear(result);
            return result;
        }

        // If already normalized probabilities, return directly (clearing non-finite slots to 0).
        if (!hasNegative && !hasOverOne && sum >= 0.90 && sum <= 1.10)
        {
            for (var i = 0; i < result.Length; i++)
            {
                if (float.IsNegativeInfinity(result[i]))
                    result[i] = 0f;
            }
            return result;
        }

        // Apply numerically stable softmax (non-finite inputs map to exp(-inf) = 0).
        var expSum = 0.0;
        for (var i = 0; i < result.Length; i++)
        {
            if (float.IsNegativeInfinity(result[i]))
            {
                result[i] = 0f;
                continue;
            }

            var e = Math.Exp(result[i] - max);
            result[i] = (float)e;
            expSum += e;
        }

        if (expSum > 0)
        {
            var inv = (float)(1.0 / expSum);
            for (var i = 0; i < result.Length; i++)
                result[i] *= inv;
        }

        return result;
    }
}
