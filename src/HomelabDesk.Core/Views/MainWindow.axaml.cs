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
        VncScroll.PropertyChanged += (_, e) => { if (e.Property == BoundsProperty) ReportConsoleViewport(); };
        Opened += async (_, _) => await ShowLoginAsync();
        StatusView.OpenDetailRequested += OpenHomelabDetail;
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
        _vm.Homelab.LayoutReset += OnLayoutReset;
        _vm.Homelab.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(HomelabViewModel.LayoutLocked)) OnLockChanged(); };
        Avalonia.Threading.Dispatcher.UIThread.Post(OnLockChanged, Avalonia.Threading.DispatcherPriority.Loaded);
        RootPanel.IsVisible = true;
        Title = $"Homelab Desk – {client.Host}";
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

    private async void OnAbout(object? sender, RoutedEventArgs e) => await AboutDialog.ShowAsync(this);

    /// <summary>Writes logins and tiles (secrets in plain text) for the Android app's "Import settings".</summary>
    private async void OnExportForPhone(object? sender, RoutedEventArgs e)
    {
        var dialogs = new Dialogs(this);
        if (!await dialogs.ConfirmAsync("Export for phone",
                "This saves your Proxmox connections and every homelab tile to a file, so you can import them in Homelab Desk on Android.\n\n" +
                "Saved passwords, API keys and tokens are written in plain text (they can only be decrypted on this PC otherwise). " +
                "Copy the file to the phone, import it, then delete it from both devices.", "Choose file…"))
            return;
        var file = await StorageProvider.SaveFilePickerAsync(new Avalonia.Platform.Storage.FilePickerSaveOptions
        {
            Title = "Export settings for the phone",
            SuggestedFileName = SettingsTransfer.SuggestedFileName,
            DefaultExtension = "json",
        });
        if (file is null) return;
        try
        {
            var json = SettingsTransfer.Export(ProfileStore.Load());
            await using var s = await file.OpenWriteAsync();
            if (s.CanSeek) s.SetLength(0);
            await using var w = new StreamWriter(s);
            await w.WriteAsync(json);
        }
        catch (Exception ex) { await dialogs.ShowTextAsync("Export failed", ex.Message); }
    }

    private void OnTaskDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_vm?.SelectedTask is { } t) _vm.ShowTaskLogCommand.Execute(t);
    }

    /// <summary>Tells the view model the console area's size in device pixels (for "Match this window") and the monitor size.</summary>
    private void ReportConsoleViewport()
    {
        if (_vm is null) return;
        var scale = RenderScaling;
        var b = VncScroll.Bounds;
        if (b.Width < 50 || b.Height < 50) return;
        var screen = Screens.ScreenFromVisual(this)?.Bounds;
        _vm.SetConsoleViewport((int)(b.Width * scale), (int)(b.Height * scale), screen?.Width ?? 0, screen?.Height ?? 0);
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
        win.Opened += (_, _) =>
        {
            var screen = win.Screens.ScreenFromVisual(win)?.Bounds;
            if (screen is { } sb) _vm?.ApplyFullScreenResolution(sb.Width, sb.Height);
        };
        view.Stretch = _vm.ConsoleStretch;
        win.Closed += (_, _) => { view.Client = null; _vm?.RestoreConsoleResolution(); };
        win.Show(this);
        view.Focus();
    }

    // ------------------------------------------------------------ drag homelab tiles to reorder

    private ServiceTileViewModel? _dragTile;
    private Point _dragStart, _tileStart;
    private bool _dragging;

    private TilePanel? TilesPanel => HomelabTiles.ItemsPanelRoot as TilePanel;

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
            _dragTile = tile; _dragging = false;
            _dragStart = e.GetPosition(host);
            var cont = TileContainer(tile);
            _tileStart = cont is not null && TilesPanel?.Rects.TryGetValue(cont, out var r) == true ? r.Position : default;
        });
        host.AddHandler(PointerMovedEvent, (_, e) =>
        {
            if (_dragTile is null || _vm is null || TilesPanel is not { } panel) return;
            var pos = e.GetPosition(host);
            if (!_dragging)
            {
                if (Math.Abs(pos.X - _dragStart.X) + Math.Abs(pos.Y - _dragStart.Y) < 8) return;
                if (_vm.Homelab.LayoutLocked) { _dragTile = null; return; }   // locked: a drag is neither a move nor a click
                _dragging = true;
                _dragTile.IsDragging = true;
                e.Pointer.Capture(host);
                PinAll(panel);   // from now on every tile keeps its place
                panel.DragTile = _dragTile;
            }
            var maxX = Math.Max(0, panel.Bounds.Width - 40);
            panel.DragPos = new Point(Math.Clamp(_tileStart.X + pos.X - _dragStart.X, 0, maxX), Math.Max(0, _tileStart.Y + pos.Y - _dragStart.Y));
            panel.InvalidateMeasure();
        });
        host.AddHandler(PointerReleasedEvent, (_, e) => EndDrag(e.Pointer));
        host.AddHandler(PointerCaptureLostEvent, (_, _) => EndDrag(null));
    }

    private Control? TileContainer(ServiceTileViewModel tile) =>
        TilesPanel?.Children.FirstOrDefault(c => c.DataContext == tile);

    /// <summary>Stores where every tile is shown right now as its saved position.</summary>
    private static void PinAll(TilePanel panel)
    {
        foreach (var (c, r) in panel.Rects)
            if (c.DataContext is ServiceTileViewModel vm && vm != panel.DragTile)
            {
                vm.Config.X = r.X; vm.Config.Y = r.Y;
            }
    }

    private void OnLayoutReset()
    {
        if (TilesPanel is { } p) { p.Priority = null; p.InvalidateMeasure(); }
    }

    private void OnLockChanged()
    {
        if (TilesPanel is { } p && _vm is not null) p.InvalidateMeasure();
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

    private async void OnTerminalCopy(object? sender, RoutedEventArgs e) { await Term.CopyAsync(); Term.Focus(); }
    private async void OnTerminalPaste(object? sender, RoutedEventArgs e) { await Term.PasteAsync(); Term.Focus(); }

    private void OnFirewallRuleDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: Api.FirewallRule r } && _vm is not null) _vm.Cluster.EditRuleCommand.Execute(r);
    }

    private void EndDrag(IPointer? pointer)
    {
        if (_dragTile is null) return;
        var was = _dragging;
        var tile = _dragTile;
        if (!was && pointer is not null) _vm?.Homelab.OpenDetailCommand.Execute(tile);   // a click, not a drag: open details
        tile.IsDragging = false;
        _dragTile = null; _dragging = false;
        pointer?.Capture(null);
        if (!was || TilesPanel is not { } panel) return;
        // Drop: snap to the grid; tiles in the way move down, then everything keeps its new place.
        tile.Config.X = TilePanel.SnapTo(panel.DragPos.X);
        tile.Config.Y = TilePanel.SnapTo(panel.DragPos.Y);
        panel.DragTile = null;
        panel.Priority = tile;
        panel.InvalidateMeasure();
        panel.UpdateLayout();
        PinAll(panel);
        panel.Priority = null;
        _vm?.Homelab.DragFinished();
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
