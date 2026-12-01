using System.Collections.ObjectModel;
using System.Text.Json;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProxmoxDesk.Api;

namespace ProxmoxDesk.ViewModels;

/// <summary>Firewall (any scope), HA, replication and Ceph views of the Proxmox tab.</summary>
public sealed partial class ClusterViewModel : ObservableObject
{
    private readonly ProxmoxClient _api;
    private readonly IDialogs _dialogs;
    private readonly Func<IReadOnlyList<ResourceViewModel>> _guests;
    private readonly Func<IReadOnlyList<string>> _nodes;
    private readonly Action<string> _status;
    private readonly Func<Task> _refreshTasks;

    public ClusterViewModel(ProxmoxClient api, IDialogs dialogs, Func<IReadOnlyList<ResourceViewModel>> guests, Func<IReadOnlyList<string>> nodes,
        Action<string> status, Func<Task> refreshTasks)
    {
        _api = api; _dialogs = dialogs; _guests = guests; _nodes = nodes; _status = status; _refreshTasks = refreshTasks;
    }

    private async Task<bool> Try(string what, Func<Task> work)
    {
        try { await work(); return true; }
        catch (Exception ex)
        {
            _status($"{what} failed: {ex.Message}");
            await _dialogs.ShowTextAsync($"{what} failed", ex.Message);
            return false;
        }
    }

    private string GuestName(int id) => _guests().FirstOrDefault(g => g.VmId == id)?.Name ?? "";

    // ================================================================ firewall

