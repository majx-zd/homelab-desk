using ProxmoxDesk.Api;
using ProxmoxDesk.Services.Hardware;

namespace ProxmoxDesk.ViewModels;

/// <summary>Per-node hardware: sensors from node_exporter, disks with SMART, PCI devices.</summary>
public sealed class NodeHardware
{
    public NodeHardware(string node) => Node = node;
    public string Node { get; }
    public string? ExporterUrl { get; set; }
    public SensorData? Sensors { get; set; }
    public string? SensorError { get; set; }
    public DateTime SensorsAt { get; set; }
    public List<double> CpuTempHistory { get; } = new();
    public List<DriveReport> Disks { get; set; } = new();
    public DateTime DisksAt { get; set; }
    public string? DisksError { get; set; }
    public List<PciDevice> Pci { get; set; } = new();
    public bool PciLoaded { get; set; }
}

public partial class MainViewModel
{
    public static string SensorsHelp => $"No temperatures yet. Install node_exporter on the node (apt install prometheus-node-exporter) and allow TCP 9100 from {Services.Platform.ThisDevice}; it is read automatically.";

    private readonly Dictionary<string, NodeHardware> _hardware = new();
    private readonly HttpClient _sensorHttp = new() { Timeout = TimeSpan.FromSeconds(3) };
    private bool _hardwareBusy;

    public NodeHardware? HardwareFor(string? node) => node is not null && _hardware.TryGetValue(node, out var h) ? h : null;

    private async Task RefreshHardwareAsync()
    {
        if (_hardwareBusy) return;
        _hardwareBusy = true;
        try
        {
            var nodes = Root.Children.Where(n => n.IsNode && n.IsRunning).Select(n => n.Name).ToList();
            await Task.WhenAll(nodes.Select(RefreshNodeHardwareAsync));
            BuildTiles();
            RefreshHostCard();
        }
        catch { /* hardware is best effort */ }
        finally { _hardwareBusy = false; }
    }

    private async Task RefreshNodeHardwareAsync(string node)
    {
        if (!_hardware.TryGetValue(node, out var hw)) _hardware[node] = hw = new NodeHardware(node);
        var now = DateTime.UtcNow;

        // sensors: every refresh while it answers, every minute while it doesn't
        var wait = hw.SensorError is null ? TimeSpan.FromSeconds(Math.Max(2, _settings.RefreshSeconds) - 0.5) : TimeSpan.FromSeconds(60);
        if (now - hw.SensorsAt >= wait)
        {
            hw.SensorsAt = now;
            try
            {
                if (hw.ExporterUrl is null)
                {
                    var ip = await _client.GetNodeIpAsync(node);
                    var host = ip ?? (Root.Children.Count(n => n.IsNode) == 1 ? _client.Host : node);
                    if (host.Contains(':') && !host.StartsWith('[')) host = $"[{host}]";
                    hw.ExporterUrl = $"http://{host}:9100/metrics";
                }
                var text = await _sensorHttp.GetStringAsync(hw.ExporterUrl);
                hw.Sensors = SensorData.FromSamples(Prometheus.Parse(text));
                hw.SensorError = hw.Sensors.IsEmpty ? "node_exporter answered but reports no sensors (the hwmon collector may be off, or this is a VM)." : null;
                if (hw.Sensors.CpuTemp is { } t)
                {
                    hw.CpuTempHistory.Add(t.Celsius);
                    if (hw.CpuTempHistory.Count > 60) hw.CpuTempHistory.RemoveAt(0);
                }
            }
            catch (Exception ex)
            {
                hw.Sensors = null;
                hw.SensorError = $"{SensorsHelp} ({hw.ExporterUrl}: {ex.Message.Split('\n')[0]})";
            }
        }

        // disks and SMART: every 5 minutes
        if (now - hw.DisksAt >= TimeSpan.FromMinutes(5))
        {
            hw.DisksAt = now;
            try
            {
                hw.Disks = await _client.GetDriveHealthAsync(node);
                hw.DisksError = null;
            }
            catch (Exception ex) { hw.DisksError = ex.Message; }
        }

        if (!hw.PciLoaded)
        {
            try { hw.Pci = await _client.GetPciDevicesAsync(node); } catch { /* needs Sys.Audit; skip */ }
            hw.PciLoaded = true;
        }
    }

