using iGallery.Core.Models;

namespace iGallery.Core.Services;

public static class RemoteStorageClientFactory
{
    public static Func<bool>? IsWifiConnectedProvider { get; set; }

    public static IRemoteStorageClient Create(ServerConfig config, Func<bool>? isWifiConnectedProvider = null)
    {
        if (string.IsNullOrWhiteSpace(config.Host) && string.IsNullOrWhiteSpace(config.FallbackHost))
            throw new InvalidOperationException("Es wurde kein Server-Host konfiguriert.");

        var wifiProvider = isWifiConnectedProvider ?? IsWifiConnectedProvider;

        return config.Protocol switch
        {
            ServerProtocol.Sftp => new SftpStorageClient(config, wifiProvider),
            ServerProtocol.Ftp or ServerProtocol.FtpsExplicit or ServerProtocol.FtpsImplicit => new FtpStorageClient(config, wifiProvider),
            _ => throw new NotSupportedException($"Nicht unterstütztes Protokoll: {config.Protocol}")
        };
    }
}
