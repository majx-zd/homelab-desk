using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace ProxmoxDesk.Views;

/// <summary>Small helper for code-built forms: labelled rows, a note, an error line and OK/Cancel.</summary>
public sealed class FormDialog
{
    private readonly StackPanel _rows = new() { Spacing = 8 };
    private readonly TextBlock _error = new() { Foreground = Brushes.IndianRed, TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly TextBlock _note = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Brushes.Gray, IsVisible = false };
    private readonly Button _ok;
    private readonly Window _window;
    private readonly double _labelWidth;

    /// <summary>Return an error message to keep the dialog open, or null to close it with OK.</summary>
    public Func<Task<string?>>? Validate { get; set; }

    public FormDialog(string title, string okText = "OK", double width = 520, double labelWidth = 130)
    {
        _labelWidth = labelWidth;
        _ok = new Button { Content = okText, IsDefault = true, Classes = { "accent" } };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0), Children = { cancel, _ok } };
        var root = new StackPanel { Spacing = 8, Children = { _note, new ScrollViewer { Content = _rows, MaxHeight = 620 }, _error, buttons } };
        _window = new Window
        {
            Title = title,
            Width = width,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new Border { Padding = new Thickness(20), Child = root },
        };
        cancel.Click += (_, _) => _window.Close(false);
        _ok.Click += async (_, _) =>
        {
            _ok.IsEnabled = false;
            try
            {
                var err = Validate is null ? null : await Validate();
                if (err is null) { _window.Close(true); return; }
                Error(err);
            }
            catch (Exception ex) { Error(ex.Message); }
            finally { _ok.IsEnabled = true; }
        };
    }

    public Window Window => _window;

    public void Note(string text) { _note.Text = text; _note.IsVisible = !string.IsNullOrEmpty(text); }
    public void Error(string? text) { _error.Text = text ?? ""; _error.IsVisible = !string.IsNullOrEmpty(text); }

    public Grid Row(string label, Control control, string? tip = null)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions($"{_labelWidth},*") };
        g.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
        Grid.SetColumn(control, 1);
        g.Children.Add(control);
        if (tip is not null) ToolTip.SetTip(g, tip);
        _rows.Children.Add(g);
        return g;
    }

    public void Add(Control c) => _rows.Children.Add(c);

    public TextBlock Header(string text)
    {
        var t = new TextBlock { Text = text, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 8, 0, 0), Foreground = new SolidColorBrush(Color.Parse("#FF8A1E")) };
        _rows.Children.Add(t);
        return t;
    }

    public async Task<bool> ShowAsync(Window owner) => await _window.ShowDialog<bool>(owner);

    // ---- control factories

    public static TextBox Text(string? value = null, string? watermark = null) => new() { Text = value ?? "", Watermark = watermark };

    public static NumericUpDown Number(double value, double min, double max, double step = 1, string format = "0") => new()
    {
        Value = (decimal)value, Minimum = (decimal)min, Maximum = (decimal)max, Increment = (decimal)step, FormatString = format,
        HorizontalAlignment = HorizontalAlignment.Left, Width = 160,
    };

    public static ComboBox Combo<T>(IEnumerable<T> items, T? selected = default)
    {
        var list = items.ToList();
        var c = new ComboBox { ItemsSource = list, HorizontalAlignment = HorizontalAlignment.Stretch };
        c.SelectedItem = selected is not null && list.Contains(selected) ? selected : list.FirstOrDefault();
        return c;
    }

    public static CheckBox Check(string text, bool value = false) => new() { Content = text, IsChecked = value };

    public static int Int(NumericUpDown n) => (int)(n.Value ?? 0);
}
