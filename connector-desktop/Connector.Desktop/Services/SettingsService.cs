using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Connector.Desktop.Models;

namespace Connector.Desktop.Services;

public sealed class SettingsService
{
    private readonly string _settingsPath;
    private readonly string? _legacySettingsPath;

    public SettingsService()
    {
        var root = UnifiedUserStatePaths.Structura;
        Directory.CreateDirectory(root);
        _settingsPath = Path.Combine(root, "settings.json");
        _legacySettingsPath = null; // New connector never imports an older application.
    }

    // Explicit paths keep fixtures isolated and allow a read-only legacy import test.
    public SettingsService(string settingsPath, string? legacySettingsPath = null)
    {
        if (string.IsNullOrWhiteSpace(settingsPath)) throw new ArgumentException("Нужен путь настроек.", nameof(settingsPath));
        _settingsPath = settingsPath;
        _legacySettingsPath = legacySettingsPath;
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath) ?? throw new ArgumentException("Нужна папка настроек.", nameof(settingsPath)));
    }

    public AppSettings Load()
    {
        RecoveredSettingsPath = null;
        if (!File.Exists(_settingsPath))
        {
            var imported = TryImportLegacyPreferences();
            if (imported is not null) return Normalize(imported);
            return new AppSettings
            {
                DeviceId = "pc-" + Environment.MachineName.ToLowerInvariant()
            };
        }

        var raw = File.ReadAllText(_settingsPath, Encoding.UTF8);
        try
        {
            var settings = JsonSerializer.Deserialize<AppSettings>(raw);
            if (settings is not null) return Normalize(settings);
        }
        catch (JsonException)
        {
            // Keep the original bytes for recovery and let startup continue with defaults.
        }

        var recoveredPath = _settingsPath + "." + Guid.NewGuid().ToString("N") + ".invalid";
        File.Move(_settingsPath, recoveredPath);
        RecoveredSettingsPath = recoveredPath;
        return Normalize(new AppSettings());
    }

    private static AppSettings Normalize(AppSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.DeviceId))
        {
            settings.DeviceId = "pc-" + Environment.MachineName.ToLowerInvariant();
        }

        if (settings.HeartbeatSeconds < 10)
        {
            settings.HeartbeatSeconds = 60;
        }

        if (string.IsNullOrWhiteSpace(settings.ServerUrl))
        {
            settings.ServerUrl = "https://server.structura-most.ru";
        }

        if (string.IsNullOrWhiteSpace(settings.SmbSharePath))
        {
            settings.SmbSharePath = @"\\62.113.36.107\BIM_Models";
        }

        if (string.IsNullOrWhiteSpace(settings.TeklaStandardManifestUrl))
        {
            settings.TeklaStandardManifestUrl = "https://server.structura-most.ru/updates/tekla/firm/latest.json";
        }

        if (string.IsNullOrWhiteSpace(settings.TeklaStandardLocalPath))
        {
            settings.TeklaStandardLocalPath = @"C:\Company\TeklaFirm";
        }

        if (string.IsNullOrWhiteSpace(settings.TeklaPublishSourcePath) ||
            string.Equals(settings.TeklaPublishSourcePath, @"\\62.113.36.107\BIM_Models\Tekla\XS_FIRM", StringComparison.OrdinalIgnoreCase))
        {
            settings.TeklaPublishSourcePath = @"\\62.113.36.107\BIM_Models\Tekla\02_ПАПКА ФИРМЫ\01_XS_FIRM";
        }

        if (string.IsNullOrWhiteSpace(settings.TeklaExtensionsManifestUrl))
        {
            settings.TeklaExtensionsManifestUrl = "https://server.structura-most.ru/updates/tekla/extensions/latest.json";
        }

        if (string.IsNullOrWhiteSpace(settings.TeklaExtensionsLocalPath))
        {
            settings.TeklaExtensionsLocalPath = @"C:\TeklaStructures\2025.0\Environments\common\Extensions";
        }

        if (string.IsNullOrWhiteSpace(settings.TeklaExtensionsPublishSourcePath) ||
            string.Equals(settings.TeklaExtensionsPublishSourcePath, @"\\62.113.36.107\BIM_Models\Tekla\Extension", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(settings.TeklaExtensionsPublishSourcePath, @"\\62.113.36.107\BIM_Models\Tekla\Extensions", StringComparison.OrdinalIgnoreCase))
        {
            settings.TeklaExtensionsPublishSourcePath = @"\\62.113.36.107\BIM_Models\Tekla\02_ПАПКА ФИРМЫ\07_Extensions";
        }

        if (string.IsNullOrWhiteSpace(settings.TeklaLibrariesManifestUrl))
        {
            settings.TeklaLibrariesManifestUrl = "https://server.structura-most.ru/updates/tekla/libraries/latest.json";
        }

        if (string.IsNullOrWhiteSpace(settings.TeklaLibrariesLocalPath))
        {
            settings.TeklaLibrariesLocalPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Grasshopper",
                "Libraries");
        }

        if (string.IsNullOrWhiteSpace(settings.TeklaLibrariesPublishSourcePath))
        {
            settings.TeklaLibrariesPublishSourcePath = @"\\62.113.36.107\BIM_Models\Tekla\02_ПАПКА ФИРМЫ\02_Grasshopper\Libraries\8";
        }

        if (string.IsNullOrWhiteSpace(settings.StructuraSpeckleUrl))
        {
            settings.StructuraSpeckleUrl = "https://speckle.structura-most.ru";
        }

        if (string.IsNullOrWhiteSpace(settings.StructuraNextcloudUrl))
        {
            settings.StructuraNextcloudUrl = "https://cloud.structura-most.ru";
        }

        return settings;
    }

    private AppSettings? TryImportLegacyPreferences()
    {
        if (_legacySettingsPath is null || !File.Exists(_legacySettingsPath)) return null;
        try
        {
            using var input = new FileStream(_legacySettingsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (input.Length is <= 0 or > 1024 * 1024) return null;
            var settings = JsonSerializer.Deserialize<AppSettings>(input);
            if (settings is null) return null;
            // Preserve paths/preferences, but never create a second legacy token session or tunnel owner.
            settings.TokenCipherBase64 = "";
            settings.SmbLogin = "";
            settings.SmbPasswordCipherBase64 = "";
            settings.VpnEnabled = false;
            settings.VpnConfigCipherBase64 = "";
            settings.VpnTunnelName = "";
            settings.VpnAddress = "";
            settings.VpnSmbUnc = "";
            settings.VpnServerIp = "";
            settings.VpnConfigReceivedUtc = null;
            settings.IsSystemAdmin = false;
            settings.IsFirmAdmin = false;
            settings.IssuedTo = "";
            return settings;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null; // A concurrently-written legacy file stays untouched.
        }
    }

    public void Save(AppSettings settings)
    {
        var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
        var temporary = _settingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var content = Encoding.UTF8.GetBytes(json);
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, _settingsPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public static string EncryptToken(string token)
    {
        var data = Encoding.UTF8.GetBytes(token);
        var encrypted = ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(encrypted);
    }

    public static string DecryptToken(string cipherBase64)
    {
        if (string.IsNullOrWhiteSpace(cipherBase64))
        {
            return string.Empty;
        }

        var encrypted = Convert.FromBase64String(cipherBase64);
        var plain = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
        return Encoding.UTF8.GetString(plain);
    }

    public static bool TryDecryptToken(string cipherBase64, out string value)
    {
        try
        {
            value = DecryptToken(cipherBase64);
            return true;
        }
        catch (Exception error) when (error is FormatException or CryptographicException)
        {
            value = string.Empty;
            return false;
        }
    }

    public string SettingsPath => _settingsPath;
    public string? RecoveredSettingsPath { get; private set; }
}
