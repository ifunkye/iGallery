using Android.Content;
using Android.Database;
using Android.Graphics;
using Android.OS;
using Android.Provider;
using iGallery.Core.Models;
using iGallery.Core.Services;
using AndroidUri = Android.Net.Uri;
using MediaType = iGallery.Core.Models.MediaType;

namespace iGallery.Android.Services;

public sealed class LocalMediaRepository
{
    private readonly Context _context;

    public LocalMediaRepository(Context context)
    {
        _context = context.ApplicationContext!;
    }

    public static bool HasAllFilesAccess() =>
        Build.VERSION.SdkInt < BuildVersionCodes.R || global::Android.OS.Environment.IsExternalStorageManager;

    public Task<List<MediaItem>> QueryAllLocalMediaAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var items = new List<MediaItem>();
            QueryCollection(MediaStore.Images.Media.ExternalContentUri!, MediaType.Image, items, ct);
            QueryCollection(MediaStore.Video.Media.ExternalContentUri!, MediaType.Video, items, ct);

            if (HasAllFilesAccess())
            {
                var knownPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var it in items)
                {
                    if (!string.IsNullOrWhiteSpace(it.LocalPath))
                        knownPaths.Add(it.LocalPath);
                }
                ScanExternalStorageFiles(items, knownPaths, ct);
            }

            return items;
        }, ct);
    }

    private static void ScanExternalStorageFiles(List<MediaItem> target, HashSet<string> knownPaths, CancellationToken ct)
    {
        var rootPath = global::Android.OS.Environment.ExternalStorageDirectory?.AbsolutePath;
        if (string.IsNullOrWhiteSpace(rootPath))
            rootPath = "/storage/emulated/0";
        if (!Directory.Exists(rootPath))
            return;

        var skipLeafDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".thumbnails",
            ".$recycle_bin$",
            ".trash-storage"
        };

        var stack = new Stack<string>();
        stack.Push(rootPath);

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dirPath = stack.Pop();

            string relDir;
            try
            {
                relDir = System.IO.Path.GetRelativePath(rootPath, dirPath).Replace('\\', '/');
            }
            catch
            {
                continue;
            }

            if (relDir.Equals("Android/data", StringComparison.OrdinalIgnoreCase) ||
                relDir.StartsWith("Android/data/", StringComparison.OrdinalIgnoreCase) ||
                relDir.Equals("Android/obb", StringComparison.OrdinalIgnoreCase) ||
                relDir.StartsWith("Android/obb/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string[] subDirs;
            try
            {
                subDirs = Directory.GetDirectories(dirPath);
            }
            catch
            {
                subDirs = [];
            }

            foreach (var sub in subDirs)
            {
                try
                {
                    var leaf = System.IO.Path.GetFileName(sub);
                    if (string.IsNullOrEmpty(leaf) || skipLeafDirs.Contains(leaf))
                        continue;

                    var attrs = File.GetAttributes(sub);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                        continue;

                    stack.Push(sub);
                }
                catch { }
            }

            if (relDir is "." or "")
                relDir = "Interner Speicher";

            if (MediaFileHelper.IsExcludedSystemMediaRootPath(relDir))
                continue;

            var hierarchicalPath = MediaFileHelper.NormalizeHierarchicalPath(relDir, System.IO.Path.GetFileName(dirPath));

            string[] files;
            try
            {
                files = Directory.GetFiles(dirPath);
            }
            catch
            {
                continue;
            }

            foreach (var fullPath in files)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (knownPaths.Contains(fullPath))
                        continue;

                    var fileName = System.IO.Path.GetFileName(fullPath);
                    if (string.IsNullOrWhiteSpace(fileName) || !MediaFileHelper.TryGetMediaType(fileName, out var mediaType))
                        continue;

                    var fi = new FileInfo(fullPath);
                    if (!fi.Exists || fi.Length <= 0)
                        continue;

                    knownPaths.Add(fullPath);
                    target.Add(new MediaItem
                    {
                        Id = $"fs:{mediaType}:{fullPath}",
                        FileName = fileName,
                        DirectoryName = hierarchicalPath,
                        RelativeDirectoryPath = hierarchicalPath,
                        LocalPath = fullPath,
                        ContentUri = null,
                        MediaType = mediaType,
                        LocationState = MediaLocationState.LocalOnly,
                        DateTakenUtc = fi.LastWriteTimeUtc,
                        SizeBytes = fi.Length,
                        MimeType = MediaFileHelper.GetMimeType(fileName)
                    });
                }
                catch { }
            }
        }
    }

    private void QueryCollection(AndroidUri collectionUri, MediaType mediaType, List<MediaItem> target, CancellationToken ct)
    {
        var projectionList = new List<string>
        {
            IBaseColumns.Id,
            MediaStore.IMediaColumns.DisplayName,
            MediaStore.IMediaColumns.BucketDisplayName,
            MediaStore.IMediaColumns.DateTaken,
            MediaStore.IMediaColumns.DateModified,
            MediaStore.IMediaColumns.Size,
            MediaStore.IMediaColumns.Width,
            MediaStore.IMediaColumns.Height,
            MediaStore.IMediaColumns.MimeType,
            MediaStore.IMediaColumns.Data
        };

        if (Build.VERSION.SdkInt >= BuildVersionCodes.Q)
            projectionList.Add(MediaStore.IMediaColumns.RelativePath);

        if (mediaType == MediaType.Video)
            projectionList.Add(MediaStore.Video.IVideoColumns.Duration);

        var selectionParts = new List<string>();
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Q)
            selectionParts.Add($"{MediaStore.IMediaColumns.IsPending} = 0");
        if (Build.VERSION.SdkInt >= BuildVersionCodes.R)
            selectionParts.Add($"{MediaStore.IMediaColumns.IsTrashed} = 0");
        selectionParts.Add($"{MediaStore.IMediaColumns.Size} > 0");
        var selection = string.Join(" AND ", selectionParts);

        ICursor? cursor = null;
        try
        {
            cursor = _context.ContentResolver?.Query(
                collectionUri,
                projectionList.ToArray(),
                selection,
                null,
                $"{MediaStore.IMediaColumns.DateModified} DESC");

            if (cursor is null) return;
            if (cursor.Count > 0 && target.Capacity < target.Count + cursor.Count)
                target.Capacity = target.Count + cursor.Count;

            var idCol = cursor.GetColumnIndexOrThrow(IBaseColumns.Id);
            var nameCol = cursor.GetColumnIndex(MediaStore.IMediaColumns.DisplayName);
            var bucketCol = cursor.GetColumnIndex(MediaStore.IMediaColumns.BucketDisplayName);
            var dateTakenCol = cursor.GetColumnIndex(MediaStore.IMediaColumns.DateTaken);
            var dateModCol = cursor.GetColumnIndex(MediaStore.IMediaColumns.DateModified);
            var sizeCol = cursor.GetColumnIndex(MediaStore.IMediaColumns.Size);
            var widthCol = cursor.GetColumnIndex(MediaStore.IMediaColumns.Width);
            var heightCol = cursor.GetColumnIndex(MediaStore.IMediaColumns.Height);
            var mimeCol = cursor.GetColumnIndex(MediaStore.IMediaColumns.MimeType);
            var dataCol = cursor.GetColumnIndex(MediaStore.IMediaColumns.Data);
            var relPathCol = Build.VERSION.SdkInt >= BuildVersionCodes.Q
                ? cursor.GetColumnIndex(MediaStore.IMediaColumns.RelativePath)
                : -1;
            var durCol = mediaType == MediaType.Video
                ? cursor.GetColumnIndex(MediaStore.Video.IVideoColumns.Duration)
                : -1;

            while (cursor.MoveToNext())
            {
                ct.ThrowIfCancellationRequested();

                var id = cursor.GetLong(idCol);
                var fileName = nameCol >= 0 ? cursor.GetString(nameCol) : null;
                var localPath = dataCol >= 0 ? cursor.GetString(dataCol) : null;
                if (string.IsNullOrWhiteSpace(fileName))
                {
                    if (!string.IsNullOrWhiteSpace(localPath))
                        fileName = System.IO.Path.GetFileName(localPath);
                    else
                        continue;
                }

                var size = sizeCol >= 0 ? cursor.GetLong(sizeCol) : 0L;
                // Avoid per-file stat syscalls on API 29+ (Scoped Storage) where MediaStore already reports size.
                if (size <= 0 && Build.VERSION.SdkInt < BuildVersionCodes.Q && !string.IsNullOrWhiteSpace(localPath) && File.Exists(localPath))
                {
                    try { size = new FileInfo(localPath).Length; } catch { }
                }

                var bucket = bucketCol >= 0 ? cursor.GetString(bucketCol) : null;
                if (string.IsNullOrWhiteSpace(bucket) && !string.IsNullOrWhiteSpace(localPath))
                    bucket = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(localPath));
                bucket = MediaFileHelper.NormalizeDirectoryName(bucket);

                var relPath = relPathCol >= 0 ? cursor.GetString(relPathCol) : null;
                if (string.IsNullOrWhiteSpace(relPath))
                    relPath = bucket;

                var dateTakenMs = dateTakenCol >= 0 ? cursor.GetLong(dateTakenCol) : 0L;
                var dateModSec = dateModCol >= 0 ? cursor.GetLong(dateModCol) : 0L;
                DateTime dateUtc;
                var minMs = DateTimeOffset.MinValue.ToUnixTimeMilliseconds();
                var maxMs = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();
                if (dateTakenMs > 0 && dateTakenMs >= minMs && dateTakenMs <= maxMs)
                    dateUtc = DateTimeOffset.FromUnixTimeMilliseconds(dateTakenMs).UtcDateTime;
                else if (dateModSec > 0 && dateModSec * 1000L >= minMs && dateModSec * 1000L <= maxMs)
                    dateUtc = DateTimeOffset.FromUnixTimeSeconds(dateModSec).UtcDateTime;
                else
                    dateUtc = DateTime.UtcNow;

                var contentUri = ContentUris.WithAppendedId(collectionUri, id)!;
                var mime = mimeCol >= 0 ? cursor.GetString(mimeCol) : null;

                var hierarchicalPath = MediaFileHelper.NormalizeHierarchicalPath(relPath, bucket);

                target.Add(new MediaItem
                {
                    Id = $"local:{mediaType}:{id}",
                    FileName = fileName,
                    DirectoryName = hierarchicalPath,
                    RelativeDirectoryPath = hierarchicalPath,
                    LocalPath = localPath,
                    ContentUri = contentUri.ToString(),
                    MediaType = mediaType,
                    LocationState = MediaLocationState.LocalOnly,
                    DateTakenUtc = dateUtc,
                    SizeBytes = size,
                    Width = widthCol >= 0 ? cursor.GetInt(widthCol) : 0,
                    Height = heightCol >= 0 ? cursor.GetInt(heightCol) : 0,
                    DurationMs = durCol >= 0 ? cursor.GetLong(durCol) : 0L,
                    MimeType = string.IsNullOrWhiteSpace(mime) ? MediaFileHelper.GetMimeType(fileName) : mime
                });
            }
        }
        finally
        {
            cursor?.Close();
        }
    }

    public Stream OpenReadStream(MediaItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.ContentUri))
        {
            var uri = AndroidUri.Parse(item.ContentUri)!;
            var stream = _context.ContentResolver!.OpenInputStream(uri);
            if (stream is not null)
                return stream;
        }

        if (!string.IsNullOrWhiteSpace(item.LocalPath) && File.Exists(item.LocalPath))
            return File.OpenRead(item.LocalPath);

        throw new FileNotFoundException($"Lokale Datei nicht gefunden: {item.FileName}");
    }

    public async Task<AndroidUri?> SaveBitmapToMediaStoreAsync(
        Bitmap bitmap,
        string directoryName,
        string fileName,
        string? overwriteContentUri = null,
        int quality = 94)
    {
        return await Task.Run(() =>
        {
            var resolver = _context.ContentResolver!;

            if (!string.IsNullOrWhiteSpace(overwriteContentUri))
            {
                var existingUri = AndroidUri.Parse(overwriteContentUri)!;
                using var outStream = resolver.OpenOutputStream(existingUri, "wt");
                if (outStream is not null)
                {
                    bitmap.Compress(Bitmap.CompressFormat.Jpeg!, quality, outStream);
                    outStream.Flush();
                    return existingUri;
                }
            }

            var cleanDir = MediaFileHelper.NormalizeDirectoryName(directoryName);
            var values = new ContentValues();
            values.Put(MediaStore.IMediaColumns.DisplayName, fileName);
            values.Put(MediaStore.IMediaColumns.MimeType, "image/jpeg");

            if (Build.VERSION.SdkInt >= BuildVersionCodes.Q)
            {
                var rel = cleanDir.Equals("Camera", StringComparison.OrdinalIgnoreCase)
                    ? "DCIM/Camera/"
                    : $"Pictures/{cleanDir}/";
                values.Put(MediaStore.IMediaColumns.RelativePath, rel);
                values.Put(MediaStore.IMediaColumns.IsPending, 1);
            }

            var uri = resolver.Insert(MediaStore.Images.Media.ExternalContentUri!, values);
            if (uri is null) return null;

            using (var outStream = resolver.OpenOutputStream(uri))
            {
                if (outStream is null)
                    throw new IOException("Ausgabestream konnte nicht geöffnet werden.");
                bitmap.Compress(Bitmap.CompressFormat.Jpeg!, quality, outStream);
                outStream.Flush();
            }

            if (Build.VERSION.SdkInt >= BuildVersionCodes.Q)
            {
                values.Clear();
                values.Put(MediaStore.IMediaColumns.IsPending, 0);
                resolver.Update(uri, values, null, null);
            }

            return uri;
        }).ConfigureAwait(false);
    }

    public async Task<AndroidUri?> SaveVideoFileToMediaStoreAsync(string tempMp4Path, string directoryName, string fileName)
    {
        return await Task.Run(() =>
        {
            var resolver = _context.ContentResolver!;
            var cleanDir = MediaFileHelper.NormalizeDirectoryName(directoryName);
            var values = new ContentValues();
            values.Put(MediaStore.IMediaColumns.DisplayName, fileName);
            values.Put(MediaStore.IMediaColumns.MimeType, "video/mp4");

            if (Build.VERSION.SdkInt >= BuildVersionCodes.Q)
            {
                values.Put(MediaStore.IMediaColumns.RelativePath, $"Movies/{cleanDir}/");
                values.Put(MediaStore.IMediaColumns.IsPending, 1);
            }

            var uri = resolver.Insert(MediaStore.Video.Media.ExternalContentUri!, values);
            if (uri is null) return null;

            using (var src = File.OpenRead(tempMp4Path))
            using (var dst = resolver.OpenOutputStream(uri))
            {
                if (dst is null)
                    throw new IOException("Video-Ausgabestream konnte nicht geöffnet werden.");
                src.CopyTo(dst);
                dst.Flush();
            }

            if (Build.VERSION.SdkInt >= BuildVersionCodes.Q)
            {
                values.Clear();
                values.Put(MediaStore.IMediaColumns.IsPending, 0);
                resolver.Update(uri, values, null, null);
            }

            return uri;
        }).ConfigureAwait(false);
    }

    public Task<bool> TryDeleteLocalDirectAsync(MediaItem item)
    {
        return Task.Run(() =>
        {
            if (string.IsNullOrWhiteSpace(item.ContentUri))
            {
                if (!string.IsNullOrWhiteSpace(item.LocalPath) && File.Exists(item.LocalPath))
                {
                    try
                    {
                        File.Delete(item.LocalPath);
                        return true;
                    }
                    catch
                    {
                        return false;
                    }
                }
                return false;
            }

            try
            {
                var uri = AndroidUri.Parse(item.ContentUri)!;
                var deleted = _context.ContentResolver!.Delete(uri, null, null);
                return deleted > 0;
            }
            catch (Java.Lang.SecurityException)
            {
                return false;
            }
            catch
            {
                return false;
            }
        });
    }

    public IntentSender? CreateDeleteIntentSender(IEnumerable<MediaItem> items)
    {
        if (Build.VERSION.SdkInt < BuildVersionCodes.R)
            return null;

        var uris = items
            .Where(i => !string.IsNullOrWhiteSpace(i.ContentUri))
            .Select(i => AndroidUri.Parse(i.ContentUri)!)
            .ToList();

        if (uris.Count == 0)
            return null;

        var pending = MediaStore.CreateDeleteRequest(_context.ContentResolver!, uris);
        return pending?.IntentSender;
    }

    public async Task<AndroidUri?> CopyFileToMediaStoreAsync(
        string sourceFilePath,
        MediaItem meta,
        string? targetRelativeDirectory = null)
    {
        return await Task.Run(() =>
        {
            var resolver = _context.ContentResolver!;
            var isVideo = meta.IsVideo;
            var mime = MediaFileHelper.GetMimeType(meta.FileName);

            var normalizedRel = MediaFileHelper.NormalizeLocalTargetPath(
                targetRelativeDirectory,
                isVideo,
                meta.DirectoryName);

            var isDownloads = normalizedRel.StartsWith("Download/", StringComparison.OrdinalIgnoreCase);

            // Scoped Storage safety: MediaStore.Images cannot target Movies/, MediaStore.Video cannot target Pictures/
            // unless written via MediaStore.Downloads.
            if (!isDownloads && Build.VERSION.SdkInt >= BuildVersionCodes.Q)
            {
                if (!isVideo && normalizedRel.StartsWith("Movies/", StringComparison.OrdinalIgnoreCase))
                    normalizedRel = "Pictures/" + normalizedRel["Movies/".Length..];
                else if (isVideo && normalizedRel.StartsWith("Pictures/", StringComparison.OrdinalIgnoreCase))
                    normalizedRel = "Movies/" + normalizedRel["Pictures/".Length..];
            }

            var values = new ContentValues();
            values.Put(MediaStore.IMediaColumns.DisplayName, meta.FileName);
            values.Put(MediaStore.IMediaColumns.MimeType, mime);

            if (Build.VERSION.SdkInt >= BuildVersionCodes.Q)
            {
                values.Put(MediaStore.IMediaColumns.RelativePath, normalizedRel);
                values.Put(MediaStore.IMediaColumns.IsPending, 1);
            }

            AndroidUri collection;
            if (isDownloads && Build.VERSION.SdkInt >= BuildVersionCodes.Q)
                collection = MediaStore.Downloads.ExternalContentUri!;
            else if (isVideo)
                collection = MediaStore.Video.Media.ExternalContentUri!;
            else
                collection = MediaStore.Images.Media.ExternalContentUri!;

            var uri = resolver.Insert(collection, values);
            if (uri is null) return null;

            using (var src = File.OpenRead(sourceFilePath))
            using (var dst = resolver.OpenOutputStream(uri))
            {
                if (dst is null)
                    throw new IOException("Zielstream konnte nicht geöffnet werden.");
                src.CopyTo(dst);
                dst.Flush();
            }

            if (Build.VERSION.SdkInt >= BuildVersionCodes.Q)
            {
                values.Clear();
                values.Put(MediaStore.IMediaColumns.IsPending, 0);
                resolver.Update(uri, values, null, null);
            }

            return uri;
        }).ConfigureAwait(false);
    }
}
