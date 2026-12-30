using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using ProxmoxDesk.ViewModels;

namespace ProxmoxDesk.Services.Homelab;

/// <summary>Result of one poll of a service.</summary>
public sealed class ServiceSnapshot
{
    public ServiceStatus Status { get; set; } = ServiceStatus.Up;
    public string Value { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public double? Percent { get; set; }
    /// <summary>Value pushed into the tile's graph (e.g. CPU fraction or latency ms).</summary>
    public double? Metric { get; set; }
    public double? Metric2 { get; set; }
    /// <summary>Graph scale: 1 for fractions, 0 = auto.</summary>
    public double MetricMax { get; set; }
    public List<TileRow> Rows { get; } = new();
    /// <summary>Every problem found in this check, worst first when shown.</summary>
    public List<ServiceIssue> Issues { get; } = new();

    /// <summary>Records a problem and raises the status to at least <paramref name="severity"/>.</summary>
    public void Problem(ServiceStatus severity, string text)
    {
        Issues.Add(new ServiceIssue(severity, text));
        if (severity > Status) Status = severity;
    }
    /// <summary>Type-specific data for the detail page (e.g. <see cref="TailscaleData"/>).</summary>
    public object? Extra { get; set; }

    public static ServiceSnapshot Down(string error)
    {
        var s = new ServiceSnapshot { Status = ServiceStatus.Down, Value = "Offline", Subtitle = error };
        s.Issues.Add(new ServiceIssue(ServiceStatus.Down, error));
        return s;
    }
}

public interface IServiceMonitor : IDisposable
{
    Task<ServiceSnapshot> PollAsync(CancellationToken ct);
}

public static class MonitorFactory
{
    public static IServiceMonitor Create(ServiceConfig c, string? secret) => c.Type switch
    {
        ServiceType.Proxmox => new ProxmoxMonitor(c, secret),
        ServiceType.Synology => new SynologyMonitor(c, secret ?? ""),
        ServiceType.Jellyfin => new JellyfinMonitor(c, secret ?? ""),
        ServiceType.MikroTik => new MikroTikMonitor(c, secret ?? ""),
        ServiceType.Tailscale => new TailscaleMonitor(c, secret ?? ""),
        ServiceType.ServerExporter => new ExporterMonitor(c, secret),
        ServiceType.Http => new HttpMonitor(c),
        ServiceType.Ping => new PingMonitor(c),
        ServiceType.WindowsWmi => new WmiMonitor(c, secret ?? ""),
        _ => new TcpMonitor(c),
    };

    internal static HttpClient Http(ServiceConfig c, Action<DateTime>? certExpiry = null)
    {
        var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, cert, _, errors) =>
            {
                if (cert is not null) certExpiry?.Invoke(cert.NotAfter);
                return errors == System.Net.Security.SslPolicyErrors.None || c.AllowSelfSigned;
            },
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
    }

    private static readonly int[] TlsPorts = { 443, 5001, 8443, 9443, 8006, 8920 };

    /// <summary>Normalises what the user typed: adds a scheme (https for well-known TLS ports such as DSM's 5001), drops #fragments.</summary>
    internal static string BaseUrl(ServiceConfig c)
    {
        var u = c.Url.Trim();
        var hash = u.IndexOf('#');
        if (hash >= 0) u = u[..hash];
        u = u.TrimEnd('/');
        if (!u.Contains("://"))
        {
            var port = Uri.TryCreate("http://" + u, UriKind.Absolute, out var probe) ? probe.Port : 80;
            u = (TlsPorts.Contains(port) ? "https://" : "http://") + u;
        }
        return u;
    }

    internal static string Describe(Exception ex) => ex switch
    {
        TaskCanceledException => "Timed out",
        HttpRequestException h when h.InnerException is System.Security.Authentication.AuthenticationException =>
            "Certificate not trusted (tick 'Allow self-signed certificate')",
        HttpRequestException h => h.Message,
        _ => ex.Message,
    };
}

// ===================================================================== Synology

/// <summary>Synology DSM Web API: system info, CPU/RAM/network utilisation, volumes and disks.</summary>
public sealed class SynologyMonitor : IServiceMonitor
{
    private readonly ServiceConfig _c;
    private readonly string _password;
    private readonly HttpClient _http;
    private string? _sid;
    private string _base;

    public SynologyMonitor(ServiceConfig c, string password)
    {
        _c = c; _password = password; _http = MonitorFactory.Http(c);
        _base = MonitorFactory.BaseUrl(c);
        // Users often paste the DSM page URL (…/webman/index.cgi); keep only scheme://host:port
        if (Uri.TryCreate(_base, UriKind.Absolute, out var u)) _base = u.GetLeftPart(UriPartial.Authority);
    }

