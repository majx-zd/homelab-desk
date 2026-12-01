using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace ProxmoxDesk.Views;

/// <summary>
/// A dialog that is a real window on the desktop and a full-screen sheet on a phone.
/// Has the small part of the <see cref="Window"/> API the code-built dialogs use (Title, Content, Opened, Close, ShowDialog).
/// </summary>
public sealed class Modal
{
    /// <summary>Phone only: the panel sheets are stacked on (set by the phone view).</summary>
    public static Panel? Layer { get; set; }

    /// <summary>Sheets currently shown on the phone, top last.</summary>
    private static readonly List<Modal> Stack = new();

    public string? Title { get; set; }
    public double Width { get; set; } = double.NaN;
    public double Height { get; set; } = double.NaN;
    public double MinWidth { get; set; }
    public double MinHeight { get; set; }
    public object? Content { get; set; }
    public SizeToContent SizeToContent { get; set; } = SizeToContent.Manual;
    public bool CanResize { get; set; } = true;
    public WindowStartupLocation WindowStartupLocation { get; set; } = WindowStartupLocation.CenterOwner;
    /// <summary>Phone: whether the sheet's own scroll viewer wraps the content (off for content that fills the screen itself).</summary>
    public bool ScrollOnPhone { get; set; } = true;

    public event EventHandler? Opened;
    public event EventHandler? Closed;

    private Window? _window;
    private Control? _sheet;
    private TaskCompletionSource<object?>? _tcs;
    private bool _closed;

    /// <summary>True when there is no desktop window to own dialogs, so sheets are used.</summary>
    public static bool UseSheets(Visual? owner) => Layer is not null && (Services.Platform.IsMobile || owner is null || TopLevel.GetTopLevel(owner) is not Window);

    public void Close(object? result = null)
    {
        if (_closed) return;
        if (_window is not null) { _window.Close(result); return; }
        _closed = true;
        if (_sheet is not null && Layer is not null) Layer.Children.Remove(_sheet);
        Stack.Remove(this);
        _tcs?.TrySetResult(result);
        Closed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Phone back button: closes the top sheet. False if no sheet is open.</summary>
    public static bool CloseTop()
    {
        if (Stack.Count == 0) return false;
        Stack[^1].Close();
        return true;
    }

    public static bool AnyOpen => Stack.Count > 0;

    public async Task<T> ShowDialog<T>(Visual owner)
    {
        var r = await ShowCore(owner, modal: true);
        return r is T t ? t : default!;
    }

    public Task ShowDialog(Visual owner) => ShowCore(owner, modal: true);

    /// <summary>Non-modal (desktop: a normal owned window).</summary>
    public void Show(Visual owner) => _ = ShowCore(owner, modal: false);

    public void Activate() => _window?.Activate();

    private Task<object?> ShowCore(Visual owner, bool modal)
    {
        if (!UseSheets(owner) && TopLevel.GetTopLevel(owner) is Window ownerWindow)
        {
            _window = new Window
            {
                Title = Title,
                Content = Content,
                SizeToContent = SizeToContent,
                CanResize = CanResize,
                WindowStartupLocation = WindowStartupLocation,
                MinWidth = MinWidth,
                MinHeight = MinHeight,
            };
            if (!double.IsNaN(Width)) _window.Width = Width;
            if (!double.IsNaN(Height)) _window.Height = Height;
            _window.Opened += (_, e) => Opened?.Invoke(this, e);
            _window.Closed += (_, e) => { _closed = true; Closed?.Invoke(this, e); };
            if (modal) return _window.ShowDialog<object?>(ownerWindow);
            _window.Show(ownerWindow);
            return Task.FromResult<object?>(null);
        }
        return ShowSheet();
    }

    private Task<object?> ShowSheet()
    {
        var layer = Layer ?? throw new InvalidOperationException("No window or sheet layer to show the dialog in.");
        _tcs = new TaskCompletionSource<object?>();
        var close = new Button { Content = "✕", Classes = { "sheetClose" }, VerticalAlignment = VerticalAlignment.Center };
        close.Click += (_, _) => Close();
        var header = new Border
        {
            Classes = { "sheetHeader" },
            Child = new DockPanel
            {
                Children =
                {
                    Dock(close, Avalonia.Controls.Dock.Right),
                    new TextBlock { Text = Title, Classes = { "sheetTitle" }, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis },
                },
            },
        };
        var body = Content as Control ?? new ContentControl { Content = Content };
        Control inner = ScrollOnPhone ? new ScrollViewer { Content = body, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled } : body;
        var sheet = new DockPanel { Children = { Dock(header, Avalonia.Controls.Dock.Top), inner } };
        _sheet = new Border { Classes = { "sheet" }, Child = sheet };
        layer.Children.Add(_sheet);
        Stack.Add(this);
        Avalonia.Threading.Dispatcher.UIThread.Post(() => Opened?.Invoke(this, EventArgs.Empty), Avalonia.Threading.DispatcherPriority.Loaded);
        return _tcs.Task;
    }

    private static Control Dock(Control c, Avalonia.Controls.Dock d)
    {
        DockPanel.SetDock(c, d);
        return c;
    }
}
