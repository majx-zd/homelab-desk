using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia.Media;
using ProxmoxDesk.ViewModels;

namespace ProxmoxDesk.Services.Hardware;

/// <summary>CrystalDiskInfo-style verdict for one drive.</summary>
public enum DriveStatus { Unknown, Good, Caution, Bad }

/// <summary>One SMART attribute (ATA) as smartctl reports it.</summary>
public sealed record SmartAttribute(int Id, string Name, int? Value, int? Worst, int? Threshold, long Raw, string RawText, string Fail);

public sealed record DriveWarning(DriveStatus Severity, string Text, string? ShortOverride = null)
{
    /// <summary>A few words for a tile row: "8 pending sectors", "SMART overall health test FAILED".</summary>
    public string Short
    {
        get
        {
            if (ShortOverride is not null) return ShortOverride;
            var t = Text;
            var p = t.IndexOf(" (", StringComparison.Ordinal); if (p > 0) t = t[..p];
            var c = t.IndexOf(": ", StringComparison.Ordinal); if (c > 12) t = t[..c];
            var dot = t.IndexOf(". ", StringComparison.Ordinal); if (dot > 0) t = t[..dot];
            return t;
        }
    }
}

/// <summary>
/// Health of one physical drive: SMART verdict, power-on hours, temperature, wear and the problems behind the status.
/// Filled from Proxmox (smartctl), Synology DSM or Windows storage counters, then judged by <see cref="Evaluate"/>.
/// </summary>
public sealed class DriveReport
{
    public string Name { get; set; } = "";
    public string Model { get; set; } = "";
    public string Serial { get; set; } = "";
    public long Size { get; set; }
    /// <summary>HDD, SSD or NVMe (empty when unknown).</summary>
    public string Kind { get; set; } = "";
    /// <summary>The drive's own SMART self-assessment: PASSED, OK, FAILED … (null when not read).</summary>
    public string? SmartHealth { get; set; }
    public long? PowerOnHours { get; set; }
    public long? PowerCycles { get; set; }
    public double? Temperature { get; set; }
    /// <summary>SSD/NVMe life left in percent.</summary>
    public int? LifeLeft { get; set; }
    public List<SmartAttribute> Attributes { get; } = new();
    public List<DriveWarning> Warnings { get; } = new();
    /// <summary>Informational lines (e.g. unsafe shutdowns), never change the status.</summary>
    public List<string> Notes { get; } = new();
    public DriveStatus Status { get; private set; } = DriveStatus.Unknown;
    /// <summary>Set when no SMART data could be read (the status then rests on the list's health field only).</summary>
    public string? Error { get; set; }

    public bool IsSsd => Kind is "SSD" or "NVMe";

    public string StatusText => Status switch
    {
        DriveStatus.Good => "Good",
        DriveStatus.Caution => "Caution",
        DriveStatus.Bad => "Bad – replace",
        _ => "Unknown",
    };

