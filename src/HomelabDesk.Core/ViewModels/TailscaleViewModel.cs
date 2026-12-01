using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProxmoxDesk.Services.Homelab;

namespace ProxmoxDesk.ViewModels;

public sealed partial class TsDeviceRow : ObservableObject
{
    public TsDeviceRow(TailscaleDevice d) => Update(d);
    public TailscaleDevice Device { get; private set; } = null!;
    public string Key => Device.Ip.Length > 0 ? Device.Ip : Device.Name;

    [ObservableProperty] private string _pingResult = "";
    [ObservableProperty] private bool _isPinging;

    public string Name => Device.Name;
    public string Ip => Device.Ip;
    public string Os => Device.Os;
    public string User => Device.Tags.Length > 0 ? Device.Tags : Device.User;
    public string ConnText => TailscaleMonitor.ConnText(Device);
    public string PathText => Device.Connection == TsConnection.Direct ? Device.Path.Replace("direct ", "") : Device.Path;
    public string LastSeenText => Device.Online ? "now" : Device.LastSeen is { } t ? Ago(t) : "";
    public string TrafficText => Device.RxBytes + Device.TxBytes > 0 ? $"↓ {Format.Bytes(Device.RxBytes)}  ↑ {Format.Bytes(Device.TxBytes)}" : "";
    public string Extras => string.Join(" · ", new[]
    {
        Device.IsExitNode ? "exit node (in use)" : Device.OffersExitNode ? "exit node" : "",
        Device.UpdateAvailable ? "update available" : "",
        Device.KeyExpires is { } e && e - DateTime.Now < TimeSpan.FromDays(14) ? $"key expires {e:yyyy-MM-dd}" : "",
        Device.Authorized ? "" : "needs approval",
        Device.Version.Length > 0 ? "v" + Device.Version : "",
    }.Where(x => x.Length > 0));
    public IBrush DotBrush => Device.Connection switch
    {
        TsConnection.Offline => Brushes.IndianRed,
        TsConnection.Relayed => Brushes.Gold,
        TsConnection.Self => new SolidColorBrush(Color.FromRgb(0xFF, 0x8A, 0x1E)),
        _ => Brushes.LimeGreen,
    };
    public IBrush ConnBrush => Device.Connection switch
    {
        TsConnection.Offline => Brushes.IndianRed,
        TsConnection.Relayed => Brushes.Gold,
        TsConnection.Direct => Brushes.LimeGreen,
        _ => new SolidColorBrush(Color.FromRgb(0x8A, 0x93, 0xA0)),
    };

    public void Update(TailscaleDevice d)
    {
        Device = d;
        OnPropertyChanged(string.Empty);
    }

    internal static string Ago(DateTime t)
    {
        var d = DateTime.Now - t;
        if (d < TimeSpan.FromMinutes(1)) return "just now";
        if (d < TimeSpan.FromHours(1)) return $"{d.TotalMinutes:0} min ago";
        if (d < TimeSpan.FromDays(1)) return $"{d.TotalHours:0} h ago";
        if (d < TimeSpan.FromDays(60)) return $"{d.TotalDays:0} days ago";
        return t.ToString("yyyy-MM-dd");
    }
}

public sealed class TsUserRow
{
    public TsUserRow(TailscaleUser u) => U = u;
    public TailscaleUser U { get; }
    public string Name => U.Name.Length > 0 ? U.Name : U.Login;
    public string Login => U.Login;
    public string Role => U.Role;
    public string Status => U.Status;
    public string DevicesText => U.Devices == 1 ? "1 device" : $"{U.Devices} devices";
    public string LastSeenText => U.LastSeen is { } t ? TsDeviceRow.Ago(t) : "";
}

/// <summary>Tailscale detail page: device list with filters and ping, and the account's users.</summary>
public sealed partial class TailscaleViewModel : ObservableObject
{
    private readonly IDialogs _dialogs;
    private TailscaleData? _data;
    private readonly Dictionary<string, TsDeviceRow> _rows = new();

    public TailscaleViewModel(IDialogs dialogs) => _dialogs = dialogs;

    public static readonly string[] Filters = { "All", "Online", "Offline", "Relayed", "Direct" };

    public ObservableCollection<TsDeviceRow> Devices { get; } = new();
    public ObservableCollection<TsUserRow> Users { get; } = new();

    [ObservableProperty] private string _filter = "All";
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private string _pingOutput = "";
    [ObservableProperty] private string _pingTitle = "";
    [ObservableProperty] private string _sourceText = "";
    [ObservableProperty] private string _allCount = "All";
    [ObservableProperty] private string _onlineCount = "Online";
    [ObservableProperty] private string _offlineCount = "Offline";
    [ObservableProperty] private string _relayedCount = "Relayed";
    [ObservableProperty] private string _directCount = "Direct";
    public bool HasPing => PingTitle.Length > 0;
    public bool HasUsers => Users.Count > 0;
    partial void OnPingTitleChanged(string value) => OnPropertyChanged(nameof(HasPing));

    public bool IsAll { get => Filter == "All"; set { if (value) Filter = "All"; } }
    public bool IsOnline { get => Filter == "Online"; set { if (value) Filter = "Online"; } }
    public bool IsOffline { get => Filter == "Offline"; set { if (value) Filter = "Offline"; } }
    public bool IsRelayed { get => Filter == "Relayed"; set { if (value) Filter = "Relayed"; } }
    public bool IsDirect { get => Filter == "Direct"; set { if (value) Filter = "Direct"; } }

