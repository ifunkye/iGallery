using iGallery.Core.Models;
using iGallery.Core.Services;
using Xunit;

namespace iGallery.Tests;

public class GalleryCatalogServiceTests
{
    private readonly GalleryCatalogService _sut = new();

    private static MediaItem MakeLocal(string dir, string name, DateTime dateUtc, long size = 1000, MediaType type = MediaType.Image) => new()
    {
        Id = $"local:{dir}:{name}",
        DirectoryName = dir,
        FileName = name,
        LocalPath = $"/storage/{dir}/{name}",
        ContentUri = $"content://media/{dir}/{name}",
        DateTakenUtc = dateUtc,
        SizeBytes = size,
        MediaType = type
    };

    private static RemoteFileInfo MakeRemote(string dir, string name, DateTime dateUtc, long size = 1000, MediaType type = MediaType.Image) => new()
    {
        DirectoryName = dir,
        FileName = name,
        RemotePath = $"/iGallery/{dir}/{name}",
        LastModifiedUtc = dateUtc,
        SizeBytes = size,
        MediaType = type
    };

    [Fact]
    public void BuildCatalog_SortsFoldersByDateDescendingByDefault()
    {
        var settings = new AppSettings();
        var locals = new[]
        {
            MakeLocal("Urlaub2024", "a.jpg", new DateTime(2024, 6, 1, 10, 0, 0, DateTimeKind.Utc)),
            MakeLocal("Camera", "b.jpg", new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc)),
            MakeLocal("Screenshots", "c.png", new DateTime(2025, 3, 15, 8, 0, 0, DateTimeKind.Utc))
        };

        var folders = _sut.BuildCatalog(locals, [], settings);

