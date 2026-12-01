using System.Collections.ObjectModel;
using System.Text.Json;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using ProxmoxDesk.Api;

namespace ProxmoxDesk.ViewModels;

/// <summary>A small chart card on the Summary tab (last hour from Proxmox's RRD statistics).</summary>
public sealed class HistoryCard
{
    public HistoryCard(string title, string value, string sub, double[] values, double[]? values2, double max, string stroke, string? stroke2 = null)
    {
        Title = title; Value = value; Sub = sub; Values = values; Values2 = values2; Max = max;
        Stroke = Brush.Parse(stroke); Stroke2 = Brush.Parse(stroke2 ?? "#FFB74D");
    }
    public string Title { get; }
    public string Value { get; }
    public string Sub { get; }
    public double[] Values { get; }
    public double[]? Values2 { get; }
    public double Max { get; }
    public IBrush Stroke { get; }
    public IBrush Stroke2 { get; }
    public int Capacity => Math.Max(2, Values.Length);
}

/// <summary>Summary tab extras: last-hour charts, the host's temperatures for a guest, and guest-agent details.</summary>
public partial class MainViewModel
{
    public ObservableCollection<HistoryCard> HourCards { get; } = new();
    public bool HasHourCards => HourCards.Count > 0;
    [ObservableProperty] private string _hourMessage = "";
    private DateTime _rrdAt;
    private string? _rrdFor;
    private List<KeyValueEntry> _agentInfo = new();

    // host / sensors card
    [ObservableProperty] private string _hostLabel = "";
    [ObservableProperty] private string _hostValue = "";
    [ObservableProperty] private string _hostSub = "";
    [ObservableProperty] private double[]? _hostHistory;
    [ObservableProperty] private bool _hasHostCard;

    private void RefreshHostCard()
    {
        var item = SelectedItem;
        var nodeName = item is { IsGuest: true } ? item.Node : item is { IsNode: true } ? item.Name : null;
        HasHostCard = nodeName is not null;
        if (nodeName is null) return;
        var hw = HardwareFor(nodeName);
        var node = Root.Children.FirstOrDefault(n => n.Name == nodeName);
        HostLabel = item!.IsGuest ? $"HOST {nodeName.ToUpperInvariant()}" : "TEMPERATURES";
        if (hw?.Sensors is { } s && !s.IsEmpty)
        {
            HostValue = s.CpuTemp is { } t ? $"CPU {t.Text}" : s.Hottest is { } h ? $"{h.Label} {h.Text}" : "–";
            var parts = new List<string>();
            if (s.AvgMhz is { } mhz) parts.Add($"{mhz / 1000:0.00} GHz");
            if (node is not null) parts.Add($"host CPU {node.CpuPercent:0}%");
            if (s.Temps.Where(x => x.Group == "Disk").MaxBy(x => x.Celsius) is { } d) parts.Add($"disks ≤ {d.Text}");
            if (s.Fans.FirstOrDefault() is { } f) parts.Add($"fan {f.Rpm:0} rpm");
            HostSub = string.Join(" · ", parts);
            HostHistory = hw.CpuTempHistory.ToArray();
        }
        else
        {
            HostValue = node is null ? "–" : $"CPU {node.CpuPercent:0}%";
            HostSub = item.IsGuest ? "Temperatures need node_exporter on the host (apt install prometheus-node-exporter). Proxmox has no per-VM temperatures." : SensorsHelp;
            HostHistory = null;
        }
    }

    // ------------------------------------------------------------ last hour (RRD)

