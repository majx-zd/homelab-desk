using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using ProxmoxDesk.Services;

namespace ProxmoxDesk.Api;

public sealed class ProxmoxApiException : Exception
{
    public ProxmoxApiException(string message, HttpStatusCode? status = null) : base(message) => Status = status;
    public HttpStatusCode? Status { get; }
}

/// <summary>Thrown when the server certificate is not trusted; carries the fingerprint so the user can choose to trust it.</summary>
public sealed class UntrustedCertificateException : Exception
{
    public UntrustedCertificateException(string fingerprint, string subject)
        : base($"The server certificate is not trusted.\nSubject: {subject}\nSHA-256: {fingerprint}")
    {
        Fingerprint = fingerprint;
        Subject = subject;
    }
    public string Fingerprint { get; }
    public string Subject { get; }
}

/// <summary>
/// Thin client for the Proxmox VE REST API (https://pve.proxmox.com/pve-docs/api-viewer/).
/// Supports ticket (user/password) and API token authentication, and pinning self-signed certificates by SHA-256 fingerprint.
/// </summary>
public sealed partial class ProxmoxClient : IDisposable
{
    private static readonly JsonSerializerOptions Json = new()
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        PropertyNameCaseInsensitive = true,
    };

    private readonly HttpClient _http;
    private readonly ConnectionProfile _profile;
    private string? _ticket;
    private string? _csrf;
    private string? _tokenHeader;
    private X509Certificate2? _lastRejected;

    public ProxmoxClient(ConnectionProfile profile)
    {
        _profile = profile;
        var handler = new HttpClientHandler
        {
            UseCookies = false,
            ServerCertificateCustomValidationCallback = (_, cert, _, errors) => ValidateCertificate(cert, errors),
        };
        _http = new HttpClient(handler)
        {
            BaseAddress = new Uri($"https://{profile.Host}:{profile.Port}/api2/json/"),
            Timeout = TimeSpan.FromSeconds(30),
        };
    }

    public string Host => _profile.Host;
    public int Port => _profile.Port;
    public string UserDisplay => _profile.AuthMode == AuthMode.ApiToken ? _profile.TokenId : $"{_profile.Username}@{_profile.Realm}";

    private bool ValidateCertificate(X509Certificate? cert, SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None) return true;
        if (cert is null) return false;
        if (_profile.AcceptAnyCertificate) return true;
        var fp = Fingerprint(cert);
        if (!string.IsNullOrEmpty(_profile.TrustedFingerprint) &&
            string.Equals(fp, _profile.TrustedFingerprint, StringComparison.OrdinalIgnoreCase))
            return true;
        _lastRejected = new X509Certificate2(cert);
        return false;
    }

    public static string Fingerprint(X509Certificate cert)
    {
        var hash = SHA256.HashData(cert.GetRawCertData());
        return string.Join(":", hash.Select(b => b.ToString("X2")));
    }

    // ---------------------------------------------------------------- auth

    public async Task LoginAsync(string secret, string? otp = null, CancellationToken ct = default)
    {
        if (_profile.AuthMode == AuthMode.ApiToken)
        {
            // PVEAPIToken=USER@REALM!TOKENID=UUID
            _tokenHeader = $"PVEAPIToken={_profile.TokenId}={secret}";
            await GetVersionAsync(ct); // validates the token
            return;
        }

        var form = new Dictionary<string, string>
        {
            ["username"] = $"{_profile.Username}@{_profile.Realm}",
            ["password"] = secret,
        };
        var data = await SendAsync(HttpMethod.Post, "access/ticket", form, ct);
        if (data.TryGetProperty("NeedTFA", out var tfa) && tfa.ValueKind != JsonValueKind.Null && tfa.ToString() is "1" or "true")
        {
            if (string.IsNullOrWhiteSpace(otp))
                throw new ProxmoxApiException("This account requires two-factor authentication. Enter the one-time code (TOTP) and connect again.");
            // PVE 7.2+ TFA flow: answer the challenge with the partial ticket.
            data = await SendAsync(HttpMethod.Post, "access/ticket", new Dictionary<string, string>
            {
                ["username"] = $"{_profile.Username}@{_profile.Realm}",
                ["tfa-challenge"] = data.GetProperty("ticket").GetString() ?? "",
                ["password"] = "totp:" + otp.Trim(),
            }, ct);
        }
        _ticket = data.GetProperty("ticket").GetString();
        _csrf = data.GetProperty("CSRFPreventionToken").GetString();
    }

    private void ApplyAuth(HttpRequestMessage req)
    {
        if (_tokenHeader is not null)
            req.Headers.TryAddWithoutValidation("Authorization", _tokenHeader);
        else if (_ticket is not null)
        {
            req.Headers.TryAddWithoutValidation("Cookie", $"PVEAuthCookie={Uri.EscapeDataString(_ticket)}");
            if (req.Method != HttpMethod.Get && _csrf is not null)
                req.Headers.TryAddWithoutValidation("CSRFPreventionToken", _csrf);
        }
    }

    // ---------------------------------------------------------------- transport

    private async Task<JsonElement> SendAsync(HttpMethod method, string path, IDictionary<string, string>? form, CancellationToken ct)
    {
        var url = path.TrimStart('/');
        if (method == HttpMethod.Get || method == HttpMethod.Delete)
        {
            if (form is { Count: > 0 })
                url += "?" + string.Join("&", form.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
            form = null;
        }

        using var req = new HttpRequestMessage(method, url);
        if (form is not null) req.Content = new FormUrlEncodedContent(form);
        ApplyAuth(req);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(req, ct);
        }
        catch (HttpRequestException ex) when (_lastRejected is not null)
        {
            var c = _lastRejected;
            _lastRejected = null;
            throw new UntrustedCertificateException(Fingerprint(c), c.Subject) { Source = ex.Source };
        }

        using (resp)
        {
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                var reason = resp.ReasonPhrase ?? resp.StatusCode.ToString();
                // Proxmox puts parameter errors in {"errors": {...}}
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("errors", out var errs) && errs.ValueKind == JsonValueKind.Object)
                        reason += ": " + string.Join("; ", errs.EnumerateObject().Select(p => $"{p.Name}: {p.Value}"));
                    else if (doc.RootElement.TryGetProperty("message", out var msg))
                        reason += ": " + msg.GetString();
                }
                catch (JsonException) { /* not json */ }
                throw new ProxmoxApiException($"{method} {path} failed ({(int)resp.StatusCode}) {reason}", resp.StatusCode);
            }

            using var json = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
            return json.RootElement.TryGetProperty("data", out var data) ? data.Clone() : default;
        }
    }

    private async Task<T> GetAsync<T>(string path, IDictionary<string, string>? query = null, CancellationToken ct = default)
    {
        var data = await SendAsync(HttpMethod.Get, path, query, ct);
        return data.ValueKind == JsonValueKind.Undefined || data.ValueKind == JsonValueKind.Null
            ? default!
            : data.Deserialize<T>(Json)!;
    }

    private async Task<string?> PostForUpidAsync(string path, IDictionary<string, string>? form = null, CancellationToken ct = default)
    {
        var data = await SendAsync(HttpMethod.Post, path, form ?? new Dictionary<string, string>(), ct);
        return data.ValueKind == JsonValueKind.String ? data.GetString() : null;
    }

    // ---------------------------------------------------------------- endpoints

    public async Task<string> GetVersionAsync(CancellationToken ct = default)
    {
        var data = await SendAsync(HttpMethod.Get, "version", null, ct);
        return data.TryGetProperty("version", out var v) ? v.GetString() ?? "" : "";
    }

    /// <summary>A node's IP from cluster/status (null on a single node without that info).</summary>
    public async Task<string?> GetNodeIpAsync(string node, CancellationToken ct = default)
    {
        try
        {
            var data = await SendAsync(HttpMethod.Get, "cluster/status", null, ct);
            if (data.ValueKind == JsonValueKind.Array)
                foreach (var e in data.EnumerateArray())
                    if (e.TryGetProperty("type", out var t) && t.GetString() == "node" &&
                        e.TryGetProperty("name", out var n) && n.GetString() == node &&
                        e.TryGetProperty("ip", out var ip) && ip.GetString() is { Length: > 0 } s)
                        return s;
        }
        catch { }
        return null;
    }

    /// <summary>
    /// A guest's IPv4 address: for containers from /interfaces (or the static ip= in the config),
    /// for VMs from the QEMU guest agent. Null if it can't be found.
    /// </summary>
    public async Task<string?> GetGuestIpAsync(string node, string type, int vmid, CancellationToken ct = default)
    {
        static bool Usable(string? a) => a is { Length: > 0 } && a.Contains('.') && !a.StartsWith("127.") && !a.StartsWith("169.254.");
        try
        {
            if (type == "lxc")
            {
                var data = await SendAsync(HttpMethod.Get, $"nodes/{node}/lxc/{vmid}/interfaces", null, ct);
                if (data.ValueKind == JsonValueKind.Array)
                    foreach (var i in data.EnumerateArray())
                        if (i.TryGetProperty("inet", out var inet) && inet.GetString()?.Split('/')[0] is { } a && Usable(a))
                            return a;
            }
            else
            {
                var data = await SendAsync(HttpMethod.Get, $"nodes/{node}/qemu/{vmid}/agent/network-get-interfaces", null, ct);
                if (data.TryGetProperty("result", out var res) && res.ValueKind == JsonValueKind.Array)
                    foreach (var i in res.EnumerateArray())
                        if (i.TryGetProperty("ip-addresses", out var addrs) && addrs.ValueKind == JsonValueKind.Array)
                            foreach (var a in addrs.EnumerateArray())
                                if (a.TryGetProperty("ip-address", out var ip) && Usable(ip.GetString()))
                                    return ip.GetString();
            }
        }
        catch { }
        if (type == "lxc")
        {
            try
            {
                foreach (var kv in await GetGuestConfigAsync(node, type, vmid, ct))
                    if (kv.Key.StartsWith("net"))
                        foreach (var part in kv.Value.Split(','))
                            if (part.StartsWith("ip=") && part[3..].Split('/')[0] is { } a && Usable(a)) return a;
            }
            catch { }
        }
        return null;
    }

    public Task<List<ClusterResource>> GetResourcesAsync(CancellationToken ct = default)
        => GetAsync<List<ClusterResource>>("cluster/resources", null, ct);

    public Task<List<PveTask>> GetClusterTasksAsync(CancellationToken ct = default)
        => GetAsync<List<PveTask>>("cluster/tasks", null, ct);

    public Task<NodeStatus> GetNodeStatusAsync(string node, CancellationToken ct = default)
        => GetAsync<NodeStatus>($"nodes/{node}/status", null, ct);

    public async Task<List<string>> GetTaskLogAsync(string node, string upid, CancellationToken ct = default)
    {
        var lines = await GetAsync<List<TaskLogLine>>($"nodes/{node}/tasks/{Uri.EscapeDataString(upid)}/log",
            new Dictionary<string, string> { ["limit"] = "1000" }, ct);
        return lines?.Select(l => l.T).ToList() ?? new List<string>();
    }

    /// <summary>type = "qemu" or "lxc"; action = start|stop|shutdown|reboot|suspend|resume|reset.</summary>
    public Task<string?> GuestActionAsync(string node, string type, int vmid, string action, CancellationToken ct = default)
        => PostForUpidAsync($"nodes/{node}/{type}/{vmid}/status/{action}", null, ct);

    /// <summary>action = reboot|shutdown.</summary>
    public Task<string?> NodeActionAsync(string node, string action, CancellationToken ct = default)
        => PostForUpidAsync($"nodes/{node}/status", new Dictionary<string, string> { ["command"] = action }, ct);

    public async Task<List<KeyValueEntry>> GetGuestConfigAsync(string node, string type, int vmid, CancellationToken ct = default)
    {
        var data = await SendAsync(HttpMethod.Get, $"nodes/{node}/{type}/{vmid}/config", null, ct);
        var list = new List<KeyValueEntry>();
        if (data.ValueKind == JsonValueKind.Object)
            foreach (var p in data.EnumerateObject().OrderBy(p => SortKey(p.Name)))
                if (p.Name != "digest")
                    list.Add(new KeyValueEntry(p.Name, Uri.UnescapeDataString(p.Value.ToString())));
        return list;

        static string SortKey(string k) => k switch
        {
            "name" or "hostname" => "0",
            "cores" or "sockets" or "cpu" or "memory" or "balloon" or "swap" => "1" + k,
            _ => "2" + k,
        };
    }

    public Task<List<Snapshot>> GetSnapshotsAsync(string node, string type, int vmid, CancellationToken ct = default)
        => GetAsync<List<Snapshot>>($"nodes/{node}/{type}/{vmid}/snapshot", null, ct);

    public Task<string?> CreateSnapshotAsync(string node, string type, int vmid, string name, string? description, bool includeRam, CancellationToken ct = default)
    {
        var form = new Dictionary<string, string> { ["snapname"] = name };
        if (!string.IsNullOrWhiteSpace(description)) form["description"] = description;
        if (includeRam && type == "qemu") form["vmstate"] = "1";
        return PostForUpidAsync($"nodes/{node}/{type}/{vmid}/snapshot", form, ct);
    }

    public Task<string?> RollbackSnapshotAsync(string node, string type, int vmid, string name, CancellationToken ct = default)
        => PostForUpidAsync($"nodes/{node}/{type}/{vmid}/snapshot/{Uri.EscapeDataString(name)}/rollback", null, ct);

    public async Task<string?> DeleteSnapshotAsync(string node, string type, int vmid, string name, CancellationToken ct = default)
    {
        var data = await SendAsync(HttpMethod.Delete, $"nodes/{node}/{type}/{vmid}/snapshot/{Uri.EscapeDataString(name)}", null, ct);
        return data.ValueKind == JsonValueKind.String ? data.GetString() : null;
    }

    // ---------------------------------------------------------------- console

    /// <summary>API base path of a guest, e.g. nodes/pve1/qemu/100.</summary>
    public static string GuestPath(string node, string type, int vmid) => $"nodes/{node}/{type}/{vmid}";

    /// <summary>Starts a VNC proxy for a guest console. Connect with <see cref="OpenVncWebSocketAsync"/> using the same base path.</summary>
    public Task<VncProxyInfo> CreateVncProxyAsync(string node, string type, int vmid, CancellationToken ct = default)
        => PostAndDeserializeAsync<VncProxyInfo>(GuestPath(node, type, vmid) + "/vncproxy",
            new Dictionary<string, string> { ["websocket"] = "1" }, ct);

    /// <summary>Starts a root shell on the node (same as the Shell button in the Proxmox web UI). Base path: nodes/{node}.</summary>
    public Task<VncProxyInfo> CreateNodeShellAsync(string node, CancellationToken ct = default)
        => PostAndDeserializeAsync<VncProxyInfo>($"nodes/{node}/vncshell",
            new Dictionary<string, string> { ["websocket"] = "1" }, ct);

    private async Task<T> PostAndDeserializeAsync<T>(string path, IDictionary<string, string> form, CancellationToken ct)
    {
        var data = await SendAsync(HttpMethod.Post, path, form, ct);
        return data.Deserialize<T>(Json)!;
    }

    /// <summary>Opens the vncwebsocket for a guest. The returned socket carries raw RFB traffic.</summary>
    public async Task<ClientWebSocket> OpenVncWebSocketAsync(string basePath, VncProxyInfo proxy, CancellationToken ct = default)
    {
        var ws = new ClientWebSocket();
        ws.Options.AddSubProtocol("binary");
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        ws.Options.RemoteCertificateValidationCallback = (_, cert, _, errors) => ValidateCertificate(cert, errors);
        if (_tokenHeader is not null)
            ws.Options.SetRequestHeader("Authorization", _tokenHeader);
        else if (_ticket is not null)
        {
            ws.Options.Cookies = new CookieContainer();
            ws.Options.Cookies.Add(new Cookie("PVEAuthCookie", Uri.EscapeDataString(_ticket), "/", _profile.Host));
        }

        var uri = new Uri($"wss://{_profile.Host}:{_profile.Port}/api2/json/{basePath}/vncwebsocket" +
                          $"?port={proxy.Port}&vncticket={Uri.EscapeDataString(proxy.Ticket)}");
        await ws.ConnectAsync(uri, ct);
        return ws;
    }

    public void Dispose() => _http.Dispose();
}
