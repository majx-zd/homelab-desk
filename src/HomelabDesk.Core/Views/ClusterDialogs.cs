using Avalonia;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using ProxmoxDesk.Api;
using ProxmoxDesk.ViewModels;

namespace ProxmoxDesk.Views;

/// <summary>Add/edit forms for firewall rules, HA resources and replication jobs. Return the API form fields, or null.</summary>
public static class ClusterDialogs
{
    public static Task<Dictionary<string, string>?> ShowAsync(Visual owner, ClusterForm kind, ClusterFormContext ctx) => kind switch
    {
        ClusterForm.FirewallRule => FirewallRuleAsync(owner, ctx),
        ClusterForm.HaResource => HaResourceAsync(owner, ctx),
        ClusterForm.ReplicationJob => ReplicationAsync(owner, ctx),
        _ => Task.FromResult<Dictionary<string, string>?>(null),
    };

    private static readonly string[] Macros =
    {
        "", "SSH", "HTTP", "HTTPS", "DNS", "Ping", "SMB", "NFS", "RDP", "VNC", "SMTP", "IMAP", "IMAPS", "NTP", "SNMP", "MySQL", "PostgreSQL",
        "Web", "Ceph", "DHCPfwd", "DHCPv6", "OpenVPN", "Wireguard", "Squid", "Syslog", "Rsync", "Git", "BitTorrent", "Jabber",
    };