    // Immutable brushes: reports are built on background threads, and mutable brushes may only be created on the UI thread.
    private static readonly IBrush GoodBrush = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.FromRgb(0x4C, 0xAF, 0x50));
    private static readonly IBrush CautionBrush = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.FromRgb(0xE0, 0xA8, 0x2E));
    private static readonly IBrush BadBrush = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.FromRgb(0xE0, 0x4F, 0x4F));
    private static readonly IBrush UnknownBrush = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.FromRgb(0x8A, 0x93, 0xA0));

    public static IBrush BrushFor(DriveStatus s) => s switch
    {
        DriveStatus.Good => GoodBrush,
        DriveStatus.Caution => CautionBrush,
        DriveStatus.Bad => BadBrush,
        _ => UnknownBrush,
    };

    public IBrush StatusBrush => BrushFor(Status);

    public string Title => $"{Name}  {Model}".Trim() + (Size > 0 || Kind.Length > 0 ? $"  ({(Size > 0 ? Format.Bytes(Size) : "")}{(Kind.Length > 0 ? " " + Kind : "")})".Replace("( ", "(") : "");

    public static string Hours(long h) => h >= 24 * 365
        ? $"{h.ToString("#,0", CultureInfo.InvariantCulture)} h ({h / 24.0 / 365:0.0} y)"
        : $"{h.ToString("#,0", CultureInfo.InvariantCulture)} h";

    /// <summary>"12,345 h · 35 °C · 97% life" (the status itself is shown separately as a badge).</summary>
    public string Summary
    {
        get
        {
            var parts = new List<string>();
            if (PowerOnHours is { } h) parts.Add(h.ToString("#,0", CultureInfo.InvariantCulture) + " h");
            if (Temperature is { } t) parts.Add($"{t:0} °C");
            if (LifeLeft is { } l) parts.Add($"{l}% life");
            if (parts.Count == 0) parts.Add(SmartHealth is { Length: > 0 } sh ? $"SMART {sh}" : Error is null ? "no SMART data" : "SMART not readable");
            return string.Join(" · ", parts);
        }
    }

    /// <summary>The worst problem, for one-line summaries.</summary>
    public string? MainWarning => Warnings.OrderByDescending(w => w.Severity).FirstOrDefault()?.Text;
    public string? MainWarningShort => Warnings.OrderByDescending(w => w.Severity).FirstOrDefault()?.Short;
    /// <summary>"sda  WDC WD80EFZZ" without size, for narrow rows.</summary>
    public string ShortTitle => $"{Name}  {Model}".Trim();

    /// <summary>Bar for tile rows: red when bad, amber on caution, else wear used.</summary>
    public double? BarPercent => Status switch
    {
        DriveStatus.Bad => 100,
        DriveStatus.Caution => 80,
        _ => LifeLeft is { } l ? Math.Min(74, 100 - l) : null,
    };

    /// <summary>Everything, CrystalDiskInfo style, for a tooltip or detail view.</summary>
    public string Details
    {
        get
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"{Title}");
            sb.AppendLine($"Health status: {StatusText}" + (SmartHealth is { Length: > 0 } sh ? $"  (SMART self-test: {sh})" : ""));
            if (Serial.Length > 0) sb.AppendLine($"Serial: {Serial}");
            if (PowerOnHours is { } h) sb.AppendLine($"Power-on hours: {Hours(h)}");
            if (PowerCycles is { } pc) sb.AppendLine($"Power-on count: {pc.ToString("#,0", CultureInfo.InvariantCulture)}");
            if (Temperature is { } t) sb.AppendLine($"Temperature: {t:0} °C");
            if (LifeLeft is { } l) sb.AppendLine($"Life left: {l}%");
            foreach (var w in Warnings.OrderByDescending(w => w.Severity)) sb.AppendLine($"{(w.Severity == DriveStatus.Bad ? "✖" : "⚠")} {w.Text}");
            foreach (var n in Notes) sb.AppendLine($"ℹ {n}");
            if (Error is not null) sb.AppendLine($"SMART: {Error}");
            var key = Attributes.Where(a => DriveHealth.KeyIds.Contains(a.Id) || a.Fail is not ("-" or "") || a.Threshold is > 0 && a.Value <= a.Threshold).ToList();
            if (key.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("SMART attributes (ID · current / worst / threshold · raw):");
                foreach (var a in key)
                    sb.AppendLine($"{a.Id:X2}  {a.Name.Replace('_', ' ')}  ·  {N(a.Value)} / {N(a.Worst)} / {N(a.Threshold)}  ·  {a.RawText}");
            }
            return sb.ToString().TrimEnd();
        }
    }

    private static string N(int? v) => v?.ToString() ?? "–";

    public void Warn(DriveStatus severity, string text, string? shortText = null)
    {
        if (Warnings.Any(w => w.Text == text)) return;
        Warnings.Add(new DriveWarning(severity, text, shortText));
    }

    /// <summary>Works out Good / Caution / Bad from everything collected so far (CrystalDiskInfo's rules, plus wear and heat).</summary>
    public DriveReport Evaluate()
    {
        DriveHealth.Judge(this);
        var worst = Warnings.Count == 0 ? DriveStatus.Good : Warnings.Max(w => w.Severity);
        var known = SmartHealth is { Length: > 0 } && SmartHealth != "UNKNOWN" || Attributes.Count > 0 || PowerOnHours is not null || LifeLeft is not null;
        Status = !known && worst == DriveStatus.Good ? DriveStatus.Unknown : worst;
        return this;
    }
}

/// <summary>Parsers for SMART data and the rules that turn it into a status.</summary>
public static class DriveHealth
{
    /// <summary>ATA attributes worth showing in the summary table.</summary>
    public static readonly HashSet<int> KeyIds = new() { 0x01, 0x05, 0x09, 0x0A, 0x0C, 0xAA, 0xA9, 0xB1, 0xB8, 0xBB, 0xBC, 0xC2, 0xC4, 0xC5, 0xC6, 0xC7, 0xCA, 0xE7, 0xE9 };