    private async Task<JsonElement> Call(string api, int version, string method, CancellationToken ct, string cgi = "entry.cgi", string extra = "")
    {
        var url = $"{_base}/webapi/{cgi}?api={api}&version={version}&method={method}{extra}";
        if (_sid is not null) url += "&_sid=" + Uri.EscapeDataString(_sid);
        using var resp = await _http.GetAsync(url, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            // Plain http sent to DSM's https port answers 400 "The plain HTTP request was sent to HTTPS port"
            if ((int)resp.StatusCode == 400 && _base.StartsWith("http://"))
            {
                _base = "https://" + _base[7..];
                return await Call(api, version, method, ct, cgi, extra);
            }
            throw new HttpRequestException($"DSM answered {(int)resp.StatusCode} {resp.ReasonPhrase} for {url.Split('?')[0]}", null, resp.StatusCode);
        }
        if (!body.TrimStart().StartsWith("{"))
            throw new HttpRequestException($"{_base} doesn't look like DSM (no JSON from /webapi). Check the address and port (usually 5000 http / 5001 https).");
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement.Clone();
        if (!root.TryGetProperty("success", out var ok) || !ok.GetBoolean())
        {
            var code = root.TryGetProperty("error", out var e) && e.TryGetProperty("code", out var cd) ? cd.GetInt32() : -1;
            throw new SynologyException(code);
        }
        return root.TryGetProperty("data", out var d) ? d : default;
    }

    private sealed class SynologyException : Exception
    {
        public SynologyException(int code) : base(code switch
        {
            400 => "Wrong user name or password (for a domain/LDAP user include the domain)",
            102 or 103 or 104 => "This DSM version doesn't offer the requested API",
            401 => "Account disabled",
            402 => "Permission denied (use an administrator account)",
            403 => "2-step verification is on for this account. Click Edit, type the current 6-digit code in '2-step code' and Save. Homelab Desk then remembers this device.",
            404 => "The 2-step code was wrong or expired. Click Edit and enter a fresh code.",
            406 => "DSM enforces 2-step verification for this account but it isn't set up yet. Finish setup in DSM first, then enter a code here.",
            105 => "Permission denied (use an administrator account)",
            106 or 107 or 119 => "Session expired",
            _ => $"DSM error {code}",
        }) => Code = code;
        public int Code { get; }
    }

    /// <summary>One-time 2-step code typed in the dialog. Used once, to obtain a device token.</summary>
    public string? OtpCode { get; set; }
    /// <summary>Device token DSM returned after a successful 2-step login ("trust this device").</summary>
    public string? DeviceId { get; private set; }
    public const string DeviceName = "ProxmoxDesk";

    private async Task Login(CancellationToken ct)
    {
        _sid = null;
        var args = $"&account={Uri.EscapeDataString(_c.Username)}&passwd={Uri.EscapeDataString(_password)}&session=ProxmoxDesk&format=sid";
        var otp = OtpCode?.Trim().Replace(" ", "");
        if (!string.IsNullOrEmpty(otp))
            args += $"&otp_code={Uri.EscapeDataString(otp)}&enable_device_token=yes&device_name={DeviceName}";
        else if (!string.IsNullOrEmpty(DeviceId ??= ProfileStore.Unprotect(_c.ProtectedDeviceId)))
            args += $"&device_name={DeviceName}&device_id={Uri.EscapeDataString(DeviceId!)}";
        var legacy = args.Contains("device_") ? 6 : 3;   // 2-step / device tokens need Auth v6
        JsonElement d;
        try { d = await Call("SYNO.API.Auth", 6, "login", ct, "entry.cgi", args); }        // DSM 7
        catch (SynologyException e) when (e.Code is < 400 or > 410) { d = await Call("SYNO.API.Auth", legacy, "login", ct, "auth.cgi", args); } // DSM 6
        catch (HttpRequestException) { d = await Call("SYNO.API.Auth", legacy, "login", ct, "auth.cgi", args); }
        finally { OtpCode = null; }   // a code works only once
        _sid = d.GetProperty("sid").GetString();
        if (d.TryGetProperty("did", out var did) && did.GetString() is { Length: > 0 } newDid)
        {
            DeviceId = newDid;
            DeviceTokenIssued?.Invoke(newDid);
        }
    }

    /// <summary>Raised when DSM hands out a new device token, so it can be saved with the service.</summary>
    public event Action<string>? DeviceTokenIssued;

