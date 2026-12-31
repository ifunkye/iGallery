namespace iGallery.Core.Models;

public sealed class ServerConfig
{
    public bool Enabled { get; set; }
    public ServerProtocol Protocol { get; set; } = ServerProtocol.Sftp;
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 22;
    public string FallbackHost { get; set; } = string.Empty;
    public int FallbackPort { get; set; }
    public bool PreferPrimaryHostOnWifiOnly { get; set; } = true;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string RemoteBasePath { get; set; } = "/iGallery";
    public bool AcceptUntrustedCertificates { get; set; }
    public int TimeoutSeconds { get; set; } = 20;

    public bool HasFallbackHost => !string.IsNullOrWhiteSpace(FallbackHost);

    public int EffectiveFallbackPort => FallbackPort is > 0 and <= 65535 ? FallbackPort : Port;

    public bool IsConfigured =>
        Enabled &&
        (!string.IsNullOrWhiteSpace(Host) || !string.IsNullOrWhiteSpace(FallbackHost)) &&
        Port is > 0 and <= 65535 &&
        !string.IsNullOrWhiteSpace(Username);

    public IReadOnlyList<(string Host, int Port, bool IsFallback)> GetConnectionEndpoints(bool isWifiConnected)
    {
        var endpoints = new List<(string Host, int Port, bool IsFallback)>(2);
        var allowPrimary = !PreferPrimaryHostOnWifiOnly || isWifiConnected;

        if (allowPrimary && !string.IsNullOrWhiteSpace(Host))
            endpoints.Add((Host.Trim(), Port, false));

        if (HasFallbackHost)
            endpoints.Add((FallbackHost.Trim(), EffectiveFallbackPort, true));

        return endpoints;
    }

    public static int GetDefaultPort(ServerProtocol protocol) => protocol switch
    {
        ServerProtocol.Sftp => 22,
        ServerProtocol.Ftp => 21,
        ServerProtocol.FtpsExplicit => 21,
        ServerProtocol.FtpsImplicit => 990,
        _ => 22
    };

    public static string GetDisplayName(ServerProtocol protocol) => protocol switch
    {
        ServerProtocol.Sftp => "SFTP (SSH)",
        ServerProtocol.Ftp => "FTP (Unverschlüsselt)",
        ServerProtocol.FtpsExplicit => "FTPS (SSL/TLS Explizit)",
        ServerProtocol.FtpsImplicit => "FTPS (SSL/TLS Implizit)",
        _ => protocol.ToString()
    };

    public ServerConfig Clone() => new()
    {
        Enabled = Enabled,
        Protocol = Protocol,
        Host = Host,
        Port = Port,
        FallbackHost = FallbackHost,
        FallbackPort = FallbackPort,
        PreferPrimaryHostOnWifiOnly = PreferPrimaryHostOnWifiOnly,
        Username = Username,
        Password = Password,
        RemoteBasePath = RemoteBasePath,
        AcceptUntrustedCertificates = AcceptUntrustedCertificates,
        TimeoutSeconds = TimeoutSeconds
    };
}