        Assert.Equal(3, folders.Count);
        Assert.Equal("Camera", folders[0].Name);
        Assert.Equal("Screenshots", folders[1].Name);
        Assert.Equal("Urlaub2024", folders[2].Name);
    }

    [Fact]
    public void BuildCatalog_MergesLocalAndRemoteItemsCorrectly()
    {
        var settings = new AppSettings { SourceFilter = MediaSourceFilter.LocalAndRemote };
        var dt = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var locals = new[]
        {
            MakeLocal("Camera", "local_only.jpg", dt),
            MakeLocal("Camera", "synced.jpg", dt.AddMinutes(1))
        };
        var remotes = new[]
        {
            MakeRemote("Camera", "synced.jpg", dt.AddMinutes(1)),
            MakeRemote("Camera", "remote_only.jpg", dt.AddMinutes(2))
        };

        var folders = _sut.BuildCatalog(locals, remotes, settings);
        var camera = Assert.Single(folders);

        Assert.Equal(3, camera.TotalCount);
        Assert.Equal(2, camera.LocalCount);
        Assert.Equal(2, camera.RemoteCount);
        Assert.Equal(1, camera.SyncedCount);
        Assert.Contains(camera.Items, i => i.FileName == "local_only.jpg" && i.LocationState == MediaLocationState.LocalOnly);
        Assert.Contains(camera.Items, i => i.FileName == "synced.jpg" && i.LocationState == MediaLocationState.BothLocalAndRemote);
        Assert.Contains(camera.Items, i => i.FileName == "remote_only.jpg" && i.LocationState == MediaLocationState.RemoteOnly);
    }

    [Fact]
    public void BuildCatalog_RespectsLocalOnlyAndRemoteOnlyFilters()
    {
        var dt = new DateTime(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);
        var locals = new[] { MakeLocal("Camera", "a.jpg", dt), MakeLocal("Camera", "both.jpg", dt) };
        var remotes = new[] { MakeRemote("Camera", "both.jpg", dt), MakeRemote("Archiv", "r.jpg", dt) };

        var localOnly = _sut.BuildCatalog(locals, remotes, new AppSettings { SourceFilter = MediaSourceFilter.LocalOnly });
        Assert.Single(localOnly);
        Assert.Equal("Camera", localOnly[0].Name);
        Assert.Equal(2, localOnly[0].TotalCount);

        var remoteOnly = _sut.BuildCatalog(locals, remotes, new AppSettings { SourceFilter = MediaSourceFilter.RemoteOnly });
        Assert.Equal(2, remoteOnly.Count);
        Assert.Single(remoteOnly.First(f => f.Name == "Camera").Items);
        Assert.True(remoteOnly.First(f => f.Name == "Archiv").IsRemoteOnly);
    }

    [Fact]
    public void BuildCatalog_ExcludeAndIncludeOnlyFolderModesWork()
    {
        var dt = DateTime.UtcNow;
        var locals = new[]
        {
            MakeLocal("Camera", "a.jpg", dt),
            MakeLocal("WhatsApp", "b.jpg", dt),
            MakeLocal("Screenshots", "c.png", dt)
        };

        var excludeSettings = new AppSettings
        {
            FolderFilterMode = FolderFilterMode.ExcludeSelected,
            ExcludedFolders = ["WhatsApp"]
        };
        var excluded = _sut.BuildCatalog(locals, [], excludeSettings);
        Assert.Equal(2, excluded.Count);
        Assert.DoesNotContain(excluded, f => f.Name == "WhatsApp");

        var includeSettings = new AppSettings
        {
            FolderFilterMode = FolderFilterMode.IncludeOnlySelected,
            IncludedFolders = ["Camera"]
        };
        var included = _sut.BuildCatalog(locals, [], includeSettings);
        var single = Assert.Single(included);
        Assert.Equal("Camera", single.Name);
    }

    [Fact]
    public void BuildCatalog_FiltersHiddenFoldersAndVideos()
    {
        var dt = DateTime.UtcNow;
        var locals = new[]
        {
            MakeLocal(".hidden", "secret.jpg", dt),
            MakeLocal("Camera", "clip.mp4", dt, type: MediaType.Video),
            MakeLocal("Camera", "pic.jpg", dt, type: MediaType.Image)
        };

        var settings = new AppSettings { ShowHiddenFolders = false, ShowVideos = false };
        var folders = _sut.BuildCatalog(locals, [], settings);

        var camera = Assert.Single(folders);
        Assert.Equal("Camera", camera.Name);
        var item = Assert.Single(camera.Items);
        Assert.Equal("pic.jpg", item.FileName);
    }

    [Fact]
    public void BuildCatalog_DeduplicatesUnicodeNfdVsNfcAndCaseDifferences()
    {
        var dt = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var nfcName = "u\u0308bung.jpg".Normalize(System.Text.NormalizationForm.FormC); // übung.jpg
        var nfdName = "u\u0308bung.jpg".Normalize(System.Text.NormalizationForm.FormD);

        var locals = new[] { MakeLocal("Camera", nfcName, dt, size: 2048) };
        var remotes = new[] { MakeRemote("camera", nfdName, dt, size: 2048) };

        var folders = _sut.BuildCatalog(locals, remotes, new AppSettings());
        var camera = Assert.Single(folders);
        var item = Assert.Single(camera.Items);
        Assert.Equal(MediaLocationState.BothLocalAndRemote, item.LocationState);
    }

    [Fact]
    public void BuildCatalog_DeduplicatesSameFileNameAndSizeAcrossDifferentFolderNames()
    {
        var dt = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var locals = new[] { MakeLocal("Camera", "IMG_9999.jpg", dt, size: 4096) };
        var remotes = new[] { MakeRemote("DCIM_Camera", "img_9999.JPG", dt, size: 4096) };

        var folders = _sut.BuildCatalog(locals, remotes, new AppSettings());
        var folder = Assert.Single(folders);
        var item = Assert.Single(folder.Items);
        Assert.Equal(MediaLocationState.BothLocalAndRemote, item.LocationState);
        Assert.Equal("/iGallery/DCIM_Camera/img_9999.JPG", item.RemotePath);
    }

    [Fact]
    public void BuildCatalog_PrivateModeShowsOnlyPrivateFoldersAndHidesThemInNormalMode()
    {
        var dt = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var locals = new[]
        {
            MakeLocal("Camera", "pub.jpg", dt),
            MakeLocal("Secret", "priv.jpg", dt),
            MakeLocal("Vault", "v.jpg", dt)
        };
        var settings = new AppSettings
        {
            PrivateFolders = ["Secret", "Vault"],
            ExcludedFolders = ["Secret"] // private mode ignores normal exclude list
        };

        var normal = _sut.BuildCatalog(locals, [], settings, applyFolderFilters: true, privateModeOnly: false);
        Assert.Single(normal);
        Assert.Equal("Camera", normal[0].Name);

        var priv = _sut.BuildCatalog(locals, [], settings, applyFolderFilters: true, privateModeOnly: true);
        Assert.Equal(2, priv.Count);
        Assert.Contains(priv, f => f.Name == "Secret");
        Assert.Contains(priv, f => f.Name == "Vault");
        Assert.DoesNotContain(priv, f => f.Name == "Camera");
    }

    [Fact]
    public void BuildHierarchyLevel_NavigatesNestedSubfoldersCleanly()
    {
        var dt = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var locals = new[]
        {
            new MediaItem { Id = "1", FileName = "m1.jpg", DirectoryName = "pr0gramm/memes", RelativeDirectoryPath = "pr0gramm/memes", DateTakenUtc = dt, SizeBytes = 100 },
            new MediaItem { Id = "2", FileName = "m2.jpg", DirectoryName = "pr0gramm/memes", RelativeDirectoryPath = "pr0gramm/memes", DateTakenUtc = dt.AddMinutes(1), SizeBytes = 100 },
            new MediaItem { Id = "3", FileName = "c1.jpg", DirectoryName = "pr0gramm/cats", RelativeDirectoryPath = "pr0gramm/cats", DateTakenUtc = dt.AddMinutes(2), SizeBytes = 100 },
            new MediaItem { Id = "4", FileName = "root.jpg", DirectoryName = "pr0gramm", RelativeDirectoryPath = "pr0gramm", DateTakenUtc = dt.AddMinutes(3), SizeBytes = 100 },
            new MediaItem { Id = "5", FileName = "pic.jpg", DirectoryName = "Camera", RelativeDirectoryPath = "Camera", DateTakenUtc = dt.AddMinutes(4), SizeBytes = 100 }
        };

        var settings = new AppSettings();

        // Root level
        var (rootFolders, rootItems) = _sut.BuildHierarchyLevel(locals, [], settings, parentPath: null);
        Assert.Empty(rootItems);
        Assert.Equal(2, rootFolders.Count);
        var pr0 = rootFolders.First(f => f.Name == "pr0gramm");
        Assert.Equal("pr0gramm", pr0.FullPath);
        Assert.Equal(2, pr0.SubfolderCount);
        Assert.Equal(4, pr0.TotalCount);

        // Inside "pr0gramm"
        var (subFolders, directItems) = _sut.BuildHierarchyLevel(locals, [], settings, parentPath: "pr0gramm");
        Assert.Single(directItems);
        Assert.Equal("root.jpg", directItems[0].FileName);
        Assert.Equal(2, subFolders.Count);
        Assert.Contains(subFolders, f => f.FullPath == "pr0gramm/memes" && f.TotalCount == 2);
        Assert.Contains(subFolders, f => f.FullPath == "pr0gramm/cats" && f.TotalCount == 1);

        // Inside "pr0gramm/memes"
        var (leafSubs, leafItems) = _sut.BuildHierarchyLevel(locals, [], settings, parentPath: "pr0gramm/memes");
        Assert.Empty(leafSubs);
        Assert.Equal(2, leafItems.Count);
    }

    [Fact]
    public void BuildCatalog_StripsAndroidMediaAppPrefixAndExcludesBareSystemDirs()
    {
        var dt = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        var locals = new[]
        {
            new MediaItem
            {
                Id = "1",
                FileName = "wa1.jpg",
                DirectoryName = "Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Images",
                RelativeDirectoryPath = "Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Images",
                DateTakenUtc = dt,
                SizeBytes = 100
            },
            new MediaItem
            {
                Id = "1b",
                FileName = "wa2.mp4",
                DirectoryName = "Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Video",
                RelativeDirectoryPath = "Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Video",
                DateTakenUtc = dt,
                SizeBytes = 200,
                MediaType = MediaType.Video
            },
            new MediaItem
            {
                Id = "2",
                FileName = "bare_app.jpg",
                DirectoryName = "Android/media/com.example.app",
                RelativeDirectoryPath = "Android/media/com.example.app",
                DateTakenUtc = dt,
                SizeBytes = 100
            },
            new MediaItem
            {
                Id = "3",
                FileName = "bare_media.jpg",
                DirectoryName = "Android/media",
                RelativeDirectoryPath = "Android/media",
                DateTakenUtc = dt,
                SizeBytes = 100
            },
            new MediaItem
            {
                Id = "4",
                FileName = "bare_android.jpg",
                DirectoryName = "Android",
                RelativeDirectoryPath = "Android",
                DateTakenUtc = dt,
                SizeBytes = 100
            }
        };

        var settings = new AppSettings();
        var merged = _sut.BuildMergedSnapshot(locals, [], settings);
        var (folders, _) = _sut.BuildHierarchyLevelFromMerged(merged, settings);

        Assert.Equal(2, folders.Count);
        Assert.Contains(folders, f => f.Name == "WhatsApp Images" && f.FullPath == "WhatsApp Images");
        Assert.Contains(folders, f => f.Name == "WhatsApp Video" && f.FullPath == "WhatsApp Video");
        Assert.DoesNotContain(folders, f => f.Name.Equals("Android", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(folders, f => f.Name.Equals("media", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(folders, f => f.Name.Equals("com.whatsapp", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(folders, f => f.Name.Equals("WhatsApp", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(folders, f => f.Name.Equals("Media", StringComparison.OrdinalIgnoreCase));

        var discovered = _sut.GetAllDiscoveredFolderNames(locals, []);
        Assert.Equal(["WhatsApp Images", "WhatsApp Video"], discovered);
    }

    [Fact]
    public void BuildMergedSnapshot_MatchesBuildHierarchyLevel()
    {
        var dt = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var locals = new[] { MakeLocal("Camera", "a.jpg", dt), MakeLocal("Camera", "b.jpg", dt.AddMinutes(1)) };
        var remotes = new[] { MakeRemote("Camera", "b.jpg", dt.AddMinutes(1)), MakeRemote("Archiv", "c.jpg", dt) };
        var settings = new AppSettings();

        var direct = _sut.BuildHierarchyLevel(locals, remotes, settings);
        var merged = _sut.BuildMergedSnapshot(locals, remotes, settings);
        var fromMerged = _sut.BuildHierarchyLevelFromMerged(merged, settings);

        Assert.Equal(direct.Folders.Count, fromMerged.Folders.Count);
        Assert.Equal(direct.Folders.Select(f => f.TotalCount), fromMerged.Folders.Select(f => f.TotalCount));
        Assert.Equal(direct.Folders.Select(f => f.SyncedCount), fromMerged.Folders.Select(f => f.SyncedCount));
    }

    [Fact]
    public void BuildCatalog_FlattenedParentFolders_ShowsOnlySubfoldersAtRoot()
    {
        var dt = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var locals = new[]
        {
            new MediaItem { Id = "1", FileName = "m1.jpg", DirectoryName = "pr0gramm/memes", RelativeDirectoryPath = "pr0gramm/memes", DateTakenUtc = dt, SizeBytes = 100 },
            new MediaItem { Id = "2", FileName = "c1.jpg", DirectoryName = "pr0gramm/cats", RelativeDirectoryPath = "pr0gramm/cats", DateTakenUtc = dt.AddMinutes(1), SizeBytes = 100 },
            new MediaItem { Id = "3", FileName = "root.jpg", DirectoryName = "pr0gramm", RelativeDirectoryPath = "pr0gramm", DateTakenUtc = dt.AddMinutes(2), SizeBytes = 100 },
            new MediaItem { Id = "4", FileName = "cam.jpg", DirectoryName = "Camera", RelativeDirectoryPath = "Camera", DateTakenUtc = dt.AddMinutes(3), SizeBytes = 100 }
        };

        var settings = new AppSettings
        {
            FlattenedParentFolders = ["pr0gramm"]
        };

        var folders = _sut.BuildCatalog(locals, [], settings);
        Assert.Equal(3, folders.Count);
        Assert.DoesNotContain(folders, f => f.Name.Equals("pr0gramm", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(folders, f => f.Name == "memes" && f.FullPath == "pr0gramm/memes");
        Assert.Contains(folders, f => f.Name == "cats" && f.FullPath == "pr0gramm/cats");
        Assert.Contains(folders, f => f.Name == "Camera" && f.FullPath == "Camera");

        var parents = _sut.GetAllParentFoldersWithSubfolders(locals, []);
        Assert.Equal(["pr0gramm"], parents);
    }

    [Fact]
    public void BuildCatalog_FiltersByFavoritesAndMediaType()
    {
        var dt = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var locals = new[]
        {
            MakeLocal("Camera", "fav_img.jpg", dt, type: MediaType.Image),
            MakeLocal("Camera", "norm_img.jpg", dt.AddMinutes(1), type: MediaType.Image),
            MakeLocal("Camera", "fav_vid.mp4", dt.AddMinutes(2), type: MediaType.Video),
            MakeLocal("Camera", "norm_vid.mp4", dt.AddMinutes(3), type: MediaType.Video)
        };
        var settings = new AppSettings
        {
            FavoriteKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                MediaFileHelper.BuildMediaKey("Camera", "fav_img.jpg"),
                MediaFileHelper.BuildMediaKey("Camera", "fav_vid.mp4")
            }
        };

        var favFolders = _sut.BuildCatalog(locals, [], settings, favoritesOnly: true);
        var favCam = Assert.Single(favFolders);
        Assert.Equal(2, favCam.TotalCount);
        Assert.All(favCam.Items, i => Assert.True(i.IsFavorite));

        var favImages = _sut.BuildCatalog(locals, [], settings, favoritesOnly: true, mediaTypeFilter: MediaType.Image);
        var favImgItem = Assert.Single(Assert.Single(favImages).Items);
        Assert.Equal("fav_img.jpg", favImgItem.FileName);

        var videosOnly = _sut.BuildCatalog(locals, [], settings, mediaTypeFilter: MediaType.Video);
        var vidItems = Assert.Single(videosOnly).Items;
        Assert.Equal(2, vidItems.Count);
        Assert.All(vidItems, i => Assert.True(i.IsVideo));
    }

    [Fact]
    public void BuildCatalog_NestedPrivateSubfolderStaysHiddenInPublicMode()
    {
        var dt = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var locals = new[]
        {
            new MediaItem { Id = "1", FileName = "pub.jpg", DirectoryName = "pr0gramm/memes", RelativeDirectoryPath = "pr0gramm/memes", DateTakenUtc = dt, SizeBytes = 100 },
            new MediaItem { Id = "2", FileName = "sec.jpg", DirectoryName = "pr0gramm/secret/2026", RelativeDirectoryPath = "pr0gramm/secret/2026", DateTakenUtc = dt, SizeBytes = 100 }
        };
        var settings = new AppSettings
        {
            FlattenedParentFolders = ["pr0gramm"],
            PrivateFolders = ["pr0gramm/secret"]
        };

        var normal = _sut.BuildCatalog(locals, [], settings, applyFolderFilters: true, privateModeOnly: false);
        Assert.Single(normal);
        Assert.Equal("memes", normal[0].Name);

        var priv = _sut.BuildCatalog(locals, [], settings, applyFolderFilters: true, privateModeOnly: true);
        Assert.Single(priv);
        Assert.Equal("secret", priv[0].Name);
    }

    [Fact]
    public void BuildCatalog_IncludeOnlySelected_IncludesSubfoldersOfIncludedParent()
    {
        var dt = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var locals = new[]
        {
            new MediaItem { Id = "1", FileName = "m1.jpg", DirectoryName = "pr0gramm/memes", RelativeDirectoryPath = "pr0gramm/memes", DateTakenUtc = dt, SizeBytes = 100 },
            new MediaItem { Id = "2", FileName = "o1.jpg", DirectoryName = "Other", RelativeDirectoryPath = "Other", DateTakenUtc = dt, SizeBytes = 100 }
        };
        var settings = new AppSettings
        {
            FolderFilterMode = FolderFilterMode.IncludeOnlySelected,
            IncludedFolders = ["pr0gramm"]
        };

        var folders = _sut.BuildCatalog(locals, [], settings);
        var single = Assert.Single(folders);
        Assert.Equal("pr0gramm", single.Name);
        Assert.Equal(1, single.TotalCount);
    }

    [Fact]
    public void BuildCatalog_SameFileNameAndSizeInDifferentFolders_DoesNotFalseMerge()
    {
        var dt = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var locals = new[] { MakeLocal("FolderA", "cover.jpg", dt, size: 4096) };
        var remotes = new[] { MakeRemote("FolderB", "cover.jpg", dt, size: 4096) };

        var folders = _sut.BuildCatalog(locals, remotes, new AppSettings());
        Assert.Equal(2, folders.Count);
        Assert.Contains(folders, f => f.Name == "FolderA" && f.Items[0].LocationState == MediaLocationState.LocalOnly);
        Assert.Contains(folders, f => f.Name == "FolderB" && f.Items[0].LocationState == MediaLocationState.RemoteOnly);
    }

    [Fact]
    public void GetItemsUnderPathFromMerged_RespectsPrivateAndHiddenFolders()
    {
        var dt = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var locals = new[]
        {
            MakeLocal("Camera", "pub.jpg", dt),
            MakeLocal("Secret", "priv.jpg", dt),
            MakeLocal(".hidden", "hid.jpg", dt)
        };
        var settings = new AppSettings { PrivateFolders = ["Secret"], ShowHiddenFolders = false };
        var merged = _sut.BuildMergedSnapshot(locals, [], settings);

        var items = _sut.GetItemsUnderPathFromMerged(merged, settings, folderPath: null, includePrivate: false);
        Assert.Single(items);
        Assert.Equal("pub.jpg", items[0].FileName);
    }

    [Fact]
    public void BuildHierarchyLevelFromMerged_RespectsUpdatedShowVideosAndFavorites()
    {
        var dt = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var locals = new[]
        {
            MakeLocal("Camera", "a.jpg", dt, type: MediaType.Image),
            MakeLocal("Camera", "b.mp4", dt, type: MediaType.Video)
        };
        var initial = new AppSettings { ShowVideos = true };
        var merged = _sut.BuildMergedSnapshot(locals, [], initial);

        var updated = new AppSettings
        {
            ShowVideos = false,
            FavoriteKeys = [MediaFileHelper.BuildMediaKey("Camera", "a.jpg")]
        };
        var (folders, _) = _sut.BuildHierarchyLevelFromMerged(merged, updated);
        var cam = Assert.Single(folders);
        var item = Assert.Single(cam.Items);
        Assert.Equal("a.jpg", item.FileName);
        Assert.True(item.IsFavorite);
    }
}
