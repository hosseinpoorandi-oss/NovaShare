using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using NovaShare.App.Dialogs;
using NovaShare.App.ViewModels;

namespace NovaShare.App.Services;

public static class ErrorText
{
    public static string From(Exception ex) => ex switch
    {
        NovaException n => LocalizationService.Instance.T(n.Message),
        UnauthorizedAccessException => LocalizationService.Instance.T("Err_NoPermission"),
        _ => ex.Message
    };
}

public sealed class ThemeService
{
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    public static readonly string[] Accents = { "Aurora", "Ocean", "Violet", "Emerald", "Sunset" };

    /// <summary>Dark, Light or System (follow Windows).</summary>
    public string Mode { get; private set; } = "Dark";
    /// <summary>The theme actually shown: Dark or Light.</summary>
    public string Theme { get; private set; } = "Dark";
    public string Accent { get; private set; } = "Aurora";

    private static bool SystemUsesLight()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v == 1;
        }
        catch { return false; }
    }

    private static void Swap(string marker, string file)
    {
        var md = Application.Current.Resources.MergedDictionaries;
        var old = md.FirstOrDefault(d => d.Source?.OriginalString.Contains(marker) == true);
        if (old != null) md.Remove(old);
        md.Add(new ResourceDictionary { Source = new Uri($"pack://application:,,,/{file}") });
    }

    public void Apply(string mode)
    {
        Mode = mode is "Light" or "System" ? mode : "Dark";
        Theme = Mode == "System" ? (SystemUsesLight() ? "Light" : "Dark") : Mode;
        Swap("Themes/Theme.", $"Themes/Theme.{Theme}.xaml");
        foreach (Window w in Application.Current.Windows) StyleWindow(w);
    }

    public void ApplyAccent(string name)
    {
        Accent = Accents.Contains(name) ? name : "Aurora";
        Swap("Themes/Accent.", $"Themes/Accent.{Accent}.xaml");
    }

    /// <summary>Matches the Windows 11 title bar to the active theme.</summary>
    public void StyleWindow(Window w)
    {
        var h = new WindowInteropHelper(w).Handle;
        if (h == IntPtr.Zero) return;
        int dark = Theme == "Dark" ? 1 : 0;
        DwmSetWindowAttribute(h, 20, ref dark, sizeof(int));
    }
}

public sealed class StartupService
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public void Apply(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, true) ?? Registry.CurrentUser.CreateSubKey(RunKey);
            if (enabled) key.SetValue("NovaShare", $"\"{Environment.ProcessPath}\" --minimized");
            else key.DeleteValue("NovaShare", false);
        }
        catch { }
    }
}

public static class DeviceTypeDetector
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus { public byte AC, Battery, Percent, Flags; public int Life, Full; }
    [DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out SystemPowerStatus s);

    public static string Detect()
    {
        try { if (GetSystemPowerStatus(out var s) && s.Battery != 128 && s.Battery != 255) return "Laptop"; } catch { }
        return "Desktop";
    }
}

public interface IDialogService
{
    void Error(string message);
    void Info(string message);
    bool Confirm(string message);
    string? Prompt(string title, string label, string initial = "", bool secret = false);
    string[]? PickFiles();
    string? PickFolder();
    string? SaveAs(string fileName);
    bool EditUser(UserEditModel model);
    bool ShowSend(IEnumerable<string>? initial = null);
    void ShowRemoteScreen(RemoteDesktopService service, PeerDevice target);
    void Preview(SharedFile file);
}

public sealed class DialogService : IDialogService
{
    private readonly IServiceProvider _sp;
    private readonly LocalizationService _loc;
    public DialogService(IServiceProvider sp, LocalizationService loc) { _sp = sp; _loc = loc; }

    private static Window? Active() =>
        Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? Application.Current.MainWindow;
    private MessageBoxOptions Opt => _loc.IsRtl ? MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign : MessageBoxOptions.None;

