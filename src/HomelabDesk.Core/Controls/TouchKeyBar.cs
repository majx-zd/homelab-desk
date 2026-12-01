using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace ProxmoxDesk.Controls;

/// <summary>Something that takes typed text and special keys: the VNC view or the text terminal.</summary>
public interface IKeyTarget
{
    void SendText(string text, KeyModifiers modifiers);
    void SendKey(Key key, KeyModifiers modifiers);
}

/// <summary>
/// Touch keyboard support for the consoles: a ⌨ button that brings up the phone's keyboard (through a hidden text box,
/// so the keyboard's own text input works), and a row of keys phones don't have: Esc, Tab, Ctrl, Alt, arrows, F-keys.
/// Ctrl and Alt are sticky: tap Ctrl, then C sends Ctrl+C.
/// </summary>
public sealed class TouchKeyBar : Border
{
    private const string Sentinel = "        ";   // keeps Backspace working when the box looks empty

    private readonly TextBox _input;
    private readonly ToggleButton _ctrl, _alt;
    private bool _resetting;

    public IKeyTarget? Target { get; set; }

    public TouchKeyBar()
    {
        Background = new SolidColorBrush(Color.Parse("#16191E"));
        BorderBrush = new SolidColorBrush(Color.Parse("#2A2F36"));
        BorderThickness = new Thickness(0, 1, 0, 0);
        Padding = new Thickness(2);

        _input = new TextBox
        {
            Text = Sentinel,
            Width = 2, Height = 2, MinWidth = 0, MinHeight = 0,
            Opacity = 0.01,
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            AcceptsReturn = false,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };
        TextInputOptions.SetShowSuggestions(_input, false);
        TextInputOptions.SetAutoCapitalization(_input, false);
        TextInputOptions.SetMultiline(_input, false);
        TextInputOptions.SetReturnKeyType(_input, TextInputReturnKeyType.Send);
        _input.TextChanged += OnTextChanged;
        _input.AddHandler(KeyDownEvent, OnInputKeyDown, RoutingStrategies.Tunnel);

        _ctrl = new ToggleButton { Content = "Ctrl" };
        _alt = new ToggleButton { Content = "Alt" };

        var keyboard = new Button { Content = "⌨", FontSize = 18 };
        keyboard.Click += (_, _) => ShowKeyboard();

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
        row.Children.Add(keyboard);
        row.Children.Add(Key("Esc", Avalonia.Input.Key.Escape));
        row.Children.Add(Key("Tab", Avalonia.Input.Key.Tab));
        row.Children.Add(_ctrl);
        row.Children.Add(_alt);
        row.Children.Add(Key("←", Avalonia.Input.Key.Left));
        row.Children.Add(Key("↑", Avalonia.Input.Key.Up));
        row.Children.Add(Key("↓", Avalonia.Input.Key.Down));
        row.Children.Add(Key("→", Avalonia.Input.Key.Right));
        row.Children.Add(Key("⏎", Avalonia.Input.Key.Enter));
        row.Children.Add(Key("⌫", Avalonia.Input.Key.Back));
        row.Children.Add(Key("Home", Avalonia.Input.Key.Home));
        row.Children.Add(Key("End", Avalonia.Input.Key.End));
        row.Children.Add(Key("PgUp", Avalonia.Input.Key.PageUp));
        row.Children.Add(Key("PgDn", Avalonia.Input.Key.PageDown));
        row.Children.Add(Key("Del", Avalonia.Input.Key.Delete));
        for (int i = 1; i <= 12; i++) row.Children.Add(Key("F" + i, Avalonia.Input.Key.F1 + (i - 1)));
        foreach (var c in row.Children.OfType<Control>())
        {
            c.MinHeight = 40; c.MinWidth = 44; c.Focusable = false;   // keep the focus (and the keyboard) on the hidden box
            if (c is TemplatedControl t) { t.Padding = new Thickness(8, 0); t.FontSize = Math.Max(t.FontSize, 14); }
            c.VerticalAlignment = VerticalAlignment.Stretch;
            if (c is ContentControl cc) { cc.HorizontalContentAlignment = HorizontalAlignment.Center; cc.VerticalContentAlignment = VerticalAlignment.Center; }
        }

        Child = new Panel
        {
            Children =
            {
                _input,
                new ScrollViewer { Content = row, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled },
            },
        };
    }

    /// <summary>Focuses the hidden box, which brings up the on-screen keyboard.</summary>
    public void ShowKeyboard()
    {
        ResetInput();
        _input.Focus();

    }

    private Button Key(string label, Key key)
    {
        var b = new Button { Content = label };
        b.Click += (_, _) => SendKey(key);
        return b;
    }

    private KeyModifiers TakeModifiers()
    {
        var m = KeyModifiers.None;
        if (_ctrl.IsChecked == true) m |= KeyModifiers.Control;
        if (_alt.IsChecked == true) m |= KeyModifiers.Alt;
        _ctrl.IsChecked = false; _alt.IsChecked = false;
        return m;
    }

    private void SendKey(Key key) => Target?.SendKey(key, TakeModifiers());

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        // Keys the keyboard sends as key events instead of text (Enter, and Backspace on an empty box on some keyboards).
        switch (e.Key)
        {
            case Avalonia.Input.Key.Enter:
            case Avalonia.Input.Key.Tab:
            case Avalonia.Input.Key.Escape:
            case Avalonia.Input.Key.Up:
            case Avalonia.Input.Key.Down:
            case Avalonia.Input.Key.Left:
            case Avalonia.Input.Key.Right:
                SendKey(e.Key);
                e.Handled = true;
                break;
            case Avalonia.Input.Key.Back when (_input.Text ?? "").Length == 0:
                SendKey(e.Key);
                e.Handled = true;
                break;
        }
    }

    private void OnTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_resetting) return;
        var text = _input.Text ?? "";
        if (text == Sentinel) return;
        int common = 0;
        while (common < text.Length && common < Sentinel.Length && text[common] == Sentinel[common]) common++;
        var deleted = Sentinel.Length - common;
        var typed = text[common..];
        for (int i = 0; i < deleted; i++) Target?.SendKey(Avalonia.Input.Key.Back, KeyModifiers.None);
        if (typed.Length > 0)
        {
            typed = typed.Replace("\n", "\r");
            var mods = TakeModifiers();
            foreach (var part in SplitEnter(typed))
            {
                if (part == "\r") Target?.SendKey(Avalonia.Input.Key.Enter, mods);
                else Target?.SendText(part, mods);
                mods = KeyModifiers.None;
            }
        }
        Dispatcher.UIThread.Post(ResetInput);
    }

    private static IEnumerable<string> SplitEnter(string s)
    {
        int start = 0;
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] != '\r') continue;
            if (i > start) yield return s[start..i];
            yield return "\r";
            start = i + 1;
        }
        if (start < s.Length) yield return s[start..];
    }

    private void ResetInput()
    {
        _resetting = true;
        _input.Text = Sentinel;
        _input.CaretIndex = Sentinel.Length;
        _resetting = false;
    }
}
