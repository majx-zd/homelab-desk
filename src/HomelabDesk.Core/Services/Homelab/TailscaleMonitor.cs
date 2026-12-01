using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using ProxmoxDesk.ViewModels;

namespace ProxmoxDesk.Services.Homelab;

public enum TsConnection { Offline, Direct, Relayed, Idle, Self, Unknown }

/// <summary>A machine in the tailnet, merged from the local client (live connection state) and the Tailscale API (whole account).</summary>
public sealed class TailscaleDevice
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string DnsName { get; set; } = "";
    public string Ip { get; set; } = "";
    public string Ipv6 { get; set; } = "";
    public string Os { get; set; } = "";
    public string User { get; set; } = "";
    public bool Online { get; set; }
    public TsConnection Connection { get; set; } = TsConnection.Unknown;
    /// <summary>"direct 1.2.3.4:41641", "relay fra" …</summary>
    public string Path { get; set; } = "";
    public DateTime? LastSeen { get; set; }
    public double RxBytes { get; set; }
    public double TxBytes { get; set; }
    public bool IsExitNode { get; set; }
    public bool OffersExitNode { get; set; }
    public string Tags { get; set; } = "";
    public string Version { get; set; } = "";
    public bool UpdateAvailable { get; set; }
    public DateTime? KeyExpires { get; set; }
    public bool Authorized { get; set; } = true;
}

public sealed class TailscaleUser
{
    public string Name { get; set; } = "";
    public string Login { get; set; } = "";
    public string Role { get; set; } = "";
    public string Status { get; set; } = "";
    public int Devices { get; set; }
    public DateTime? LastSeen { get; set; }
}

public sealed class TailscaleData
{
    public string Tailnet { get; set; } = "";
    public string BackendState { get; set; } = "";
    public string SelfName { get; set; } = "";
    public string Version { get; set; } = "";
    public bool HasLocal { get; set; }
    public bool HasApi { get; set; }
    public string? CliPath { get; set; }
    public List<TailscaleDevice> Devices { get; } = new();
    public List<TailscaleUser> Users { get; } = new();
}

/// <summary>
/// Tailscale: reads `tailscale status --json` from the client on this PC (live: online, direct or relayed, traffic)
/// and, with an API access token, the Tailscale API for every device and user in the account.
/// </summary>
public sealed class TailscaleMonitor : IServiceMonitor
{
    private readonly ServiceConfig _c;
    private readonly string _apiKey;
    private readonly HttpClient _http;

    public TailscaleMonitor(ServiceConfig c, string apiKey)
    {
        _c = c; _apiKey = apiKey.Trim();
        _http = MonitorFactory.Http(c);
        if (_apiKey.Length > 0) _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
    }

    private string ApiBase => string.IsNullOrWhiteSpace(_c.Url) ? "https://api.tailscale.com" : MonitorFactory.BaseUrl(_c);
    private string TailnetName => string.IsNullOrWhiteSpace(_c.Keyword) ? "-" : Uri.EscapeDataString(_c.Keyword.Trim());

    // ------------------------------------------------------------ CLI

    public static string? FindCli()
    {
        var env = Environment.GetEnvironmentVariable("PROXMOXDESK_TAILSCALE");
        if (!string.IsNullOrEmpty(env) && File.Exists(env)) return env;
        var candidates = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            candidates.Add(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe"));
            candidates.Add(@"C:\Program Files\Tailscale\tailscale.exe");
        }
        else if (OperatingSystem.IsMacOS())
            candidates.Add("/Applications/Tailscale.app/Contents/MacOS/Tailscale");
        var exe = OperatingSystem.IsWindows() ? "tailscale.exe" : "tailscale";
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            candidates.Add(System.IO.Path.Combine(dir, exe));
        return candidates.FirstOrDefault(File.Exists);
    }

