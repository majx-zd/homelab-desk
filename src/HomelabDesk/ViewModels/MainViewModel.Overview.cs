using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProxmoxDesk.Api;
using ProxmoxDesk.Controls;
using ProxmoxDesk.Services;

namespace ProxmoxDesk.ViewModels;

/// <summary>Overview tab: configurable live tiles for the datacenter or a node.</summary>
public partial class MainViewModel
{
    private readonly Dictionary<string, TileViewModel> _tileCache = new();
    private readonly Dictionary<string, NodeStatus> _nodeStatuses = new();

    public ObservableCollection<TileViewModel> OverviewTiles { get; } = new();
    public ObservableCollection<TileConfigItem> TileConfig { get; } = new();

    [ObservableProperty] private bool _isCustomizing;

    public string OverviewScopeText => SelectedItem is { IsNode: true } n ? $"Node {n.Name}" : "All nodes";

    // ------------------------------------------------------------ configuration

    private void LoadTileConfig()
    {
        TileConfig.Clear();
        var saved = _settings.OverviewTiles ?? new List<TileConfig>();
        foreach (var c in saved)
            if (Tiles.Find(c.Id) is { } def && TileConfig.All(t => t.Definition.Id != c.Id))
                AddConfigItem(new TileConfigItem(def, c.Visible, c.Wide));
        // tiles added in newer versions (or first run): append with defaults
        foreach (var def in Tiles.All)
            if (TileConfig.All(t => t.Definition != def))
                AddConfigItem(new TileConfigItem(def, def.DefaultVisible, def.DefaultWide));
    }

    private void AddConfigItem(TileConfigItem item)
    {
        item.PropertyChanged += (_, _) => TileConfigChanged();
        TileConfig.Add(item);
    }

    private void TileConfigChanged()
    {
        _settings.OverviewTiles = TileConfig.Select(t => new TileConfig { Id = t.Definition.Id, Visible = t.Visible, Wide = t.Wide }).ToList();
        try { ProfileStore.Save(_settings); } catch { /* non-fatal */ }
        BuildTiles();
    }

    [RelayCommand]
    private void ToggleCustomize() => IsCustomizing = !IsCustomizing;

    [RelayCommand]
    private void MoveTileUp(TileConfigItem item) => MoveTile(item, -1);

    [RelayCommand]
    private void MoveTileDown(TileConfigItem item) => MoveTile(item, +1);

    private void MoveTile(TileConfigItem item, int delta)
    {
        var i = TileConfig.IndexOf(item);
        var j = i + delta;
        if (i < 0 || j < 0 || j >= TileConfig.Count) return;
        TileConfig.Move(i, j);
        TileConfigChanged();
    }

    [RelayCommand]
    private void ResetTiles()
    {
        _settings.OverviewTiles = null;
        LoadTileConfig();
        TileConfigChanged();
    }

    // ------------------------------------------------------------ data

    private async Task RefreshNodeStatusesAsync()
    {
        var online = Root.Children.Where(n => n.IsNode && n.IsRunning).Select(n => n.Name).ToList();
        var results = await Task.WhenAll(online.Select(async n =>
        {
            try { return (n, await _client.GetNodeStatusAsync(n)); }
            catch { return (n, (NodeStatus?)null); }
        }));
        _nodeStatuses.Clear();
        foreach (var (n, st) in results)
            if (st is not null) _nodeStatuses[n] = st;
    }

    private void BuildTiles()
    {
        OnPropertyChanged(nameof(OverviewScopeText));
        var scope = SelectedItem is { IsNode: true } sn ? sn : Root;
        var nodes = scope.IsNode ? new List<ResourceViewModel> { scope } : Root.Children.Where(n => n.IsNode).ToList();
        var nodeNames = nodes.Select(n => n.Name).ToHashSet();
        var guests = _items.Values.Where(v => v.IsGuest && v.Node is not null && nodeNames.Contains(v.Node)).ToList();
        var storages = _items.Values.Where(v => v.IsStorage && v.Node is not null && nodeNames.Contains(v.Node))
            .GroupBy(s => s.Shared ? s.Name : s.Id).Select(g => g.First()).ToList();
        var ctx = new TileContext(scope, nodes, guests, storages);

        var visible = new List<TileViewModel>();
        foreach (var cfg in TileConfig.Where(c => c.Visible))
        {
            if (!_tileCache.TryGetValue(cfg.Definition.Id, out var tile))
                _tileCache[cfg.Definition.Id] = tile = new TileViewModel(cfg.Definition);
            tile.IsWide = cfg.Wide;
            try { Fill(tile, ctx); } catch { /* never let one tile break the refresh */ }
            visible.Add(tile);
        }
        Sync(OverviewTiles, visible);
    }

