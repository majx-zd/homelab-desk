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

/// <summary>Displays an <see cref="RfbClient"/> framebuffer and forwards keyboard, mouse and touch input to it.
/// Touch: tap = click, long press = right click, drag = drag with the left button,
/// two fingers = pinch to zoom and pan (or scroll the guest when not zoomed in).</summary>
public sealed class VncView : Control, IKeyTarget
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
        _zoom = 1; _pan = default;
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
        if (ScaleToFit && _zoom > 1.001)
        {
            var b = FitRect(bw, bh);
            _dest = ClampDest(new Rect(b.X * _zoom + _pan.X, b.Y * _zoom + _pan.Y, b.Width * _zoom, b.Height * _zoom));
        }
        else if (ScaleToFit && Stretch)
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

    private Rect FitRect(double bw, double bh)
    {
        if (Stretch) return new Rect(Bounds.Size);
        var scale = Math.Min(Bounds.Width / bw, Bounds.Height / bh);
        if (scale <= 0 || double.IsNaN(scale)) return default;
        var w = bw * scale; var h = bh * scale;
        return new Rect((Bounds.Width - w) / 2, (Bounds.Height - h) / 2, w, h);
    }

    /// <summary>Keeps the zoomed picture on screen: no empty space at an edge when it is bigger than the view.</summary>
    private Rect ClampDest(Rect d)
    {
        double x = d.Width <= Bounds.Width ? (Bounds.Width - d.Width) / 2 : Math.Clamp(d.X, Bounds.Width - d.Width, 0);
        double y = d.Height <= Bounds.Height ? (Bounds.Height - d.Height) / 2 : Math.Clamp(d.Y, Bounds.Height - d.Height, 0);
        _pan = new Vector(_pan.X + (x - d.X), _pan.Y + (y - d.Y));
        return new Rect(x, y, d.Width, d.Height);
    }

    /// <summary>Back to the whole screen (no zoom).</summary>
    public void ResetZoom() { _zoom = 1; _pan = default; InvalidateVisual(); }

    // ------------------------------------------------------------ touch

    private readonly Dictionary<IPointer, Point> _touches = new();
    private double _zoom = 1;
    private Vector _pan;
    private Point _touchStart, _touchLast;
    private bool _touchDragging, _longPressed, _multiTouch;
    private IDisposable? _longPressTimer;
    private double _pinchStartDist, _pinchStartZoom, _wheelAccum;
    private DateTime _touchStartTime;
    private Task _sendChain = Task.CompletedTask;

    /// <summary>Runs input sends one after another, so a click's press and release never overtake each other.</summary>
    private void Enqueue(Func<Task> send)
    {
        lock (_touches) _sendChain = _sendChain.ContinueWith(_ => send()).Unwrap();
    }
    private Point _pinchStartCenter, _pinchLastCenter;
    private Vector _pinchStartPan;

    private static bool IsTouch(PointerEventArgs e) => e.Pointer.Type == PointerType.Touch;

    private void TouchPressed(PointerPressedEventArgs e)
    {
        var pos = e.GetPosition(this);
        _touches[e.Pointer] = pos;
        e.Pointer.Capture(this);
        if (_touches.Count == 1)
        {
            _multiTouch = false; _touchDragging = false; _longPressed = false;
            _touchStart = _touchLast = pos;
            _touchStartTime = DateTime.UtcNow;
            _longPressTimer?.Dispose();
            _longPressTimer = DispatcherTimer.RunOnce(() =>
            {
                if (_touches.Count != 1 || _touchDragging || _multiTouch) return;
                _longPressed = true;
                Click(_touchStart, 4);   // right click
            }, TimeSpan.FromMilliseconds(550));
        }
        else if (_touches.Count == 2)
        {
            _longPressTimer?.Dispose();
            if (_touchDragging && Client is { } c)
            {
                var (x, y) = ToRemote(_touchLast);
                Enqueue(() => c.SendPointerAsync(x, y, 0));   // end the one-finger drag
            }
            _multiTouch = true; _touchDragging = false;
            var (a, b) = TwoTouches();
            _pinchStartDist = Math.Max(1, Distance(a, b));
            _pinchStartCenter = _pinchLastCenter = Mid(a, b);
            _pinchStartZoom = _zoom;
            _pinchStartPan = _pan;
            _wheelAccum = 0;
        }
        e.Handled = true;
    }

    private void TouchMoved(PointerEventArgs e)
    {
        if (!_touches.ContainsKey(e.Pointer)) return;
        var pos = e.GetPosition(this);
        _touches[e.Pointer] = pos;
        if (_multiTouch)
        {
            if (_touches.Count < 2) return;
            var (a, b) = TwoTouches();
            var center = Mid(a, b);
            var ratio = Distance(a, b) / _pinchStartDist;
            if (_zoom <= 1.001 && Math.Abs(ratio - 1) < 0.12)
            {
                // two-finger swipe without zooming: scroll wheel in the guest
                _wheelAccum += center.Y - _pinchLastCenter.Y;
                while (Math.Abs(_wheelAccum) >= 28)
                {
                    Wheel(center, _wheelAccum > 0 ? (byte)8 : (byte)16);
                    _wheelAccum -= Math.Sign(_wheelAccum) * 28;
                }
            }
            else
            {
                // pinch: keep the point under the fingers' first centre under their current centre
                var newZoom = Math.Clamp(_pinchStartZoom * ratio, 1, 6);
                var basePt = (_pinchStartCenter - _pinchStartPan) / _pinchStartZoom;
                _zoom = newZoom;
                _pan = new Vector(center.X - basePt.X * newZoom, center.Y - basePt.Y * newZoom);
                if (_zoom <= 1.001) _pan = default;
                InvalidateVisual();
            }
            _pinchLastCenter = center;
        }
        else if (Client is { } c)
        {
            if (!_touchDragging && !_longPressed && Distance(pos, _touchStart) > 12)
            {
                _touchDragging = true;
                _longPressTimer?.Dispose();
                var (sx, sy) = ToRemote(_touchStart);
                Enqueue(async () => { await c.SendPointerAsync(sx, sy, 0); await c.SendPointerAsync(sx, sy, 1); });
            }
            if (_touchDragging)
            {
                var (x, y) = ToRemote(pos);
                Enqueue(() => c.SendPointerAsync(x, y, 1));
            }
        }
        _touchLast = pos;
        e.Handled = true;
    }

    private void TouchReleased(PointerEventArgs e)
    {
        if (!_touches.Remove(e.Pointer)) return;
        e.Pointer.Capture(null);
        _longPressTimer?.Dispose();
        if (_touches.Count > 0) { e.Handled = true; return; }   // wait until every finger is up
        var pos = e.GetPosition(this);
        if (!_multiTouch && Client is { } c)
        {
            if (_touchDragging)
            {
                var (x, y) = ToRemote(pos);
                Enqueue(() => c.SendPointerAsync(x, y, 0));
            }
            else if (!_longPressed)
                Click(_touchStart, (DateTime.UtcNow - _touchStartTime).TotalMilliseconds >= 550 ? (byte)4 : (byte)1);   // held without the timer firing: still a right click
        }
        _touchDragging = false; _multiTouch = false; _longPressed = false;
        e.Handled = true;
    }

    private void Click(Point at, byte button)
    {
        if (Client is not { } c) return;
        var (x, y) = ToRemote(at);
        Enqueue(async () =>
        {
            await c.SendPointerAsync(x, y, 0);
            await c.SendPointerAsync(x, y, button);
            await Task.Delay(40);
            await c.SendPointerAsync(x, y, 0);
        });
    }

    private void Wheel(Point at, byte wheel)
    {
        if (Client is not { } c) return;
        var (x, y) = ToRemote(at);
        Enqueue(async () =>
        {
            await c.SendPointerAsync(x, y, wheel);
            await c.SendPointerAsync(x, y, 0);
        });
    }

    private (Point, Point) TwoTouches()
    {
        using var it = _touches.Values.GetEnumerator();
        it.MoveNext(); var a = it.Current;
        it.MoveNext(); var b = it.Current;
        return (a, b);
    }

    private static double Distance(Point a, Point b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
    private static Point Mid(Point a, Point b) => new((a.X + b.X) / 2, (a.Y + b.Y) / 2);

    // ------------------------------------------------------------ on-screen keyboard (IKeyTarget)

    private static IEnumerable<uint> ModifierSyms(KeyModifiers m)
    {
        if (m.HasFlag(KeyModifiers.Control)) yield return KeySyms.ControlL;
        if (m.HasFlag(KeyModifiers.Alt)) yield return KeySyms.AltL;
        if (m.HasFlag(KeyModifiers.Shift)) yield return KeySyms.ShiftL;
        if (m.HasFlag(KeyModifiers.Meta)) yield return KeySyms.SuperL;
    }

    private void Press(uint sym, KeyModifiers mods)
    {
        if (Client is not { } c || sym == 0) return;
        var m = ModifierSyms(mods).ToList();
        Enqueue(async () =>
        {
            foreach (var k in m) await c.SendKeyAsync(k, true);
            await c.SendKeyAsync(sym, true);
            await c.SendKeyAsync(sym, false);
            for (int i = m.Count - 1; i >= 0; i--) await c.SendKeyAsync(m[i], false);
        });
    }

    public void SendText(string text, KeyModifiers modifiers)
    {
        foreach (var ch in text)
        {
            var sym = KeySyms.FromChar(modifiers.HasFlag(KeyModifiers.Control) ? char.ToLowerInvariant(ch) : ch);
            Press(sym, modifiers);
        }
    }

    public void SendKey(Key key, KeyModifiers modifiers) => Press(KeySyms.FromKey(key), modifiers);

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
        if (IsTouch(e)) { TouchPressed(e); return; }
        Focus();
        e.Pointer.Capture(this);
        SendPointer(e);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (IsTouch(e)) { TouchReleased(e); return; }
        SendPointer(e);
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (IsTouch(e)) { TouchMoved(e); return; }
        SendPointer(e);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_touches.Remove(e.Pointer) && _touches.Count == 0) { _touchDragging = false; _multiTouch = false; }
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
