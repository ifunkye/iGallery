using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Android.Content;
using Android.Graphics;
using Android.Media;
using Android.OS;
using Android.Util;
using iGallery.Core.Models;
using iGallery.Core.Services;
using AndroidExif = AndroidX.ExifInterface.Media.ExifInterface;
using AndroidUri = Android.Net.Uri;

namespace iGallery.Android.Services;

public sealed class ThumbnailCacheService
{
    private const int MaxRemoteWorkers = 3;
    private const long MaxRemoteVideoThumbBytes = 80L * 1024L * 1024L;
    private const long MaxPrefetchBytes = 25L * 1024L * 1024L;

    private readonly Context _context;
    private readonly LruCache _memoryCache;
    private readonly LruCache _fullImageCache;
    private readonly string _thumbDir;
    private readonly string _remoteFullDir;
    private readonly string _remoteIndexPath;
    private readonly Func<ServerConfig> _getServerConfig;

    // In-flight deduplication so identical remote downloads never run twice in parallel.
    private readonly ConcurrentDictionary<string, Task<Bitmap?>> _inFlightThumbs = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task<string?>> _inFlightFullFiles = new(StringComparer.OrdinalIgnoreCase);

    // Pooled remote clients (up to MaxRemoteWorkers) keyed to current server signature.
    private readonly object _poolLock = new();
    private readonly ConcurrentBag<IRemoteStorageClient> _idleClients = new();
    private string _poolServerSig = string.Empty;

    // In-memory disk-cache existence indexes so scrolling NEVER executes File.Exists on the UI thread.
    private readonly ConcurrentDictionary<string, byte> _knownDiskThumbFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _knownRemoteFullFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _localDecodeLimiter = new(4, 4);

    // LIFO scheduler for remote thumbnail downloads: newly scrolled-in visible items run first.
    private readonly object _queueLock = new();
    private readonly LinkedList<RemoteThumbWorkItem> _lifoQueue = new();
    private int _activeWorkers;

    public ThumbnailCacheService(Context context, Func<ServerConfig> getServerConfig)
    {
        _context = context.ApplicationContext!;
        _getServerConfig = getServerConfig;

        var maxHeapKb = (int)(Java.Lang.Runtime.GetRuntime()!.MaxMemory() / 1024L);
        var thumbCacheKb = Math.Clamp(maxHeapKb / 10, 16 * 1024, 48 * 1024);
        var fullCacheKb = Math.Clamp(maxHeapKb / 12, 12 * 1024, 32 * 1024);
        _memoryCache = new BitmapLruCache(thumbCacheKb);
        _fullImageCache = new BitmapLruCache(fullCacheKb);

        _thumbDir = System.IO.Path.Combine(_context.CacheDir!.AbsolutePath, "thumbs");
        _remoteFullDir = System.IO.Path.Combine(_context.CacheDir!.AbsolutePath, "remote_preview");
        _remoteIndexPath = System.IO.Path.Combine(_context.CacheDir!.AbsolutePath, "remote_index.json");
        Directory.CreateDirectory(_thumbDir);
        Directory.CreateDirectory(_remoteFullDir);

        _ = Task.Run(IndexExistingCacheFiles);
    }

