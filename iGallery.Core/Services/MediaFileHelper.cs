using iGallery.Core.Models;

namespace iGallery.Core.Services;

public static class MediaFileHelper
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".heic", ".heif", ".gif", ".bmp", ".dng", ".avif"
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".mov", ".webm", ".3gp", ".avi", ".m4v"
    };

    public static bool IsImageExtension(string fileName)
    {
        var ext = Path.GetExtension(fileName);
        return !string.IsNullOrEmpty(ext) && ImageExtensions.Contains(ext);
    }

    public static bool IsVideoExtension(string fileName)
    {
        var ext = Path.GetExtension(fileName);
        return !string.IsNullOrEmpty(ext) && VideoExtensions.Contains(ext);
    }

    public static bool TryGetMediaType(string fileName, out MediaType mediaType)
    {
        if (IsImageExtension(fileName))
        {
            mediaType = MediaType.Image;
            return true;
        }
        if (IsVideoExtension(fileName))
        {
            mediaType = MediaType.Video;
            return true;
        }
        mediaType = MediaType.Image;
        return false;
    }

    public static string GetMimeType(string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".webp" => "image/webp",
            ".heic" => "image/heic",
            ".heif" => "image/heif",
            ".gif" => "image/gif",
            ".bmp" => "image/bmp",
            ".dng" => "image/x-adobe-dng",
            ".avif" => "image/avif",
            ".mp4" or ".m4v" => "video/mp4",
            ".mkv" => "video/x-matroska",
            ".mov" => "video/quicktime",
            ".webm" => "video/webm",
            ".3gp" => "video/3gpp",
            ".avi" => "video/x-msvideo",
            _ => "application/octet-stream"
        };
    }

    private static readonly HashSet<string> AndroidMediaRootPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Pictures", "DCIM", "Movies", "Download", "Downloads"
    };

    public static string BuildMediaKey(string directoryName, string fileName)
    {
        var dir = NormalizeHierarchicalPath(directoryName, null).Normalize(System.Text.NormalizationForm.FormC);
        var file = fileName.Trim().Normalize(System.Text.NormalizationForm.FormC);
        return $"{dir}/{file}".ToLowerInvariant();
    }

    public static string NormalizeDirectoryName(string? directoryName)
    {
        if (string.IsNullOrWhiteSpace(directoryName))
            return "Unbekannt";

        var cleaned = directoryName.Trim()
            .Normalize(System.Text.NormalizationForm.FormC)
            .Replace('\\', '_')
            .Replace('/', '_')
            .Replace(":", "_");

        return string.IsNullOrWhiteSpace(cleaned) ? "Unbekannt" : cleaned;
    }

    public static bool IsExcludedSystemMediaRootPath(string? rawRelativePath)
    {
        if (string.IsNullOrWhiteSpace(rawRelativePath))
            return false;

        var segments = rawRelativePath.Trim()
            .Normalize(System.Text.NormalizationForm.FormC)
            .Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => s is not "." and not "..")
            .ToArray();

        if (segments.Length == 0)
            return false;

        // Exclude files sitting directly in Android/, Android/media/, or Android/media/<app-name>/
        // (i.e. with no media subfolder inside <app-name>).
        if (segments[0].Equals("Android", StringComparison.OrdinalIgnoreCase))
        {
            if (segments.Length == 1)
                return true;
            if (segments[1].Equals("media", StringComparison.OrdinalIgnoreCase) && segments.Length <= 3)
                return true;
        }

        return false;
    }

    public static string NormalizeHierarchicalPath(string? relativePath, string? fallbackBucket)
    {
        var raw = string.IsNullOrWhiteSpace(relativePath) ? fallbackBucket : relativePath;
        if (string.IsNullOrWhiteSpace(raw))
            return "Unbekannt";

        var segments = raw.Trim()
            .Normalize(System.Text.NormalizationForm.FormC)
            .Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => s is not "." and not "..")
            .ToList();

        if (segments.Count == 0)
            return string.IsNullOrWhiteSpace(fallbackBucket) ? "Unbekannt" : NormalizeDirectoryName(fallbackBucket);

        // Strip Android/media/<app-name>/ so only the media folders inside <app-name> appear.
        if (segments.Count >= 4 &&
            segments[0].Equals("Android", StringComparison.OrdinalIgnoreCase) &&
            segments[1].Equals("media", StringComparison.OrdinalIgnoreCase))
        {
            segments.RemoveRange(0, 3);
        }
        else if (segments.Count > 1 && AndroidMediaRootPrefixes.Contains(segments[0]))
        {
            segments.RemoveAt(0);
        }

        // Strip WhatsApp/Media/ (e.g. from Android/media/com.whatsapp/WhatsApp/Media/<subfolder>)
        // so WhatsApp Media subdirectories appear directly at top level.
        if (segments.Count >= 3 &&
            segments[0].Equals("WhatsApp", StringComparison.OrdinalIgnoreCase) &&
            segments[1].Equals("Media", StringComparison.OrdinalIgnoreCase))
        {
            segments.RemoveRange(0, 2);
        }

        return segments.Count == 0 ? "Unbekannt" : string.Join("/", segments);
    }

    public static string GetLeafFolderName(string? fullPath)
    {
        var normalized = NormalizeHierarchicalPath(fullPath, null);
        var idx = normalized.LastIndexOf('/');
        return idx < 0 ? normalized : normalized[(idx + 1)..];
    }

    public static string GetTopLevelFolderName(string? fullPath)
    {
        var normalized = NormalizeHierarchicalPath(fullPath, null);
        var idx = normalized.IndexOf('/');
        return idx < 0 ? normalized : normalized[..idx];
    }

    public static string NormalizeRemoteBasePath(string? basePath)
    {
        if (string.IsNullOrWhiteSpace(basePath))
            return "/";

        var normalized = basePath.Trim().Replace('\\', '/');
        if (!normalized.StartsWith('/'))
            normalized = "/" + normalized;

        normalized = normalized.TrimEnd('/');
        return string.IsNullOrEmpty(normalized) ? "/" : normalized;
    }

    public static string CombineRemotePath(params string[] segments)
    {
        var parts = new List<string>();
        foreach (var raw in segments)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var split = raw.Replace('\\', '/')
                .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            parts.AddRange(split);
        }

        return parts.Count == 0 ? "/" : "/" + string.Join("/", parts);
    }

    public static string GetParentRemotePath(string? remotePath)
    {
        var normalized = NormalizeRemoteBasePath(remotePath);
        if (normalized == "/")
            return "/";

        var lastSlash = normalized.LastIndexOf('/');
        return lastSlash <= 0 ? "/" : normalized[..lastSlash];
    }

    public static string NormalizeLocalTargetPath(string? inputPath, bool isVideo, string fallbackFolderName)
    {
        var defaultRoot = isVideo ? "Movies" : "Pictures";
        var raw = string.IsNullOrWhiteSpace(inputPath)
            ? $"{defaultRoot}/{NormalizeHierarchicalPath(fallbackFolderName, null)}"
            : inputPath.Trim();

        var segments = raw
            .Normalize(System.Text.NormalizationForm.FormC)
            .Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => s is not "." and not "..")
            .Select(s => s.Replace(":", "_"))
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToList();

        if (segments.Count == 0)
        {
            var fb = NormalizeHierarchicalPath(fallbackFolderName, null);
            return $"{defaultRoot}/{fb}/";
        }

        // Map "Downloads" alias to canonical Android "Download" root.
        if (segments[0].Equals("Downloads", StringComparison.OrdinalIgnoreCase))
            segments[0] = "Download";

        var firstIsRoot = AndroidMediaRootPrefixes.Contains(segments[0]);
        if (!firstIsRoot)
            segments.Insert(0, defaultRoot);

        return string.Join("/", segments) + "/";
    }

    public static string CombineLocalRelativePath(string baseRelativePath, string? subPath)
    {
        var cleanBase = baseRelativePath.Trim().Replace('\\', '/').TrimEnd('/');
        if (string.IsNullOrWhiteSpace(subPath))
            return string.IsNullOrWhiteSpace(cleanBase) ? "Pictures/" : cleanBase + "/";

        var subSegments = subPath.Trim()
            .Normalize(System.Text.NormalizationForm.FormC)
            .Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => s is not "." and not "..")
            .Select(s => s.Replace(":", "_"))
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToList();

        if (subSegments.Count == 0)
            return string.IsNullOrWhiteSpace(cleanBase) ? "Pictures/" : cleanBase + "/";

        var combined = string.IsNullOrWhiteSpace(cleanBase)
            ? string.Join("/", subSegments)
            : $"{cleanBase}/{string.Join("/", subSegments)}";
        return combined + "/";
    }

    public static bool IsHiddenFolder(string directoryName) =>
        !string.IsNullOrEmpty(directoryName) && directoryName.StartsWith('.');

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unitIndex = 0;
        while (value >= 1024 && unitIndex < units.Length - 1)
        {
            value /= 1024;
            unitIndex++;
        }

        return unitIndex == 0
            ? $"{value:0} {units[unitIndex]}"
            : $"{value:0.#} {units[unitIndex]}";
    }

    public static string FormatDuration(long durationMs)
    {
        if (durationMs <= 0) return "0:00";
        var ts = TimeSpan.FromMilliseconds(durationMs);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes}:{ts.Seconds:D2}";
    }

    public static string BuildEditedFileName(string originalFileName, string suffix)
    {
        var baseName = Path.GetFileNameWithoutExtension(originalFileName);
        var ext = Path.GetExtension(originalFileName);
        if (string.IsNullOrWhiteSpace(ext)) ext = ".jpg";
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        return $"{baseName}_{suffix}_{stamp}{ext}";
    }
}
