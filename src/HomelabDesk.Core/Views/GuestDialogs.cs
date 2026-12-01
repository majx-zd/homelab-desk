using Avalonia;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using ProxmoxDesk.Api;
using ProxmoxDesk.ViewModels;

namespace ProxmoxDesk.Views;

/// <summary>Create / clone / migrate / backup / restore / hardware forms. Each returns the work to run, or null if cancelled.</summary>
public static class GuestDialogs
{
    private static readonly string[] Units = { "GiB" };

    public static Task<GuestOperation?> ShowAsync(Visual owner, GuestForm kind, ProxmoxClient api, GuestFormContext ctx) => kind switch
    {
        GuestForm.CreateVm => CreateVmAsync(owner, api, ctx),
        GuestForm.CreateCt => CreateCtAsync(owner, api, ctx),
        GuestForm.Clone => CloneAsync(owner, api, ctx),
        GuestForm.Migrate => MigrateAsync(owner, api, ctx),
        GuestForm.Backup => BackupAsync(owner, api, ctx),
        GuestForm.Restore => RestoreAsync(owner, api, ctx),
        GuestForm.EditHardware => EditHardwareAsync(owner, api, ctx),
        _ => Task.FromResult<GuestOperation?>(null),
    };

    private sealed record Opt(string Value, string Text) { public override string ToString() => Text; }

    /// <summary>VM display types. VirtIO-GPU (and QXL with guest tools) let the console change the guest resolution.</summary>
    private static Opt[] DisplayOptions() => new[]
    {
        new Opt("", "Default (standard VGA)"),
        new Opt("virtio", "VirtIO-GPU (resizable from the console)"),
        new Opt("qxl", "SPICE / QXL (resizable with guest tools)"),
        new Opt("std", "Standard VGA"),
        new Opt("vmware", "VMware compatible"),
        new Opt("serial0", "Serial terminal (no screen)"),
    };

    private static async Task<List<NodeStorage>> Storages(ProxmoxClient api, string node, string content)
    {
        try { return await api.GetNodeStoragesAsync(node, content); } catch { return new(); }
    }

