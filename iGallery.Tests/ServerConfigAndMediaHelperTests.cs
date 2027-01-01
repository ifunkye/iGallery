using iGallery.Core.Models;
using iGallery.Core.Services;
using Xunit;

namespace iGallery.Tests;

public class ServerConfigAndMediaHelperTests
{
    [Theory]
    [InlineData(ServerProtocol.Sftp, 22)]
    [InlineData(ServerProtocol.Ftp, 21)]
    [InlineData(ServerProtocol.FtpsExplicit, 21)]
    [InlineData(ServerProtocol.FtpsImplicit, 990)]
    public void GetDefaultPort_ReturnsExpectedPort(ServerProtocol protocol, int expected)
    {
        Assert.Equal(expected, ServerConfig.GetDefaultPort(protocol));
    }

    [Theory]
    [InlineData("IMG_001.JPG", true, MediaType.Image)]
    [InlineData("photo.webp", true, MediaType.Image)]
    [InlineData("clip.mp4", true, MediaType.Video)]
    [InlineData("movie.MOV", true, MediaType.Video)]
    [InlineData("notes.txt", false, MediaType.Image)]
    public void TryGetMediaType_ClassifiesExtensionsCorrectly(string fileName, bool expectedOk, MediaType expectedType)
    {
        var ok = MediaFileHelper.TryGetMediaType(fileName, out var type);
        Assert.Equal(expectedOk, ok);
        Assert.Equal(expectedType, type);
    }

    [Theory]
    [InlineData("iGallery", "/iGallery")]
    [InlineData("/backup/photos/", "/backup/photos")]
    [InlineData("\\nas\\pics\\", "/nas/pics")]
    [InlineData("", "/")]
    public void NormalizeRemoteBasePath_NormalizesSlashes(string input, string expected)
    {
        Assert.Equal(expected, MediaFileHelper.NormalizeRemoteBasePath(input));
    }

    [Fact]
    public void CombineRemotePath_JoinsSegmentsCleanly()
    {
        Assert.Equal("/iGallery/Camera/IMG_1.jpg", MediaFileHelper.CombineRemotePath("/iGallery/", "Camera", "IMG_1.jpg"));
    }

    [Theory]
    [InlineData("/", "/")]
    [InlineData("", "/")]
    [InlineData("/photos", "/")]
    [InlineData("/backup/photos", "/backup")]
    [InlineData("/backup/photos/", "/backup")]
    [InlineData("/a/b/c", "/a/b")]
    public void GetParentRemotePath_ReturnsExpectedParent(string input, string expected)
    {
        Assert.Equal(expected, MediaFileHelper.GetParentRemotePath(input));
    }

    [Fact]
    public void LegacyAppSettingsJson_PreservesCustomServerSettingsAcrossSchemaUpdates()
    {
        const string legacyJson = """
        {
          "FolderViewMode": 0,
          "SourceFilter": 0,
          "Server": {
            "Enabled": true,
            "Protocol": 2,
            "Host": "192.0.2.10",
            "Port": 40385,
            "Username": "iGallery",
            "Password": "",
            "RemoteBasePath": "/FEDORA/iGallery",
            "AcceptUntrustedCertificates": true,
            "TimeoutSeconds": 20
          }
        }
        """;

        var opts = new System.Text.Json.JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        var loaded = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(legacyJson, opts);

        Assert.NotNull(loaded);
        Assert.True(loaded!.Server.Enabled);
        Assert.Equal(ServerProtocol.FtpsExplicit, loaded.Server.Protocol);
        Assert.Equal("192.0.2.10", loaded.Server.Host);
        Assert.Equal(40385, loaded.Server.Port);
        Assert.Equal("iGallery", loaded.Server.Username);
        Assert.Equal("/FEDORA/iGallery", loaded.Server.RemoteBasePath);
        Assert.True(loaded.Server.AcceptUntrustedCertificates);
        Assert.True(loaded.Server.PreferPrimaryHostOnWifiOnly);
        Assert.Equal(5, loaded.SlideshowIntervalSeconds);
        Assert.Empty(loaded.PrivateFolders);
        Assert.Empty(loaded.VideoPlaylists);
    }

    [Fact]
    public void FormatDuration_FormatsShortAndLongDurations()
    {
        Assert.Equal("0:05", MediaFileHelper.FormatDuration(5000));
        Assert.Equal("2:15", MediaFileHelper.FormatDuration(135000));
        Assert.Equal("1:01:05", MediaFileHelper.FormatDuration(3665000));
    }

    [Theory]
    [InlineData("Pictures/pr0gramm/memes/", "memes", "pr0gramm/memes")]
    [InlineData("DCIM/Camera/", "Camera", "Camera")]
    [InlineData("Movies/Clips/2026", "2026", "Clips/2026")]
    [InlineData("Pictures/pr0gramm", "pr0gramm", "pr0gramm")]
    [InlineData("Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Images/", "WhatsApp Images", "WhatsApp Images")]
    [InlineData("Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Video/", "WhatsApp Video", "WhatsApp Video")]
    [InlineData("Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Animated Gifs/", "WhatsApp Animated Gifs", "WhatsApp Animated Gifs")]
    [InlineData("Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Images/Sent/", "Sent", "WhatsApp Images/Sent")]
    public void NormalizeHierarchicalPath_StripsRootPrefixAndKeepsSubfolders(string rel, string bucket, string expected)
    {
        Assert.Equal(expected, MediaFileHelper.NormalizeHierarchicalPath(rel, bucket));
    }

