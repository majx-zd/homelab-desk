using Avalonia;
using Avalonia.VisualTree;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using ProxmoxDesk.Api;
using ProxmoxDesk.Controls;
using ProxmoxDesk.Services;
using ProxmoxDesk.ViewModels;

namespace ProxmoxDesk.Views;

public partial class MainWindow : Window
{
    private MainViewModel? _vm;
    private AppSettings _settings = ProfileStore.Load();

    public MainWindow()
    {
        InitializeComponent();
        HookTileDragging();
        Opened += async (_, _) => await ShowLoginAsync();
        Closing += async (_, _) =>
        {
            if (_vm is not null) await _vm.DisposeAsync();
        };
    }

    private async Task ShowLoginAsync()
    {
        _settings = ProfileStore.Load();
        var login = new LoginWindow(new LoginViewModel(_settings));
        var client = await login.ShowDialog<ProxmoxClient?>(this);
        if (client is null)
        {
            if (_vm is null) Close();
            return;
        }

        if (_vm is not null) await _vm.DisposeAsync();
        _vm = new MainViewModel(client, new Dialogs(this), _settings);
        DataContext = _vm;
        RootPanel.IsVisible = true;
        Title = $"Proxmox Desk – {client.Host}";
        await _vm.StartAsync();
    }

    private async void OnDisconnect(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null)
        {
            await _vm.DisposeAsync();
            _vm = null;
            DataContext = null;
            RootPanel.IsVisible = false;
        }
        await ShowLoginAsync();
    }

    private void OnTaskDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_vm?.SelectedTask is { } t) _vm.ShowTaskLogCommand.Execute(t);
    }

    private void OnFullScreen(object? sender, RoutedEventArgs e)
    {
        if (_vm?.ConsoleClient is not { } client) return;
        var view = new VncView { Client = client };
        var hint = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(180, 0, 0, 0)),
            Padding = new Avalonia.Thickness(10, 4),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Child = new TextBlock { Text = "Press F11 to leave full screen", Foreground = Brushes.White },
        };
        var win = new Window
        {
            Title = "Console – " + _vm.ConsoleTitle,
            WindowState = WindowState.FullScreen,
            Background = Brushes.Black,
            Content = new Grid { Children = { view, hint } },
        };
        win.AddHandler(KeyDownEvent, (_, ke) =>
        {
            if (ke.Key == Key.F11) { ke.Handled = true; win.Close(); }
        }, RoutingStrategies.Tunnel);
        _ = Task.Delay(3000).ContinueWith(_ => Avalonia.Threading.Dispatcher.UIThread.Post(() => hint.IsVisible = false));
        _vm.PropertyChanged += (_, pe) =>
        {
            if (pe.PropertyName == nameof(MainViewModel.ConsoleClient) && !ReferenceEquals(_vm?.ConsoleClient, client))
                win.Close();
        };
        win.Closed += (_, _) => view.Client = null;
        win.Show(this);
        view.Focus();
    }

    // ------------------------------------------------------------ drag homelab tiles to reorder

    private ServiceTileViewModel? _dragTile, _lastSwap;
    private Point _dragStart;
    private bool _dragging;

    private void HookTileDragging()
    {
        var host = HomelabTiles;
        host.AddHandler(PointerPressedEvent, (_, e) =>
        {
            var props = e.GetCurrentPoint(host).Properties;
            if (props.IsRightButtonPressed && TileAt(e.Source as Visual) is { } t && e.Source is Control src)
            {
                ShowTileMenu(src, t);
                e.Handled = true;
                return;
            }
            if (!props.IsLeftButtonPressed) return;
            if (TileAt(e.Source as Visual) is not { } tile) return;
            _dragTile = tile; _lastSwap = null; _dragging = false;
            _dragStart = e.GetPosition(host);
        });
        host.AddHandler(PointerMovedEvent, (_, e) =>
        {
            if (_dragTile is null || _vm is null) return;
            var pos = e.GetPosition(host);
            if (!_dragging)
            {
                if (Math.Abs(pos.X - _dragStart.X) + Math.Abs(pos.Y - _dragStart.Y) < 8) return;
                _dragging = true;
                _dragTile.IsDragging = true;
                e.Pointer.Capture(host);
            }
            var target = TileAt(host.InputHitTest(pos) as Visual);
            if (target is null || target == _dragTile) { _lastSwap = null; return; }
            if (target == _lastSwap) return;   // avoid flip-flopping between tiles of different sizes
            _vm.Homelab.MoveTo(_dragTile, _vm.Homelab.Services.IndexOf(target));
            _lastSwap = target;
        });
        host.AddHandler(PointerReleasedEvent, (_, e) => EndDrag(e.Pointer));
        host.AddHandler(PointerCaptureLostEvent, (_, _) => EndDrag(null));
    }

    /// <summary>Right-click menu on a tile, so Customize stays reachable even with the footer hidden.</summary>
    private void ShowTileMenu(Control anchor, ServiceTileViewModel tile)
    {
        if (_vm is null) return;
        var h = _vm.Homelab;
        MenuItem Item(string header, System.Windows.Input.ICommand cmd) => new() { Header = header, Command = cmd, CommandParameter = tile };
        var menu = new ContextMenu();
        var items = new List<Control> { Item("Customize tile…", h.CustomizeTileCommand), Item("Edit settings…", h.EditServiceCommand) };
        if (tile.CanRdp) items.Insert(0, Item("Remote Desktop", h.RemoteDesktopCommand));
        items.Add(new Separator());
        items.Add(Item("Remove", h.RemoveServiceCommand));
        menu.ItemsSource = items;
        menu.Open(anchor);
    }

    public void OpenHomelabDetail(ServiceTileViewModel tile)
    {
        _vm?.Homelab.OpenDetailCommand.Execute(tile);
        Activate();
    }

    /// <summary>Tailscale device name clicked: Ping / copy menu.</summary>
    private void OnTailscaleDeviceClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.DataContext is not TsDeviceRow row || _vm?.Homelab.Selected?.Tailscale is not { } ts) return;
        var menu = new ContextMenu
        {
            ItemsSource = new List<Control>
            {
                new MenuItem { Header = $"Ping {row.Name}", Command = ts.PingCommand, CommandParameter = row },
                new Separator(),
                new MenuItem { Header = $"Copy IP ({row.Ip})", Command = ts.CopyIpCommand, CommandParameter = row },
                new MenuItem { Header = "Copy DNS name", Command = ts.CopyNameCommand, CommandParameter = row },
            },
        };
        menu.Open(b);
    }

    private void EndDrag(IPointer? pointer)
    {
        if (_dragTile is null) return;
        var was = _dragging;
        if (!was && pointer is not null) _vm?.Homelab.OpenDetailCommand.Execute(_dragTile);   // a click, not a drag: open details
        _dragTile.IsDragging = false;
        _dragTile = null; _lastSwap = null; _dragging = false;
        pointer?.Capture(null);
        if (was) _vm?.Homelab.DragFinished();
    }

    private static ServiceTileViewModel? TileAt(Visual? v)
    {
        for (; v is not null; v = v.GetVisualParent())
        {
            if (v is Button) return null;   // buttons keep their clicks
            if (v is Border b && b.Classes.Contains("homelabTile")) return b.DataContext as ServiceTileViewModel;
        }
        return null;
    }
}
