using Avalonia.Controls;
using Avalonia.Interactivity;
using ProxmoxDesk.ViewModels;

namespace ProxmoxDesk.Views;

public partial class LoginWindow : Window
{
    public LoginWindow() => InitializeComponent();

    public LoginWindow(LoginViewModel vm) : this()
    {
        DataContext = vm;
        vm.RequestClose += () => Close(vm.Result);
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);
}
