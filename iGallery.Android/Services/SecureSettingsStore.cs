using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Android.Content;
using Android.Security.Keystore;
using Android.Util;
using iGallery.Core.Models;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;

namespace iGallery.Android.Services;

public sealed class SecureSettingsStore
{
    private const string PrefsName = "igallery_settings_prefs";
    private const string SettingsKey = "app_settings_json";

    // Dedicated schema-stable keys so server settings always survive app updates
    // even if AppSettings JSON schema changes in a future version.
    private const string ServerEnabledKey = "server_v1_enabled";
    private const string ServerProtocolKey = "server_v1_protocol";
    private const string ServerHostKey = "server_v1_host";
    private const string ServerPortKey = "server_v1_port";
    private const string ServerFallbackHostKey = "server_v1_fallback_host";
    private const string ServerFallbackPortKey = "server_v1_fallback_port";
    private const string ServerPreferPrimaryWifiOnlyKey = "server_v1_prefer_primary_wifi_only";
    private const string ServerUsernameKey = "server_v1_username";
    private const string ServerRemoteBasePathKey = "server_v1_remote_base_path";
    private const string ServerAcceptUntrustedKey = "server_v1_accept_untrusted";
    private const string ServerTimeoutKey = "server_v1_timeout";

    private const string EncryptedPwdKey = "server_pwd_enc";
    private const string EncryptedPwdIvKey = "server_pwd_iv";
    private const string EncryptedPwdTagKey = "server_pwd_tag";
    private const string EncryptedPwdSchemeKey = "server_pwd_scheme";
    private const string SchemeKeystore = "ks";
    private const string SchemeAppVault = "app";

    private const string KeystoreAlias = "igallery_server_pwd_key";
    private const string AndroidKeyStore = "AndroidKeyStore";
    private const string Transformation = "AES/GCM/NoPadding";
    private const string VaultKeyFileName = ".igallery_vault.key";
    private const string ServerVaultBackupFileName = ".igallery_server_vault.bin";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private readonly ISharedPreferences _prefs;
    private readonly string _vaultKeyPath;
    private readonly string _serverVaultBackupPath;

    public SecureSettingsStore(Context context)
    {
        var appCtx = context.ApplicationContext!;
        _prefs = appCtx.GetSharedPreferences(PrefsName, FileCreationMode.Private)!;
        var filesDir = appCtx.FilesDir!.AbsolutePath;
        _vaultKeyPath = Path.Combine(filesDir, VaultKeyFileName);
        _serverVaultBackupPath = Path.Combine(filesDir, ServerVaultBackupFileName);
    }

