using Avalonia.Media;
using ProxmoxDesk.ViewModels;

namespace ProxmoxDesk.Controls;

/// <summary>Vector icons (24×24 grid) and kind colours for the resource tree.</summary>
public static class Icons
{
    // Building with windows and a door
    public static readonly Geometry Datacenter = StreamGeometry.Parse(
        "F0 M3 21V6.5L12 2l9 4.5V21z M6 9h3v2H6z M10.5 9h3v2h-3z M15 9h3v2h-3z M6 13h3v2H6z M10.5 13h3v2h-3z M15 13h3v2h-3z M10 17h4v4h-4z");

    // Two rack units with LEDs and vents
    public static readonly Geometry Node = StreamGeometry.Parse(
        "F0 M4 3h16a2 2 0 0 1 2 2v4a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2z M5 6v2h2V6z M9 6v2h2V6z M14 6.25v1.5h5v-1.5z " +
        "M4 13h16a2 2 0 0 1 2 2v4a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2v-4a2 2 0 0 1 2-2z M5 16v2h2v-2z M9 16v2h2v-2z M14 16.25v1.5h5v-1.5z");

    // Monitor with a window on screen and a stand
    public static readonly Geometry Vm = StreamGeometry.Parse(
        "F0 M3 3h18a1 1 0 0 1 1 1v12a1 1 0 0 1-1 1H3a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1z M4 5v10h16V5z M6 7h12v2H6z M6 10h7v3H6z M14.5 10H18v3h-3.5z M8 20h8v2H8z M10.5 17h3v3h-3z");

    // Wireframe cube (container)
    public static readonly Geometry Container = StreamGeometry.Parse(
        "F0 M12 1.5l9.5 5.25v10.5L12 22.5l-9.5-5.25V6.75z M12 3.8L5.6 7.35 12 10.9l6.4-3.55z M4.5 9.05v7.05L11 19.7v-7.05z M13 12.65v7.05l6.5-3.6V9.05z");

    // Stacked database discs
    public static readonly Geometry Storage = StreamGeometry.Parse(
        "M12 2C7.6 2 4 3.3 4 5s3.6 3 8 3 8-1.3 8-3-3.6-3-8-3z M4 7.6v3.4c0 1.7 3.6 3 8 3s8-1.3 8-3V7.6c-1.4 1.2-4.5 1.9-8 1.9s-6.6-.7-8-1.9z " +
        "M4 13.6V17c0 1.7 3.6 3 8 3s8-1.3 8-3v-3.4c-1.4 1.2-4.5 1.9-8 1.9s-6.6-.7-8-1.9z");

    // Page with folded corner (template)
    public static readonly Geometry Template = StreamGeometry.Parse(
        "F0 M5 2h10l5 5v15H5z M14 3.5V8h4.5z M8 11h9v1.5H8z M8 14h9v1.5H8z M8 17h6v1.5H8z");

    public static Geometry For(ResourceKind kind, bool template) => kind switch
    {
        ResourceKind.Datacenter => Datacenter,
        ResourceKind.Node => Node,
        ResourceKind.Qemu or ResourceKind.Lxc when template => Template,
        ResourceKind.Qemu => Vm,
        ResourceKind.Lxc => Container,
        _ => Storage,
    };

    private static readonly IBrush DcBrush = Brush(0xFF, 0x8A, 0x1E);
    private static readonly IBrush NodeBrush = Brush(0x5C, 0x6B, 0xC0);
    private static readonly IBrush VmBrush = Brush(0x1E, 0x88, 0xE5);
    private static readonly IBrush CtBrush = Brush(0x26, 0xA6, 0x9A);
    private static readonly IBrush StorageBrush = Brush(0x8D, 0x6E, 0x63);
    private static readonly IBrush TemplateBrush = Brush(0x54, 0x6E, 0x7A);
    private static readonly IBrush OffBrush = Brush(0x3A, 0x40, 0x48);

    public static IBrush Background(ResourceKind kind, bool template, bool active) => kind switch
    {
        _ when template => TemplateBrush,
        _ when !active && kind is ResourceKind.Qemu or ResourceKind.Lxc or ResourceKind.Node => OffBrush,
        ResourceKind.Datacenter => DcBrush,
        ResourceKind.Node => NodeBrush,
        ResourceKind.Qemu => VmBrush,
        ResourceKind.Lxc => CtBrush,
        _ => StorageBrush,
    };

    private static IBrush Brush(byte r, byte g, byte b) => new SolidColorBrush(Color.FromRgb(r, g, b)).ToImmutable();
}
