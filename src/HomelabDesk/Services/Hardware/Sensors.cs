using System.Globalization;
using System.Text.RegularExpressions;

namespace ProxmoxDesk.Services.Hardware;

/// <summary>One Prometheus text-format sample.</summary>
public sealed record PromSample(string Name, Dictionary<string, string> Labels, double Value)
{
    public string L(string key) => Labels.GetValueOrDefault(key, "");
}

public static class Prometheus
{
    private static readonly Regex Line = new(@"^([a-zA-Z_:][a-zA-Z0-9_:]*)(\{([^}]*)\})?\s+(\S+)", RegexOptions.Compiled);
    private static readonly Regex Label = new(@"(\w+)=""((?:[^""\\]|\\.)*)""", RegexOptions.Compiled);

    public static List<PromSample> Parse(string text)
    {
        var list = new List<PromSample>();
        foreach (var raw in text.Split('\n'))
        {
            if (raw.Length == 0 || raw[0] == '#') continue;
            var m = Line.Match(raw);
            if (!m.Success) continue;
            if (!double.TryParse(m.Groups[4].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) continue;
            var labels = new Dictionary<string, string>();
            if (m.Groups[3].Success)
                foreach (Match l in Label.Matches(m.Groups[3].Value)) labels[l.Groups[1].Value] = l.Groups[2].Value;
            list.Add(new PromSample(m.Groups[1].Value, labels, v));
        }
        return list;
    }
}

public sealed record TempReading(string Group, string Label, double Celsius, double? High, double? Critical)
{
    public bool IsHot => Celsius >= (Critical ?? 95) - 5 || (High is { } h && Celsius >= h);
    public string Text => $"{Celsius:0} °C";
}

public sealed record FanReading(string Label, double Rpm);

/// <summary>Temperatures, CPU clocks and fans read from node_exporter (Linux) or windows_exporter (Windows).</summary>
public sealed class SensorData
{
    public List<TempReading> Temps { get; } = new();
    public List<FanReading> Fans { get; } = new();
    /// <summary>Current clock per logical CPU in MHz.</summary>
    public List<double> CoreMhz { get; } = new();
    public double? MaxMhz { get; set; }
    public string Source { get; set; } = "";

    public bool IsEmpty => Temps.Count == 0 && Fans.Count == 0 && CoreMhz.Count == 0;
    public double? AvgMhz => CoreMhz.Count > 0 ? CoreMhz.Average() : null;
    public double? PeakMhz => CoreMhz.Count > 0 ? CoreMhz.Max() : null;

    /// <summary>The most useful single CPU temperature: package / Tctl / Tdie, else the hottest core.</summary>
    public TempReading? CpuTemp =>
        Temps.FirstOrDefault(t => t.Group == "CPU" && Regex.IsMatch(t.Label, "package|tctl|tdie|cpu", RegexOptions.IgnoreCase))
        ?? Temps.Where(t => t.Group == "CPU").MaxBy(t => t.Celsius);

    public TempReading? Hottest => Temps.MaxBy(t => t.Celsius);

    public string ClockText => AvgMhz is { } a ? $"{a / 1000:0.00} GHz avg · {PeakMhz / 1000:0.00} GHz peak" + (MaxMhz is { } m ? $" · max {m / 1000:0.0} GHz" : "") : "";

    public static SensorData FromSamples(List<PromSample> s) =>
        s.Any(x => x.Name.StartsWith("windows_")) ? FromWindows(s) : FromLinux(s);