    public async Task<ServiceSnapshot> PollAsync(CancellationToken ct)
    {
        try
        {
            if (_sid is null) await Login(ct);
            try { return await Collect(ct); }
            catch (SynologyException e) when (e.Code is 106 or 107 or 119)
            {
                await Login(ct);
                return await Collect(ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _sid = ex is SynologyException ? null : _sid;
            return ServiceSnapshot.Down(MonitorFactory.Describe(ex));
        }
    }

    private async Task<ServiceSnapshot> Collect(CancellationToken ct)
    {
        var s = new ServiceSnapshot();
        var util = await Call("SYNO.Core.System.Utilization", 1, "get", ct);
        JsonElement info = default, storage = default;
        try { info = await Call("SYNO.Core.System", 1, "info", ct); } catch (SynologyException) { }
        try { storage = await Call("SYNO.Storage.CGI.Storage", 1, "load_info", ct); } catch (SynologyException) { }

        double cpu = 0;
        if (util.TryGetProperty("cpu", out var c))
            cpu = Num(c, "user_load") + Num(c, "system_load") + Num(c, "other_load");
        double memPct = 0, memTotal = 0, memAvail = 0;
        if (util.TryGetProperty("memory", out var m))
        {
            memPct = Num(m, "real_usage");
            memTotal = Num(m, "total_real") * 1024;
            memAvail = Num(m, "avail_real") * 1024;
        }
        double rx = 0, tx = 0;
        if (util.TryGetProperty("network", out var net) && net.ValueKind == JsonValueKind.Array)
            foreach (var n in net.EnumerateArray())
                if (Str(n, "device") == "total") { rx = Num(n, "rx"); tx = Num(n, "tx"); }

        s.Value = $"CPU {cpu:0}% · RAM {memPct:0}%";
        s.Percent = cpu;
        s.Metric = cpu / 100; s.MetricMax = 1;

        var model = info.ValueKind == JsonValueKind.Object ? Str(info, "model") : "";
        var dsm = info.ValueKind == JsonValueKind.Object ? Str(info, "firmware_ver") : "";
        s.Subtitle = string.Join(" · ", new[] { model, dsm }.Where(x => x.Length > 0));
        if (info.ValueKind == JsonValueKind.Object)
        {
            var temp = Num(info, "sys_temp");
            if (temp > 0) s.Rows.Add(new TileRow("System temperature", $"{temp:0} °C"));
            var up = Str(info, "up_time");
            if (up.Length > 0) s.Rows.Add(new TileRow("Uptime", FormatSynoUptime(up)));
        }
        if (memTotal > 0) s.Rows.Add(new TileRow("Memory", $"{Format.Bytes(memTotal - memAvail)} / {Format.Bytes(memTotal)}", memPct));
        s.Rows.Add(new TileRow("Network", $"↓ {Format.Rate(rx)}   ↑ {Format.Rate(tx)}"));

        var warn = new List<string>();
        if (storage.ValueKind == JsonValueKind.Object)
        {
            if (storage.TryGetProperty("volumes", out var vols) && vols.ValueKind == JsonValueKind.Array)
                foreach (var v in vols.EnumerateArray())
                {
                    var name = Str(v, "display_name");
                    if (name.Length == 0) name = Str(v, "vol_path").TrimStart('/');
                    var status = Str(v, "status");
                    double total = 0, used = 0;
                    if (v.TryGetProperty("size", out var sz)) { total = Num(sz, "total"); used = Num(sz, "used"); }
                    var pct = total > 0 ? 100 * used / total : 0;
                    s.Rows.Add(new TileRow($"{name} ({status})", $"{Format.Bytes(used)} / {Format.Bytes(total)}", pct, Controls.Icons.Storage, group: "Volumes"));
                    if (status != "normal") warn.Add($"{name} {status}");
                    if (pct >= 90) warn.Add($"{name} {pct:0}% full");
                }
            if (storage.TryGetProperty("disks", out var disks) && disks.ValueKind == JsonValueKind.Array)
            {
                var reports = new List<Hardware.DriveReport>();
                foreach (var d in disks.EnumerateArray()) reports.Add(await SynoDrive(d, ct));
                foreach (var r in reports.OrderByDescending(r => r.Status).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
                {
                    s.Rows.Add(TileRow.Drive(r.ShortTitle, r, "Drives"));
                    foreach (var w in r.Warnings.Where(w => w.Severity >= Hardware.DriveStatus.Caution))
                        warn.Add($"{r.Name}: {w.Text}");
                }
            }
        }
        if (warn.Count > 0)
        {
            foreach (var w in warn) s.Problem(ServiceStatus.Warning, w);
            s.Subtitle = "⚠ " + string.Join(", ", warn);
        }
        return s;
    }

    // ------------------------------------------------------------ drive health

    private readonly Dictionary<string, (DateTime at, JsonElement data)> _smart = new();
    private bool _smartUnsupported;

    /// <summary>One drive from Storage load_info, plus its SMART attribute table when this DSM offers SYNO.Storage.CGI.Smart.</summary>
    private async Task<Hardware.DriveReport> SynoDrive(JsonElement d, CancellationToken ct)
    {
        var name = Str(d, "longName") is { Length: > 0 } ln ? ln : Str(d, "name");
        var type = (Str(d, "diskType") + " " + Str(d, "device")).ToUpperInvariant();
        var isSsd = Str(d, "isSsd").Equals("true", StringComparison.OrdinalIgnoreCase);
        var r = new Hardware.DriveReport
        {
            Name = name,
            Model = Str(d, "model").Trim(),
            Serial = Str(d, "serial").Trim(),
            Size = (long)Num(d, "size_total"),
            Kind = type.Contains("NVME") ? "NVMe" : isSsd ? "SSD" : "HDD",
        };
        var temp = Num(d, "temp");
        if (temp > 0) r.Temperature = temp;

        var smart = Str(d, "smart_status").ToLowerInvariant();
        r.SmartHealth = smart switch
        {
            "" => null,
            "normal" or "safe" => "OK",
            "failing" or "damage" or "abnormal" => "FAILED",
            _ => smart.ToUpperInvariant(),
        };
        if (smart is "warning" or "caution") r.Warn(Hardware.DriveStatus.Caution, "DSM reports a SMART warning for this drive");

        var status = Str(d, "status").ToLowerInvariant();
        if (status is "crashed" or "failing" or "damaged" or "broken") r.Warn(Hardware.DriveStatus.Bad, $"DSM drive status: {status}");
        else if (status is "warning" or "abnormal" or "degrade" or "degraded") r.Warn(Hardware.DriveStatus.Caution, $"DSM drive status: {status}");

        // SSD life: a number, or {"value": n, "trustable": true}
        if (d.TryGetProperty("remain_life", out var rl))
        {
            var life = rl.ValueKind == JsonValueKind.Object ? Num(rl, "value") : rl.ValueKind == JsonValueKind.Number ? rl.GetDouble() : -1;
            if (life is >= 0 and <= 100) r.LifeLeft = (int)life;
        }
        if (Str(d, "below_remain_life_thr").Equals("true", StringComparison.OrdinalIgnoreCase)) r.Warn(Hardware.DriveStatus.Caution, "DSM: SSD life is below the alert threshold");
        if (Str(d, "exceed_bad_sector_thr").Equals("true", StringComparison.OrdinalIgnoreCase)) r.Warn(Hardware.DriveStatus.Caution, "DSM: bad sector count exceeds the alert threshold");
        if (Num(d, "unc") is > 0 and var unc) r.Warn(Hardware.DriveStatus.Caution, $"{unc:0} uncorrectable error{(unc == 1 ? "" : "s")} (DSM)");

        // SMART attributes (power-on hours, sectors …): every 30 minutes per drive
        var dev = Str(d, "device") is { Length: > 0 } dv ? dv : "/dev/" + Str(d, "id");
        if (!_smartUnsupported)
        {
            if (!_smart.TryGetValue(dev, out var cached) || DateTime.UtcNow - cached.at > TimeSpan.FromMinutes(30))
            {
                try
                {
                    var data = await Call("SYNO.Storage.CGI.Smart", 1, "get_smart_info", ct, "entry.cgi", "&device=" + Uri.EscapeDataString(dev));
                    _smart[dev] = cached = (DateTime.UtcNow, data.Clone());
                }
                catch (SynologyException e) when (e.Code is 102 or 103 or 104 or 105) { _smartUnsupported = true; }
                catch (Exception ex) when (ex is SynologyException or HttpRequestException) { _smart[dev] = cached = (DateTime.UtcNow, default); }
            }
            if (_smart.TryGetValue(dev, out cached) && cached.data.ValueKind == JsonValueKind.Object) SynoSmart(r, cached.data);
        }
        if (r.Attributes.Count == 0 && r.PowerOnHours is null && !_smartUnsupported && _smart.ContainsKey(dev))
            r.Notes.Add("DSM didn't return the SMART attribute table, so hours and sector counts aren't shown");
        return r.Evaluate();
    }

    /// <summary>Finds the attribute list in a SYNO.Storage.CGI.Smart answer, whatever it is nested under.</summary>
    private static void SynoSmart(Hardware.DriveReport r, JsonElement data)
    {
        void Walk(JsonElement e, int depth)
        {
            if (depth > 4) return;
            if (e.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in e.EnumerateObject())
                {
                    var key = p.Name.ToLowerInvariant().Replace("_", "");
                    if (r.PowerOnHours is null && key is "poweron" or "poweronhours" or "poweronhour" && p.Value.ValueKind is JsonValueKind.Number or JsonValueKind.String
                        && long.TryParse(p.Value.ToString(), out var h) && h > 0) r.PowerOnHours = h;
                    Walk(p.Value, depth + 1);
                }
            }
            else if (e.ValueKind == JsonValueKind.Array && r.Attributes.Count == 0)
            {
                foreach (var a in e.EnumerateArray())
                {
                    if (a.ValueKind != JsonValueKind.Object || !a.TryGetProperty("id", out _) || !a.TryGetProperty("name", out _)) continue;
                    if (!int.TryParse(Str(a, "id").Trim(), out var id)) continue;
                    var raw = Str(a, "raw");
                    int? I(params string[] keys) { foreach (var k in keys) if (int.TryParse(Str(a, k).Trim(), out var v)) return v; return null; }
                    var st = Str(a, "status");
                    r.Attributes.Add(new Hardware.SmartAttribute(id, Str(a, "name"), I("current", "value"), I("worst"), I("threshold", "thresh"),
                        Hardware.DriveHealth.FirstNumber(raw), raw, st.Contains("fail", StringComparison.OrdinalIgnoreCase) ? "FAILING_NOW" : "-"));
                }
            }
        }
        Walk(data, 0);
        Hardware.DriveHealth.FromAtaAttributes(r);
    }

    private static string FormatSynoUptime(string up)
    {
        // DSM returns "hours:minutes:seconds", e.g. "2235:16:33"
        var parts = up.Split(':');
        if (parts.Length == 3 && long.TryParse(parts[0], out var h) && long.TryParse(parts[1], out var mi) && long.TryParse(parts[2], out var se))
            return Format.Duration(h * 3600 + mi * 60 + se);
        return up;
    }

    internal static double Num(JsonElement e, string prop)
    {
        if (!e.TryGetProperty(prop, out var v)) return 0;
        return v.ValueKind switch
        {
            JsonValueKind.Number => v.GetDouble(),
            JsonValueKind.String => double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0,
            _ => 0,
        };
    }

    internal static string Str(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out var v) && v.ValueKind != JsonValueKind.Null ? v.ToString() : "";

    public void Dispose() => _http.Dispose();
}

// ===================================================================== Jellyfin

/// <summary>Jellyfin: server info, active streams and library counts (needs an API key from Dashboard › API Keys).</summary>
public sealed class JellyfinMonitor : IServiceMonitor
{
    private readonly ServiceConfig _c;
    private readonly HttpClient _http;

    public JellyfinMonitor(ServiceConfig c, string apiKey)
    {
        _c = c;
        _http = MonitorFactory.Http(c);
        _http.DefaultRequestHeaders.TryAddWithoutValidation("X-Emby-Token", apiKey);
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", $"MediaBrowser Client=\"ProxmoxDesk\", Device=\"PC\", DeviceId=\"proxmoxdesk\", Version=\"1\", Token=\"{apiKey}\"");
    }

    private async Task<JsonElement> Get(string path, CancellationToken ct)
    {
        using var resp = await _http.GetAsync(MonitorFactory.BaseUrl(_c) + path, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized) throw new UnauthorizedAccessException("API key rejected");
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return doc.RootElement.Clone();
    }

    public async Task<ServiceSnapshot> PollAsync(CancellationToken ct)
    {
        try
        {
            var info = await Get("/System/Info", ct);
            var sessions = await Get("/Sessions?activeWithinSeconds=600", ct);
            JsonElement counts = default;
            try { counts = await Get("/Items/Counts", ct); } catch (HttpRequestException) { }

            var s = new ServiceSnapshot();
            var streams = sessions.ValueKind == JsonValueKind.Array
                ? sessions.EnumerateArray().Where(x => x.TryGetProperty("NowPlayingItem", out var n) && n.ValueKind == JsonValueKind.Object).ToList()
                : new List<JsonElement>();
            var users = sessions.ValueKind == JsonValueKind.Array ? sessions.GetArrayLength() : 0;
            var transcoding = 0;
            foreach (var st in streams)
            {
                var item = st.GetProperty("NowPlayingItem");
                var title = SynologyMonitor.Str(item, "Name");
                var series = SynologyMonitor.Str(item, "SeriesName");
                if (series.Length > 0) title = $"{series} – {title}";
                var paused = st.TryGetProperty("PlayState", out var ps) && ps.TryGetProperty("IsPaused", out var p) && p.GetBoolean();
                var method = ps.ValueKind == JsonValueKind.Object ? SynologyMonitor.Str(ps, "PlayMethod") : "";
                if (method == "Transcode") transcoding++;
                var who = $"{SynologyMonitor.Str(st, "UserName")} · {SynologyMonitor.Str(st, "DeviceName")}";
                s.Rows.Add(new TileRow(who, $"{(paused ? "❚❚ " : "▶ ")}{title}{(method.Length > 0 ? $" ({method})" : "")}", group: "Streams"));
            }

            s.Value = streams.Count == 0 ? "Idle" : $"{streams.Count} streaming";
            s.Subtitle = $"{SynologyMonitor.Str(info, "ServerName")} · Jellyfin {SynologyMonitor.Str(info, "Version")}" +
                         (transcoding > 0 ? $" · {transcoding} transcoding" : "");
            s.Metric = streams.Count; s.MetricMax = 0;
            s.Rows.Add(new TileRow("Active sessions", users.ToString()));
            if (counts.ValueKind == JsonValueKind.Object)
            {
                var parts = new List<string>();
                void C(string key, string label) { var n = SynologyMonitor.Num(counts, key); if (n > 0) parts.Add($"{label} {n:#,0}"); }
                C("MovieCount", "Movies"); C("SeriesCount", "Series"); C("EpisodeCount", "Episodes");
                C("AlbumCount", "Albums"); C("SongCount", "Songs"); C("BookCount", "Books");
                if (parts.Count > 0) s.Rows.Add(new TileRow("Library", string.Join(" · ", parts)));
            }
            if (SynologyMonitor.Str(info, "HasPendingRestart") == "True" || SynologyMonitor.Str(info, "HasUpdateAvailable") == "True")
            {
                s.Problem(ServiceStatus.Warning, "Jellyfin has an update or a restart pending (Dashboard)");
                s.Subtitle += " · restart/update pending";
            }
            return s;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return ServiceSnapshot.Down(MonitorFactory.Describe(ex));
        }
    }

    public void Dispose() => _http.Dispose();
}

// ===================================================================== windows_exporter / node_exporter

/// <summary>
/// Host health from a Prometheus exporter: windows_exporter (Windows Server, port 9182) or node_exporter (Linux, port 9100).
/// Shows CPU, RAM, disks, network and uptime.
/// </summary>
public sealed class ExporterMonitor : IServiceMonitor
{
    private readonly ServiceConfig _c;
    private readonly HttpClient _http;
    private (double idle, double total, double rx, double tx, DateTime at)? _last;