    private sealed record TileContext(ResourceViewModel Scope, List<ResourceViewModel> Nodes, List<ResourceViewModel> Guests, List<ResourceViewModel> Storages)
    {
        public bool IsNode => Scope.IsNode;
        public IEnumerable<ResourceViewModel> Active => Guests.Where(g => !g.IsTemplate);
    }

    private static double Pct(double used, double total) => total > 0 ? 100.0 * used / total : 0;

    private void Fill(TileViewModel t, TileContext c)
    {
        var rows = new List<TileRow>();
        var s = c.Scope;
        switch (t.Id)
        {
            case "cpu":
            {
                t.Value = $"{s.CpuPercent:0.0}%";
                t.Percent = s.CpuPercent;
                t.History = s.CpuHistory; t.History2 = null; t.HistoryMax = 1;
                if (c.IsNode)
                {
                    var st = _nodeStatuses.GetValueOrDefault(s.Name);
                    t.Subtitle = $"{s.MaxCpu:0} threads";
                    if (st?.CpuInfo is { } ci)
                    {
                        rows.Add(new TileRow("Model", ci.Model ?? "?"));
                        rows.Add(new TileRow("Sockets / cores", $"{ci.Sockets} / {ci.Cores}"));
                    }
                    if (st?.LoadAvg is { } la) rows.Add(new TileRow("Load average", string.Join("  ", la)));
                    var busiest = c.Active.Where(g => g.IsRunning).OrderByDescending(g => g.Cpu * g.MaxCpu).FirstOrDefault();
                    if (busiest is not null) rows.Add(new TileRow("Busiest guest", $"{busiest.Name} ({busiest.CpuPercent:0}%)", null, busiest.IconData, busiest.IconBackground));
                }
                else
                {
                    t.Subtitle = $"{s.MaxCpu:0} threads across {c.Nodes.Count(n => n.IsRunning)} node(s)";
                    foreach (var n in c.Nodes)
                        rows.Add(new TileRow(n.Name, n.IsRunning ? $"{n.CpuPercent:0.0}% of {n.MaxCpu:0}" : "offline", n.IsRunning ? n.CpuPercent : null, n.IconData, n.IconBackground));
                }
                break;
            }
            case "memory":
            {
                t.Value = $"{Format.Bytes(s.Mem)} / {Format.Bytes(s.MaxMem)}";
                t.Percent = s.MemPercent;
                t.Subtitle = $"{s.MemPercent:0}% used · {Format.Bytes(Math.Max(0, s.MaxMem - s.Mem))} free";
                t.History = s.MemHistory; t.History2 = null; t.HistoryMax = 1;
                if (c.IsNode)
                {
                    var st = _nodeStatuses.GetValueOrDefault(s.Name);
                    if (st?.Memory is { } m) rows.Add(new TileRow("RAM", $"{Format.Bytes(m.Used)} / {Format.Bytes(m.Total)}", Pct(m.Used, m.Total)));
                    if (st?.Swap is { Total: > 0 } sw) rows.Add(new TileRow("Swap", $"{Format.Bytes(sw.Used)} / {Format.Bytes(sw.Total)}", Pct(sw.Used, sw.Total)));
                    var assigned = c.Active.Where(g => g.IsRunning).Sum(g => g.MaxMem);
                    rows.Add(new TileRow("Assigned to running guests", $"{Format.Bytes(assigned)} ({Pct(assigned, s.MaxMem):0}%)", Math.Min(100, Pct(assigned, s.MaxMem))));
                }
                else
                {
                    foreach (var n in c.Nodes)
                        rows.Add(new TileRow(n.Name, n.IsRunning ? $"{Format.Bytes(n.Mem)} / {Format.Bytes(n.MaxMem)}" : "offline", n.IsRunning ? n.MemPercent : null, n.IconData, n.IconBackground));
                }
                break;
            }
            case "storage":
            {
                long used = c.Storages.Sum(x => x.Disk), total = c.Storages.Sum(x => x.MaxDisk);
                t.Value = $"{Format.Bytes(used)} / {Format.Bytes(total)}";
                t.Percent = Pct(used, total);
                t.Subtitle = $"{c.Storages.Count} storage(s) · {Format.Bytes(Math.Max(0, total - used))} free";
                t.History = null; t.History2 = null;
                foreach (var st in c.Storages.OrderByDescending(x => x.DiskPercent).Take(t.IsWide ? 12 : 6))
                {
                    var label = st.Shared || c.IsNode ? st.Name : $"{st.Name} ({st.Node})";
                    rows.Add(new TileRow(label, $"{st.DiskText}  · {st.PluginType}", st.DiskPercent, st.IconData, st.IconBackground));
                }
                break;
            }
            case "network":
            {
                t.Value = s.NetText;
                t.Percent = null;
                t.Subtitle = "Live guest traffic";
                t.History = s.NetInHistory; t.History2 = s.NetOutHistory; t.HistoryMax = 0;
                foreach (var g in c.Active.Where(g => g.IsRunning).OrderByDescending(g => g.NetInRate + g.NetOutRate).Take(5))
                    rows.Add(new TileRow(g.Name, $"↓ {Format.Rate(g.NetInRate)}  ↑ {Format.Rate(g.NetOutRate)}", null, g.IconData, g.IconBackground));
                break;
            }
            case "guests":
            {
                var active = c.Active.ToList();
                var running = active.Count(g => g.IsRunning);
                t.Value = $"{running} / {active.Count} running";
                t.Percent = Pct(running, active.Count);
                t.Subtitle = "Virtual machines and containers";
                t.History = null; t.History2 = null;
                var vms = active.Where(g => g.IsQemu).ToList();
                var cts = active.Where(g => !g.IsQemu).ToList();
                rows.Add(new TileRow("Virtual machines", $"{vms.Count(g => g.IsRunning)} running · {vms.Count(g => !g.IsRunning)} stopped", Pct(vms.Count(g => g.IsRunning), vms.Count), Icons.Vm, Icons.Background(ResourceKind.Qemu, false, true)));
                rows.Add(new TileRow("Containers", $"{cts.Count(g => g.IsRunning)} running · {cts.Count(g => !g.IsRunning)} stopped", Pct(cts.Count(g => g.IsRunning), cts.Count), Icons.Container, Icons.Background(ResourceKind.Lxc, false, true)));
                rows.Add(new TileRow("Templates", c.Guests.Count(g => g.IsTemplate).ToString(), null, Icons.Template, Icons.Background(ResourceKind.Qemu, true, true)));
                var locked = active.Where(g => !string.IsNullOrEmpty(g.Lock)).ToList();
                if (locked.Count > 0) rows.Add(new TileRow("Locked", string.Join(", ", locked.Select(g => $"{g.Name} ({g.Lock})"))));
                var ha = active.Count(g => !string.IsNullOrEmpty(g.HaState));
                if (ha > 0) rows.Add(new TileRow("HA managed", ha.ToString()));
                var vcpus = active.Where(g => g.IsRunning).Sum(g => g.MaxCpu);
                rows.Add(new TileRow("vCPUs on running guests", $"{vcpus:0} (of {s.MaxCpu:0} threads)"));
                break;
            }
            case "nodes":
            {
                var on = c.Nodes.Count(n => n.IsRunning);
                t.Value = c.IsNode ? s.StatusText : $"{on} / {c.Nodes.Count} online";
                t.Percent = c.IsNode ? null : Pct(on, c.Nodes.Count);
                t.Subtitle = c.IsNode ? $"Up {s.UptimeText}" : "Cluster members";
                t.History = null; t.History2 = null;
                foreach (var n in c.Nodes)
                {
                    var st = _nodeStatuses.GetValueOrDefault(n.Name);
                    var ver = st?.PveVersion?.Split('/') is { Length: >= 2 } v ? " · PVE " + v[1] : "";
                    var guestsOn = c.Guests.Count(g => g.Node == n.Name && g.IsRunning && !g.IsTemplate);
                    rows.Add(new TileRow(n.Name, n.IsRunning ? $"up {n.UptimeText} · {guestsOn} guests{(t.IsWide ? ver : "")}" : "OFFLINE", null, n.IconData, n.IconBackground));
                }
                break;
            }
            case "top-cpu":
            {
                var top = c.Active.Where(g => g.IsRunning).OrderByDescending(g => g.Cpu * g.MaxCpu).Take(5).ToList();
                t.Value = top.FirstOrDefault()?.Name ?? "–";
                t.Percent = null;
                t.Subtitle = "Share of each guest's own vCPUs";
                t.History = null; t.History2 = null;
                foreach (var g in top)
                    rows.Add(new TileRow(g.Name, $"{g.CpuPercent:0.0}% of {g.MaxCpu:0} vCPU", g.CpuPercent, g.IconData, g.IconBackground));
                break;
            }
            case "top-mem":
            {
                var top = c.Active.Where(g => g.IsRunning).OrderByDescending(g => g.Mem).Take(5).ToList();
                t.Value = top.FirstOrDefault()?.Name ?? "–";
                t.Percent = null;
                t.Subtitle = "Largest RAM users";
                t.History = null; t.History2 = null;
                foreach (var g in top)
                    rows.Add(new TileRow(g.Name, g.MemText, g.MemPercent, g.IconData, g.IconBackground));
                break;
            }
            case "load":
            {
                double maxLoad = 0; string? worst = null;
                foreach (var n in c.Nodes)
                {
                    if (!_nodeStatuses.TryGetValue(n.Name, out var st)) { rows.Add(new TileRow(n.Name, n.IsRunning ? "…" : "offline", null, n.IconData, n.IconBackground)); continue; }
                    var l1 = st.LoadAvg is { Length: > 0 } la && double.TryParse(la[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var x) ? x : 0;
                    var perCore = n.MaxCpu > 0 ? 100 * l1 / n.MaxCpu : 0;
                    if (l1 >= maxLoad) { maxLoad = l1; worst = n.Name; }
                    var swap = st.Swap is { Total: > 0 } sw ? $"swap {Pct(sw.Used, sw.Total):0}%" : "no swap";
                    var root = st.RootFs is { Total: > 0 } rf ? $"root {Pct(rf.Used, rf.Total):0}%" : "";
                    rows.Add(new TileRow(n.Name, $"load {string.Join(" ", st.LoadAvg ?? Array.Empty<string>())} · {swap} · {root}", Math.Min(100, perCore), n.IconData, n.IconBackground));
                }
                t.Value = maxLoad.ToString("0.00");
                t.Percent = null;
                t.Subtitle = worst is null ? "1-min load average" : $"Highest 1-min load ({worst}); bar = load per thread";
                t.History = null; t.History2 = null;
                break;
            }
            case "tasks":
            {
                var scoped = Tasks.Where(x => !c.IsNode || x.Node == s.Name).ToList();
                var running = scoped.Count(x => x.IsRunning);
                var dayAgo = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeSeconds();
                var failed = scoped.Count(x => x.IsError && x.StartTime >= dayAgo);
                t.Value = running == 0 ? "Idle" : $"{running} running";
                t.Percent = null;
                t.Subtitle = failed == 0 ? "No failed tasks in the last 24h" : $"{failed} failed in the last 24h";
                t.History = null; t.History2 = null;
                foreach (var x in scoped.Take(t.IsWide ? 8 : 5))
                    rows.Add(new TileRow($"{DateTimeOffset.FromUnixTimeSeconds(x.StartTime).LocalDateTime:HH:mm} {x.Description}", x.StatusText));
                break;
            }
            case "info":
            {
                t.Value = PveVersion;
                t.Percent = null;
                t.Subtitle = $"{_client.Host}:{_client.Port}";
                t.History = null; t.History2 = null;
                rows.Add(new TileRow("Logged in as", _client.UserDisplay));
                rows.Add(new TileRow("Nodes", c.Nodes.Count.ToString()));
                rows.Add(new TileRow("Longest uptime", c.Nodes.Count == 0 ? "–" : Format.Duration(c.Nodes.Max(n => n.Uptime))));
                rows.Add(new TileRow("Refresh interval", $"{_settings.RefreshSeconds}s"));
                break;
            }
            case "sensors" or "hardware" or "disks":
                FillHardwareTile(t, rows, s, c.Nodes);
                break;
        }
        t.SetRows(rows);
    }
}