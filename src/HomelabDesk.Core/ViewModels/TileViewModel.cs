using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ProxmoxDesk.ViewModels;

/// <summary>Static description of an overview tile type.</summary>
public sealed record TileDefinition(string Id, string Title, string Description, Geometry Icon, Color Accent, bool DefaultVisible = true, bool DefaultWide = false);

/// <summary>One line inside a tile, optionally with a usage bar.</summary>
public sealed class TileRow
{
    public TileRow(string label, string value, double? percent = null, Geometry? icon = null, IBrush? iconBrush = null, string? group = null)
    {
        Label = label; Value = value; Percent = percent; Icon = icon; IconBrush = iconBrush; Group = group ?? label;
    }
    public string Label { get; }
    /// <summary>Section the row belongs to (e.g. "Drives"), used to show/hide and order rows on homelab tiles.</summary>
    public string Group { get; }
    public string Value { get; }
    public double? Percent { get; }
    public Geometry? Icon { get; }
    public IBrush? IconBrush { get; }
    public bool HasIcon => Icon is not null;
    public bool HasPercent => Percent.HasValue;
    public double PercentValue => Math.Clamp(Percent ?? 0, 0, 100);
    public IBrush BarBrush => Percent switch
    {
        >= 90 => Brushes.IndianRed,
        >= 75 => Brushes.Goldenrod,
        _ => Tiles.AccentBrush,
    };

    /// <summary>Short coloured status shown before the value (e.g. a drive's "Good" / "Caution" / "Bad – replace").</summary>
    public string? Badge { get; init; }
    public IBrush? BadgeBrush { get; init; }
    public bool HasBadge => !string.IsNullOrEmpty(Badge);
    /// <summary>Hover text with the full details (null = none).</summary>
    public string? Tip { get; init; }

    /// <summary>A drive row: coloured health badge, hours/temperature/life, and the full SMART report on hover.</summary>
    public static TileRow Drive(string label, Services.Hardware.DriveReport d, string? group = null) =>
        new(label, d.MainWarningShort is { } w && d.Status is Services.Hardware.DriveStatus.Bad or Services.Hardware.DriveStatus.Caution ? $"{d.Summary} · {w}" : d.Summary,
            d.BarPercent, Controls.Icons.Storage, d.StatusBrush, group)
        { Badge = d.StatusText, BadgeBrush = d.StatusBrush, Tip = d.Details };

    public bool SameAs(TileRow o) => Label == o.Label && Value == o.Value && Percent == o.Percent && Badge == o.Badge && Tip == o.Tip;
}

/// <summary>A live tile on the Overview tab.</summary>
public sealed partial class TileViewModel : ObservableObject
{
    public TileViewModel(TileDefinition def)
    {
        Definition = def;
        AccentBrush = new SolidColorBrush(def.Accent).ToImmutable();
        AccentDim = new SolidColorBrush(Color.FromArgb(0x30, def.Accent.R, def.Accent.G, def.Accent.B)).ToImmutable();
    }

    public TileDefinition Definition { get; }
    public string Id => Definition.Id;
    public string Title => Definition.Title.ToUpperInvariant();
    public Geometry Icon => Definition.Icon;
    public IBrush AccentBrush { get; }
    public IBrush AccentDim { get; }
    public ObservableCollection<TileRow> Rows { get; } = new();

    [ObservableProperty] private string _value = "";
    [ObservableProperty] private string _subtitle = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasPercent), nameof(PercentValue))] private double? _percent;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasHistory))] private double[]? _history;
    [ObservableProperty] private double[]? _history2;
    [ObservableProperty] private double _historyMax;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(TileWidth))] private bool _isWide;

    public bool HasPercent => Percent.HasValue;
    public double PercentValue => Math.Clamp(Percent ?? 0, 0, 100);
    public bool HasHistory => History is { Length: > 0 };
    public double TileWidth => IsWide ? 630 : 305;

    public void SetRows(IReadOnlyList<TileRow> rows)
    {
        for (int i = 0; i < rows.Count; i++)
        {
            if (i < Rows.Count) { if (!Rows[i].SameAs(rows[i])) Rows[i] = rows[i]; }
            else Rows.Add(rows[i]);
        }
        while (Rows.Count > rows.Count) Rows.RemoveAt(Rows.Count - 1);
    }
}

/// <summary>A tile in the "Customize" list.</summary>
public sealed partial class TileConfigItem : ObservableObject
{
    public TileConfigItem(TileDefinition def, bool visible, bool wide)
    {
        Definition = def; _visible = visible; _wide = wide;
    }
    public TileDefinition Definition { get; }
    public string Title => Definition.Title;
    public string Description => Definition.Description;
    public Geometry Icon => Definition.Icon;
    [ObservableProperty] private bool _visible;
    [ObservableProperty] private bool _wide;
}

