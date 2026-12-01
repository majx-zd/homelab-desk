using Avalonia.Controls;
using ProxmoxDesk.ViewModels;

namespace ProxmoxDesk.Views;

/// <summary>Desktop: the status view in its own window (one per service).</summary>
public sealed class StatusWindow : Window
{
    private static readonly Dictionary<ServiceTileViewModel, StatusWindow> Open = new();

    private StatusWindow(ServiceTileViewModel tile)
    {
        Width = 760; Height = 820; MinWidth = 520; MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Title = $"Status: {tile.Config.Name}";
        var view = new StatusView { DataContext = tile };
        view.CloseRequested += Close;
        Content = view;
    }

    public static void ShowFor(Window owner, ServiceTileViewModel tile)
    {
        if (Open.TryGetValue(tile, out var existing)) { existing.Activate(); return; }
        var w = new StatusWindow(tile);
        Open[tile] = w;
        w.Closed += (_, _) => Open.Remove(tile);
        w.Show(owner);
    }
}