    private readonly string? _secret;
    private WmiMonitor? _wmi;

    public ExporterMonitor(ServiceConfig c, string? secret = null) { _c = c; _secret = secret; _http = MonitorFactory.Http(c); }

    /// <summary>No exporter installed but the tile has a Windows login: read the same numbers over WMI instead.</summary>
    private async Task<ServiceSnapshot?> TryWmi(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(_c.Username) || string.IsNullOrEmpty(_secret)) return null;
        if (_wmi is null)
        {
            var host = Uri.TryCreate(MonitorFactory.BaseUrl(_c), UriKind.Absolute, out var u) ? u.Host : _c.Url;
            var wc = new ServiceConfig { Type = ServiceType.WindowsWmi, Name = _c.Name, Host = host, Username = _c.Username };
            _wmi = new WmiMonitor(wc, _secret);
        }
        var snap = await _wmi.PollAsync(ct);
        if (snap.Status == ServiceStatus.Down) return snap;
        snap.Subtitle = string.IsNullOrEmpty(snap.Subtitle) ? "via WMI (no exporter)" : snap.Subtitle + " · via WMI";
        return snap;
    }

    private sealed record Sample(string Name, Dictionary<string, string> Labels, double Value);

    private static List<Sample> Parse(string text) =>
        Hardware.Prometheus.Parse(text).Select(p => new Sample(p.Name, p.Labels, p.Value)).ToList();

