using System.Text.Json;

namespace ProxmoxDesk.Api;

/// <summary>Guest lifecycle (create, clone, migrate, backup, restore, hardware), terminal, firewall, HA, replication and Ceph.</summary>
public sealed partial class ProxmoxClient
{
    // ---------------------------------------------------------------- generic helpers

    /// <summary>Raw GET returning the "data" element.</summary>
    public Task<JsonElement> GetJsonAsync(string path, IDictionary<string, string>? query = null, CancellationToken ct = default)
        => SendAsync(HttpMethod.Get, path, query, ct);

    /// <summary>POST; returns the task UPID when the call starts a task, else null.</summary>
    public Task<string?> PostAsync(string path, IDictionary<string, string>? form = null, CancellationToken ct = default)
        => PostForUpidAsync(path, form, ct);

    public async Task<string?> PutAsync(string path, IDictionary<string, string> form, CancellationToken ct = default)
    {
        var data = await SendAsync(HttpMethod.Put, path, form, ct);
        return data.ValueKind == JsonValueKind.String ? data.GetString() : null;
    }

    public async Task<string?> DeleteAsync(string path, IDictionary<string, string>? query = null, CancellationToken ct = default)
    {
        var data = await SendAsync(HttpMethod.Delete, path, query, ct);
        return data.ValueKind == JsonValueKind.String ? data.GetString() : null;
    }

    private static List<T> ListOf<T>(JsonElement data) =>
        data.ValueKind == JsonValueKind.Array ? data.Deserialize<List<T>>(Json) ?? new() : new();

    // ---------------------------------------------------------------- lookups for the forms

    public async Task<int> GetNextIdAsync(CancellationToken ct = default)
    {
        var d = await SendAsync(HttpMethod.Get, "cluster/nextid", null, ct);
        return int.TryParse(d.ToString(), out var id) ? id : 100;
    }

    /// <summary>Storages on a node that are enabled and hold the given content (images, rootdir, iso, vztmpl, backup).</summary>
    public async Task<List<NodeStorage>> GetNodeStoragesAsync(string node, string? content = null, CancellationToken ct = default)
    {
        var q = new Dictionary<string, string> { ["enabled"] = "1" };
        if (content is not null) q["content"] = content;
        return ListOf<NodeStorage>(await SendAsync(HttpMethod.Get, $"nodes/{node}/storage", q, ct));
    }

    public async Task<List<StorageItem>> GetStorageContentAsync(string node, string storage, string content, int? vmid = null, CancellationToken ct = default)
    {
        var q = new Dictionary<string, string> { ["content"] = content };
        if (vmid is not null) q["vmid"] = vmid.Value.ToString();
        return ListOf<StorageItem>(await SendAsync(HttpMethod.Get, $"nodes/{node}/storage/{storage}/content", q, ct));
    }

    public async Task<List<string>> GetBridgesAsync(string node, CancellationToken ct = default)
    {
        try
        {
            var d = await SendAsync(HttpMethod.Get, $"nodes/{node}/network", new Dictionary<string, string> { ["type"] = "any_bridge" }, ct);
            var list = new List<string>();
            if (d.ValueKind == JsonValueKind.Array)
                foreach (var e in d.EnumerateArray())
                    if (e.TryGetProperty("iface", out var i) && i.GetString() is { } s) list.Add(s);
            list.Sort(StringComparer.OrdinalIgnoreCase);
            return list.Count > 0 ? list : new List<string> { "vmbr0" };
        }
        catch { return new List<string> { "vmbr0" }; }
    }

    /// <summary>Backups on every backup storage of a node, newest first. vmid filters to one guest.</summary>
    public async Task<List<StorageItem>> GetBackupsAsync(string node, int? vmid = null, CancellationToken ct = default)
    {
        var all = new List<StorageItem>();
        foreach (var s in await GetNodeStoragesAsync(node, "backup", ct))
        {
            try
            {
                foreach (var b in await GetStorageContentAsync(node, s.Storage, "backup", vmid, ct))
                {
                    b.Storage = s.Storage;
                    if (vmid is null || b.VmId == vmid) all.Add(b);
                }
            }
            catch { /* storage offline */ }
        }
        // shared storages show up once per node: de-duplicate by volume id
        return all.GroupBy(b => b.VolId).Select(g => g.First()).OrderByDescending(b => b.CTime).ToList();
    }

