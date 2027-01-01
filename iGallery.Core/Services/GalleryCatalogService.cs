using iGallery.Core.Models;

namespace iGallery.Core.Services;

public sealed class GalleryCatalogService
{
    public List<MediaFolder> BuildCatalog(
        IEnumerable<MediaItem> localItems,
        IEnumerable<RemoteFileInfo> remoteFiles,
        AppSettings settings,
        bool applyFolderFilters = true,
        bool privateModeOnly = false,
        bool favoritesOnly = false,
        MediaType? mediaTypeFilter = null)
    {
        var (folders, _) = BuildHierarchyLevel(
            localItems,
            remoteFiles,
            settings,
            parentPath: null,
            applyFolderFilters: applyFolderFilters,
            privateModeOnly: privateModeOnly,
            favoritesOnly: favoritesOnly,
            mediaTypeFilter: mediaTypeFilter);
        return folders;
    }

    public List<MediaItem> BuildMergedSnapshot(
        IEnumerable<MediaItem> localItems,
        IEnumerable<RemoteFileInfo> remoteFiles,
        AppSettings settings) =>
        MergeAndDeduplicate(localItems, remoteFiles, settings);

    public (List<MediaFolder> Folders, List<MediaItem> DirectItems) BuildHierarchyLevel(
        IEnumerable<MediaItem> localItems,
        IEnumerable<RemoteFileInfo> remoteFiles,
        AppSettings settings,
        string? parentPath = null,
        bool applyFolderFilters = true,
        bool privateModeOnly = false,
        bool favoritesOnly = false,
        MediaType? mediaTypeFilter = null)
    {
        var mergedItems = MergeAndDeduplicate(localItems, remoteFiles, settings);
        return BuildHierarchyLevelFromMerged(mergedItems, settings, parentPath, applyFolderFilters, privateModeOnly, favoritesOnly, mediaTypeFilter);
    }