    private static async Task<List<StorageItem>> Contents(ProxmoxClient api, string node, string content)
    {
        var list = new List<StorageItem>();
        foreach (var s in await Storages(api, node, content))
        {
            try { list.AddRange(await api.GetStorageContentAsync(node, s.Storage, content)); } catch { }
        }
        return list.OrderBy(i => i.FileName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string? CheckId(NumericUpDown id, GuestFormContext ctx, int? allow = null)
    {
        var v = FormDialog.Int(id);
        if (v < 100) return "VM IDs start at 100.";
        if (v != allow && ctx.UsedIds.Contains(v)) return $"ID {v} is already used.";
        return null;
    }

    private static bool ValidName(string s) => Regex.IsMatch(s, @"^[A-Za-z0-9]([A-Za-z0-9\-\.]*[A-Za-z0-9])?$");

    // ------------------------------------------------------------ create VM

    private static async Task<GuestOperation?> CreateVmAsync(Visual owner, ProxmoxClient api, GuestFormContext ctx)
    {
        var f = new FormDialog("Create virtual machine", "Create");
        var node = FormDialog.Combo(ctx.Nodes, ctx.Node);
        var id = FormDialog.Number(await api.GetNextIdAsync(), 100, 999999999);
        var name = FormDialog.Text("", "e.g. web02");
        var os = FormDialog.Combo(new[] { new Opt("l26", "Linux (6.x / 2.6 kernel)"), new Opt("win11", "Windows 11 / Server 2022+"), new Opt("win10", "Windows 10 / Server 2016-2019"), new Opt("other", "Other") });
        var iso = new ComboBox { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
        var bios = FormDialog.Combo(new[] { new Opt("seabios", "SeaBIOS (legacy)"), new Opt("ovmf", "OVMF (UEFI)") });
        var cores = FormDialog.Number(2, 1, 512);
        var sockets = FormDialog.Number(1, 1, 4);
        var cpu = FormDialog.Combo(new[] { new Opt("x86-64-v2-AES", "x86-64-v2-AES (default, migratable)"), new Opt("host", "host (fastest, same-CPU nodes only)"), new Opt("kvm64", "kvm64 (oldest, most compatible)") });
        var mem = FormDialog.Number(2048, 64, 4 * 1024 * 1024, 512);
        var storage = new ComboBox { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
        var size = FormDialog.Number(32, 1, 65536, 8);
        var bridge = new ComboBox { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
        var agent = FormDialog.Check("QEMU guest agent (install qemu-guest-agent in the VM)", true);
        var display = FormDialog.Combo(DisplayOptions());
        display.SelectedIndex = 1;
        var start = FormDialog.Check("Start after creating");

        f.Row("Node", node);
        f.Row("VM ID", id);
        f.Row("Name", name);
        f.Header("OS");
        f.Row("Guest OS", os);
        f.Row("ISO image", iso);
        f.Row("Firmware", bios);
        f.Header("Hardware");
        f.Row("CPU cores", cores);
        f.Row("Sockets", sockets);
        f.Row("CPU type", cpu);
        f.Row("Memory (MiB)", mem);
        f.Row("Disk storage", storage);
        f.Row("Disk size (GiB)", size);
        f.Row("Network bridge", bridge);
        f.Row("Display", display, "VirtIO-GPU lets you pick the resolution from the console (Linux guests, Windows with the VirtIO GPU driver).");
        f.Add(agent);
        f.Add(start);

        async Task LoadNode()
        {
            var n = node.SelectedItem as string ?? ctx.Node;
            var isos = await Contents(api, n, "iso");
            iso.ItemsSource = new object[] { "(no CD / DVD)" }.Concat(isos).ToList();
            iso.SelectedIndex = isos.Count > 0 ? 1 : 0;
            var st = await Storages(api, n, "images");
            storage.ItemsSource = st; storage.SelectedItem = st.FirstOrDefault(s => s.Storage == "local-lvm") ?? st.FirstOrDefault();
            var br = await api.GetBridgesAsync(n);
            bridge.ItemsSource = br; bridge.SelectedItem = br.FirstOrDefault();
        }
        node.SelectionChanged += async (_, _) => await LoadNode();
        os.SelectionChanged += (_, _) => { if (os.SelectedItem is Opt { Value: "win11" }) bios.SelectedIndex = 1; };
        await LoadNode();

        f.Validate = () => Task.FromResult(CheckId(id, ctx) ??
            (string.IsNullOrWhiteSpace(name.Text) || !ValidName(name.Text.Trim()) ? "Enter a name: letters, digits, '-' and '.'." : null) ??
            (storage.SelectedItem is null ? "No storage for VM disks on this node." : null));
        if (!await f.ShowAsync(owner)) return null;

        var n = (string)node.SelectedItem!;
        var st = ((NodeStorage)storage.SelectedItem!).Storage;
        var osv = ((Opt)os.SelectedItem!).Value;
        var uefi = ((Opt)bios.SelectedItem!).Value == "ovmf";
        var form = new Dictionary<string, string>
        {
            ["vmid"] = FormDialog.Int(id).ToString(),
            ["name"] = name.Text!.Trim(),
            ["ostype"] = osv,
            ["cores"] = FormDialog.Int(cores).ToString(),
            ["sockets"] = FormDialog.Int(sockets).ToString(),
            ["cpu"] = ((Opt)cpu.SelectedItem!).Value,
            ["memory"] = FormDialog.Int(mem).ToString(),
            ["scsihw"] = "virtio-scsi-single",
            ["scsi0"] = $"{st}:{FormDialog.Int(size)},iothread=1",
            ["ide2"] = iso.SelectedItem is StorageItem i ? $"{i.VolId},media=cdrom" : "none,media=cdrom",
            ["net0"] = $"virtio,bridge={bridge.SelectedItem ?? "vmbr0"},firewall=1",
            ["boot"] = "order=scsi0;ide2;net0",
            ["bios"] = uefi ? "ovmf" : "seabios",
        };
        if (uefi) { form["machine"] = "q35"; form["efidisk0"] = $"{st}:1,efitype=4m,pre-enrolled-keys=1"; }
        if (osv == "win11") form["tpmstate0"] = $"{st}:1,version=v2.0";
        if (agent.IsChecked == true) form["agent"] = "1";
        if (display.SelectedItem is Opt { Value.Length: > 0 } dv) form["vga"] = dv.Value;
        if (start.IsChecked == true) form["start"] = "1";
        return new GuestOperation($"Create VM {form["vmid"]}", () => api.CreateGuestAsync(n, "qemu", form));
    }

    // ------------------------------------------------------------ create CT

    private static async Task<GuestOperation?> CreateCtAsync(Visual owner, ProxmoxClient api, GuestFormContext ctx)
    {
        var f = new FormDialog("Create container", "Create");
        var node = FormDialog.Combo(ctx.Nodes, ctx.Node);
        var id = FormDialog.Number(await api.GetNextIdAsync(), 100, 999999999);
        var host = FormDialog.Text("", "e.g. pihole");
        var pass = new TextBox { PasswordChar = '•', Watermark = "root password (5+ characters)" };
        var pass2 = new TextBox { PasswordChar = '•', Watermark = "repeat password" };
        var key = FormDialog.Text("", "optional: ssh-ed25519 AAAA… you@pc");
        var tmpl = new ComboBox { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
        var storage = new ComboBox { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
        var size = FormDialog.Number(8, 1, 65536, 4);
        var cores = FormDialog.Number(1, 1, 512);
        var mem = FormDialog.Number(512, 16, 4 * 1024 * 1024, 256);
        var swap = FormDialog.Number(512, 0, 4 * 1024 * 1024, 256);
        var bridge = new ComboBox { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
        var ip = FormDialog.Text("dhcp", "dhcp, or 192.168.1.50/24");
        var gw = FormDialog.Text("", "gateway for a static IP, e.g. 192.168.1.1");
        var unpriv = FormDialog.Check("Unprivileged container (recommended)", true);
        var nesting = FormDialog.Check("Nesting (needed for Docker and newer systemd)", true);
        var start = FormDialog.Check("Start after creating");

        f.Row("Node", node);
        f.Row("CT ID", id);
        f.Row("Hostname", host);
        f.Row("Password", pass);
        f.Row("Confirm", pass2);
        f.Row("SSH public key", key);
        f.Header("Template and disk");
        f.Row("Template", tmpl);
        f.Row("Storage", storage);
        f.Row("Disk size (GiB)", size);
        f.Header("Resources");
        f.Row("CPU cores", cores);
        f.Row("Memory (MiB)", mem);
        f.Row("Swap (MiB)", swap);
        f.Header("Network (eth0)");
        f.Row("Bridge", bridge);
        f.Row("IPv4", ip);
        f.Row("Gateway", gw);
        f.Add(unpriv);
        f.Add(nesting);
        f.Add(start);

        async Task LoadNode()
        {
            var n = node.SelectedItem as string ?? ctx.Node;
            var t = await Contents(api, n, "vztmpl");
            tmpl.ItemsSource = t; tmpl.SelectedItem = t.FirstOrDefault();
            var st = await Storages(api, n, "rootdir");
            storage.ItemsSource = st; storage.SelectedItem = st.FirstOrDefault(s => s.Storage == "local-lvm") ?? st.FirstOrDefault();
            var br = await api.GetBridgesAsync(n);
            bridge.ItemsSource = br; bridge.SelectedItem = br.FirstOrDefault();
            f.Note(t.Count == 0 ? "No container templates on this node. Download one in the Proxmox web UI (local › CT Templates › Templates) first." : "");
        }
        node.SelectionChanged += async (_, _) => await LoadNode();
        await LoadNode();

        f.Validate = () =>
        {
            var ipText = ip.Text?.Trim() ?? "";
            return Task.FromResult(CheckId(id, ctx) ??
                (string.IsNullOrWhiteSpace(host.Text) || !ValidName(host.Text.Trim()) ? "Enter a hostname: letters, digits, '-' and '.'." : null) ??
                ((pass.Text?.Length ?? 0) < 5 ? "The password needs at least 5 characters." : null) ??
                (pass.Text != pass2.Text ? "The passwords don't match." : null) ??
                (tmpl.SelectedItem is null ? "Pick a template." : null) ??
                (storage.SelectedItem is null ? "No storage for containers on this node." : null) ??
                (ipText != "dhcp" && !Regex.IsMatch(ipText, @"^\d+\.\d+\.\d+\.\d+/\d+$") ? "IPv4: type dhcp, or an address with prefix like 192.168.1.50/24." : null));
        };
        if (!await f.ShowAsync(owner)) return null;

        var n = (string)node.SelectedItem!;
        var ipv = ip.Text!.Trim();
        var net = $"name=eth0,bridge={bridge.SelectedItem ?? "vmbr0"},firewall=1,ip={ipv}";
        if (ipv != "dhcp" && !string.IsNullOrWhiteSpace(gw.Text)) net += $",gw={gw.Text.Trim()}";
        var form = new Dictionary<string, string>
        {
            ["vmid"] = FormDialog.Int(id).ToString(),
            ["hostname"] = host.Text!.Trim(),
            ["password"] = pass.Text!,
            ["ostemplate"] = ((StorageItem)tmpl.SelectedItem!).VolId,
            ["rootfs"] = $"{((NodeStorage)storage.SelectedItem!).Storage}:{FormDialog.Int(size)}",
            ["cores"] = FormDialog.Int(cores).ToString(),
            ["memory"] = FormDialog.Int(mem).ToString(),
            ["swap"] = FormDialog.Int(swap).ToString(),
            ["net0"] = net,
            ["unprivileged"] = unpriv.IsChecked == true ? "1" : "0",
        };
        if (nesting.IsChecked == true) form["features"] = "nesting=1";
        if (!string.IsNullOrWhiteSpace(key.Text)) form["ssh-public-keys"] = key.Text.Trim();
        if (start.IsChecked == true) form["start"] = "1";
        return new GuestOperation($"Create CT {form["vmid"]}", () => api.CreateGuestAsync(n, "lxc", form));
    }

    // ------------------------------------------------------------ clone

    private static async Task<GuestOperation?> CloneAsync(Visual owner, ProxmoxClient api, GuestFormContext ctx)
    {
        if (ctx.Guest is not { Node: { } src } g) return null;
        var f = new FormDialog($"Clone {g.KindText.ToLower()} {g.VmId} ({g.Name})", "Clone");
        var id = FormDialog.Number(await api.GetNextIdAsync(), 100, 999999999);
        var name = FormDialog.Text(g.IsTemplate ? "" : g.Name + "-clone", "name of the copy");
        var target = FormDialog.Combo(ctx.Nodes, src);
        var mode = FormDialog.Combo(g.IsTemplate
            ? new[] { new Opt("0", "Linked clone (fast, shares the template's disk)"), new Opt("1", "Full clone (independent copy)") }
            : new[] { new Opt("1", "Full clone (independent copy)") });
        var storage = new ComboBox { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
        f.Row("New ID", id);
        f.Row(g.IsQemu ? "Name" : "Hostname", name);
        f.Row("Target node", target);
        f.Row("Mode", mode);
        f.Row("Target storage", storage);
        async Task LoadStorages()
        {
            var st = await Storages(api, target.SelectedItem as string ?? src, g.IsQemu ? "images" : "rootdir");
            storage.ItemsSource = new object[] { "Same as source" }.Concat(st).ToList();
            storage.SelectedIndex = 0;
        }
        target.SelectionChanged += async (_, _) => await LoadStorages();
        await LoadStorages();
        f.Note(g.IsRunning && !g.IsTemplate ? "The source keeps running; the copy is taken from its current disk state." : "");
        f.Validate = () => Task.FromResult(CheckId(id, ctx) ??
            (string.IsNullOrWhiteSpace(name.Text) || !ValidName(name.Text.Trim()) ? "Enter a name: letters, digits, '-' and '.'." : null) ??
            (((Opt)mode.SelectedItem!).Value == "0" && storage.SelectedItem is NodeStorage ? "A linked clone stays on the template's storage. Pick 'Same as source'." : null));
        if (!await f.ShowAsync(owner)) return null;

        var form = new Dictionary<string, string>
        {
            ["newid"] = FormDialog.Int(id).ToString(),
            [g.IsQemu ? "name" : "hostname"] = name.Text!.Trim(),
            ["full"] = ((Opt)mode.SelectedItem!).Value,
        };
        if (target.SelectedItem is string t && t != src) form["target"] = t;
        if (storage.SelectedItem is NodeStorage s) form["storage"] = s.Storage;
        return new GuestOperation($"Clone {g.VmId} → {form["newid"]}", () => api.CloneAsync(src, g.ApiType, g.VmId, form));
    }

    // ------------------------------------------------------------ migrate

    private static async Task<GuestOperation?> MigrateAsync(Visual owner, ProxmoxClient api, GuestFormContext ctx)
    {
        if (ctx.Guest is not { Node: { } src } g) return null;
        var others = ctx.Nodes.Where(n => n != src).ToList();
        if (others.Count == 0)
        {
            var f0 = new FormDialog("Migrate", "OK");
            f0.Note("This cluster has only one node, so there's nowhere to migrate to.");
            await f0.ShowAsync(owner);
            return null;
        }
        var f = new FormDialog($"Migrate {g.KindText.ToLower()} {g.VmId} ({g.Name})", "Migrate");
        var target = FormDialog.Combo(others);
        var online = FormDialog.Check(g.IsQemu ? "Live migration (keeps the VM running)" : "Restart mode (stop, move, start again)", g.IsRunning);
        online.IsEnabled = g.IsRunning;
        var local = FormDialog.Check("Copy local disks too (needed unless the disks are on shared storage)", true);
        local.IsVisible = g.IsQemu;
        var storage = new ComboBox { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
        f.Row("From", new TextBlock { Text = src });
        f.Row("To node", target);
        f.Add(online);
        f.Add(local);
        f.Row("Target storage", storage);
        async Task LoadStorages()
        {
            var st = await Storages(api, target.SelectedItem as string ?? others[0], g.IsQemu ? "images" : "rootdir");
            storage.ItemsSource = new object[] { "Same storage name" }.Concat(st).ToList();
            storage.SelectedIndex = 0;
        }
        target.SelectionChanged += async (_, _) => await LoadStorages();
        await LoadStorages();
        f.Note(g.IsRunning
            ? g.IsQemu ? "Live migration copies memory while the VM runs; it pauses only for a moment at the end." : "A running container is stopped, moved and started again."
            : "The guest is stopped, so only its configuration and disks move.");
        if (!await f.ShowAsync(owner)) return null;

        var to = (string)target.SelectedItem!;
        var form = new Dictionary<string, string> { ["target"] = to };
        if (g.IsRunning && online.IsChecked == true) form[g.IsQemu ? "online" : "restart"] = "1";
        if (g.IsQemu && local.IsChecked == true) form["with-local-disks"] = "1";
        if (storage.SelectedItem is NodeStorage s) form[g.IsQemu ? "targetstorage" : "target-storage"] = s.Storage;
        return new GuestOperation($"Migrate {g.VmId} → {to}", () => api.MigrateAsync(src, g.ApiType, g.VmId, form));
    }

    // ------------------------------------------------------------ backup

    private static async Task<GuestOperation?> BackupAsync(Visual owner, ProxmoxClient api, GuestFormContext ctx)
    {
        if (ctx.Guest is not { Node: { } node } g) return null;
        var f = new FormDialog($"Back up {g.KindText.ToLower()} {g.VmId} ({g.Name})", "Back up now");
        var st = await Storages(api, node, "backup");
        var storage = FormDialog.Combo(st, st.FirstOrDefault(s => s.Shared == 1) ?? st.FirstOrDefault());
        var mode = FormDialog.Combo(new[]
        {
            new Opt("snapshot", "Snapshot (no downtime)"),
            new Opt("suspend", "Suspend (short pause)"),
            new Opt("stop", "Stop (shut down during the backup, most consistent)"),
        });
        var comp = FormDialog.Combo(new[] { new Opt("zstd", "ZSTD (fast and small)"), new Opt("lzo", "LZO (fastest)"), new Opt("gzip", "GZIP (smallest, slow)"), new Opt("0", "None") });
        var notes = FormDialog.Text("{{guestname}}", "notes, e.g. {{guestname}} before upgrade");
        var prot = FormDialog.Check("Protected (can't be removed by retention or by accident)");
        f.Row("Storage", storage);
        f.Row("Mode", mode);
        f.Row("Compression", comp);
        f.Row("Notes", notes);
        f.Add(prot);
        if (st.Count == 0) f.Note("No storage on this node accepts backups. Add one (Datacenter › Storage) with content 'VZDump backup file'.");
        f.Validate = () => Task.FromResult(storage.SelectedItem is null ? "Pick a backup storage." : null);
        if (!await f.ShowAsync(owner)) return null;

        var form = new Dictionary<string, string>
        {
            ["vmid"] = g.VmId.ToString(),
            ["storage"] = ((NodeStorage)storage.SelectedItem!).Storage,
            ["mode"] = ((Opt)mode.SelectedItem!).Value,
            ["compress"] = ((Opt)comp.SelectedItem!).Value,
        };
        if (!string.IsNullOrWhiteSpace(notes.Text)) form["notes-template"] = notes.Text.Trim();
        if (prot.IsChecked == true) form["protected"] = "1";
        return new GuestOperation($"Backup {g.VmId}", () => api.BackupAsync(node, form));
    }

    // ------------------------------------------------------------ restore

    private static async Task<GuestOperation?> RestoreAsync(Visual owner, ProxmoxClient api, GuestFormContext ctx)
    {
        var f = new FormDialog("Restore backup", "Restore");
        var node = FormDialog.Combo(ctx.Nodes, ctx.Guest?.Node ?? ctx.Node);
        var backup = new ComboBox { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
        var next = await api.GetNextIdAsync();
        var id = FormDialog.Number(next, 100, 999999999);
        var storage = new ComboBox { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
        var overwrite = FormDialog.Check("Overwrite the existing guest with this ID (its disks are replaced)");
        var unique = FormDialog.Check("New MAC addresses (use when the original still runs)", true);
        var start = FormDialog.Check("Start after restoring");
        var info = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontSize = 12, Foreground = Avalonia.Media.Brushes.Gray };

        f.Row("Node", node);
        f.Row("Backup", backup);
        f.Add(info);
        f.Row("Restore as ID", id);
        f.Add(overwrite);
        f.Row("Target storage", storage);
        f.Add(unique);
        f.Add(start);

        void Sync()
        {
            if (backup.SelectedItem is not StorageItem b) { info.Text = ""; return; }
            info.Text = $"{b.KindText} {b.VmId} · {b.TimeText} · {b.SizeText} on {b.Storage}" + (string.IsNullOrEmpty(b.Notes) ? "" : $" · {b.Notes}");
            var exists = FormDialog.Int(id) is var v && ctx.UsedIds.Contains(v);
            overwrite.IsVisible = exists;
        }
        async Task LoadNode()
        {
            var n = node.SelectedItem as string ?? ctx.Node;
            var list = ctx.Backup is { } pre ? new List<StorageItem> { pre } : await api.GetBackupsAsync(n, ctx.Guest?.VmId);
            backup.ItemsSource = list;
            backup.SelectedItem = list.FirstOrDefault();
            await LoadStorage();
        }
        async Task LoadStorage()
        {
            var n = node.SelectedItem as string ?? ctx.Node;
            var lxc = backup.SelectedItem is StorageItem { GuestType: "lxc" };
            var st = await Storages(api, n, lxc ? "rootdir" : "images");
            storage.ItemsSource = new object[] { "From the backup" }.Concat(st).ToList();
            storage.SelectedIndex = 0;
            Sync();
        }
        node.SelectionChanged += async (_, _) => await LoadNode();
        backup.SelectionChanged += async (_, _) =>
        {
            if (backup.SelectedItem is StorageItem b && b.VmId is int vid && ctx.Guest is null && !ctx.UsedIds.Contains(vid)) id.Value = vid;
            await LoadStorage();
        };
        id.ValueChanged += (_, _) => Sync();
        if (ctx.Guest is { } g0) id.Value = g0.VmId;
        await LoadNode();

        f.Validate = () =>
        {
            if (backup.SelectedItem is not StorageItem) return Task.FromResult<string?>("No backup to restore on this node.");
            var v = FormDialog.Int(id);
            if (v < 100) return Task.FromResult<string?>("VM IDs start at 100.");
            if (ctx.UsedIds.Contains(v))
            {
                if (overwrite.IsChecked != true) return Task.FromResult<string?>($"ID {v} exists. Tick 'Overwrite' or pick a free ID ({next} is free).");
                if (ctx.RunningIds.Contains(v)) return Task.FromResult<string?>($"Guest {v} is running. Stop it before overwriting it.");
            }
            return Task.FromResult<string?>(null);
        };
        if (!await f.ShowAsync(owner)) return null;

        var b = (StorageItem)backup.SelectedItem!;
        var nn = (string)node.SelectedItem!;
        var vmid = FormDialog.Int(id);
        var form = new Dictionary<string, string> { ["vmid"] = vmid.ToString() };
        if (b.GuestType == "lxc") { form["ostemplate"] = b.VolId; form["restore"] = "1"; }
        else form["archive"] = b.VolId;
        if (storage.SelectedItem is NodeStorage s) form["storage"] = s.Storage;
        if (ctx.UsedIds.Contains(vmid)) form["force"] = "1";
        if (unique.IsChecked == true) form["unique"] = "1";
        if (start.IsChecked == true) form["start"] = "1";
        return new GuestOperation($"Restore {b.FileName} → {vmid}", () => api.CreateGuestAsync(nn, b.GuestType, form));
    }

    // ------------------------------------------------------------ hardware

    private static readonly Regex DiskKey = new(@"^(scsi|virtio|sata|ide)\d+$|^rootfs$|^mp\d+$");

    private static async Task<GuestOperation?> EditHardwareAsync(Visual owner, ProxmoxClient api, GuestFormContext ctx)
    {
        if (ctx.Guest is not { Node: { } node } g) return null;
        var cfg = await api.GetGuestConfigMapAsync(node, g.ApiType, g.VmId);
        string C(string k, string d = "") => cfg.TryGetValue(k, out var v) ? v : d;
        int I(string k, int d) => int.TryParse(C(k), out var v) ? v : d;

        var f = new FormDialog($"Hardware: {g.KindText.ToLower()} {g.VmId} ({g.Name})", "Apply", 560);
        var name = FormDialog.Text(g.IsQemu ? C("name") : C("hostname"));
        var cores = FormDialog.Number(I("cores", 1), 1, 512);
        var sockets = FormDialog.Number(I("sockets", 1), 1, 4);
        var cpuType = FormDialog.Text(C("cpu", "x86-64-v2-AES"), "x86-64-v2-AES, host, …");
        var mem = FormDialog.Number(I("memory", 512), 16, 4 * 1024 * 1024, 256);
        var balloon = FormDialog.Number(I("balloon", I("memory", 512)), 0, 4 * 1024 * 1024, 256);
        var swap = FormDialog.Number(I("swap", 512), 0, 4 * 1024 * 1024, 256);
        var onboot = FormDialog.Check("Start at boot", C("onboot") == "1");
        var agent = FormDialog.Check("QEMU guest agent", C("agent").StartsWith("1") || C("agent").Contains("enabled=1"));
        var bridges = await api.GetBridgesAsync(node);
        var netKey = cfg.Keys.Where(k => Regex.IsMatch(k, @"^net\d+$")).OrderBy(k => k).FirstOrDefault();
        var curBridge = netKey is null ? null : Regex.Match(C(netKey), @"bridge=([^,]+)").Groups[1].Value;
        var bridge = FormDialog.Combo(bridges, curBridge);
        var displayOpts = DisplayOptions();
        var curVga = C("vga").Split(',')[0];
        var display = FormDialog.Combo(displayOpts, displayOpts.FirstOrDefault(o => o.Value == curVga) ?? displayOpts[0]);
        ComboBox? iso = null;
        var cdKey = cfg.Keys.FirstOrDefault(k => C(k).Contains("media=cdrom"));

        f.Row(g.IsQemu ? "Name" : "Hostname", name);
        f.Header("CPU and memory");
        f.Row("Cores", cores);
        if (g.IsQemu) { f.Row("Sockets", sockets); f.Row("CPU type", cpuType); }
        f.Row("Memory (MiB)", mem);
        if (g.IsQemu) f.Row("Min. memory (MiB)", balloon, "Ballooning: the VM can give memory back down to this. Set it equal to Memory to turn ballooning off, 0 to disable the balloon device.");
        else f.Row("Swap (MiB)", swap);
        f.Add(onboot);
        if (g.IsQemu)
        {
            f.Add(agent);
            f.Header("Display");
            f.Row("Graphics", display, "Pick VirtIO-GPU to change the VM's resolution from the console. Takes effect after the VM is stopped and started.");
        }

        if (g.IsQemu && cdKey is not null)
        {
            var isos = await Contents(api, node, "iso");
            iso = new ComboBox { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, ItemsSource = new object[] { "(empty drive)" }.Concat(isos).ToList() };
            var curIso = C(cdKey).Split(',')[0];
            iso.SelectedItem = isos.FirstOrDefault(i => i.VolId == curIso) ?? (object)"(empty drive)";
            f.Header("CD / DVD");
            f.Row($"ISO ({cdKey})", iso);
        }

        if (netKey is not null)
        {
            f.Header("Network");
            f.Row($"Bridge ({netKey})", bridge);
        }

        f.Header("Disks: grow");
        var grow = new List<(string Key, NumericUpDown Box)>();
        foreach (var k in cfg.Keys.Where(k => DiskKey.IsMatch(k) && !C(k).Contains("media=cdrom")).OrderBy(k => k))
        {
            var sz = Regex.Match(C(k), @"size=([^,]+)").Groups[1].Value;
            var box = FormDialog.Number(0, 0, 65536, 8);
            f.Row($"{k} ({(sz.Length > 0 ? sz : "?")})", box, "GiB to add. Disks can only grow; the file system inside must be grown too (most cloud images do it at boot).");
            grow.Add((k, box));
        }
        f.Header(g.IsQemu ? "Add a disk" : "Add a mount point");
        var st = await Storages(api, node, g.IsQemu ? "images" : "rootdir");
        var newStorage = FormDialog.Combo(st, st.FirstOrDefault(s => s.Storage == "local-lvm") ?? st.FirstOrDefault());
        var newSize = FormDialog.Number(0, 0, 65536, 8);
        var mpPath = FormDialog.Text("/mnt/data", "path inside the container");
        f.Row("Storage", newStorage);
        f.Row("Size (GiB, 0 = none)", newSize);
        if (!g.IsQemu) f.Row("Mount path", mpPath);

        f.Note(g.IsRunning ? "The guest is running: some changes (CPU type, sockets, a smaller memory size) apply after its next restart." : "");
        f.Validate = () => Task.FromResult(string.IsNullOrWhiteSpace(name.Text) || !ValidName(name.Text.Trim()) ? "Enter a valid name." : null);
        if (!await f.ShowAsync(owner)) return null;

        var set = new Dictionary<string, string>();
        void Put(string k, string v) { if (C(k) != v) set[k] = v; }
        Put(g.IsQemu ? "name" : "hostname", name.Text!.Trim());
        Put("cores", FormDialog.Int(cores).ToString());
        Put("memory", FormDialog.Int(mem).ToString());
        Put("onboot", onboot.IsChecked == true ? "1" : "0");
        if (g.IsQemu)
        {
            Put("sockets", FormDialog.Int(sockets).ToString());
            if (!string.IsNullOrWhiteSpace(cpuType.Text)) Put("cpu", cpuType.Text.Trim());
            var bal = FormDialog.Int(balloon);
            if (bal == FormDialog.Int(mem)) { if (cfg.ContainsKey("balloon")) set["delete"] = "balloon"; }
            else Put("balloon", bal.ToString());
            var wasAgent = C("agent").StartsWith("1") || C("agent").Contains("enabled=1");
            if (wasAgent != (agent.IsChecked == true)) set["agent"] = agent.IsChecked == true ? "1" : "0";
            if (display.SelectedItem is Opt d && d.Value != curVga)
            {
                if (d.Value.Length == 0) set["delete"] = set.TryGetValue("delete", out var del) ? del + ",vga" : "vga";
                else set["vga"] = d.Value;
            }
            if (iso is not null && cdKey is not null)
                Put(cdKey, iso.SelectedItem is StorageItem si ? $"{si.VolId},media=cdrom" : "none,media=cdrom");
        }
        else Put("swap", FormDialog.Int(swap).ToString());
        if (netKey is not null && bridge.SelectedItem is string br && br != curBridge && curBridge is not null)
            set[netKey] = Regex.Replace(C(netKey), @"bridge=[^,]+", "bridge=" + br);
        var add = FormDialog.Int(newSize);
        if (add > 0 && newStorage.SelectedItem is NodeStorage ns)
        {
            if (g.IsQemu)
            {
                var idx = Enumerable.Range(0, 31).First(i => !cfg.ContainsKey($"scsi{i}"));
                set[$"scsi{idx}"] = $"{ns.Storage}:{add},iothread=1";
            }
            else
            {
                var idx = Enumerable.Range(0, 256).First(i => !cfg.ContainsKey($"mp{i}"));
                set[$"mp{idx}"] = $"{ns.Storage}:{add},mp={mpPath.Text?.Trim()}";
            }
        }
        if (set.Count > 0 && cfg.TryGetValue("digest", out var digest)) set["digest"] = digest;
        var resizes = grow.Where(x => FormDialog.Int(x.Box) > 0).Select(x => (x.Key, Size: $"+{FormDialog.Int(x.Box)}G")).ToList();
        if (set.Count == 0 && resizes.Count == 0) return null;

        return new GuestOperation($"Hardware {g.VmId}", async () =>
        {
            string? last = null;
            if (set.Count > 0) last = await api.SetGuestConfigAsync(node, g.ApiType, g.VmId, set);
            foreach (var (k, s) in resizes) last = await api.ResizeDiskAsync(node, g.ApiType, g.VmId, k, s) ?? last;
            return last;
        });
    }
}