    public async Task<ServiceSnapshot> PollAsync(CancellationToken ct)
    {
        try
        {
            var url = MonitorFactory.BaseUrl(_c);
            if (!url.EndsWith("/metrics")) url += "/metrics";
            string text;
            try { text = await _http.GetStringAsync(url, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is TaskCanceledException or HttpRequestException)
            {
                if (await TryWmi(ct) is { } viaWmi)
                {
                    if (viaWmi.Status != ServiceStatus.Down) return viaWmi;
                    return ServiceSnapshot.Down($"No windows_exporter on {url}, and the Windows login failed too: {viaWmi.Subtitle}");
                }
                if (ex is HttpRequestException { StatusCode: not null } h)
                    return ServiceSnapshot.Down($"{url} answered {(int)h.StatusCode.Value} {h.StatusCode}: that's not windows_exporter (it uses port 9182, e.g. http://host:9182). Or fill in the Windows user and password, or use the 'Windows server (user + password)' type.");
                return ServiceSnapshot.Down($"Nothing answered on {url} ({MonitorFactory.Describe(ex)}). Install windows_exporter on the server and allow TCP 9182 in its firewall, or use the 'Windows server (user + password)' type instead.");
            }
            var samples = Parse(text);
            var isWindows = samples.Any(x => x.Name.StartsWith("windows_"));
            var snap = isWindows ? Windows(samples) : Linux(samples);
            AddSensors(snap, Hardware.SensorData.FromSamples(samples.Select(x => new Hardware.PromSample(x.Name, x.Labels, x.Value)).ToList()));
            return snap;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return ServiceSnapshot.Down(MonitorFactory.Describe(ex));
        }
    }

    /// <summary>Temperatures, clocks and fans when the exporter has them (node_exporter hwmon, windows_exporter thermalzone).</summary>
    private static void AddSensors(ServiceSnapshot snap, Hardware.SensorData d)
    {
        if (d.IsEmpty) return;
        if (d.CpuTemp is { } ct) snap.Rows.Add(new TileRow("CPU temperature", ct.Text, Math.Min(100, ct.Celsius), group: "Sensors"));
        if (d.ClockText.Length > 0) snap.Rows.Add(new TileRow("CPU clock", d.ClockText, group: "Sensors"));
        foreach (var t in d.Temps.Where(t => !ReferenceEquals(t, d.CpuTemp)).Take(8))
            snap.Rows.Add(new TileRow(t.Group == "Disk" ? $"Disk {t.Label}" : t.Label, t.Text, Math.Min(100, t.Celsius), group: "Sensors"));
        foreach (var f in d.Fans.Take(4))
            snap.Rows.Add(new TileRow($"Fan {f.Label}", $"{f.Rpm:0} rpm", group: "Sensors"));
        foreach (var hot in d.Temps.Where(t => t.IsHot))
            snap.Problem(ServiceStatus.Warning, $"{hot.Label} is {hot.Text}");
    }

    private static double Sum(List<Sample> s, string name, Func<Sample, bool>? where = null) =>
        s.Where(x => x.Name == name && (where?.Invoke(x) ?? true)).Sum(x => x.Value);

    private static double First(List<Sample> s, params string[] names)
    {
        foreach (var n in names)
            if (s.FirstOrDefault(x => x.Name == n) is { } hit) return hit.Value;
        return 0;
    }

    private ServiceSnapshot Build(double idle, double total, double memTotal, double memFree, double boot, double rx, double tx,
        IEnumerable<(string name, double size, double free)> disks, string os, string host)
    {
        var s = new ServiceSnapshot();
        var now = DateTime.UtcNow;
        double cpu = 0, rxRate = 0, txRate = 0;
        if (_last is { } l && total > l.total)
        {
            cpu = Math.Clamp(1 - (idle - l.idle) / (total - l.total), 0, 1) * 100;
            var dt = (now - l.at).TotalSeconds;
            if (dt > 0) { rxRate = Math.Max(0, (rx - l.rx) / dt); txRate = Math.Max(0, (tx - l.tx) / dt); }
        }
        _last = (idle, total, rx, tx, now);

        var memPct = memTotal > 0 ? 100 * (memTotal - memFree) / memTotal : 0;
        s.Value = $"CPU {cpu:0}% · RAM {memPct:0}%";
        s.Percent = cpu;
        s.Metric = cpu / 100; s.MetricMax = 1;
        s.Subtitle = string.Join(" · ", new[] { host, os }.Where(x => !string.IsNullOrWhiteSpace(x)));
        if (boot > 0) s.Rows.Add(new TileRow("Uptime", Format.Duration((long)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - boot))));
        s.Rows.Add(new TileRow("Memory", $"{Format.Bytes(memTotal - memFree)} / {Format.Bytes(memTotal)}", memPct));
        s.Rows.Add(new TileRow("Network", $"↓ {Format.Rate(rxRate)}   ↑ {Format.Rate(txRate)}"));
        var warn = new List<string>();
        foreach (var (name, size, free) in disks.OrderBy(d => d.name))
        {
            var pct = size > 0 ? 100 * (size - free) / size : 0;
            s.Rows.Add(new TileRow($"Disk {name}", $"{Format.Bytes(size - free)} / {Format.Bytes(size)}", pct, Controls.Icons.Storage, group: "Disks"));
            if (pct >= 90) warn.Add($"{name} {pct:0}% full");
        }
        if (memPct >= 95) warn.Add($"RAM {memPct:0}%");
        if (warn.Count > 0) { foreach (var w in warn) s.Problem(ServiceStatus.Warning, w); s.Subtitle = "⚠ " + string.Join(", ", warn); }
        return s;
    }