    public AppSettings Load()
    {
        AppSettings settings;
        try
        {
            var json = _prefs.GetString(SettingsKey, null);
            settings = string.IsNullOrWhiteSpace(json)
                ? new AppSettings()
                : JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
        }
        catch
        {
            settings = new AppSettings();
        }

        settings.Server ??= new ServerConfig();
        settings.ExcludedFolders ??= new List<string>();
        settings.IncludedFolders ??= new List<string>();
        settings.AutoBackupFolders ??= new List<string>();
        settings.PrivateFolders ??= new List<string>();
        settings.FlattenedParentFolders ??= new List<string>();
        settings.VideoPlaylists ??= new List<VideoPlaylist>();
        settings.FavoriteKeys = settings.FavoriteKeys is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(settings.FavoriteKeys, StringComparer.OrdinalIgnoreCase);
        settings.RecentSearchQueries ??= new List<string>();

        var hasPrefsServerKeys = _prefs.Contains(ServerHostKey) || _prefs.Contains(ServerEnabledKey);
        if (hasPrefsServerKeys)
        {
            settings.Server.Enabled = _prefs.GetBoolean(ServerEnabledKey, settings.Server.Enabled);
            settings.Server.Protocol = (ServerProtocol)_prefs.GetInt(ServerProtocolKey, (int)settings.Server.Protocol);
            settings.Server.Host = _prefs.GetString(ServerHostKey, settings.Server.Host) ?? string.Empty;
            settings.Server.Port = _prefs.GetInt(ServerPortKey, settings.Server.Port > 0 ? settings.Server.Port : ServerConfig.GetDefaultPort(settings.Server.Protocol));
            settings.Server.FallbackHost = _prefs.GetString(ServerFallbackHostKey, settings.Server.FallbackHost) ?? string.Empty;
            settings.Server.FallbackPort = _prefs.GetInt(ServerFallbackPortKey, settings.Server.FallbackPort);
            settings.Server.PreferPrimaryHostOnWifiOnly = _prefs.GetBoolean(ServerPreferPrimaryWifiOnlyKey, settings.Server.PreferPrimaryHostOnWifiOnly);
            settings.Server.Username = _prefs.GetString(ServerUsernameKey, settings.Server.Username) ?? string.Empty;
            settings.Server.RemoteBasePath = _prefs.GetString(ServerRemoteBasePathKey, settings.Server.RemoteBasePath) ?? "/iGallery";
            settings.Server.AcceptUntrustedCertificates = _prefs.GetBoolean(ServerAcceptUntrustedKey, settings.Server.AcceptUntrustedCertificates);
            settings.Server.TimeoutSeconds = _prefs.GetInt(ServerTimeoutKey, settings.Server.TimeoutSeconds > 0 ? settings.Server.TimeoutSeconds : 20);
        }

        var (decryptedPwd, schemeUsed) = DecryptPasswordWithScheme();
        settings.Server.Password = decryptedPwd;

        // Recover full ServerConfig (including password) from redundant encrypted vault file
        // if SharedPreferences lost host or password after an update/keystore invalidation.
        var vaultBackup = TryReadServerVaultBackup();
        var recoveredFromBackup = false;
        if (vaultBackup is not null)
        {
            if (string.IsNullOrWhiteSpace(settings.Server.Host) && !string.IsNullOrWhiteSpace(vaultBackup.Host))
            {
                settings.Server = vaultBackup.Clone();
                recoveredFromBackup = true;
            }
            else if (string.IsNullOrEmpty(settings.Server.Password) && !string.IsNullOrEmpty(vaultBackup.Password))
            {
                settings.Server.Password = vaultBackup.Password;
                recoveredFromBackup = true;
            }
        }

        // Auto-migrate legacy Keystore-encrypted password or legacy JSON-only server config
        // into the update-resistant AppVault + redundant encrypted backup file.
        var needsMigration = recoveredFromBackup
            || (!hasPrefsServerKeys && !string.IsNullOrWhiteSpace(settings.Server.Host))
            || (schemeUsed == SchemeKeystore && !string.IsNullOrEmpty(settings.Server.Password))
            || (!File.Exists(_serverVaultBackupPath) && !string.IsNullOrWhiteSpace(settings.Server.Host));

        if (needsMigration)
        {
            var editor = _prefs.Edit()!;
            WriteServerKeys(editor, settings.Server);
            if (!string.IsNullOrEmpty(settings.Server.Password))
                SaveAppVaultPassword(editor, settings.Server.Password);
            editor.Commit();
            WriteServerVaultBackup(settings.Server);
        }

        return settings;
    }

    public void Save(AppSettings settings, bool allowClearPassword = false)
    {
        var copy = settings.Clone();
        var plainPassword = copy.Server.Password;

        // Never-wipe guard: unless explicitly saving from SettingsActivity, never erase an
        // existing stored password just because the in-memory copy happens to be empty.
        if (string.IsNullOrEmpty(plainPassword) && !allowClearPassword)
        {
            var (existingPwd, _) = DecryptPasswordWithScheme();
            if (string.IsNullOrEmpty(existingPwd))
                existingPwd = TryReadServerVaultBackup()?.Password ?? string.Empty;
            if (!string.IsNullOrEmpty(existingPwd))
                plainPassword = existingPwd;
        }

        copy.Server.Password = string.Empty;

        var json = JsonSerializer.Serialize(copy, JsonOptions);
        var editor = _prefs.Edit()!;
        editor.PutString(SettingsKey, json);
        WriteServerKeys(editor, copy.Server);

        if (string.IsNullOrEmpty(plainPassword))
        {
            if (allowClearPassword)
            {
                editor.Remove(EncryptedPwdKey);
                editor.Remove(EncryptedPwdIvKey);
                editor.Remove(EncryptedPwdTagKey);
                editor.Remove(EncryptedPwdSchemeKey);
            }
        }
        else
        {
            SaveAppVaultPassword(editor, plainPassword);
        }

        editor.Commit();

        // Persist redundant encrypted backup of full ServerConfig + password atomically.
        var backupCopy = copy.Server.Clone();
        backupCopy.Password = plainPassword ?? string.Empty;
        if (allowClearPassword && string.IsNullOrWhiteSpace(backupCopy.Host) && string.IsNullOrWhiteSpace(backupCopy.Password))
        {
            try
            {
                if (File.Exists(_serverVaultBackupPath))
                    File.Delete(_serverVaultBackupPath);
            }
            catch { }
        }
        else
        {
            WriteServerVaultBackup(backupCopy);
        }
    }

