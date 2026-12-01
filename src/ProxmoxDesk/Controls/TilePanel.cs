using Avalonia;
using Avalonia.Controls;
using ProxmoxDesk.ViewModels;

namespace ProxmoxDesk.Controls;

/// <summary>
/// Free-placement panel for Overview tiles. Each tile sits at its saved X/Y (snapped to a grid);
/// tiles without a position flow into the first free spot. Tiles never overlap: one that would is
/// pushed down below the other (e.g. when a tile above it grows); a dropped tile takes the nearest free spot.
/// The tile being dragged floats on top.
/// </summary>
public sealed class TilePanel : Panel
{
    public const double Snap = 12;

    /// <summary>Tile currently being dragged, and where (top-left, unsnapped).</summary>
    public ServiceTileViewModel? DragTile { get; set; }
    public Point DragPos { get; set; }
    /// <summary>Tile that wins a collision (the one just dropped).</summary>
    public ServiceTileViewModel? Priority { get; set; }
    public bool ExtraSpace { get; set; }   // forced extra room (normally follows the lock)

    private readonly Dictionary<Control, Rect> _rects = new();
    public IReadOnlyDictionary<Control, Rect> Rects => _rects;

    protected override Size MeasureOverride(Size available)
    {
        var width = double.IsInfinity(available.Width) ? 1400 : available.Width;
        var inf = new Size(double.PositiveInfinity, double.PositiveInfinity);
        foreach (var c in Children) c.Measure(inf);

        _rects.Clear();
        var placed = new List<Rect>();
        var tiles = Children.Select((c, i) => (c, i, vm: c.DataContext as ServiceTileViewModel)).ToList();

        // 1) Positioned tiles, top to bottom. A tile that grew into the one below pushes it down.
        foreach (var (c, _, vm) in tiles
                     .Where(t => t.vm is { Config.X: not null, Config.Y: not null } && t.vm != DragTile && t.vm != Priority)
                     .OrderBy(t => t.vm!.Config.Y).ThenBy(t => t.vm!.Config.X))
        {
            var sz = c.DesiredSize;
            var x = Math.Clamp(vm!.Config.X!.Value, 0, Math.Max(0, width - sz.Width));
            var r = PushDown(new Rect(x, Math.Max(0, vm.Config.Y!.Value), sz.Width, sz.Height), placed);
            placed.Add(r); _rects[c] = r;
        }
        // 1b) The tile just dropped: where it was dropped, or the nearest free spot if that's taken.
        foreach (var (c, _, vm) in tiles.Where(t => t.vm is { Config.X: not null, Config.Y: not null } && t.vm == Priority && t.vm != DragTile))
        {
            var sz = c.DesiredSize;
            var want = new Point(Math.Clamp(vm!.Config.X!.Value, 0, Math.Max(0, width - sz.Width)), Math.Max(0, vm.Config.Y!.Value));
            var r = Nearest(want, sz, placed, width);
            placed.Add(r); _rects[c] = r;
        }
        // 2) Unpositioned tiles take the first free spot, in list order.
        foreach (var (c, _, vm) in tiles.Where(t => !_rects.ContainsKey(t.c) && t.vm != DragTile))
        {
            var r = FirstFree(c.DesiredSize, placed, width);
            placed.Add(r); _rects[c] = r;
        }
        // 3) The dragged tile follows the pointer.
        foreach (var (c, _, vm) in tiles.Where(t => t.vm == DragTile && t.vm is not null))
            _rects[c] = new Rect(Math.Max(0, DragPos.X), Math.Max(0, DragPos.Y), c.DesiredSize.Width, c.DesiredSize.Height);

        double right = 0, bottom = 0;
        foreach (var r in _rects.Values) { right = Math.Max(right, r.Right); bottom = Math.Max(bottom, r.Bottom); }
        // While unlocked, leave room below the last tile so tiles can be dropped there.
        if (ExtraSpace || DataContext is HomelabViewModel { LayoutLocked: false }) bottom += 320;
        return new Size(Math.Min(width, Math.Max(right, 0)), bottom);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var c in Children)
        {
            c.ZIndex = c.DataContext is ServiceTileViewModel vm && vm == DragTile ? 10 : 0;
            c.Arrange(_rects.TryGetValue(c, out var r) ? r : new Rect(c.DesiredSize));
        }
        return finalSize;
    }

    private static Rect PushDown(Rect r, List<Rect> placed)
    {
        for (var guard = 0; guard < 1000; guard++)
        {
            var hit = placed.Where(p => p.Intersects(r)).ToList();
            if (hit.Count == 0) return r;
            r = r.WithY(hit.Max(p => p.Bottom));
        }
        return r;
    }

    private static Rect FirstFree(Size sz, List<Rect> placed, double width)
    {
        var xs = new SortedSet<double> { 0 }; var ys = new SortedSet<double> { 0 };
        foreach (var p in placed) { xs.Add(p.Right); ys.Add(p.Bottom); }
        foreach (var y in ys)
            foreach (var x in xs)
            {
                if (x > 0 && x + sz.Width > width) continue;
                var r = new Rect(x, y, sz.Width, sz.Height);
                if (!placed.Any(p => p.Intersects(r))) return r;
            }
        return new Rect(0, placed.Count == 0 ? 0 : placed.Max(p => p.Bottom), sz.Width, sz.Height);
    }

    private static Rect Nearest(Point want, Size sz, List<Rect> placed, double width)
    {
        var r0 = new Rect(want, sz);
        if (!placed.Any(p => p.Intersects(r0))) return r0;
        var xs = new HashSet<double> { want.X, 0 }; var ys = new HashSet<double> { want.Y, 0 };
        foreach (var p in placed) { xs.Add(p.Right); xs.Add(p.Left - sz.Width); ys.Add(p.Bottom); ys.Add(p.Top - sz.Height); }
        Rect? best = null; double bestD = double.MaxValue;
        foreach (var x in xs)
        {
            if (x < 0 || (x > 0 && x + sz.Width > width)) continue;
            foreach (var y in ys)
            {
                if (y < 0) continue;
                var r = new Rect(x, y, sz.Width, sz.Height);
                if (placed.Any(p => p.Intersects(r))) continue;
                var d = (x - want.X) * (x - want.X) + (y - want.Y) * (y - want.Y);
                if (d < bestD) { bestD = d; best = r; }
            }
        }
        return best ?? PushDown(r0, placed);
    }

    public static double SnapTo(double v) => Math.Max(0, Math.Round(v / Snap) * Snap);
}