    public (List<MediaFolder> Folders, List<MediaItem> DirectItems) BuildHierarchyLevelFromMerged(
        IReadOnlyList<MediaItem> mergedItems,
        AppSettings settings,
        string? parentPath = null,
        bool applyFolderFilters = true,
        bool privateModeOnly = false,
        bool favoritesOnly = false,
        MediaType? mediaTypeFilter = null)
    {
        var excludedSet = NormalizeRuleSet(settings.ExcludedFolders);
        var includedSet = NormalizeRuleSet(settings.IncludedFolders);
        var privateSet = NormalizeRuleSet(settings.PrivateFolders);
        var flattenedList = (settings.FlattenedParentFolders ?? new List<string>())
            .Select(f => MediaFileHelper.NormalizeHierarchicalPath(f, null))
            .Where(f => !string.IsNullOrWhiteSpace(f) && !f.Equals("Unbekannt", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(f => f.Length)
            .ToArray();

        var favoritesSet = settings.FavoriteKeys ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var normalizedParent = string.IsNullOrWhiteSpace(parentPath)
            ? string.Empty
            : MediaFileHelper.NormalizeHierarchicalPath(parentPath, null);

        var directItems = new List<MediaItem>();
        var folderBuckets = new Dictionary<string, List<MediaItem>>(StringComparer.OrdinalIgnoreCase);
        var childSubfolderSets = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in mergedItems)
        {
            // Refresh live ShowVideos & IsFavorite even when operating on a cached snapshot.
            if (!settings.ShowVideos && item.IsVideo)
                continue;
            if (!MatchesSourceFilter(item, settings.SourceFilter))
                continue;

            item.IsFavorite = favoritesSet.Contains(item.Key);
            if (favoritesOnly && !item.IsFavorite)
                continue;
            if (mediaTypeFilter.HasValue && item.MediaType != mediaTypeFilter.Value)
                continue;

            var itemPath = MediaFileHelper.NormalizeHierarchicalPath(item.RelativeDirectoryPath, item.DirectoryName);
            var isPrivate = MatchesPathOrAncestor(itemPath, privateSet);

            if (applyFolderFilters)
            {
                if (privateModeOnly)
                {
                    if (!isPrivate)
                        continue;
                }
                else
                {
                    if (isPrivate)
                        continue;
                    if (!settings.ShowHiddenFolders && HasHiddenSegment(itemPath))
                        continue;
                }
            }
            else if (!settings.ShowHiddenFolders && HasHiddenSegment(itemPath) && !isPrivate)
            {
                continue;
            }

            if (applyFolderFilters && !privateModeOnly)
            {
                if (IsPathFilteredOut(itemPath, settings.FolderFilterMode, excludedSet, includedSet))
                    continue;
            }

            if (string.IsNullOrEmpty(normalizedParent))
            {
                string? matchedFlat = null;
                foreach (var flat in flattenedList)
                {
                    if (itemPath.Equals(flat, StringComparison.OrdinalIgnoreCase) ||
                        itemPath.StartsWith(flat + "/", StringComparison.OrdinalIgnoreCase))
                    {
                        matchedFlat = flat;
                        break;
                    }
                }

                string groupPath;
                if (matchedFlat is not null)
                {
                    // Skip files sitting directly inside a flattened parent (only show its subfolders).
                    if (itemPath.Equals(matchedFlat, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var remainder = itemPath[(matchedFlat.Length + 1)..];
                    var nextSlash = remainder.IndexOf('/');
                    var nextSegment = nextSlash < 0 ? remainder : remainder[..nextSlash];
                    groupPath = $"{matchedFlat}/{nextSegment}";
                }
                else
                {
                    groupPath = MediaFileHelper.GetTopLevelFolderName(itemPath);
                }

                AddToBucket(folderBuckets, childSubfolderSets, groupPath, itemPath, item);
            }
            else
            {
                if (itemPath.Equals(normalizedParent, StringComparison.OrdinalIgnoreCase))
                {
                    directItems.Add(item);
                }
                else if (itemPath.StartsWith(normalizedParent + "/", StringComparison.OrdinalIgnoreCase))
                {
                    var remainder = itemPath[(normalizedParent.Length + 1)..];
                    var nextSlash = remainder.IndexOf('/');
                    var nextSegment = nextSlash < 0 ? remainder : remainder[..nextSlash];
                    var groupPath = $"{normalizedParent}/{nextSegment}";
                    AddToBucket(folderBuckets, childSubfolderSets, groupPath, itemPath, item);
                }
            }
        }

        var folders = new List<MediaFolder>(folderBuckets.Count);
        foreach (var (fullPath, groupItems) in folderBuckets)
        {
            var sortedItems = SortMediaItems(groupItems, settings.MediaSortOrder);
            if (sortedItems.Count == 0)
                continue;

            string? bestLocalDir = null;
            var bestLocalDepth = int.MaxValue;
            MediaItem? remoteSample = null;
            var latestDateUtc = DateTime.MinValue;
            var localCount = 0;
            var remoteCount = 0;
            var syncedCount = 0;
            var totalSizeBytes = 0L;
            var allRemoteOnly = true;

            foreach (var it in sortedItems)
            {
                if (it.DateTakenUtc > latestDateUtc)
                    latestDateUtc = it.DateTakenUtc;
                totalSizeBytes += it.SizeBytes;

                if (it.HasLocalCopy)
                {
                    localCount++;
                    if (it.LocalPath is not null)
                    {
                        var dir = Path.GetDirectoryName(it.LocalPath);
                        if (!string.IsNullOrWhiteSpace(dir))
                        {
                            var itemNorm = MediaFileHelper.NormalizeHierarchicalPath(it.RelativeDirectoryPath, it.DirectoryName);
                            var depth = itemNorm.Equals(fullPath, StringComparison.OrdinalIgnoreCase)
                                ? 0
                                : dir.Count(c => c is '/' or '\\');
                            if (depth < bestLocalDepth)
                            {
                                bestLocalDepth = depth;
                                bestLocalDir = dir;
                            }
                        }
                    }
                }
                if (it.HasRemoteCopy)
                {
                    remoteCount++;
                    remoteSample ??= it;
                }
                if (it.LocationState == MediaLocationState.BothLocalAndRemote)
                    syncedCount++;
                if (it.LocationState != MediaLocationState.RemoteOnly)
                    allRemoteOnly = false;
            }

            var subfolderCount = childSubfolderSets.TryGetValue(fullPath, out var subs) ? subs.Count : 0;

            folders.Add(new MediaFolder
            {
                Name = MediaFileHelper.GetLeafFolderName(fullPath),
                FullPath = fullPath,
                RelativePath = fullPath,
                LocalPath = bestLocalDir,
                RemotePath = remoteSample?.RemotePath is not null
                    ? MediaFileHelper.CombineRemotePath(settings.Server.RemoteBasePath, fullPath)
                    : null,
                CoverItem = sortedItems[0],
                LatestDateUtc = latestDateUtc,
                TotalCount = sortedItems.Count,
                SubfolderCount = subfolderCount,
                LocalCount = localCount,
                RemoteCount = remoteCount,
                SyncedCount = syncedCount,
                TotalSizeBytes = totalSizeBytes,
                IsRemoteOnly = allRemoteOnly,
                IsExcluded = !privateModeOnly && MatchesPathOrAncestor(fullPath, excludedSet),
                Items = sortedItems
            });
        }

        return (SortFolders(folders, settings.FolderSortOrder), SortMediaItems(directItems, settings.MediaSortOrder));
    }

    public List<MediaItem> GetItemsUnderPath(
        IEnumerable<MediaItem> localItems,
        IEnumerable<RemoteFileInfo> remoteFiles,
        AppSettings settings,
        string? folderPath,
        bool favoritesOnly = false,
        MediaType? mediaTypeFilter = null,
        bool includePrivate = false)
    {
        var merged = MergeAndDeduplicate(localItems, remoteFiles, settings);
        return GetItemsUnderPathFromMerged(merged, settings, folderPath, favoritesOnly, mediaTypeFilter, includePrivate);
    }

    public List<MediaItem> GetItemsUnderPathFromMerged(
        IReadOnlyList<MediaItem> mergedItems,
        AppSettings settings,
        string? folderPath,
        bool favoritesOnly = false,
        MediaType? mediaTypeFilter = null,
        bool includePrivate = false)
    {
        var excludedSet = NormalizeRuleSet(settings.ExcludedFolders);
        var includedSet = NormalizeRuleSet(settings.IncludedFolders);
        var privateSet = NormalizeRuleSet(settings.PrivateFolders);
        var favoritesSet = settings.FavoriteKeys ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var normalized = string.IsNullOrWhiteSpace(folderPath)
            ? null
            : MediaFileHelper.NormalizeHierarchicalPath(folderPath, null);

        var list = new List<MediaItem>();
        foreach (var item in mergedItems)
        {
            if (!settings.ShowVideos && item.IsVideo)
                continue;
            if (!MatchesSourceFilter(item, settings.SourceFilter))
                continue;

            item.IsFavorite = favoritesSet.Contains(item.Key);
            if (favoritesOnly && !item.IsFavorite)
                continue;
            if (mediaTypeFilter.HasValue && item.MediaType != mediaTypeFilter.Value)
                continue;

            var p = MediaFileHelper.NormalizeHierarchicalPath(item.RelativeDirectoryPath, item.DirectoryName);
            if (normalized is not null &&
                !p.Equals(normalized, StringComparison.OrdinalIgnoreCase) &&
                !p.StartsWith(normalized + "/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!includePrivate && MatchesPathOrAncestor(p, privateSet))
                continue;
            if (!settings.ShowHiddenFolders && HasHiddenSegment(p))
                continue;
            if (!includePrivate && IsPathFilteredOut(p, settings.FolderFilterMode, excludedSet, includedSet))
                continue;

            list.Add(item);
        }

        return SortMediaItems(list, settings.MediaSortOrder);
    }

    private static List<MediaItem> MergeAndDeduplicate(
        IEnumerable<MediaItem> localItems,
        IEnumerable<RemoteFileInfo> remoteFiles,
        AppSettings settings)
    {
        var merged = new Dictionary<string, MediaItem>(StringComparer.OrdinalIgnoreCase);
        var localByNameAndSize = new Dictionary<string, List<MediaItem>>(StringComparer.OrdinalIgnoreCase);
        var favoritesSet = settings.FavoriteKeys ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawLocal in localItems)
        {
            if (MediaFileHelper.IsExcludedSystemMediaRootPath(rawLocal.RelativeDirectoryPath) ||
                MediaFileHelper.IsExcludedSystemMediaRootPath(rawLocal.DirectoryName))
                continue;

            var item = rawLocal.Clone();
            var hierarchical = MediaFileHelper.NormalizeHierarchicalPath(item.RelativeDirectoryPath, item.DirectoryName);
            item.RelativeDirectoryPath = hierarchical;
            item.DirectoryName = hierarchical;
            item.FileName = item.FileName.Trim().Normalize(System.Text.NormalizationForm.FormC);
            item.LocationState = MediaLocationState.LocalOnly;
            item.IsFavorite = favoritesSet.Contains(item.Key);
            merged[item.Key] = item;

            if (item.SizeBytes > 0)
            {
                var altKey = BuildNameSizeKey(item.FileName, item.SizeBytes);
                if (!localByNameAndSize.TryGetValue(altKey, out var bucket))
                {
                    bucket = new List<MediaItem>(1);
                    localByNameAndSize[altKey] = bucket;
                }
                bucket.Add(item);
            }
        }

        foreach (var remote in remoteFiles)
        {
            if (MediaFileHelper.IsExcludedSystemMediaRootPath(remote.DirectoryName))
                continue;

            var dirPath = MediaFileHelper.NormalizeHierarchicalPath(remote.DirectoryName, null);
            var normalizedFileName = remote.FileName.Trim().Normalize(System.Text.NormalizationForm.FormC);
            var key = MediaFileHelper.BuildMediaKey(dirPath, normalizedFileName);

            MediaItem? existing = null;
            if (!merged.TryGetValue(key, out existing) && remote.SizeBytes > 0)
            {
                var altKey = BuildNameSizeKey(normalizedFileName, remote.SizeBytes);
                if (localByNameAndSize.TryGetValue(altKey, out var candidates))
                {
                    var remoteLeaf = MediaFileHelper.GetLeafFolderName(dirPath);
                    existing = candidates.FirstOrDefault(c =>
                    {
                        var localLeaf = MediaFileHelper.GetLeafFolderName(c.RelativeDirectoryPath);
                        return remoteLeaf.Equals(localLeaf, StringComparison.OrdinalIgnoreCase)
                            || remoteLeaf.EndsWith("_" + localLeaf, StringComparison.OrdinalIgnoreCase)
                            || localLeaf.EndsWith("_" + remoteLeaf, StringComparison.OrdinalIgnoreCase);
                    });
                }
            }

            if (existing is not null)
            {
                existing.LocationState = MediaLocationState.BothLocalAndRemote;
                existing.RemotePath = remote.RemotePath;
                if (existing.SizeBytes <= 0 && remote.SizeBytes > 0)
                    existing.SizeBytes = remote.SizeBytes;
                if (remote.LastModifiedUtc > DateTime.MinValue.AddYears(1) &&
                    existing.DateTakenUtc <= DateTime.MinValue.AddYears(1))
                {
                    existing.DateTakenUtc = remote.LastModifiedUtc;
                }
            }
            else
            {
                merged[key] = new MediaItem
                {
                    Id = $"remote:{remote.RemotePath}",
                    FileName = normalizedFileName,
                    DirectoryName = dirPath,
                    RelativeDirectoryPath = dirPath,
                    RemotePath = remote.RemotePath,
                    MediaType = remote.MediaType,
                    LocationState = MediaLocationState.RemoteOnly,
                    DateTakenUtc = remote.LastModifiedUtc,
                    SizeBytes = remote.SizeBytes,
                    MimeType = MediaFileHelper.GetMimeType(normalizedFileName),
                    IsFavorite = favoritesSet.Contains(key)
                };
            }
        }

        return merged.Values.ToList();
    }

    private static void AddToBucket(
        Dictionary<string, List<MediaItem>> folderBuckets,
        Dictionary<string, HashSet<string>> childSubfolderSets,
        string groupPath,
        string itemPath,
        MediaItem item)
    {
        if (!folderBuckets.TryGetValue(groupPath, out var list))
        {
            list = new List<MediaItem>();
            folderBuckets[groupPath] = list;
        }
        list.Add(item);

        if (itemPath.Length > groupPath.Length && itemPath.StartsWith(groupPath + "/", StringComparison.OrdinalIgnoreCase))
        {
            var rest = itemPath[(groupPath.Length + 1)..];
            var slash = rest.IndexOf('/');
            var childName = slash < 0 ? rest : rest[..slash];
            if (!childSubfolderSets.TryGetValue(groupPath, out var subs))
            {
                subs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                childSubfolderSets[groupPath] = subs;
            }
            subs.Add(childName);
        }
    }

    private static bool HasHiddenSegment(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        var span = path.AsSpan();
        var start = 0;
        while (start < span.Length)
        {
            var slash = span[start..].IndexOf('/');
            var seg = slash < 0 ? span[start..] : span.Slice(start, slash);
            if (seg.Length > 0 && seg[0] == '.')
                return true;
            if (slash < 0) break;
            start += slash + 1;
        }
        return false;
    }

    public static HashSet<string> NormalizeRuleSet(IEnumerable<string>? paths)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (paths is null) return set;

        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var norm = MediaFileHelper.NormalizeHierarchicalPath(raw, null);
            if (!string.IsNullOrWhiteSpace(norm) && !norm.Equals("Unbekannt", StringComparison.OrdinalIgnoreCase))
                set.Add(norm);
        }
        return set;
    }

    public static bool MatchesPathOrAncestor(string normalizedItemPath, ISet<string> normalizedRuleSet)
    {
        if (normalizedRuleSet.Count == 0 || string.IsNullOrWhiteSpace(normalizedItemPath))
            return false;

        if (normalizedRuleSet.Contains(normalizedItemPath))
            return true;

        var idx = normalizedItemPath.LastIndexOf('/');
        while (idx > 0)
        {
            var ancestor = normalizedItemPath[..idx];
            if (normalizedRuleSet.Contains(ancestor))
                return true;
            idx = ancestor.LastIndexOf('/');
        }

        return false;
    }

    public static bool IsPathFilteredOut(
        string normalizedItemPath,
        FolderFilterMode mode,
        ISet<string> normalizedExcluded,
        ISet<string> normalizedIncluded)
    {
        return mode switch
        {
            FolderFilterMode.IncludeOnlySelected =>
                normalizedIncluded.Count > 0 && !MatchesPathOrAncestor(normalizedItemPath, normalizedIncluded),
            _ => MatchesPathOrAncestor(normalizedItemPath, normalizedExcluded)
        };
    }

    public List<string> GetAllDiscoveredFolderNames(
        IEnumerable<MediaItem> localItems,
        IEnumerable<RemoteFileInfo> remoteFiles,
        bool includeHidden = false)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in localItems)
        {
            if (MediaFileHelper.IsExcludedSystemMediaRootPath(item.RelativeDirectoryPath) ||
                MediaFileHelper.IsExcludedSystemMediaRootPath(item.DirectoryName))
                continue;
            var top = MediaFileHelper.GetTopLevelFolderName(
                MediaFileHelper.NormalizeHierarchicalPath(item.RelativeDirectoryPath, item.DirectoryName));
            if (includeHidden || !MediaFileHelper.IsHiddenFolder(top))
                names.Add(top);
        }

        foreach (var remote in remoteFiles)
        {
            if (MediaFileHelper.IsExcludedSystemMediaRootPath(remote.DirectoryName))
                continue;
            var top = MediaFileHelper.GetTopLevelFolderName(
                MediaFileHelper.NormalizeHierarchicalPath(remote.DirectoryName, null));
            if (includeHidden || !MediaFileHelper.IsHiddenFolder(top))
                names.Add(top);
        }

        return names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public List<string> GetAllParentFoldersWithSubfolders(
        IEnumerable<MediaItem> localItems,
        IEnumerable<RemoteFileInfo> remoteFiles,
        bool includeHidden = false)
    {
        var parents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void InspectPath(string normalizedPath)
        {
            if (string.IsNullOrWhiteSpace(normalizedPath) || normalizedPath.Equals("Unbekannt", StringComparison.OrdinalIgnoreCase))
                return;
            var parts = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
                return;
            if (!includeHidden && parts.Any(MediaFileHelper.IsHiddenFolder))
                return;

            var acc = parts[0];
            parents.Add(acc);
            for (var i = 1; i < parts.Length - 1; i++)
            {
                acc = $"{acc}/{parts[i]}";
                parents.Add(acc);
            }
        }

        foreach (var item in localItems)
        {
            if (MediaFileHelper.IsExcludedSystemMediaRootPath(item.RelativeDirectoryPath) ||
                MediaFileHelper.IsExcludedSystemMediaRootPath(item.DirectoryName))
                continue;
            InspectPath(MediaFileHelper.NormalizeHierarchicalPath(item.RelativeDirectoryPath, item.DirectoryName));
        }

        foreach (var remote in remoteFiles)
        {
            if (MediaFileHelper.IsExcludedSystemMediaRootPath(remote.DirectoryName))
                continue;
            InspectPath(MediaFileHelper.NormalizeHierarchicalPath(remote.DirectoryName, null));
        }

        return parents.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static bool MatchesSourceFilter(MediaItem item, MediaSourceFilter filter) => filter switch
    {
        MediaSourceFilter.LocalOnly => item.HasLocalCopy,
        MediaSourceFilter.RemoteOnly => item.HasRemoteCopy,
        _ => true
    };

    public static bool IsFolderFilteredOut(
        string folderName,
        FolderFilterMode mode,
        ISet<string> excludedFolders,
        ISet<string> includedFolders)
    {
        var norm = MediaFileHelper.NormalizeHierarchicalPath(folderName, null);
        return IsPathFilteredOut(norm, mode, excludedFolders, includedFolders);
    }

    public static List<MediaFolder> SortFolders(List<MediaFolder> folders, SortOrder order) => order switch
    {
        SortOrder.DateAscending => folders.OrderBy(f => f.LatestDateUtc).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList(),
        SortOrder.NameAscending => folders.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList(),
        SortOrder.NameDescending => folders.OrderByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList(),
        SortOrder.SizeDescending => folders.OrderByDescending(f => f.TotalSizeBytes).ThenByDescending(f => f.LatestDateUtc).ToList(),
        _ => folders.OrderByDescending(f => f.LatestDateUtc).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList()
    };

    public static List<MediaItem> SortMediaItems(List<MediaItem> items, SortOrder order) => order switch
    {
        SortOrder.DateAscending => items.OrderBy(i => i.DateTakenUtc).ThenBy(i => i.FileName, StringComparer.OrdinalIgnoreCase).ToList(),
        SortOrder.NameAscending => items.OrderBy(i => i.FileName, StringComparer.OrdinalIgnoreCase).ToList(),
        SortOrder.NameDescending => items.OrderByDescending(i => i.FileName, StringComparer.OrdinalIgnoreCase).ToList(),
        SortOrder.SizeDescending => items.OrderByDescending(i => i.SizeBytes).ThenByDescending(i => i.DateTakenUtc).ToList(),
        _ => items.OrderByDescending(i => i.DateTakenUtc).ThenBy(i => i.FileName, StringComparer.OrdinalIgnoreCase).ToList()
    };

    private static string BuildNameSizeKey(string fileName, long sizeBytes) =>
        $"{fileName.Trim().Normalize(System.Text.NormalizationForm.FormC).ToLowerInvariant()}|{sizeBytes}";
}
