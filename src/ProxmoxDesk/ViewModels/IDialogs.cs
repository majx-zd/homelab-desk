namespace ProxmoxDesk.ViewModels;

public sealed record SnapshotRequest(string Name, string? Description, bool IncludeRam);

/// <summary>UI services the view models need from the window (implemented in Views/Dialogs.cs).</summary>
public interface IDialogs
{
    Task<bool> ConfirmAsync(string title, string message, string confirmText = "OK");
    Task<SnapshotRequest?> PromptSnapshotAsync(bool canIncludeRam);
    Task ShowTextAsync(string title, string text);
    Task<string?> GetClipboardTextAsync();
    Task SetClipboardTextAsync(string text);
}
