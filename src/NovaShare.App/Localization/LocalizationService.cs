using System.Windows;
using System.Windows.Markup;

namespace NovaShare.App.Localization;

public sealed class LocalizationService
{
    public static LocalizationService Instance { get; private set; } = null!;
    public LocalizationService() => Instance = this;

    public string Language { get; private set; } = "en";
    public bool IsRtl => Language == "fa";
    public FlowDirection FlowDirection => IsRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
    public event Action? LanguageChanged;

    public void Apply(string lang)
    {
        lang = lang == "fa" ? "fa" : "en";
        var md = Application.Current.Resources.MergedDictionaries;
        var old = md.FirstOrDefault(d => d.Source?.OriginalString.Contains("Localization/Strings.") == true);
        if (old != null) md.Remove(old);
        md.Add(new ResourceDictionary { Source = new Uri($"pack://application:,,,/Localization/Strings.{lang}.xaml") });
        Language = lang;
        foreach (Window w in Application.Current.Windows) w.FlowDirection = FlowDirection;
        LanguageChanged?.Invoke();
    }

    public string T(string key) => Application.Current?.TryFindResource(key) as string ?? key;
}

/// <summary>XAML: {loc:T Col_FileName}. Evaluated each time a view is created (used for DataGrid headers).</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TExtension : MarkupExtension
{
    public string Key { get; set; } = "";
    public TExtension() { }
    public TExtension(string key) => Key = key;
    public override object ProvideValue(IServiceProvider serviceProvider) => LocalizationService.Instance?.T(Key) ?? Key;
}
