using Avalonia.Controls;
using Avalonia.Interactivity;
using ProxmoxDesk.ViewModels;

namespace ProxmoxDesk.Views;

/// <summary>Live status window for one homelab service: problems, history, check stats and every value.</summary>
public partial class StatusWindow : Window
{
    private static readonly Dictionary<ServiceTileViewModel, StatusWindow> Open = new();

    public StatusWindow() => InitializeComponent();

    public static void ShowFor(Window owner, ServiceTileViewModel tile)
    {
        if (Open.TryGetValue(tile, out var existing)) { existing.Activate(); return; }
        var w = new StatusWindow { DataContext = tile, Title = $"Status: {tile.Config.Name}" };
        Open[tile] = w;
        w.Closed += (_, _) => Open.Remove(tile);
        w.Show(owner);
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    private void OnOpenDetail(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ServiceTileViewModel tile && Owner is MainWindow mw) mw.OpenHomelabDetail(tile);
    }
}
