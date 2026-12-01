using Avalonia.Controls;
using ProxmoxDesk.ViewModels;

namespace ProxmoxDesk.Views;

/// <summary>Desktop: the login view as a dialog that returns the connected client (or null).</summary>
public sealed class LoginWindow : Window
{
    public LoginWindow(LoginViewModel vm)
    {
        Title = "Connect to Proxmox VE";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var view = new LoginView { DataContext = vm };
        view.Cancelled += () => Close(null);
        vm.RequestClose += () => Close(vm.Result);
        Content = view;
    }
}
