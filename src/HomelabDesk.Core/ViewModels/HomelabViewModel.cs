using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProxmoxDesk.Services;
using ProxmoxDesk.Services.Homelab;

namespace ProxmoxDesk.ViewModels;

/// <summary>A live tile for one homelab service; polls on its own timer.</summary>
public sealed partial class ServiceTileViewModel : ObservableObject, IDisposable
{
    private const int HistoryLength = 60;
    private readonly List<double> _hist = new();
    private readonly List<bool> _upHistory = new();
    private CancellationTokenSource? _cts;
    private IServiceMonitor? _monitor;
    private ServiceStatus _lastStatus = ServiceStatus.Unknown;
    private DateTime _lastChange = DateTime.Now;

    private readonly IDialogs? _dialogs;

    public ServiceTileViewModel(ServiceConfig config, IDialogs? dialogs = null)
    {
        _dialogs = dialogs;
        Config = config;
        EnsureTypeModels();
    }

    public ServiceConfig Config { get; private set; }
    public ObservableCollection<TileRow> Rows { get; } = new();
    /// <summary>Everything the service reports, grouped under section headers, for the Homelab detail page.</summary>
    public ObservableCollection<DetailItem> DetailItems { get; } = new();
    public TailscaleViewModel? Tailscale { get; private set; }
    public bool IsTailscale => Tailscale is not null;

    private void EnsureTypeModels()
    {
        if (Config.Type == ServiceType.Tailscale && _dialogs is not null) Tailscale ??= new TailscaleViewModel(_dialogs);
        else Tailscale = null;
    }

    public string Title => Config.Name.ToUpperInvariant();
    public string TypeText => ServiceConfig.TypeName(Config.Type);
    public Geometry Icon => HomelabIcons.For(Config.Type);
    public IBrush AccentBrush => HomelabIcons.Accent(Config.Type);
    public IBrush AccentDim => HomelabIcons.AccentDim(Config.Type);
    public double TileWidth => Config.EffectiveSize switch { "small" => 240, "wide" => 622, "xwide" => 939, _ => 305 };
    public bool ShowValue => Config.ShowValue;
    public bool ShowSubtitle => Config.ShowSubtitle && Subtitle.Length > 0;
    public bool ShowBar => Config.ShowBar && HasPercent;
    public bool ShowGraph => Config.ShowGraph && HasHistory;
    public double GraphHeight => Config.LargeGraph ? 110 : 50;
    public bool ShowFooter => Config.ShowFooter;
    [ObservableProperty] private bool _isDragging;

    /// <summary>Every section this tile has shown so far, in the order the monitor reports them.</summary>
    public List<string> KnownGroups { get; } = new();
    private List<TileRow> _lastRows = new();
    public bool CanRdp => Config.EnableRdp && RdpLauncher.Supports(Config.Type);

