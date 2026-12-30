using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ProxmoxDesk.Api;
using ProxmoxDesk.Controls;
using ProxmoxDesk.Services;
using ProxmoxDesk.ViewModels;

namespace ProxmoxDesk.Views;

/// <summary>
/// Phone UI (Android). Uses the same view models as the desktop window, laid out one page at a time:
/// Homelab tiles → service, Proxmox tree → node / guest (tabs), Tasks. The system Back button goes back a page,
/// closes a dialog sheet, or leaves full-screen console.
/// </summary>
public partial class PhoneView : UserControl
{
    private MainViewModel? _vm;
    private AppSettings _settings = ProfileStore.Load();
    private LoginViewModel? _login;

    private sealed record Entry(Control Page, ResourceViewModel? Item = null);
    private readonly List<Entry> _stack = new();
    private TopLevel? _topLevel;

    public PhoneView()
    {
        InitializeComponent();
        Platform.IsMobile = true;
        Modal.Layer = SheetLayer;
        StatusView.OpenDetailRequested += tile =>
        {
            if (_vm is null) return;
            _vm.Homelab.Selected = tile;
            if (Top?.Page != ServicePage) Push(new Entry(ServicePage));
        };
        Term.Tapped += (_, _) => ConsoleKeys.ShowKeyboard();
        ShowLogin();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _topLevel = TopLevel.GetTopLevel(this);
        if (_topLevel is not null) _topLevel.BackRequested += OnBackRequested;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_topLevel is not null) _topLevel.BackRequested -= OnBackRequested;
        _topLevel = null;
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>Android Back: close a sheet, leave full screen, or go back a page. Unhandled on the first page (the app goes to the background).</summary>
    private void OnBackRequested(object? sender, RoutedEventArgs e)
    {
        if (GoBack()) e.Handled = true;
    }

    private bool GoBack()
    {
        if (Modal.CloseTop()) return true;
        if (FullScreenLayer.IsVisible) { ExitFullScreen(); return true; }
        if (_stack.Count > 1) { Pop(); return true; }
        if (_vm is not null && _stack.Count == 1 && _stack[0].Page != HomelabPage) { ShowRoot(HomelabPage); return true; }
        return false;
    }

    // ------------------------------------------------------------ login

    private void ShowLogin()
    {
        _settings = ProfileStore.Load();
        _login = new LoginViewModel(_settings);
        _login.RequestClose += OnLoginClosed;
        Login.DataContext = _login;
        Login.ShowCancel = false;
        LoginPage.IsVisible = true;
        AppRoot.IsVisible = false;
    }

    private async void OnLoginClosed()
    {
        if (_login?.Result is not { } client) return;
        _login.RequestClose -= OnLoginClosed;
        if (_vm is not null) await _vm.DisposeAsync();
        _vm = new MainViewModel(client, new Dialogs(this), _settings);
        _vm.PropertyChanged += OnVmPropertyChanged;
        _vm.Homelab.DetailRequested += () => { if (Top?.Page != ServicePage) Push(new Entry(ServicePage)); };
        DataContext = _vm;
        LoginPage.IsVisible = false;
        AppRoot.IsVisible = true;
        ShowRoot(HomelabPage);
        UpdateKeyTargets();
        await _vm.StartAsync();
    }