    private void IndexExistingCacheFiles()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(_thumbDir))
                _knownDiskThumbFiles.TryAdd(System.IO.Path.GetFileName(f), 0);
        }
        catch { }

        try
        {
            foreach (var f in Directory.EnumerateFiles(_remoteFullDir))
            {
                var name = System.IO.Path.GetFileName(f);
                if (!name.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
                    _knownRemoteFullFiles.TryAdd(name, 0);
            }
        }
        catch { }
    }

    public Bitmap? TryGetMemoryCachedThumbnail(MediaItem item, int targetSizePx)
    {
        var cacheKey = $"{item.Key}_{targetSizePx}";
        return _memoryCache.Get(cacheKey) is Bitmap memBmp && !memBmp.IsRecycled
            ? memBmp
            : null;
    }

    public bool HasCachedThumbnail(MediaItem item, int targetSizePx)
    {
        var cacheKey = $"{item.Key}_{targetSizePx}";
        if (_memoryCache.Get(cacheKey) is Bitmap memBmp && !memBmp.IsRecycled)
            return true;

        var thumbFileName = $"{HashKey(cacheKey)}.jpg";
        if (_knownDiskThumbFiles.ContainsKey(thumbFileName))
            return true;

        return HasCachedFullFile(item);
    }

    public bool HasCachedFullFile(MediaItem item)
    {
        if (string.IsNullOrWhiteSpace(item.RemotePath))
            return false;
        var fullName = System.IO.Path.GetFileName(GetRemoteCachedFilePath(item));
        return _knownRemoteFullFiles.ContainsKey(fullName);
    }

    public void SaveRemoteIndexCache(List<RemoteFileInfo> remoteFiles)
    {
        try
        {
            var tmp = _remoteIndexPath + ".tmp";
            var json = JsonSerializer.Serialize(remoteFiles);
            File.WriteAllText(tmp, json);
            File.Move(tmp, _remoteIndexPath, overwrite: true);
        }
        catch
        {
            // Ignore cache write errors.
        }
    }

    public List<RemoteFileInfo> LoadRemoteIndexCache()
    {
        try
        {
            if (!File.Exists(_remoteIndexPath))
                return new List<RemoteFileInfo>();

            var json = File.ReadAllText(_remoteIndexPath);
            return JsonSerializer.Deserialize<List<RemoteFileInfo>>(json) ?? new List<RemoteFileInfo>();
        }
        catch
        {
            return new List<RemoteFileInfo>();
        }
    }

    public async Task<Bitmap?> LoadThumbnailAsync(MediaItem item, int targetSizePx, CancellationToken ct = default)
    {
        var cacheKey = $"{item.Key}_{targetSizePx}_{item.SizeBytes}_{item.DateTakenUtc.Ticks}";
        if (_memoryCache.Get(cacheKey) is Bitmap memBmp && !memBmp.IsRecycled)
            return memBmp;

        var diskFileName = $"{HashKey(cacheKey)}.jpg";
        var diskPath = System.IO.Path.Combine(_thumbDir, diskFileName);
        if (_knownDiskThumbFiles.ContainsKey(diskFileName))
        {
            await _localDecodeLimiter.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var fromDisk = await Task.Run(() =>
                {
                    if (!File.Exists(diskPath)) return null;
                    // Disk thumbnails are always JPEG (no alpha), so RGB_565 halves RAM usage.
                    var opts = new BitmapFactory.Options { InPreferredConfig = Bitmap.Config.Rgb565 };
                    return BitmapFactory.DecodeFile(diskPath, opts);
                }, ct).ConfigureAwait(false);
                if (fromDisk is not null)
                {
                    _memoryCache.Put(cacheKey, fromDisk);
                    return fromDisk;
                }
                _knownDiskThumbFiles.TryRemove(diskFileName, out _);
            }
            finally
            {
                _localDecodeLimiter.Release();
            }
        }

        if (item.HasLocalCopy)
        {
            await _localDecodeLimiter.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var decodedLocal = await Task.Run(() => DecodeLocalThumbnail(item, targetSizePx), ct).ConfigureAwait(false);
                if (decodedLocal is not null)
                    StoreThumbInCache(cacheKey, diskPath, decodedLocal);
                return decodedLocal;
            }
            finally
            {
                _localDecodeLimiter.Release();
            }
        }

        if (!item.HasRemoteCopy || string.IsNullOrWhiteSpace(item.RemotePath))
            return null;

        // If full remote file is already cached, decode locally immediately without entering the network queue.
        var cachedFull = GetRemoteCachedFilePath(item);
        if (File.Exists(cachedFull) && new FileInfo(cachedFull).Length > 0)
        {
            var fromFull = await Task.Run(() => DecodeRemoteCachedFileAsThumb(cachedFull, item.IsVideo, targetSizePx), ct).ConfigureAwait(false);
            if (fromFull is not null)
                StoreThumbInCache(cacheKey, diskPath, fromFull);
            return fromFull;
        }

        // Schedule remote fetch via LIFO priority queue with in-flight deduplication.
        var sharedTask = _inFlightThumbs.GetOrAdd(cacheKey, _ =>
        {
            return EnqueueRemoteThumbAsync(item, targetSizePx, cacheKey, diskPath);
        });

        try
        {
            return await sharedTask.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (System.OperationCanceledException)
        {
            return null;
        }
    }

    private Task<Bitmap?> EnqueueRemoteThumbAsync(MediaItem item, int targetSizePx, string cacheKey, string diskPath)
    {
        var work = new RemoteThumbWorkItem(item, targetSizePx, cacheKey, diskPath);
        lock (_queueLock)
        {
            _lifoQueue.AddFirst(work);
            // Keep queue bounded during extreme flings so memory and latency stay tight.
            while (_lifoQueue.Count > 60)
            {
                var dropped = _lifoQueue.Last!.Value;
                _lifoQueue.RemoveLast();
                _inFlightThumbs.TryRemove(dropped.CacheKey, out _);
                dropped.Tcs.TrySetResult(null);
            }

            if (_activeWorkers < MaxRemoteWorkers)
            {
                _activeWorkers++;
                _ = Task.Run(RunRemoteThumbWorkerAsync);
            }
        }
        return work.Tcs.Task;
    }

    private async Task RunRemoteThumbWorkerAsync()
    {
        while (true)
        {
            RemoteThumbWorkItem? work;
            lock (_queueLock)
            {
                if (_lifoQueue.Count == 0)
                {
                    _activeWorkers--;
                    return;
                }
                work = _lifoQueue.First!.Value;
                _lifoQueue.RemoveFirst();
            }

            try
            {
                var bmp = await FetchRemoteThumbnailInternalAsync(work.Item, work.TargetSizePx).ConfigureAwait(false);
                if (bmp is not null)
                    StoreThumbInCache(work.CacheKey, work.DiskPath, bmp);
                work.Tcs.TrySetResult(bmp);
            }
            catch
            {
                work.Tcs.TrySetResult(null);
            }
            finally
            {
                _inFlightThumbs.TryRemove(work.CacheKey, out _);
            }
        }
    }

    private void StoreThumbInCache(string cacheKey, string diskPath, Bitmap decoded)
    {
        _memoryCache.Put(cacheKey, decoded);
        _knownDiskThumbFiles.TryAdd(System.IO.Path.GetFileName(diskPath), 0);
        _ = Task.Run(() =>
        {
            try
            {
                if (decoded.IsRecycled) return;
                var tmp = diskPath + ".tmp";
                using (var fs = File.Create(tmp))
                {
                    decoded.Compress(Bitmap.CompressFormat.Jpeg!, 82, fs);
                }
                File.Move(tmp, diskPath, overwrite: true);
            }
            catch
            {
                // Ignore cache write errors.
            }
        });
    }

    public async Task<Bitmap?> LoadFullImageAsync(
        MediaItem item,
        int maxDimensionPx = 2048,
        IProgress<TransferProgress>? progress = null,
        CancellationToken ct = default)
    {
        var fullKey = $"full_{item.Key}_{maxDimensionPx}";
        if (_fullImageCache.Get(fullKey) is Bitmap cachedFull && !cachedFull.IsRecycled)
            return cachedFull;

        Bitmap? decoded = null;
        if (item.HasLocalCopy)
        {
            decoded = await Task.Run(() => DecodeLocalFullBitmap(item, maxDimensionPx), ct).ConfigureAwait(false);
        }
        else if (item.HasRemoteCopy && !string.IsNullOrWhiteSpace(item.RemotePath))
        {
            var cachedFile = await GetOrDownloadRemoteFullFileAsync(item, progress, ct).ConfigureAwait(false);
            if (cachedFile is null || !File.Exists(cachedFile))
                return null;

            decoded = await Task.Run(() => DecodeFileBitmapWithExif(cachedFile, maxDimensionPx, preferRgb565: false, boundExact: false), ct).ConfigureAwait(false);
        }

        if (decoded is not null && !decoded.IsRecycled)
            _fullImageCache.Put(fullKey, decoded);
        return decoded;
    }

    public void TrimMemoryCaches()
    {
        _fullImageCache.EvictAll();
        _memoryCache.TrimToSize(Math.Max(4 * 1024, _memoryCache.MaxSize() / 2));
    }

    public void PrefetchFullImage(MediaItem item, int maxDimensionPx = 2048)
    {
        if (item.IsVideo)
            return;

        if (item.HasLocalCopy)
        {
            var fullKey = $"full_{item.Key}_{maxDimensionPx}";
            if (_fullImageCache.Get(fullKey) is Bitmap cached && !cached.IsRecycled)
                return;

            _ = Task.Run(async () =>
            {
                try
                {
                    await _localDecodeLimiter.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        if (_fullImageCache.Get(fullKey) is Bitmap already && !already.IsRecycled)
                            return;
                        var decoded = DecodeLocalFullBitmap(item, maxDimensionPx);
                        if (decoded is not null && !decoded.IsRecycled)
                            _fullImageCache.Put(fullKey, decoded);
                    }
                    finally
                    {
                        _localDecodeLimiter.Release();
                    }
                }
                catch { }
            });
        }
        else if (item.HasRemoteCopy)
        {
            PrefetchRemoteFullFile(item);
        }
    }

    public Task EnforceDiskCacheLimitAsync(int maxMb)
    {
        return Task.Run(() =>
        {
            try
            {
                var clampedMb = Math.Max(32, maxMb);
                var maxBytes = clampedMb * 1024L * 1024L;
                var targetBytes = (long)(maxBytes * 0.8);

                var files = new List<(string Path, long Length, DateTime LastWriteUtc, bool IsThumb)>();
                long totalBytes = 0;

                if (Directory.Exists(_thumbDir))
                {
                    foreach (var p in Directory.EnumerateFiles(_thumbDir))
                    {
                        try
                        {
                            var fi = new FileInfo(p);
                            files.Add((p, fi.Length, fi.LastWriteTimeUtc, true));
                            totalBytes += fi.Length;
                        }
                        catch { }
                    }
                }

                if (Directory.Exists(_remoteFullDir))
                {
                    foreach (var p in Directory.EnumerateFiles(_remoteFullDir))
                    {
                        try
                        {
                            var fi = new FileInfo(p);
                            files.Add((p, fi.Length, fi.LastWriteTimeUtc, false));
                            totalBytes += fi.Length;
                        }
                        catch { }
                    }
                }

                if (totalBytes <= maxBytes)
                    return;

                foreach (var entry in files.OrderBy(f => f.LastWriteUtc))
                {
                    if (totalBytes <= targetBytes)
                        break;
                    try
                    {
                        File.Delete(entry.Path);
                        totalBytes -= entry.Length;
                        var name = System.IO.Path.GetFileName(entry.Path);
                        if (entry.IsThumb)
                            _knownDiskThumbFiles.TryRemove(name, out _);
                        else
                            _knownRemoteFullFiles.TryRemove(name, out _);
                    }
                    catch { }
                }
            }
            catch { }
        });
    }

    public void PrefetchRemoteFullFile(MediaItem item)
    {
        if (item.HasLocalCopy || !item.HasRemoteCopy || item.IsVideo)
            return;
        if (string.IsNullOrWhiteSpace(item.RemotePath))
            return;
        if (item.SizeBytes > MaxPrefetchBytes)
            return;
        if (HasCachedFullFile(item))
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                await GetOrDownloadRemoteFullFileAsync(item, null, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Ignore background prefetch errors.
            }
        });
    }

    public async Task<string?> GetOrDownloadRemoteFullFileAsync(
        MediaItem item,
        IProgress<TransferProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(item.RemotePath))
            return null;

        var localTarget = GetRemoteCachedFilePath(item);
        if (File.Exists(localTarget) && new FileInfo(localTarget).Length > 0)
            return localTarget;

        var server = _getServerConfig();
        if (!server.IsConfigured)
            return null;

        // If caller wants live progress updates, download directly so progress ticks flow cleanly;
        // otherwise deduplicate via _inFlightFullFiles.
        if (progress is not null)
        {
            return await DownloadRemoteFullFileInternalAsync(item, server, localTarget, progress, ct).ConfigureAwait(false);
        }

        var task = _inFlightFullFiles.GetOrAdd(localTarget, _ =>
            DownloadRemoteFullFileWithCleanupAsync(item, server, localTarget));

        try
        {
            return await task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (System.OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<string?> DownloadRemoteFullFileWithCleanupAsync(MediaItem item, ServerConfig server, string localTarget)
    {
        try
        {
            return await DownloadRemoteFullFileInternalAsync(item, server, localTarget, null, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _inFlightFullFiles.TryRemove(localTarget, out _);
        }
    }

    private async Task<string?> DownloadRemoteFullFileInternalAsync(
        MediaItem item,
        ServerConfig server,
        string localTarget,
        IProgress<TransferProgress>? progress,
        CancellationToken ct)
    {
        var tempTarget = localTarget + $".{Guid.NewGuid():N}.part";
        var client = RentClient(server);
        var returnClient = true;
        try
        {
            await using (var fs = File.Create(tempTarget))
            {
                await client.DownloadFileAsync(item.RemotePath!, fs, progress, ct).ConfigureAwait(false);
            }

            if (File.Exists(localTarget))
            {
                try { File.Delete(localTarget); } catch { }
            }
            File.Move(tempTarget, localTarget, overwrite: true);
            _knownRemoteFullFiles.TryAdd(System.IO.Path.GetFileName(localTarget), 0);
            return localTarget;
        }
        catch
        {
            returnClient = false;
            try { if (File.Exists(tempTarget)) File.Delete(tempTarget); } catch { }
            try { await client.DisposeAsync().ConfigureAwait(false); } catch { }
            throw;
        }
        finally
        {
            if (returnClient)
                ReturnClient(client, server);
        }
    }

    private IRemoteStorageClient RentClient(ServerConfig server)
    {
        var sig = GetServerSignature(server);
        lock (_poolLock)
        {
            if (_poolServerSig != sig)
            {
                while (_idleClients.TryTake(out var stale))
                {
                    _ = Task.Run(async () =>
                    {
                        try { await stale.DisposeAsync().ConfigureAwait(false); } catch { }
                    });
                }
                _poolServerSig = sig;
            }

            if (_idleClients.TryTake(out var pooled))
                return pooled;
        }

        return RemoteStorageClientFactory.Create(server);
    }

    private void ReturnClient(IRemoteStorageClient client, ServerConfig server)
    {
        var sig = GetServerSignature(server);
        lock (_poolLock)
        {
            if (_poolServerSig == sig && _idleClients.Count < MaxRemoteWorkers)
            {
                _idleClients.Add(client);
                return;
            }
        }

        _ = Task.Run(async () =>
        {
            try { await client.DisposeAsync().ConfigureAwait(false); } catch { }
        });
    }

    private static string GetServerSignature(ServerConfig server) =>
        $"{server.Protocol}|{server.Host}|{server.Port}|{server.FallbackHost}|{server.FallbackPort}|{server.PreferPrimaryHostOnWifiOnly}|{(RemoteStorageClientFactory.IsWifiConnectedProvider?.Invoke() ?? true)}|{server.Username}|{HashKey(server.Password ?? string.Empty)}|{server.TimeoutSeconds}|{server.RemoteBasePath}|{server.AcceptUntrustedCertificates}";

    public void Invalidate(MediaItem item)
    {
        if (item is null) return;
        int[] sizes = [160, 240, 320, 420, 480, 640];
        foreach (var size in sizes)
        {
            var key = $"{item.Key}_{size}_{item.SizeBytes}_{item.DateTakenUtc.Ticks}";
            _memoryCache.Remove(key);
            var diskName = $"{HashKey(key)}.jpg";
            _knownDiskThumbFiles.TryRemove(diskName, out _);
            var diskPath = System.IO.Path.Combine(_thumbDir, diskName);
            try { if (File.Exists(diskPath)) File.Delete(diskPath); } catch { }
        }
        _fullImageCache.Remove(item.Key);
    }

    private async Task<Bitmap?> FetchRemoteThumbnailInternalAsync(MediaItem item, int targetSizePx)
    {
        var server = _getServerConfig();
        if (!server.IsConfigured || string.IsNullOrWhiteSpace(item.RemotePath))
            return null;

        if (item.IsVideo && item.SizeBytes > MaxRemoteVideoThumbBytes)
            return null;

        var cachedFile = GetRemoteCachedFilePath(item);
        if (!File.Exists(cachedFile) || new FileInfo(cachedFile).Length == 0)
        {
            var downloaded = await _inFlightFullFiles.GetOrAdd(cachedFile, _ =>
                DownloadRemoteFullFileWithCleanupAsync(item, server, cachedFile)).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(downloaded) || !File.Exists(downloaded))
                return null;
        }

        return DecodeRemoteCachedFileAsThumb(cachedFile, item.IsVideo, targetSizePx);
    }

    private Bitmap? DecodeRemoteCachedFileAsThumb(string cachedFile, bool isVideo, int targetSizePx)
    {
        try
        {
            if (isVideo)
            {
                using var retriever = new MediaMetadataRetriever();
                retriever.SetDataSource(cachedFile);
                var frame = retriever.GetFrameAtTime(1_000_000, Option.ClosestSync) ?? retriever.FrameAtTime;
                return frame is null ? null : ScaleDownBitmap(frame, targetSizePx);
            }

            var preferRgb565 = !SupportsTransparency(cachedFile);
            return DecodeFileBitmapWithExif(cachedFile, targetSizePx, preferRgb565, boundExact: true);
        }
        catch
        {
            return null;
        }
    }

    private static bool SupportsTransparency(string? pathOrName)
    {
        if (string.IsNullOrWhiteSpace(pathOrName)) return false;
        return pathOrName.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
            || pathOrName.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)
            || pathOrName.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);
    }

    private string GetRemoteCachedFilePath(MediaItem item)
    {
        var ext = System.IO.Path.GetExtension(item.FileName);
        if (string.IsNullOrWhiteSpace(ext)) ext = item.IsVideo ? ".mp4" : ".jpg";
        return System.IO.Path.Combine(_remoteFullDir, $"{HashKey(item.RemotePath!)}{ext}");
    }

    private Bitmap? DecodeLocalThumbnail(MediaItem item, int targetSizePx)
    {
        try
        {
            if (Build.VERSION.SdkInt >= BuildVersionCodes.Q && !string.IsNullOrWhiteSpace(item.ContentUri))
            {
                try
                {
                    var uri = AndroidUri.Parse(item.ContentUri)!;
                    var osThumb = _context.ContentResolver!.LoadThumbnail(uri, new global::Android.Util.Size(targetSizePx, targetSizePx), null);
                    if (osThumb is not null && !osThumb.IsRecycled)
                        return osThumb;
                }
                catch { }
            }

            if (item.IsVideo)
            {
                using var retriever = new MediaMetadataRetriever();
                if (!string.IsNullOrWhiteSpace(item.ContentUri))
                    retriever.SetDataSource(_context, AndroidUri.Parse(item.ContentUri)!);
                else if (!string.IsNullOrWhiteSpace(item.LocalPath))
                    retriever.SetDataSource(item.LocalPath);
                else
                    return null;

                var frame = retriever.GetFrameAtTime(1_000_000, Option.ClosestSync);
                return frame is null ? null : ScaleDownBitmap(frame, targetSizePx);
            }

            var preferRgb565 = !SupportsTransparency(item.FileName);
            if (!string.IsNullOrWhiteSpace(item.ContentUri))
                return DecodeUriBitmapWithExif(AndroidUri.Parse(item.ContentUri)!, targetSizePx, preferRgb565, boundExact: true);

            if (!string.IsNullOrWhiteSpace(item.LocalPath) && File.Exists(item.LocalPath))
                return DecodeFileBitmapWithExif(item.LocalPath, targetSizePx, preferRgb565, boundExact: true);

            return null;
        }
        catch
        {
            return null;
        }
    }

    private Bitmap? DecodeLocalFullBitmap(MediaItem item, int maxDimensionPx)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(item.ContentUri))
                return DecodeUriBitmapWithExif(AndroidUri.Parse(item.ContentUri)!, maxDimensionPx, preferRgb565: false, boundExact: false);
            if (!string.IsNullOrWhiteSpace(item.LocalPath) && File.Exists(item.LocalPath))
                return DecodeFileBitmapWithExif(item.LocalPath, maxDimensionPx, preferRgb565: false, boundExact: false);
            return null;
        }
        catch
        {
            return null;
        }
    }

    private Bitmap? DecodeUriBitmapWithExif(AndroidUri uri, int maxDimPx, bool preferRgb565, bool boundExact)
    {
        var bounds = new BitmapFactory.Options { InJustDecodeBounds = true };
        using (var s1 = _context.ContentResolver!.OpenInputStream(uri))
        {
            if (s1 is null) return null;
            BitmapFactory.DecodeStream(s1, null, bounds);
        }

        var sample = CalculateInSampleSize(bounds.OutWidth, bounds.OutHeight, maxDimPx, maxDimPx);
        Bitmap? bmp = DecodeUriWithOomRetry(uri, sample, preferRgb565);
        if (bmp is null) return null;

        if (boundExact)
            bmp = ScaleDownBitmap(bmp, maxDimPx);

        try
        {
            using var s3 = _context.ContentResolver!.OpenInputStream(uri);
            if (s3 is not null)
            {
                var exif = new AndroidExif(s3);
                bmp = ApplyExifRotation(bmp, exif.GetAttributeInt(AndroidExif.TagOrientation, AndroidExif.OrientationNormal));
            }
        }
        catch
        {
            // Keep original orientation if EXIF cannot be read.
        }

        return bmp;
    }

    private Bitmap? DecodeUriWithOomRetry(AndroidUri uri, int sampleSize, bool preferRgb565)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var opts = new BitmapFactory.Options
            {
                InSampleSize = sampleSize * (attempt == 0 ? 1 : 2),
                InPreferredConfig = preferRgb565 || attempt > 0 ? Bitmap.Config.Rgb565 : Bitmap.Config.Argb8888
            };

            try
            {
                using var stream = _context.ContentResolver!.OpenInputStream(uri);
                if (stream is null) return null;
                return BitmapFactory.DecodeStream(stream, null, opts);
            }
            catch (Java.Lang.OutOfMemoryError)
            {
                TrimMemoryCaches();
            }
        }
        return null;
    }

    private Bitmap? DecodeFileBitmapWithExif(string filePath, int maxDimPx, bool preferRgb565, bool boundExact)
    {
        var bounds = new BitmapFactory.Options { InJustDecodeBounds = true };
        BitmapFactory.DecodeFile(filePath, bounds);

        var sample = CalculateInSampleSize(bounds.OutWidth, bounds.OutHeight, maxDimPx, maxDimPx);
        Bitmap? bmp = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var opts = new BitmapFactory.Options
            {
                InSampleSize = sample * (attempt == 0 ? 1 : 2),
                InPreferredConfig = preferRgb565 || attempt > 0 ? Bitmap.Config.Rgb565 : Bitmap.Config.Argb8888
            };
            try
            {
                bmp = BitmapFactory.DecodeFile(filePath, opts);
                break;
            }
            catch (Java.Lang.OutOfMemoryError)
            {
                TrimMemoryCaches();
            }
        }

        if (bmp is null) return null;

        if (boundExact)
            bmp = ScaleDownBitmap(bmp, maxDimPx);

        try
        {
            var exif = new AndroidExif(filePath);
            bmp = ApplyExifRotation(bmp, exif.GetAttributeInt(AndroidExif.TagOrientation, AndroidExif.OrientationNormal));
        }
        catch
        {
            // Ignore EXIF errors.
        }

        return bmp;
    }

    private static Bitmap ApplyExifRotation(Bitmap source, int orientation)
    {
        using var matrix = new Matrix();
        switch (orientation)
        {
            case AndroidExif.OrientationRotate90:
                matrix.PostRotate(90);
                break;
            case AndroidExif.OrientationRotate180:
                matrix.PostRotate(180);
                break;
            case AndroidExif.OrientationRotate270:
                matrix.PostRotate(270);
                break;
            case AndroidExif.OrientationFlipHorizontal:
                matrix.PostScale(-1, 1);
                break;
            case AndroidExif.OrientationFlipVertical:
                matrix.PostScale(1, -1);
                break;
            case AndroidExif.OrientationTranspose:
                matrix.PostRotate(90);
                matrix.PostScale(-1, 1);
                break;
            case AndroidExif.OrientationTransverse:
                matrix.PostRotate(270);
                matrix.PostScale(-1, 1);
                break;
            default:
                return source;
        }

        var rotated = Bitmap.CreateBitmap(source, 0, 0, source.Width, source.Height, matrix, true);
        if (rotated is not null && rotated != source)
            source.Recycle();
        return rotated ?? source;
    }

    private static Bitmap ScaleDownBitmap(Bitmap source, int maxDimPx)
    {
        var max = Math.Max(source.Width, source.Height);
        if (max <= maxDimPx) return source;
        var ratio = (float)maxDimPx / max;
        var scaled = Bitmap.CreateScaledBitmap(
            source,
            Math.Max(1, (int)(source.Width * ratio)),
            Math.Max(1, (int)(source.Height * ratio)),
            true);
        if (scaled is null)
            return source;
        if (scaled != source)
            source.Recycle();
        return scaled;
    }

    private static int CalculateInSampleSize(int width, int height, int reqWidth, int reqHeight)
    {
        var inSampleSize = 1;
        if (height > reqHeight || width > reqWidth)
        {
            var halfHeight = height / 2;
            var halfWidth = width / 2;
            while (halfHeight / inSampleSize >= reqHeight || halfWidth / inSampleSize >= reqWidth)
                inSampleSize *= 2;
        }
        return inSampleSize;
    }

    public long GetCacheSizeBytes()
    {
        var indexSize = File.Exists(_remoteIndexPath) ? new FileInfo(_remoteIndexPath).Length : 0L;
        return GetDirectorySize(_thumbDir) + GetDirectorySize(_remoteFullDir) + indexSize;
    }

    public void ClearCache()
    {
        _memoryCache.EvictAll();
        _fullImageCache.EvictAll();
        _knownDiskThumbFiles.Clear();
        _knownRemoteFullFiles.Clear();
        ClearDirectory(_thumbDir);
        ClearDirectory(_remoteFullDir);
        try
        {
            if (File.Exists(_remoteIndexPath))
                File.Delete(_remoteIndexPath);
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }

    private static long GetDirectorySize(string path)
    {
        if (!Directory.Exists(path)) return 0L;
        long total = 0;
        foreach (var file in Directory.EnumerateFiles(path))
        {
            try { total += new FileInfo(file).Length; } catch { }
        }
        return total;
    }

    private static void ClearDirectory(string path)
    {
        if (!Directory.Exists(path)) return;
        foreach (var file in Directory.EnumerateFiles(path))
        {
            try { File.Delete(file); } catch { }
        }
    }

    private static string HashKey(string input)
    {
        var bytes = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes)[..24].ToLowerInvariant();
    }

    private sealed class RemoteThumbWorkItem
    {
        public MediaItem Item { get; }
        public int TargetSizePx { get; }
        public string CacheKey { get; }
        public string DiskPath { get; }
        public TaskCompletionSource<Bitmap?> Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public RemoteThumbWorkItem(MediaItem item, int targetSizePx, string cacheKey, string diskPath)
        {
            Item = item;
            TargetSizePx = targetSizePx;
            CacheKey = cacheKey;
            DiskPath = diskPath;
        }
    }

    private sealed class BitmapLruCache : LruCache
    {
        public BitmapLruCache(int maxSizeKb) : base(maxSizeKb) { }

        protected override int SizeOf(Java.Lang.Object? key, Java.Lang.Object? value)
        {
            if (value is Bitmap bmp && !bmp.IsRecycled)
                return Math.Max(1, bmp.ByteCount / 1024);
            return 1;
        }
    }
}
