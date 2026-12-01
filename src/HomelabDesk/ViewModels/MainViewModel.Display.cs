using Avalonia.Threading;
using ProxmoxDesk.Vnc;

namespace ProxmoxDesk.ViewModels;

/// <summary>VM console resolution (asks the guest to resize its display) and how the picture is scaled.</summary>
public partial class MainViewModel
{
    public const int ResolutionGuest = 0, ResolutionWindow = 1, ResolutionScreen = 2;

    public static IReadOnlyList<string> ResolutionChoices { get; } = new[]
    {
        "Resolution: set by the guest",
        "Match this window",
        "Match my screen",
        "1280 × 720 (16:9)",
        "1366 × 768 (16:9)",
        "1600 × 900 (16:9)",
        "1920 × 1080 (16:9)",
        "2560 × 1440 (16:9)",
        "3840 × 2160 (16:9 4K)",
        "1280 × 1024 (5:4)",
        "1680 × 1050 (16:10)",
        "1920 × 1200 (16:10)",
        "2560 × 1600 (16:10)",
        "2560 × 1080 (21:9)",
        "3440 × 1440 (21:9)",
        "3840 × 1600 (21:9)",
        "5120 × 1440 (32:9)",
        "1080 × 1920 (portrait)",
    };

    public static IReadOnlyList<string> ViewChoices { get; } = new[] { "Fit (keep shape)", "Stretch to fill", "Actual size (scroll)" };

    private int _consoleResolution = -1;
    /// <summary>Index into <see cref="ResolutionChoices"/>; saved in settings.</summary>
    public int ConsoleResolution
    {
        get => _consoleResolution < 0 ? (_consoleResolution = Math.Clamp(_settings.ConsoleResolution, 0, ResolutionChoices.Count - 1)) : _consoleResolution;
        set
        {
            if (value < 0 || !SetProperty(ref _consoleResolution, value)) return;
            _settings.ConsoleResolution = value; SaveSettingsQuietly();
            ApplyResolution(userAsked: true);
        }
    }

    private int _consoleView = -1;
    /// <summary>0 = fit (keep aspect), 1 = stretch to fill, 2 = actual size with scroll bars; saved in settings.</summary>
    public int ConsoleView
    {
        get => _consoleView < 0 ? (_consoleView = Math.Clamp(_settings.ConsoleView, 0, 2)) : _consoleView;
        set
        {
            if (value < 0 || !SetProperty(ref _consoleView, value)) return;
            _settings.ConsoleView = value; SaveSettingsQuietly();
            OnPropertyChanged(nameof(ConsoleScaleToFit)); OnPropertyChanged(nameof(ConsoleStretch));
        }
    }
    public bool ConsoleScaleToFit => ConsoleView != 2;
    public bool ConsoleStretch => ConsoleView == 1;

    /// <summary>The resolution picker only applies to VMs (QEMU); container and node consoles are text terminals.</summary>
    public bool ShowResolution => _consoleTarget is { IsQemu: true } || SelectedItem is { IsQemu: true };

    private (int W, int H) _viewport, _screen;
    private DispatcherTimer? _resizeDebounce;
    private string _consoleName = "";

    /// <summary>The view reports its size in physical pixels (and the monitor size) so "Match window/screen" can follow it.</summary>
    public void SetConsoleViewport(int width, int height, int screenWidth, int screenHeight)
    {
        _screen = (screenWidth, screenHeight);
        if (_viewport == (width, height)) return;
        _viewport = (width, height);
        if (ConsoleResolution != ResolutionWindow) return;
        _resizeDebounce ??= new DispatcherTimer(TimeSpan.FromMilliseconds(600), DispatcherPriority.Background, (_, _) =>
        {
            _resizeDebounce!.Stop();
            ApplyResolution(userAsked: false);
        });
        _resizeDebounce.Stop();
        _resizeDebounce.Start();
    }

    /// <summary>Full screen asks for exactly the monitor's size while it's open (when following the window).</summary>
    public void ApplyFullScreenResolution(int width, int height)
    {
        if (ConsoleResolution is ResolutionWindow or ResolutionScreen && ConsoleClient is { CanResize: true } c)
            _ = c.RequestDesktopSizeAsync(width & ~1, height & ~1);
    }

    public void RestoreConsoleResolution() => ApplyResolution(userAsked: false);

    private (int W, int H)? TargetSize()
    {
        switch (ConsoleResolution)
        {
            case ResolutionGuest: return null;
            case ResolutionWindow: return _viewport.W > 0 ? _viewport : null;
            case ResolutionScreen: return _screen.W > 0 ? _screen : null;
        }
        var text = ResolutionChoices[ConsoleResolution];
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return int.TryParse(parts[0], out var w) && int.TryParse(parts[2], out var h) ? (w, h) : null;
    }

    private void ApplyResolution(bool userAsked)
    {
        if (ConsoleClient is not { } c || TargetSize() is not { } t) return;
        if (!c.CanResize)
        {
            if (userAsked) ConsoleStatus = ResizeUnsupportedText;
            return;
        }
        // even sizes keep some guest drivers happy
        int w = t.W & ~1, h = t.H & ~1;
        if (w == c.Width && h == c.Height) return;
        ConsoleStatus = $"Asking {_consoleName} for {w}×{h}…";
        _ = c.RequestDesktopSizeAsync(w, h);
    }

    private const string ResizeUnsupportedText =
        "This VM can't change resolution from here. Set its Display to VirtIO-GPU (Hardware) and restart it, or change the resolution inside the guest. Fit/Stretch still scale the picture.";

    private void HookResize(RfbClient rfb, ResourceViewModel g)
    {
        _consoleName = g.Name;
        OnPropertyChanged(nameof(ShowResolution));
        rfb.ResizeSupported += () => Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(ConsoleClient, rfb)) ApplyResolution(userAsked: false);
        });
        rfb.ResizeResult += err => Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(ConsoleClient, rfb)) return;
            ConsoleStatus = err is null
                ? $"Connected to {g.Name}  ·  {rfb.Width}×{rfb.Height}"
                : $"The guest didn't change resolution: {err}. With a standard VGA display, change it inside the guest or switch Display to VirtIO-GPU.";
        });
        // If the server never reports resize support, say so once the user picked a fixed size.
        _ = Task.Delay(4000).ContinueWith(_ => Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(ConsoleClient, rfb) && !rfb.CanResize && g.IsQemu && ConsoleResolution != ResolutionGuest)
                ConsoleStatus = $"Connected to {g.Name}  ·  {rfb.Width}×{rfb.Height}  ·  " + ResizeUnsupportedText;
        }));
    }

    private void SaveSettingsQuietly()
    {
        try { Services.ProfileStore.Save(_settings); } catch { /* non-fatal */ }
    }
}