    private static SensorData FromLinux(List<PromSample> s)
    {
        var d = new SensorData { Source = "node_exporter" };
        var chipNames = s.Where(x => x.Name == "node_hwmon_chip_names").ToDictionary(x => x.L("chip"), x => x.L("chip_name"));
        var labels = s.Where(x => x.Name == "node_hwmon_sensor_label")
            .GroupBy(x => (x.L("chip"), x.L("sensor"))).ToDictionary(g => g.Key, g => g.First().L("label"));
        double? Find(string metric, string chip, string sensor) =>
            s.FirstOrDefault(x => x.Name == metric && x.L("chip") == chip && x.L("sensor") == sensor)?.Value;

        foreach (var t in s.Where(x => x.Name == "node_hwmon_temp_celsius"))
        {
            var chip = t.L("chip"); var sensor = t.L("sensor");
            if (t.Value <= -40 || t.Value > 150) continue;
            var name = chipNames.GetValueOrDefault(chip, chip);
            var label = labels.GetValueOrDefault((chip, sensor), sensor);
            var group = GroupFor(name, chip);
            if (group == "Disk" && label.StartsWith("temp")) label = DiskLabel(chip);
            d.Temps.Add(new TempReading(group, group == "CPU" || group == "Disk" ? label : $"{name} {label}",
                t.Value, Positive(Find("node_hwmon_temp_max_celsius", chip, sensor)), Positive(Find("node_hwmon_temp_crit_celsius", chip, sensor))));
        }
        // ACPI thermal zones (some boards only have these)
        if (d.Temps.Count == 0)
            foreach (var z in s.Where(x => x.Name == "node_thermal_zone_temp"))
                d.Temps.Add(new TempReading(z.L("type").Contains("pkg") ? "CPU" : "Board", z.L("type"), z.Value, null, null));

        foreach (var f in s.Where(x => x.Name == "node_hwmon_fan_rpm"))
        {
            var chip = f.L("chip");
            var label = labels.GetValueOrDefault((chip, f.L("sensor")), f.L("sensor"));
            if (f.Value > 0) d.Fans.Add(new FanReading(label, f.Value));
        }
        foreach (var c in s.Where(x => x.Name == "node_cpu_scaling_frequency_hertz").OrderBy(x => int.TryParse(x.L("cpu"), out var n) ? n : 0))
            d.CoreMhz.Add(c.Value / 1e6);
        if (d.CoreMhz.Count == 0)
            foreach (var c in s.Where(x => x.Name == "node_cpu_frequency_hertz")) d.CoreMhz.Add(c.Value / 1e6);
        var max = s.Where(x => x.Name == "node_cpu_scaling_frequency_max_hertz").Select(x => x.Value).DefaultIfEmpty(0).Max();
        if (max > 0) d.MaxMhz = max / 1e6;
        static int Rank(string g) => g switch { "CPU" => 0, "GPU" => 1, "Disk" => 2, "Board" => 3, _ => 4 };
        d.Temps.Sort((a, b) => Rank(a.Group) != Rank(b.Group) ? Rank(a.Group).CompareTo(Rank(b.Group)) : string.CompareOrdinal(a.Label, b.Label));
        return d;
    }

    private static double? Positive(double? v) => v is > 0 and < 200 ? v : null;

    private static string GroupFor(string chipName, string chip) => chipName switch
    {
        "coretemp" or "k10temp" or "zenpower" or "cpu_thermal" or "k8temp" or "via_cputemp" => "CPU",
        "nvme" or "drivetemp" => "Disk",
        "amdgpu" or "nouveau" or "radeon" or "i915" or "xe" => "GPU",
        _ when chip.Contains("nvme") => "Disk",
        _ when chipName.StartsWith("nct") || chipName.StartsWith("it87") || chipName.StartsWith("acpitz") => "Board",
        _ => "Other",
    };

    private static string DiskLabel(string chip)
    {
        var m = Regex.Match(chip, @"nvme\d+");
        return m.Success ? m.Value : chip.Replace("platform_", "");
    }

    private static SensorData FromWindows(List<PromSample> s)
    {
        var d = new SensorData { Source = "windows_exporter" };
        foreach (var t in s.Where(x => x.Name == "windows_thermalzone_temperature_celsius"))
            if (t.Value is > -40 and < 150)
            {
                var name = t.L("name");
                d.Temps.Add(new TempReading(name.Contains("CPU", StringComparison.OrdinalIgnoreCase) || name.Contains("TZ", StringComparison.OrdinalIgnoreCase) ? "CPU" : "Board",
                    name.Replace("\\_TZ.", ""), t.Value, null, null));
            }
        // windows_exporter cpu_info / processor frequency
        foreach (var c in s.Where(x => x.Name is "windows_cpu_core_frequency_mhz" or "windows_cpu_processor_mhz"))
            if (c.Value > 0) d.CoreMhz.Add(c.Value);
        var max = s.Where(x => x.Name == "windows_cpu_info").Select(x => double.TryParse(x.L("max_clock_speed"), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0).DefaultIfEmpty(0).Max();
        if (max > 0) d.MaxMhz = max;
        return d;
    }
}