    partial void OnFilterChanged(string value)
    {
        foreach (var n in new[] { nameof(IsAll), nameof(IsOnline), nameof(IsOffline), nameof(IsRelayed), nameof(IsDirect) }) OnPropertyChanged(n);
        Rebuild();
    }
    partial void OnSearchChanged(string value) => Rebuild();

    public void Update(TailscaleData d)
    {
        _data = d;
        foreach (var dev in d.Devices)
        {
            var key = dev.Ip.Length > 0 ? dev.Ip : dev.Name;
            if (_rows.TryGetValue(key, out var r)) r.Update(dev); else _rows[key] = new TsDeviceRow(dev);
        }
        foreach (var gone in _rows.Keys.Except(d.Devices.Select(x => x.Ip.Length > 0 ? x.Ip : x.Name)).ToList()) _rows.Remove(gone);

        var peers = d.Devices.Where(x => x.Connection != TsConnection.Self).ToList();
        AllCount = $"All {d.Devices.Count}";
        OnlineCount = $"Online {peers.Count(x => x.Online)}";
        OfflineCount = $"Offline {peers.Count(x => !x.Online)}";
        RelayedCount = $"Relayed {peers.Count(x => x.Connection == TsConnection.Relayed)}";
        DirectCount = $"Direct {peers.Count(x => x.Connection == TsConnection.Direct)}";
        SourceText = (d.HasLocal, d.HasApi) switch
        {
            (true, true) => $"Live state from the Tailscale client on {Services.Platform.ThisDevice}, plus the whole account from the Tailscale API.",
            (true, false) => $"Live state from the Tailscale client on {Services.Platform.ThisDevice}. Add an API access token (Edit) to also see all users, key expiry and updates.",
            _ => Services.Platform.IsMobile ? "From the Tailscale API (phones can't read the Tailscale app's live state), so direct/relayed isn't known." : "From the Tailscale API only (no Tailscale client on this PC), so direct/relayed isn't known.",
        };

        var users = d.Users.OrderBy(u => u.Name).ToList();
        if (users.Count != Users.Count || users.Where((u, i) => Users[i].Login != u.Login || Users[i].U.Devices != u.Devices || Users[i].U.Status != u.Status).Any())
        {
            Users.Clear();
            foreach (var u in users) Users.Add(new TsUserRow(u));
            OnPropertyChanged(nameof(HasUsers));
        }
        Rebuild();
    }

    private bool Matches(TsDeviceRow r)
    {
        var d = r.Device;
        var ok = Filter switch
        {
            "Online" => d.Online,
            "Offline" => !d.Online,
            "Relayed" => d.Connection == TsConnection.Relayed,
            "Direct" => d.Connection == TsConnection.Direct,
            _ => true,
        };
        if (!ok) return false;
        var q = Search.Trim();
        return q.Length == 0 || d.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || d.Ip.Contains(q) || d.Os.Contains(q, StringComparison.OrdinalIgnoreCase)
               || d.User.Contains(q, StringComparison.OrdinalIgnoreCase) || d.Tags.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    private void Rebuild()
    {
        var want = _rows.Values.Where(Matches)
            .OrderBy(r => r.Device.Connection == TsConnection.Self ? 0 : r.Device.Online ? 1 : 2)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
        // Update in place so the list doesn't jump while you read it.
        for (int i = 0; i < want.Count; i++)
        {
            if (i < Devices.Count && ReferenceEquals(Devices[i], want[i])) continue;
            var at = Devices.IndexOf(want[i]);
            if (at > i) Devices.Move(at, i);
            else if (at < 0) Devices.Insert(i, want[i]);
        }
        while (Devices.Count > want.Count) Devices.RemoveAt(Devices.Count - 1);
    }

    [RelayCommand]
    private async Task Ping(TsDeviceRow row)
    {
        var target = row.Ip.Length > 0 ? row.Ip : row.Name;
        row.IsPinging = true;
        row.PingResult = "pinging…";
        PingTitle = $"tailscale ping {row.Name} ({target})";
        PingOutput = "…";
        var output = await TailscaleMonitor.PingAsync(target);
        PingOutput = output;
        var last = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault(l => l.Contains("pong", StringComparison.OrdinalIgnoreCase) || l.Contains("reply", StringComparison.OrdinalIgnoreCase));
        row.PingResult = last is null ? "no answer" : Summarize(last);
        row.IsPinging = false;
    }

    /// <summary>"pong from st50 (100.64.0.5) via DERP(fra) in 31ms" → "31ms via DERP(fra)".</summary>
    private static string Summarize(string line)
    {
        var via = line.IndexOf(" via ", StringComparison.Ordinal);
        var inAt = line.LastIndexOf(" in ", StringComparison.Ordinal);
        if (via > 0 && inAt > via) return $"{line[(inAt + 4)..].Trim()} via {line[(via + 5)..inAt].Trim()}";
        var colon = line.LastIndexOf(':');
        return colon > 0 ? line[(colon + 1)..].Trim() : line.Trim();
    }

    [RelayCommand] private Task CopyIp(TsDeviceRow row) => _dialogs.SetClipboardTextAsync(row.Ip);
    [RelayCommand] private Task CopyName(TsDeviceRow row) => _dialogs.SetClipboardTextAsync(row.Device.DnsName.Length > 0 ? row.Device.DnsName : row.Name);
    [RelayCommand] private void ClearPing() { PingTitle = ""; PingOutput = ""; }
}
