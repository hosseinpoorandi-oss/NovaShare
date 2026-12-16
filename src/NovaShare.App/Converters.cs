using System.Globalization;
using System.IO;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows;
using System.Windows.Data;

namespace NovaShare.App;

/// <summary>Two-way "value equals parameter" for RadioButton groups bound to a string property.</summary>
public sealed class EqualsConverter : IValueConverter
{
    public object Convert(object? v, Type t, object? p, CultureInfo c) => Equals(v?.ToString(), p?.ToString());
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => v is true ? p ?? Binding.DoNothing : Binding.DoNothing;
}

/// <summary>Looks up "{parameter}{value}" in the localization dictionary (e.g. Act_ + Login).</summary>
public sealed class LocConverter : IValueConverter
{
    public object Convert(object? v, Type t, object? p, CultureInfo c) => LocalizationService.Instance.T((p?.ToString() ?? "") + v);
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => Binding.DoNothing;
}

/// <summary>bool → Visibility; pass ConverterParameter="!" to invert. Non-empty strings count as true.</summary>
public sealed class VisConverter : IValueConverter
{
    public object Convert(object? v, Type t, object? p, CultureInfo c)
    {
        bool b = v switch { bool x => x, string s => s.Length > 0, null => false, _ => true };
        if (p?.ToString() == "!") b = !b;
        return b ? Visibility.Visible : Visibility.Collapsed;
    }
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => Binding.DoNothing;
}

public sealed class NotConverter : IValueConverter
{
    public object Convert(object? v, Type t, object? p, CultureInfo c) => v is bool b && !b;
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => v is bool b && !b;
}

/// <summary>Small preview image for picture files (decoded at reduced size); null for other types.</summary>
public sealed class ThumbConverter : IValueConverter
{
    private static readonly HashSet<string> Img = new() { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff", ".ico", ".webp" };
    public object? Convert(object? v, Type t, object? p, CultureInfo c)
    {
        if (v is not string path || !Img.Contains(Path.GetExtension(path).ToLowerInvariant()) || !File.Exists(path)) return null;
        try
        {
            var b = new BitmapImage();
            b.BeginInit(); b.CacheOption = BitmapCacheOption.OnLoad; b.DecodePixelWidth = 240; b.UriSource = new Uri(path); b.EndInit(); b.Freeze();
            return b;
        }
        catch { return null; }
    }
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => Binding.DoNothing;
}

/// <summary>Attached property: keeps a ScrollViewer scrolled to the bottom as content grows (chat).</summary>
public static class AutoScroll
{
    public static readonly DependencyProperty EnabledProperty =
        DependencyProperty.RegisterAttached("Enabled", typeof(bool), typeof(AutoScroll), new PropertyMetadata(false, OnChanged));
    public static bool GetEnabled(DependencyObject d) => (bool)d.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject d, bool v) => d.SetValue(EnabledProperty, v);

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ScrollViewer sv) return;
        sv.ScrollChanged -= Handler;
        if ((bool)e.NewValue) sv.ScrollChanged += Handler;
    }
    private static void Handler(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentHeightChange != 0 && sender is ScrollViewer sv) sv.ScrollToEnd();
    }
}