    private static async Task<Dictionary<string, string>?> FirewallRuleAsync(Visual owner, ClusterFormContext ctx)
    {
        var r = ctx.Existing as FirewallRule;
        var f = new FormDialog(r is null ? "Add firewall rule" : $"Edit firewall rule {r.Pos}", r is null ? "Add" : "Save");
        var dir = FormDialog.Combo(ctx.Groups.Count > 0 ? new[] { "in", "out", "group" } : new[] { "in", "out" }, r?.Type ?? "in");
        var action = FormDialog.Combo(new[] { "ACCEPT", "DROP", "REJECT" }, r?.Action ?? "ACCEPT");
        var group = FormDialog.Combo(ctx.Groups, r?.Type == "group" ? r.Action : null);
        var enable = FormDialog.Check("Enabled", r?.IsEnabled ?? true);
        var macro = FormDialog.Combo(Macros, r?.Macro ?? "");
        var proto = FormDialog.Combo(new[] { "", "tcp", "udp", "icmp", "icmpv6", "esp", "gre" }, r?.Proto ?? "");
        var source = FormDialog.Text(r?.Source, "any, or 192.168.1.0/24, +ipset, alias");
        var dest = FormDialog.Text(r?.Dest, "any, or an address / range");
        var dport = FormDialog.Text(r?.DPort, "e.g. 22, 8000:8100 or 80,443");
        var sport = FormDialog.Text(r?.SPort, "usually empty");
        var iface = FormDialog.Text(r?.Iface, "optional, e.g. net0 or vmbr0");
        var log = FormDialog.Combo(new[] { "nolog", "info", "warning", "err" }, r?.Log ?? "nolog");
        var comment = FormDialog.Text(r?.Comment, "what this rule is for");

        f.Row("Direction", dir);
        var actionRow = f.Row("Action", action);
        var groupRow = f.Row("Security group", group);
        f.Add(enable);
        var macroRow = f.Row("Macro", macro, "A predefined service (sets protocol and ports for you).");
        var protoRow = f.Row("Protocol", proto);
        var srcRow = f.Row("Source", source);
        var dstRow = f.Row("Destination", dest);
        var dportRow = f.Row("Dest. port", dport);
        var sportRow = f.Row("Source port", sport);
        f.Row("Interface", iface);
        f.Row("Log level", log);
        f.Row("Comment", comment);
        void Sync()
        {
            var isGroup = dir.SelectedItem as string == "group";
            var hasMacro = !string.IsNullOrEmpty(macro.SelectedItem as string);
            actionRow.IsVisible = !isGroup; groupRow.IsVisible = isGroup;
            macroRow.IsVisible = srcRow.IsVisible = dstRow.IsVisible = !isGroup;
            protoRow.IsVisible = dportRow.IsVisible = sportRow.IsVisible = !isGroup && !hasMacro;
        }
        dir.SelectionChanged += (_, _) => Sync();
        macro.SelectionChanged += (_, _) => Sync();
        Sync();
        f.Validate = () => Task.FromResult<string?>(
            dir.SelectedItem as string == "group" && group.SelectedItem is null ? "Pick a security group." :
            !string.IsNullOrWhiteSpace(dport.Text) && string.IsNullOrEmpty(proto.SelectedItem as string) && string.IsNullOrEmpty(macro.SelectedItem as string)
                ? "A port needs a protocol (tcp or udp)." : null);
        if (!await f.ShowAsync(owner)) return null;

        var isG = dir.SelectedItem as string == "group";
        var form = new Dictionary<string, string>
        {
            ["type"] = (string)dir.SelectedItem!,
            ["action"] = isG ? (string)group.SelectedItem! : (string)action.SelectedItem!,
            ["enable"] = enable.IsChecked == true ? "1" : "0",
        };
        var delete = new List<string>();
        void Opt(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) form[key] = value.Trim();
            else if (r is not null) delete.Add(key);
        }
        var m = isG ? null : macro.SelectedItem as string;
        Opt("macro", m);
        Opt("proto", isG || !string.IsNullOrEmpty(m) ? null : proto.SelectedItem as string);
        Opt("source", isG ? null : source.Text);
        Opt("dest", isG ? null : dest.Text);
        Opt("dport", isG || !string.IsNullOrEmpty(m) ? null : dport.Text);
        Opt("sport", isG || !string.IsNullOrEmpty(m) ? null : sport.Text);
        Opt("iface", iface.Text);
        Opt("comment", comment.Text);
        if (log.SelectedItem as string is { } l && l != "nolog") form["log"] = l; else if (r?.Log is not null) delete.Add("log");
        if (delete.Count > 0) form["delete"] = string.Join(",", delete);
        return form;
    }

    private static async Task<Dictionary<string, string>?> HaResourceAsync(Visual owner, ClusterFormContext ctx)
    {
        if (ctx.Existing is string m && m.StartsWith("migrate:"))
        {
            var fm = new FormDialog($"Move {m[8..]} with HA", "Move");
            var to = FormDialog.Combo(ctx.Nodes);
            fm.Row("To node", to);
            fm.Note("HA moves the guest (live migration for running VMs) and keeps it there.");
            if (!await fm.ShowAsync(owner)) return null;
            return new Dictionary<string, string> { ["target"] = (string)to.SelectedItem! };
        }
        var r = ctx.Existing as HaResource;
        var f = new FormDialog(r is null ? "Add HA resource" : $"Edit HA resource {r.Sid}", r is null ? "Add" : "Save");
        var guest = FormDialog.Combo(ctx.Guests);
        var state = FormDialog.Combo(new[] { "started", "stopped", "disabled", "ignored" }, r?.State ?? "started");
        var group = FormDialog.Combo(new[] { "(none)" }.Concat(ctx.Groups), r?.Group ?? "(none)");
        var restart = FormDialog.Number(r?.MaxRestart ?? 1, 0, 10);
        var relocate = FormDialog.Number(r?.MaxRelocate ?? 1, 0, 10);
        var comment = FormDialog.Text(r?.Comment);
        if (r is null) f.Row("Guest", guest); else f.Row("Resource", new TextBlock { Text = r.Title });
        f.Row("Requested state", state, "started: HA keeps it running and restarts or moves it if its node fails.");
        f.Row("Group", group, "HA groups limit and prioritise the nodes a guest may run on.");
        f.Row("Max. restarts", restart, "Restart attempts on the same node before relocating.");
        f.Row("Max. relocations", relocate, "How often HA may move it to another node after failed restarts.");
        f.Row("Comment", comment);
        if (r is null && ctx.Guests.Count == 0) f.Note("Every guest is already managed by HA.");
        f.Validate = () => Task.FromResult<string?>(r is null && guest.SelectedItem is null ? "Pick a guest." : null);
        if (!await f.ShowAsync(owner)) return null;
        var form = new Dictionary<string, string>
        {
            ["state"] = (string)state.SelectedItem!,
            ["max_restart"] = FormDialog.Int(restart).ToString(),
            ["max_relocate"] = FormDialog.Int(relocate).ToString(),
        };
        if (r is null) form["sid"] = $"{(((GuestRef)guest.SelectedItem!).Type == "lxc" ? "ct" : "vm")}:{((GuestRef)guest.SelectedItem!).Id}";
        var delete = new List<string>();
        if (group.SelectedItem as string is { } g && g != "(none)") form["group"] = g; else if (r?.Group is not null) delete.Add("group");
        if (!string.IsNullOrWhiteSpace(comment.Text)) form["comment"] = comment.Text.Trim(); else if (r?.Comment is not null) delete.Add("comment");
        if (delete.Count > 0) form["delete"] = string.Join(",", delete);
        return form;
    }

    private static async Task<Dictionary<string, string>?> ReplicationAsync(Visual owner, ClusterFormContext ctx)
    {
        var j = ctx.Existing as ReplicationJob;
        var f = new FormDialog(j is null ? "Add replication job" : $"Edit replication job {j.Id}", j is null ? "Add" : "Save");
        var guest = FormDialog.Combo(ctx.Guests);
        var target = new ComboBox { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
        var schedule = FormDialog.Text(j?.ScheduleText ?? "*/15", "*/15 = every 15 minutes, 22:30 = daily, mon..fri 8-18/30");
        var rate = FormDialog.Number(j?.Rate ?? 0, 0, 100000, 10);
        var enable = FormDialog.Check("Enabled", !(j?.IsDisabled ?? false));
        var comment = FormDialog.Text(j?.Comment);
        if (j is null) f.Row("Guest", guest); else f.Row("Guest", new TextBlock { Text = j.GuestText });
        f.Row("Target node", target);
        f.Row("Schedule", schedule);
        f.Row("Rate limit (MB/s)", rate, "0 = unlimited");
        f.Add(enable);
        f.Row("Comment", comment);
        f.Note("Replication needs the guest's disks on ZFS (local storage with the same name on both nodes).");
        void SyncTargets()
        {
            var from = j?.Source ?? (guest.SelectedItem as GuestRef)?.Node;
            var list = ctx.Nodes.Where(n => n != from).ToList();
            target.ItemsSource = list;
            target.SelectedItem = j?.Target is { } t && list.Contains(t) ? t : list.FirstOrDefault();
        }
        guest.SelectionChanged += (_, _) => SyncTargets();
        SyncTargets();
        if (j is not null) target.IsEnabled = false;
        f.Validate = () => Task.FromResult<string?>(
            j is null && guest.SelectedItem is null ? "Pick a guest." :
            target.SelectedItem is null ? "There's no other node to replicate to." :
            !Regex.IsMatch(schedule.Text ?? "", @"\S") ? "Enter a schedule." : null);
        if (!await f.ShowAsync(owner)) return null;
        var form = new Dictionary<string, string> { ["schedule"] = schedule.Text!.Trim(), ["disable"] = enable.IsChecked == true ? "0" : "1" };
        if (j is null)
        {
            var g = (GuestRef)guest.SelectedItem!;
            form["id"] = $"{g.Id}-0";
            form["type"] = "local";
            form["target"] = (string)target.SelectedItem!;
        }
        var delete = new List<string>();
        if (FormDialog.Int(rate) > 0) form["rate"] = FormDialog.Int(rate).ToString(); else if (j?.Rate is not null) delete.Add("rate");
        if (!string.IsNullOrWhiteSpace(comment.Text)) form["comment"] = comment.Text.Trim(); else if (j?.Comment is not null) delete.Add("comment");
        if (delete.Count > 0) form["delete"] = string.Join(",", delete);
        return form;
    }
}
