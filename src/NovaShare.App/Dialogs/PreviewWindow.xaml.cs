using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.Data.Pdf;
using Windows.Storage;
using Windows.Storage.Streams;

namespace NovaShare.App.Dialogs;

/// <summary>Built-in preview: images (WPF codecs), audio/video (Media Foundation via MediaElement), PDF (Windows.Data.Pdf).</summary>
public partial class PreviewWindow : Window
{
    private static readonly HashSet<string> Images = new() { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff", ".ico", ".webp" };
    private static readonly HashSet<string> Audio = new() { ".mp3", ".wav", ".wma", ".m4a", ".aac", ".flac", ".ogg" };
    private static readonly HashSet<string> Video = new() { ".mp4", ".m4v", ".mov", ".avi", ".wmv", ".mkv", ".webm" };

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private bool _playing;

    public PreviewWindow(SharedFile file)
    {
        InitializeComponent();
        Title = file.FileName;
        NameText.Text = file.FileName;
        _timer.Tick += (_, _) => UpdateTime();
        Closed += (_, _) => { _timer.Stop(); Player.Stop(); Player.Close(); };
        Loaded += async (_, _) => await LoadAsync(file.StoredPath);
    }

    private async Task LoadAsync(string path)
    {
        var loc = LocalizationService.Instance;
        try
        {
            if (!File.Exists(path)) { ShowMessage(loc.T("Err_FileMissing")); return; }
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (Images.Contains(ext))
            {
                var bmp = new BitmapImage();
                bmp.BeginInit(); bmp.CacheOption = BitmapCacheOption.OnLoad; bmp.UriSource = new Uri(path); bmp.EndInit(); bmp.Freeze();
                Pic.Source = bmp; ImageHost.Visibility = Visibility.Visible;
            }
            else if (Audio.Contains(ext) || Video.Contains(ext))
            {
                MediaHost.Visibility = Visibility.Visible;
                AudioGlyph.Visibility = Audio.Contains(ext) ? Visibility.Visible : Visibility.Collapsed;
                Player.Source = new Uri(path);
                Player.Play(); SetPlaying(true); _timer.Start();
            }
            else if (ext == ".pdf") await LoadPdfAsync(path);
            else ShowMessage(loc.T("Err_Preview"));
        }
        catch { ShowMessage(loc.T("Err_PreviewFail")); }
    }

    private async Task LoadPdfAsync(string path)
    {
        var storage = await StorageFile.GetFileFromPathAsync(path);
        var doc = await PdfDocument.LoadFromFileAsync(storage);
        var pages = new List<BitmapImage>();
        for (uint i = 0; i < Math.Min(doc.PageCount, 60u); i++)
        {
            using var page = doc.GetPage(i);
            using var ms = new InMemoryRandomAccessStream();
            await page.RenderToStreamAsync(ms, new PdfPageRenderOptions { DestinationWidth = 1100 });
            ms.Seek(0);
            var bmp = new BitmapImage();
            bmp.BeginInit(); bmp.CacheOption = BitmapCacheOption.OnLoad; bmp.StreamSource = ms.AsStreamForRead(); bmp.EndInit(); bmp.Freeze();
            pages.Add(bmp);
            if (i == 0) { PdfPages.ItemsSource = pages.ToList(); PdfHost.Visibility = Visibility.Visible; }
        }
        PdfPages.ItemsSource = pages;
    }

    private void ShowMessage(string text) { Message.Text = text; Message.Visibility = Visibility.Visible; }

    private void SetPlaying(bool playing)
    {
        _playing = playing;
        PlayBtn.Content = playing ? "\uE769" : "\uE768";
    }

    private void Play_Click(object sender, RoutedEventArgs e)
    {
        if (_playing) Player.Pause(); else Player.Play();
        SetPlaying(!_playing);
    }

    private void Player_MediaOpened(object sender, RoutedEventArgs e)
    {
        if (Player.NaturalDuration.HasTimeSpan) Seek.Maximum = Player.NaturalDuration.TimeSpan.TotalSeconds;
    }

    private void Player_MediaEnded(object sender, RoutedEventArgs e)
    {
        Player.Stop(); SetPlaying(false); Seek.Value = 0;
    }

    private void Seek_Up(object sender, System.Windows.Input.MouseButtonEventArgs e) =>
        Player.Position = TimeSpan.FromSeconds(Seek.Value);

    private void UpdateTime()
    {
        if (!Seek.IsMouseCaptureWithin) Seek.Value = Player.Position.TotalSeconds;
        var total = Player.NaturalDuration.HasTimeSpan ? Player.NaturalDuration.TimeSpan : TimeSpan.Zero;
        TimeText.Text = $"{Player.Position:mm\\:ss} / {total:mm\\:ss}";
    }
}
