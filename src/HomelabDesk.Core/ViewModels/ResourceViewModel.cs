using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using ProxmoxDesk.Api;

namespace ProxmoxDesk.ViewModels;

public enum ResourceKind { Datacenter, Node, Qemu, Lxc, Storage }

/// <summary>One tree item: the datacenter, a node, a VM, a container or a storage. Updated in place on each poll.</summary>
public sealed class ResourceViewModel : ObservableObject
{
    private const int HistoryLength = 60;
    private readonly List<double> _cpuHist = new(), _memHist = new(), _netInHist = new(), _netOutHist = new(), _rdHist = new(), _wrHist = new();
    private long _lastNetIn = -1, _lastNetOut = -1, _lastRd = -1, _lastWr = -1;
    private DateTime _lastSample;

    public ResourceViewModel(string id, ResourceKind kind)
    {
        Id = id;
        Kind = kind;
    }

    public string Id { get; }
    public ResourceKind Kind { get; }
    public ObservableCollection<ResourceViewModel> Children { get; } = new();

    private bool _isExpanded = true;
    public bool IsExpanded { get => _isExpanded; set => SetProperty(ref _isExpanded, value); }

    public string Name { get; private set; } = "";
    public string? Node { get; private set; }
    public int VmId { get; private set; }
    public string Status { get; private set; } = "";
    public double Cpu { get; private set; }
    public double MaxCpu { get; private set; }
    public long Mem { get; private set; }
    public long MaxMem { get; private set; }
    public long Disk { get; private set; }
    public long MaxDisk { get; private set; }
    public long Uptime { get; private set; }
    public double NetInRate { get; private set; }
    public double NetOutRate { get; private set; }
    public double DiskReadRate { get; private set; }
    public double DiskWriteRate { get; private set; }
    /// <summary>Totals since the guest started (Proxmox counters).</summary>
    public long NetInTotal { get; private set; }
    public long NetOutTotal { get; private set; }
    public long DiskReadTotal { get; private set; }
    public long DiskWriteTotal { get; private set; }
    public bool IsTemplate { get; private set; }
    public string? Tags { get; private set; }
    public string? Lock { get; private set; }
    public string? HaState { get; private set; }
    public string? PluginType { get; private set; }
    public string? Content { get; private set; }
    public bool Shared { get; private set; }
    public string? Pool { get; private set; }

    public double[] CpuHistory { get; private set; } = Array.Empty<double>();
    public double[] MemHistory { get; private set; } = Array.Empty<double>();
    public double[] NetInHistory { get; private set; } = Array.Empty<double>();
    public double[] NetOutHistory { get; private set; } = Array.Empty<double>();
    public double[] DiskReadHistory { get; private set; } = Array.Empty<double>();
    public double[] DiskWriteHistory { get; private set; } = Array.Empty<double>();

    // ---- kind helpers
    public bool IsDatacenter => Kind == ResourceKind.Datacenter;
    public bool IsNode => Kind == ResourceKind.Node;
    public bool IsGuest => Kind is ResourceKind.Qemu or ResourceKind.Lxc;
    public bool IsQemu => Kind == ResourceKind.Qemu;
    public bool IsStorage => Kind == ResourceKind.Storage;
    public bool IsNodeOrDatacenter => IsNode || IsDatacenter;
    public string ApiType => Kind == ResourceKind.Lxc ? "lxc" : "qemu";
    public string KindText => Kind switch
    {
        ResourceKind.Qemu => IsTemplate ? "VM template" : "Virtual machine",
        ResourceKind.Lxc => IsTemplate ? "CT template" : "Container",
        ResourceKind.Node => "Node",
        ResourceKind.Storage => "Storage",
        _ => "Datacenter",
    };

    // ---- status helpers
    public bool IsRunning => Status == "running" || Status == "online";
    public bool IsStopped => IsGuest && !IsRunning && !IsTemplate;
    public bool CanConsole => (IsGuest || IsNode) && IsRunning;
    public bool HasConsole => IsGuest || IsNode;
    public bool CanSnapshot => IsGuest;

    public string Icon => Kind switch
    {
        ResourceKind.Datacenter => "◈",
        ResourceKind.Node => "▤",
        ResourceKind.Qemu => IsTemplate ? "▢" : "▣",
        ResourceKind.Lxc => IsTemplate ? "◻" : "◼",
        ResourceKind.Storage => "⛁",
        _ => "•",
    };