    // ---------------------------------------------------------------- lifecycle

    public Task<string?> CreateGuestAsync(string node, string type, IDictionary<string, string> form, CancellationToken ct = default)
        => PostForUpidAsync($"nodes/{node}/{type}", form, ct);

    public Task<string?> CloneAsync(string node, string type, int vmid, IDictionary<string, string> form, CancellationToken ct = default)
        => PostForUpidAsync($"nodes/{node}/{type}/{vmid}/clone", form, ct);

    public Task<string?> MigrateAsync(string node, string type, int vmid, IDictionary<string, string> form, CancellationToken ct = default)
        => PostForUpidAsync($"nodes/{node}/{type}/{vmid}/migrate", form, ct);

    public Task<string?> BackupAsync(string node, IDictionary<string, string> form, CancellationToken ct = default)
        => PostForUpidAsync($"nodes/{node}/vzdump", form, ct);

    public Task<string?> DeleteVolumeAsync(string node, string storage, string volid, CancellationToken ct = default)
        => DeleteAsync($"nodes/{node}/storage/{storage}/content/{Uri.EscapeDataString(volid)}", null, ct);

    /// <summary>Changes guest settings (PUT config). delete = comma-separated keys to remove.</summary>
    public Task<string?> SetGuestConfigAsync(string node, string type, int vmid, IDictionary<string, string> form, CancellationToken ct = default)
        => PutAsync($"nodes/{node}/{type}/{vmid}/config", form, ct);

    /// <summary>Grows a disk, e.g. disk=scsi0 size=+10G.</summary>
    public Task<string?> ResizeDiskAsync(string node, string type, int vmid, string disk, string size, CancellationToken ct = default)
        => PutAsync($"nodes/{node}/{type}/{vmid}/resize", new Dictionary<string, string> { ["disk"] = disk, ["size"] = size }, ct);

    /// <summary>Raw guest config (key → value), digest included.</summary>
    public async Task<Dictionary<string, string>> GetGuestConfigMapAsync(string node, string type, int vmid, CancellationToken ct = default)
    {
        var d = await SendAsync(HttpMethod.Get, $"nodes/{node}/{type}/{vmid}/config", null, ct);
        var map = new Dictionary<string, string>();
        if (d.ValueKind == JsonValueKind.Object)
            foreach (var p in d.EnumerateObject()) map[p.Name] = Uri.UnescapeDataString(p.Value.ToString());
        return map;
    }

    // ---------------------------------------------------------------- terminal (xterm.js protocol)

    /// <summary>Starts a text terminal: nodes/{node} (shell) or nodes/{node}/lxc/{vmid}. Connect with <see cref="OpenVncWebSocketAsync"/>.</summary>
    public Task<VncProxyInfo> CreateTermProxyAsync(string basePath, CancellationToken ct = default)
        => PostAndDeserializeAsync<VncProxyInfo>(basePath + "/termproxy", new Dictionary<string, string>(), ct);

    // ---------------------------------------------------------------- firewall

    /// <summary>scope: "cluster", "nodes/pve1" or "nodes/pve1/qemu/100".</summary>
    public async Task<List<FirewallRule>> GetFirewallRulesAsync(string scope, CancellationToken ct = default)
        => ListOf<FirewallRule>(await SendAsync(HttpMethod.Get, $"{scope}/firewall/rules", null, ct)).OrderBy(r => r.Pos).ToList();

    public async Task<Dictionary<string, string>> GetFirewallOptionsAsync(string scope, CancellationToken ct = default)
    {
        var d = await SendAsync(HttpMethod.Get, $"{scope}/firewall/options", null, ct);
        var map = new Dictionary<string, string>();
        if (d.ValueKind == JsonValueKind.Object)
            foreach (var p in d.EnumerateObject()) map[p.Name] = p.Value.ToString();
        return map;
    }

    public Task<string?> SetFirewallOptionsAsync(string scope, IDictionary<string, string> form, CancellationToken ct = default)
        => PutAsync($"{scope}/firewall/options", form, ct);

    public Task<string?> AddFirewallRuleAsync(string scope, IDictionary<string, string> form, CancellationToken ct = default)
        => PostForUpidAsync($"{scope}/firewall/rules", form, ct);

