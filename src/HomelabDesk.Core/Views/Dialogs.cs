using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using ProxmoxDesk.ViewModels;

namespace ProxmoxDesk.Views;

/// <summary>Simple code-built dialogs (Avalonia has no built-in MessageBox).</summary>
public sealed class Dialogs : IDialogs
{
    private readonly Visual _owner;
    public Dialogs(Visual owner) => _owner = owner;

    private static Modal MakeWindow(string title, Control content, double width = 460) => new()
    {
        Title = title,
        Width = width,
        SizeToContent = SizeToContent.Height,
        CanResize = false,
        WindowStartupLocation = WindowStartupLocation.CenterOwner,
        Content = new Border { Padding = new Thickness(20), Child = content },
    };

    private static StackPanel Buttons(params Button[] buttons)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        foreach (var b in buttons) p.Children.Add(b);
        return p;
    }

    public async Task<bool> ConfirmAsync(string title, string message, string confirmText = "OK")
    {
        var ok = new Button { Content = confirmText, IsDefault = true, Classes = { "accent" } };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var panel = new StackPanel
        {
            Children =
            {
                new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                Buttons(cancel, ok),
            },
        };
        var w = MakeWindow(title, panel);
        ok.Click += (_, _) => w.Close(true);
        cancel.Click += (_, _) => w.Close(false);
        return await w.ShowDialog<bool>(_owner);
    }

    public async Task<SnapshotRequest?> PromptSnapshotAsync(bool canIncludeRam)
    {
        var name = new TextBox { Watermark = "Name (letters, digits, - and _ ; must start with a letter)", Text = $"snap_{DateTime.Now:yyyyMMdd_HHmm}" };
        var desc = new TextBox { Watermark = "Description (optional)", AcceptsReturn = true, Height = 70, TextWrapping = TextWrapping.Wrap };
        var ram = new CheckBox { Content = "Include RAM (VM state)", IsVisible = canIncludeRam };
        var error = new TextBlock { Foreground = Brushes.IndianRed, IsVisible = false };
        var ok = new Button { Content = "Take snapshot", IsDefault = true, Classes = { "accent" } };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var panel = new StackPanel { Spacing = 8, Children = { name, desc, ram, error, Buttons(cancel, ok) } };
        var w = MakeWindow("Take snapshot", panel);
        ok.Click += (_, _) =>
        {
            var n = name.Text?.Trim() ?? "";
            if (n.Length < 2 || !char.IsAsciiLetter(n[0]) || !n.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_'))
            {
                error.Text = "Invalid name: use letters, digits, '-' and '_', starting with a letter.";
                error.IsVisible = true;
                return;
            }
            w.Close(new SnapshotRequest(n, desc.Text, ram.IsChecked == true));
        };
        cancel.Click += (_, _) => w.Close(null);
        return await w.ShowDialog<SnapshotRequest?>(_owner);
    }

    public async Task<SshTarget?> PromptSshAsync(string title, SshTarget s, string? note)
    {
        var user = new TextBox { Text = s.User, Watermark = "user, e.g. root" };
        var host = new TextBox { Text = s.Host, Watermark = "IP or host name (Tailscale names work)" };
        var port = new NumericUpDown { Minimum = 1, Maximum = 65535, Value = s.Port, FormatString = "0", ShowButtonSpinner = false, Width = 100, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left };
        var info = new TextBlock { Text = note ?? "", TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Brushes.Gray, IsVisible = !string.IsNullOrEmpty(note) };
        var error = new TextBlock { Foreground = Brushes.IndianRed, IsVisible = false };
        var ok = new Button { Content = "Connect", IsDefault = true, Classes = { "accent" } };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        Grid Row(string label, Control c)
        {
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("60,*") };
            g.Children.Add(new TextBlock { Text = label, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
            Grid.SetColumn(c, 1); g.Children.Add(c);
            return g;
        }
        var panel = new StackPanel { Spacing = 8, Children = { info, Row("User", user), Row("Host", host), Row("Port", port), error, Buttons(cancel, ok) } };
        var w = MakeWindow(title, panel);
        w.Opened += (_, _) => (string.IsNullOrEmpty(s.Host) ? host : user).Focus();
        ok.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(host.Text)) { error.Text = "Enter the host."; error.IsVisible = true; return; }
            w.Close(new SshTarget(user.Text?.Trim() ?? "", host.Text.Trim(), (int)(port.Value ?? 22)));
        };
        cancel.Click += (_, _) => w.Close(null);
        return await w.ShowDialog<SshTarget?>(_owner);
    }

    public async Task ShowTextAsync(string title, string text)
    {
        var box = new SelectableTextBlock
        {
            Text = string.IsNullOrEmpty(text) ? "(empty)" : text,
            FontFamily = new FontFamily("Consolas,Menlo,monospace"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        };
        var close = new Button { Content = "Close", IsDefault = true, IsCancel = true };
        var copy = new Button { Content = "Copy" };
        var panel = new DockPanel();
        var buttons = Buttons(copy, close);
        DockPanel.SetDock(buttons, Dock.Bottom);
        panel.Children.Add(buttons);
        panel.Children.Add(new ScrollViewer { Content = box, MaxHeight = 520 });
        var w = MakeWindow(title, panel, 820);
        close.Click += (_, _) => w.Close();
        copy.Click += async (_, _) => await SetClipboardTextAsync(text);
        await w.ShowDialog(_owner);
    }

    public Task<Services.Homelab.ServiceConfig?> EditServiceAsync(Services.Homelab.ServiceConfig? existing)
        => ServiceDialog.ShowAsync(_owner, existing);

    public Task<bool> CustomizeTileAsync(ServiceTileViewModel tile) => TileCustomizeDialog.ShowAsync(_owner, tile);

    public void ShowStatusWindow(ServiceTileViewModel tile)
    {
        if (Modal.UseSheets(_owner)) StatusView.ShowSheet(tile);
        else if (TopLevel.GetTopLevel(_owner) is Window w) StatusWindow.ShowFor(w, tile);
    }

    public Task<GuestOperation?> GuestFormAsync(GuestForm kind, Api.ProxmoxClient api, GuestFormContext ctx)
        => GuestDialogs.ShowAsync(_owner, kind, api, ctx);

    public Task<Dictionary<string, string>?> ClusterFormAsync(ClusterForm kind, ClusterFormContext ctx)
        => ClusterDialogs.ShowAsync(_owner, kind, ctx);

    public async Task<string?> GetClipboardTextAsync()
        => TopLevel.GetTopLevel(_owner)?.Clipboard is { } cb ? await cb.TryGetTextAsync() : null;

    public async Task SetClipboardTextAsync(string text)
    {
        if (TopLevel.GetTopLevel(_owner)?.Clipboard is { } cb) await cb.SetTextAsync(text);
    }
}
