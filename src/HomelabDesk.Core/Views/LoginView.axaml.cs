using Avalonia.Controls;
using Avalonia.Interactivity;

namespace ProxmoxDesk.Views;

/// <summary>Proxmox login form. In a dialog window on the desktop, a full page on the phone.</summary>
public partial class LoginView : UserControl
{
    public LoginView() => InitializeComponent();

    public event Action? Cancelled;

    public bool ShowCancel { get => CancelButton.IsVisible; set => CancelButton.IsVisible = value; }

    private void OnCancel(object? sender, RoutedEventArgs e) => Cancelled?.Invoke();
}
