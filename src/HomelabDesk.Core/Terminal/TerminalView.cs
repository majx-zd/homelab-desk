using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Threading;

namespace ProxmoxDesk.Terminal;

/// <summary>
/// Draws a <see cref="VtScreen"/> and turns keyboard and mouse into terminal input.
/// Select with the mouse to copy (Ctrl+Shift+C, or the right-click menu), paste with Ctrl+Shift+V / Shift+Insert / right-click.
/// The mouse wheel scrolls back through history.
/// </summary>
public sealed class TerminalView : Control, Controls.IKeyTarget
{
    public static readonly StyledProperty<TermSession?> SessionProperty =
        AvaloniaProperty.Register<TerminalView, TermSession?>(nameof(Session));
    public static readonly StyledProperty<double> FontSizeProperty =
        AvaloniaProperty.Register<TerminalView, double>(nameof(FontSize), 14);

    public TermSession? Session { get => GetValue(SessionProperty); set => SetValue(SessionProperty, value); }
    public double FontSize { get => GetValue(FontSizeProperty); set => SetValue(FontSizeProperty, value); }

    private static readonly FontFamily Mono = new("Cascadia Mono,Consolas,DejaVu Sans Mono,Liberation Mono,Menlo,monospace");
    private Typeface _regular = new(Mono), _bold = new(Mono, FontStyle.Normal, FontWeight.Bold);
    private double _cw = 8, _ch = 17;
    private int _scrollOffset;   // lines scrolled back into history
    private (int Line, int Col)? _selStart, _selEnd;
    private bool _selecting;
    private readonly DispatcherTimer _blink;
    private bool _blinkOn = true;

    private static readonly Color Background = Color.Parse("#0E1116");
    private static readonly Color Foreground = Color.Parse("#D7DCE2");
    private static readonly Color[] Palette = BuildPalette();

    static TerminalView()
    {
        FocusableProperty.OverrideDefaultValue<TerminalView>(true);
        AffectsMeasure<TerminalView>(FontSizeProperty);
    }

    public TerminalView()
    {
        Cursor = new Cursor(StandardCursorType.Ibeam);
        ClipToBounds = true;
        _blink = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _blink.Tick += (_, _) => { _blinkOn = !_blinkOn; InvalidateVisual(); };
        var menu = new ContextMenu();
        var copy = new MenuItem { Header = "Copy", InputGesture = new KeyGesture(Key.C, KeyModifiers.Control | KeyModifiers.Shift) };
        var paste = new MenuItem { Header = "Paste", InputGesture = new KeyGesture(Key.V, KeyModifiers.Control | KeyModifiers.Shift) };
        var all = new MenuItem { Header = "Select all" };
        copy.Click += async (_, _) => await CopyAsync();
        paste.Click += async (_, _) => await PasteAsync();
        all.Click += (_, _) => SelectAll();
        menu.ItemsSource = new object[] { copy, paste, new Separator(), all };
        ContextMenu = menu;
    }

    private static Color[] BuildPalette()
    {
        var p = new Color[256];
        string[] basic =
        {
            "#1D2128", "#E06C75", "#98C379", "#E5C07B", "#61AFEF", "#C678DD", "#56B6C2", "#D7DCE2",
            "#5C6370", "#FF7A85", "#B5E890", "#FFD787", "#82C4FF", "#E09BFF", "#7FDCE8", "#FFFFFF",
        };
        for (int i = 0; i < 16; i++) p[i] = Color.Parse(basic[i]);
        int[] steps = { 0, 95, 135, 175, 215, 255 };
        for (int i = 0; i < 216; i++) p[16 + i] = Color.FromRgb((byte)steps[i / 36], (byte)steps[i / 6 % 6], (byte)steps[i % 6]);
        for (int i = 0; i < 24; i++) { var v = (byte)(8 + i * 10); p[232 + i] = Color.FromRgb(v, v, v); }
        return p;
    }

    private static Color ToColor(int c, bool fg) => c switch
    {
        -1 => fg ? Foreground : Background,
        >= 0x1000000 => Color.FromRgb((byte)(c >> 16), (byte)(c >> 8), (byte)c),
        _ => Palette[c & 255],
    };

