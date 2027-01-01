using System.Text.Json;
using Android.Content;
using Android.Graphics;
using Android.Media;
using iGallery.Core.Models;
using iGallery.Core.Services;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using AndroidUri = Android.Net.Uri;

namespace iGallery.Android.Services;

public sealed class LocalAiAnalyzerService
{
    public const string ModelDisplayName = "MobileNetV3-Large (ONNX, Lokal)";
    public const string ModelVersion = "mobilenetv3_large_100_v1";
    private const string ModelAssetPath = "ai/mobilenetv3_large_100.onnx";
    private const string ModelFileName = "mobilenetv3_large_100.onnx";
    private const int DefaultInputSize = 224;

    private readonly Context _context;
    private readonly Func<AppSettings> _getSettings;
    private readonly LocalMediaRepository _localMedia;
    private readonly ThumbnailCacheService _thumbnails;
    private readonly string _indexPath;
    private readonly string _modelPath;

    private readonly object _indexLock = new();
    private readonly object _sessionLock = new();
    private readonly object _batchLock = new();
    private readonly SemaphoreSlim _inferenceGate = new(1, 1);
    private readonly Task _indexLoadTask;

    private Dictionary<string, MediaAiAnalysis> _index = new(StringComparer.OrdinalIgnoreCase);
    private int _analyzedCount;
    private long _lastAnalyzedUtcTicks;
    private InferenceSession? _session;
    private string _inputName = "pixel_values";
    private bool _isNchw = true;
    private int _inputWidth = DefaultInputSize;
    private int _inputHeight = DefaultInputSize;
    private int[]? _reusablePixels;
    private volatile bool _isBatchRunning;
    private CancellationTokenSource? _batchCts;

    public event Action<AiAnalysisProgress>? ProgressChanged;
    public event Action<string>? ItemAnalyzed;
    public event Action? IndexLoaded;

    public bool IsBatchRunning => _isBatchRunning;
    public bool IsIndexLoaded => _indexLoadTask.IsCompleted;
    public AiAnalysisProgress LastProgress { get; private set; } = new();

    public int AnalyzedCount => Volatile.Read(ref _analyzedCount);