    [ObservableProperty] private string _value = "Checking…";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowSubtitle))] private string _subtitle = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasPercent), nameof(PercentValue), nameof(ShowBar))] private double? _percent;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasHistory), nameof(ShowGraph))] private double[]? _history;
    [ObservableProperty] private double _historyMax;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(StatusBrush), nameof(StatusText))] private ServiceStatus _status;
    [ObservableProperty] private string _updatedText = "";

    public bool HasPercent => Percent.HasValue;
    public double PercentValue => Math.Clamp(Percent ?? 0, 0, 100);
    public bool HasHistory => History is { Length: > 1 };
    public IBrush StatusBrush => Status switch
    {
        ServiceStatus.Up => Brushes.LimeGreen,
        ServiceStatus.Warning => Brushes.Gold,
        ServiceStatus.Down => Brushes.IndianRed,
        _ => Brushes.Gray,
    };
    public string StatusText => Status switch
    {
        ServiceStatus.Up => "UP",
        ServiceStatus.Warning => "WARNING",
        ServiceStatus.Down => "DOWN",
        _ => "…",
    };

    public void Start()
    {
        Stop();
        _monitor = MonitorFactory.Create(Config, ProfileStore.Unprotect(Config.ProtectedSecret));
        var cts = _cts = new CancellationTokenSource();
        var monitor = _monitor;
        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                ServiceSnapshot snap;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                try { snap = await monitor.PollAsync(cts.Token); }
                catch (OperationCanceledException) { break; }
                catch (Exception ex) { snap = ServiceSnapshot.Down(ex.Message); }
                if (cts.IsCancellationRequested) break;
                var took = sw.Elapsed.TotalMilliseconds;
                Dispatcher.UIThread.Post(() => { Apply(snap); Track(snap, took); });
                try { await Task.Delay(TimeSpan.FromSeconds(Math.Max(3, Config.IntervalSeconds)), cts.Token); }
                catch (OperationCanceledException) { break; }
            }
        });
    }

    public void Restart(ServiceConfig config)
    {
        Config = config;
        EnsureTypeModels();
        DetailItems.Clear();
        _hist.Clear();
        _upHistory.Clear();
        History = null;
        Value = "Checking…";
        Subtitle = "";
        Status = ServiceStatus.Unknown;
        OnPropertyChanged(string.Empty);
        Start();
    }

    private void Apply(ServiceSnapshot s)
    {
        if (s.Extra is TailscaleData td) Tailscale?.Update(td);
        if (s.Status != _lastStatus) { _lastStatus = s.Status; _lastChange = DateTime.Now; }
        Status = s.Status;
        Value = s.Value;
        Subtitle = s.Subtitle;
        Percent = s.Percent;
        if (s.Metric is { } m)
        {
            _hist.Add(m);
            if (_hist.Count > HistoryLength) _hist.RemoveAt(0);
            History = _hist.ToArray();
            HistoryMax = s.MetricMax;
        }
        _upHistory.Add(s.Status != ServiceStatus.Down);
        if (_upHistory.Count > 360) _upHistory.RemoveAt(0);

        _lastRows = new List<TileRow>(s.Rows)
        {
            new("Availability", $"{100.0 * _upHistory.Count(u => u) / _upHistory.Count:0.#}% of last {_upHistory.Count} checks"),
            new($"{StatusText.ToLowerInvariant()} since", _lastChange.ToString("HH:mm:ss"), group: "Status since"),
        };
        foreach (var r in _lastRows)
            if (!KnownGroups.Contains(r.Group)) KnownGroups.Add(r.Group);
        ShowRows();
        UpdatedText = $"⟳ {DateTime.Now:HH:mm:ss}";
    }

    /// <summary>Applies the tile's section order and visibility to the last poll's rows.</summary>
    private void ShowRows()
    {
        var prefs = Config.RowLayout;
        int Rank(string g) { var i = prefs.FindIndex(p => p.Group == g); return i >= 0 ? i : prefs.Count + KnownGroups.IndexOf(g); }
        var rows = _lastRows
            .Where(r => prefs.FirstOrDefault(p => p.Group == r.Group)?.Visible ?? true)
            .OrderBy(r => Rank(r.Group))
            .ToList();
        for (int i = 0; i < rows.Count; i++)
        {
            if (i < Rows.Count) { if (!Rows[i].SameAs(rows[i])) Rows[i] = rows[i]; }
            else Rows.Add(rows[i]);
        }
        while (Rows.Count > rows.Count) Rows.RemoveAt(Rows.Count - 1);

        // Detail page: every row, grouped, ignoring what the tile hides.
        var detail = new List<DetailItem>();
        foreach (var g in _lastRows.Select(r => r.Group).Distinct().OrderBy(Rank))
        {
            var members = _lastRows.Where(r => r.Group == g).ToList();
            if (members.Count > 1) detail.Add(new DetailItem(g, null));
            detail.AddRange(members.Select(r => new DetailItem(null, r)));
        }
        for (int i = 0; i < detail.Count; i++)
        {
            if (i < DetailItems.Count) { if (!DetailItems[i].SameAs(detail[i])) DetailItems[i] = detail[i]; }
            else DetailItems.Add(detail[i]);
        }
        while (DetailItems.Count > detail.Count) DetailItems.RemoveAt(DetailItems.Count - 1);
    }

    /// <summary>Re-applies the layout after Customize, without restarting the monitor.</summary>
    public void LayoutChanged()
    {
        OnPropertyChanged(string.Empty);
        ShowRows();
    }

    // ------------------------------------------------------------ status details (tooltip + status window)

    public ObservableCollection<IssueRow> Issues { get; } = new();
    public ObservableCollection<StatusEvent> Events { get; } = new();
    [ObservableProperty] private string _statusTip = "Waiting for the first check…";
    [ObservableProperty] private string _statsText = "";
    [ObservableProperty] private string _sinceText = "";
    public bool HasIssues => Issues.Count > 0;
    public bool NoIssues => Issues.Count == 0;

    private int _checks, _ups, _warns, _downs;
    private double _lastMs, _totalMs, _maxMs;
    private DateTime? _lastCheck, _lastDownAt;
    private string _lastIssueKey = "\0";
    private string _lastError = "";

    private void Track(ServiceSnapshot s, double ms)
    {
        _checks++;
        switch (s.Status) { case ServiceStatus.Up: _ups++; break; case ServiceStatus.Warning: _warns++; break; case ServiceStatus.Down: _downs++; break; }
        _lastMs = ms; _totalMs += ms; _maxMs = Math.Max(_maxMs, ms);
        _lastCheck = DateTime.Now;

        var issues = s.Issues.Count > 0 || s.Status is ServiceStatus.Up or ServiceStatus.Unknown
            ? s.Issues.OrderByDescending(i => i.Severity).ToList()
            : new List<ServiceIssue> { new(s.Status, s.Subtitle.Length > 0 ? s.Subtitle : s.Value) };
        if (s.Status == ServiceStatus.Down) { _lastDownAt = DateTime.Now; _lastError = issues.FirstOrDefault()?.Text ?? ""; }

        Issues.Clear();
        foreach (var i in issues) Issues.Add(new IssueRow(i));
        OnPropertyChanged(nameof(HasIssues));
        OnPropertyChanged(nameof(NoIssues));

        // History: a line whenever the status or the set of problems changes.
        var key = s.Status + "|" + string.Join("|", issues.Select(i => i.Severity + i.Text));
        if (key != _lastIssueKey)
        {
            var text = issues.Count == 0 ? "All checks OK"
                     : string.Join("; ", issues.Where(i => i.Severity != ServiceStatus.Unknown).Select(i => i.Text).DefaultIfEmpty(issues[0].Text));
            if (_lastIssueKey == "\0" || Events.Count == 0 || Events[0].Status != s.Status || Events[0].Text != text)
                Events.Insert(0, new StatusEvent(DateTime.Now, s.Status, text));
            while (Events.Count > 300) Events.RemoveAt(Events.Count - 1);
            _lastIssueKey = key;
        }

        var dur = DateTime.Now - _lastChange;
        SinceText = $"{StatusText} since {_lastChange:HH:mm:ss} ({FormatSpan(dur)})";
        var lines = new List<string> { SinceText };
        if (issues.Count == 0) lines.Add("✓ All checks OK");
        foreach (var i in issues.Take(6)) lines.Add((i.Severity switch { ServiceStatus.Down => "✖ ", ServiceStatus.Warning => "⚠ ", _ => "ℹ " }) + i.Text);
        if (issues.Count > 6) lines.Add($"… and {issues.Count - 6} more");
        lines.Add("");
        lines.Add($"Last check {_lastCheck:HH:mm:ss} · took {_lastMs:0} ms · every {Config.IntervalSeconds} s");
        lines.Add("Click for the status window");
        StatusTip = string.Join("\n", lines);

        StatsText = string.Join("\n", new[]
        {
            $"Checks: {_checks}  (up {_ups} · warning {_warns} · down {_downs})",
            $"Availability: {(_checks > 0 ? 100.0 * (_checks - _downs) / _checks : 0):0.##}% since the app started",
            $"Check time: last {_lastMs:0} ms · average {(_checks > 0 ? _totalMs / _checks : 0):0} ms · slowest {_maxMs:0} ms",
            $"Checked every {Config.IntervalSeconds} s · last check {_lastCheck:HH:mm:ss}",
            _lastDownAt is { } d ? $"Last down: {d:yyyy-MM-dd HH:mm:ss} · {_lastError}" : "Hasn't been down since the app started",
        });
    }

    private static string FormatSpan(TimeSpan t) =>
        t.TotalMinutes < 1 ? $"{t.TotalSeconds:0} s" : t.TotalHours < 1 ? $"{t.TotalMinutes:0} min" : t.TotalDays < 1 ? $"{(int)t.TotalHours} h {t.Minutes} min" : $"{(int)t.TotalDays} d {t.Hours} h";

    public void Stop()
    {
        _cts?.Cancel();
        _cts = null;
        _monitor?.Dispose();
        _monitor = null;
    }

    public void Dispose() => Stop();
}

