using System.Net;
using ProxmoxDesk.Api;
using ProxmoxDesk.Services.Hardware;
using ProxmoxDesk.ViewModels;

namespace ProxmoxDesk.Services.Homelab;

/// <summary>
/// A Proxmox VE server or cluster as a homelab tile: nodes, CPU, RAM, running guests and storage from the Proxmox API.
/// Signs in with an API token (user like root@pam!desk) or a user and password; with no user it reuses the
/// login saved on the Proxmox tab.
/// </summary>
public sealed class ProxmoxMonitor : IServiceMonitor
{
    private readonly ServiceConfig _c;
    private readonly string? _secret;
    private ProxmoxClient? _client;
    private bool _ownsClient;

    /// <summary>The Proxmox tab's live connection. Tiles with no user share it (works with 2FA too).</summary>
    public static ProxmoxClient? Session { get; set; }
    private string _version = "";

    public ProxmoxMonitor(ServiceConfig c, string? secret) { _c = c; _secret = secret; }

    /// <summary>Builds the connection from the tile, or from the saved Proxmox tab login when the tile has no user.</summary>
    private (ConnectionProfile profile, string secret) Connection()
    {
        var url = MonitorFactory.BaseUrl(_c);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) throw new InvalidOperationException("Enter the Proxmox address, e.g. 192.168.1.10.");
        var port = u.IsDefaultPort ? 8006 : u.Port;

        var p = new ConnectionProfile { Host = u.Host, Port = port, AcceptAnyCertificate = _c.AllowSelfSigned };
        var user = _c.Username.Trim();
        var secret = _secret ?? "";

        var settings = ProfileStore.Load();
        var saved = settings.Profiles.FirstOrDefault(x => string.Equals(x.Host, u.Host, StringComparison.OrdinalIgnoreCase))
                    ?? settings.Profiles.FirstOrDefault(x => x.DisplayName == settings.LastProfile)
                    ?? (settings.Profiles.Count == 1 ? settings.Profiles[0] : null);
        // Same server, other address (e.g. LAN IP vs Tailscale IP): the certificate is the same, so its pinned fingerprint still applies.
        if (saved is not null) p.TrustedFingerprint = saved.TrustedFingerprint;