    public DateTime? LastAnalyzedUtc
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastAnalyzedUtcTicks);
            return ticks > 0 ? new DateTime(ticks, DateTimeKind.Utc) : null;
        }
    }

    public LocalAiAnalyzerService(
        Context context,
        Func<AppSettings> getSettings,
        LocalMediaRepository localMedia,
        ThumbnailCacheService thumbnails)
    {
        _context = context.ApplicationContext!;
        _getSettings = getSettings;
        _localMedia = localMedia;
        _thumbnails = thumbnails;

        var filesDir = _context.FilesDir!.AbsolutePath;
        _indexPath = System.IO.Path.Combine(filesDir, "ai_tags_index.json");
        var modelDir = System.IO.Path.Combine(filesDir, "ai");
        Directory.CreateDirectory(modelDir);
        _modelPath = System.IO.Path.Combine(modelDir, ModelFileName);

        // Load potentially multi-megabyte JSON index off the UI thread so cold start stays instant.
        _indexLoadTask = Task.Run(LoadIndex);
    }

    public Task WaitForIndexLoadedAsync(CancellationToken ct = default) =>
        _indexLoadTask.IsCompleted ? Task.CompletedTask : _indexLoadTask.WaitAsync(ct);

    public MediaAiAnalysis? GetAnalysis(string mediaKey)
    {
        if (string.IsNullOrWhiteSpace(mediaKey)) return null;
        lock (_indexLock)
            return _index.TryGetValue(mediaKey, out var value) ? value : null;
    }

    public IReadOnlyDictionary<string, MediaAiAnalysis> GetAllAnalysesSnapshot()
    {
        lock (_indexLock)
            return new Dictionary<string, MediaAiAnalysis>(_index, StringComparer.OrdinalIgnoreCase);
    }

    public async Task<MediaAiAnalysis?> AnalyzeSingleAsync(
        MediaItem item,
        bool forceReanalyze = false,
        CancellationToken ct = default)
    {
        await WaitForIndexLoadedAsync(ct).ConfigureAwait(false);

        if (!forceReanalyze)
        {
            var existing = GetAnalysis(item.Key);
            if (existing is not null && existing.ModelVersion == ModelVersion)
                return existing;
        }

        var settings = _getSettings();
        if (!settings.AiAnalysisEnabled)
            return null;

        if (item.IsVideo && !settings.AiIncludeVideos)
            return null;

        await _inferenceGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await Task.Run(() => RunInferenceForItem(item, settings, ct), ct).ConfigureAwait(false);
            if (result is not null)
            {
                lock (_indexLock)
                {
                    _index[item.Key] = result;
                    UpdateIndexMetaLocked(result.AnalyzedUtc);
                }
                SaveIndexSnapshot();
                ItemAnalyzed?.Invoke(item.Key);
            }
            return result;
        }
        finally
        {
            _inferenceGate.Release();
        }
    }

    public bool StartBatchAnalysis(IReadOnlyList<MediaItem> items, bool reanalyzeAll = false)
    {
        var settings = _getSettings();
        if (!settings.AiAnalysisEnabled)
            return false;

        CancellationToken ct;
        lock (_batchLock)
        {
            if (_isBatchRunning)
                return false;

            _batchCts?.Dispose();
            _batchCts = new CancellationTokenSource();
            ct = _batchCts.Token;
            _isBatchRunning = true;
        }

        var itemsSnapshot = items.ToList();

        _ = Task.Run(async () =>
        {
            var processed = 0;
            var analyzed = 0;
            var failed = 0;
            var dirtySinceSave = 0;
            var totalCandidates = 0;

            try
            {
                await WaitForIndexLoadedAsync(ct).ConfigureAwait(false);

                var candidates = itemsSnapshot.Where(i =>
                {
                    if (i.IsVideo && !settings.AiIncludeVideos) return false;
                    if (!i.HasLocalCopy && !settings.AiIncludeRemoteMedia) return false;
                    if (!reanalyzeAll)
                    {
                        lock (_indexLock)
                        {
                            if (_index.TryGetValue(i.Key, out var existing) && existing.ModelVersion == ModelVersion)
                                return false;
                        }
                    }
                    return true;
                }).ToList();

                totalCandidates = candidates.Count;
                if (totalCandidates == 0)
                    return;

                foreach (var item in candidates)
                {
                    if (ct.IsCancellationRequested)
                        break;

                    var currentProgress = new AiAnalysisProgress
                    {
                        Processed = processed,
                        Total = totalCandidates,
                        AnalyzedCount = analyzed,
                        FailedCount = failed,
                        CurrentFileName = item.FileName,
                        IsRunning = true
                    };
                    LastProgress = currentProgress;
                    ProgressChanged?.Invoke(currentProgress);

                    await _inferenceGate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        var result = RunInferenceForItem(item, settings, ct);
                        if (result is not null)
                        {
                            lock (_indexLock)
                            {
                                _index[item.Key] = result;
                                UpdateIndexMetaLocked(result.AnalyzedUtc);
                            }
                            analyzed++;
                            dirtySinceSave++;
                            ItemAnalyzed?.Invoke(item.Key);
                        }
                        else
                        {
                            failed++;
                        }
                    }
                    catch (System.OperationCanceledException)
                    {
                        break;
                    }
                    catch
                    {
                        failed++;
                    }
                    finally
                    {
                        _inferenceGate.Release();
                    }

                    processed++;
                    if (dirtySinceSave >= 10)
                    {
                        SaveIndexSnapshot();
                        dirtySinceSave = 0;
                    }
                }
            }
            catch (System.OperationCanceledException)
            {
                // Cancelled before/during index wait.
            }
            finally
            {
                if (dirtySinceSave > 0)
                {
                    SaveIndexSnapshot();
                }

                lock (_batchLock)
                {
                    _isBatchRunning = false;
                }

                var done = new AiAnalysisProgress
                {
                    Processed = processed,
                    Total = totalCandidates,
                    AnalyzedCount = analyzed,
                    FailedCount = failed,
                    CurrentFileName = string.Empty,
                    IsRunning = false
                };
                LastProgress = done;
                ProgressChanged?.Invoke(done);
            }
        });

        return true;
    }

    public void CancelBatchAnalysis()
    {
        lock (_batchLock)
        {
            try
            {
                _batchCts?.Cancel();
            }
            catch
            {
                // Ignore cancellation errors.
            }
        }
    }

    public void ClearAllAnalyses()
    {
        CancelBatchAnalysis();
        lock (_indexLock)
        {
            _index.Clear();
            Volatile.Write(ref _analyzedCount, 0);
            Interlocked.Exchange(ref _lastAnalyzedUtcTicks, 0);
            try
            {
                if (File.Exists(_indexPath))
                    File.Delete(_indexPath);
            }
            catch
            {
                // Ignore delete errors.
            }
        }
    }

    public void TrimMemory()
    {
        lock (_sessionLock)
        {
            try { _session?.Dispose(); } catch { }
            _session = null;
        }
    }

    private InferenceSession EnsureSession()
    {
        lock (_sessionLock)
        {
            if (_session is not null)
                return _session;

            EnsureModelFileExtracted();

            using var opts = new SessionOptions
            {
                IntraOpNumThreads = 2,
                InterOpNumThreads = 1,
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
            };

            _session = new InferenceSession(_modelPath, opts);

            var inputMeta = _session.InputMetadata.First();
            _inputName = inputMeta.Key;
            var dims = inputMeta.Value.Dimensions;
            if (dims.Length == 4)
            {
                // Detect NCHW [1, 3, H, W] vs NHWC [1, H, W, 3]
                if (dims[1] == 3)
                {
                    _isNchw = true;
                    _inputHeight = dims[2] > 0 ? dims[2] : DefaultInputSize;
                    _inputWidth = dims[3] > 0 ? dims[3] : DefaultInputSize;
                }
                else if (dims[3] == 3)
                {
                    _isNchw = false;
                    _inputHeight = dims[1] > 0 ? dims[1] : DefaultInputSize;
                    _inputWidth = dims[2] > 0 ? dims[2] : DefaultInputSize;
                }
            }

            return _session;
        }
    }

    private void EnsureModelFileExtracted()
    {
        using var assetStream = _context.Assets!.Open(ModelAssetPath);
        if (File.Exists(_modelPath))
        {
            var existingLen = new FileInfo(_modelPath).Length;
            if (existingLen > 100_000)
                return;
        }

        var tmpPath = _modelPath + ".tmp";
        using (var fs = File.Create(tmpPath))
        {
            assetStream.CopyTo(fs);
        }
        File.Move(tmpPath, _modelPath, overwrite: true);
    }

    private MediaAiAnalysis? RunInferenceForItem(MediaItem item, AppSettings settings, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        using var rawBmp = LoadBitmapForAnalysis(item, Math.Max(_inputWidth, DefaultInputSize));
        if (rawBmp is null || rawBmp.IsRecycled)
            return null;

        var session = EnsureSession();
        Bitmap? ownedResized = null;
        Bitmap sourceForPixels;
        if (rawBmp.Width == _inputWidth && rawBmp.Height == _inputHeight)
        {
            sourceForPixels = rawBmp;
        }
        else
        {
            ownedResized = Bitmap.CreateScaledBitmap(rawBmp, _inputWidth, _inputHeight, true);
            if (ownedResized is null || ownedResized.IsRecycled)
                return null;
            sourceForPixels = ownedResized;
        }

        try
        {
            var pixelCount = _inputWidth * _inputHeight;
            if (_reusablePixels is null || _reusablePixels.Length != pixelCount)
                _reusablePixels = new int[pixelCount];

            sourceForPixels.GetPixels(_reusablePixels, 0, _inputWidth, 0, 0, _inputWidth, _inputHeight);

            var dominantHex = ComputeDominantColorHex(_reusablePixels);

            var inputTensor = _isNchw
                ? BuildNchwTensor(_reusablePixels, _inputWidth, _inputHeight)
                : BuildNhwcTensor(_reusablePixels, _inputWidth, _inputHeight);

            var inputs = new List<NamedOnnxValue>(1)
            {
                NamedOnnxValue.CreateFromTensor(_inputName, inputTensor)
            };

            using var results = session.Run(inputs);
            var output = results.First().AsEnumerable<float>().ToArray();

            var (tags, tokens) = AiLabelCatalog.Default.BuildTagsFromProbabilities(
                output,
                settings.AiMinConfidence,
                settings.AiMaxTagsPerMedia);

            return new MediaAiAnalysis
            {
                MediaKey = item.Key,
                FileName = item.FileName,
                DirectoryName = item.DirectoryName,
                AnalyzedUtc = DateTime.UtcNow,
                ModelVersion = ModelVersion,
                Tags = tags,
                SearchTokens = tokens,
                DominantColorHex = dominantHex
            };
        }
        finally
        {
            if (ownedResized is not null)
            {
                if (!ownedResized.IsRecycled)
                    ownedResized.Recycle();
                ownedResized.Dispose();
            }
            if (!rawBmp.IsRecycled)
                rawBmp.Recycle();
        }
    }

    private static DenseTensor<float> BuildNchwTensor(int[] pixels, int w, int h)
    {
        var planeSize = w * h;
        var data = new float[3 * planeSize];
        const float inv255R = 1f / (255f * 0.229f);
        const float inv255G = 1f / (255f * 0.224f);
        const float inv255B = 1f / (255f * 0.225f);
        const float biasR = -0.485f / 0.229f;
        const float biasG = -0.456f / 0.224f;
        const float biasB = -0.406f / 0.225f;

        var gOffset = planeSize;
        var bOffset = planeSize * 2;
        for (var i = 0; i < planeSize; i++)
        {
            var c = pixels[i];
            data[i] = ((c >> 16) & 0xFF) * inv255R + biasR;
            data[gOffset + i] = ((c >> 8) & 0xFF) * inv255G + biasG;
            data[bOffset + i] = (c & 0xFF) * inv255B + biasB;
        }
        return new DenseTensor<float>(data, [1, 3, h, w]);
    }

    private static DenseTensor<float> BuildNhwcTensor(int[] pixels, int w, int h)
    {
        var planeSize = w * h;
        var data = new float[3 * planeSize];
        const float inv255R = 1f / (255f * 0.229f);
        const float inv255G = 1f / (255f * 0.224f);
        const float inv255B = 1f / (255f * 0.225f);
        const float biasR = -0.485f / 0.229f;
        const float biasG = -0.456f / 0.224f;
        const float biasB = -0.406f / 0.225f;

        var dst = 0;
        for (var i = 0; i < planeSize; i++)
        {
            var c = pixels[i];
            data[dst++] = ((c >> 16) & 0xFF) * inv255R + biasR;
            data[dst++] = ((c >> 8) & 0xFF) * inv255G + biasG;
            data[dst++] = (c & 0xFF) * inv255B + biasB;
        }
        return new DenseTensor<float>(data, [1, h, w, 3]);
    }

    private Bitmap? LoadBitmapForAnalysis(MediaItem item, int targetSize)
    {
        if (item.HasLocalCopy)
        {
            if (item.IsVideo)
                return DecodeLocalVideoFrame(item);
            return DecodeLocalImageSampled(item, targetSize);
        }

        // For remote-only media, try loading cached thumbnail synchronously via helper.
        var cachedMem = _thumbnails.TryGetMemoryCachedThumbnail(item, 420);
        if (cachedMem is not null && !cachedMem.IsRecycled)
            return cachedMem.Copy(Bitmap.Config.Argb8888!, false);

        try
        {
            var remoteBmp = _thumbnails.LoadThumbnailAsync(item, 420).GetAwaiter().GetResult();
            if (remoteBmp is not null && !remoteBmp.IsRecycled)
                return remoteBmp.Copy(Bitmap.Config.Argb8888!, false);
        }
        catch
        {
            // Ignore remote fetch errors during analysis.
        }

        return null;
    }

    private Bitmap? DecodeLocalImageSampled(MediaItem item, int targetSize)
    {
        try
        {
            var bounds = new BitmapFactory.Options { InJustDecodeBounds = true };
            using (var s1 = _localMedia.OpenReadStream(item))
            {
                BitmapFactory.DecodeStream(s1, null, bounds);
            }

            if (bounds.OutWidth <= 0 || bounds.OutHeight <= 0)
                return null;

            var sample = 1;
            var minDim = Math.Min(bounds.OutWidth, bounds.OutHeight);
            while (minDim / (sample * 2) >= targetSize)
                sample *= 2;

            var opts = new BitmapFactory.Options
            {
                InSampleSize = sample,
                InPreferredConfig = Bitmap.Config.Argb8888
            };
            using var s2 = _localMedia.OpenReadStream(item);
            return BitmapFactory.DecodeStream(s2, null, opts);
        }
        catch
        {
            return null;
        }
    }

    private Bitmap? DecodeLocalVideoFrame(MediaItem item)
    {
        try
        {
            using var retriever = new MediaMetadataRetriever();
            if (!string.IsNullOrWhiteSpace(item.ContentUri))
                retriever.SetDataSource(_context, AndroidUri.Parse(item.ContentUri));
            else if (!string.IsNullOrWhiteSpace(item.LocalPath) && File.Exists(item.LocalPath))
                retriever.SetDataSource(item.LocalPath);
            else
                return null;

            return retriever.GetFrameAtTime(1_000_000, Option.ClosestSync) ?? retriever.FrameAtTime;
        }
        catch
        {
            return null;
        }
    }

    private static string ComputeDominantColorHex(int[] pixels)
    {
        long sumR = 0, sumG = 0, sumB = 0;
        var count = 0;
        const int step = 8;

        for (var i = 0; i < pixels.Length; i += step)
        {
            var c = pixels[i];
            var r = (c >> 16) & 0xFF;
            var g = (c >> 8) & 0xFF;
            var b = c & 0xFF;
            sumR += r;
            sumG += g;
            sumB += b;
            count++;
        }

        if (count == 0) return "#7C9BFF";
        var avgR = (int)Math.Clamp(sumR / count, 0, 255);
        var avgG = (int)Math.Clamp(sumG / count, 0, 255);
        var avgB = (int)Math.Clamp(sumB / count, 0, 255);
        return $"#{avgR:X2}{avgG:X2}{avgB:X2}";
    }

    private void UpdateIndexMetaLocked(DateTime candidateUtc)
    {
        Volatile.Write(ref _analyzedCount, _index.Count);
        var ticks = candidateUtc.ToUniversalTime().Ticks;
        var current = Interlocked.Read(ref _lastAnalyzedUtcTicks);
        if (ticks > current)
            Interlocked.Exchange(ref _lastAnalyzedUtcTicks, ticks);
    }

    private void LoadIndex()
    {
        try
        {
            if (!File.Exists(_indexPath))
                return;

            // Read & deserialize off-lock so concurrent UI reads never stall during cold start.
            var json = File.ReadAllText(_indexPath);
            var loaded = JsonSerializer.Deserialize<Dictionary<string, MediaAiAnalysis>>(json);
            if (loaded is not null)
            {
                var normalized = new Dictionary<string, MediaAiAnalysis>(loaded, StringComparer.OrdinalIgnoreCase);
                var maxTicks = normalized.Count > 0 ? normalized.Values.Max(a => a.AnalyzedUtc.ToUniversalTime().Ticks) : 0L;
                lock (_indexLock)
                {
                    // Merge any entries that may have been analyzed while loading.
                    foreach (var kv in _index)
                        normalized[kv.Key] = kv.Value;
                    _index = normalized;
                    Volatile.Write(ref _analyzedCount, _index.Count);
                    var current = Interlocked.Read(ref _lastAnalyzedUtcTicks);
                    if (maxTicks > current)
                        Interlocked.Exchange(ref _lastAnalyzedUtcTicks, maxTicks);
                }
            }
        }
        catch
        {
            lock (_indexLock)
            {
                _index = new Dictionary<string, MediaAiAnalysis>(StringComparer.OrdinalIgnoreCase);
                Volatile.Write(ref _analyzedCount, 0);
                Interlocked.Exchange(ref _lastAnalyzedUtcTicks, 0);
            }
        }
        finally
        {
            IndexLoaded?.Invoke();
        }
    }

    private void SaveIndexSnapshot()
    {
        try
        {
            Dictionary<string, MediaAiAnalysis> snapshot;
            lock (_indexLock)
            {
                snapshot = new Dictionary<string, MediaAiAnalysis>(_index, StringComparer.OrdinalIgnoreCase);
            }

            // Serialize and write outside _indexLock so UI reads never stall during batch analysis.
            var tmp = _indexPath + ".tmp";
            var json = JsonSerializer.Serialize(snapshot);
            File.WriteAllText(tmp, json);
            File.Move(tmp, _indexPath, overwrite: true);
        }
        catch
        {
            // Ignore persistence errors.
        }
    }
}