public static class Tiles
{
    public static readonly IBrush AccentBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0x8A, 0x1E)).ToImmutable();

    private static readonly Geometry Cpu = StreamGeometry.Parse(
        "F0 M7 5h10a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2H7a2 2 0 0 1-2-2V7a2 2 0 0 1 2-2z M8.5 8.5v7h7v-7z M8 1h2v3H8z M14 1h2v3h-2z M8 20h2v3H8z M14 20h2v3h-2z M1 8h3v2H1z M1 14h3v2H1z M20 8h3v2h-3z M20 14h3v2h-3z");
    private static readonly Geometry Ram = StreamGeometry.Parse(
        "F0 M2 6h20v10H2z M5 9v4h3V9z M10.5 9v4h3V9z M16 9v4h3V9z M4 17h2v2H4z M8 17h2v2H8z M12 17h2v2h-2z M16 17h2v2h-2z");
    private static readonly Geometry Net = StreamGeometry.Parse(
        "M7 3l5 5H8.5v7h-3V8H2z M17 21l-5-5h3.5V9h3v7H22z");
    private static readonly Geometry Guests = StreamGeometry.Parse(
        "F0 M3 3h8v8H3z M5 5v4h4V5z M13 3h8v8h-8z M15 5v4h4V5z M3 13h8v8H3z M5 15v4h4v-4z M13 13h8v8h-8z M15 15v4h4v-4z");
    private static readonly Geometry Fire = StreamGeometry.Parse(
        "M12 2c1 4 6 6 6 12a6 6 0 0 1-12 0c0-3 2-5 3-6 0 2 1 3 2 3 0-3-1-6 1-9z");
    private static readonly Geometry Gauge = StreamGeometry.Parse(
        "F0 M12 4a10 10 0 0 1 10 10c0 2-.6 3.9-1.6 5.5H3.6A10 10 0 0 1 2 14 10 10 0 0 1 12 4z M12 6.5a7.5 7.5 0 0 0-7.4 9h14.8a7.5 7.5 0 0 0-7.4-9z M11 15l5-6 1 1-4.5 6.5z");
    private static readonly Geometry List = StreamGeometry.Parse(
        "M3 4h3v3H3z M8 4.75h13v1.5H8z M3 10.5h3v3H3z M8 11.25h13v1.5H8z M3 17h3v3H3z M8 17.75h13v1.5H8z");
    private static readonly Geometry Info = StreamGeometry.Parse(
        "F0 M12 2a10 10 0 1 1 0 20 10 10 0 0 1 0-20z M11 10v7h2v-7z M11 6.5v2h2v-2z");

    public static readonly IReadOnlyList<TileDefinition> All = new[]
    {
        new TileDefinition("cpu", "CPU", "Total CPU usage with history and a breakdown per node (or CPU model and load for a node)", Cpu, Color.FromRgb(0xFF, 0x8A, 0x1E)),
        new TileDefinition("memory", "Memory", "RAM used/total with history, per node or RAM/swap/root FS for a node", Ram, Color.FromRgb(0x4F, 0xC3, 0xF7)),
        new TileDefinition("storage", "Storage", "Capacity of every storage with usage bars, fullest first", Controls.Icons.Storage, Color.FromRgb(0xBC, 0xAA, 0xA4), true, true),
        new TileDefinition("network", "Network", "Live guest traffic in/out with history and the busiest guests", Net, Color.FromRgb(0x81, 0xC7, 0x84)),
        new TileDefinition("guests", "Guests", "VMs and containers: running, stopped, templates", Guests, Color.FromRgb(0x1E, 0x88, 0xE5)),
        new TileDefinition("nodes", "Nodes", "Node status, uptime and PVE version", Controls.Icons.Node, Color.FromRgb(0x7E, 0x8C, 0xE0)),
        new TileDefinition("top-cpu", "Top CPU", "The five guests using the most CPU", Fire, Color.FromRgb(0xFF, 0x70, 0x43)),
        new TileDefinition("top-mem", "Top memory", "The five guests using the most RAM", Ram, Color.FromRgb(0x4D, 0xD0, 0xE1)),
        new TileDefinition("load", "Load & health", "Load average, swap and root disk per node", Gauge, Color.FromRgb(0xFF, 0xD5, 0x4F)),
        new TileDefinition("tasks", "Tasks", "Running and failed tasks plus the latest activity", List, Color.FromRgb(0xBA, 0x68, 0xC8)),
        new TileDefinition("sensors", "Temperatures", "CPU, disk and board temperatures, CPU clocks and fans (needs node_exporter on the node)", Fire, Color.FromRgb(0xEF, 0x53, 0x50)),
        new TileDefinition("hardware", "Hardware", "CPU model, cores, clock, RAM, boot mode, GPUs, network and storage controllers", Cpu, Color.FromRgb(0x26, 0xA6, 0x9A)),
        new TileDefinition("disks", "Disks", "Physical disks with SMART health, temperature and SSD wear", Controls.Icons.Storage, Color.FromRgb(0xA1, 0x88, 0x7F), true, true),
        new TileDefinition("info", "Cluster info", "Proxmox version, server and login", Info, Color.FromRgb(0x90, 0xA4, 0xAE), false),
    };

    public static TileDefinition? Find(string id) => All.FirstOrDefault(d => d.Id == id);
}
