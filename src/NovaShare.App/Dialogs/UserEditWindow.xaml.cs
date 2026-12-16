using System.Windows;
using NovaShare.App.ViewModels;

namespace NovaShare.App.Dialogs;

public partial class UserEditWindow : Window
{
    private readonly UserEditModel _model;

    public UserEditWindow(UserEditModel model)
    {
        InitializeComponent();
        _model = model;
        DataContext = model;
        Pwd.Password = model.Password;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        _model.Password = Pwd.Password;
        DialogResult = true;
    }
}