    /// <summary>API scope: cluster, nodes/{n} or nodes/{n}/{type}/{id}.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(FirewallScopeText), nameof(FirewallHasPolicy))] private string _firewallScope = "cluster";
    public ObservableCollection<FirewallRule> FirewallRules { get; } = new();
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasRule))] private FirewallRule? _selectedRule;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(FirewallStateText), nameof(FirewallToggleText), nameof(FirewallStateBrush))] private bool _firewallEnabled;
    [ObservableProperty] private string _policyIn = "";
    [ObservableProperty] private string _policyOut = "";
    [ObservableProperty] private string _firewallMessage = "";
    public bool HasRule => SelectedRule is not null;
    public bool FirewallHasPolicy => !FirewallScope.StartsWith("nodes/") || FirewallScope.Count(c => c == '/') > 1;
    public string FirewallScopeText => FirewallScope == "cluster" ? "Datacenter firewall" : FirewallScope.Count(c => c == '/') == 1 ? $"Firewall of node {FirewallScope[6..]}" : $"Firewall of guest {FirewallScope.Split('/').Last()}";
    public string FirewallStateText => FirewallEnabled ? "Firewall is ON" : "Firewall is OFF";
    public string FirewallToggleText => FirewallEnabled ? "Turn off" : "Turn on";
    public IBrush FirewallStateBrush => FirewallEnabled ? Brushes.MediumSeaGreen : Brushes.Gray;
    private List<string> _fwGroups = new();

    public async Task LoadFirewallAsync(string scope)
    {
        FirewallScope = scope;
        try
        {
            var rules = await _api.GetFirewallRulesAsync(scope);
            var opts = await _api.GetFirewallOptionsAsync(scope);
            if (scope != FirewallScope) return;
            var sel = SelectedRule?.Pos;
            FirewallRules.Clear();
            foreach (var r in rules) FirewallRules.Add(r);
            SelectedRule = FirewallRules.FirstOrDefault(r => r.Pos == sel);
            FirewallEnabled = opts.TryGetValue("enable", out var e) && e == "1";
            PolicyIn = opts.TryGetValue("policy_in", out var pi) ? pi : FirewallHasPolicy ? (scope == "cluster" ? "DROP" : "DROP") : "";
            PolicyOut = opts.TryGetValue("policy_out", out var po) ? po : FirewallHasPolicy ? "ACCEPT" : "";
            FirewallMessage = rules.Count == 0 ? "No rules yet." : "";
            _fwGroups = await _api.GetFirewallGroupsAsync();
        }
        catch (Exception ex) { FirewallRules.Clear(); FirewallMessage = "Couldn't load the firewall: " + ex.Message; }
    }

    [RelayCommand]
    private async Task ToggleFirewall()
    {
        var on = !FirewallEnabled;
        if (on && FirewallScope == "cluster" &&
            !await _dialogs.ConfirmAsync("Turn on the datacenter firewall",
                $"Turn on the firewall for the whole datacenter?\n\nIncoming policy is {(PolicyIn == "" ? "DROP" : PolicyIn)}: everything that no rule accepts is blocked. " +
                "Proxmox always allows the web UI (8006) and SSH from the local network, but other services on the nodes may stop being reachable.", "Turn on"))
            return;
        if (await Try("Firewall", () => _api.SetFirewallOptionsAsync(FirewallScope, new Dictionary<string, string> { ["enable"] = on ? "1" : "0" })))
            await LoadFirewallAsync(FirewallScope);
    }

    [RelayCommand]
    private async Task SetPolicy(string which)
    {
        // which = "in:ACCEPT" etc.
        var p = which.Split(':');
        if (await Try("Firewall policy", () => _api.SetFirewallOptionsAsync(FirewallScope, new Dictionary<string, string> { [p[0] == "in" ? "policy_in" : "policy_out"] = p[1] })))
            await LoadFirewallAsync(FirewallScope);
    }

    [RelayCommand]
    private async Task AddRule()
    {
        var form = await _dialogs.ClusterFormAsync(ClusterForm.FirewallRule, new ClusterFormContext(null, _nodes(), _fwGroups, Array.Empty<GuestRef>()));
        if (form is null) return;
        if (SelectedRule is { } s) form["pos"] = s.Pos.ToString();   // insert above the selected rule
        form.Remove("delete");
        if (await Try("Add rule", () => _api.AddFirewallRuleAsync(FirewallScope, form))) await LoadFirewallAsync(FirewallScope);
    }

    [RelayCommand]
    private async Task EditRule(FirewallRule? rule)
    {
        rule ??= SelectedRule;
        if (rule is null) return;
        var form = await _dialogs.ClusterFormAsync(ClusterForm.FirewallRule, new ClusterFormContext(rule, _nodes(), _fwGroups, Array.Empty<GuestRef>()));
        if (form is null) return;
        if (await Try("Edit rule", () => _api.UpdateFirewallRuleAsync(FirewallScope, rule.Pos, form))) await LoadFirewallAsync(FirewallScope);
    }

    [RelayCommand]
    private async Task ToggleRule(FirewallRule? rule)
    {
        rule ??= SelectedRule;
        if (rule is null) return;
        SelectedRule = rule;
        if (await Try("Rule", () => _api.UpdateFirewallRuleAsync(FirewallScope, rule.Pos, new Dictionary<string, string> { ["enable"] = rule.IsEnabled ? "0" : "1" })))
            await LoadFirewallAsync(FirewallScope);
    }

    [RelayCommand]
    private async Task MoveRule(string dir)
    {
        if (SelectedRule is not { } r) return;
        var to = dir == "up" ? r.Pos - 1 : r.Pos + 1;
        if (to < 0 || to >= FirewallRules.Count) return;
        if (await Try("Move rule", () => _api.UpdateFirewallRuleAsync(FirewallScope, r.Pos, new Dictionary<string, string> { ["moveto"] = (dir == "up" ? to : to + 1).ToString() })))
        {
            await LoadFirewallAsync(FirewallScope);
            SelectedRule = FirewallRules.FirstOrDefault(x => x.Pos == to);
        }
    }

    [RelayCommand]
    private async Task DeleteRule()
    {
        if (SelectedRule is not { } r) return;
        if (!await _dialogs.ConfirmAsync("Delete rule", $"Delete rule {r.Pos} ({r.TypeText} {r.Action} {r.What} {r.FromTo})?", "Delete")) return;
        if (await Try("Delete rule", () => _api.DeleteFirewallRuleAsync(FirewallScope, r.Pos))) { SelectedRule = null; await LoadFirewallAsync(FirewallScope); }
    }

    // ================================================================ HA

    public ObservableCollection<HaResource> HaResources { get; } = new();
    public ObservableCollection<KeyValueEntry> HaStatus { get; } = new();
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasHaResource))] private HaResource? _selectedHa;
    [ObservableProperty] private string _haMessage = "";
    public bool HasHaResource => SelectedHa is not null;
    private List<string> _haGroups = new();

    public async Task LoadHaAsync()
    {
        try
        {
            var res = await _api.GetHaResourcesAsync();
            var st = await _api.GetHaStatusAsync();
            var sel = SelectedHa?.Sid;
            HaResources.Clear();
            foreach (var r in res.OrderBy(r => r.Sid))
            {
                var s = st.FirstOrDefault(x => x.Sid == r.Sid);
                r.Node = s?.Node; r.CrmState = s?.CrmState ?? s?.State;
                if (int.TryParse(r.Sid.Split(':').Last(), out var id)) r.GuestName = GuestName(id);
                HaResources.Add(r);
            }
            SelectedHa = HaResources.FirstOrDefault(r => r.Sid == sel);
            HaStatus.Clear();
            foreach (var s in st.Where(s => s.Type is "quorum" or "master" or "lrm"))
                HaStatus.Add(new KeyValueEntry(s.Type switch { "quorum" => "Quorum", "master" => "Manager", _ => $"Node {s.Node}" }, s.Status ?? ""));
            HaMessage = res.Count == 0 ? "No HA resources. Add a guest to have it restarted on another node when its node fails." : "";
            _haGroups = await _api.GetHaGroupsAsync();
        }
        catch (Exception ex) { HaResources.Clear(); HaStatus.Clear(); HaMessage = "Couldn't load HA: " + ex.Message; }
    }

    private List<GuestRef> GuestRefs(Func<ResourceViewModel, bool>? filter = null) =>
        _guests().Where(g => !g.IsTemplate && (filter?.Invoke(g) ?? true)).OrderBy(g => g.VmId)
            .Select(g => new GuestRef(g.VmId, g.Name, g.Node ?? "", g.ApiType)).ToList();

    [RelayCommand]
    private async Task AddHa()
    {
        var used = HaResources.Select(r => r.Sid.Split(':').Last()).ToHashSet();
        var form = await _dialogs.ClusterFormAsync(ClusterForm.HaResource, new ClusterFormContext(null, _nodes(), _haGroups, GuestRefs(g => !used.Contains(g.VmId.ToString()))));
        if (form is null) return;
        form.Remove("delete");
        if (await Try("Add HA resource", () => _api.PostAsync("cluster/ha/resources", form))) await LoadHaAsync();
    }

    [RelayCommand]
    private async Task EditHa()
    {
        if (SelectedHa is not { } r) return;
        var form = await _dialogs.ClusterFormAsync(ClusterForm.HaResource, new ClusterFormContext(r, _nodes(), _haGroups, Array.Empty<GuestRef>()));
        if (form is null) return;
        if (await Try("Edit HA resource", () => _api.PutAsync($"cluster/ha/resources/{r.Sid}", form))) await LoadHaAsync();
    }

    [RelayCommand]
    private async Task SetHaState(string state)
    {
        if (SelectedHa is not { } r) return;
        if (await Try("HA state", () => _api.PutAsync($"cluster/ha/resources/{r.Sid}", new Dictionary<string, string> { ["state"] = state }))) await LoadHaAsync();
    }

    [RelayCommand]
    private async Task MigrateHa()
    {
        if (SelectedHa is not { } r) return;
        var targets = _nodes().Where(n => n != r.Node).ToList();
        if (targets.Count == 0) { await _dialogs.ShowTextAsync("Migrate", "There's no other node."); return; }
        var form = await _dialogs.ClusterFormAsync(ClusterForm.HaResource, new ClusterFormContext("migrate:" + r.Sid, targets, Array.Empty<string>(), Array.Empty<GuestRef>()));
        if (form is null || !form.TryGetValue("target", out var t)) return;
        if (await Try("HA migrate", () => _api.PostAsync($"cluster/ha/resources/{r.Sid}/migrate", new Dictionary<string, string> { ["node"] = t })))
        {
            _status($"HA: moving {r.Sid} to {t}");
            await _refreshTasks();
            await LoadHaAsync();
        }
    }

    [RelayCommand]
    private async Task RemoveHa()
    {
        if (SelectedHa is not { } r) return;
        if (!await _dialogs.ConfirmAsync("Remove from HA", $"Stop managing {r.Title} with HA?\n\nThe guest itself keeps running; it just won't be restarted or moved automatically any more.", "Remove")) return;
        if (await Try("Remove HA resource", () => _api.DeleteAsync($"cluster/ha/resources/{r.Sid}"))) { SelectedHa = null; await LoadHaAsync(); }
    }

    // ================================================================ replication

    public ObservableCollection<ReplicationJob> ReplicationJobs { get; } = new();
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasJob))] private ReplicationJob? _selectedJob;
    [ObservableProperty] private string _replicationMessage = "";
    public bool HasJob => SelectedJob is not null;

    public async Task LoadReplicationAsync()
    {
        try
        {
            var jobs = await _api.GetReplicationJobsAsync();
            var guests = _guests();
            var statusByNode = new Dictionary<string, List<ReplicationStatus>>();
            foreach (var j in jobs)
            {
                j.Node = j.Source ?? guests.FirstOrDefault(g => g.VmId == j.Guest)?.Node;
                j.GuestName = guests.FirstOrDefault(g => g.VmId == j.Guest)?.Name;
                if (j.Node is null) continue;
                if (!statusByNode.TryGetValue(j.Node, out var list))
                {
                    try { list = await _api.GetReplicationStatusAsync(j.Node); } catch { list = new(); }
                    statusByNode[j.Node] = list;
                }
                var s = list.FirstOrDefault(x => x.Id == j.Id);
                if (s is null) continue;
                static string? T(long? t) => t is > 0 ? DateTimeOffset.FromUnixTimeSeconds(t.Value).LocalDateTime.ToString("MM-dd HH:mm") : null;
                j.LastSync = T(s.LastSync); j.NextSync = T(s.NextSync);
                j.Duration = s.Duration is > 0 ? $"{s.Duration:0.#} s" : null;
                j.Error = s.Error; j.State = s.FailCount is > 0 ? $"failed {s.FailCount}×" : "OK";
            }
            var sel = SelectedJob?.Id;
            ReplicationJobs.Clear();
            foreach (var j in jobs.OrderBy(j => j.Guest).ThenBy(j => j.Id)) ReplicationJobs.Add(j);
            SelectedJob = ReplicationJobs.FirstOrDefault(j => j.Id == sel);
            ReplicationMessage = jobs.Count == 0 ? "No replication jobs. Replication copies a guest's ZFS disks to another node on a schedule, so HA or a migration can start it there quickly." : "";
        }
        catch (Exception ex) { ReplicationJobs.Clear(); ReplicationMessage = "Couldn't load replication: " + ex.Message; }
    }

    [RelayCommand]
    private async Task AddJob()
    {
        var form = await _dialogs.ClusterFormAsync(ClusterForm.ReplicationJob, new ClusterFormContext(null, _nodes(), Array.Empty<string>(), GuestRefs()));
        if (form is null) return;
        // job ids are <guest>-<n>: take the next free n
        var g = form["id"].Split('-')[0];
        var n = 0;
        while (ReplicationJobs.Any(j => j.Id == $"{g}-{n}")) n++;
        form["id"] = $"{g}-{n}";
        form.Remove("delete");
        if (await Try("Add replication job", () => _api.PostAsync("cluster/replication", form))) await LoadReplicationAsync();
    }

    [RelayCommand]
    private async Task EditJob()
    {
        if (SelectedJob is not { } j) return;
        var form = await _dialogs.ClusterFormAsync(ClusterForm.ReplicationJob, new ClusterFormContext(j, _nodes(), Array.Empty<string>(), Array.Empty<GuestRef>()));
        if (form is null) return;
        if (await Try("Edit replication job", () => _api.PutAsync($"cluster/replication/{j.Id}", form))) await LoadReplicationAsync();
    }

    [RelayCommand]
    private async Task RunJobNow()
    {
        if (SelectedJob is not { Node: { } node } j) return;
        if (await Try("Run replication", () => _api.PostAsync($"nodes/{node}/replication/{j.Id}/schedule_now")))
        {
            _status($"Replication {j.Id} scheduled to run now");
            await Task.Delay(800);
            await LoadReplicationAsync();
        }
    }

    [RelayCommand]
    private async Task ShowJobLog()
    {
        if (SelectedJob is not { Node: { } node } j) return;
        try { await _dialogs.ShowTextAsync($"Replication log {j.Id}", string.Join(Environment.NewLine, await _api.GetReplicationLogAsync(node, j.Id))); }
        catch (Exception ex) { await _dialogs.ShowTextAsync("Replication log", ex.Message); }
    }

    [RelayCommand]
    private async Task DeleteJob()
    {
        if (SelectedJob is not { } j) return;
        if (!await _dialogs.ConfirmAsync("Delete replication job", $"Delete job {j.Id} ({j.GuestText} → {j.Target})?\n\nThe replicated disks on {j.Target} are removed too.", "Delete")) return;
        if (await Try("Delete replication job", () => _api.DeleteAsync($"cluster/replication/{j.Id}"))) { SelectedJob = null; await LoadReplicationAsync(); }
    }

    // ================================================================ Ceph

    [ObservableProperty] private bool _cephAvailable;
    [ObservableProperty] private string _cephMessage = "";
    [ObservableProperty] private string _cephHealth = "";
    [ObservableProperty] private IBrush _cephHealthBrush = Brushes.Gray;
    [ObservableProperty] private string _cephUsage = "";
    [ObservableProperty] private double _cephPercent;
    [ObservableProperty] private string _cephIo = "";
    [ObservableProperty] private string _cephOsdSummary = "";
    [ObservableProperty] private string _cephPgSummary = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(NooutText))] private bool _cephNoout;
    public string NooutText => CephNoout ? "Clear noout (maintenance done)" : "Set noout (maintenance)";
    public ObservableCollection<KeyValueEntry> CephChecks { get; } = new();
    public ObservableCollection<CephOsd> CephOsds { get; } = new();
    public ObservableCollection<CephPool> CephPools { get; } = new();
    public ObservableCollection<CephMon> CephMons { get; } = new();
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasOsd))] private CephOsd? _selectedOsd;
    public bool HasOsd => SelectedOsd is not null;
    private string? _cephNode;

    public async Task LoadCephAsync()
    {
        _cephNode = _nodes().FirstOrDefault();
        try
        {
            var st = await _api.GetCephStatusAsync();
            CephAvailable = true;
            CephMessage = "";
            var health = st.TryGetProperty("health", out var h) && h.TryGetProperty("status", out var hs) ? hs.GetString() ?? "" : "";
            CephHealth = health.Replace("HEALTH_", "");
            CephHealthBrush = health switch { "HEALTH_OK" => Brushes.MediumSeaGreen, "HEALTH_WARN" => Brushes.Orange, _ => Brushes.IndianRed };
            CephChecks.Clear();
            if (h.ValueKind == JsonValueKind.Object && h.TryGetProperty("checks", out var checks) && checks.ValueKind == JsonValueKind.Object)
                foreach (var c in checks.EnumerateObject())
                {
                    var msg = c.Value.TryGetProperty("summary", out var sm) && sm.TryGetProperty("message", out var m) ? m.GetString() : "";
                    var sev = c.Value.TryGetProperty("severity", out var sv) ? sv.GetString()?.Replace("HEALTH_", "") : "";
                    CephChecks.Add(new KeyValueEntry(c.Name, $"{sev}: {msg}"));
                }
            if (st.TryGetProperty("pgmap", out var pg))
            {
                long L(string k) => pg.TryGetProperty(k, out var v) && v.TryGetInt64(out var x) ? x : 0;
                var used = L("bytes_used"); var total = L("bytes_total");
                CephPercent = total > 0 ? used * 100.0 / total : 0;
                CephUsage = $"{Format.Bytes(used)} of {Format.Bytes(total)} used ({CephPercent:0.#}%)";
                CephIo = $"read {Format.Rate(L("read_bytes_sec"))} · write {Format.Rate(L("write_bytes_sec"))} · {L("read_op_per_sec") + L("write_op_per_sec")} IOPS";
                if (pg.TryGetProperty("pgs_by_state", out var states) && states.ValueKind == JsonValueKind.Array)
                    CephPgSummary = $"{L("num_pgs")} PGs: " + string.Join(", ", states.EnumerateArray().Select(s => $"{s.GetProperty("count")} {s.GetProperty("state_name").GetString()}"));
            }
            if (st.TryGetProperty("osdmap", out var om))
            {
                var o = om.TryGetProperty("osdmap", out var inner) ? inner : om;
                int I(string k) => o.TryGetProperty(k, out var v) && v.TryGetInt32(out var x) ? x : 0;
                CephOsdSummary = $"{I("num_osds")} OSDs: {I("num_up_osds")} up, {I("num_in_osds")} in";
            }
            try { CephNoout = (await _api.GetCephFlagsAsync()).TryGetValue("noout", out var no) && no; } catch { }
            if (_cephNode is { } node)
            {
                await LoadOsds(node);
                CephPools.Clear(); foreach (var p in await _api.GetCephPoolsAsync(node)) CephPools.Add(p);
                CephMons.Clear(); foreach (var m in await _api.GetCephMonsAsync(node)) CephMons.Add(m);
            }
        }
        catch (Exception ex)
        {
            CephAvailable = false;
            CephMessage = ex is ProxmoxApiException { Status: System.Net.HttpStatusCode.InternalServerError } || ex.Message.Contains("not installed") || ex.Message.Contains("not initialized") || ex.Message.Contains("rados_connect")
                ? "Ceph isn't set up on this cluster. Install it in the Proxmox web UI (Datacenter › Ceph) if you want shared, replicated storage across nodes."
                : "Couldn't load Ceph: " + ex.Message;
        }
    }

    private async Task LoadOsds(string node)
    {
        var tree = await _api.GetCephOsdTreeAsync(node);
        var list = new List<CephOsd>();
        void Walk(JsonElement e, string? host)
        {
            var type = e.TryGetProperty("type", out var t) ? t.GetString() : null;
            var name = e.TryGetProperty("name", out var n) ? n.GetString() : null;
            if (type == "osd")
            {
                double D(string k) => e.TryGetProperty(k, out var v) && v.TryGetDouble(out var x) ? x : 0;
                list.Add(new CephOsd
                {
                    Id = e.TryGetProperty("id", out var id) ? id.GetInt32() : -1,
                    Name = name ?? "",
                    Host = host ?? "",
                    Up = e.TryGetProperty("status", out var s) && s.GetString() == "up",
                    In = D("in") >= 1,
                    Class = e.TryGetProperty("device_class", out var dc) ? dc.GetString() ?? "" : "",
                    Percent = D("percent_used"),
                    Total = (long)D("total_space"),
                });
            }
            if (e.TryGetProperty("children", out var ch) && ch.ValueKind == JsonValueKind.Array)
                foreach (var c in ch.EnumerateArray()) Walk(c, type == "host" ? name : host);
        }
        if (tree.TryGetProperty("root", out var root)) Walk(root, null);
        var sel = SelectedOsd?.Id;
        CephOsds.Clear();
        foreach (var o in list.OrderBy(o => o.Id)) CephOsds.Add(o);
        SelectedOsd = CephOsds.FirstOrDefault(o => o.Id == sel);
    }

    [RelayCommand]
    private async Task OsdInOut(string dir)
    {
        if (SelectedOsd is not { } o || _cephNode is null) return;
        var host = string.IsNullOrEmpty(o.Host) ? _cephNode : o.Host;
        if (dir == "out" && !await _dialogs.ConfirmAsync("Mark OSD out", $"Mark {o.Name} out?\n\nCeph moves its data to other OSDs (rebalancing). Do this before replacing a disk.", "Mark out")) return;
        if (await Try($"OSD {dir}", () => _api.PostAsync($"nodes/{host}/ceph/osd/{o.Id}/{dir}"))) await LoadCephAsync();
    }

    [RelayCommand]
    private async Task ToggleNoout()
    {
        var on = !CephNoout;
        if (await Try("noout", () => _api.PutAsync("cluster/ceph/flags/noout", new Dictionary<string, string> { ["value"] = on ? "1" : "0" })))
        {
            _status(on ? "Ceph: noout set. Rebooting a node now won't trigger rebalancing." : "Ceph: noout cleared");
            await LoadCephAsync();
        }
    }
}

public sealed class CephOsd
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public bool Up { get; set; }
    public bool In { get; set; }
    public string Class { get; set; } = "";
    public double Percent { get; set; }
    public long Total { get; set; }
    public string StateText => $"{(Up ? "up" : "DOWN")} / {(In ? "in" : "out")}";
    public IBrush StateBrush => Up && In ? Brushes.MediumSeaGreen : Up ? Brushes.Orange : Brushes.IndianRed;
    public string SizeText => Total > 0 ? Format.Bytes(Total) : "";
    public string UsedText => $"{Percent:0.#}%";
}