    public string TreeLabel => Kind switch
    {
        ResourceKind.Qemu or ResourceKind.Lxc => $"{VmId}  {Name}",
        _ => Name,
    };

    public string Title => IsGuest ? $"{KindText} {VmId} ({Name}) on {Node}" : IsStorage ? $"Storage '{Name}' on {Node}" : IsNode ? $"Node '{Name}'" : Name;

    public Geometry IconData => Controls.Icons.For(Kind, IsTemplate);
    public IBrush IconBackground => Controls.Icons.Background(Kind, IsTemplate, IsRunning || IsStorage && Status == "available");
    public bool ShowStatusDot => Kind is ResourceKind.Node or ResourceKind.Qemu or ResourceKind.Lxc && !IsTemplate;

    public IBrush StatusBrush => Status switch
    {
        "running" or "online" or "available" => Brushes.LimeGreen,
        "paused" or "suspended" => Brushes.Gold,
        "stopped" => Brushes.Gray,
        "offline" or "unknown" => Brushes.Red,
        _ => IsTemplate ? Brushes.SteelBlue : Brushes.DimGray,
    };

    // ---- formatted values
    public double CpuPercent => Cpu * 100;
    public double MemPercent => MaxMem > 0 ? 100.0 * Mem / MaxMem : 0;
    public double DiskPercent => MaxDisk > 0 ? 100.0 * Disk / MaxDisk : 0;
    public string CpuText => IsRunning || IsNode || IsDatacenter ? $"{CpuPercent:0.0}% of {MaxCpu:0} CPU{(MaxCpu == 1 ? "" : "s")}" : $"{MaxCpu:0} CPU{(MaxCpu == 1 ? "" : "s")}";
    public string MemText => $"{Format.Bytes(Mem)} / {Format.Bytes(MaxMem)}";
    public string DiskText => MaxDisk <= 0 ? "–"
        : IsQemu && Disk == 0 ? $"{Format.Bytes(MaxDisk)} allocated" // QEMU reports no usage without the guest agent
        : $"{Format.Bytes(Disk)} / {Format.Bytes(MaxDisk)}";
    public string NetText => $"↓ {Format.Rate(NetInRate)}   ↑ {Format.Rate(NetOutRate)}";
    public string NetTotalText => IsRunning ? $"In {Format.Bytes(NetInTotal)} · out {Format.Bytes(NetOutTotal)} since start" : "Not running";
    public string DiskIoText => $"R {Format.Rate(DiskReadRate)}   W {Format.Rate(DiskWriteRate)}";
    public string DiskIoTotalText => IsRunning ? $"Read {Format.Bytes(DiskReadTotal)} · written {Format.Bytes(DiskWriteTotal)} since start" : "Not running";
    public string UptimeText => Uptime > 0 ? Format.Duration(Uptime) : "–";
    public string CpuShort => IsRunning ? $"{CpuPercent:0.0}%" : "";
    public string MemShort => IsRunning || IsStorage ? $"{MemPercent:0}%" : "";
    public string StatusText => IsTemplate ? "template" : Status;

    // ---- datacenter aggregates (only filled for the datacenter item)
    private string _summary = "";
    public string Summary { get => _summary; set => SetProperty(ref _summary, value); }

    public void SetAggregate(string name, double cpu, double maxCpu, long mem, long maxMem, long disk, long maxDisk, string status,
        double netIn = 0, double netOut = 0, long uptime = 0)
    {
        Name = name; Cpu = cpu; MaxCpu = maxCpu; Mem = mem; MaxMem = maxMem; Disk = disk; MaxDisk = maxDisk; Status = status;
        NetInRate = netIn; NetOutRate = netOut; Uptime = uptime;
        PushHistory();
        OnPropertyChanged(string.Empty);
    }

