using System.Security;
using Microsoft.Management.Infrastructure;
using Microsoft.Management.Infrastructure.Options;
using ProxmoxDesk.ViewModels;

namespace ProxmoxDesk.Services.Homelab;

/// <summary>
/// Windows host health over WMI with a user name and password, so nothing has to be installed on the server.
/// Tries WinRM (WS-Man, port 5985) first, then DCOM. Only works when Homelab Desk itself runs on Windows.
/// </summary>
public sealed class WmiMonitor : IServiceMonitor
{
    private readonly ServiceConfig _c;
    private readonly string _password;
    private CimSession? _session;
    private string _protocol = "";

    public WmiMonitor(ServiceConfig c, string password) { _c = c; _password = password; }

    public Task<ServiceSnapshot> PollAsync(CancellationToken ct) => Task.Run(() =>
    {
        if (!OperatingSystem.IsWindows())
            return ServiceSnapshot.Down(Platform.IsMobile
                ? "WMI checks only work in the Windows app. On the phone, install windows_exporter on the server (port 9182) and use the Windows / Linux server type."
                : "WMI checks only work when Homelab Desk runs on Windows.");
        try
        {
            _session ??= Connect();
            return Collect(_session);
        }
        catch (Exception ex)
        {
            _session?.Dispose();
            _session = null;
            return ServiceSnapshot.Down(ex.Message);
        }
    }, ct);

    private CimCredential Credential()
    {
        var user = _c.Username.Trim();
        string domain = "";
        if (user.Contains('\\')) { domain = user[..user.IndexOf('\\')]; user = user[(user.IndexOf('\\') + 1)..]; }
        else if (user.Contains('@')) { domain = user[(user.IndexOf('@') + 1)..]; user = user[..user.IndexOf('@')]; }
        if (domain == ".") domain = "";
        var pw = new SecureString();
        foreach (var ch in _password) pw.AppendChar(ch);
        pw.MakeReadOnly();
        return new CimCredential(PasswordAuthenticationMechanism.Default, domain, user, pw);
    }

    private CimSession Connect()
    {
        var host = _c.Host.Trim();
        string wsmanError, dcomError;

        // 1) WinRM / WS-Man (enabled by default on Windows Server)
        try
        {
            var o = new WSManSessionOptions { Timeout = TimeSpan.FromSeconds(10) };
            if (_c.Port > 0) o.DestinationPort = (uint)_c.Port;
            o.AddDestinationCredentials(Credential());
            var s = CimSession.Create(host, o);
            if (s.TestConnection(out _, out var err)) { _protocol = "WinRM"; return s; }
            s.Dispose();
            wsmanError = err?.Message ?? "failed";
        }
        catch (Exception ex) { wsmanError = ex.Message; }

        // 2) DCOM
        try
        {
            var o = new DComSessionOptions { Timeout = TimeSpan.FromSeconds(10) };
            o.AddDestinationCredentials(Credential());
            var s = CimSession.Create(host, o);
            if (s.TestConnection(out _, out var err)) { _protocol = "DCOM"; return s; }
            s.Dispose();
            dcomError = err?.Message ?? "failed";
        }
        catch (Exception ex) { dcomError = ex.Message; }

        throw new InvalidOperationException(Hint(host, wsmanError, dcomError));
    }