    [Fact]
    public void ServerConfig_FallbackHostAndPortBehaveCorrectly()
    {
        var cfg = new ServerConfig
        {
            Enabled = true,
            Protocol = ServerProtocol.Sftp,
            Host = "primary.example.com",
            Port = 2222,
            FallbackHost = "fallback.example.com",
            FallbackPort = 0,
            Username = "user"
        };

        Assert.True(cfg.HasFallbackHost);
        Assert.True(cfg.PreferPrimaryHostOnWifiOnly);
        Assert.Equal(2222, cfg.EffectiveFallbackPort);

        cfg.FallbackPort = 22022;
        cfg.PreferPrimaryHostOnWifiOnly = false;
        var clone = cfg.Clone();
        Assert.Equal("fallback.example.com", clone.FallbackHost);
        Assert.Equal(22022, clone.EffectiveFallbackPort);
        Assert.False(clone.PreferPrimaryHostOnWifiOnly);
    }

    [Fact]
    public void ServerConfig_GetConnectionEndpoints_RespectsWifiPreference()
    {
        var cfg = new ServerConfig
        {
            Enabled = true,
            Protocol = ServerProtocol.Sftp,
            Host = "primary.local",
            Port = 22,
            FallbackHost = "fallback.example.com",
            FallbackPort = 2222,
            Username = "user",
            PreferPrimaryHostOnWifiOnly = true
        };

        var wifiOn = cfg.GetConnectionEndpoints(isWifiConnected: true);
        Assert.Equal(2, wifiOn.Count);
        Assert.Equal(("primary.local", 22, false), wifiOn[0]);
        Assert.Equal(("fallback.example.com", 2222, true), wifiOn[1]);

        var wifiOff = cfg.GetConnectionEndpoints(isWifiConnected: false);
        Assert.Single(wifiOff);
        Assert.Equal(("fallback.example.com", 2222, true), wifiOff[0]);

        cfg.PreferPrimaryHostOnWifiOnly = false;
        var toggleOffWifiOff = cfg.GetConnectionEndpoints(isWifiConnected: false);
        Assert.Equal(2, toggleOffWifiOff.Count);
        Assert.Equal(("primary.local", 22, false), toggleOffWifiOff[0]);
        Assert.Equal(("fallback.example.com", 2222, true), toggleOffWifiOff[1]);

        var toggleOffWifiOn = cfg.GetConnectionEndpoints(isWifiConnected: true);
        Assert.Equal(2, toggleOffWifiOn.Count);
        Assert.Equal(("primary.local", 22, false), toggleOffWifiOn[0]);
        Assert.Equal(("fallback.example.com", 2222, true), toggleOffWifiOn[1]);

        var noFallback = new ServerConfig
        {
            Enabled = true,
            Protocol = ServerProtocol.Sftp,
            Host = "primary.local",
            Port = 22,
            Username = "user",
            PreferPrimaryHostOnWifiOnly = true
        };
        Assert.Empty(noFallback.GetConnectionEndpoints(isWifiConnected: false));
    }

    [Fact]
    public void ServerConfig_IsConfigured_SupportsFallbackOnlyAndDeduplicatesEndpoints()
    {
        var fallbackOnly = new ServerConfig
        {
            Enabled = true,
            Protocol = ServerProtocol.Sftp,
            Host = "",
            Port = 0,
            FallbackHost = "wan.example.com",
            FallbackPort = 2222,
            Username = "user"
        };
        Assert.True(fallbackOnly.IsConfigured);

        var dup = new ServerConfig
        {
            Enabled = true,
            Host = "nas.local",
            Port = 22,
            FallbackHost = "NAS.LOCAL",
            FallbackPort = 22,
            Username = "user",
            PreferPrimaryHostOnWifiOnly = false
        };
        Assert.Single(dup.GetConnectionEndpoints(isWifiConnected: true));
    }

    [Fact]
    public void MediaFileHelper_SanitizesPathTraversalSegments()
    {
        Assert.Equal("/iGallery/etc/passwd", MediaFileHelper.CombineRemotePath("/iGallery", "..", "etc", "passwd"));
        Assert.Equal("/backup/photos", MediaFileHelper.NormalizeRemoteBasePath("//backup//../photos/"));
        Assert.Equal("Pictures/Sub/", MediaFileHelper.CombineLocalRelativePath("Pictures/../", "../../Sub"));
    }

    [Fact]
    public void AppSettings_FavoriteKeys_RemainsCaseInsensitiveAfterJsonRoundTrip()
    {
        const string json = """{ "FavoriteKeys": ["Camera/IMG_1.jpg"] }""";
        var loaded = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(json);
        Assert.NotNull(loaded);
        Assert.Contains("camera/img_1.JPG", loaded!.FavoriteKeys);
    }
}
