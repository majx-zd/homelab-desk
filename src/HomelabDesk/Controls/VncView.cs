using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using ProxmoxDesk.Vnc;

namespace ProxmoxDesk.Controls;

/// <summary>Displays an <see cref="RfbClient"/> framebuffer and forwards keyboard and mouse input to it.</summary>
public sealed class VncView : Control
{
    public static readonly StyledProperty<RfbClient?> ClientProperty =
        AvaloniaProperty.Register<VncView, RfbClient?>(nameof(Client));

    public static readonly StyledProperty<bool> ScaleToFitProperty =
        AvaloniaProperty.Register<VncView, bool>(nameof(ScaleToFit), true);

    /// <summary>With <see cref="ScaleToFit"/>: fill the whole area instead of keeping the remote screen's shape.</summary>
    public static readonly StyledProperty<bool> StretchProperty =
        AvaloniaProperty.Register<VncView, bool>(nameof(Stretch));

    private WriteableBitmap? _bitmap;
    private int _pendingBlit;
    private readonly Dictionary<Key, uint> _heldKeys = new();
    private Rect _dest;

    static VncView()
    {
        FocusableProperty.OverrideDefaultValue<VncView>(true);
        AffectsRender<VncView>(ScaleToFitProperty, StretchProperty);
        AffectsMeasure<VncView>(ScaleToFitProperty);
    }

    public VncView()
    {
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality);
        ClipToBounds = true;
    }

    public RfbClient? Client { get => GetValue(ClientProperty); set => SetValue(ClientProperty, value); }
    public bool ScaleToFit { get => GetValue(ScaleToFitProperty); set => SetValue(ScaleToFitProperty, value); }
    public bool Stretch { get => GetValue(StretchProperty); set => SetValue(StretchProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != ClientProperty) return;

        if (change.OldValue is RfbClient old)
        {
            old.FramebufferUpdated -= OnFramebufferUpdated;
            old.Resized -= OnFramebufferUpdated;
        }
        _bitmap?.Dispose();
        _bitmap = null;
        _heldKeys.Clear();
        if (change.NewValue is RfbClient c)
        {
            c.FramebufferUpdated += OnFramebufferUpdated;
            c.Resized += OnFramebufferUpdated;
            OnFramebufferUpdated();
            Dispatcher.UIThread.Post(() => Focus());
        }
        InvalidateMeasure();
        InvalidateVisual();
    }

    private void OnFramebufferUpdated()
    {
        // Coalesce: at most one pending copy to the UI thread at a time.
        if (Interlocked.Exchange(ref _pendingBlit, 1) == 1) return;
        Dispatcher.UIThread.Post(Blit, DispatcherPriority.Render);
    }

    private void Blit()
    {
        Interlocked.Exchange(ref _pendingBlit, 0);
        var c = Client;
        if (c is null) return;
        lock (c.FramebufferLock)
        {
            int w = c.Width, h = c.Height;
            if (w <= 0 || h <= 0) return;
            if (_bitmap is null || _bitmap.PixelSize.Width != w || _bitmap.PixelSize.Height != h)
            {
                _bitmap?.Dispose();
                _bitmap = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
                InvalidateMeasure();
            }
            using var fb = _bitmap.Lock();
            var rowBytes = w * 4;
            if (fb.RowBytes == rowBytes)
                Marshal.Copy(c.Framebuffer, 0, fb.Address, rowBytes * h);
            else
                for (int y = 0; y < h; y++)
                    Marshal.Copy(c.Framebuffer, y * rowBytes, fb.Address + y * fb.RowBytes, rowBytes);
        }
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (ScaleToFit || _bitmap is null) return new Size(0, 0);
        return new Size(_bitmap.PixelSize.Width, _bitmap.PixelSize.Height);
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Brushes.Black, new Rect(Bounds.Size));
        if (_bitmap is null)
            return;

        double bw = _bitmap.PixelSize.Width, bh = _bitmap.PixelSize.Height;
        if (ScaleToFit && Stretch)
        {
            _dest = new Rect(Bounds.Size);
        }
        else if (ScaleToFit)
        {
            var scale = Math.Min(Bounds.Width / bw, Bounds.Height / bh);
            if (scale <= 0 || double.IsNaN(scale)) return;
            var w = bw * scale; var h = bh * scale;
            _dest = new Rect((Bounds.Width - w) / 2, (Bounds.Height - h) / 2, w, h);
        }
        else
        {
            _dest = new Rect(0, 0, bw, bh);
        }
        context.DrawImage(_bitmap, new Rect(0, 0, bw, bh), _dest);
    }

    // ------------------------------------------------------------ mouse

    private (int x, int y) ToRemote(Point p)
    {
        var c = Client;
        if (c is null || _dest.Width <= 0 || _dest.Height <= 0) return (0, 0);
        var x = (p.X - _dest.X) * c.Width / _dest.Width;
        var y = (p.Y - _dest.Y) * c.Height / _dest.Height;
        return ((int)x, (int)y);
    }

    private static byte ButtonMask(PointerPointProperties p)
    {
        byte m = 0;
        if (p.IsLeftButtonPressed) m |= 1;
        if (p.IsMiddleButtonPressed) m |= 2;
        if (p.IsRightButtonPressed) m |= 4;
        return m;
    }

    private void SendPointer(PointerEventArgs e)
    {
        if (Client is not { } c) return;
        var pt = e.GetCurrentPoint(this);
        var (x, y) = ToRemote(pt.Position);
        _ = c.SendPointerAsync(x, y, ButtonMask(pt.Properties));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        e.Pointer.Capture(this);
        SendPointer(e);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        SendPointer(e);
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        SendPointer(e);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (Client is not { } c) return;
        var pt = e.GetCurrentPoint(this);
        var (x, y) = ToRemote(pt.Position);
        var baseMask = ButtonMask(pt.Properties);
        byte wheel = e.Delta.Y > 0 ? (byte)8 : e.Delta.Y < 0 ? (byte)16 : (byte)0;
        if (wheel == 0) return;
        _ = Task.Run(async () =>
        {
            await c.SendPointerAsync(x, y, (byte)(baseMask | wheel));
            await c.SendPointerAsync(x, y, baseMask);
        });
        e.Handled = true;
    }

    // ------------------------------------------------------------ keyboard

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (Client is not { } c) { base.OnKeyDown(e); return; }
        var sym = KeySyms.FromKeyEvent(e);
        if (sym != 0)
        {
            _heldKeys[e.Key] = sym;
            _ = c.SendKeyAsync(sym, true);
        }
        e.Handled = true; // keep Tab/arrows etc. inside the console
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (Client is not { } c) { base.OnKeyUp(e); return; }
        if (_heldKeys.Remove(e.Key, out var sym))
            _ = c.SendKeyAsync(sym, false);
        e.Handled = true;
    }

    protected override void OnLostFocus(Avalonia.Interactivity.RoutedEventArgs e)
    {
        base.OnLostFocus(e);
        ReleaseAllKeys();
    }

    private void ReleaseAllKeys()
    {
        if (Client is { } c)
            foreach (var sym in _heldKeys.Values)
                _ = c.SendKeyAsync(sym, false);
        _heldKeys.Clear();
    }
}