    private string Hint(string host, string wsman, string dcom)
    {
        var tips = new List<string>();
        if (wsman.Contains("TrustedHosts", StringComparison.OrdinalIgnoreCase))
            tips.Add($"WinRM: on THIS PC run in an admin PowerShell:  Set-Item WSMan:\\localhost\\Client\\TrustedHosts -Value '{host}' -Concatenate -Force");
        if (wsman.Contains("Access is denied", StringComparison.OrdinalIgnoreCase) || dcom.Contains("Access is denied", StringComparison.OrdinalIgnoreCase))
            tips.Add(_c.Username.Contains('\\') || _c.Username.Contains('@')
                ? "Access denied: check the password and that the account is in the server's Administrators group. For a local (non-domain) admin other than the built-in Administrator, set LocalAccountTokenFilterPolicy=1 on the server."
                : "Access denied: if the server is in a domain (or is a domain controller), write the user with its domain: DOMAIN\\user or user@domain.com. For a local admin other than the built-in Administrator, set LocalAccountTokenFilterPolicy=1 on the server.");
        if (dcom.Contains("RPC server is unavailable", StringComparison.OrdinalIgnoreCase))
            tips.Add("DCOM: on the SERVER run:  Enable-NetFirewallRule -DisplayGroup 'Windows Management Instrumentation (WMI)'");
        // Which ports answer tells a firewall problem from a wrong address or a server that's off.
        bool winrm = PortOpen(host, 5985), rpc = PortOpen(host, 135), rdp = PortOpen(host, 3389);
        var ports = $"Ports from this PC: WinRM 5985 {(winrm ? "open" : "blocked")} · DCOM 135 {(rpc ? "open" : "blocked")} · RDP 3389 {(rdp ? "open" : "blocked")}";
        if (!winrm && !rpc)
            tips.Add(rdp
                ? "The server answers on RDP, so it's up, but its firewall blocks WinRM. On the SERVER, in an admin PowerShell:  Enable-PSRemoting -SkipNetworkProfileCheck -Force; Set-NetFirewallRule -Name WINRM-HTTP-In-TCP-PUBLIC -RemoteAddress Any"
                : "Nothing answers on 5985, 135 or 3389: check the address, that the server is on, and that Tailscale is connected on both machines.");
        if (tips.Count == 0)
            tips.Add("Check the host name/IP, the user (e.g. Administrator or DOMAIN\\user) and password. WinRM must be on (winrm quickconfig on the server).");
        return ports + "\n" + string.Join("\n", tips) + $"\nWinRM: {Short(wsman)} | DCOM: {Short(dcom)}";
    }

    internal static bool PortOpen(string host, int port, int timeoutMs = 2500)
    {
        try
        {
            using var c = new System.Net.Sockets.TcpClient();
            return c.ConnectAsync(host, port).Wait(timeoutMs) && c.Connected;
        }
        catch { return false; }
    }

    private static string Short(string s) => s.Length > 140 ? s[..140] + "…" : s.Replace('\n', ' ');

    private static double D(CimInstance i, string prop)
    {
        var v = i.CimInstanceProperties[prop]?.Value;
        return v is null ? 0 : Convert.ToDouble(v);
    }

    private ServiceSnapshot Collect(CimSession s)
    {
        const string ns = @"root\cimv2";
        var snap = new ServiceSnapshot();

        var os = s.QueryInstances(ns, "WQL", "SELECT Caption, CSName, LastBootUpTime, TotalVisibleMemorySize, FreePhysicalMemory FROM Win32_OperatingSystem").First();
        var cpus = s.QueryInstances(ns, "WQL", "SELECT LoadPercentage FROM Win32_Processor").ToList();
        var disks = s.QueryInstances(ns, "WQL", "SELECT DeviceID, Size, FreeSpace FROM Win32_LogicalDisk WHERE DriveType = 3").ToList();
        double rx = 0, tx = 0;
        try
        {
            foreach (var n in s.QueryInstances(ns, "WQL", "SELECT BytesReceivedPersec, BytesSentPersec FROM Win32_PerfFormattedData_Tcpip_NetworkInterface"))
            { rx += D(n, "BytesReceivedPersec"); tx += D(n, "BytesSentPersec"); }
        }
        catch (CimException) { /* perf counters can be disabled */ }

        var cpu = cpus.Count == 0 ? 0 : cpus.Average(c => D(c, "LoadPercentage"));
        var memTotal = D(os, "TotalVisibleMemorySize") * 1024;
        var memFree = D(os, "FreePhysicalMemory") * 1024;
        var memPct = memTotal > 0 ? 100 * (memTotal - memFree) / memTotal : 0;

        snap.Value = $"CPU {cpu:0}% · RAM {memPct:0}%";
        snap.Percent = cpu;
        snap.Metric = cpu / 100; snap.MetricMax = 1;
        snap.Subtitle = $"{os.CimInstanceProperties["CSName"]?.Value} · {os.CimInstanceProperties["Caption"]?.Value} · via {_protocol}";
        if (os.CimInstanceProperties["LastBootUpTime"]?.Value is DateTime boot)
            snap.Rows.Add(new TileRow("Uptime", Format.Duration((long)(DateTime.Now - boot).TotalSeconds)));
        snap.Rows.Add(new TileRow("Memory", $"{Format.Bytes(memTotal - memFree)} / {Format.Bytes(memTotal)}", memPct));
        snap.Rows.Add(new TileRow("Network", $"↓ {Format.Rate(rx)}   ↑ {Format.Rate(tx)}"));
        var warn = new List<string>();
        foreach (var d in disks.OrderBy(d => d.CimInstanceProperties["DeviceID"]?.Value?.ToString()))
        {
            double size = D(d, "Size"), free = D(d, "FreeSpace");
            var pct = size > 0 ? 100 * (size - free) / size : 0;
            var id = d.CimInstanceProperties["DeviceID"]?.Value?.ToString() ?? "?";
            snap.Rows.Add(new TileRow($"Disk {id}", $"{Format.Bytes(size - free)} / {Format.Bytes(size)}", pct, Controls.Icons.Storage, group: "Disks"));
            if (pct >= 90) warn.Add($"{id} {pct:0}% full");
        }
        if (memPct >= 95) warn.Add($"RAM {memPct:0}%");
        foreach (var r in Drives(s))
        {
            snap.Rows.Add(TileRow.Drive(r.ShortTitle, r, "Drive health"));
            foreach (var w in r.Warnings.Where(w => w.Severity >= Hardware.DriveStatus.Caution)) warn.Add($"{r.Name}: {w.Text}");
        }
        if (warn.Count > 0) { foreach (var w in warn) snap.Problem(ServiceStatus.Warning, w); snap.Subtitle = "⚠ " + string.Join(", ", warn); }
        return snap;
    }

