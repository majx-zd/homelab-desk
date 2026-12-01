using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProxmoxDesk.Api;
using ProxmoxDesk.Vnc;

namespace ProxmoxDesk.ViewModels;

public partial class MainViewModel : ObservableObject, IAsyncDisposable
{
    public const int TabOverview = 0, TabSummary = 1, TabConsole = 2, TabSnapshots = 3, TabConfig = 4;

    private readonly ProxmoxClient _client;
    private readonly IDialogs _dialogs;
    private readonly DispatcherTimer _timer;
    private readonly Dictionary<string, ResourceViewModel> _items = new();
    private bool _refreshing;
    private CancellationTokenSource? _detailsCts;

    private readonly Services.AppSettings _settings;

    public MainViewModel(ProxmoxClient client, IDialogs dialogs, Services.AppSettings settings)
    {
        _client = client;
        Services.Homelab.ProxmoxMonitor.Session = client;
        _dialogs = dialogs;
        _settings = settings;
        var refreshSeconds = settings.RefreshSeconds;
        Homelab = new HomelabViewModel(settings, dialogs);
        Homelab.DetailRequested += () => View = 1;
        LoadTileConfig();
        Root = new ResourceViewModel("datacenter", ResourceKind.Datacenter);
        Root.SetAggregate("Datacenter", 0, 0, 0, 0, 0, 0, "online");
        Tree.Add(Root);
        SelectedItem = Root;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(Math.Max(1, refreshSeconds)) };
        _timer.Tick += async (_, _) => await RefreshAsync();
    }

    public string ConnectionText => $"{_client.UserDisplay}  @  {_client.Host}:{_client.Port}";
    public ResourceViewModel Root { get; }
    public ObservableCollection<ResourceViewModel> Tree { get; } = new();
    public ObservableCollection<ResourceViewModel> Guests { get; } = new();
    public ObservableCollection<ResourceViewModel> Storages { get; } = new();
    public ObservableCollection<PveTask> Tasks { get; } = new();
    public ObservableCollection<Snapshot> Snapshots { get; } = new();
    public ObservableCollection<KeyValueEntry> Config { get; } = new();
    public ObservableCollection<KeyValueEntry> Info { get; } = new();

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasSelection))] private ResourceViewModel? _selectedItem;
    [ObservableProperty] private ResourceViewModel? _tableSelection;
    [ObservableProperty] private PveTask? _selectedTask;
    [ObservableProperty] private Snapshot? _selectedSnapshot;
    [ObservableProperty] private int _selectedTab;
    [ObservableProperty] private string _statusMessage = "Connecting…";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _pveVersion = "";

    // console
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsConsoleConnected), nameof(IsVncConnected))] private RfbClient? _consoleClient;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsConsoleConnected), nameof(IsTerminalConnected))] private Terminal.TermSession? _terminalSession;
    /// <summary>0 = text terminal (copy and paste), 1 = graphical VNC. Containers and node shells only; VMs always use VNC.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowVncEncoding))] private int _consoleKind;

    /// <summary>The encoding picker only matters for VNC (VMs always, containers and nodes in Graphical mode).</summary>
    public bool ShowVncEncoding => SelectedItem is { IsQemu: true } || ConsoleKind == 1;
    /// <summary>0 = Auto (Tight/JPEG), 1 = Lossless (ZRLE), 2 = Raw.</summary>
    [ObservableProperty] private int _consoleEncoding;
    public bool IsVncConnected => ConsoleClient is not null;
    public bool IsTerminalConnected => TerminalSession is not null;
    [ObservableProperty] private string _consoleStatus = "Not connected. Select a running VM or container and press Connect.";
    [ObservableProperty] private string _consoleTitle = "";
    private ResourceViewModel? _consoleTarget;

    public bool HasSelection => SelectedItem is not null;

    public HomelabViewModel Homelab { get; }

    /// <summary>Top-level view: 0 = Overview (homelab tiles), 1 = Homelab (detail per service), 2 = Proxmox.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowOverview), nameof(ShowHomelab), nameof(ShowProxmox))] private int _view;
    public bool ShowOverview { get => View == 0; set { if (value) View = 0; else OnPropertyChanged(); } }
    public bool ShowHomelab { get => View == 1; set { if (value) View = 1; else OnPropertyChanged(); } }
    public bool ShowProxmox { get => View == 2; set { if (value) View = 2; else OnPropertyChanged(); } }
    public bool IsConsoleConnected => ConsoleClient is not null || TerminalSession is not null;

    // ------------------------------------------------------------ lifecycle

    public async Task StartAsync()
    {
        try { PveVersion = "Proxmox VE " + await _client.GetVersionAsync(); } catch { }
        Homelab.Start();
        await RefreshAsync();
        _timer.Start();
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            var resources = await _client.GetResourcesAsync();
            ApplyResources(resources);

            var tasks = await _client.GetClusterTasksAsync();
            SyncTasks(tasks);

            await RefreshNodeStatusesAsync();
            BuildTiles();
            TickDetails();
            _ = RefreshHardwareAsync();

            if (StatusMessage.StartsWith("Connecting") || StatusMessage.StartsWith("Connection lost") || StatusMessage.StartsWith("Updated"))
                StatusMessage = $"Updated {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex)
        {
            StatusMessage = "Connection lost: " + ex.Message;
        }
        finally { _refreshing = false; }
    }

    private void ApplyResources(List<ClusterResource> resources)
    {
        // the tree clears its selection when the selected row is removed or moves to another node (deleted, migrated)
        var previous = SelectedItem;
        var seen = new HashSet<string>();
        var nodes = new List<ResourceViewModel>();
        var byNode = new Dictionary<string, List<ResourceViewModel>>();

        foreach (var r in resources)
        {
            var kind = r.Type switch
            {
                "node" => ResourceKind.Node,
                "qemu" => ResourceKind.Qemu,
                "lxc" => ResourceKind.Lxc,
                "storage" => ResourceKind.Storage,
                _ => (ResourceKind?)null,
            };
            if (kind is null) continue;

            if (!_items.TryGetValue(r.Id, out var vm))
                _items[r.Id] = vm = new ResourceViewModel(r.Id, kind.Value) { IsExpanded = kind == ResourceKind.Node };
            vm.Update(r);
            seen.Add(r.Id);

            if (kind == ResourceKind.Node) nodes.Add(vm);
            else if (r.Node is not null)
            {
                if (!byNode.TryGetValue(r.Node, out var list)) byNode[r.Node] = list = new();
                list.Add(vm);
            }
        }

        foreach (var gone in _items.Keys.Where(k => !seen.Contains(k)).ToList())
            _items.Remove(gone);

        nodes.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        Sync(Root.Children, nodes);
        foreach (var n in nodes)
        {
            var children = byNode.TryGetValue(n.Name, out var l) ? l : new();
            children.Sort(CompareChildren);
            Sync(n.Children, children);
        }

        var guests = _items.Values.Where(v => v.IsGuest).OrderBy(v => v.VmId).ToList();
        var storages = _items.Values.Where(v => v.IsStorage).OrderBy(v => v.Node).ThenBy(v => v.Name).ToList();
        if (SelectedItem is { IsNode: true } sn)
        {
            guests = guests.Where(g => g.Node == sn.Name).ToList();
            storages = storages.Where(s => s.Node == sn.Name).ToList();
        }
        Sync(Guests, guests);
        Sync(Storages, storages);

        foreach (var n in nodes)
        {
            var ng = _items.Values.Where(v => v.IsGuest && v.Node == n.Name).ToList();
            n.OverrideNet(ng.Sum(g => g.NetInRate), ng.Sum(g => g.NetOutRate));
        }

        // datacenter aggregates
        var online = nodes.Where(n => n.IsRunning).ToList();
        var allGuests = _items.Values.Where(v => v.IsGuest && !v.IsTemplate).ToList();
        var allStorage = _items.Values.Where(v => v.IsStorage).GroupBy(s => s.Shared ? s.Name : s.Id).Select(g => g.First()).ToList();
        Root.SetAggregate("Datacenter",
            online.Sum(n => n.Cpu * n.MaxCpu) / Math.Max(1, online.Sum(n => n.MaxCpu)), online.Sum(n => n.MaxCpu),
            online.Sum(n => n.Mem), online.Sum(n => n.MaxMem),
            allStorage.Sum(s => s.Disk), allStorage.Sum(s => s.MaxDisk), "online",
            nodes.Sum(n => n.NetInRate), nodes.Sum(n => n.NetOutRate), nodes.Count == 0 ? 0 : nodes.Max(n => n.Uptime));
        Root.Summary =
            $"Nodes {online.Count}/{nodes.Count} online  ·  " +
            $"VMs {allGuests.Count(g => g.IsQemu && g.IsRunning)}/{allGuests.Count(g => g.IsQemu)} running  ·  " +
            $"Containers {allGuests.Count(g => !g.IsQemu && g.IsRunning)}/{allGuests.Count(g => !g.IsQemu)} running";

        var want = previous is null ? null
            : previous.IsDatacenter ? previous
            : _items.TryGetValue(previous.Id, out var still) ? still : Root;
        if (want is not null && !ReferenceEquals(SelectedItem, want))
            SelectedItem = want;
        else
            RefreshInfo();
    }

    private static int CompareChildren(ResourceViewModel a, ResourceViewModel b)
    {
        static int Rank(ResourceViewModel v) => v.Kind switch { ResourceKind.Qemu or ResourceKind.Lxc => 0, _ => 1 };
        var r = Rank(a).CompareTo(Rank(b));
        if (r != 0) return r;
        return a.IsGuest ? a.VmId.CompareTo(b.VmId) : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Make <paramref name="target"/> match <paramref name="desired"/> with minimal changes so selection survives.</summary>
    private static void Sync<T>(ObservableCollection<T> target, IList<T> desired) where T : class
    {
        var keep = new HashSet<T>(desired);
        for (int i = target.Count - 1; i >= 0; i--)
            if (!keep.Contains(target[i])) target.RemoveAt(i);
        for (int i = 0; i < desired.Count; i++)
        {
            if (i < target.Count && ReferenceEquals(target[i], desired[i])) continue;
            var idx = target.IndexOf(desired[i]);
            if (idx >= 0) target.Move(idx, i);
            else target.Insert(i, desired[i]);
        }
    }

    private void SyncTasks(List<PveTask> tasks)
    {
        var top = tasks.OrderByDescending(t => t.StartTime).Take(50).ToList();
        if (Tasks.Count == top.Count && Tasks.Zip(top).All(p => p.First.Upid == p.Second.Upid && p.First.Status == p.Second.Status))
            return;
        var selected = SelectedTask?.Upid;
        Tasks.Clear();
        foreach (var t in top) Tasks.Add(t);
        SelectedTask = Tasks.FirstOrDefault(t => t.Upid == selected);
    }

    // ------------------------------------------------------------ selection

    partial void OnTableSelectionChanged(ResourceViewModel? value)
    {
        if (value is not null) SelectedItem = value;
    }

    partial void OnSelectedItemChanged(ResourceViewModel? value)
    {
        OnPropertyChanged(nameof(ShowVncEncoding));
        OnPropertyChanged(nameof(ShowResolution));
        TableSelection = null;
        if (value is null) return;
        // keep the current tab if the new item has it, else fall back to its first tab
        bool allowed = SelectedTab switch
        {
            TabOverview => value.IsNodeOrDatacenter,
            TabSummary => true,
            TabConsole => value.HasConsole,
            TabSnapshots or TabConfig or TabBackups => value.IsGuest,
            TabFirewall => !value.IsStorage,
            TabHa or TabReplication or TabCeph => value.IsDatacenter,
            _ => false,
        };
        if (!allowed) SelectedTab = value.IsNodeOrDatacenter ? TabOverview : TabSummary;
        else _ = LoadTabAsync(SelectedTab);
        BuildTiles();
        if (value.IsNodeOrDatacenter)
        {
            // re-filter the tables for this scope
            var guests = _items.Values.Where(v => v.IsGuest && (value.IsDatacenter || v.Node == value.Name)).OrderBy(v => v.VmId).ToList();
            var storages = _items.Values.Where(v => v.IsStorage && (value.IsDatacenter || v.Node == value.Name)).OrderBy(v => v.Node).ThenBy(v => v.Name).ToList();
            Sync(Guests, guests);
            Sync(Storages, storages);
        }
        _ = LoadDetailsAsync(value);
    }

    private NodeStatus? _nodeStatus;

    private async Task LoadDetailsAsync(ResourceViewModel item)
    {
        _detailsCts?.Cancel();
        var cts = _detailsCts = new CancellationTokenSource();
        Snapshots.Clear();
        Config.Clear();
        _nodeStatus = null;
        _agentInfo = new();
        HourCards.Clear();
        OnPropertyChanged(nameof(HasHourCards));
        HourMessage = "";
        _rrdFor = null;
        RefreshHostCard();
        _ = LoadHourAsync(item, cts.Token);
        _ = LoadAgentInfoAsync(item, cts.Token);
        RefreshInfo();
        try
        {
            if (item.IsGuest && item.Node is { } node)
            {
                var cfg = await _client.GetGuestConfigAsync(node, item.ApiType, item.VmId, cts.Token);
                if (cts.IsCancellationRequested) return;
                foreach (var kv in cfg) Config.Add(kv);
                await LoadSnapshotsAsync(item, cts.Token);
            }
            else if (item.IsNode && item.IsRunning)
            {
                _nodeStatus = await _client.GetNodeStatusAsync(item.Name, cts.Token);
                if (cts.IsCancellationRequested) return;
                RefreshInfo();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested) StatusMessage = ex.Message;
        }
    }

    private async Task LoadSnapshotsAsync(ResourceViewModel item, CancellationToken ct = default)
    {
        if (item.Node is null) return;
        var snaps = await _client.GetSnapshotsAsync(item.Node, item.ApiType, item.VmId, ct);
        if (ct.IsCancellationRequested || !ReferenceEquals(item, SelectedItem)) return;
        Snapshots.Clear();
        // current state last, the rest newest first
        foreach (var s in snaps.Where(s => !s.IsCurrent).OrderByDescending(s => s.SnapTime ?? 0)) Snapshots.Add(s);
        foreach (var s in snaps.Where(s => s.IsCurrent)) Snapshots.Add(s);
    }

    private void RefreshInfo()
    {
        var item = SelectedItem;
        var list = new List<KeyValueEntry>();
        if (item is null) { Info.Clear(); return; }

        void Add(string k, string? v) { if (!string.IsNullOrWhiteSpace(v)) list.Add(new KeyValueEntry(k, v)); }

        switch (item.Kind)
        {
            case ResourceKind.Datacenter:
                Add("Version", PveVersion);
                Add("Server", $"{_client.Host}:{_client.Port}");
                Add("Logged in as", _client.UserDisplay);
                Add("Overview", Root.Summary);
                break;
            case ResourceKind.Node:
                Add("Status", item.Status);
                Add("Uptime", item.UptimeText);
                if (_nodeStatus is { } ns)
                {
                    Add("PVE version", ns.PveVersion);
                    Add("Kernel", ns.KernelVersion);
                    if (ns.CpuInfo is { } ci) Add("CPU", $"{ci.Model}  ({ci.Cpus} threads, {ci.Sockets} socket{(ci.Sockets == 1 ? "" : "s")})");
                    if (ns.LoadAvg is { } la) Add("Load average", string.Join("  ", la));
                    if (ns.Memory is { } m) Add("RAM", $"{Format.Bytes(m.Used)} / {Format.Bytes(m.Total)}");
                    if (ns.Swap is { Total: > 0 } sw) Add("Swap", $"{Format.Bytes(sw.Used)} / {Format.Bytes(sw.Total)}");
                    if (ns.RootFs is { } rf) Add("Root FS", $"{Format.Bytes(rf.Used)} / {Format.Bytes(rf.Total)}");
                }
                break;
            case ResourceKind.Qemu or ResourceKind.Lxc:
                Add("Status", item.StatusText);
                Add("VMID", item.VmId.ToString());
                Add("Node", item.Node);
                Add("Type", item.KindText);
                Add("Uptime", item.UptimeText);
                Add("CPUs", item.MaxCpu.ToString("0"));
                Add("Memory", Format.Bytes(item.MaxMem));
                Add("Boot disk", item.MaxDisk > 0 ? Format.Bytes(item.MaxDisk) : null);
                Add("HA state", item.HaState);
                Add("Pool", item.Pool);
                Add("Tags", item.Tags?.Replace(";", ", "));
                Add("Lock", item.Lock);
                foreach (var kv in _agentInfo) list.Add(kv);
                break;
            case ResourceKind.Storage:
                Add("Status", item.Status);
                Add("Node", item.Node);
                Add("Type", item.PluginType);
                Add("Content", item.Content?.Replace(",", ", "));
                Add("Shared", item.Shared ? "yes" : "no");
                Add("Usage", item.DiskText);
                break;
        }

        if (Info.Count == list.Count && Info.Zip(list).All(p => p.First.Key == p.Second.Key && p.First.Value == p.Second.Value))
            return;
        Info.Clear();
        foreach (var kv in list) Info.Add(kv);
    }

    // ------------------------------------------------------------ actions

    private static readonly Dictionary<string, (string Label, bool Confirm)> GuestActions = new()
    {
        ["start"] = ("Start", false),
        ["shutdown"] = ("Shut down", true),
        ["stop"] = ("Stop (hard power-off)", true),
        ["reboot"] = ("Reboot", true),
        ["reset"] = ("Reset (hard)", true),
        ["suspend"] = ("Pause", false),
        ["resume"] = ("Resume", false),
    };

    [RelayCommand]
    private async Task GuestAction(string action)
    {
        if (SelectedItem is not { IsGuest: true, Node: { } node } g) return;
        if (!GuestActions.TryGetValue(action, out var a)) return;
        if (a.Confirm && !await _dialogs.ConfirmAsync(a.Label, $"{a.Label} {g.KindText.ToLower()} {g.VmId} ({g.Name})?", a.Label))
            return;
        await RunTaskAsync($"{a.Label} {g.VmId}", () => _client.GuestActionAsync(node, g.ApiType, g.VmId, action));
    }

    [RelayCommand]
    private async Task NodeAction(string action)
    {
        if (SelectedItem is not { IsNode: true } n) return;
        var label = action == "reboot" ? "Reboot node" : "Shut down node";
        if (!await _dialogs.ConfirmAsync(label,
                $"{label} '{n.Name}'?\n\nAll guests on this node will be stopped unless HA moves them. You will lose access to it until it comes back.",
                label))
            return;
        await RunTaskAsync($"{label} {n.Name}", () => _client.NodeActionAsync(n.Name, action));
    }

    private async Task RunTaskAsync(string label, Func<Task<string?>> run)
    {
        IsBusy = true;
        try
        {
            var upid = await run();
            StatusMessage = upid is null ? $"{label}: done" : $"{label}: task started";
            await Task.Delay(500);
            await RefreshAsync();
            if (upid is not null) SelectedTask = Tasks.FirstOrDefault(t => t.Upid == upid);
        }
        catch (Exception ex)
        {
            StatusMessage = $"{label} failed: {ex.Message}";
            await _dialogs.ShowTextAsync($"{label} failed", ex.Message);
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task ShowTaskLog(PveTask? task)
    {
        task ??= SelectedTask;
        if (task is null) return;
        try
        {
            var lines = await _client.GetTaskLogAsync(task.Node, task.Upid);
            await _dialogs.ShowTextAsync($"Task log: {task.Description} on {task.Node} ({task.StatusText})", string.Join(Environment.NewLine, lines));
        }
        catch (Exception ex) { StatusMessage = ex.Message; }
    }

    // ------------------------------------------------------------ snapshots

    [RelayCommand]
    private async Task TakeSnapshot()
    {
        if (SelectedItem is not { IsGuest: true, Node: { } node } g) return;
        var req = await _dialogs.PromptSnapshotAsync(g.IsQemu && g.IsRunning);
        if (req is null) return;
        await RunTaskAsync($"Snapshot '{req.Name}'", () => _client.CreateSnapshotAsync(node, g.ApiType, g.VmId, req.Name, req.Description, req.IncludeRam));
        await WaitAndReloadSnapshots(g);
    }

    [RelayCommand]
    private async Task RollbackSnapshot()
    {
        if (SelectedItem is not { IsGuest: true, Node: { } node } g || SelectedSnapshot is not { IsCurrent: false } s) return;
        if (!await _dialogs.ConfirmAsync("Roll back", $"Roll back {g.Name} to snapshot '{s.Name}'?\n\nAll changes since that snapshot will be lost.", "Roll back"))
            return;
        await RunTaskAsync($"Rollback to '{s.Name}'", () => _client.RollbackSnapshotAsync(node, g.ApiType, g.VmId, s.Name));
        await WaitAndReloadSnapshots(g);
    }

    [RelayCommand]
    private async Task DeleteSnapshot()
    {
        if (SelectedItem is not { IsGuest: true, Node: { } node } g || SelectedSnapshot is not { IsCurrent: false } s) return;
        if (!await _dialogs.ConfirmAsync("Delete snapshot", $"Delete snapshot '{s.Name}' of {g.Name}?", "Delete"))
            return;
        await RunTaskAsync($"Delete snapshot '{s.Name}'", () => _client.DeleteSnapshotAsync(node, g.ApiType, g.VmId, s.Name));
        await WaitAndReloadSnapshots(g);
    }

    [RelayCommand]
    private async Task ReloadSnapshots()
    {
        if (SelectedItem is { IsGuest: true } g)
        {
            try { await LoadSnapshotsAsync(g); } catch (Exception ex) { StatusMessage = ex.Message; }
        }
    }

    private async Task WaitAndReloadSnapshots(ResourceViewModel g)
    {
        // snapshot tasks run async on the server; poll a few times
        for (int i = 0; i < 10; i++)
        {
            await Task.Delay(1500);
            try { await LoadSnapshotsAsync(g); } catch { }
            await RefreshAsync();
            if (!Tasks.Any(t => t.IsRunning && t.Id == g.VmId.ToString())) break;
        }
    }

    // ------------------------------------------------------------ SSH

    private readonly Dictionary<string, SshTarget> _sshLast = new();

    /// <summary>Opens SSH to the selected node (its cluster IP) or guest (IP from the container or the guest agent).</summary>
    [RelayCommand]
    private async Task OpenSsh()
    {
        if (SelectedItem is not { } r || !(r.IsGuest || r.IsNode)) return;
        var key = r.IsNode ? "node/" + r.Name : $"{r.ApiType}/{r.VmId}";
        string? note = null;
        if (!_sshLast.TryGetValue(key, out var suggested))
        {
            string? ip;
            if (r.IsNode) ip = await _client.GetNodeIpAsync(r.Name) ?? _client.Host;
            else
            {
                ip = r.IsRunning ? await _client.GetGuestIpAsync(r.Node!, r.ApiType, r.VmId) : null;
                if (ip is null)
                    note = r.IsQemu
                        ? "Couldn't read the VM's IP (it needs the QEMU guest agent installed and enabled). Enter it yourself."
                        : "Couldn't read the container's IP. Enter it yourself.";
            }
            suggested = new SshTarget("root", ip ?? "", 22);
        }
        var t = await _dialogs.PromptSshAsync($"SSH to {r.Name}", suggested, note);
        if (t is null) return;
        _sshLast[key] = t;
        var err = Services.SshLauncher.Launch(t.User, t.Host, t.Port, $"SSH {r.Name}");
        if (err is not null) await _dialogs.ShowTextAsync("SSH", err);
        else StatusMessage = $"Opened SSH to {t.User}@{t.Host}";
    }

    // ------------------------------------------------------------ console

    [RelayCommand]
    private async Task OpenConsole()
    {
        if (SelectedItem is not { } g || !(g.IsGuest || g.IsNode)) return;
        SelectedTab = TabConsole;
        await CloseConsole();
        _consoleTarget = g;
        ConsoleTitle = g.IsNode ? $"shell on {g.Name}" : $"{g.VmId} ({g.Name})";
        ConsoleStatus = $"Connecting to {ConsoleTitle}…";
        try
        {
            VncProxyInfo proxy;
            string basePath;
            if (!g.IsQemu && ConsoleKind == 0)
            {
                // text terminal over termproxy (what the web UI's xterm.js uses)
                basePath = g.IsNode ? $"nodes/{g.Name}" : ProxmoxClient.GuestPath(g.Node!, g.ApiType, g.VmId);
                proxy = await _client.CreateTermProxyAsync(basePath);
                var tws = await _client.OpenVncWebSocketAsync(basePath, proxy);
                var term = await Terminal.TermSession.StartAsync(tws, proxy.User ?? _client.UserDisplay, proxy.Ticket, ConsoleTitle);
                term.Closed += err =>
                {
                    if (!ReferenceEquals(TerminalSession, term)) return;
                    TerminalSession = null;
                    ConsoleStatus = $"Terminal on {ConsoleTitle} closed" + (err is null ? "." : $": {err}");
                    _ = term.DisposeAsync();
                };
                TerminalSession = term;
                ConsoleStatus = Services.Platform.IsMobile
                    ? $"Terminal on {g.Name}  ·  tap for the keyboard, drag to scroll, long-press to copy or paste"
                    : $"Terminal on {g.Name}  ·  select to copy, right-click or Ctrl+Shift+V to paste";
                return;
            }
            if (g.IsNode)
            {
                proxy = await _client.CreateNodeShellAsync(g.Name);
                basePath = $"nodes/{g.Name}";
            }
            else
            {
                proxy = await _client.CreateVncProxyAsync(g.Node!, g.ApiType, g.VmId);
                basePath = ProxmoxClient.GuestPath(g.Node!, g.ApiType, g.VmId);
            }
            var ws = await _client.OpenVncWebSocketAsync(basePath, proxy);
            var rfb = await RfbClient.ConnectAsync(new WebSocketStream(ws), proxy.Ticket, (RfbEncodingMode)ConsoleEncoding);
            rfb.Disconnected += err => Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(ConsoleClient, rfb)) return;
                ConsoleClient = null;
                ConsoleStatus = $"Console to {ConsoleTitle} closed" + (err is null ? "." : $": {err}");
                _ = rfb.DisposeAsync();
            });
            rfb.ClipboardReceived += text => Dispatcher.UIThread.Post(() => _ = _dialogs.SetClipboardTextAsync(text));
            ConsoleClient = rfb;
            ConsoleStatus = $"Connected to {g.Name}  ·  {rfb.Width}×{rfb.Height}";
            rfb.Resized += () => Dispatcher.UIThread.Post(() => ConsoleStatus = $"Connected to {g.Name}  ·  {rfb.Width}×{rfb.Height}");
            HookResize(rfb, g);
            rfb.Start();
        }
        catch (Exception ex)
        {
            ConsoleStatus = "Console failed: " + ex.Message;
        }
    }

    [RelayCommand]
    private async Task CloseConsole()
    {
        if (TerminalSession is { } t)
        {
            TerminalSession = null;
            ConsoleStatus = $"Disconnected from {ConsoleTitle}.";
            await t.DisposeAsync();
        }
        var c = ConsoleClient;
        ConsoleClient = null;
        if (c is not null)
        {
            ConsoleStatus = $"Disconnected from {ConsoleTitle}.";
            await c.DisposeAsync();
        }
    }

    [RelayCommand]
    private Task SendKeys(string combo)
    {
        if (ConsoleClient is not { } c) return Task.CompletedTask;
        return combo switch
        {
            "ctrl-alt-del" => c.SendKeyComboAsync(KeySyms.ControlL, KeySyms.AltL, KeySyms.Delete),
            "ctrl-alt-bksp" => c.SendKeyComboAsync(KeySyms.ControlL, KeySyms.AltL, KeySyms.BackSpace),
            "alt-tab" => c.SendKeyComboAsync(KeySyms.AltL, KeySyms.Tab),
            "win" => c.SendKeyComboAsync(KeySyms.SuperL),
            "esc" => c.SendKeyComboAsync(KeySyms.Escape),
            _ when combo.StartsWith("ctrl-alt-f") && int.TryParse(combo[10..], out var f) =>
                c.SendKeyComboAsync(KeySyms.ControlL, KeySyms.AltL, KeySyms.F1 + (uint)(f - 1)),
            _ => Task.CompletedTask,
        };
    }

    [RelayCommand]
    private async Task TypeClipboard()
    {
        if (ConsoleClient is not { } c) return;
        var text = await _dialogs.GetClipboardTextAsync();
        if (!string.IsNullOrEmpty(text)) await c.TypeTextAsync(text);
    }

    public async ValueTask DisposeAsync()
    {
        _timer.Stop();
        _detailsCts?.Cancel();
        Homelab.Dispose();
        await CloseConsole();
        if (Services.Homelab.ProxmoxMonitor.Session == _client) Services.Homelab.ProxmoxMonitor.Session = null;
        _client.Dispose();
    }
}