    private static void WriteServerKeys(ISharedPreferencesEditor editor, ServerConfig server)
    {
        editor.PutBoolean(ServerEnabledKey, server.Enabled);
        editor.PutInt(ServerProtocolKey, (int)server.Protocol);
        editor.PutString(ServerHostKey, server.Host ?? string.Empty);
        editor.PutInt(ServerPortKey, server.Port > 0 ? server.Port : ServerConfig.GetDefaultPort(server.Protocol));
        editor.PutString(ServerFallbackHostKey, server.FallbackHost ?? string.Empty);
        editor.PutInt(ServerFallbackPortKey, server.FallbackPort > 0 ? server.FallbackPort : 0);
        editor.PutBoolean(ServerPreferPrimaryWifiOnlyKey, server.PreferPrimaryHostOnWifiOnly);
        editor.PutString(ServerUsernameKey, server.Username ?? string.Empty);
        editor.PutString(ServerRemoteBasePathKey, string.IsNullOrWhiteSpace(server.RemoteBasePath) ? "/iGallery" : server.RemoteBasePath);
        editor.PutBoolean(ServerAcceptUntrustedKey, server.AcceptUntrustedCertificates);
        editor.PutInt(ServerTimeoutKey, server.TimeoutSeconds > 0 ? server.TimeoutSeconds : 20);
    }

    private byte[] GetOrCreateAppVaultKey()
    {
        if (File.Exists(_vaultKeyPath))
        {
            var existing = File.ReadAllBytes(_vaultKeyPath);
            if (existing.Length == 32)
                return existing;
        }

        var key = new byte[32];
        RandomNumberGenerator.Fill(key);
        var tmp = $"{_vaultKeyPath}.{Guid.NewGuid():N}.tmp";
        File.WriteAllBytes(tmp, key);
        File.Move(tmp, _vaultKeyPath, overwrite: true);
        return key;
    }

    private void SaveAppVaultPassword(ISharedPreferencesEditor editor, string password)
    {
        try
        {
            var key = GetOrCreateAppVaultKey();
            var plainBytes = Encoding.UTF8.GetBytes(password);
            var nonce = new byte[12];
            RandomNumberGenerator.Fill(nonce);
            var cipherText = new byte[plainBytes.Length];
            var tag = new byte[16];

            using var aes = new AesGcm(key, 16);
            aes.Encrypt(nonce, plainBytes, cipherText, tag);

            editor.PutString(EncryptedPwdSchemeKey, SchemeAppVault);
            editor.PutString(EncryptedPwdKey, Base64.EncodeToString(cipherText, Base64Flags.NoWrap));
            editor.PutString(EncryptedPwdIvKey, Base64.EncodeToString(nonce, Base64Flags.NoWrap));
            editor.PutString(EncryptedPwdTagKey, Base64.EncodeToString(tag, Base64Flags.NoWrap));
        }
        catch
        {
            // Never wipe previously stored password on transient encryption error.
        }
    }