    private List<Hardware.DriveReport> _drives = new();
    private DateTime _drivesAt;

    /// <summary>
    /// Physical disks from Windows Storage Management (MSFT_PhysicalDisk) with their reliability counters
    /// (power-on hours, temperature, wear, uncorrected errors). Read every 10 minutes; needs admin rights.
    /// </summary>
    private List<Hardware.DriveReport> Drives(CimSession s)
    {
        if (DateTime.UtcNow - _drivesAt < TimeSpan.FromMinutes(10)) return _drives;
        _drivesAt = DateTime.UtcNow;
        const string ns = @"root\Microsoft\Windows\Storage";
        var list = new List<Hardware.DriveReport>();
        try
        {
            foreach (var pd in s.QueryInstances(ns, "WQL", "SELECT * FROM MSFT_PhysicalDisk"))
            {
                string P(string n) => pd.CimInstanceProperties[n]?.Value?.ToString()?.Trim() ?? "";
                var media = D(pd, "MediaType"); var bus = D(pd, "BusType");
                var r = new Hardware.DriveReport
                {
                    Name = "Disk " + P("DeviceId"),
                    Model = P("FriendlyName") is { Length: > 0 } fn ? fn : P("Model"),
                    Serial = P("SerialNumber"),
                    Size = (long)D(pd, "Size"),
                    Kind = bus == 17 ? "NVMe" : media == 4 ? "SSD" : media == 3 ? "HDD" : "",
                };
                var health = (int)D(pd, "HealthStatus");   // 0 Healthy, 1 Warning, 2 Unhealthy, 5 Unknown
                r.SmartHealth = health switch { 0 => "OK", 1 => "WARNING", 2 => "FAILED", _ => null };
                if (health == 1) r.Warn(Hardware.DriveStatus.Caution, "Windows reports this disk's health as Warning");
                try
                {
                    var rc = s.EnumerateAssociatedInstances(ns, pd, "MSFT_PhysicalDiskToStorageReliabilityCounter", "MSFT_StorageReliabilityCounter", null, null).FirstOrDefault();
                    if (rc is not null)
                    {
                        long? L(string n) => rc.CimInstanceProperties[n]?.Value is { } v ? Convert.ToInt64(v) : null;
                        r.PowerOnHours = L("PowerOnHours");
                        if (L("Temperature") is > 0 and < 120 and var t) r.Temperature = t;
                        r.PowerCycles = L("StartStopCycleCount");
                        if (L("Wear") is { } wear && r.IsSsd) r.LifeLeft = (int)Math.Clamp(100 - wear, 0, 100);
                        var unc = (L("ReadErrorsUncorrected") ?? 0) + (L("WriteErrorsUncorrected") ?? 0);
                        if (unc > 0) r.Warn(Hardware.DriveStatus.Caution, $"{unc} uncorrected read/write error{(unc == 1 ? "" : "s")}");
                    }
                }
                catch (CimException) { r.Notes.Add("Reliability counters not available (hours/temperature need admin rights)"); }
                list.Add(r.Evaluate());
            }
        }
        catch (CimException) { /* Storage Management API missing (very old Windows) */ }
        return _drives = list.OrderBy(r => r.Name).ToList();
    }

    public void Dispose() => _session?.Dispose();
}