public sealed class IssueRow
{
    public IssueRow(ServiceIssue i) => Issue = i;
    public ServiceIssue Issue { get; }
    public string Text => Issue.Text;
    public string Mark => Issue.Severity switch { ServiceStatus.Down => "✖", ServiceStatus.Warning => "⚠", _ => "ℹ" };
    public IBrush Brush => Issue.Severity switch { ServiceStatus.Down => Brushes.IndianRed, ServiceStatus.Warning => Brushes.Gold, _ => Brushes.Gray };
}

public sealed class StatusEvent
{
    public StatusEvent(DateTime time, ServiceStatus status, string text) { Time = time; Status = status; Text = text; }
    public DateTime Time { get; }
    public ServiceStatus Status { get; }
    public string Text { get; }
    public string TimeText => Time.ToString("yyyy-MM-dd HH:mm:ss");
    public string StatusText => Status switch { ServiceStatus.Up => "UP", ServiceStatus.Warning => "WARNING", ServiceStatus.Down => "DOWN", _ => "…" };
    public IBrush Brush => Status switch { ServiceStatus.Up => Brushes.LimeGreen, ServiceStatus.Warning => Brushes.Gold, ServiceStatus.Down => Brushes.IndianRed, _ => Brushes.Gray };
}

/// <summary>A section header or a row on the Homelab detail page.</summary>
public sealed class DetailItem
{
    public DetailItem(string? header, TileRow? row) { Header = header ?? ""; Row = row; }
    public string Header { get; }
    public TileRow? Row { get; }
    public bool IsHeader => Row is null;
    public bool IsRow => Row is not null;
    public string Label => Row?.Label ?? "";
    public string Value => Row?.Value ?? "";
    public bool HasPercent => Row?.HasPercent ?? false;
    public double PercentValue => Row?.PercentValue ?? 0;
    public IBrush? BarBrush => Row?.BarBrush;
    public Geometry? Icon => Row?.Icon;
    public bool HasIcon => Row?.HasIcon ?? false;
    public string? Badge => Row?.Badge;
    public IBrush? BadgeBrush => Row?.BadgeBrush;
    public bool HasBadge => Row?.HasBadge ?? false;
    public string? Tip => Row?.Tip;
    public bool SameAs(DetailItem o) => Header == o.Header && (Row is null ? o.Row is null : o.Row is not null && Row.SameAs(o.Row));
}