    public Task<string?> UpdateFirewallRuleAsync(string scope, int pos, IDictionary<string, string> form, CancellationToken ct = default)
        => PutAsync($"{scope}/firewall/rules/{pos}", form, ct);

    public Task<string?> DeleteFirewallRuleAsync(string scope, int pos, CancellationToken ct = default)
        => DeleteAsync($"{scope}/firewall/rules/{pos}", null, ct);

    public async Task<List<string>> GetFirewallGroupsAsync(CancellationToken ct = default)
    {
        try
        {
            var d = await SendAsync(HttpMethod.Get, "cluster/firewall/groups", null, ct);
            var list = new List<string>();
            if (d.ValueKind == JsonValueKind.Array)
                foreach (var e in d.EnumerateArray())
                    if (e.TryGetProperty("group", out var g) && g.GetString() is { } s) list.Add(s);
            return list;
        }
        catch { return new(); }
    }

    // ---------------------------------------------------------------- HA

    public async Task<List<HaResource>> GetHaResourcesAsync(CancellationToken ct = default)
        => ListOf<HaResource>(await SendAsync(HttpMethod.Get, "cluster/ha/resources", null, ct));

    public async Task<List<HaStatusEntry>> GetHaStatusAsync(CancellationToken ct = default)
        => ListOf<HaStatusEntry>(await SendAsync(HttpMethod.Get, "cluster/ha/status/current", null, ct));

    public async Task<List<string>> GetHaGroupsAsync(CancellationToken ct = default)
    {
        try
        {
            var d = await SendAsync(HttpMethod.Get, "cluster/ha/groups", null, ct);
            var list = new List<string>();
            if (d.ValueKind == JsonValueKind.Array)
                foreach (var e in d.EnumerateArray())
                    if (e.TryGetProperty("group", out var g) && g.GetString() is { } s) list.Add(s);
            return list;
        }
        catch { return new(); }
    }

    // ---------------------------------------------------------------- replication

    public async Task<List<ReplicationJob>> GetReplicationJobsAsync(CancellationToken ct = default)
        => ListOf<ReplicationJob>(await SendAsync(HttpMethod.Get, "cluster/replication", null, ct));

    public async Task<List<ReplicationStatus>> GetReplicationStatusAsync(string node, CancellationToken ct = default)
        => ListOf<ReplicationStatus>(await SendAsync(HttpMethod.Get, $"nodes/{node}/replication", null, ct));

    public async Task<List<string>> GetReplicationLogAsync(string node, string id, CancellationToken ct = default)
    {
        var d = await SendAsync(HttpMethod.Get, $"nodes/{node}/replication/{id}/log", null, ct);
        return ListOf<TaskLogLine>(d).Select(l => l.T).ToList();
    }

    // ---------------------------------------------------------------- Ceph

    public Task<JsonElement> GetCephStatusAsync(CancellationToken ct = default)
        => SendAsync(HttpMethod.Get, "cluster/ceph/status", null, ct);

    public Task<JsonElement> GetCephOsdTreeAsync(string node, CancellationToken ct = default)
        => SendAsync(HttpMethod.Get, $"nodes/{node}/ceph/osd", null, ct);

    public async Task<List<CephPool>> GetCephPoolsAsync(string node, CancellationToken ct = default)
        => ListOf<CephPool>(await SendAsync(HttpMethod.Get, $"nodes/{node}/ceph/pool", null, ct));

    public async Task<List<CephMon>> GetCephMonsAsync(string node, CancellationToken ct = default)
        => ListOf<CephMon>(await SendAsync(HttpMethod.Get, $"nodes/{node}/ceph/mon", null, ct));

    public async Task<Dictionary<string, bool>> GetCephFlagsAsync(CancellationToken ct = default)
    {
        var d = await SendAsync(HttpMethod.Get, "cluster/ceph/flags", null, ct);
        var map = new Dictionary<string, bool>();
        if (d.ValueKind == JsonValueKind.Array)
            foreach (var e in d.EnumerateArray())
                if (e.TryGetProperty("name", out var n) && n.GetString() is { } s)
                    map[s] = e.TryGetProperty("value", out var v) && (v.ValueKind == JsonValueKind.True || v.ToString() == "1");
        return map;
    }

