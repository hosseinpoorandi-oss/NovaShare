using System.Windows;
using System.Windows.Media.Imaging;

namespace NovaShare.App.Dialogs;

/// <summary>View-only live screen of another device on the local network (~5 frames per second).</summary>
public partial class RemoteScreenWindow : Window
{
    private readonly CancellationTokenSource _cts = new();

    public RemoteScreenWindow(RemoteDesktopService service, PeerDevice target)
    {
        InitializeComponent();
        var loc = LocalizationService.Instance;
        Title = target.DisplayName;
        TitleText.Text = target.DisplayName;
        StatusText.Text = loc.T("RD_Connecting");
        Closed += (_, _) => _cts.Cancel();

        _ = Task.Run(async () =>
        {
            try
            {
                await service.WatchAsync(target, OnFrame, _cts.Token);
                if (!_cts.IsCancellationRequested) Dispatcher.Invoke(() => Show(loc.T("RD_Ended")));
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Dispatcher.Invoke(() => Show(ErrorText.From(ex))); }
        });
    }

    private void OnFrame(byte[] jpeg)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit(); bmp.CacheOption = BitmapCacheOption.OnLoad; bmp.StreamSource = new MemoryStream(jpeg); bmp.EndInit(); bmp.Freeze();
            Dispatcher.BeginInvoke(() =>
            {
                Screen.Source = bmp; Message.Visibility = Visibility.Collapsed;
                StatusText.Text = DateTime.Now.ToString("HH:mm:ss");
            });
        }
        catch { }
    }

    private void Show(string text) => Dispatcher.Invoke(() => { Message.Text = text; Message.Visibility = Visibility.Visible; });
}