    private ServiceSnapshot Windows(List<Sample> s)
    {
        var idle = Sum(s, "windows_cpu_time_total", x => x.Labels.GetValueOrDefault("mode") == "idle");
        var total = Sum(s, "windows_cpu_time_total");
        var memTotal = First(s, "windows_memory_physical_total_bytes", "windows_cs_physical_memory_bytes");
        var memFree = First(s, "windows_memory_physical_free_bytes", "windows_os_physical_memory_free_bytes");
        var boot = First(s, "windows_system_boot_time_timestamp_seconds", "windows_system_system_up_time");
        var rx = Sum(s, "windows_net_bytes_received_total");
        var tx = Sum(s, "windows_net_bytes_sent_total");
        var sizes = s.Where(x => x.Name == "windows_logical_disk_size_bytes" && x.Labels.GetValueOrDefault("volume", "").EndsWith(":"))
            .ToDictionary(x => x.Labels["volume"], x => x.Value);
        var disks = s.Where(x => x.Name == "windows_logical_disk_free_bytes" && sizes.ContainsKey(x.Labels.GetValueOrDefault("volume", "")))
            .Select(x => (x.Labels["volume"], sizes[x.Labels["volume"]], x.Value));
        var osInfo = s.FirstOrDefault(x => x.Name == "windows_os_info");
        var os = osInfo?.Labels.GetValueOrDefault("product") ?? "Windows";
        var host = s.FirstOrDefault(x => x.Name == "windows_os_hostname")?.Labels.GetValueOrDefault("hostname")
                   ?? s.FirstOrDefault(x => x.Name == "windows_cs_hostname")?.Labels.GetValueOrDefault("hostname") ?? "";
        var snap = Build(idle, total, memTotal, memFree, boot, rx, tx, disks, os, host);
        WindowsDrives(snap, s);
        return snap;
    }