        if (user.Length == 0)
        {
            if (saved is null || string.IsNullOrEmpty(saved.ProtectedSecret))
                throw new InvalidOperationException("Enter a user and password (or an API token), or connect on the Proxmox tab so this tile can use that login.");
            p.AuthMode = saved.AuthMode; p.Username = saved.Username; p.Realm = saved.Realm; p.TokenId = saved.TokenId;
            secret = ProfileStore.Unprotect(saved.ProtectedSecret) ?? "";
        }
        else if (user.Contains('!'))
        {
            p.AuthMode = AuthMode.ApiToken; p.TokenId = user.Contains('@') ? user : user.Replace("!", "@pam!");
        }
        else
        {
            p.AuthMode = AuthMode.Password;
            var at = user.LastIndexOf('@');
            p.Username = at > 0 ? user[..at] : user;
            p.Realm = at > 0 ? user[(at + 1)..] : "pam";
        }
        if (secret.Length == 0) throw new InvalidOperationException(p.AuthMode == AuthMode.ApiToken ? "Enter the API token secret." : "Enter the password.");
        return (p, secret);
    }

    private async Task<ProxmoxClient> Client(CancellationToken ct)
    {
        if (_client is not null) return _client;
        if (_c.Username.Trim().Length == 0 && Session is { } live)
        {
            _version = await live.GetVersionAsync(ct);
            _ownsClient = false;
            return _client = live;
        }
        var (profile, secret) = Connection();
        var client = new ProxmoxClient(profile);
        try
        {
            await client.LoginAsync(secret, null, ct);
            _version = await client.GetVersionAsync(ct);
        }
        catch { client.Dispose(); throw; }
        _ownsClient = true;
        return _client = client;
    }

    public async Task<ServiceSnapshot> PollAsync(CancellationToken ct)
    {
        try
        {
            List<ClusterResource> res;
            try { res = await (await Client(ct)).GetResourcesAsync(ct); }
            catch (ProxmoxApiException e) when (e.Status == HttpStatusCode.Unauthorized && _client is not null)
            {
                Drop();   // ticket expired (2 h): sign in again
                res = await (await Client(ct)).GetResourcesAsync(ct);
            }
            var snap = Build(res);
            await AddDrives(snap, res, ct);
            return snap;
        }
        catch (UntrustedCertificateException)
        {
            return ServiceSnapshot.Down("The server's certificate is self-signed: tick 'Allow self-signed certificate' (or connect once on the Proxmox tab and trust it).");
        }
        catch (ProxmoxApiException e) when (e.Message.Contains("two-factor"))
        {
            return ServiceSnapshot.Down("This account uses 2FA, which a tile can't answer every time. Use an API token instead: Datacenter › Permissions › API Tokens › Add (user like root@pam!desk, untick Privilege Separation or give it PVEAuditor).");
        }
        catch (ProxmoxApiException e) when (e.Status == HttpStatusCode.Unauthorized)
        {
            return ServiceSnapshot.Down("Login failed: check the user (root@pam, or a token like root@pam!desk) and the password or token secret.");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Drop();
            return ServiceSnapshot.Down(MonitorFactory.Describe(ex));
        }
    }

    private ServiceSnapshot Build(List<ClusterResource> res)
    {
        var s = new ServiceSnapshot { MetricMax = 1 };
        var nodes = res.Where(r => r.Type == "node").OrderBy(r => r.Node).ToList();
        var online = nodes.Where(n => n.Status == "online").ToList();
        var guests = res.Where(r => r.Type is "qemu" or "lxc" && r.Template == 0).ToList();
        var running = guests.Where(g => g.Status == "running").ToList();

        double cpuUsed = online.Sum(n => n.Cpu * n.MaxCpu), cpuMax = online.Sum(n => n.MaxCpu);
        long memUsed = online.Sum(n => n.Mem), memMax = online.Sum(n => n.MaxMem);
        var cpu = cpuMax > 0 ? cpuUsed / cpuMax : 0;

        s.Value = $"{running.Count} / {guests.Count} running";
        s.Subtitle = $"{(nodes.Count == 1 ? nodes[0].Node : $"{online.Count}/{nodes.Count} nodes online")} · CPU {cpu * 100:0}% · RAM {Gb(memUsed)} / {Gb(memMax)}" +
                     (_version.Length > 0 ? $" · PVE {_version}" : "");
        s.Percent = memMax > 0 ? memUsed * 100.0 / memMax : null;
        s.Metric = cpu;

        foreach (var n in nodes)
        {
            if (n.Status != "online")
            {
                s.Rows.Add(new TileRow(n.Node ?? "?", "offline", 0, group: "Nodes"));
                s.Problem(online.Count == 0 ? ServiceStatus.Down : ServiceStatus.Warning, $"Node {n.Node} is offline");
                continue;
            }
            var mem = n.MaxMem > 0 ? n.Mem * 100.0 / n.MaxMem : 0;
            s.Rows.Add(new TileRow(n.Node ?? "?", $"CPU {n.Cpu * 100:0}% · RAM {Gb(n.Mem)} / {Gb(n.MaxMem)} · up {Uptime(n.Uptime)}", n.Cpu * 100, group: "Nodes"));
            if (mem > 95) s.Problem(ServiceStatus.Warning, $"{n.Node}: RAM {mem:0}% used");
        }

        s.Rows.Add(new TileRow("VMs", $"{running.Count(g => g.Type == "qemu")} running · {guests.Count(g => g.Type == "qemu" && g.Status != "running")} stopped", group: "Guests"));
        s.Rows.Add(new TileRow("Containers", $"{running.Count(g => g.Type == "lxc")} running · {guests.Count(g => g.Type == "lxc" && g.Status != "running")} stopped", group: "Guests"));
        foreach (var g in running.OrderByDescending(g => g.Cpu).Take(8))
        {
            var kind = g.Type == "qemu" ? "VM" : "CT";
            s.Rows.Add(new TileRow($"{g.VmId} {g.Name}", $"{kind} · CPU {g.Cpu * 100:0}% of {g.MaxCpu:0} · RAM {Gb(g.Mem)} / {Gb(g.MaxMem)}", g.Cpu * 100, group: "Running guests"));
        }

        // Shared storage shows once per node: list it once.
        foreach (var st in res.Where(r => r.Type == "storage" && r.MaxDisk > 0)
                              .GroupBy(r => r.Shared == 1 ? r.Storage : $"{r.Storage}@{r.Node}")
                              .Select(g => g.First())
                              .OrderByDescending(r => (double)r.Disk / r.MaxDisk))
        {
            var pct = st.Disk * 100.0 / st.MaxDisk;
            var label = st.Shared == 1 || nodes.Count == 1 ? st.Storage ?? "?" : $"{st.Storage} ({st.Node})";
            s.Rows.Add(new TileRow(label, $"{Gb(st.Disk)} / {Gb(st.MaxDisk)} · {pct:0}%", pct, group: "Storage"));
            if (pct >= 90) s.Problem(ServiceStatus.Warning, $"Storage {label} is {pct:0}% full");
        }
        return s;
    }

    private readonly Dictionary<string, List<DriveReport>> _drives = new();
    private readonly Dictionary<string, string> _driveErrors = new();
    private DateTime _drivesAt;

    /// <summary>SMART health of every node's physical disks (read every 10 minutes; needs Sys.Audit on the node).</summary>
    private async Task AddDrives(ServiceSnapshot s, List<ClusterResource> res, CancellationToken ct)
    {
        var online = res.Where(r => r.Type == "node" && r.Status == "online" && r.Node is not null).Select(r => r.Node!).ToList();
        if (DateTime.UtcNow - _drivesAt >= TimeSpan.FromMinutes(10) && _client is { } client)
        {
            _drivesAt = DateTime.UtcNow;
            await Task.WhenAll(online.Select(async n =>
            {
                try { _drives[n] = await client.GetDriveHealthAsync(n, ct); _driveErrors.Remove(n); }
                catch (Exception ex) when (!ct.IsCancellationRequested) { _driveErrors[n] = ex.Message.Split('\n')[0]; }
            }));
        }
        var many = online.Count > 1;
        var all = online.SelectMany(n => _drives.GetValueOrDefault(n) ?? new()).ToList();
        int bad = all.Count(d => d.Status == DriveStatus.Bad), caution = all.Count(d => d.Status == DriveStatus.Caution);
        if (bad + caution > 0) s.Subtitle = $"⚠ {(bad > 0 ? $"{bad} drive{(bad == 1 ? "" : "s")} bad – replace" : $"{caution} drive{(caution == 1 ? "" : "s")} caution")} · " + s.Subtitle;
        foreach (var n in online)
        {
            if (_driveErrors.TryGetValue(n, out var err) && !_drives.ContainsKey(n))
            {
                s.Rows.Add(new TileRow(many ? $"{n} drives" : "Drives", "SMART not readable: " + err, group: "Drive health"));
                continue;
            }
            foreach (var d in _drives.GetValueOrDefault(n) ?? new())
            {
                s.Rows.Add(TileRow.Drive((many ? n + " · " : "") + d.ShortTitle, d, "Drive health"));
                if (d.Status is DriveStatus.Bad or DriveStatus.Caution)
                    foreach (var w in d.Warnings.Where(w => w.Severity >= DriveStatus.Caution))
                        s.Problem(ServiceStatus.Warning, $"Drive {(many ? n + " " : "")}{d.Name} ({d.Model}): {w.Text}");
            }
        }
    }

    private static string Gb(long bytes) => bytes >= 1L << 40 ? $"{bytes / (double)(1L << 40):0.0} TiB" : $"{bytes / (double)(1L << 30):0.0} GiB";

    private static string Uptime(long sec)
    {
        var t = TimeSpan.FromSeconds(sec);
        return t.TotalDays >= 1 ? $"{(int)t.TotalDays}d {t.Hours}h" : $"{t.Hours}h {t.Minutes}m";
    }

    private void Drop()
    {
        if (_ownsClient) _client?.Dispose();
        _client = null;
    }

    public void Dispose() => Drop();
}