    private (string Password, string? Scheme) DecryptPasswordWithScheme()
    {
        var encB64 = _prefs.GetString(EncryptedPwdKey, null);
        var ivB64 = _prefs.GetString(EncryptedPwdIvKey, null);
        if (string.IsNullOrEmpty(encB64) || string.IsNullOrEmpty(ivB64))
            return (string.Empty, null);

        var scheme = _prefs.GetString(EncryptedPwdSchemeKey, SchemeKeystore);

        if (scheme == SchemeAppVault)
        {
            try
            {
                var tagB64 = _prefs.GetString(EncryptedPwdTagKey, null);
                if (string.IsNullOrEmpty(tagB64) || !File.Exists(_vaultKeyPath))
                    return (string.Empty, scheme);

                var key = File.ReadAllBytes(_vaultKeyPath);
                if (key.Length != 32)
                    return (string.Empty, scheme);

                var cipherText = Base64.Decode(encB64, Base64Flags.NoWrap)!;
                var nonce = Base64.Decode(ivB64, Base64Flags.NoWrap)!;
                var tag = Base64.Decode(tagB64, Base64Flags.NoWrap)!;
                var plainBytes = new byte[cipherText.Length];

                using var aes = new AesGcm(key, 16);
                aes.Decrypt(nonce, cipherText, tag, plainBytes);
                return (Encoding.UTF8.GetString(plainBytes), SchemeAppVault);
            }
            catch
            {
                return (string.Empty, scheme);
            }
        }

        // Legacy AndroidKeyStore decryption (used solely to migrate to update-resistant AppVault).
        try
        {
            var keyStore = KeyStore.GetInstance(AndroidKeyStore)!;
            keyStore.Load(null);
            if (!keyStore.ContainsAlias(KeystoreAlias))
                return (string.Empty, SchemeKeystore);

            if (keyStore.GetKey(KeystoreAlias, null) is not ISecretKey secretKey)
                return (string.Empty, SchemeKeystore);

            var encBytes = Base64.Decode(encB64, Base64Flags.NoWrap)!;
            var ivBytes = Base64.Decode(ivB64, Base64Flags.NoWrap)!;

            var cipher = Cipher.GetInstance(Transformation)!;
            cipher.Init(Javax.Crypto.CipherMode.DecryptMode, secretKey, new GCMParameterSpec(128, ivBytes));
            var plainBytes = cipher.DoFinal(encBytes)!;
            return (Encoding.UTF8.GetString(plainBytes), SchemeKeystore);
        }
        catch
        {
            return (string.Empty, SchemeKeystore);
        }
    }

    private void WriteServerVaultBackup(ServerConfig server)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(server.Host) && string.IsNullOrWhiteSpace(server.Password))
                return;

            var key = GetOrCreateAppVaultKey();
            var json = JsonSerializer.Serialize(server, JsonOptions);
            var plainBytes = Encoding.UTF8.GetBytes(json);
            var nonce = new byte[12];
            RandomNumberGenerator.Fill(nonce);
            var cipherText = new byte[plainBytes.Length];
            var tag = new byte[16];

            using var aes = new AesGcm(key, 16);
            aes.Encrypt(nonce, plainBytes, cipherText, tag);

            // Binary format: [12-byte nonce][16-byte tag][ciphertext]
            var payload = new byte[12 + 16 + cipherText.Length];
            Buffer.BlockCopy(nonce, 0, payload, 0, 12);
            Buffer.BlockCopy(tag, 0, payload, 12, 16);
            Buffer.BlockCopy(cipherText, 0, payload, 28, cipherText.Length);

            var tmp = $"{_serverVaultBackupPath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllBytes(tmp, payload);
            File.Move(tmp, _serverVaultBackupPath, overwrite: true);
        }
        catch
        {
            // Keep existing backup untouched on transient error.
        }
    }

    private ServerConfig? TryReadServerVaultBackup()
    {
        try
        {
            if (!File.Exists(_serverVaultBackupPath) || !File.Exists(_vaultKeyPath))
                return null;

            var key = File.ReadAllBytes(_vaultKeyPath);
            var payload = File.ReadAllBytes(_serverVaultBackupPath);
            if (key.Length != 32 || payload.Length <= 28)
                return null;

            var nonce = payload.AsSpan(0, 12);
            var tag = payload.AsSpan(12, 16);
            var cipherText = payload.AsSpan(28);
            var plainBytes = new byte[cipherText.Length];

            using var aes = new AesGcm(key, 16);
            aes.Decrypt(nonce, cipherText, tag, plainBytes);
            var json = Encoding.UTF8.GetString(plainBytes);
            return JsonSerializer.Deserialize<ServerConfig>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }
}