    // ------------------------------------------------------------ session wiring

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SessionProperty)
        {
            if (change.OldValue is TermSession old) old.Changed -= OnChanged;
            if (change.NewValue is TermSession s)
            {
                s.Changed += OnChanged;
                _scrollOffset = 0; _selStart = _selEnd = null;
                SendSize();
                _blink.Start();
                Dispatcher.UIThread.Post(() => Focus());
            }
            else _blink.Stop();
            InvalidateVisual();
        }
        else if (change.Property == FontSizeProperty) { MeasureCell(); SendSize(); InvalidateVisual(); }
        else if (change.Property == BoundsProperty) SendSize();
    }

    private void OnChanged()
    {
        _blinkOn = true;
        InvalidateVisual();
    }

    private void MeasureCell()
    {
        var ft = new FormattedText("MMMMMMMMMM", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _regular, FontSize, Brushes.White);
        _cw = Math.Max(1, ft.Width / 10);
        _ch = Math.Max(1, Math.Ceiling(ft.Height));
    }

    private (int Cols, int Rows) GridSize()
    {
        if (_cw <= 1) MeasureCell();
        return ((int)Math.Max(10, (Bounds.Width - 8) / _cw), (int)Math.Max(4, (Bounds.Height - 8) / _ch));
    }

    private void SendSize()
    {
        if (Session is not { } s || Bounds.Width < 20 || Bounds.Height < 20) return;
        var (cols, rows) = GridSize();
        if (cols != s.Screen.Cols || rows != s.Screen.Rows) _ = s.ResizeAsync(cols, rows);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        MeasureCell();
        return new Size(double.IsInfinity(availableSize.Width) ? 800 : availableSize.Width, double.IsInfinity(availableSize.Height) ? 500 : availableSize.Height);
    }

    // ------------------------------------------------------------ drawing

    public override void Render(DrawingContext ctx)
    {
        ctx.FillRectangle(new SolidColorBrush(Background), new Rect(Bounds.Size));
        if (Session is not { } s)
            return;
        var scr = s.Screen;
        lock (scr)
        {
            var rows = scr.Rows;
            var first = scr.Scrollback.Count - _scrollOffset;   // absolute line at the top of the view
            const double pad = 4;
            for (int r = 0; r < rows; r++)
            {
                var abs = first + r;
                if (abs < 0) continue;
                var line = scr.AbsLine(abs);
                var y = pad + r * _ch;
                int i = 0;
                while (i < line.Length)
                {
                    var start = i;
                    var cell = line[i];
                    var sel = IsSelected(abs, i);
                    var sb = new StringBuilder();
                    while (i < line.Length && line[i].SameStyle(cell) && IsSelected(abs, i) == sel)
                    {
                        var ch = line[i].Ch;
                        if (ch != 0) sb.Append(ch < 0x10000 ? ((char)ch).ToString() : char.ConvertFromUtf32(ch));
                        i++;
                    }
                    DrawRun(ctx, cell, sel, sb.ToString(), pad + start * _cw, y, (i - start) * _cw);
                }
            }
            // cursor
            if (scr.CursorVisible && _scrollOffset == 0 && (_blinkOn || !IsFocused))
            {
                var rect = new Rect(pad + scr.CursorX * _cw, pad + scr.CursorY * _ch, _cw, _ch);
                if (IsFocused) ctx.FillRectangle(new SolidColorBrush(Color.FromArgb(200, 255, 138, 30)), rect);
                else ctx.DrawRectangle(new Pen(new SolidColorBrush(Color.FromRgb(255, 138, 30)), 1), rect.Deflate(0.5));
            }
            if (_scrollOffset > 0)
            {
                var t = new FormattedText($" ↑ {_scrollOffset} lines back · type or scroll down to return ", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _regular, 11, Brushes.Black);
                var r = new Rect(Bounds.Width - t.Width - 12, 4, t.Width + 8, t.Height + 2);
                ctx.FillRectangle(new SolidColorBrush(Color.FromRgb(255, 138, 30)), r);
                ctx.DrawText(t, new Point(r.X + 4, r.Y + 1));
            }
        }
    }

    private void DrawRun(DrawingContext ctx, Cell cell, bool selected, string text, double x, double y, double width)
    {
        var fg = ToColor(cell.Fg is >= 0 and < 8 && cell.Attr.HasFlag(CellAttr.Bold) ? cell.Fg + 8 : cell.Fg, true);
        var bg = ToColor(cell.Bg, false);
        if (cell.Attr.HasFlag(CellAttr.Inverse)) (fg, bg) = (bg, fg);
        if (selected) { bg = Color.FromRgb(60, 90, 140); }
        if (cell.Attr.HasFlag(CellAttr.Dim)) fg = Color.FromArgb(160, fg.R, fg.G, fg.B);
        if (bg != Background || selected) ctx.FillRectangle(new SolidColorBrush(bg), new Rect(x, y, width, _ch));
        if (cell.Attr.HasFlag(CellAttr.Hidden) || string.IsNullOrWhiteSpace(text)) return;
        var brush = new SolidColorBrush(fg);
        var face = cell.Attr.HasFlag(CellAttr.Bold) ? _bold : _regular;
        if (cell.Attr.HasFlag(CellAttr.Italic)) face = new Typeface(Mono, FontStyle.Italic, face.Weight);
        // draw each character on its own grid position so wide glyphs and font fallbacks don't drift
        var simple = text.All(c => c < 0x2500 && c != '\t');
        if (simple)
        {
            var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, FontSize, brush);
            ctx.DrawText(ft, new Point(x, y));
        }
        else
        {
            var col = 0;
            foreach (var r in text.EnumerateRunes())
            {
                var s = r.ToString();
                var ft = new FormattedText(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, FontSize, brush);
                if (s != " ") ctx.DrawText(ft, new Point(x + col * _cw, y));
                col += r.Value is >= 0x1100 && ft.Width > _cw * 1.5 ? 2 : 1;
            }
        }
        if (cell.Attr.HasFlag(CellAttr.Underline)) ctx.DrawLine(new Pen(brush, 1), new Point(x, y + _ch - 2), new Point(x + width, y + _ch - 2));
        if (cell.Attr.HasFlag(CellAttr.Strike)) ctx.DrawLine(new Pen(brush, 1), new Point(x, y + _ch / 2), new Point(x + width, y + _ch / 2));
    }

    // ------------------------------------------------------------ selection

    private (int Line, int Col) CellAt(Point p)
    {
        var scr = Session!.Screen;
        var col = Math.Clamp((int)((p.X - 4) / _cw), 0, scr.Cols - 1);
        var row = Math.Clamp((int)((p.Y - 4) / _ch), 0, scr.Rows - 1);
        return (scr.Scrollback.Count - _scrollOffset + row, col);
    }

    private ((int Line, int Col) A, (int Line, int Col) B)? Selection()
    {
        if (_selStart is not { } a || _selEnd is not { } b || a == b) return null;
        return (a.Line < b.Line || (a.Line == b.Line && a.Col <= b.Col)) ? (a, b) : (b, a);
    }

    private bool IsSelected(int line, int col)
    {
        if (Selection() is not { } s) return false;
        if (line < s.A.Line || line > s.B.Line) return false;
        if (line == s.A.Line && col < s.A.Col) return false;
        if (line == s.B.Line && col > s.B.Col) return false;
        return true;
    }

    private void SelectAll()
    {
        if (Session is not { } s) return;
        _selStart = (0, 0);
        _selEnd = (s.Screen.TotalLines - 1, s.Screen.Cols - 1);
        InvalidateVisual();
    }

    public string? SelectedText()
    {
        if (Session is not { } s || Selection() is not { } sel) return null;
        lock (s.Screen) return s.Screen.GetText(sel.A.Line, sel.A.Col, sel.B.Line, sel.B.Col);
    }

    public async Task CopyAsync()
    {
        if (SelectedText() is { Length: > 0 } t && TopLevel.GetTopLevel(this)?.Clipboard is { } cb) await cb.SetTextAsync(t);
    }

    public async Task PasteAsync()
    {
        if (Session is not { } s || TopLevel.GetTopLevel(this)?.Clipboard is not { } cb) return;
        var text = await cb.TryGetTextAsync();
        if (!string.IsNullOrEmpty(text)) { _scrollOffset = 0; await s.PasteAsync(text); }
    }

    // touch: drag scrolls (history, or arrow keys in full-screen programs); long press opens Copy / Paste
    private double? _touchY;
    private double _touchAccum;

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.Pointer.Type == PointerType.Touch)
        {
            _touchY = e.GetPosition(this).Y; _touchAccum = 0;
            return;
        }
        Focus();
        if (Session is null) return;
        var pt = e.GetCurrentPoint(this);
        if (pt.Properties.IsMiddleButtonPressed) { _ = PasteAsync(); e.Handled = true; return; }
        if (!pt.Properties.IsLeftButtonPressed) return;
        var c = CellAt(pt.Position);
        if (e.ClickCount == 2)
        {
            SelectWord(c);
        }
        else
        {
            _selStart = _selEnd = c;
            _selecting = true;
            e.Pointer.Capture(this);
        }
        InvalidateVisual();
        e.Handled = true;
    }

    private void SelectWord((int Line, int Col) c)
    {
        var line = Session!.Screen.AbsLine(c.Line);
        static bool W(int ch) => ch > ' ' && !"\"'`()[]{}<>|,;".Contains((char)Math.Min(ch, 0xFFFF));
        int a = c.Col, b = c.Col;
        while (a > 0 && W(line[a - 1].Ch)) a--;
        while (b < line.Length - 1 && W(line[b + 1].Ch)) b++;
        _selStart = (c.Line, a); _selEnd = (c.Line, b);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (e.Pointer.Type == PointerType.Touch && _touchY is { } y0 && Session is { } ts)
        {
            var y = e.GetPosition(this).Y;
            _touchAccum += y - y0;
            _touchY = y;
            var lines = (int)(_touchAccum / _ch);
            if (lines != 0)
            {
                _touchAccum -= lines * _ch;
                ScrollLines(ts, lines);
            }
            e.Handled = true;
            return;
        }
        if (!_selecting || Session is null) return;
        _selEnd = CellAt(e.GetPosition(this));
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.Pointer.Type == PointerType.Touch) { _touchY = null; return; }
        if (!_selecting) return;
        _selecting = false;
        e.Pointer.Capture(null);
        if (Selection() is null) { _selStart = _selEnd = null; InvalidateVisual(); }
    }

    private void ScrollLines(TermSession s, int lines)
    {
        if (s.Screen.AltScreen)
        {
            var key = lines > 0 ? (s.Screen.AppCursorKeys ? "\x1bOA" : "\x1b[A") : (s.Screen.AppCursorKeys ? "\x1bOB" : "\x1b[B");
            _ = s.SendInputAsync(string.Concat(Enumerable.Repeat(key, Math.Abs(lines))));
        }
        else
        {
            _scrollOffset = Math.Clamp(_scrollOffset + lines, 0, s.Screen.Scrollback.Count);
            InvalidateVisual();
        }
    }

    // ------------------------------------------------------------ on-screen keyboard (IKeyTarget)

    public void SendText(string text, KeyModifiers modifiers)
    {
        if (Session is not { } s || text.Length == 0) return;
        _scrollOffset = 0; _selStart = _selEnd = null;
        if (modifiers.HasFlag(KeyModifiers.Control))
        {
            var sb = new System.Text.StringBuilder();
            foreach (var ch in text)
            {
                var c = char.ToLowerInvariant(ch);
                sb.Append(c is >= 'a' and <= 'z' ? (char)(c - 'a' + 1) : c switch { ' ' or '2' or '@' => '\0', '[' or '3' => '\x1b', '\\' or '4' => '\x1c', ']' or '5' => '\x1d', '6' or '^' => '\x1e', '-' or '7' or '/' or '_' => '\x1f', _ => ch });
            }
            text = sb.ToString();
        }
        if (modifiers.HasFlag(KeyModifiers.Alt)) text = "\x1b" + text;
        _ = s.SendInputAsync(text);
        InvalidateVisual();
    }

    public void SendKey(Key key, KeyModifiers modifiers)
    {
        if (Session is not { } s) return;
        var m = modifiers;
        var seq = KeySequence(key, m.HasFlag(KeyModifiers.Control), m.HasFlag(KeyModifiers.Shift), m.HasFlag(KeyModifiers.Alt), s.Screen.AppCursorKeys);
        if (seq is null) return;
        _scrollOffset = 0; _selStart = _selEnd = null;
        _ = s.SendInputAsync(seq);
        InvalidateVisual();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (Session is not { } s) return;
        if (s.Screen.AltScreen)
        {
            // full-screen programs (less, vim, htop) get arrow keys instead
            var key = e.Delta.Y > 0 ? (s.Screen.AppCursorKeys ? "\x1bOA" : "\x1b[A") : (s.Screen.AppCursorKeys ? "\x1bOB" : "\x1b[B");
            _ = s.SendInputAsync(string.Concat(Enumerable.Repeat(key, 3)));
        }
        else
        {
            _scrollOffset = Math.Clamp(_scrollOffset + (int)Math.Round(e.Delta.Y * 3), 0, s.Screen.Scrollback.Count);
            InvalidateVisual();
        }
        e.Handled = true;
    }

    // ------------------------------------------------------------ keyboard

    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        if (Session is not { } s || string.IsNullOrEmpty(e.Text)) return;
        _scrollOffset = 0; _selStart = _selEnd = null;
        _ = s.SendInputAsync(e.Text);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (Session is not { } s) return;
        var m = e.KeyModifiers;
        bool ctrl = m.HasFlag(KeyModifiers.Control), shift = m.HasFlag(KeyModifiers.Shift), alt = m.HasFlag(KeyModifiers.Alt);

        // clipboard and scrollback shortcuts
        if (ctrl && shift && e.Key == Key.C) { _ = CopyAsync(); e.Handled = true; return; }
        if ((ctrl && shift && e.Key == Key.V) || (shift && e.Key == Key.Insert)) { _ = PasteAsync(); e.Handled = true; return; }
        if (ctrl && e.Key == Key.Insert) { _ = CopyAsync(); e.Handled = true; return; }
        if (shift && e.Key is Key.PageUp or Key.PageDown && !s.Screen.AltScreen)
        {
            var page = Math.Max(1, s.Screen.Rows - 2);
            _scrollOffset = Math.Clamp(_scrollOffset + (e.Key == Key.PageUp ? page : -page), 0, s.Screen.Scrollback.Count);
            InvalidateVisual(); e.Handled = true; return;
        }

        var seq = KeySequence(e.Key, ctrl, shift, alt, s.Screen.AppCursorKeys);
        if (seq is null) return;   // printable keys arrive through OnTextInput
        _scrollOffset = 0; _selStart = _selEnd = null;
        _ = s.SendInputAsync(seq);
        e.Handled = true;
    }

    private static string? KeySequence(Key key, bool ctrl, bool shift, bool alt, bool app)
    {
        int mod = 1 + (shift ? 1 : 0) + (alt ? 2 : 0) + (ctrl ? 4 : 0);
        string Csi(string final) => mod > 1 ? $"\x1b[1;{mod}{final}" : (app ? $"\x1bO{final}" : $"\x1b[{final}");
        string Tilde(int n) => mod > 1 ? $"\x1b[{n};{mod}~" : $"\x1b[{n}~";
        switch (key)
        {
            case Key.Enter: return alt ? "\x1b\r" : "\r";
            case Key.Back: return ctrl ? "\x08" : alt ? "\x1b\x7f" : "\x7f";
            case Key.Tab: return shift ? "\x1b[Z" : "\t";
            case Key.Escape: return "\x1b";
            case Key.Up: return Csi("A");
            case Key.Down: return Csi("B");
            case Key.Right: return Csi("C");
            case Key.Left: return Csi("D");
            case Key.Home: return Csi("H");
            case Key.End: return Csi("F");
            case Key.Insert: return Tilde(2);
            case Key.Delete: return Tilde(3);
            case Key.PageUp: return Tilde(5);
            case Key.PageDown: return Tilde(6);
            case >= Key.F1 and <= Key.F4: return mod > 1 ? $"\x1b[1;{mod}{"PQRS"[key - Key.F1]}" : $"\x1bO{"PQRS"[key - Key.F1]}";
            case >= Key.F5 and <= Key.F12: return Tilde(new[] { 15, 17, 18, 19, 20, 21, 23, 24 }[key - Key.F5]);
        }
        if (ctrl && !alt)
        {
            if (key is >= Key.A and <= Key.Z) return ((char)(key - Key.A + 1)).ToString();
            return key switch
            {
                Key.Space or Key.D2 => "\0",
                Key.OemOpenBrackets or Key.D3 => "\x1b",
                Key.OemPipe or Key.OemBackslash or Key.D4 => "\x1c",
                Key.OemCloseBrackets or Key.D5 => "\x1d",
                Key.D6 => "\x1e",
                Key.OemMinus or Key.D7 or Key.OemQuestion => "\x1f",
                Key.D8 => "\x7f",
                _ => null,
            };
        }
        if (alt && !ctrl && key is >= Key.A and <= Key.Z)
            return "\x1b" + (char)((shift ? 'A' : 'a') + (key - Key.A));
        return null;
    }

    protected override void OnGotFocus(GotFocusEventArgs e) { base.OnGotFocus(e); InvalidateVisual(); }
    protected override void OnLostFocus(Avalonia.Interactivity.RoutedEventArgs e) { base.OnLostFocus(e); InvalidateVisual(); }
}
