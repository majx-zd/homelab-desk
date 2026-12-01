using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ProxmoxDesk.Services;

public enum AuthMode { Password, ApiToken }

public sealed class ConnectionProfile
{
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 8006;
    public AuthMode AuthMode { get; set; } = AuthMode.Password;
    public string Username { get; set; } = "root";
    public string Realm { get; set; } = "pam";
    /// <summary>Full token id, e.g. root@pam!desk</summary>
    public string TokenId { get; set; } = "";
    /// <summary>SHA-256 fingerprint of a self-signed certificate the user chose to trust.</summary>
    public string? TrustedFingerprint { get; set; }
    public bool RememberSecret { get; set; }
    /// <summary>Password or token secret. Protected with DPAPI on Windows, the Android keystore on Android, base64 elsewhere.</summary>
    public string? ProtectedSecret { get; set; }

    /// <summary>Homelab Proxmox tile with 'Allow self-signed certificate': accept any certificate (not saved).</summary>
    [JsonIgnore] public bool AcceptAnyCertificate { get; set; }
    [JsonIgnore] public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Host : Name;
    public override string ToString() => DisplayName;
}

public sealed class AppSettings
{
    public List<ConnectionProfile> Profiles { get; set; } = new();
    public string? LastProfile { get; set; }
    public int RefreshSeconds { get; set; } = 3;
    /// <summary>Overview tile layout, in display order. Null = defaults.</summary>
    public List<TileConfig>? OverviewTiles { get; set; }
    /// <summary>Other homelab services shown on the Homelab tab.</summary>
    public List<Homelab.ServiceConfig> Services { get; set; } = new();
    /// <summary>Overview tiles can't be dragged while locked.</summary>
    public bool TilesLocked { get; set; }
    /// <summary>VM console resolution choice (index into MainViewModel.ResolutionChoices) and view mode (0 fit, 1 stretch, 2 actual size).</summary>
    public int ConsoleResolution { get; set; }
    public int ConsoleView { get; set; }
}

public sealed class TileConfig
{
    public string Id { get; set; } = "";
    public bool Visible { get; set; } = true;
    public bool Wide { get; set; }
}

/// <summary>Persists connection profiles to %APPDATA%/HomelabDesk/settings.json (or ~/.config on Linux/macOS).
/// Settings from the old ProxmoxDesk folder are copied over on first start.</summary>
public static class ProfileStore
{
    // SpecialFolderOption.Create: on Linux/Android the folder may not exist yet, and without it GetFolderPath returns "".
    private static string AppData => Platform.DataDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create);
    private static string Dir => Path.Combine(AppData, "HomelabDesk");
    private static string OldFilePath => Path.Combine(AppData, "ProxmoxDesk", "settings.json");
    private static string FilePath => Path.Combine(Dir, "settings.json");
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath) && File.Exists(OldFilePath))
            {
                Directory.CreateDirectory(Dir);
                File.Copy(OldFilePath, FilePath);   // renamed from Proxmox Desk: keep servers, tiles and saved passwords
            }
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Options) ?? new AppSettings();
        }
        catch { /* corrupt settings: start fresh */ }
        return new AppSettings();
    }

    public static void Save(AppSettings settings)
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(settings, Options));
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
        }
    }

    public static string? Protect(string? secret)
    {
        if (string.IsNullOrEmpty(secret)) return null;
        var bytes = Encoding.UTF8.GetBytes(secret);
        if (Platform.ProtectBytes is { } protect)
            bytes = protect(bytes);
        else if (OperatingSystem.IsWindows())
            bytes = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(bytes);
    }

    public static string? Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return null;
        try
        {
            var bytes = Convert.FromBase64String(stored);
            if (Platform.UnprotectBytes is { } unprotect)
                bytes = unprotect(bytes);
            else if (OperatingSystem.IsWindows())
                bytes = ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch { return null; }
    }
}