    // ------------------------------------------------------------ tiles

    private void FillHardwareTile(TileViewModel t, List<TileRow> rows, ResourceViewModel scope, List<ResourceViewModel> nodes)
    {
        switch (t.Id)
        {
            case "sensors":
            {
                var withData = nodes.Select(n => (n, hw: HardwareFor(n.Name))).ToList();
                var hottest = withData.Where(x => x.hw?.Sensors?.CpuTemp is not null)
                    .Select(x => (x.n, temp: x.hw!.Sensors!.CpuTemp!)).OrderByDescending(x => x.temp.Celsius).FirstOrDefault();
                t.HistoryMax = 100; t.History2 = null;
                if (hottest.temp is null)
                {
                    t.Value = "No sensors";
                    t.Percent = null;
                    t.History = null;
                    t.Subtitle = SensorsHelp;
                    break;
                }
                t.Value = hottest.temp.Text;
                t.Percent = Math.Min(100, hottest.temp.Celsius);
                t.Subtitle = scope.IsNode ? $"{hottest.temp.Label} · CPU temperature, last 3 minutes" : $"Hottest CPU: {hottest.n.Name} ({hottest.temp.Label})";
                t.History = HardwareFor(hottest.n.Name)!.CpuTempHistory.ToArray();
                if (scope.IsNode && HardwareFor(scope.Name)?.Sensors is { } sd)
                {
                    if (sd.ClockText.Length > 0) rows.Add(new TileRow("CPU clock", sd.ClockText));
                    foreach (var tr in sd.Temps.Take(t.IsWide ? 16 : 9))
                        rows.Add(new TileRow($"{tr.Group}: {tr.Label}", tr.Text + (tr.Critical is { } c ? $" (crit {c:0})" : ""), Math.Min(100, tr.Celsius)));
                    foreach (var f in sd.Fans.Take(4)) rows.Add(new TileRow($"Fan {f.Label}", $"{f.Rpm:0} rpm"));
                }
                else
                    foreach (var (n, hw) in withData)
                    {
                        if (hw?.Sensors is not { } d) { rows.Add(new TileRow(n.Name, hw?.SensorError is null ? "…" : "no node_exporter", null, n.IconData, n.IconBackground)); continue; }
                        var cpu = d.CpuTemp is { } ct ? $"CPU {ct.Text}" : "CPU ?";
                        var clk = d.AvgMhz is { } a ? $" · {a / 1000:0.00} GHz" : "";
                        var disk = d.Temps.Where(x => x.Group == "Disk").MaxBy(x => x.Celsius) is { } dk ? $" · disks ≤ {dk.Text}" : "";
                        rows.Add(new TileRow(n.Name, cpu + clk + disk, d.CpuTemp is { } c2 ? Math.Min(100, c2.Celsius) : null, n.IconData, n.IconBackground));
                    }
                break;
            }
            case "hardware":
            {
                t.Percent = null; t.History = null; t.History2 = null;
                if (scope.IsNode)
                {
                    var st = _nodeStatuses.GetValueOrDefault(scope.Name);
                    var hw = HardwareFor(scope.Name);
                    var ci = st?.CpuInfo;
                    t.Value = ci?.Model is { } m ? ShortCpu(m) : scope.Name;
                    t.Subtitle = ci is null ? "" : $"{ci.Sockets} socket{(ci.Sockets == 1 ? "" : "s")} · {ci.Cores * Math.Max(1, ci.Sockets)} cores · {ci.Cpus} threads";
                    if (hw?.Sensors?.ClockText is { Length: > 0 } clk) rows.Add(new TileRow("Clock", clk));
                    else if (double.TryParse(ci?.Mhz, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var mhz)) rows.Add(new TileRow("Clock", $"{mhz / 1000:0.00} GHz"));
                    if (st?.Memory is { } mem) rows.Add(new TileRow("Memory", Format.Bytes(mem.Total)));
                    if (st?.BootInfo is { } bi) rows.Add(new TileRow("Boot", (bi.Mode == "efi" ? "UEFI" : "Legacy BIOS") + (bi.SecureBoot == 1 ? ", Secure Boot" : "")));
                    if (st?.KernelVersion is { } k) rows.Add(new TileRow("Kernel", k.Split(' ').Skip(1).FirstOrDefault() ?? k));
                    if (hw is not null)
                    {
                        foreach (var grp in hw.Pci.Where(p => p.Kind is "GPU" or "Network" or "Storage").GroupBy(p => p.Kind))
                            foreach (var p in grp.DistinctBy(p => p.Text).Take(4))
                                rows.Add(new TileRow(grp.Key, p.Text));
                        if (hw.Disks.Count > 0) rows.Add(new TileRow("Disks", string.Join(", ", hw.Disks.Select(d => $"{d.Name} {Format.Bytes(d.Size)}"))));
                    }
                }
                else
                {
                    t.Value = $"{nodes.Count} node{(nodes.Count == 1 ? "" : "s")}";
                    t.Subtitle = $"{nodes.Sum(n => n.MaxCpu):0} threads · {Format.Bytes(nodes.Sum(n => n.MaxMem))} RAM";
                    foreach (var n in nodes)
                    {
                        var ci = _nodeStatuses.GetValueOrDefault(n.Name)?.CpuInfo;
                        var gpu = HardwareFor(n.Name)?.Pci.FirstOrDefault(p => p.Kind == "GPU");
                        rows.Add(new TileRow(n.Name, (ci?.Model is { } m ? ShortCpu(m) : "?") + $" · {Format.Bytes(n.MaxMem)}" + (gpu is null ? "" : $" · {ShortGpu(gpu.Text)}"), null, n.IconData, n.IconBackground));
                    }
                }
                break;
            }
            case "disks":
            {
                t.History = null; t.History2 = null;
                var all = nodes.SelectMany(n => (HardwareFor(n.Name)?.Disks ?? new()).Select(d => (n, d))).ToList();
                int bad = all.Count(x => x.d.Status == DriveStatus.Bad), caution = all.Count(x => x.d.Status == DriveStatus.Caution);
                t.Value = all.Count == 0 ? "…" : bad > 0 ? $"{bad} bad – replace" : caution > 0 ? $"{caution} caution" : $"All {all.Count} good";
                var problems = all.Where(x => x.d.Status is DriveStatus.Bad or DriveStatus.Caution).OrderByDescending(x => x.d.Status).ToList();
                t.Subtitle = all.Count == 0
                    ? (nodes.Select(n => HardwareFor(n.Name)?.DisksError).FirstOrDefault(e => e is not null) is { } err ? "Couldn't read disks: " + err : "Reading SMART data…")
                    : problems.Count > 0
                        ? "⚠ " + string.Join(" · ", problems.Take(4).Select(x => $"{(scope.IsNode ? "" : x.n.Name + " ")}{x.d.Name}: {x.d.MainWarningShort}")) + " · hover a drive for details"
                        : $"{all.Count} disk{(all.Count == 1 ? "" : "s")} · SMART OK" +
                          (all.Where(x => x.d.Temperature is not null).MaxBy(x => x.d.Temperature) is { } hot && hot.d.Temperature is { } ht ? $" · hottest {ht:0} °C" : "") +
                          (all.Where(x => x.d.PowerOnHours is not null).MaxBy(x => x.d.PowerOnHours) is { } old && old.d.PowerOnHours is { } oh ? $" · oldest {oh / 24.0 / 365:0.0} y" : "");
                t.Percent = all.Count == 0 ? null : bad > 0 ? 100 : caution > 0 ? 80 : all.Where(x => x.d.LifeLeft is not null).Select(x => 100.0 - x.d.LifeLeft!.Value).DefaultIfEmpty(0).Max();
                foreach (var (n, d) in all.OrderByDescending(x => x.d.Status).ThenBy(x => x.n.Name).ThenBy(x => x.d.Name).Take(t.IsWide ? 14 : 8))
                    rows.Add(TileRow.Drive((scope.IsNode ? "" : n.Name + " · ") + d.Title, d));
                break;
            }
        }
    }

    private static string ShortCpu(string model) => System.Text.RegularExpressions.Regex.Replace(model, @"\(R\)|\(TM\)| CPU| Processor|\s+@.*$|\s+\d+-Core", "").Trim();
    private static string ShortGpu(string text) => text.Length > 40 ? text[..40] + "…" : text;
}