    public void Update(ClusterResource r)
    {
        Name = r.Type switch
        {
            "storage" => r.Storage ?? r.Id,
            "node" => r.Node ?? r.Id,
            _ => r.Name ?? r.Id,
        };
        Node = r.Node;
        VmId = r.VmId ?? 0;
        Status = r.Status ?? "";
        Cpu = r.Cpu;
        MaxCpu = r.MaxCpu;
        Mem = r.Mem;
        MaxMem = r.MaxMem;
        Disk = r.Disk;
        MaxDisk = r.MaxDisk;
        Uptime = r.Uptime;
        IsTemplate = r.Template == 1;
        Tags = r.Tags;
        Lock = r.Lock;
        HaState = r.HaState;
        PluginType = r.PluginType;
        Content = r.Content;
        Shared = r.Shared == 1;
        Pool = r.Pool;

        // Storage reports usage as disk/maxdisk; show it through the memory-style fields too.
        if (IsStorage) { Mem = r.Disk; MaxMem = r.MaxDisk; }

        var now = DateTime.UtcNow;
        if (_lastNetIn >= 0 && _lastSample != default)
        {
            var dt = (now - _lastSample).TotalSeconds;
            if (dt > 0.2)
            {
                NetInRate = Math.Max(0, (r.NetIn - _lastNetIn) / dt);
                NetOutRate = Math.Max(0, (r.NetOut - _lastNetOut) / dt);
            }
        }
        if (_lastRd >= 0 && _lastSample != default)
        {
            var dt = (now - _lastSample).TotalSeconds;
            if (dt > 0.2)
            {
                DiskReadRate = Math.Max(0, (r.DiskRead - _lastRd) / dt);
                DiskWriteRate = Math.Max(0, (r.DiskWrite - _lastWr) / dt);
            }
        }
        _lastNetIn = r.NetIn;
        _lastNetOut = r.NetOut;
        _lastRd = r.DiskRead;
        _lastWr = r.DiskWrite;
        NetInTotal = r.NetIn; NetOutTotal = r.NetOut; DiskReadTotal = r.DiskRead; DiskWriteTotal = r.DiskWrite;
        _lastSample = now;

        PushHistory();
        OnPropertyChanged(string.Empty); // refresh every binding on this item
    }

    /// <summary>Nodes don't report traffic in /cluster/resources; use the sum of their guests instead.</summary>
    public void OverrideNet(double inRate, double outRate)
    {
        NetInRate = inRate;
        NetOutRate = outRate;
        if (_netInHist.Count > 0) { _netInHist[^1] = inRate; _netOutHist[^1] = outRate; }
        NetInHistory = _netInHist.ToArray();
        NetOutHistory = _netOutHist.ToArray();
        OnPropertyChanged(nameof(NetInRate)); OnPropertyChanged(nameof(NetOutRate)); OnPropertyChanged(nameof(NetText));
        OnPropertyChanged(nameof(NetInHistory)); OnPropertyChanged(nameof(NetOutHistory));
    }

    private void PushHistory()
    {
        Push(_cpuHist, IsRunning ? Cpu : 0);
        Push(_memHist, MaxMem > 0 ? (double)Mem / MaxMem : 0);
        Push(_netInHist, NetInRate);
        Push(_netOutHist, NetOutRate);
        Push(_rdHist, DiskReadRate);
        Push(_wrHist, DiskWriteRate);
        DiskReadHistory = _rdHist.ToArray();
        DiskWriteHistory = _wrHist.ToArray();
        CpuHistory = _cpuHist.ToArray();
        MemHistory = _memHist.ToArray();
        NetInHistory = _netInHist.ToArray();
        NetOutHistory = _netOutHist.ToArray();

        static void Push(List<double> q, double v)
        {
            q.Add(v);
            if (q.Count > HistoryLength) q.RemoveAt(0);
        }
    }
}

public static class Format
{
    private static readonly string[] Units = { "B", "KiB", "MiB", "GiB", "TiB", "PiB" };

    public static string Bytes(double b)
    {
        int u = 0;
        while (Math.Abs(b) >= 1024 && u < Units.Length - 1) { b /= 1024; u++; }
        return u == 0 ? $"{b:0} {Units[u]}" : $"{b:0.0} {Units[u]}";
    }

    public static string Rate(double bytesPerSecond) => Bytes(bytesPerSecond) + "/s";

    public static string Duration(long seconds)
    {
        var t = TimeSpan.FromSeconds(seconds);
        if (t.TotalDays >= 1) return $"{(int)t.TotalDays}d {t.Hours}h {t.Minutes}m";
        if (t.TotalHours >= 1) return $"{t.Hours}h {t.Minutes}m";
        return $"{t.Minutes}m {t.Seconds}s";
    }
}