    private async Task LoadHourAsync(ResourceViewModel item, CancellationToken ct)
    {
        string path;
        if (item.IsGuest && item.Node is { } n) path = ProxmoxClient.GuestPath(n, item.ApiType, item.VmId);
        else if (item.IsNode) path = $"nodes/{item.Name}";
        else { HourCards.Clear(); HourMessage = ""; _rrdFor = null; return; }

        List<Dictionary<string, double>> pts;
        try { pts = await _client.GetRrdDataAsync(path, "hour", ct); }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { HourMessage = "No history: " + ex.Message; return; }
        if (ct.IsCancellationRequested || !ReferenceEquals(item, SelectedItem)) return;
        _rrdAt = DateTime.UtcNow; _rrdFor = item.Id;

        double[] V(string k, double mul = 1) => pts.Select(p => p.TryGetValue(k, out var v) && !double.IsNaN(v) ? v * mul : 0).ToArray();
        static string AvgPeak(double[] v, Func<double, string> f) => v.Length == 0 ? "" : $"avg {f(v.Average())} · peak {f(v.Max())}";

        var cards = new List<HistoryCard>();
        if (item.IsGuest)
        {
            var cpu = V("cpu", 100);
            cards.Add(new HistoryCard("CPU", $"{cpu.LastOrDefault():0.0}%", AvgPeak(cpu, x => $"{x:0}%"), cpu, null, 100, "#FF8A1E"));
            var mem = V("mem"); var maxmem = V("maxmem").DefaultIfEmpty(0).Max();
            cards.Add(new HistoryCard("MEMORY", Format.Bytes(mem.LastOrDefault()), AvgPeak(mem, x => Format.Bytes(x)), mem, null, maxmem, "#4FC3F7"));
            var nin = V("netin"); var nout = V("netout");
            cards.Add(new HistoryCard("NETWORK", $"↓ {Format.Rate(nin.LastOrDefault())}  ↑ {Format.Rate(nout.LastOrDefault())}",
                $"peak ↓ {Format.Rate(nin.DefaultIfEmpty(0).Max())} ↑ {Format.Rate(nout.DefaultIfEmpty(0).Max())}", nin, nout, 0, "#81C784"));
            var rd = V("diskread"); var wr = V("diskwrite");
            cards.Add(new HistoryCard("DISK I/O", $"R {Format.Rate(rd.LastOrDefault())}  W {Format.Rate(wr.LastOrDefault())}",
                $"peak R {Format.Rate(rd.DefaultIfEmpty(0).Max())} W {Format.Rate(wr.DefaultIfEmpty(0).Max())}", rd, wr, 0, "#BA68C8", "#FFD54F"));
        }
        else
        {
            var cpu = V("cpu", 100); var io = V("iowait", 100);
            cards.Add(new HistoryCard("CPU + IO DELAY", $"{cpu.LastOrDefault():0.0}% · IO {io.LastOrDefault():0.0}%", AvgPeak(cpu, x => $"{x:0}%") + $" · IO peak {io.DefaultIfEmpty(0).Max():0.0}%", cpu, io, 100, "#FF8A1E", "#EF5350"));
            var load = V("loadavg");
            cards.Add(new HistoryCard("LOAD", $"{load.LastOrDefault():0.00}", AvgPeak(load, x => $"{x:0.00}"), load, null, 0, "#FFD54F"));
            var used = V("memused"); var total = V("memtotal").DefaultIfEmpty(0).Max();
            cards.Add(new HistoryCard("MEMORY", Format.Bytes(used.LastOrDefault()), AvgPeak(used, x => Format.Bytes(x)), used, null, total, "#4FC3F7"));
            var nin = V("netin"); var nout = V("netout");
            cards.Add(new HistoryCard("NETWORK", $"↓ {Format.Rate(nin.LastOrDefault())}  ↑ {Format.Rate(nout.LastOrDefault())}",
                $"peak ↓ {Format.Rate(nin.DefaultIfEmpty(0).Max())} ↑ {Format.Rate(nout.DefaultIfEmpty(0).Max())}", nin, nout, 0, "#81C784"));
        }
        HourCards.Clear();
        foreach (var c in cards) HourCards.Add(c);
        OnPropertyChanged(nameof(HasHourCards));
        HourMessage = pts.Count == 0 ? "No statistics yet." : "";
    }

    /// <summary>Called on each refresh: the last-hour charts are reloaded every minute.</summary>
    private void TickDetails()
    {
        RefreshHostCard();
        if (SelectedItem is { } item && (item.IsGuest || item.IsNode) && (_rrdFor != item.Id || DateTime.UtcNow - _rrdAt > TimeSpan.FromSeconds(60)))
        {
            _rrdAt = DateTime.UtcNow;
            _ = LoadHourAsync(item, CancellationToken.None);
        }
    }

    // ------------------------------------------------------------ guest agent

    private async Task LoadAgentInfoAsync(ResourceViewModel item, CancellationToken ct)
    {
        _agentInfo = new();
        if (!item.IsQemu || !item.IsRunning || item.Node is not { } node) return;
        var list = new List<KeyValueEntry>();
        try
        {
            if (await _client.GetAgentAsync(node, item.VmId, "get-osinfo", ct) is { } os)
            {
                var name = os.TryGetProperty("pretty-name", out var pn) ? pn.GetString() : os.TryGetProperty("name", out var nm) ? nm.GetString() : null;
                var kernel = os.TryGetProperty("kernel-release", out var kr) ? kr.GetString() : null;
                if (name is not null) list.Add(new KeyValueEntry("Guest OS", name + (kernel is null ? "" : $"  ({kernel})")));
            }
            if (await _client.GetAgentAsync(node, item.VmId, "get-fsinfo", ct) is { ValueKind: JsonValueKind.Array } fs)
            {
                foreach (var f in fs.EnumerateArray())
                {
                    var type = f.TryGetProperty("type", out var ty) ? ty.GetString() ?? "" : "";
                    if (type is "tmpfs" or "devtmpfs" or "squashfs" or "overlay" or "efivarfs" or "vfat" or "autofs" or "fuse.lxcfs") continue;
                    if (!f.TryGetProperty("total-bytes", out var tb) || tb.ValueKind != JsonValueKind.Number) continue;
                    var total = tb.GetDouble();
                    var used = f.TryGetProperty("used-bytes", out var ub) && ub.ValueKind == JsonValueKind.Number ? ub.GetDouble() : 0;
                    var mp = f.TryGetProperty("mountpoint", out var m) ? m.GetString() : "?";
                    if (total <= 0) continue;
                    list.Add(new KeyValueEntry($"Filesystem {mp}", $"{Format.Bytes(used)} / {Format.Bytes(total)}  ({100 * used / total:0}% used, {type})"));
                }
            }
        }
        catch { /* agent not running / not installed */ }
        if (list.Count == 0) list.Add(new KeyValueEntry("Guest agent", "not answering (install qemu-guest-agent in the VM to see its OS and real disk usage)"));
        if (!ReferenceEquals(item, SelectedItem)) return;
        _agentInfo = list;
        RefreshInfo();
    }
}