/// <summary>Homelab tab: Synology, Jellyfin, servers, websites and anything else on the network.</summary>
public sealed partial class HomelabViewModel : ObservableObject, IDisposable
{
    private readonly AppSettings _settings;
    private readonly IDialogs _dialogs;

    public HomelabViewModel(AppSettings settings, IDialogs dialogs)
    {
        _settings = settings;
        _dialogs = dialogs;
        var fixedAny = false;
        foreach (var c in settings.Services) fixedAny |= c.FixProxmoxType();
        if (fixedAny) { try { ProfileStore.Save(settings); } catch { } }
        foreach (var c in settings.Services) Services.Add(new ServiceTileViewModel(c, dialogs));
        Selected = Services.FirstOrDefault();
        _layoutLocked = settings.TilesLocked;
    }

    /// <summary>Locked: tiles stay put (clicks still open details). Unlocked: drag tiles anywhere.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LockText), nameof(HintText))]
    private bool _layoutLocked;
    public string LockText => LayoutLocked ? "Layout locked" : "Layout unlocked";
    public string HintText => LayoutLocked
        ? "Click a tile for details · right-click for options · unlock to move tiles"
        : "Drag tiles anywhere · click for details · right-click for options";
    partial void OnLayoutLockedChanged(bool value) { _settings.TilesLocked = value; Save(); }

    [RelayCommand]
    private void ToggleLock() => LayoutLocked = !LayoutLocked;

    /// <summary>Raised to put every tile back into automatic rows.</summary>
    public event Action? LayoutReset;

    [RelayCommand]
    private void AutoArrange()
    {
        foreach (var s in Services) { s.Config.X = null; s.Config.Y = null; }
        Save();
        LayoutReset?.Invoke();
    }

