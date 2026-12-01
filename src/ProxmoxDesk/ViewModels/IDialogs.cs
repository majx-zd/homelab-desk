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
}