    // ---------------------------------------------------------------- statistics and hardware

    /// <summary>RRD history: path is "nodes/pve1" or "nodes/pve1/qemu/100"; timeframe hour|day|week|month|year.
    /// Each point is a map of numbers (cpu, mem, netin, netout, diskread, diskwrite, iowait, loadavg …).</summary>
    public async Task<List<Dictionary<string, double>>> GetRrdDataAsync(string path, string timeframe = "hour", CancellationToken ct = default)
    {
        var d = await SendAsync(HttpMethod.Get, $"{path}/rrddata", new Dictionary<string, string> { ["timeframe"] = timeframe, ["cf"] = "AVERAGE" }, ct);
        var list = new List<Dictionary<string, double>>();
        if (d.ValueKind != JsonValueKind.Array) return list;
        foreach (var e in d.EnumerateArray())
        {
            var m = new Dictionary<string, double>();
            foreach (var p in e.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.Number) m[p.Name] = p.Value.GetDouble();
                else if (p.Value.ValueKind == JsonValueKind.String && double.TryParse(p.Value.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v)) m[p.Name] = v;
            list.Add(m);
        }
        return list.OrderBy(m => m.GetValueOrDefault("time")).ToList();
    }

    public async Task<List<NodeDisk>> GetNodeDisksAsync(string node, CancellationToken ct = default)
        => ListOf<NodeDisk>(await SendAsync(HttpMethod.Get, $"nodes/{node}/disks/list", new Dictionary<string, string> { ["include-partitions"] = "0" }, ct));

    /// <summary>SMART data for one disk: (health, temperature °C, power-on hours, extra lines).</summary>
    public async Task<(string? Health, double? Temp, long? Hours)> GetDiskSmartAsync(string node, string devpath, CancellationToken ct = default)
    {
        var d = await SendAsync(HttpMethod.Get, $"nodes/{node}/disks/smart", new Dictionary<string, string> { ["disk"] = devpath, ["healthonly"] = "0" }, ct);
        string? health = d.TryGetProperty("health", out var h) ? h.GetString() : null;
        double? temp = null; long? hours = null;
        if (d.TryGetProperty("attributes", out var attrs) && attrs.ValueKind == JsonValueKind.Array)
            foreach (var a in attrs.EnumerateArray())
            {
                var name = a.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                var raw = a.TryGetProperty("raw", out var r) ? r.ToString() : "";
                var first = System.Text.RegularExpressions.Regex.Match(raw, @"^\s*(\d+)");
                if (!first.Success) continue;
                var val = double.Parse(first.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                if (temp is null && name is "Temperature_Celsius" or "Airflow_Temperature_Cel" or "Temperature_Internal" or "Drive_Temperature") temp = val;
                if (hours is null && name is "Power_On_Hours") hours = (long)val;
            }
        if (d.TryGetProperty("text", out var text) && text.GetString() is { } t)
        {
            // NVMe and SAS drives report plain text
            var m = System.Text.RegularExpressions.Regex.Match(t, @"(?m)^(?:Temperature|Current Drive Temperature):\s+(\d+)\s*C");
            if (temp is null && m.Success) temp = double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            var ph = System.Text.RegularExpressions.Regex.Match(t, @"(?m)^Power On Hours:\s+([\d,\.]+)");
            if (hours is null && ph.Success && long.TryParse(ph.Groups[1].Value.Replace(",", "").Replace(".", ""), out var hh)) hours = hh;
        }
        return (health, temp, hours);
    }

    public async Task<List<PciDevice>> GetPciDevicesAsync(string node, CancellationToken ct = default)
        => ListOf<PciDevice>(await SendAsync(HttpMethod.Get, $"nodes/{node}/hardware/pci", new Dictionary<string, string> { ["pci-class-blacklist"] = "05;06;08;0b;0c05;11" }, ct));

    /// <summary>Calls a QEMU guest agent command (get-osinfo, get-fsinfo …) and returns its "result".</summary>
    public async Task<JsonElement?> GetAgentAsync(string node, int vmid, string command, CancellationToken ct = default)
    {
        var d = await SendAsync(HttpMethod.Get, $"nodes/{node}/qemu/{vmid}/agent/{command}", null, ct);
        return d.TryGetProperty("result", out var r) ? r : null;
    }
}