    public static async Task<(int code, string output)> RunCli(string cli, IEnumerable<string> args, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(cli) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Couldn't start tailscale");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var outTask = p.StandardOutput.ReadToEndAsync(cts.Token);
        var errTask = p.StandardError.ReadToEndAsync(cts.Token);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } throw new TimeoutException("tailscale didn't answer in time"); }
        var output = await outTask + await errTask;
        return (p.ExitCode, output);
    }

    /// <summary>`tailscale ping`: shows whether the path is direct or via a DERP relay, and the latency.</summary>
    public static async Task<string> PingAsync(string target, CancellationToken ct = default)
    {
        var cli = FindCli();
        if (cli is not null)
        {
            try
            {
                var (_, output) = await RunCli(cli, new[] { "ping", "--c", "4", "--timeout", "3s", target }, TimeSpan.FromSeconds(20), ct);
                return output.Trim().Length > 0 ? output.Trim() : "No answer.";
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { return "tailscale ping failed: " + ex.Message; }
        }
        // No Tailscale client here: plain ICMP over whatever route exists.
        using var ping = new System.Net.NetworkInformation.Ping();
        var lines = new List<string>();
        for (int i = 0; i < 4; i++)
        {
            try
            {
                var r = await ping.SendPingAsync(target, 2000);
                lines.Add(r.Status == System.Net.NetworkInformation.IPStatus.Success ? $"reply from {r.Address}: {r.RoundtripTime} ms" : $"{r.Status}");
            }
            catch (Exception ex) { lines.Add(ex.InnerException?.Message ?? ex.Message); break; }
            await Task.Delay(400, ct);
        }
        return $"(Tailscale client not found on {Platform.ThisDevice}: ICMP ping)\n" + string.Join("\n", lines);
    }

    private static string Str(JsonElement e, string k) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
    private static bool Bool(JsonElement e, string k) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True;
    private static double Num(JsonElement e, string k) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
    private static DateTime? Time(JsonElement e, string k)
    {
        var s = Str(e, k);
        if (s.Length == 0 || s.StartsWith("0001")) return null;
        return DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t.ToLocalTime() : null;
    }
    private static List<string> Strings(JsonElement e, string k) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList() : new();

    private static string Short(string dns) => dns.TrimEnd('.').Split('.')[0];

    private async Task ReadLocal(TailscaleData d, string cli, CancellationToken ct)
    {
        var (code, json) = await RunCli(cli, new[] { "status", "--json" }, TimeSpan.FromSeconds(10), ct);
        var start = json.IndexOf('{');
        if (start < 0) throw new InvalidOperationException("tailscale status: " + json.Trim());
        using var doc = JsonDocument.Parse(json[start..]);
        var root = doc.RootElement;
        d.HasLocal = true;
        d.BackendState = Str(root, "BackendState");
        d.Version = Str(root, "Version").Split('-')[0];
        if (root.TryGetProperty("CurrentTailnet", out var tn)) d.Tailnet = Str(tn, "Name");
        if (d.Tailnet.Length == 0) d.Tailnet = Str(root, "MagicDNSSuffix");

        var users = new Dictionary<string, (string login, string name)>();
        if (root.TryGetProperty("User", out var um) && um.ValueKind == JsonValueKind.Object)
            foreach (var u in um.EnumerateObject())
                users[u.Name] = (Str(u.Value, "LoginName"), Str(u.Value, "DisplayName"));

        TailscaleDevice Dev(JsonElement p, bool self)
        {
            var ips = Strings(p, "TailscaleIPs");
            var uid = p.TryGetProperty("UserID", out var ue) ? ue.ToString() : "";
            var cur = Str(p, "CurAddr");
            var relay = Str(p, "Relay");
            var online = self || Bool(p, "Online");
            var conn = self ? TsConnection.Self
                : !online ? TsConnection.Offline
                : cur.Length > 0 ? TsConnection.Direct
                : Bool(p, "Active") && relay.Length > 0 ? TsConnection.Relayed
                : TsConnection.Idle;
            var tags = Strings(p, "Tags");
            return new TailscaleDevice
            {
                Key = Str(p, "PublicKey"),
                Name = Str(p, "DNSName").Length > 0 ? Short(Str(p, "DNSName")) : Str(p, "HostName"),
                DnsName = Str(p, "DNSName").TrimEnd('.'),
                Ip = ips.FirstOrDefault(i => i.Contains('.')) ?? "",
                Ipv6 = ips.FirstOrDefault(i => i.Contains(':')) ?? "",
                Os = Str(p, "OS"),
                User = tags.Count > 0 ? "tagged" : users.TryGetValue(uid, out var u) ? u.login : "",
                Tags = string.Join(" ", tags),
                Online = online,
                Connection = conn,
                Path = conn switch
                {
                    TsConnection.Direct => "direct " + cur,
                    TsConnection.Relayed => "relay " + relay,
                    TsConnection.Idle => relay.Length > 0 ? "idle · home relay " + relay : "idle",
                    _ => "",
                },
                LastSeen = online ? DateTime.Now : Time(p, "LastSeen"),
                RxBytes = Num(p, "RxBytes"),
                TxBytes = Num(p, "TxBytes"),
                IsExitNode = Bool(p, "ExitNode"),
                OffersExitNode = Bool(p, "ExitNodeOption"),
            };
        }

        if (root.TryGetProperty("Self", out var self) && self.ValueKind == JsonValueKind.Object)
        {
            var me = Dev(self, true);
            d.SelfName = me.Name;
            d.Devices.Add(me);
        }
        if (root.TryGetProperty("Peer", out var peers) && peers.ValueKind == JsonValueKind.Object)
            foreach (var p in peers.EnumerateObject()) d.Devices.Add(Dev(p.Value, false));
        if (d.Users.Count == 0)
            foreach (var (login, name) in users.Values.DistinctBy(u => u.login).Where(u => u.login.Length > 0 && !u.login.StartsWith("tagged")))
                d.Users.Add(new TailscaleUser { Login = login, Name = name, Devices = d.Devices.Count(x => x.User == login) });
    }

    private async Task<JsonElement> Api(string path, CancellationToken ct)
    {
        using var resp = await _http.GetAsync($"{ApiBase}/api/v2/tailnet/{TailnetName}/{path}", ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if ((int)resp.StatusCode is 401 or 403) throw new UnauthorizedAccessException("Tailscale API rejected the access token (create one under Settings › Keys › API access token)");
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"Tailscale API answered {(int)resp.StatusCode}: {body.Trim()}");
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.Clone();
    }

    private async Task ReadApi(TailscaleData d, CancellationToken ct)
    {
        var devs = await Api("devices?fields=all", ct);
        d.HasApi = true;
        if (devs.TryGetProperty("devices", out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var x in arr.EnumerateArray())
            {
                var addrs = Strings(x, "addresses");
                var ip = addrs.FirstOrDefault(a => a.Contains('.')) ?? "";
                var name = Str(x, "name");
                var match = d.Devices.FirstOrDefault(m => (ip.Length > 0 && m.Ip == ip) || (name.Length > 0 && m.DnsName == name.TrimEnd('.')));
                var seen = Time(x, "lastSeen");
                var connected = x.TryGetProperty("connectedToControl", out var cc) && cc.ValueKind == JsonValueKind.True;
                var tags = Strings(x, "tags");
                if (match is null)
                {
                    // Not in this PC's view (e.g. not shared with it, or no local client): API data only.
                    var online = connected || (seen is { } s && DateTime.Now - s < TimeSpan.FromMinutes(5));
                    match = new TailscaleDevice
                    {
                        Name = Str(x, "hostname").Length > 0 ? Short(name.Length > 0 ? name : Str(x, "hostname")) : Short(name),
                        DnsName = name, Ip = ip, Ipv6 = addrs.FirstOrDefault(a => a.Contains(':')) ?? "",
                        Online = online,
                        Connection = online ? TsConnection.Unknown : TsConnection.Offline,
                        LastSeen = seen,
                    };
                    d.Devices.Add(match);
                }
                else if (!match.Online && seen is not null) match.LastSeen = seen;
                if (match.Os.Length == 0) match.Os = Str(x, "os");
                if (match.User.Length == 0 || match.User == "tagged") match.User = tags.Count > 0 ? "tagged" : Str(x, "user");
                if (tags.Count > 0) match.Tags = string.Join(" ", tags);
                match.Version = Str(x, "clientVersion").Split('-')[0];
                match.UpdateAvailable = Bool(x, "updateAvailable");
                match.KeyExpires = Bool(x, "keyExpiryDisabled") ? null : Time(x, "expires");
                match.Authorized = !x.TryGetProperty("authorized", out var au) || au.ValueKind != JsonValueKind.False;
            }

        try
        {
            var users = await Api("users", ct);
            if (users.TryGetProperty("users", out var ua) && ua.ValueKind == JsonValueKind.Array)
            {
                d.Users.Clear();
                foreach (var u in ua.EnumerateArray())
                    d.Users.Add(new TailscaleUser
                    {
                        Name = Str(u, "displayName"), Login = Str(u, "loginName"), Role = Str(u, "role"), Status = Str(u, "status"),
                        Devices = (int)Num(u, "deviceCount"), LastSeen = Time(u, "lastSeen"),
                    });
            }
        }
        catch (HttpRequestException) { }   // the users endpoint needs an owner/admin token; devices still work
    }

    public async Task<ServiceSnapshot> PollAsync(CancellationToken ct)
    {
        var d = new TailscaleData { CliPath = FindCli() };
        var problems = new List<string>();
        if (d.CliPath is not null)
        {
            try { await ReadLocal(d, d.CliPath, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { problems.Add("Local client: " + ex.Message); }
        }
        else problems.Add("Tailscale client not found on this PC");
        if (_apiKey.Length > 0)
        {
            try { await ReadApi(d, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { problems.Add("API: " + MonitorFactory.Describe(ex)); }
        }

        if (!d.HasLocal && !d.HasApi)
            return ServiceSnapshot.Down(string.Join(". ", problems) + ". Install Tailscale on this PC, or add an API access token.");

        var s = new ServiceSnapshot { Extra = d };
        var peers = d.Devices.Where(x => x.Connection != TsConnection.Self).ToList();
        int online = peers.Count(x => x.Online), offline = peers.Count - online;
        int direct = peers.Count(x => x.Connection == TsConnection.Direct), relayed = peers.Count(x => x.Connection == TsConnection.Relayed);
        s.Value = $"{online} online · {offline} offline";
        s.Percent = peers.Count > 0 ? 100.0 * online / peers.Count : 0;
        var self = d.Devices.FirstOrDefault(x => x.Connection == TsConnection.Self);
        s.Subtitle = string.Join(" · ", new[]
        {
            d.Tailnet,
            self is not null ? $"this PC: {self.Name} {self.Ip}" : "",
            d.Version.Length > 0 ? "Tailscale " + d.Version : "",
            problems.Count > 0 && (d.HasLocal ^ d.HasApi) ? problems[0] : "",
        }.Where(x => x.Length > 0));
        if (d.HasLocal && d.BackendState != "Running")
        {
            s.Problem(ServiceStatus.Warning, $"The Tailscale client on this PC is {(d.BackendState.Length > 0 ? d.BackendState : "not running")} (not connected)");
            s.Value = "Tailscale is " + (d.BackendState.Length > 0 ? d.BackendState : "not running");
        }

        s.Rows.Add(new TileRow("Online", online.ToString(), group: "Devices"));
        s.Rows.Add(new TileRow("Offline", offline.ToString(), group: "Devices"));
        if (d.HasLocal)
        {
            s.Rows.Add(new TileRow("Direct", direct.ToString(), group: "Connections"));
            s.Rows.Add(new TileRow("Relayed (DERP)", relayed.ToString(), group: "Connections"));
        }
        var exit = peers.FirstOrDefault(x => x.IsExitNode);
        s.Rows.Add(new TileRow("Exit node", exit?.Name ?? "none", group: "Connections"));
        if (d.Users.Count > 0) s.Rows.Add(new TileRow("Users", d.Users.Count.ToString(), group: "Users"));
        var expiring = d.Devices.Count(x => x.KeyExpires is { } e && e - DateTime.Now < TimeSpan.FromDays(14));
        if (expiring > 0)
        {
            s.Rows.Add(new TileRow("Keys expiring < 14 days", expiring.ToString(), group: "Health"));
            foreach (var x in d.Devices.Where(x => x.KeyExpires is { } e && e - DateTime.Now < TimeSpan.FromDays(14)))
                s.Problem(ServiceStatus.Warning, $"{x.Name}: node key expires {x.KeyExpires:yyyy-MM-dd} (re-authenticate it, or disable key expiry in the admin console)");
        }
        foreach (var x in d.Devices.Where(x => !x.Authorized)) s.Problem(ServiceStatus.Warning, $"{x.Name} is waiting for approval in the admin console");
        if (problems.Count > 0 && (d.HasLocal ^ d.HasApi)) s.Issues.Add(new ServiceIssue(ServiceStatus.Unknown, problems[0]));
        var updates = d.Devices.Count(x => x.UpdateAvailable);
        if (updates > 0) s.Rows.Add(new TileRow("Updates available", updates.ToString(), group: "Health"));
        foreach (var x in peers.Where(x => x.Online).OrderBy(x => x.Name).Take(8))
            s.Rows.Add(new TileRow(x.Name, $"{x.Ip} · {ConnText(x)}", group: "Online devices"));
        return s;
    }

    public static string ConnText(TailscaleDevice x) => x.Connection switch
    {
        TsConnection.Direct => "direct",
        TsConnection.Relayed => "relayed " + x.Path.Replace("relay ", ""),
        TsConnection.Idle => "idle",
        TsConnection.Self => "this PC",
        TsConnection.Offline => "offline",
        _ => "online",
    };

    public void Dispose() => _http.Dispose();
}