    private async void OnDisconnect(object? sender, RoutedEventArgs e)
    {
        ExitFullScreen();
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnVmPropertyChanged;
            await _vm.DisposeAsync();
            _vm = null;
            DataContext = null;
        }
        ShowLogin();
    }

    private async void OnAbout(object? sender, RoutedEventArgs e) => await AboutDialog.ShowAsync(this);

    // ------------------------------------------------------------ import from the Windows app

    private async void OnImportSettings(object? sender, RoutedEventArgs e)
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return;
        try
        {
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Settings file exported from Homelab Desk on Windows",
                AllowMultiple = false,
            });
            if (files.Count == 0) return;
            string json;
            await using (var s = await files[0].OpenReadAsync())
            using (var r = new StreamReader(s))
                json = await r.ReadToEndAsync();

            var result = SettingsTransfer.Import(json, _settings);
            int services;
            if (_vm is not null)
                services = _vm.Homelab.ImportServices(result.Services);   // saves the settings too
            else
            {
                SettingsTransfer.MergeServices(_settings, result.Services);
                services = result.Services.Count;
                ProfileStore.Save(_settings);
            }
            if (_vm is null) ShowLogin();   // shows the imported connections
            await new Dialogs(this).ShowTextAsync("Imported",
                $"Imported {result.Profiles} Proxmox connection(s) and {services} homelab service(s).\n\n" +
                "Passwords are now saved encrypted on this phone. Delete the settings file from your Downloads, because it has them in plain text.");
        }
        catch (Exception ex)
        {
            await new Dialogs(this).ShowTextAsync("Import failed", ex.Message);
        }
    }

    // ------------------------------------------------------------ navigation

    private Entry? Top => _stack.Count > 0 ? _stack[^1] : null;

    private void ShowRoot(Control page)
    {
        _stack.Clear();
        _stack.Add(new Entry(page));
        Apply();
    }

    private void Push(Entry e)
    {
        _stack.Add(e);
        Apply();
    }

    private void Pop()
    {
        if (_stack.Count <= 1) return;
        var left = _stack[^1];
        _stack.RemoveAt(_stack.Count - 1);
        if (left.Page == ResourcePage && _vm?.IsConsoleConnected == true && Top?.Page != ResourcePage)
            _ = _vm.CloseConsoleCommand.ExecuteAsync(null);   // leaving the guest: close its console
        if (Top is { Page: var p, Item: { } item } && p == ResourcePage && _vm is not null)
            _vm.SelectedItem = item;
        Apply();
    }

    private void Apply()
    {
        var page = Top?.Page ?? HomelabPage;
        foreach (var c in Pages.Children) c.IsVisible = c == page;
        BackButton.IsVisible = _stack.Count > 1;
        var root = _stack.Count > 0 ? _stack[0].Page : HomelabPage;
        NavHomelab.IsChecked = root == HomelabPage;
        NavProxmox.IsChecked = root == ProxmoxPage;
        NavTasks.IsChecked = root == TasksPage;
        PageTitle.Text = page == HomelabPage ? "Homelab"
            : page == ServicePage ? _vm?.Homelab.Selected?.Config.Name ?? "Service"
            : page == ProxmoxPage ? "Proxmox"
            : page == ResourcePage ? _vm?.SelectedItem?.Title ?? "Proxmox"
            : page == TasksPage ? "Tasks" : "Homelab Desk";
    }

    private void OnBack(object? sender, RoutedEventArgs e) => GoBack();

    private void OnNav(object? sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: string tag }) return;
        Modal.CloseTop();
        ShowRoot(tag switch { "proxmox" => ProxmoxPage, "tasks" => TasksPage, _ => HomelabPage });
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.SelectedItem):
                if (Top?.Page == ResourcePage) { _stack[^1] = _stack[^1] with { Item = _vm?.SelectedItem }; Apply(); }
                break;
            case nameof(MainViewModel.ConsoleClient):
            case nameof(MainViewModel.TerminalSession):
                UpdateKeyTargets();
                if (_vm is { IsConsoleConnected: false } && FullScreenLayer.IsVisible) ExitFullScreen();
                break;
        }
    }

    private void UpdateKeyTargets()
    {
        IKeyTarget target = _vm?.IsTerminalConnected == true ? Term : Vnc;
        ConsoleKeys.Target = target;
        FullScreenKeys.Target = target;
    }

    // ------------------------------------------------------------ homelab

    private void OnTileTapped(object? sender, TappedEventArgs e)
    {
        if (IsInButton(e.Source as Visual)) return;
        if (sender is Control { DataContext: ServiceTileViewModel tile } && _vm is not null)
            _vm.Homelab.OpenDetailCommand.Execute(tile);   // raises DetailRequested → service page
    }

    private static bool IsInButton(Visual? v)
    {
        for (; v is not null; v = v.GetVisualParent())
        {
            if (v is Button) return true;
            if (v is Border b && b.Classes.Contains("phoneTile")) return false;
        }
        return false;
    }

    /// <summary>Tailscale device name tapped: Ping / copy menu.</summary>
    private void OnTailscaleDeviceClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.DataContext is not TsDeviceRow row || _vm?.Homelab.Selected?.Tailscale is not { } ts) return;
        var menu = new MenuFlyout
        {
            ItemsSource = new List<Control>
            {
                new MenuItem { Header = $"Ping {row.Name}", Command = ts.PingCommand, CommandParameter = row },
                new Separator(),
                new MenuItem { Header = $"Copy IP ({row.Ip})", Command = ts.CopyIpCommand, CommandParameter = row },
                new MenuItem { Header = "Copy DNS name", Command = ts.CopyNameCommand, CommandParameter = row },
            },
        };
        menu.ShowAt(b);
    }

    // ------------------------------------------------------------ proxmox

    private void OnTreeTapped(object? sender, TappedEventArgs e)
    {
        if (_vm is null) return;
        ResourceViewModel? item = null;
        for (var v = e.Source as Visual; v is not null && v != PhoneTree; v = v.GetVisualParent())
        {
            if (v is ToggleButton) return;   // the expand arrow
            if (v is TreeViewItem { DataContext: ResourceViewModel r }) { item = r; break; }
        }
        if (item is null) return;
        _vm.SelectedItem = item;
        Push(new Entry(ResourcePage, item));
    }

    /// <summary>A guest or storage row on a node's / the datacenter's Summary: open it (Back returns here).</summary>
    private void OnGuestRowTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Control { DataContext: ResourceViewModel r } || _vm is null) return;
        _vm.SelectedItem = r;
        Push(new Entry(ResourcePage, r));
    }

    private void OnPhoneConsole(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        _vm.SelectedTab = MainViewModel.TabConsole;
        if (!_vm.IsConsoleConnected) _vm.OpenConsoleCommand.Execute(null);
    }

    private async void OnTerminalPaste(object? sender, RoutedEventArgs e) => await Term.PasteAsync();

    private void OnTaskTapped(object? sender, TappedEventArgs e)
    {
        if (_vm?.SelectedTask is { } t) _vm.ShowTaskLogCommand.Execute(t);
    }

    // ------------------------------------------------------------ full-screen console

    private void OnConsoleFullScreen(object? sender, RoutedEventArgs e)
    {
        if (_vm is not { IsConsoleConnected: true } || FullScreenLayer.IsVisible) return;
        ConsoleHost.Child = null;
        FullScreenSurface.Children.Add(ConsoleSurface);
        FullScreenLayer.IsVisible = true;
        Platform.SetImmersive?.Invoke(true);
        Vnc.ResetZoom();
    }

    private void OnExitFullScreen(object? sender, RoutedEventArgs e) => ExitFullScreen();

    private void ExitFullScreen()
    {
        if (!FullScreenLayer.IsVisible) return;
        FullScreenSurface.Children.Remove(ConsoleSurface);
        ConsoleHost.Child = ConsoleSurface;
        FullScreenLayer.IsVisible = false;
        Platform.SetImmersive?.Invoke(false);
        Vnc.ResetZoom();
    }
}
