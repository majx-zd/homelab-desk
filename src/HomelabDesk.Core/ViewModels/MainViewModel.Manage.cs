using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProxmoxDesk.Api;

namespace ProxmoxDesk.ViewModels;

/// <summary>Create / clone / migrate / backup / restore / hardware, plus the Backups, Firewall, HA, Replication and Ceph tabs.</summary>
public partial class MainViewModel
{
    public const int TabBackups = 5, TabFirewall = 6, TabHa = 7, TabReplication = 8, TabCeph = 9;

    private ClusterViewModel? _cluster;
    public ClusterViewModel Cluster => _cluster ??= new ClusterViewModel(_client, _dialogs,
        () => _items.Values.Where(v => v.IsGuest).ToList(), OnlineNodes, s => StatusMessage = s, RefreshAsync);

    public ObservableCollection<StorageItem> Backups { get; } = new();
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasBackup))] private StorageItem? _selectedBackup;
    [ObservableProperty] private string _backupsMessage = "";
    public bool HasBackup => SelectedBackup is not null;

    private IReadOnlyList<string> OnlineNodes() =>
        _items.Values.Where(v => v.IsNode && v.IsRunning).Select(v => v.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();

    private GuestFormContext FormContext(ResourceViewModel? guest = null, StorageItem? backup = null)
    {
        var nodes = OnlineNodes();
        var node = guest?.Node ?? (SelectedItem is { IsNode: true } n ? n.Name : SelectedItem?.Node) ?? nodes.FirstOrDefault() ?? "";
        var guests = _items.Values.Where(v => v.IsGuest).ToList();
        return new GuestFormContext(node, nodes, guest, backup,
            guests.Select(g => g.VmId).ToHashSet(), guests.Where(g => g.IsRunning).Select(g => g.VmId).ToHashSet());
    }

    private async Task RunFormAsync(GuestForm kind, ResourceViewModel? guest = null, StorageItem? backup = null)
    {
        GuestOperation? op;
        try { op = await _dialogs.GuestFormAsync(kind, _client, FormContext(guest, backup)); }
        catch (Exception ex) { await _dialogs.ShowTextAsync("Couldn't open the form", ex.Message); return; }
        if (op is null) return;
        await RunTaskAsync(op.Label, op.Run);
        if (kind is GuestForm.EditHardware && SelectedItem is { } sel) _ = LoadDetailsAsync(sel);
        if (kind is GuestForm.Backup or GuestForm.Restore) _ = ReloadBackupsLaterAsync();
    }

    [RelayCommand] private Task CreateVm() => RunFormAsync(GuestForm.CreateVm);
    [RelayCommand] private Task CreateCt() => RunFormAsync(GuestForm.CreateCt);
    [RelayCommand] private Task RestoreBackup() => RunFormAsync(GuestForm.Restore, SelectedItem is { IsGuest: true } g ? g : null, SelectedItem is { IsGuest: true } ? SelectedBackup : null);
    [RelayCommand] private Task CloneGuest() => SelectedItem is { IsGuest: true } g ? RunFormAsync(GuestForm.Clone, g) : Task.CompletedTask;
    [RelayCommand] private Task MigrateGuest() => SelectedItem is { IsGuest: true } g ? RunFormAsync(GuestForm.Migrate, g) : Task.CompletedTask;
    [RelayCommand] private Task BackupGuest() => SelectedItem is { IsGuest: true, IsTemplate: false } g ? RunFormAsync(GuestForm.Backup, g) : Task.CompletedTask;
    [RelayCommand] private Task EditHardware() => SelectedItem is { IsGuest: true } g ? RunFormAsync(GuestForm.EditHardware, g) : Task.CompletedTask;

    [RelayCommand]
    private async Task DeleteGuest()
    {
        if (SelectedItem is not { IsGuest: true, Node: { } node } g) return;
        if (g.IsRunning) { await _dialogs.ShowTextAsync("Delete", $"Stop {g.Name} first. Running guests can't be deleted."); return; }
        if (!await _dialogs.ConfirmAsync("Delete " + g.KindText.ToLower(),
                $"Permanently delete {g.KindText.ToLower()} {g.VmId} ({g.Name}) and all its disks?\n\nBackups are kept. This can't be undone.", "Delete for good"))
            return;
        await RunTaskAsync($"Delete {g.VmId}", () => _client.DeleteAsync($"nodes/{node}/{g.ApiType}/{g.VmId}",
            new Dictionary<string, string> { ["purge"] = "1", ["destroy-unreferenced-disks"] = "1" }));
    }

    [RelayCommand]
    private async Task DeleteBackup()
    {
        if (SelectedBackup is not { } b || (SelectedItem?.Node ?? OnlineNodes().FirstOrDefault()) is not { } node) return;
        if (b.Protected == 1) { await _dialogs.ShowTextAsync("Delete backup", "This backup is protected. Remove the protection in the Proxmox web UI first."); return; }
        if (!await _dialogs.ConfirmAsync("Delete backup", $"Delete backup {b.FileName} ({b.SizeText}) from {b.Storage}?", "Delete")) return;
        await RunTaskAsync("Delete backup", () => _client.DeleteVolumeAsync(node, b.Storage, b.VolId));
        await LoadBackupsAsync();
    }

    [RelayCommand]
    private Task ReloadBackups() => LoadBackupsAsync();

    private async Task LoadBackupsAsync()
    {
        var item = SelectedItem;
        if (item is not { IsGuest: true, Node: { } node }) { Backups.Clear(); return; }
        try
        {
            var list = await _client.GetBackupsAsync(node, item.VmId);
            if (!ReferenceEquals(item, SelectedItem)) return;
            Backups.Clear();
            foreach (var b in list) Backups.Add(b);
            BackupsMessage = list.Count == 0 ? "No backups of this guest yet. Press 'Back up now'." : "";
        }
        catch (Exception ex) { Backups.Clear(); BackupsMessage = "Couldn't list backups: " + ex.Message; }
    }

    private async Task ReloadBackupsLaterAsync()
    {
        for (int i = 0; i < 6; i++)
        {
            await Task.Delay(2000);
            await LoadBackupsAsync();
            if (!Tasks.Any(t => t.IsRunning && t.Type is "vzdump" or "qmrestore" or "vzrestore")) break;
        }
    }

    /// <summary>Loads the data of the tab that just became visible.</summary>
    partial void OnSelectedTabChanged(int value) => _ = LoadTabAsync(value);

    private async Task LoadTabAsync(int tab)
    {
        var item = SelectedItem;
        switch (tab)
        {
            case TabBackups: await LoadBackupsAsync(); break;
            case TabFirewall when item is not null && !item.IsStorage:
                await Cluster.LoadFirewallAsync(item.IsDatacenter ? "cluster" : item.IsNode ? $"nodes/{item.Name}" : ProxmoxClient.GuestPath(item.Node!, item.ApiType, item.VmId));
                break;
            case TabHa: await Cluster.LoadHaAsync(); break;
            case TabReplication: await Cluster.LoadReplicationAsync(); break;
            case TabCeph: await Cluster.LoadCephAsync(); break;
        }
    }
}
