using Avalonia.Controls;
using Avalonia.Interactivity;
using ProxmoxDesk.ViewModels;

namespace ProxmoxDesk.Views;

/// <summary>Live status of one homelab service: problems, history, check stats and every value.
/// Shown in its own window on the desktop and as a sheet on the phone.</summary>
public partial class StatusView : UserControl
{
    public StatusView() => InitializeComponent();

    public event Action? CloseRequested;

    /// <summary>"Open in Homelab" was clicked.</summary>
    public static event Action<ServiceTileViewModel>? OpenDetailRequested;

    private void OnClose(object? sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    private void OnOpenDetail(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ServiceTileViewModel tile) OpenDetailRequested?.Invoke(tile);
        CloseRequested?.Invoke();
    }

    /// <summary>Phone: shows the status as a full-screen sheet.</summary>
    public static void ShowSheet(ServiceTileViewModel tile)
    {
        var view = new StatusView { DataContext = tile };
        view.CloseButton.IsVisible = false;   // the sheet has its own ✕
        var m = new Modal { Title = $"Status: {tile.Config.Name}", Content = view, ScrollOnPhone = false };
        view.CloseRequested += () => m.Close();
        m.Show(view);
    }
}