    /// <summary>
    /// windows_exporter's diskdrive collector (off by default) gives Windows' own drive status: OK, Degraded, Pred Fail …
    /// That is the SMART verdict only; hours and temperature need the WMI login (storage reliability counters).
    /// </summary>
    private static void WindowsDrives(ServiceSnapshot snap, List<Sample> s)
    {
        var statuses = s.Where(x => x.Name == "windows_diskdrive_status" && x.Value > 0).ToList();
        if (statuses.Count == 0)
        {
            snap.Rows.Add(new TileRow("Drive health", "turn on windows_exporter's diskdrive collector to see it", group: "Drive health"));
            return;
        }
        foreach (var st in statuses.OrderBy(x => x.Labels.GetValueOrDefault("device_id")))
        {
            var id = st.Labels.GetValueOrDefault("device_id", "?");
            var info = s.FirstOrDefault(x => x.Name == "windows_diskdrive_info" && x.Labels.GetValueOrDefault("device_id") == id);
            var size = s.FirstOrDefault(x => x.Name == "windows_diskdrive_size_bytes" && x.Labels.GetValueOrDefault("device_id") == id)?.Value ?? 0;
            var status = st.Labels.GetValueOrDefault("status", "");
            var r = new Hardware.DriveReport
            {
                Name = System.Text.RegularExpressions.Regex.Match(id, @"PHYSICALDRIVE(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase) is { Success: true } m ? "Disk " + m.Groups[1].Value : id,
                Model = info?.Labels.GetValueOrDefault("model") ?? info?.Labels.GetValueOrDefault("caption") ?? "",
                Size = (long)size,
                SmartHealth = status.Equals("OK", StringComparison.OrdinalIgnoreCase) ? "OK" : status,
            };
            if (status.Contains("Pred Fail", StringComparison.OrdinalIgnoreCase)) r.Warn(Hardware.DriveStatus.Bad, "Windows reports Predictive Failure (SMART): back up and replace the drive");
            else if (!status.Equals("OK", StringComparison.OrdinalIgnoreCase) && status.Length > 0) r.Warn(Hardware.DriveStatus.Caution, $"Windows drive status: {status}");
            r.Notes.Add("Hours and temperature aren't available through windows_exporter");
            r.Evaluate();
            snap.Rows.Add(TileRow.Drive(r.ShortTitle, r, "Drive health"));
            foreach (var w in r.Warnings) snap.Problem(ServiceStatus.Warning, $"Drive {r.Name} ({r.Model}): {w.Text}");
        }
    }

    private ServiceSnapshot Linux(List<Sample> s)
    {
        var idle = Sum(s, "node_cpu_seconds_total", x => x.Labels.GetValueOrDefault("mode") is "idle" or "iowait");
        var total = Sum(s, "node_cpu_seconds_total");
        var memTotal = First(s, "node_memory_MemTotal_bytes");
        var memFree = First(s, "node_memory_MemAvailable_bytes");
        var boot = First(s, "node_boot_time_seconds");
        bool RealNic(Sample x) => x.Labels.GetValueOrDefault("device") is { } d && d != "lo" && !d.StartsWith("veth") && !d.StartsWith("docker") && !d.StartsWith("br-");
        var rx = Sum(s, "node_network_receive_bytes_total", RealNic);
        var tx = Sum(s, "node_network_transmit_bytes_total", RealNic);
        bool RealFs(Sample x) => x.Labels.GetValueOrDefault("fstype") is not ("tmpfs" or "overlay" or "squashfs" or "devtmpfs" or "ramfs" or null);
        var sizes = s.Where(x => x.Name == "node_filesystem_size_bytes" && RealFs(x))
            .GroupBy(x => x.Labels.GetValueOrDefault("mountpoint", "")).ToDictionary(g => g.Key, g => g.First().Value);
        var disks = s.Where(x => x.Name == "node_filesystem_avail_bytes" && RealFs(x))
            .GroupBy(x => x.Labels.GetValueOrDefault("mountpoint", "")).Where(g => sizes.ContainsKey(g.Key))
            .Select(g => (g.Key, sizes[g.Key], g.First().Value));
        var uname = s.FirstOrDefault(x => x.Name == "node_uname_info");
        return Build(idle, total, memTotal, memFree, boot, rx, tx, disks,
            uname is null ? "Linux" : $"Linux {uname.Labels.GetValueOrDefault("release")}", uname?.Labels.GetValueOrDefault("nodename") ?? "");
    }

    public void Dispose() { _http.Dispose(); _wmi?.Dispose(); }
}

// ===================================================================== HTTP / ping / TCP

public sealed class HttpMonitor : IServiceMonitor
{
    private readonly ServiceConfig _c;
    private readonly HttpClient _http;
    private DateTime? _certExpiry;

