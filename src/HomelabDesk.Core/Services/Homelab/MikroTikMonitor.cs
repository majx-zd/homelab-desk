using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ProxmoxDesk.ViewModels;

namespace ProxmoxDesk.Services.Homelab;

using Row = Dictionary<string, string>;

/// <summary>Talks to RouterOS: the REST API (RouterOS 7.1+, served by the www / www-ssl service) or the classic API (port 8728 / 8729).</summary>
internal interface IRouterOs : IDisposable
{
    string Kind { get; }
    /// <summary>Lists a menu, e.g. "/interface" (like "print").</summary>
    Task<List<Row>> Print(string menu, CancellationToken ct);
    /// <summary>Runs a command such as "/interface/ethernet/monitor" with arguments.</summary>
    Task<List<Row>> Run(string command, IReadOnlyDictionary<string, string> args, CancellationToken ct);
}

internal sealed class RouterOsRest : IRouterOs
{
    private readonly HttpClient _http;
    private readonly string _base;
    public string Kind => "REST API";

    public RouterOsRest(ServiceConfig c, string user, string password)
    {
        _http = MonitorFactory.Http(c);
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));
        var b = MonitorFactory.BaseUrl(c);
        _base = Uri.TryCreate(b, UriKind.Absolute, out var u) ? u.GetLeftPart(UriPartial.Authority) : b;
    }

    private static List<Row> Parse(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var list = new List<Row>();
        IEnumerable<JsonElement> items = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray() : new[] { doc.RootElement };
        foreach (var o in items)
        {
            if (o.ValueKind != JsonValueKind.Object) continue;
            var r = new Row();
            foreach (var p in o.EnumerateObject()) r[p.Name] = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : p.Value.ToString();
            list.Add(r);
        }
        return list;
    }

    private async Task<List<Row>> Send(HttpRequestMessage req, CancellationToken ct)
    {
        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized) throw new UnauthorizedAccessException("RouterOS rejected the user name or password");
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"RouterOS REST answered {(int)resp.StatusCode} {resp.ReasonPhrase}", null, resp.StatusCode);
        if (!body.TrimStart().StartsWith('[') && !body.TrimStart().StartsWith('{'))
            throw new HttpRequestException("No RouterOS REST API here (needs RouterOS 7.1+ with the www or www-ssl service)", null, System.Net.HttpStatusCode.NotFound);
        return Parse(body);
    }

    public Task<List<Row>> Print(string menu, CancellationToken ct) =>
        Send(new HttpRequestMessage(HttpMethod.Get, _base + "/rest" + menu), ct);

    public Task<List<Row>> Run(string command, IReadOnlyDictionary<string, string> args, CancellationToken ct) =>
        Send(new HttpRequestMessage(HttpMethod.Post, _base + "/rest" + command)
        {
            Content = new StringContent(JsonSerializer.Serialize(args), Encoding.UTF8, "application/json"),
        }, ct);

    public void Dispose() => _http.Dispose();
}

/// <summary>The classic RouterOS API (TCP 8728, length-prefixed words). Works on RouterOS 6 and 7.</summary>
internal sealed class RouterOsApi : IRouterOs
{
    private readonly string _host;
    private readonly int _port;
    private readonly string _user, _password;
    private TcpClient? _tcp;
    private Stream? _s;
    private readonly SemaphoreSlim _lock = new(1, 1);
    public string Kind => $"API port {_port}";

    public RouterOsApi(string host, int port, string user, string password) { _host = host; _port = port; _user = user; _password = password; }

