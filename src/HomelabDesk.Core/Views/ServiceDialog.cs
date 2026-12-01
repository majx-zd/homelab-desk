using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using ProxmoxDesk.Services;
using ProxmoxDesk.Services.Homelab;

namespace ProxmoxDesk.Views;

/// <summary>Add / edit dialog for a homelab service.</summary>
internal static class ServiceDialog
{
    private static readonly ServiceType[] Types = Enum.GetValues<ServiceType>().OrderBy(t => t == ServiceType.Proxmox ? 0 : 1).ToArray();

    private static string Help(ServiceType t) => t switch
    {
        ServiceType.Proxmox =>
            "Proxmox VE server or cluster: nodes, CPU, RAM, running VMs and containers, storage. Address: the node's IP or name (Tailscale works), port 8006. " +
            "Leave User and Password empty to use the Proxmox tab's login (shows the server you're connected to there). " +
            "Or enter root@pam and its password, or an API token: user like root@pam!desk and the token secret as the password " +
            "(Datacenter › Permissions › API Tokens; best if the account uses 2FA). A read-only token with the PVEAuditor role is enough.",
        ServiceType.Synology =>
            "DSM address, e.g. nas.lan or 192.168.1.20, and an administrator account. Port: 5001 (https), or 5000 for http://. " +
            "If the account uses 2-step verification, type the current code from your authenticator app in '2-step code' and press Test or Save once: " +
            "Homelab Desk then remembers this device and won't ask again. Shows CPU, RAM, network, temperature, volumes and every disk.",
        ServiceType.Jellyfin =>
            "Jellyfin address, e.g. st50 (Tailscale names work). Port: 8096, or 8920 for https://. Create an API key in Jellyfin: Dashboard › API Keys › +. " +
            "Shows active streams, transcoding, sessions and library counts.",
        ServiceType.MikroTik =>
            "Router address, e.g. 192.168.88.1. RouterOS 7: uses the REST API of the web service (www or www-ssl, so http:// or https://). " +
            "Port: 80 for www, 443 for www-ssl. RouterOS 6: set the port to 8728 to use the API service (IP › Services › api must be enabled). Use a user with the 'read' policy plus 'api' / 'rest-api'; " +
            "a dedicated read-only group is a good idea. Shows internet and LAN throughput, packets, each port's link speed and VLANs, DHCP clients, CPU, RAM and temperature. " +
            "WAN interface: leave empty to use the default route's interface, or enter e.g. ether1 or pppoe-out1.",
        ServiceType.Tailscale when Platform.IsMobile =>
            "On a phone, Tailscale is read through the Tailscale API: paste an API access token from the admin console (Settings › Keys › Generate access token). " +
            "You get every device and user, online/offline, key expiry and updates. Tailnet: leave empty for your default tailnet. Address: leave empty (only for a self-hosted control server).",
        ServiceType.Tailscale =>
            "Reads the Tailscale client on this PC (tailscale status): every device, online/offline, direct or relayed, traffic, and lets you ping devices. " +
            "For the whole account (all devices and users, key expiry, updates), also paste an API access token from the admin console: Settings › Keys › Generate access token. " +
            "Tailnet: leave empty for your default tailnet. Address: leave empty (only for a self-hosted control server).",
        ServiceType.ServerExporter =>
            "Host health (CPU, RAM, disks, network, uptime) from a metrics exporter.\n" +
            "No exporter installed? Fill in the Windows user and password below and Homelab Desk reads the same numbers over WMI instead " +
            "(or pick the 'Windows server (user + password)' type).\n" +
            "Windows Server: install windows_exporter (github.com/prometheus-community/windows_exporter) (port 9182).\n" +
            "Linux: install prometheus-node-exporter and set the port to 9100.",
        ServiceType.WindowsWmi =>
            "Windows Server health with just a user and password, nothing to install. Host: name or IP (Tailscale works). " +
            "User: Administrator, or DOMAIN\\user. Uses WinRM (on by default on Windows Server), then DCOM. Port: 5985 is WinRM's default. " +
            "Homelab Desk must run on Windows for this type" + (Platform.IsMobile ? ", so it can't be read from the phone: use the Windows / Linux server type with windows_exporter instead." : "."),
        ServiceType.Http => "Any web page or API, e.g. router.lan or https://router.lan/status. Port: 443, or 80 for http://. Up if it answers with a status below 400. Optionally require some text in the page.",
        ServiceType.Ping => "Host name or IP to ping, e.g. 192.168.1.1 or st50 (Tailscale).",
        _ => "Host and TCP port that must accept connections, e.g. st50 port 3389 (RDP) or 22 (SSH).",
    };

