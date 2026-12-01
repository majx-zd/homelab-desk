using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using ProxmoxDesk.Services.Homelab;
using ProxmoxDesk.ViewModels;

namespace ProxmoxDesk.Views;

/// <summary>"Customize tile": size, which parts and sections a homelab tile shows, and in what order. Changes preview live.</summary>
internal static class TileCustomizeDialog
{
    private static readonly (string Key, string Text)[] Sizes =
    {
        ("small", "Small"), ("normal", "Normal"), ("wide", "Wide (2 columns)"), ("xwide", "Extra wide (3 columns)"),
    };

    public static async Task<bool> ShowAsync(Window owner, ServiceTileViewModel tile)
    {
        var cfg = tile.Config;
        var backup = new ServiceConfig { Wide = cfg.Wide };
        backup.CopyLayoutFrom(cfg);

        // Sections: saved order first, then any the tile has shown that aren't saved yet.
        var prefs = cfg.RowLayout.Select(r => new RowPref { Group = r.Group, Visible = r.Visible }).ToList();
        foreach (var g in tile.KnownGroups)
            if (!prefs.Any(p => p.Group == g)) prefs.Add(new RowPref { Group = g });

        void Apply()
        {
            cfg.RowLayout = prefs.Select(r => new RowPref { Group = r.Group, Visible = r.Visible }).ToList();
            tile.LayoutChanged();
        }

        var size = new ComboBox
        {
            ItemsSource = Sizes.Select(s => s.Text).ToList(),
            SelectedIndex = Math.Max(0, Array.FindIndex(Sizes, s => s.Key == cfg.EffectiveSize)),
            Width = 220,
        };
        size.SelectionChanged += (_, _) => { cfg.Size = Sizes[Math.Max(0, size.SelectedIndex)].Key; cfg.Wide = false; tile.LayoutChanged(); };

        CheckBox Toggle(string text, bool value, Action<bool> set)
        {
            var cb = new CheckBox { Content = text, IsChecked = value };
            cb.IsCheckedChanged += (_, _) => { set(cb.IsChecked == true); tile.LayoutChanged(); };
            return cb;
        }

        var parts = new WrapPanel
        {
            Children =
            {
                Toggle("Headline value", cfg.ShowValue, v => cfg.ShowValue = v),
                Toggle("Details line", cfg.ShowSubtitle, v => cfg.ShowSubtitle = v),
                Toggle("Usage bar", cfg.ShowBar, v => cfg.ShowBar = v),
                Toggle("Graph", cfg.ShowGraph, v => cfg.ShowGraph = v),
                Toggle("Tall graph", cfg.LargeGraph, v => cfg.LargeGraph = v),
                Toggle("Footer (updated time and buttons)", cfg.ShowFooter, v => cfg.ShowFooter = v),
            },
        };
        foreach (var c in parts.Children) c.Margin = new Thickness(0, 0, 18, 4);

        var list = new StackPanel { Spacing = 2 };
        void BuildList()
        {
            list.Children.Clear();
            if (prefs.Count == 0)
                list.Children.Add(new TextBlock { Text = "The tile hasn't reported any data yet. Open this again once it has.", Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap });
            for (int i = 0; i < prefs.Count; i++)
            {
                var idx = i;
                var p = prefs[i];
                var cb = new CheckBox { Content = p.Group, IsChecked = p.Visible, VerticalAlignment = VerticalAlignment.Center };
                cb.IsCheckedChanged += (_, _) => { p.Visible = cb.IsChecked == true; Apply(); };
                var up = new Button { Content = "▲", Padding = new Thickness(7, 1), FontSize = 10, IsEnabled = idx > 0 };
                var down = new Button { Content = "▼", Padding = new Thickness(7, 1), FontSize = 10, IsEnabled = idx < prefs.Count - 1 };
                up.Click += (_, _) => { (prefs[idx - 1], prefs[idx]) = (prefs[idx], prefs[idx - 1]); Apply(); BuildList(); };
                down.Click += (_, _) => { (prefs[idx + 1], prefs[idx]) = (prefs[idx], prefs[idx + 1]); Apply(); BuildList(); };
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), Margin = new Thickness(0, 1) };
                row.Children.Add(cb);
                Grid.SetColumn(up, 1); up.Margin = new Thickness(0, 0, 4, 0); row.Children.Add(up);
                Grid.SetColumn(down, 2); row.Children.Add(down);
                list.Children.Add(row);
            }
        }
        BuildList();

        var showAll = new Button { Content = "Show all", Padding = new Thickness(8, 2), FontSize = 11 };
        showAll.Click += (_, _) => { foreach (var p in prefs) p.Visible = true; Apply(); BuildList(); };
        var reset = new Button { Content = "Reset to default", Padding = new Thickness(8, 2), FontSize = 11 };
        reset.Click += (_, _) =>
        {
            prefs.Clear();
            prefs.AddRange(tile.KnownGroups.Select(g => new RowPref { Group = g }));
            cfg.Size = ""; cfg.Wide = false; size.SelectedIndex = 1;
            Apply(); BuildList();
        };

        var ok = new Button { Content = "Done", IsDefault = true, Classes = { "accent" } };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0), Children = { cancel, ok } };

        TextBlock Label(string t) => new() { Text = t, FontSize = 11, FontWeight = FontWeight.Bold, Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x8A, 0x1E)), Margin = new Thickness(0, 8, 0, 2) };

        var panel = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new TextBlock { Text = "Changes show on the tile right away. Drag a tile by its header to move it.", Foreground = Brushes.Gray, FontSize = 12, TextWrapping = TextWrapping.Wrap },
                Label("SIZE"), size,
                Label("SHOW"), parts,
                new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
                    Children = { Label("SECTIONS (tick to show, arrows to reorder)"), Col(showAll, 1, 4), Col(reset, 2, 0) },
                },
                new ScrollViewer { MaxHeight = 320, Content = list },
                buttons,
            },
        };
        var w = new Window
        {
            Title = $"Customize {cfg.Name}",
            Width = 470,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new Border { Padding = new Thickness(20), Child = panel },
        };
        ok.Click += (_, _) => w.Close(true);
        cancel.Click += (_, _) => w.Close(false);
        var kept = await w.ShowDialog<bool>(owner);
        if (!kept)
        {
            cfg.Wide = backup.Wide;
            cfg.CopyLayoutFrom(backup);
            tile.LayoutChanged();
        }
        return kept;
    }

    private static Control Col(Control c, int col, double right)
    {
        Grid.SetColumn(c, col);
        c.Margin = new Thickness(0, 0, right, 0);
        c.VerticalAlignment = VerticalAlignment.Bottom;
        return c;
    }
}