    private async Task Connect(CancellationToken ct)
    {
        Close();
        _tcp = new TcpClient();
        using (var t = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            t.CancelAfter(TimeSpan.FromSeconds(8));
            await _tcp.ConnectAsync(_host, _port, t.Token);
        }
        Stream s = _tcp.GetStream();
        if (_port == 8729)
        {
            var ssl = new System.Net.Security.SslStream(s, false, (_, _, _, _) => true);   // RouterOS uses a self-signed cert by default
            await ssl.AuthenticateAsClientAsync(_host);
            s = ssl;
        }
        _s = s;
        // RouterOS 6.43+: plain login. Older: challenge/response.
        var r = await Talk(new[] { "/login", "=name=" + _user, "=password=" + _password }, ct);
        var ret = r.Done.GetValueOrDefault("ret");
        if (!string.IsNullOrEmpty(ret))
        {
            var challenge = Convert.FromHexString(ret);
            var data = new byte[1 + Encoding.UTF8.GetByteCount(_password) + challenge.Length];
            Encoding.UTF8.GetBytes(_password, 0, _password.Length, data, 1);
            challenge.CopyTo(data, data.Length - challenge.Length);
            var hash = Convert.ToHexString(MD5.HashData(data)).ToLowerInvariant();
            await Talk(new[] { "/login", "=name=" + _user, "=response=00" + hash }, ct);
        }
    }

    private sealed record Reply(List<Row> Rows, Row Done);

    private async Task<Reply> Talk(IEnumerable<string> words, CancellationToken ct)
    {
        var s = _s ?? throw new IOException("not connected");
        using var ms = new MemoryStream();
        foreach (var w in words) WriteWord(ms, w);
        ms.WriteByte(0);
        await s.WriteAsync(ms.ToArray(), ct);
        await s.FlushAsync(ct);

        var rows = new List<Row>();
        string? trap = null;
        while (true)
        {
            var sentence = await ReadSentence(s, ct);
            if (sentence.Count == 0) continue;
            var attrs = new Row();
            foreach (var w in sentence.Skip(1))
            {
                if (!w.StartsWith('=')) continue;
                var eq = w.IndexOf('=', 1);
                if (eq > 0) attrs[w[1..eq]] = w[(eq + 1)..];
            }
            switch (sentence[0])
            {
                case "!re": rows.Add(attrs); break;
                case "!trap": trap ??= attrs.GetValueOrDefault("message", "error"); break;
                case "!fatal": throw new IOException("RouterOS closed the session: " + string.Join(" ", sentence.Skip(1)));
                case "!done":
                    if (trap is not null)
                        throw trap.Contains("invalid user name or password", StringComparison.OrdinalIgnoreCase) || trap.Contains("cannot log in", StringComparison.OrdinalIgnoreCase)
                            ? new UnauthorizedAccessException("RouterOS rejected the user name or password")
                            : new InvalidOperationException("RouterOS: " + trap);
                    return new Reply(rows, attrs);
            }
        }
    }

    private static void WriteWord(Stream s, string word)
    {
        var b = Encoding.UTF8.GetBytes(word);
        var n = b.Length;
        if (n < 0x80) s.WriteByte((byte)n);
        else if (n < 0x4000) { n |= 0x8000; s.WriteByte((byte)(n >> 8)); s.WriteByte((byte)n); }
        else if (n < 0x200000) { n |= 0xC00000; s.WriteByte((byte)(n >> 16)); s.WriteByte((byte)(n >> 8)); s.WriteByte((byte)n); }
        else if (n < 0x10000000) { n |= unchecked((int)0xE0000000); s.WriteByte((byte)(n >> 24)); s.WriteByte((byte)(n >> 16)); s.WriteByte((byte)(n >> 8)); s.WriteByte((byte)n); }
        else { s.WriteByte(0xF0); s.WriteByte((byte)(n >> 24)); s.WriteByte((byte)(n >> 16)); s.WriteByte((byte)(n >> 8)); s.WriteByte((byte)n); }
        s.Write(b);
    }

    private static async Task<int> ReadByte(Stream s, CancellationToken ct)
    {
        var one = new byte[1];
        if (await s.ReadAsync(one, ct) == 0) throw new IOException("RouterOS closed the connection");
        return one[0];
    }