    private static string UrlHint(ServiceType t) => t switch
    {
        ServiceType.Proxmox => "pve.lan or 192.168.1.10",
        ServiceType.Synology => "nas.lan or 192.168.1.20",
        ServiceType.Jellyfin => "st50 or 192.168.1.30",
        ServiceType.Tailscale => "Leave empty (https://api.tailscale.com)",
        ServiceType.MikroTik => "192.168.88.1 or router.lan",
        ServiceType.ServerExporter => "st50 or 192.168.1.40",
        _ => "example.lan or https://example.lan/path",
    };

    public static async Task<ServiceConfig?> ShowAsync(Visual owner, ServiceConfig? existing)
    {
        var c = existing;
        var type = new ComboBox { ItemsSource = Types.Select(ServiceConfig.TypeName).ToList(), SelectedIndex = Array.IndexOf(Types, c?.Type ?? ServiceType.Synology), HorizontalAlignment = HorizontalAlignment.Stretch };
        var name = new TextBox { Watermark = "Name, e.g. Synology DS920+ or ST50 Jellyfin", Text = c?.Name ?? "" };
        var (addrText, addrPortValue) = SplitPort(c?.Url ?? "");
        var url = new TextBox { Text = addrText };
        var addrPort = new NumericUpDown { Minimum = 1, Maximum = 65535, FormatString = "0", ShowButtonSpinner = false, Width = 90, Watermark = "port" };
        var host = new TextBox { Watermark = "Host or IP (Tailscale names work)", Text = c?.Host ?? "" };
        var port = new NumericUpDown { Minimum = 0, Maximum = 65535, Value = c?.Port is > 0 ? c.Port : null, FormatString = "0", ShowButtonSpinner = false, Width = 90, Watermark = "port" };
        // The port boxes follow the type (and http/https) until you type your own port.
        // A saved address without a port has always meant the scheme's port (80/443): show that, not a new suggestion.
        if (addrPortValue is null && addrText.Length > 0 && c is not null && c.Type != ServiceType.Tailscale)
            addrPortValue = addrText.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? 443 : 80;
        bool addrPortManual = addrPortValue is not null, hostPortManual = c?.Port is > 0, settingPort = false;
        addrPort.Value = addrPortValue;
        addrPort.ValueChanged += (_, _) => { if (!settingPort) addrPortManual = true; };
        port.ValueChanged += (_, _) => { if (!settingPort) hostPortManual = true; };
        ToolTip.SetTip(addrPort, "Port. Suggested for the service type; type your own to change it.");
        ToolTip.SetTip(port, "Port. Suggested for the service type; type your own to change it.");
        var user = new TextBox { Watermark = "DSM user name", Text = c?.Username ?? "" };
        var secret = new TextBox { PasswordChar = '●', Text = ProfileStore.Unprotect(c?.ProtectedSecret) ?? "" };
        var otp = new TextBox { Watermark = c?.ProtectedDeviceId is null ? "Only if the account uses 2-step verification" : "This device is already trusted (leave empty)", MaxLength = 10 };
        string? deviceId = ProfileStore.Unprotect(c?.ProtectedDeviceId);
        var selfSigned = new CheckBox { Content = "Allow self-signed certificate", IsChecked = c?.AllowSelfSigned ?? false };
        var keyword = new TextBox { Watermark = "Text the page must contain (optional)", Text = c?.Keyword ?? "" };
        var interval = new NumericUpDown { Minimum = 3, Maximum = 3600, Value = c?.IntervalSeconds ?? 10, FormatString = "0", Width = 110 };
        var rdp = new CheckBox { Content = "Remote Desktop button", IsChecked = c?.EnableRdp ?? true };
        var rdpPort = new NumericUpDown { Minimum = 1, Maximum = 65535, Value = c?.RdpPort is > 0 ? c.RdpPort : 3389, FormatString = "0", ShowButtonSpinner = false, Width = 110 };
        var rdpFull = new CheckBox { Content = "Full screen", IsChecked = c?.RdpFullScreen ?? true };
        ToolTip.SetTip(rdpFull, "Off: opens in a maximized window you can resize (the remote screen follows the window size).");
        var rdpRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { rdp, rdpFull, new TextBlock { Text = "RDP port", VerticalAlignment = VerticalAlignment.Center }, rdpPort } };
        var wide = new CheckBox { Content = "Wide tile", IsChecked = c?.Wide ?? false };
        var help = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x93, 0xA0)) };
        var result = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, IsVisible = false };
        var test = new Button { Content = "Test" };
        var ok = new Button { Content = existing is null ? "Add" : "Save", IsDefault = true, Classes = { "accent" } };
        var cancel = new Button { Content = "Cancel", IsCancel = true };

        var urlRow = Labeled("Address", WithPort(url, addrPort));
        var hostRow = Labeled("Host", WithPort(host, port));
        var userRow = Labeled("User", user);
        var secretRow = Labeled("Password", secret);
        var keywordRow = Labeled("Keyword", keyword);
        var otpRow = Labeled("2-step code", otp);

        void Refresh()
        {
            var t = Types[Math.Max(0, type.SelectedIndex)];
            help.Text = Help(t);
            url.Watermark = UrlHint(t);
            var usesUrl = t is ServiceType.Proxmox or ServiceType.Synology or ServiceType.Jellyfin or ServiceType.MikroTik or ServiceType.Tailscale or ServiceType.ServerExporter or ServiceType.Http;
            urlRow.IsVisible = usesUrl;
            selfSigned.IsVisible = usesUrl && t != ServiceType.Tailscale;
            hostRow.IsVisible = !usesUrl;
            addrPort.IsVisible = t != ServiceType.Tailscale;
            port.IsVisible = t is ServiceType.Tcp or ServiceType.WindowsWmi;
            SuggestPorts();
            userRow.IsVisible = t is ServiceType.Proxmox or ServiceType.Synology or ServiceType.MikroTik or ServiceType.WindowsWmi or ServiceType.ServerExporter;
            rdpRow.IsVisible = t is ServiceType.WindowsWmi or ServiceType.ServerExporter;
            otpRow.IsVisible = t == ServiceType.Synology;
            ((TextBlock)userRow.Children[0]).Text = t == ServiceType.ServerExporter ? "Windows user" : "User";
            user.Watermark = t switch { ServiceType.WindowsWmi => "Administrator or DOMAIN\\user", ServiceType.ServerExporter => "Optional: Administrator or DOMAIN\\user", ServiceType.MikroTik => "RouterOS user, e.g. monitor", ServiceType.Proxmox => "Empty = Proxmox tab login, or root@pam / root@pam!desk", _ => "DSM user name" };
            secretRow.IsVisible = t is ServiceType.Proxmox or ServiceType.Synology or ServiceType.Jellyfin or ServiceType.MikroTik or ServiceType.Tailscale or ServiceType.WindowsWmi or ServiceType.ServerExporter;
            ((TextBlock)secretRow.Children[0]).Text = t switch { ServiceType.Jellyfin => "API key", ServiceType.Tailscale => "API token", ServiceType.ServerExporter => "Windows password", _ => "Password" };
            keywordRow.IsVisible = t is ServiceType.Http or ServiceType.MikroTik or ServiceType.Tailscale;
            ((TextBlock)keywordRow.Children[0]).Text = t switch { ServiceType.MikroTik => "WAN interface", ServiceType.Tailscale => "Tailnet", _ => "Keyword" };
            keyword.Watermark = t switch
            {
                ServiceType.MikroTik => "Optional, e.g. ether1 or pppoe-out1 (auto if empty)",
                ServiceType.Tailscale => "Optional, e.g. example.com or you@gmail.com",
                _ => "Text the page must contain (optional)",
            };
            ((TextBlock)urlRow.Children[0]).Text = t == ServiceType.Tailscale ? "API server" : "Address";
            secret.Watermark = t switch { ServiceType.Tailscale => "Optional: tskey-api-…", ServiceType.Proxmox => "Password or API token secret", _ => "" };
            if (t == ServiceType.Proxmox && existing is null) selfSigned.IsChecked = true;
        }
        void SuggestPorts()
        {
            var t = Types[Math.Max(0, type.SelectedIndex)];
            settingPort = true;
            if (!addrPortManual) addrPort.Value = DefaultPort(t, url.Text ?? "");
            if (!hostPortManual) port.Value = t == ServiceType.WindowsWmi ? 5985 : null;
            settingPort = false;
        }
        // http:// vs https:// changes the suggestion (e.g. DSM 5000 / 5001).
        url.TextChanged += (_, _) => SuggestPorts();
        // A port typed into the address ("nas:5001") moves into the port box.
        url.LostFocus += (_, _) =>
        {
            var (a, p) = SplitPort(url.Text ?? "");
            if (p is null) return;
            url.Text = a;
            settingPort = true; addrPort.Value = p; settingPort = false;
            addrPortManual = true;
        };
        type.SelectionChanged += (_, _) => Refresh();
        Refresh();

        ServiceConfig Build()
        {
            var b = BuildCore();
            if (existing is not null) b.CopyLayoutFrom(existing);
            if (existing is not null && existing.Wide != b.Wide) b.Size = "";   // the checkbox wins when it was changed
            return b;
        }

        ServiceConfig BuildCore() => new()
        {
            Id = existing?.Id ?? Guid.NewGuid().ToString("N"),
            Type = Types[Math.Max(0, type.SelectedIndex)],
            Name = !string.IsNullOrWhiteSpace(name.Text) ? name.Text.Trim()
                 : !string.IsNullOrWhiteSpace(url.Text) ? url.Text.Trim()
                 : !string.IsNullOrWhiteSpace(host.Text) ? host.Text.Trim()
                 : ServiceConfig.TypeName(Types[Math.Max(0, type.SelectedIndex)]),
            Url = Types[Math.Max(0, type.SelectedIndex)] == ServiceType.Tailscale && !addrPortManual
                ? url.Text?.Trim() ?? ""
                : JoinPort(url.Text ?? "", (int?)addrPort.Value),
            Host = host.Text?.Trim() ?? "",
            Port = (int)(port.Value ?? 0),
            Username = user.Text?.Trim() ?? "",
            ProtectedSecret = ProfileStore.Protect(secret.Text),
            AllowSelfSigned = selfSigned.IsChecked == true,
            Keyword = keyword.Text?.Trim() ?? "",
            IntervalSeconds = (int)(interval.Value ?? 10),
            Wide = wide.IsChecked == true,
            EnableRdp = rdp.IsChecked == true,
            RdpPort = (int)(rdpPort.Value ?? 3389),
            RdpFullScreen = rdpFull.IsChecked == true,
            ProtectedDeviceId = ProfileStore.Protect(deviceId),
        };

        string? Validate(ServiceConfig s)
        {
            var probe = new ServiceConfig { Type = s.Type, Url = s.Url, Host = s.Host, Port = s.Port };
            if (probe.FixProxmoxType())
            {
                type.SelectedIndex = Array.IndexOf(Types, ServiceType.Proxmox);
                user.Text = ""; secret.Text = ""; selfSigned.IsChecked = true;
                return "Port 8006 is Proxmox, so this is now the 'Proxmox VE' type (it uses the Proxmox tab's login). Press Test or Save again.";
            }
            var usesUrl = s.Type is ServiceType.Proxmox or ServiceType.Synology or ServiceType.Jellyfin or ServiceType.MikroTik or ServiceType.Tailscale or ServiceType.ServerExporter or ServiceType.Http;
            if (usesUrl && s.Type != ServiceType.Tailscale && string.IsNullOrWhiteSpace(s.Url)) return "Enter the address.";
            if (!usesUrl && string.IsNullOrWhiteSpace(s.Host)) return "Enter the host.";
            if (s.Type is ServiceType.Synology or ServiceType.WindowsWmi && string.IsNullOrWhiteSpace(s.Username)) return "Enter the user name.";
            if (s.Type == ServiceType.Tcp && s.Port <= 0) return "Enter the port.";
            if (s.Type is ServiceType.Synology or ServiceType.Jellyfin or ServiceType.WindowsWmi && string.IsNullOrEmpty(secret.Text))
                return s.Type == ServiceType.Jellyfin ? "Enter the Jellyfin API key." : "Enter the password.";
            return null;
        }

        void PrepareOtp(SynologyMonitor syn)
        {
            if (string.IsNullOrWhiteSpace(otp.Text)) return;
            syn.OtpCode = otp.Text;
            otp.Text = "";   // each code works once
            syn.DeviceTokenIssued += did =>
            {
                deviceId = did;
                Avalonia.Threading.Dispatcher.UIThread.Post(() => otp.Watermark = "This device is now trusted (leave empty)");
            };
        }

        test.Click += async (_, _) =>
        {
            var s = Build();
            result.IsVisible = true;
            if (Validate(s) is { } err) { result.Text = err; return; }
            result.Text = "Testing…";
            test.IsEnabled = false;
            try
            {
                using var mon = MonitorFactory.Create(s, secret.Text);
                if (mon is SynologyMonitor syn) PrepareOtp(syn);
                var snap = await mon.PollAsync(CancellationToken.None);
                if (s.Type is ServiceType.ServerExporter or ServiceType.MikroTik) { await Task.Delay(1500); snap = await mon.PollAsync(CancellationToken.None); }
                result.Text = $"{snap.Status}: {snap.Value}\n{snap.Subtitle}";
                result.Foreground = snap.Status switch
                {
                    ServiceStatus.Up => Brushes.LimeGreen,
                    ServiceStatus.Warning => Brushes.Gold,
                    _ => Brushes.IndianRed,
                };
            }
            finally { test.IsEnabled = true; }
        };

        var buttons = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), Margin = new Thickness(0, 14, 0, 0) };
        buttons.Children.Add(test);
        Grid.SetColumn(cancel, 2); cancel.Margin = new Thickness(0, 0, 8, 0); buttons.Children.Add(cancel);
        Grid.SetColumn(ok, 3); buttons.Children.Add(ok);

        var panel = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                Labeled("Type", type), help, Labeled("Name", name), urlRow, hostRow, userRow, secretRow, otpRow, keywordRow,
                selfSigned, rdpRow, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Children = { Labeled("Check every (s)", interval), wide } },
                result, buttons,
            },
        };
        var w = new Modal
        {
            Title = existing is null ? "Add service" : $"Edit {existing.Name}",
            Width = 560,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new Border { Padding = new Thickness(20), Child = panel },
        };
        ok.Click += async (_, _) =>
        {
            var s = Build();
            if (Validate(s) is { } err) { result.Text = err; result.Foreground = Brushes.IndianRed; result.IsVisible = true; return; }
            if (s.Type == ServiceType.Synology && !string.IsNullOrWhiteSpace(otp.Text))
            {
                // Sign in once with the code so DSM issues a device token, then save it with the service.
                result.IsVisible = true; result.Foreground = Brushes.Gray; result.Text = "Signing in with the 2-step code…";
                ok.IsEnabled = false;
                try
                {
                    using var mon = new SynologyMonitor(s, secret.Text ?? "");
                    var before = deviceId;
                    PrepareOtp(mon);
                    var snap = await mon.PollAsync(CancellationToken.None);
                    if (deviceId is null || deviceId == before)
                    {
                        result.Text = snap.Status == ServiceStatus.Down ? $"Not saved: {snap.Subtitle}" : "DSM didn't return a device token. Check 'Allow trusted devices' in DSM.";
                        result.Foreground = Brushes.IndianRed;
                        return;
                    }
                    s = Build();
                }
                finally { ok.IsEnabled = true; }
            }
            w.Close(s);
        };
        cancel.Click += (_, _) => w.Close(null);
        return await w.ShowDialog<ServiceConfig?>(owner);
    }

    /// <summary>Usual port for a service type, considering http:// or https:// if typed.</summary>
    internal static int? DefaultPort(ServiceType t, string address)
    {
        var a = address.Trim().ToLowerInvariant();
        bool http = a.StartsWith("http://"), https = a.StartsWith("https://");
        return t switch
        {
            ServiceType.Proxmox => 8006,
            ServiceType.Synology => http ? 5000 : 5001,
            ServiceType.Jellyfin => https ? 8920 : 8096,
            ServiceType.MikroTik => https ? 443 : 80,
            ServiceType.ServerExporter => 9182,
            ServiceType.Http => http ? 80 : 443,
            ServiceType.Tailscale => null,
            _ => null,
        };
    }

    private static readonly System.Text.RegularExpressions.Regex HostPort =
        new(@"^(?<scheme>[a-zA-Z][a-zA-Z0-9+.-]*://)?(?<host>\[[^\]]+\]|[^/:?#]+)(:(?<port>\d{1,5}))?(?<rest>[/?#].*)?$");

    /// <summary>"https://nas:5001/x" → ("https://nas/x", 5001).</summary>
    internal static (string address, int? port) SplitPort(string url)
    {
        var u = url.Trim();
        var m = HostPort.Match(u);
        if (!m.Success || !m.Groups["port"].Success) return (u, null);
        var p = int.Parse(m.Groups["port"].Value);
        if (p is < 1 or > 65535) return (u, null);
        return (m.Groups["scheme"].Value + m.Groups["host"].Value + m.Groups["rest"].Value, p);
    }

    /// <summary>("https://nas/x", 5001) → "https://nas:5001/x".</summary>
    internal static string JoinPort(string address, int? port)
    {
        var (a, typed) = SplitPort(address);
        port ??= typed;
        if (a.Length == 0 || port is null) return a;
        var m = HostPort.Match(a);
        if (!m.Success) return a;
        return $"{m.Groups["scheme"].Value}{m.Groups["host"].Value}:{port}{m.Groups["rest"].Value}";
    }

    private static Grid WithPort(TextBox box, NumericUpDown port)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
        g.Children.Add(box);
        var colon = new TextBlock { Text = ":", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0), FontWeight = FontWeight.Bold };
        colon.Bind(Visual.IsVisibleProperty, port.GetObservable(Visual.IsVisibleProperty));
        Grid.SetColumn(colon, 1); g.Children.Add(colon);
        Grid.SetColumn(port, 2); g.Children.Add(port);
        return g;
    }

    private static Grid Labeled(string label, Control c, double labelWidth = 125)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions($"{labelWidth},*") };
        g.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(c, 1);
        g.Children.Add(c);
        return g;
    }
}