    // ------------------------------------------------------------ rules

    internal static void Judge(DriveReport d)
    {
        // 1) the drive's own verdict
        if (d.SmartHealth is { } h && (h.Contains("FAIL", StringComparison.OrdinalIgnoreCase) || h.Equals("BAD", StringComparison.OrdinalIgnoreCase)))
            d.Warn(DriveStatus.Bad, "SMART overall health test FAILED: the drive predicts its own failure. Back up and replace it.", "SMART test FAILED");

        // 2) normalized values at or below their threshold (what CrystalDiskInfo calls "Bad")
        foreach (var a in d.Attributes)
        {
            if (a.Threshold is > 0 && a.Value is { } v && v <= a.Threshold)
                d.Warn(DriveStatus.Bad, $"{Pretty(a)} is at {v}, at or below its failure threshold {a.Threshold}", $"{a.Name.Replace('_', ' ')} below threshold");
            else if (a.Fail.Contains("NOW", StringComparison.OrdinalIgnoreCase))
                d.Warn(DriveStatus.Bad, $"{Pretty(a)} is failing now", $"{a.Name.Replace('_', ' ')} failing");
            else if (a.Fail.Contains("past", StringComparison.OrdinalIgnoreCase))
                d.Warn(DriveStatus.Caution, $"{Pretty(a)} fell below its threshold in the past");
        }

        // 3) sector counters (CrystalDiskInfo marks any non-zero raw value as Caution)
        long Raw(int id) => d.Attributes.FirstOrDefault(a => a.Id == id)?.Raw ?? 0;
        var realloc = Raw(0x05); var pending = Raw(0xC5); var offline = Raw(0xC6);
        if (realloc > 0) d.Warn(realloc >= 100 ? DriveStatus.Bad : DriveStatus.Caution, $"{realloc} reallocated sector{S(realloc)} (bad sectors the drive has already swapped out){(realloc >= 100 ? ": the surface is degrading, replace the drive" : "")}");
        if (pending > 0) d.Warn(pending >= 10 ? DriveStatus.Bad : DriveStatus.Caution, $"{pending} pending sector{S(pending)} (unreadable, waiting to be remapped; data there may be lost)");
        if (offline > 0) d.Warn(offline >= 10 ? DriveStatus.Bad : DriveStatus.Caution, $"{offline} uncorrectable sector{S(offline)} found by the offline scan");
        if (Raw(0xBB) is > 0 and var unc) d.Warn(DriveStatus.Caution, $"{unc} reported uncorrectable error{S(unc)} (reads the drive couldn't fix)");
        if (Raw(0x0A) is > 0 and var spin) d.Warn(DriveStatus.Caution, $"{spin} spin-up retr{(spin == 1 ? "y" : "ies")} (motor or power problem)");
        if (Raw(0xB8) is > 0 and var e2e) d.Warn(DriveStatus.Caution, $"{e2e} end-to-end error{S(e2e)} (data corrupted inside the drive)");
        if (Raw(0xC7) is > 0 and var crc) d.Notes.Add($"{crc} interface CRC error{S(crc)}: usually a bad SATA cable or connector, not the disk itself");
        if (Raw(0xC4) is > 0 and var ev && realloc == 0) d.Notes.Add($"{ev} reallocation event{S(ev)}");

        // 4) wear
        if (d.LifeLeft is { } life)
        {
            if (life <= 10) d.Warn(DriveStatus.Bad, $"SSD wear: only {life}% life left. Replace it soon.", $"worn out, {life}% life left");
            else if (life <= 20) d.Warn(DriveStatus.Caution, $"SSD wear: {life}% life left", "worn");
        }

        // 5) heat
        if (d.Temperature is { } t)
        {
            var limit = d.Kind == "NVMe" ? 70 : d.Kind == "SSD" ? 65 : 55;
            if (t >= limit + 10) d.Warn(DriveStatus.Bad, $"Very hot: {t:0} °C (keep {(d.IsSsd ? "SSDs" : "hard disks")} under {limit} °C)");
            else if (t >= limit) d.Warn(DriveStatus.Caution, $"Running hot: {t:0} °C (keep {(d.IsSsd ? "SSDs" : "hard disks")} under {limit} °C)");
        }

        // 6) age (information only)
        if (d.PowerOnHours is > 50_000 and var hrs && !d.IsSsd)
            d.Notes.Add($"Old drive: {hrs / 24.0 / 365:0.0} years powered on. Hard disks wear out mechanically; keep backups current.");
    }

