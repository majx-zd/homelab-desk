using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using ProxmoxDesk.Services;

namespace ProxmoxDesk.Views;

/// <summary>About Homelab Desk: version, links and what's new (a window on the desktop, a sheet on the phone).</summary>
public static class AboutDialog
{
    public static Task ShowAsync(Visual owner)
    {
        var details = new SelectableTextBlock
        {
            Text = $"Version {AppInfo.Version}  ·  {RuntimeInformation.FrameworkDescription}  ·  {(Platform.IsMobile ? "Android" : RuntimeInformation.OSDescription)}",
            Foreground = new SolidColorBrush(Color.Parse("#8A93A0")), FontSize = 12, TextWrapping = TextWrapping.Wrap,
        };
        var error = new TextBlock { Foreground = Brushes.IndianRed, TextWrapping = TextWrapping.Wrap, IsVisible = false };

        Button Link(string text, string url)
        {
            var b = new Button { Content = text, Margin = new Thickness(0, 0, 8, 8) };
            ToolTip.SetTip(b, url);
            b.Click += async (_, _) =>
            {
                var ok = false;
                try { ok = TopLevel.GetTopLevel(b) is { } top && await top.Launcher.LaunchUriAsync(new Uri(url)); }
                catch (Exception) { /* no browser: show the address instead */ }
                error.Text = $"Couldn't open the browser. The address is {url}";
                error.IsVisible = !ok;
            };
            return b;
        }

        var notes = new StackPanel { Spacing = 4 };
        foreach (var release in AppInfo.Changelog)
        {
            var current = release.Version == AppInfo.Version;
            notes.Children.Add(new TextBlock
            {
                Text = $"{release.Version}{(current ? "  (this version)" : "")}",
                FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, notes.Children.Count == 0 ? 0 : 12, 0, 0),
            });
            if (release.Date.Length > 0) notes.Children.Add(new TextBlock { Text = release.Date, Classes = { "muted" }, FontSize = 11 });
            foreach (var change in release.Changes)
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("16,*") };
                row.Children.Add(new TextBlock { Text = "•", Classes = { "muted" } });
                var text = new TextBlock { Text = change, TextWrapping = TextWrapping.Wrap };
                Grid.SetColumn(text, 1);
                row.Children.Add(text);
                notes.Children.Add(row);
            }
        }

        var header = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = "Homelab Desk", Classes = { "h1" } },
                details,
                new TextBlock { Text = "A dashboard for your homelab and Proxmox VE.", TextWrapping = TextWrapping.Wrap },
                new WrapPanel
                {
                    Margin = new Thickness(0, 8, 0, 0),
                    Children = { Link("GitHub", AppInfo.RepositoryUrl), Link("All releases", AppInfo.ReleasesUrl), Link("Report a problem", AppInfo.IssuesUrl) },
                },
                error,
                new TextBlock { Text = "WHAT'S NEW", Classes = { "label" }, Margin = new Thickness(0, 6, 0, 4) },
            },
        };
        DockPanel.SetDock(header, Dock.Top);

        var modal = new Modal { Title = "About Homelab Desk", Width = 600, Height = 640, MinWidth = 420, MinHeight = 400 };
        Control body;
        if (Modal.UseSheets(owner))
            body = new StackPanel { Children = { header, notes } };   // the sheet scrolls and has its own ✕
        else
        {
            var close = new Button { Content = "Close", IsDefault = true, IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
            close.Click += (_, _) => modal.Close();
            DockPanel.SetDock(close, Dock.Bottom);
            notes.Margin = new Thickness(0, 0, 16, 0);
            body = new DockPanel { Children = { header, close, new ScrollViewer { Content = notes } } };
        }
        modal.Content = new Border { Padding = new Thickness(20), Child = body };
        return modal.ShowDialog(owner);
    }
}