    public ObservableCollection<ServiceTileViewModel> Services { get; } = new();

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasSelected))] private ServiceTileViewModel? _selected;
    public bool HasSelected => Selected is not null;
    public event Action? DetailRequested;

    /// <summary>Opens a tile's detail page on the Homelab tab.</summary>
    [RelayCommand]
    private void OpenDetail(ServiceTileViewModel tile)
    {
        Selected = tile;
        DetailRequested?.Invoke();
    }
    public bool IsEmpty => Services.Count == 0;
    public string SummaryText
    {
        get
        {
            if (Services.Count == 0) return "";
            var down = Services.Count(s => s.Status == ServiceStatus.Down);
            var warn = Services.Count(s => s.Status == ServiceStatus.Warning);
            return $"{Services.Count(s => s.Status == ServiceStatus.Up)} up · {warn} warning · {down} down";
        }
    }

    private bool _started;

    public void Start()
    {
        if (_started) return;
        _started = true;
        foreach (var s in Services) Hook(s);
    }

    private void Hook(ServiceTileViewModel s)
    {
        s.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ServiceTileViewModel.Status)) OnPropertyChanged(nameof(SummaryText)); };
        s.Start();
    }

    private void Save()
    {
        _settings.Services = Services.Select(s => s.Config).ToList();
        try { ProfileStore.Save(_settings); } catch { }
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(SummaryText));
    }

    /// <summary>Adds services imported from another device (same Id = replace). Returns how many were added or updated.</summary>
    public int ImportServices(IEnumerable<ServiceConfig> configs)
    {
        var n = 0;
        foreach (var cfg in configs)
        {
            cfg.FixProxmoxType();
            var tile = new ServiceTileViewModel(cfg, _dialogs);
            var old = Services.FirstOrDefault(s => s.Config.Id == cfg.Id);
            if (old is not null)
            {
                var i = Services.IndexOf(old);
                old.Dispose();
                Services[i] = tile;
            }
            else Services.Add(tile);
            if (_started) Hook(tile);
            n++;
        }
        Save();
        Selected ??= Services.FirstOrDefault();
        return n;
    }

    [RelayCommand]
    private async Task AddService()
    {
        var cfg = await _dialogs.EditServiceAsync(null);
        if (cfg is null) return;
        var tile = new ServiceTileViewModel(cfg, _dialogs);
        Services.Add(tile);
        Save();
        if (_started) Hook(tile);
        Selected = tile;
    }

    [RelayCommand]
    private async Task EditService(ServiceTileViewModel tile)
    {
        var cfg = await _dialogs.EditServiceAsync(tile.Config);
        if (cfg is null) return;
        tile.Restart(cfg);
        Save();
    }

    [RelayCommand]
    private async Task RemoveService(ServiceTileViewModel tile)
    {
        if (!await _dialogs.ConfirmAsync("Remove service", $"Stop monitoring '{tile.Config.Name}'?", "Remove")) return;
        tile.Dispose();
        Services.Remove(tile);
        if (Selected == tile) Selected = Services.FirstOrDefault();
        Save();
    }

    [RelayCommand]
    private async Task RemoteDesktop(ServiceTileViewModel tile)
    {
        var cfg = tile.Config;
        var err = await Task.Run(() => RdpLauncher.Launch(cfg, ProfileStore.Unprotect(cfg.ProtectedSecret)));
        if (err is not null) await _dialogs.ShowTextAsync("Remote Desktop", err);
    }

    [RelayCommand]
    private void ShowStatus(ServiceTileViewModel tile) => _dialogs.ShowStatusWindow(tile);

    [RelayCommand]
    private async Task CustomizeTile(ServiceTileViewModel tile)
    {
        if (!await _dialogs.CustomizeTileAsync(tile)) return;
        tile.LayoutChanged();
        Save();
    }

    /// <summary>Live reorder while a tile is being dragged.</summary>
    public void MoveTo(ServiceTileViewModel tile, int index)
    {
        var i = Services.IndexOf(tile);
        if (i < 0 || index < 0 || index >= Services.Count || i == index) return;
        Services.Move(i, index);
    }

    public void DragFinished() => Save();
    public void SaveLayout() => Save();

    public void Dispose()
    {
        foreach (var s in Services) s.Dispose();
    }
}