    private static string S(long n) => n == 1 ? "" : "s";
    private static string Pretty(SmartAttribute a) => a.Name.Replace('_', ' ') + $" ({a.Id:X2})";

    // ------------------------------------------------------------ ATA attributes

    /// <summary>Picks hours, temperature, cycles and wear out of ATA attributes already in <see cref="DriveReport.Attributes"/>.</summary>
    public static void FromAtaAttributes(DriveReport d)
    {
        foreach (var a in d.Attributes)
        {
            var name = a.Name;
            if (d.PowerOnHours is null && (a.Id == 0x09 || name.StartsWith("Power_On_Hours", StringComparison.OrdinalIgnoreCase)))
                d.PowerOnHours = name.Contains("Minutes", StringComparison.OrdinalIgnoreCase) ? a.Raw / 60 : name.Contains("Half", StringComparison.OrdinalIgnoreCase) ? a.Raw / 2 : a.Raw;
            else if (d.PowerCycles is null && (a.Id == 0x0C || name == "Power_Cycle_Count")) d.PowerCycles = a.Raw;
            else if (d.Temperature is null && (a.Id is 0xC2 or 0xBE || name is "Temperature_Celsius" or "Airflow_Temperature_Cel" or "Temperature_Internal" or "Drive_Temperature") && a.Raw is > 0 and < 120)
                d.Temperature = a.Raw;
            else if (d.LifeLeft is null && a.Value is { } v and > 0 and <= 100 && (a.Id is 0xE7 or 0xE9 or 0xA9 or 0xB1 or 0xCA || name is "SSD_Life_Left" or "Media_Wearout_Indicator" or "Wear_Leveling_Count" or "Percent_Lifetime_Remain" or "Remaining_Lifetime_Perc"))
                d.LifeLeft = a.Id == 0xCA && name.Contains("Percent_Lifetime_Used", StringComparison.OrdinalIgnoreCase) ? 100 - (int)Math.Min(100, a.Raw) : v;
        }
        // Raw temperature words often hold min/max in the high bytes: smartctl's text shows "35 (Min/Max 20/45)".
        if (d.Temperature is > 120) d.Temperature = (long)d.Temperature.Value & 0xFF;
    }

    public static long FirstNumber(string raw)
    {
        var m = Regex.Match(raw ?? "", @"^\s*(\d+)");
        return m.Success && long.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
    }

