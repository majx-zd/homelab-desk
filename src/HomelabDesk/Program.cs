using Avalonia;

namespace ProxmoxDesk;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        App.PhoneLayout = args.Contains("--phone", StringComparer.OrdinalIgnoreCase);
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
