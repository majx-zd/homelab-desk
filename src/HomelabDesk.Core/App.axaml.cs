using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using ProxmoxDesk.Views;

namespace ProxmoxDesk;

public partial class App : Application
{
    /// <summary>Desktop only: show the phone layout in a phone-sized window (start with --phone). For trying the Android UI on a PC.</summary>
    public static bool PhoneLayout { get; set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = Avalonia.Controls.ShutdownMode.OnMainWindowClose;
            desktop.MainWindow = PhoneLayout
                ? new Avalonia.Controls.Window { Title = "Homelab Desk (phone layout)", Width = 412, Height = 892, Content = new PhoneView() }
                : new MainWindow();
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime single)
        {
            single.MainView = new PhoneView();   // Android
        }
        base.OnFrameworkInitializationCompleted();
    }
}