    private static int? Int(JsonElement e, string prop)
    {
        if (!e.TryGetProperty(prop, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)) return i;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var j)) return j;
        return null;
    }

    private static string Text(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out var v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ? v.ToString().Trim() : "";

    // ------------------------------------------------------------ Proxmox (nodes/{node}/disks/smart)

    /// <summary>Reads Proxmox's /disks/smart answer: "attributes" for ATA drives, smartctl "text" for NVMe and SAS.</summary>
    public static void FromProxmoxSmart(DriveReport d, JsonElement smart)
    {
        if (Text(smart, "health") is { Length: > 0 } h) d.SmartHealth = h;
        if (smart.TryGetProperty("attributes", out var attrs) && attrs.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in attrs.EnumerateArray())
            {
                var idText = Text(a, "id");
                if (!int.TryParse(idText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)) continue;
                var raw = Text(a, "raw");
                d.Attributes.Add(new SmartAttribute(id, Text(a, "name"), Int(a, "value") ?? Int(a, "normalized"), Int(a, "worst"), Int(a, "threshold"),
                    FirstNumber(raw), raw, Text(a, "fail")));
            }
            FromAtaAttributes(d);
        }
        if (Text(smart, "text") is { Length: > 0 } text) FromSmartctlText(d, text);
    }

    /// <summary>smartctl -a text: NVMe health log, SAS, and the overall verdict line.</summary>
    public static void FromSmartctlText(DriveReport d, string t)
    {
        static Match M(string text, string pattern) => Regex.Match(text, pattern, RegexOptions.Multiline | RegexOptions.IgnoreCase);
        static long L(string s) => long.TryParse(Regex.Replace(s, @"[,\.\s']", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;

        if (d.SmartHealth is null && M(t, @"overall-health self-assessment test result:\s*(\S+)") is { Success: true } oh) d.SmartHealth = oh.Groups[1].Value;
        if (d.SmartHealth is null && M(t, @"^SMART Health Status:\s*(\S+)") is { Success: true } sas) d.SmartHealth = sas.Groups[1].Value;

        if (d.Temperature is null && M(t, @"^(?:Temperature|Current Drive Temperature|Composite Temperature):\s+(\d+)\s*(?:C|Celsius)") is { Success: true } tm) d.Temperature = L(tm.Groups[1].Value);
        if (d.PowerOnHours is null && M(t, @"^Power On Hours:\s+([\d,\.' ]+)") is { Success: true } ph) d.PowerOnHours = L(ph.Groups[1].Value);
        if (d.PowerOnHours is null && M(t, @"Accumulated power on time, hours:minutes\s+(\d+):") is { Success: true } sph) d.PowerOnHours = L(sph.Groups[1].Value);
        if (d.PowerCycles is null && M(t, @"^Power Cycles:\s+([\d,\.' ]+)") is { Success: true } pc) d.PowerCycles = L(pc.Groups[1].Value);
        if (d.PowerCycles is null && M(t, @"Accumulated start-stop cycles:\s+(\d+)") is { Success: true } spc) d.PowerCycles = L(spc.Groups[1].Value);

        // NVMe health log
        if (M(t, @"^Critical Warning:\s+0x([0-9a-f]+)") is { Success: true } cw)
        {
            if (string.IsNullOrEmpty(d.Kind)) d.Kind = "NVMe";
            var bits = Convert.ToInt32(cw.Groups[1].Value, 16);
            if (bits != 0)
            {
                var why = new List<string>();
                if ((bits & 0x01) != 0) why.Add("spare blocks below threshold");
                if ((bits & 0x02) != 0) why.Add("temperature out of range");
                if ((bits & 0x04) != 0) why.Add("reliability degraded by media errors");
                if ((bits & 0x08) != 0) why.Add("drive switched to read-only");
                if ((bits & 0x10) != 0) why.Add("volatile memory backup failed");
                // a temperature-only warning is Caution; anything else means the drive is in trouble
                d.Warn(bits == 0x02 ? DriveStatus.Caution : DriveStatus.Bad, "NVMe critical warning: " + string.Join(", ", why));
            }
        }
        if (M(t, @"^Percentage Used:\s+(\d+)%") is { Success: true } pu && d.LifeLeft is null) d.LifeLeft = Math.Max(0, 100 - (int)L(pu.Groups[1].Value));
        if (M(t, @"^Available Spare:\s+(\d+)%") is { Success: true } sp && M(t, @"^Available Spare Threshold:\s+(\d+)%") is { Success: true } spt)
        {
            long spare = L(sp.Groups[1].Value), thr = L(spt.Groups[1].Value);
            if (thr > 0 && spare <= thr) d.Warn(DriveStatus.Bad, $"Spare blocks used up: {spare}% left (threshold {thr}%)");
            else if (thr > 0 && spare <= thr + 10) d.Warn(DriveStatus.Caution, $"Spare blocks running low: {spare}% left");
        }
        if (M(t, @"^Media and Data Integrity Errors:\s+([\d,\.' ]+)") is { Success: true } me && L(me.Groups[1].Value) is > 0 and var media)
            d.Warn(DriveStatus.Caution, $"{media} media/data integrity error{S(media)} (data the drive couldn't read back correctly)");
        if (M(t, @"^Unsafe Shutdowns:\s+([\d,\.' ]+)") is { Success: true } us && L(us.Groups[1].Value) is > 0 and var unsafeN)
            d.Notes.Add($"{unsafeN} unsafe shutdown{S(unsafeN)} (power lost without a clean shutdown)");

        // SAS grown defect list
        if (M(t, @"Elements in grown defect list:\s+(\d+)") is { Success: true } gd && L(gd.Groups[1].Value) is > 0 and var grown)
            d.Warn(grown >= 100 ? DriveStatus.Bad : DriveStatus.Caution, $"{grown} grown defect{S(grown)} (bad sectors remapped)");
    }

    /// <summary>Drive kind from Proxmox's disks/list "type" (hdd, ssd, nvme, usb …).</summary>
    public static string KindFromType(string? type, string devpath) => (type ?? "").ToLowerInvariant() switch
    {
        "nvme" => "NVMe",
        "ssd" => "SSD",
        "hdd" => "HDD",
        _ when devpath.Contains("nvme") => "NVMe",
        _ => (type ?? "").ToUpperInvariant(),
    };
}