    public HttpMonitor(ServiceConfig c) { _c = c; _http = MonitorFactory.Http(c, exp => _certExpiry = exp); }

    public async Task<ServiceSnapshot> PollAsync(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var resp = await _http.GetAsync(MonitorFactory.BaseUrl(_c), ct);
            var body = _c.Keyword.Length > 0 ? await resp.Content.ReadAsStringAsync(ct) : "";
            sw.Stop();
            var code = (int)resp.StatusCode;
            var s = new ServiceSnapshot
            {
                Value = $"{code} {resp.ReasonPhrase} · {sw.ElapsedMilliseconds} ms",
                Subtitle = MonitorFactory.BaseUrl(_c),
                Metric = sw.ElapsedMilliseconds,
            };
            if (code >= 400) s.Problem(code < 500 ? ServiceStatus.Warning : ServiceStatus.Down, $"The page answered {code} {resp.ReasonPhrase}");
            if (sw.ElapsedMilliseconds > 3000) s.Problem(ServiceStatus.Warning, $"Slow response: {sw.ElapsedMilliseconds} ms");
            if (_c.Keyword.Length > 0)
            {
                var found = body.Contains(_c.Keyword, StringComparison.OrdinalIgnoreCase);
                s.Rows.Add(new TileRow($"Contains \"{_c.Keyword}\"", found ? "yes" : "NO", group: "Keyword"));
                if (!found) s.Problem(ServiceStatus.Down, $"The page doesn't contain \"{_c.Keyword}\"");
            }
            if (_certExpiry is { } exp && MonitorFactory.BaseUrl(_c).StartsWith("https"))
            {
                var days = (exp - DateTime.Now).TotalDays;
                s.Rows.Add(new TileRow("Certificate expires", $"{exp:yyyy-MM-dd} ({days:0} days)"));
                if (days < 0) s.Problem(ServiceStatus.Down, $"TLS certificate expired on {exp:yyyy-MM-dd}");
                else if (days < 14) s.Problem(ServiceStatus.Warning, $"TLS certificate expires in {days:0} days ({exp:yyyy-MM-dd})");
            }
            return s;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return ServiceSnapshot.Down(MonitorFactory.Describe(ex));
        }
    }

    public void Dispose() => _http.Dispose();
}

public sealed class PingMonitor : IServiceMonitor
{
    private readonly ServiceConfig _c;
    public PingMonitor(ServiceConfig c) => _c = c;

    public async Task<ServiceSnapshot> PollAsync(CancellationToken ct)
    {
        try
        {
            using var ping = new Ping();
            var r = await ping.SendPingAsync(_c.Host.Trim(), 2000);
            if (r.Status != IPStatus.Success) return ServiceSnapshot.Down(r.Status.ToString());
            var s = new ServiceSnapshot { Value = $"{r.RoundtripTime} ms", Subtitle = $"{_c.Host} ({r.Address})", Metric = r.RoundtripTime };
            return s;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return ServiceSnapshot.Down(ex.InnerException?.Message ?? ex.Message);
        }
    }

    public void Dispose() { }
}

public sealed class TcpMonitor : IServiceMonitor
{
    private readonly ServiceConfig _c;
    public TcpMonitor(ServiceConfig c) => _c = c;

    public async Task<ServiceSnapshot> PollAsync(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var tcp = new TcpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(3000);
            await tcp.ConnectAsync(_c.Host.Trim(), _c.Port, timeout.Token);
            return new ServiceSnapshot { Value = $"Open · {sw.ElapsedMilliseconds} ms", Subtitle = $"{_c.Host}:{_c.Port}", Metric = sw.ElapsedMilliseconds };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ServiceSnapshot.Down($"{_c.Host}:{_c.Port} timed out");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return ServiceSnapshot.Down($"{_c.Host}:{_c.Port} {ex.Message}");
        }
    }

    public void Dispose() { }
}

/// <summary>One problem found by a check (shown in the status tooltip and the status window).</summary>
public sealed record ServiceIssue(ServiceStatus Severity, string Text);
