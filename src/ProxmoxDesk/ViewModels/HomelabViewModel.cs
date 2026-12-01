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

    public ServiceTileViewModel(ServiceConfig config) => Config = config;

    public ServiceConfig Config { get; private set; }
    public ObservableCollection<TileRow> Rows { get; } = new();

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
                try { snap = await monitor.PollAsync(cts.Token); }
                catch (OperationCanceledException) { break; }
                catch (Exception ex) { snap = ServiceSnapshot.Down(ex.Message); }
                if (cts.IsCancellationRequested) break;
                Dispatcher.UIThread.Post(() => Apply(snap));
                try { await Task.Delay(TimeSpan.FromSeconds(Math.Max(3, Config.IntervalSeconds)), cts.Token); }
                catch (OperationCanceledException) { break; }
            }
        });
    }

    public void Restart(ServiceConfig config)
    {
        Config = config;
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
    }

    /// <summary>Re-applies the layout after Customize, without restarting the monitor.</summary>
    public void LayoutChanged()
    {
        OnPropertyChanged(string.Empty);
        ShowRows();
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts = null;
        _monitor?.Dispose();
        _monitor = null;
    }

    public void Dispose() => Stop();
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
        foreach (var c in settings.Services) Services.Add(new ServiceTileViewModel(c));
    }

    public ObservableCollection<ServiceTileViewModel> Services { get; } = new();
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

    [RelayCommand]
    private async Task AddService()
    {
        var cfg = await _dialogs.EditServiceAsync(null);
        if (cfg is null) return;
        var tile = new ServiceTileViewModel(cfg);
        Services.Add(tile);
        Save();
        if (_started) Hook(tile);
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
    // Plug
    private static readonly Geometry Plug = StreamGeometry.Parse(
        "M8 2h2v5H8z M14 2h2v5h-2z M6 7h12v4a6 6 0 0 1-5 5.9V22h-2v-5.1A6 6 0 0 1 6 11z");

    public static Geometry For(ServiceType t) => t switch
    {
        ServiceType.Synology => Nas,
        ServiceType.Jellyfin => Media,
        ServiceType.MikroTik => Router,
        ServiceType.ServerExporter => Tower,
        ServiceType.Http => Globe,
        ServiceType.Ping => Ping,
        ServiceType.WindowsWmi => Tower,
        _ => Plug,
    };

    private static Color C(ServiceType t) => t switch
    {
        ServiceType.Synology => Color.FromRgb(0x4F, 0xA3, 0xF7),
        ServiceType.Jellyfin => Color.FromRgb(0xAA, 0x5C, 0xC3),
        ServiceType.MikroTik => Color.FromRgb(0xE5, 0x5B, 0x5B),
        ServiceType.ServerExporter or ServiceType.WindowsWmi => Color.FromRgb(0x7E, 0x8C, 0xE0),
        ServiceType.Http => Color.FromRgb(0x81, 0xC7, 0x84),
        ServiceType.Ping => Color.FromRgb(0xFF, 0xB7, 0x4D),
        _ => Color.FromRgb(0x90, 0xA4, 0xAE),
    };

    public static IBrush Accent(ServiceType t) => new SolidColorBrush(C(t)).ToImmutable();
    public static IBrush AccentDim(ServiceType t) { var c = C(t); return new SolidColorBrush(Color.FromArgb(0x30, c.R, c.G, c.B)).ToImmutable(); }
}
