using System.Windows;

namespace NovaShare.App.Dialogs;

public partial class InputWindow : Window
{
    private readonly bool _secret;
    public string? Result { get; private set; }

    public InputWindow(string title, string label, string initial, bool secret)
    {
        InitializeComponent();
        Title = title; LabelText.Text = label; _secret = secret;
        Box.Text = initial;
        Box.Visibility = secret ? Visibility.Collapsed : Visibility.Visible;
        Pass.Visibility = secret ? Visibility.Visible : Visibility.Collapsed;
        Loaded += (_, _) => { if (secret) Pass.Focus(); else { Box.Focus(); Box.SelectAll(); } };
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        Result = _secret ? Pass.Password : Box.Text;
        DialogResult = true;
    }
}