    private static async Task<List<string>> ReadSentence(Stream s, CancellationToken ct)
    {
        var words = new List<string>();
        while (true)
        {
            int c = await ReadByte(s, ct), len;
            if ((c & 0x80) == 0) len = c;
            else if ((c & 0xC0) == 0x80) len = ((c & 0x3F) << 8) | await ReadByte(s, ct);
            else if ((c & 0xE0) == 0xC0) len = ((c & 0x1F) << 16) | (await ReadByte(s, ct) << 8) | await ReadByte(s, ct);
            else if ((c & 0xF0) == 0xE0) len = ((c & 0x0F) << 24) | (await ReadByte(s, ct) << 16) | (await ReadByte(s, ct) << 8) | await ReadByte(s, ct);
            else len = (await ReadByte(s, ct) << 24) | (await ReadByte(s, ct) << 16) | (await ReadByte(s, ct) << 8) | await ReadByte(s, ct);
            if (len == 0) return words;
            var buf = new byte[len];
            await s.ReadExactlyAsync(buf, ct);
            words.Add(Encoding.UTF8.GetString(buf));
        }
    }

    private async Task<List<Row>> Exec(IEnumerable<string> words, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    if (_s is null) await Connect(ct);
                    return (await Talk(words, ct)).Rows;
                }
                catch (IOException) when (attempt == 0) { Close(); }   // stale connection: reconnect once
                catch (Exception ex) when (ex is not InvalidOperationException) { Close(); throw; }
            }
        }
        finally { _lock.Release(); }
    }

    public Task<List<Row>> Print(string menu, CancellationToken ct) => Exec(new[] { menu + "/print" }, ct);

    public Task<List<Row>> Run(string command, IReadOnlyDictionary<string, string> args, CancellationToken ct) =>
        Exec(new[] { command }.Concat(args.Select(a => $"={a.Key}={a.Value}")), ct);

    private void Close()
    {
        try { _s?.Dispose(); } catch { }
        try { _tcp?.Dispose(); } catch { }
        _s = null; _tcp = null;
    }

    public void Dispose() => Close();
}

/// <summary>
/// MikroTik router: internet (WAN) throughput, packets, every port's link speed and traffic, which VLAN / bridge each port is on,
/// DHCP leases, CPU, RAM, temperature and RouterOS version.
/// </summary>
public sealed class MikroTikMonitor : IServiceMonitor
{
    private readonly ServiceConfig _c;
    private readonly string _password;
    private IRouterOs? _ros;
    private readonly Dictionary<string, (double rx, double tx, double rxp, double txp, DateTime at)> _last = new();
    private DateTime _lastLinkCheck = DateTime.MinValue;
    private Dictionary<string, Row> _links = new();

    public MikroTikMonitor(ServiceConfig c, string password) { _c = c; _password = password; }

    private string Host => Uri.TryCreate(MonitorFactory.BaseUrl(_c), UriKind.Absolute, out var u) ? u.Host : _c.Url.Trim();
    private int ExplicitPort => Uri.TryCreate(MonitorFactory.BaseUrl(_c), UriKind.Absolute, out var u) && !u.IsDefaultPort ? u.Port : 0;

    private async Task<IRouterOs> Connect(CancellationToken ct)
    {
        var user = string.IsNullOrWhiteSpace(_c.Username) ? "admin" : _c.Username.Trim();
        if (ExplicitPort is 8728 or 8729) return new RouterOsApi(Host, ExplicitPort, user, _password);

        var rest = new RouterOsRest(_c, user, _password);
        try
        {
            await rest.Print("/system/identity", ct);
            return rest;
        }
        catch (UnauthorizedAccessException) { rest.Dispose(); throw; }
        catch (Exception restError) when (!ct.IsCancellationRequested)
        {
            rest.Dispose();
            // RouterOS 6, or the web service is off: use the classic API.
            var api = new RouterOsApi(Host, 8728, user, _password);
            try { await api.Print("/system/identity", ct); return api; }
            catch (UnauthorizedAccessException) { api.Dispose(); throw; }
            catch (Exception apiError) when (!ct.IsCancellationRequested)
            {
                api.Dispose();
                throw new InvalidOperationException(
                    $"Couldn't reach RouterOS. REST ({MonitorFactory.BaseUrl(_c)}/rest): {MonitorFactory.Describe(restError)}. API ({Host}:8728): {MonitorFactory.Describe(apiError)}. " +
                    "Turn on IP › Services › 'api' (port 8728), or 'www'/'www-ssl' on RouterOS 7, and allow this PC's address there.");
            }
        }
    }

