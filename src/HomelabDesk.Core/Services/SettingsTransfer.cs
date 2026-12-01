using System.Text.Json;
using System.Text.Json.Serialization;
using ProxmoxDesk.Services.Homelab;

namespace ProxmoxDesk.Services;

/// <summary>
/// Moves Proxmox logins and homelab tiles from one device to another (Windows app → phone).
/// Saved secrets are encrypted per device (DPAPI, Android keystore), so the export file carries them
/// in plain text and the importing device encrypts them again with its own key.
/// </summary>
public static class SettingsTransfer
{
    public const string Format = "homelab-desk-transfer";
    public const string SuggestedFileName = "homelab-desk-settings.json";

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    private sealed class TransferFile
    {
        public string Format { get; set; } = "";
        public int Version { get; set; } = 1;
        public DateTime Exported { get; set; }
        public List<ConnectionProfile> Profiles { get; set; } = new();
        public List<ServiceConfig> Services { get; set; } = new();
        public List<TileConfig>? OverviewTiles { get; set; }
    }

    /// <summary>JSON with every connection and service, secrets in plain text.</summary>
    public static string Export(AppSettings s)
    {
        var file = new TransferFile
        {
            Format = Format,
            Exported = DateTime.UtcNow,
            OverviewTiles = s.OverviewTiles,
            Profiles = s.Profiles.Select(p =>
            {
                var c = Clone(p);
                c.ProtectedSecret = ProfileStore.Unprotect(p.ProtectedSecret);
                return c;
            }).ToList(),
            Services = s.Services.Select(x =>
            {
                var c = Clone(x);
                c.ProtectedSecret = ProfileStore.Unprotect(x.ProtectedSecret);
                c.ProtectedDeviceId = ProfileStore.Unprotect(x.ProtectedDeviceId);
                return c;
            }).ToList(),
        };
        return JsonSerializer.Serialize(file, Options);
    }

    public sealed record Result(int Profiles, List<ServiceConfig> Services);

    /// <summary>Reads an export and merges its connections into <paramref name="target"/> (same name = replaced).
    /// Returns the services, re-encrypted for this device, for the caller to add (same Id = replace).</summary>
    public static Result Import(string json, AppSettings target)
    {
        TransferFile? file;
        try { file = JsonSerializer.Deserialize<TransferFile>(json, Options); }
        catch (JsonException ex) { throw new InvalidDataException("That isn't a Homelab Desk settings file: " + ex.Message); }
        if (file is null || file.Format != Format)
            throw new InvalidDataException("That isn't a Homelab Desk settings file. In the Windows app use 'Export for phone…' to make one.");

        foreach (var p in file.Profiles)
        {
            p.ProtectedSecret = ProfileStore.Protect(p.ProtectedSecret);
            var i = target.Profiles.FindIndex(x => x.DisplayName == p.DisplayName);
            if (i >= 0) target.Profiles[i] = p; else target.Profiles.Add(p);
        }
        if (target.LastProfile is null && file.Profiles.Count > 0) target.LastProfile = file.Profiles[0].DisplayName;
        foreach (var c in file.Services)
        {
            c.ProtectedSecret = ProfileStore.Protect(c.ProtectedSecret);
            c.ProtectedDeviceId = ProfileStore.Protect(c.ProtectedDeviceId);
        }
        target.OverviewTiles ??= file.OverviewTiles;
        return new Result(file.Profiles.Count, file.Services);
    }

    /// <summary>For the login screen (no homelab view yet): merges the services straight into the settings.</summary>
    public static void MergeServices(AppSettings target, IEnumerable<ServiceConfig> services)
    {
        foreach (var c in services)
        {
            var i = target.Services.FindIndex(x => x.Id == c.Id);
            if (i >= 0) target.Services[i] = c; else target.Services.Add(c);
        }
    }

    private static T Clone<T>(T o) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(o, Options), Options)!;
}