public static class HomelabIcons
{
    // NAS: box with drive bays
    private static readonly Geometry Nas = StreamGeometry.Parse(
        "F0 M4 2h16a1 1 0 0 1 1 1v18a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1V3a1 1 0 0 1 1-1z M6 5v4h12V5z M6 11v4h12v-4z M6 18v1.5h2V18z M10 18v1.5h2V18z");
    // Play button in a rounded square
    private static readonly Geometry Media = StreamGeometry.Parse(
        "F0 M5 3h14a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2z M9.5 7.5v9l7-4.5z");
    // Tower server
    private static readonly Geometry Tower = StreamGeometry.Parse(
        "F0 M7 2h10a1 1 0 0 1 1 1v18a1 1 0 0 1-1 1H7a1 1 0 0 1-1-1V3a1 1 0 0 1 1-1z M9 5v2h6V5z M9 8.5v2h6v-2z M11 16.5a1.5 1.5 0 1 0 2 0 1.5 1.5 0 1 0-2 0z");
    // Globe
    private static readonly Geometry Globe = StreamGeometry.Parse(
        "F0 M12 2a10 10 0 1 1 0 20 10 10 0 0 1 0-20z M12 4c-1.2 1.6-2 4.4-2 8s.8 6.4 2 8c1.2-1.6 2-4.4 2-8s-.8-6.4-2-8z M4.2 11h15.6v2H4.2z");
    // Radar / ping waves
    private static readonly Geometry Ping = StreamGeometry.Parse(
        "M12 10a2 2 0 1 1 0 4 2 2 0 0 1 0-4z M6.3 6.3l1.4 1.4a6 6 0 0 0 0 8.6l-1.4 1.4a8 8 0 0 1 0-11.4z M17.7 6.3a8 8 0 0 1 0 11.4l-1.4-1.4a6 6 0 0 0 0-8.6z " +
        "M3.5 3.5l1.4 1.4a10 10 0 0 0 0 14.2l-1.4 1.4a12 12 0 0 1 0-17z M20.5 3.5a12 12 0 0 1 0 17l-1.4-1.4a10 10 0 0 0 0-14.2z");
    // Router: box with antennas-free front ports and status LEDs
    private static readonly Geometry Router = StreamGeometry.Parse(
        "F0 M3 9h18a1 1 0 0 1 1 1v6a1 1 0 0 1-1 1H3a1 1 0 0 1-1-1v-6a1 1 0 0 1 1-1z M5 12v2h2v-2z M8.5 12v2h2v-2z M12 12v2h2v-2z M15.5 12v2h2v-2z M19 12.25a.75.75 0 1 0 0 1.5.75.75 0 0 0 0-1.5z " +
        "M7 18h2v2H7z M15 18h2v2h-2z M11 4h2v5h-2z");
    // Mesh VPN: four connected nodes
    private static readonly Geometry Mesh = StreamGeometry.Parse(
        "M6 2.5a2.5 2.5 0 1 1 0 5 2.5 2.5 0 0 1 0-5z M18 2.5a2.5 2.5 0 1 1 0 5 2.5 2.5 0 0 1 0-5z M6 16.5a2.5 2.5 0 1 1 0 5 2.5 2.5 0 0 1 0-5z M18 16.5a2.5 2.5 0 1 1 0 5 2.5 2.5 0 0 1 0-5z " +
        "M8.5 4.3h7v1.4h-7z M8.5 18.3h7v1.4h-7z M5.3 7.5h1.4v9H5.3z M17.3 7.5h1.4v9h-1.4z M7.2 6.6l1-1 8.6 8.6 0 0-1 1z");
    // Plug
    private static readonly Geometry Plug = StreamGeometry.Parse(
        "M8 2h2v5H8z M14 2h2v5h-2z M6 7h12v4a6 6 0 0 1-5 5.9V22h-2v-5.1A6 6 0 0 1 6 11z");

    public static Geometry For(ServiceType t) => t switch
    {
        ServiceType.Synology => Nas,
        ServiceType.Jellyfin => Media,
        ServiceType.MikroTik => Router,
        ServiceType.Tailscale => Mesh,
        ServiceType.ServerExporter or ServiceType.Proxmox => Tower,
        ServiceType.Http => Globe,
        ServiceType.Ping => Ping,
        ServiceType.WindowsWmi => Tower,
        _ => Plug,
    };

    private static Color C(ServiceType t) => t switch
    {
        ServiceType.Proxmox => Color.FromRgb(0xE5, 0x70, 0x00),
        ServiceType.Synology => Color.FromRgb(0x4F, 0xA3, 0xF7),
        ServiceType.Jellyfin => Color.FromRgb(0xAA, 0x5C, 0xC3),
        ServiceType.MikroTik => Color.FromRgb(0xE5, 0x5B, 0x5B),
        ServiceType.Tailscale => Color.FromRgb(0xE8, 0xE8, 0xE8),
        ServiceType.ServerExporter or ServiceType.WindowsWmi => Color.FromRgb(0x7E, 0x8C, 0xE0),
        ServiceType.Http => Color.FromRgb(0x81, 0xC7, 0x84),
        ServiceType.Ping => Color.FromRgb(0xFF, 0xB7, 0x4D),
        _ => Color.FromRgb(0x90, 0xA4, 0xAE),
    };

    public static IBrush Accent(ServiceType t) => new SolidColorBrush(C(t)).ToImmutable();
    public static IBrush AccentDim(ServiceType t) { var c = C(t); return new SolidColorBrush(Color.FromArgb(0x30, c.R, c.G, c.B)).ToImmutable(); }
}
