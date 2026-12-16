using System.Windows;

namespace NovaShare.App.Dialogs;

/// <summary>Fixed, always-on-top banner shown on a device for as long as someone is watching its screen.</summary>
public partial class ScreenBannerWindow : Window
{
    private readonly SettingsService _settings;

    public ScreenBannerWindow(SettingsService settings)
    {
        InitializeComponent();
        _settings = settings;
        Loaded += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            Left = area.Left + (area.Width - Width) / 2;
            Top = area.Top;
        };
    }

    public void SetText(string text) => Text.Text = text;

    /// <summary>Immediately ends every current viewing session on this device; the administrator can turn it back on in Settings.</summary>
    private void Stop_Click(object sender, RoutedEventArgs e) => _settings.AllowScreenView = false;
}