    public void Error(string m) => MessageBox.Show(m, "NovaShare", MessageBoxButton.OK, MessageBoxImage.Warning, MessageBoxResult.OK, Opt);
    public void Info(string m) => MessageBox.Show(m, "NovaShare", MessageBoxButton.OK, MessageBoxImage.Information, MessageBoxResult.OK, Opt);
    public bool Confirm(string m) => MessageBox.Show(m, "NovaShare", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No, Opt) == MessageBoxResult.Yes;

    public string? Prompt(string title, string label, string initial = "", bool secret = false)
    {
        var w = new InputWindow(title, label, initial, secret) { Owner = Active() };
        return w.ShowDialog() == true ? w.Result : null;
    }

    public string[]? PickFiles()
    {
        var d = new OpenFileDialog { Multiselect = true, CheckFileExists = true };
        return d.ShowDialog(Active()) == true ? d.FileNames : null;
    }

    public string? PickFolder()
    {
        var d = new OpenFolderDialog();
        return d.ShowDialog(Active()) == true ? d.FolderName : null;
    }

    public string? SaveAs(string fileName)
    {
        var d = new SaveFileDialog { FileName = fileName, OverwritePrompt = true };
        return d.ShowDialog(Active()) == true ? d.FileName : null;
    }

    public bool EditUser(UserEditModel model) => new UserEditWindow(model) { Owner = Active() }.ShowDialog() == true;

    public void ShowRemoteScreen(RemoteDesktopService service, PeerDevice target) =>
        new RemoteScreenWindow(service, target) { Owner = Active() }.Show();

    public bool ShowSend(IEnumerable<string>? initial = null)
    {
        var vm = _sp.GetRequiredService<SendFileViewModel>();
        if (initial != null) _ = vm.AddPathsAsync(initial.ToList());
        var ok = new SendFileWindow(vm) { Owner = Active() }.ShowDialog() == true;
        vm.Cleanup();
        return ok;
    }

    public void Preview(SharedFile file) => new PreviewWindow(file) { Owner = Active() }.Show();
}

/// <summary>"Remember me": passwords are encrypted with Windows DPAPI (current Windows user only) and never stored in clear text.</summary>
public sealed class RememberedLoginStore
{
    private static readonly byte[] Entropy = System.Text.Encoding.UTF8.GetBytes("NovaShare.Remember.v1");
    private const string LastKey = "Remember:last";
    private readonly SettingsService _settings;
    public RememberedLoginStore(SettingsService settings) => _settings = settings;

    private static string Key(string user) => "Remember:" + user.Trim().ToLowerInvariant();
    public string LastUser => _settings.Get(LastKey);

    public void Save(string user, string password)
    {
        try
        {
            var blob = System.Security.Cryptography.ProtectedData.Protect(System.Text.Encoding.UTF8.GetBytes(password), Entropy,
                System.Security.Cryptography.DataProtectionScope.CurrentUser);
            _settings.Set(Key(user), Convert.ToBase64String(blob));
            _settings.Set(LastKey, user.Trim());
        }
        catch { }
    }

    public bool TryGet(string user, out string password)
    {
        password = "";
        if (string.IsNullOrWhiteSpace(user)) return false;
        var v = _settings.Get(Key(user));
        if (v.Length == 0) return false;
        try
        {
            password = System.Text.Encoding.UTF8.GetString(System.Security.Cryptography.ProtectedData.Unprotect(
                Convert.FromBase64String(v), Entropy, System.Security.Cryptography.DataProtectionScope.CurrentUser));
            return true;
        }
        catch { return false; }
    }

    public void Forget(string user)
    {
        if (string.IsNullOrWhiteSpace(user) || _settings.Get(Key(user)).Length == 0) return;
        _settings.Set(Key(user), "");
        if (string.Equals(LastUser, user.Trim(), StringComparison.OrdinalIgnoreCase)) _settings.Set(LastKey, "");
    }
}

public static class Links
{
    public static void Open(string url)
    {
        if (!(url.StartsWith("https://") || url.StartsWith("http://") || url.StartsWith("mailto:"))) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }
}
