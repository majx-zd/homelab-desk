namespace ProxmoxDesk.ViewModels;

public sealed record SshTarget(string User, string Host, int Port);

public sealed record SnapshotRequest(string Name, string? Description, bool IncludeRam);

/// <summary>UI services the view models need from the window (implemented in Views/Dialogs.cs).</summary>
public interface IDialogs
{
    Task<bool> ConfirmAsync(string title, string message, string confirmText = "OK");
    Task<SnapshotRequest?> PromptSnapshotAsync(bool canIncludeRam);
    Task ShowTextAsync(string title, string text);
    /// <summary>Asks for SSH user, host and port (prefilled). Null if cancelled.</summary>
    Task<SshTarget?> PromptSshAsync(string title, SshTarget suggested, string? note);
    Task<string?> GetClipboardTextAsync();
    Task SetClipboardTextAsync(string text);
    /// <summary>Add (existing = null) or edit a homelab service. Returns the new config, or null if cancelled.</summary>
    Task<Services.Homelab.ServiceConfig?> EditServiceAsync(Services.Homelab.ServiceConfig? existing);
    /// <summary>Lets the user pick size, sections and order for a homelab tile (applied live). True if kept.</summary>
    Task<bool> CustomizeTileAsync(ServiceTileViewModel tile);
    /// <summary>Opens (or focuses) the live status window for a homelab service.</summary>
    void ShowStatusWindow(ServiceTileViewModel tile);
    /// <summary>Shows a create / clone / migrate / backup / restore / hardware form.</summary>
    Task<GuestOperation?> GuestFormAsync(GuestForm kind, Api.ProxmoxClient api, GuestFormContext ctx);
    /// <summary>Generic form for firewall rules, HA resources and replication jobs.</summary>
    Task<Dictionary<string, string>?> ClusterFormAsync(ClusterForm kind, ClusterFormContext ctx);
}

public enum GuestForm { CreateVm, CreateCt, Clone, Migrate, Backup, Restore, EditHardware }

/// <summary>What a guest form needs: the current node, all online nodes, the guest (or backup) it is about, and the IDs in use.</summary>
public sealed record GuestFormContext(string Node, IReadOnlyList<string> Nodes, ResourceViewModel? Guest, Api.StorageItem? Backup,
    IReadOnlySet<int> UsedIds, IReadOnlySet<int> RunningIds);

/// <summary>Work a form produced: a label for the status line and the API call(s), returning a task UPID if one was started.</summary>
public sealed record GuestOperation(string Label, Func<Task<string?>> Run);

public enum ClusterForm { FirewallRule, HaResource, ReplicationJob }

public sealed record GuestRef(int Id, string Name, string Node, string Type)
{
    public override string ToString() => $"{Id} ({Name}) on {Node}";
}

/// <summary>Existing item (null = add), nodes, groups (firewall security groups or HA groups) and guests to pick from.</summary>
public sealed record ClusterFormContext(object? Existing, IReadOnlyList<string> Nodes, IReadOnlyList<string> Groups, IReadOnlyList<GuestRef> Guests);
