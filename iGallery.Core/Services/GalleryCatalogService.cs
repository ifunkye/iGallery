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

        var excludedSet = new HashSet<string>(settings.ExcludedFolders, StringComparer.OrdinalIgnoreCase);
        var includedSet = new HashSet<string>(settings.IncludedFolders, StringComparer.OrdinalIgnoreCase);
        var privateSet = new HashSet<string>(settings.PrivateFolders, StringComparer.OrdinalIgnoreCase);
        var flattenedList = (settings.FlattenedParentFolders ?? new List<string>())
            .Select(f => MediaFileHelper.NormalizeHierarchicalPath(f, null))
            .Where(f => !string.IsNullOrWhiteSpace(f) && !f.Equals("Unbekannt", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(f => f.Length)
            .ToArray();

        var filtered = mergedItems.Where(item => MatchesSourceFilter(item, settings.SourceFilter));
        if (favoritesOnly)
            filtered = filtered.Where(item => item.IsFavorite);
        if (mediaTypeFilter.HasValue)
            filtered = filtered.Where(item => item.MediaType == mediaTypeFilter.Value);

        var normalizedParent = string.IsNullOrWhiteSpace(parentPath)
            ? string.Empty
            : MediaFileHelper.NormalizeHierarchicalPath(parentPath, null);

        var directItems = new List<MediaItem>();
        var folderBuckets = new Dictionary<string, List<MediaItem>>(StringComparer.OrdinalIgnoreCase);
        var childSubfolderSets = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in filtered)
        {
            var itemPath = MediaFileHelper.NormalizeHierarchicalPath(item.RelativeDirectoryPath, item.DirectoryName);
            var topSegment = MediaFileHelper.GetTopLevelFolderName(itemPath);

            var isPrivate = privateSet.Contains(itemPath) || privateSet.Contains(topSegment);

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
                var excludedExactOrTop = IsFolderFilteredOut(itemPath, settings.FolderFilterMode, excludedSet, includedSet)
                    || (settings.FolderFilterMode == FolderFilterMode.ExcludeSelected && excludedSet.Contains(topSegment))
                    || (settings.FolderFilterMode == FolderFilterMode.IncludeOnlySelected && includedSet.Count > 0 && !includedSet.Contains(itemPath) && !includedSet.Contains(topSegment));
                if (excludedExactOrTop)
                    continue;
            }

            if (string.IsNullOrEmpty(normalizedParent))
            {
                string? matchedFlat = null;
                foreach (var flat in flattenedList)
                {
                    if (itemPath.Equals(flat, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedFlat = flat;
                        break;
                    }
                    if (itemPath.StartsWith(flat + "/", StringComparison.OrdinalIgnoreCase))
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
                    groupPath = topSegment;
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

            MediaItem? localSample = null;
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
                    localSample ??= it;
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
                LocalPath = localSample?.LocalPath is not null ? Path.GetDirectoryName(localSample.LocalPath) : null,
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
                IsExcluded = !privateModeOnly && (excludedSet.Contains(fullPath) || excludedSet.Contains(MediaFileHelper.GetTopLevelFolderName(fullPath))),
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
        MediaType? mediaTypeFilter = null)
    {
        var merged = MergeAndDeduplicate(localItems, remoteFiles, settings);
        return GetItemsUnderPathFromMerged(merged, settings, folderPath, favoritesOnly, mediaTypeFilter);
    }

    public List<MediaItem> GetItemsUnderPathFromMerged(
        IReadOnlyList<MediaItem> mergedItems,
        AppSettings settings,
        string? folderPath,
        bool favoritesOnly = false,
        MediaType? mediaTypeFilter = null)
    {
        var filtered = mergedItems.Where(item => MatchesSourceFilter(item, settings.SourceFilter));
        if (favoritesOnly)
            filtered = filtered.Where(item => item.IsFavorite);
        if (mediaTypeFilter.HasValue)
            filtered = filtered.Where(item => item.MediaType == mediaTypeFilter.Value);

        if (string.IsNullOrWhiteSpace(folderPath))
            return SortMediaItems(filtered.ToList(), settings.MediaSortOrder);

        var normalized = MediaFileHelper.NormalizeHierarchicalPath(folderPath, null);
        return SortMediaItems(filtered.Where(item =>
        {
            var p = MediaFileHelper.NormalizeHierarchicalPath(item.RelativeDirectoryPath, item.DirectoryName);
            return p.Equals(normalized, StringComparison.OrdinalIgnoreCase)
                || p.StartsWith(normalized + "/", StringComparison.OrdinalIgnoreCase);
        }).ToList(), settings.MediaSortOrder);
    }

    private static List<MediaItem> MergeAndDeduplicate(
        IEnumerable<MediaItem> localItems,
        IEnumerable<RemoteFileInfo> remoteFiles,
        AppSettings settings)
    {
        var merged = new Dictionary<string, MediaItem>(StringComparer.OrdinalIgnoreCase);
        var localByNameAndSize = new Dictionary<string, MediaItem>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawLocal in localItems)
        {
            if (!settings.ShowVideos && rawLocal.IsVideo)
                continue;
            if (MediaFileHelper.IsExcludedSystemMediaRootPath(rawLocal.RelativeDirectoryPath) ||
                MediaFileHelper.IsExcludedSystemMediaRootPath(rawLocal.DirectoryName))
                continue;

            var item = rawLocal.Clone();
            var hierarchical = MediaFileHelper.NormalizeHierarchicalPath(item.RelativeDirectoryPath, item.DirectoryName);
            item.RelativeDirectoryPath = hierarchical;
            item.DirectoryName = hierarchical;
            item.FileName = item.FileName.Trim().Normalize(System.Text.NormalizationForm.FormC);
            item.LocationState = MediaLocationState.LocalOnly;
            item.IsFavorite = settings.FavoriteKeys.Contains(item.Key);
            merged[item.Key] = item;

            if (item.SizeBytes > 0)
            {
                var altKey = BuildNameSizeKey(item.FileName, item.SizeBytes);
                localByNameAndSize.TryAdd(altKey, item);
            }
        }

        foreach (var remote in remoteFiles)
        {
            if (!settings.ShowVideos && remote.MediaType == MediaType.Video)
                continue;
            if (MediaFileHelper.IsExcludedSystemMediaRootPath(remote.DirectoryName))
                continue;

            var dirPath = MediaFileHelper.NormalizeHierarchicalPath(remote.DirectoryName, null);
            var normalizedFileName = remote.FileName.Trim().Normalize(System.Text.NormalizationForm.FormC);
            var key = MediaFileHelper.BuildMediaKey(dirPath, normalizedFileName);

            MediaItem? existing = null;
            if (!merged.TryGetValue(key, out existing) && remote.SizeBytes > 0)
            {
                var altKey = BuildNameSizeKey(normalizedFileName, remote.SizeBytes);
                localByNameAndSize.TryGetValue(altKey, out existing);
            }

            if (existing is not null)
            {
                existing.LocationState = MediaLocationState.BothLocalAndRemote;
                existing.RemotePath = remote.RemotePath;
                if (existing.SizeBytes <= 0)
                    existing.SizeBytes = remote.SizeBytes;
                if (remote.LastModifiedUtc > existing.DateTakenUtc && existing.DateTakenUtc == DateTime.MinValue)
                    existing.DateTakenUtc = remote.LastModifiedUtc;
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
                    IsFavorite = settings.FavoriteKeys.Contains(key)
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

    private static bool HasHiddenSegment(string path) =>
        path.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(MediaFileHelper.IsHiddenFolder);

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

            // Every prefix except the leaf directory has at least one subfolder.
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
        return mode switch
        {
            FolderFilterMode.IncludeOnlySelected => includedFolders.Count > 0 && !includedFolders.Contains(folderName),
            _ => excludedFolders.Contains(folderName)
        };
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
