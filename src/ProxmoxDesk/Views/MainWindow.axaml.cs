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
        _vm = new MainViewModel(client, new Dialogs(this), _settings.RefreshSeconds);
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
}
