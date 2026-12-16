using System.Windows;
using NovaShare.App.ViewModels;

namespace NovaShare.App;

public partial class LoginWindow : Window
{
    private readonly LoginViewModel _vm;
    private bool _done;

    public LoginWindow(LoginViewModel vm, bool autoLogin, bool prefill = true)
    {
        InitializeComponent();
        _vm = vm; DataContext = vm;

        Loaded += async (_, _) =>
        {
            if (!_vm.ShowForm) return;
            if (_vm.IsSignIn && _vm.TryGetLast(out var user, out var pw))
            {
                _vm.Username = user;
                if (!prefill) { PassBox.Focus(); return; } // locked after inactivity: the password must be typed again
                PassBox.Password = pw; _vm.RememberMe = true;
                if (autoLogin) await SignInAsync(); else PassBox.Focus();
            }
            else UserBox.Focus();
        };

        // Typing a remembered username and leaving the field fills the password and signs in.
        UserBox.LostFocus += async (_, _) =>
        {
            if (!prefill || !_vm.IsSignIn || _vm.IsBusy || _done || PassBox.Password.Length > 0) return;
            if (_vm.TryGetRemembered(_vm.Username, out var pw))
            {
                PassBox.Password = pw; _vm.RememberMe = true;
                await SignInAsync();
            }
        };
    }

    private async Task SignInAsync()
    {
        if (_done || _vm.IsBusy) return;
        if (await _vm.SubmitAsync(PassBox.Password, ConfirmBox.Password)) { _done = true; DialogResult = true; }
        else PassBox.Clear();
    }

    private async void Submit_Click(object sender, RoutedEventArgs e) => await SignInAsync();
}