    public async Task<ServiceSnapshot> PollAsync(CancellationToken ct)
    {
        try
        {
            _ros ??= await Connect(ct);
            return await Collect(_ros, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _ros?.Dispose();
            _ros = null;
            return ServiceSnapshot.Down(ex is UnauthorizedAccessException ? ex.Message + ". The user needs at least the 'read' policy (plus 'api' or 'rest-api')." : MonitorFactory.Describe(ex));
        }
    }

    private static double N(Row r, string k) =>
        r.TryGetValue(k, out var v) && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;
    private static string S(Row r, string k) => r.TryGetValue(k, out var v) ? v : "";
    private static bool B(Row r, string k) => S(r, k) == "true";

    private static async Task<List<Row>> Try(Task<List<Row>> t)
    {
        try { return await t; } catch (InvalidOperationException) { return new(); } catch (HttpRequestException) { return new(); }
    }

    private async Task<ServiceSnapshot> Collect(IRouterOs ros, CancellationToken ct)
    {
        var res = (await ros.Print("/system/resource", ct)).FirstOrDefault() ?? new Row();
        var ident = S((await Try(ros.Print("/system/identity", ct))).FirstOrDefault() ?? new Row(), "name");
        var health = await Try(ros.Print("/system/health", ct));
        var ifaces = await ros.Print("/interface", ct);
        var routes = await Try(ros.Print("/ip/route", ct));
        var bridgePorts = await Try(ros.Print("/interface/bridge/port", ct));
        var bridgeVlans = await Try(ros.Print("/interface/bridge/vlan", ct));
        var vlanIfs = await Try(ros.Print("/interface/vlan", ct));
        var leases = await Try(ros.Print("/ip/dhcp-server/lease", ct));
        var addrs = await Try(ros.Print("/ip/address", ct));

        // Link speed of every running ethernet / SFP port. Slow-changing, so every 30 s.
        var ether = ifaces.Where(i => S(i, "type") == "ether").ToList();
        if (DateTime.Now - _lastLinkCheck > TimeSpan.FromSeconds(30) && ether.Count > 0)
        {
            var names = string.Join(",", ether.Where(i => B(i, "running")).Select(i => S(i, "name")));
            if (names.Length > 0)
            {
                var mon = await Try(ros.Run("/interface/ethernet/monitor", new Dictionary<string, string> { ["numbers"] = names, ["once"] = "" }, ct));
                _links = mon.Where(m => S(m, "name").Length > 0).GroupBy(m => S(m, "name")).ToDictionary(g => g.Key, g => g.First());
            }
            _lastLinkCheck = DateTime.Now;
        }

        // Rates from byte / packet counters.
        var now = DateTime.UtcNow;
        var rates = new Dictionary<string, (double rx, double tx, double rxp, double txp)>();
        foreach (var i in ifaces)
        {
            var name = S(i, "name");
            double rx = N(i, "rx-byte"), tx = N(i, "tx-byte"), rxp = N(i, "rx-packet"), txp = N(i, "tx-packet");
            if (_last.TryGetValue(name, out var p))
            {
                var dt = (now - p.at).TotalSeconds;
                if (dt > 0.2 && rx >= p.rx && tx >= p.tx)
                    rates[name] = ((rx - p.rx) / dt, (tx - p.tx) / dt, Math.Max(0, rxp - p.rxp) / dt, Math.Max(0, txp - p.txp) / dt);
            }
            _last[name] = (rx, tx, rxp, txp, now);
        }

        // WAN: configured name, else the interface of the active default route.
        var wan = _c.Keyword.Trim();
        if (wan.Length == 0)
        {
            var def = routes.FirstOrDefault(r => S(r, "dst-address") == "0.0.0.0/0" && S(r, "active") == "true" && S(r, "disabled") != "true")
                      ?? routes.FirstOrDefault(r => S(r, "dst-address") == "0.0.0.0/0");
            if (def is not null)
            {
                var gw = S(def, "immediate-gw");                 // v7: "10.0.0.1%ether1"
                if (gw.Contains('%')) wan = gw[(gw.IndexOf('%') + 1)..];
                else if (gw.Length > 0 && ifaces.Any(i => S(i, "name") == gw)) wan = gw;
                else
                {
                    var gs = S(def, "gateway-status");           // v6: "1.2.3.4 reachable via  ether1"
                    var via = gs.LastIndexOf(" via ", StringComparison.Ordinal);
                    if (via >= 0) wan = gs[(via + 5)..].Trim();
                    else if (ifaces.Any(i => S(i, "name") == S(def, "gateway"))) wan = S(def, "gateway");   // pppoe-out1
                }
            }
        }

        var s = new ServiceSnapshot();
        double cpu = N(res, "cpu-load");
        double memTotal = N(res, "total-memory"), memFree = N(res, "free-memory");
        var model = S(res, "board-name");
        s.Subtitle = string.Join(" · ", new[] { ident, model, S(res, "version").Length > 0 ? "RouterOS " + S(res, "version") : "" }.Where(x => x.Length > 0));

        rates.TryGetValue(wan, out var w);
        if (wan.Length > 0)
        {
            s.Value = $"↓ {Bits(w.rx)}  ↑ {Bits(w.tx)}";
            s.Metric = w.rx * 8; s.Metric2 = w.tx * 8; s.MetricMax = 0;
            var wanIp = addrs.FirstOrDefault(a => S(a, "interface") == wan && S(a, "disabled") != "true");
            var wanIf = ifaces.FirstOrDefault(i => S(i, "name") == wan);
            var ipText = wanIp is null ? "" : " · " + S(wanIp, "address").Split('/')[0];
            s.Rows.Add(new TileRow($"Internet ({wan}{ipText})", wanIf is not null && !B(wanIf, "running") ? "DOWN" : $"↓ {Bits(w.rx)}   ↑ {Bits(w.tx)}", group: "Internet"));
            s.Rows.Add(new TileRow("Internet packets", $"↓ {w.rxp:0} pps   ↑ {w.txp:0} pps", group: "Internet"));
            if (wanIf is not null && !B(wanIf, "running")) s.Problem(ServiceStatus.Warning, $"Internet port {wan} has no link");
        }
        else s.Value = $"CPU {cpu:0}%";

        s.Percent = cpu;
        s.Rows.Add(new TileRow("CPU", $"{cpu:0}%", cpu, group: "System"));
        if (memTotal > 0) s.Rows.Add(new TileRow("Memory", $"{Format.Bytes(memTotal - memFree)} / {Format.Bytes(memTotal)}", 100 * (memTotal - memFree) / memTotal, group: "System"));
        var temp = health.FirstOrDefault(h => S(h, "name").Contains("temperature"));
        var tempVal = temp is not null ? S(temp, "value") : health.Select(h => S(h, "temperature")).FirstOrDefault(t => t.Length > 0) ?? "";
        if (tempVal.Length > 0) s.Rows.Add(new TileRow("Temperature", tempVal + " °C", group: "System"));
        var volt = health.FirstOrDefault(h => S(h, "name") == "voltage");
        var voltVal = volt is not null ? S(volt, "value") : health.Select(h => S(h, "voltage")).FirstOrDefault(v => v.Length > 0) ?? "";
        if (voltVal.Length > 0) s.Rows.Add(new TileRow("Voltage", voltVal + " V", group: "System"));
        if (S(res, "uptime").Length > 0) s.Rows.Add(new TileRow("Uptime", S(res, "uptime"), group: "System"));

        // LAN: total traffic through bridges (or all non-WAN ports if there's no bridge).
        var bridges = ifaces.Where(i => S(i, "type") == "bridge").Select(i => S(i, "name")).ToList();
        var lanNames = bridges.Count > 0 ? bridges : ether.Select(i => S(i, "name")).Where(n => n != wan).ToList();
        double lrx = lanNames.Sum(n => rates.GetValueOrDefault(n).rx), ltx = lanNames.Sum(n => rates.GetValueOrDefault(n).tx);
        s.Rows.Add(new TileRow("LAN traffic", $"↓ {Bits(lrx)}   ↑ {Bits(ltx)}", group: "LAN"));
        var bound = leases.Count(l => S(l, "status") == "bound");
        if (leases.Count > 0) s.Rows.Add(new TileRow("DHCP clients", $"{bound} online · {leases.Count} leases", group: "LAN"));

        // VLAN membership per port: from bridge VLAN filtering, else from bridge port PVID, plus VLAN interfaces on top of a port.
        var portVlans = new Dictionary<string, (string untagged, SortedSet<int> tagged, string bridge)>();
        foreach (var bp in bridgePorts.Where(b => S(b, "disabled") != "true"))
        {
            var pvid = S(bp, "pvid");
            portVlans[S(bp, "interface")] = (pvid is "" or "1" && !bridgeVlans.Any() ? "" : pvid, new SortedSet<int>(), S(bp, "bridge"));
        }
        foreach (var bv in bridgeVlans.Where(b => S(b, "disabled") != "true"))
        {
            var ids = ExpandIds(S(bv, "vlan-ids"));
            foreach (var p in Split(S(bv, "tagged")).Concat(Split(S(bv, "current-tagged"))).Distinct())
                if (portVlans.TryGetValue(p, out var pv)) foreach (var id in ids) pv.tagged.Add(id);
            foreach (var p in Split(S(bv, "untagged")).Concat(Split(S(bv, "current-untagged"))).Distinct())
                if (portVlans.TryGetValue(p, out var pv) && ids.Count == 1) portVlans[p] = (ids[0].ToString(), pv.tagged, pv.bridge);
        }
        foreach (var v in vlanIfs.Where(v => S(v, "disabled") != "true"))
        {
            var parent = S(v, "interface");
            if (int.TryParse(S(v, "vlan-id"), out var id))
            {
                if (!portVlans.TryGetValue(parent, out var pv)) portVlans[parent] = pv = ("", new SortedSet<int>(), "");
                pv.tagged.Add(id);
            }
        }

        // One row per physical port.
        if (ether.Count > 0) s.Rows.Add(new TileRow("Ports up", $"{ether.Count(i => B(i, "running"))} of {ether.Count}", group: "Ports"));
        foreach (var i in ether.OrderBy(i => PortOrder(S(i, "name"))))
        {
            var name = S(i, "name");
            var running = B(i, "running");
            var disabled = B(i, "disabled");
            var parts = new List<string>();
            if (disabled) parts.Add("disabled");
            else if (!running) parts.Add("no link");
            else
            {
                var rate = _links.TryGetValue(name, out var l) ? S(l, "rate") : "";
                if (rate.Length > 0) parts.Add(rate.Replace("Gbps", " Gbit").Replace("Mbps", " Mbit") + (S(l!, "full-duplex") == "false" ? " half" : ""));
                var r = rates.GetValueOrDefault(name);
                parts.Add($"↓{Bits(r.rx)} ↑{Bits(r.tx)}");
            }
            var label = name == wan ? $"{name} (WAN)" : name;
            var comment = S(i, "comment");
            if (comment.Length > 0) label += " " + comment;
            if (portVlans.TryGetValue(name, out var pv))
            {
                var v = new List<string>();
                if (pv.untagged.Length > 0) v.Add("VLAN " + pv.untagged);
                if (pv.tagged.Count > 0) v.Add("tagged " + string.Join(",", pv.tagged.Where(t => t.ToString() != pv.untagged)));
                if (v.Count == 0 && pv.bridge.Length > 0) v.Add(pv.bridge);
                parts.Insert(0, string.Join(" · ", v.Where(x => x != "tagged ")));
            }
            s.Rows.Add(new TileRow(label, string.Join(" · ", parts.Where(p => p.Length > 0)), group: "Ports"));
        }

        // VLAN overview: id → name and member ports.
        var vlanMembers = new SortedDictionary<int, (SortedSet<string> untagged, SortedSet<string> tagged)>();
        var natural = Comparer<string>.Create((a, b) => PortOrder(a).CompareTo(PortOrder(b)));
        (SortedSet<string> untagged, SortedSet<string> tagged) Get(int id) => vlanMembers.TryGetValue(id, out var m) ? m : vlanMembers[id] = (new SortedSet<string>(natural), new SortedSet<string>(natural));
        foreach (var (port, pv) in portVlans)
        {
            if (int.TryParse(pv.untagged, out var u) && ifaces.Any(i => S(i, "name") == port && S(i, "type") == "ether")) Get(u).untagged.Add(port);
            if (bridges.Contains(port)) continue;   // the bridge itself is the router's own CPU port
            foreach (var t in pv.tagged) if (t.ToString() != pv.untagged) Get(t).tagged.Add(port);
        }
        foreach (var (id, m) in vlanMembers)
        {
            var vif = vlanIfs.FirstOrDefault(v => S(v, "vlan-id") == id.ToString());
            var vname = vif is not null ? S(vif, "name") : "";
            var members = new List<string>();
            if (m.untagged.Count > 0) members.Add(string.Join(", ", m.untagged));
            if (m.tagged.Count > 0) members.Add("tagged: " + string.Join(", ", m.tagged));
            var traffic = vname.Length > 0 && rates.TryGetValue(vname, out var vr) ? $" · ↓{Bits(vr.rx)} ↑{Bits(vr.tx)}" : "";
            s.Rows.Add(new TileRow($"VLAN {id}{(vname.Length > 0 ? " " + vname : "")}", string.Join(" · ", members) + traffic, group: "VLANs"));
        }

        if (cpu >= 90) s.Problem(ServiceStatus.Warning, $"Router CPU at {cpu:0}%");
        if (memTotal > 0 && memFree / memTotal < 0.05) s.Problem(ServiceStatus.Warning, "Router memory almost full");
        if (double.TryParse(tempVal, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var tc) && tc >= 70)
            s.Problem(ServiceStatus.Warning, $"Router temperature {tc:0} °C");
        if (wan.Length == 0) s.Problem(ServiceStatus.Warning, "No default route: couldn't find the internet port (set it under Edit › WAN interface)");
        return s;
    }

    private static IEnumerable<string> Split(string v) => v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static List<int> ExpandIds(string v)
    {
        var list = new List<int>();
        foreach (var part in Split(v))
        {
            var dash = part.IndexOf('-');
            if (dash > 0 && int.TryParse(part[..dash], out var a) && int.TryParse(part[(dash + 1)..], out var b) && b - a < 4096)
                for (int i = a; i <= b; i++) list.Add(i);
            else if (int.TryParse(part, out var one)) list.Add(one);
        }
        return list;
    }

    private static (string, int) PortOrder(string name)
    {
        var digits = new string(name.Reverse().TakeWhile(char.IsDigit).Reverse().ToArray());
        return (name[..^digits.Length], int.TryParse(digits, out var n) ? n : 0);
    }

    /// <summary>Bytes per second as bits, the way routers and ISPs quote speeds.</summary>
    internal static string Bits(double bytesPerSecond)
    {
        var b = bytesPerSecond * 8;
        return b switch
        {
            >= 1e9 => $"{b / 1e9:0.##} Gbit/s",
            >= 1e6 => $"{b / 1e6:0.#} Mbit/s",
            >= 1e3 => $"{b / 1e3:0} kbit/s",
            _ => $"{b:0} bit/s",
        };
    }

    public void Dispose() { _ros?.Dispose(); _ros = null; }
}
