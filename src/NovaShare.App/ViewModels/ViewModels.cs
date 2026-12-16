using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;

namespace NovaShare.App.ViewModels;

public abstract class PageViewModel : ObservableObject, IDisposable
{
    public virtual void Dispose() { }
}

// ------------------------------------------------------------------ shell
public partial class MainViewModel : ObservableObject
{
    private readonly IServiceProvider _sp;
    private readonly SettingsService _settings;
    private readonly IDialogService _dlg;
    private readonly LocalizationService _loc;
    public SessionContext Session { get; }
    public event Action? LogoutRequested;

    [ObservableProperty] private PageViewModel? _currentPage;
    [ObservableProperty] private string _currentKey = "";

    public bool IsAdmin => Session.IsAdmin;
    /// <summary>User accounts are managed only by an administrator signed in on the administrator's PC.</summary>
    public bool CanManageUsers => Session.IsAdmin && _settings.IsHost;
    public string UserName => Session.CurrentUser?.DisplayName ?? "";
    public string RoleKey => Session.CurrentUser?.Role.ToString() ?? "User";

    public MainViewModel(IServiceProvider sp, SessionContext session, SettingsService settings, IDialogService dlg, LocalizationService loc)
    {
        _sp = sp; Session = session; _settings = settings; _dlg = dlg; _loc = loc;
        CurrentKey = "Dashboard";
    }

    partial void OnCurrentKeyChanged(string value)
    {
        var old = CurrentPage;
        CurrentPage = value switch
        {
            "Systems" when IsAdmin => _sp.GetRequiredService<SystemsViewModel>(),
            "Files" => _sp.GetRequiredService<FilesViewModel>(),
            "RemoteDesktop" when Session.IsAdmin => _sp.GetRequiredService<RemoteDesktopViewModel>(),
            "Diagnostics" when IsAdmin => _sp.GetRequiredService<DiagnosticsViewModel>(),
            "Messages" => _sp.GetRequiredService<MessagesViewModel>(),
            "Users" when CanManageUsers => _sp.GetRequiredService<UsersViewModel>(),
            "Activities" => _sp.GetRequiredService<ActivitiesViewModel>(),
            "Settings" => _sp.GetRequiredService<SettingsViewModel>(),
            "Developer" => _sp.GetRequiredService<DeveloperViewModel>(),
            _ => _sp.GetRequiredService<DashboardViewModel>()
        };
        old?.Dispose();
    }

    [RelayCommand] private void Logout() => LogoutRequested?.Invoke();

    /// <summary>Files or folders dropped onto the main window open the send dialog.</summary>
    [RelayCommand]
    private void DropFiles(string[] paths)
    {
        if (!Session.Can(Permission.Upload)) { _dlg.Error(_loc.T("Err_NoPermission")); return; }
        _dlg.ShowSend(paths);
    }
}

public enum LoginMode { Choose, SignIn, Setup }

public partial class LoginViewModel : ObservableObject
{
    private readonly AuthService _auth;
    private readonly SignInService _signIn;
    private readonly SettingsService _settings;
    private readonly LocalizationService _loc;
    private readonly RememberedLoginStore _store;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsChoose)), NotifyPropertyChangedFor(nameof(IsSignIn)), NotifyPropertyChangedFor(nameof(IsSetup)),
     NotifyPropertyChangedFor(nameof(ShowForm)), NotifyPropertyChangedFor(nameof(ShowBack)), NotifyPropertyChangedFor(nameof(ShowNetworkKey))]
    private LoginMode _mode;
    [ObservableProperty] private string _username = "";
    [ObservableProperty] private string _networkKey = "";
    [ObservableProperty] private string _error = "";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _rememberMe;
    [ObservableProperty] private string _language;

    public bool IsChoose => Mode == LoginMode.Choose;
    public bool IsSignIn => Mode == LoginMode.SignIn;
    public bool IsSetup => Mode == LoginMode.Setup;
    public bool ShowForm => Mode != LoginMode.Choose;
    /// <summary>"Back" is offered only while this device has no accounts yet.</summary>
    public bool ShowBack => ShowForm && !_auth.HasUsers;
    /// <summary>Administrator's PC never asks for it; other devices need the network key to reach the administrator.</summary>
    public bool ShowNetworkKey => ShowForm && !_settings.IsHost;

    public LoginViewModel(AuthService auth, SignInService signIn, SettingsService settings, LocalizationService loc, RememberedLoginStore store)
    {
        _auth = auth; _signIn = signIn; _settings = settings; _loc = loc; _store = store;
        _language = loc.Language;
        _networkKey = settings.NetworkKey;
        // A device that already knows accounts goes straight to sign-in. A fresh device offers the two choices.
        _mode = auth.HasUsers ? LoginMode.SignIn : LoginMode.Choose;
    }

    partial void OnLanguageChanged(string value) { _settings.Language = value; _loc.Apply(value); }

    public bool TryGetRemembered(string user, out string password) => _store.TryGet(user, out password);

    /// <summary>The account that was last remembered on this PC (prefilled when the window opens).</summary>
    public bool TryGetLast(out string user, out string password)
    {
        user = _store.LastUser; password = "";
        return user.Length > 0 && _store.TryGet(user, out password);
    }

    [RelayCommand] private void ChooseSignIn() { Error = ""; Mode = LoginMode.SignIn; }
    [RelayCommand] private void ChooseSetup() { Error = ""; Mode = LoginMode.Setup; }
    [RelayCommand] private void Back() { Error = ""; Mode = LoginMode.Choose; }

    public async Task<bool> SubmitAsync(string password, string confirm)
    {
        Error = ""; IsBusy = true;
        try
        {
            if (Mode == LoginMode.Setup)
            {
                if (password != confirm) throw new NovaException("Err_PasswordMismatch");
                if (NetworkKey.Trim().Length >= 4) _settings.NetworkKey = NetworkKey.Trim();
                _auth.CreateInitialAdmin(Username, password);
                _auth.Login(Username, password);
            }
            else await _signIn.SignInAsync(Username, password, NetworkKey, CancellationToken.None);
            if (RememberMe) _store.Save(Username, password); else _store.Forget(Username);
            return true;
        }
        catch (Exception ex)
        {
            if (ex is NovaException { Message: "Err_BadCredentials" }) _store.Forget(Username); // saved password is outdated
            Error = ErrorText.From(ex); return false;
        }
        finally { IsBusy = false; }
    }
}

// ------------------------------------------------------------------ dashboard
public sealed record DayBar(string Label, int Count, double Height);

public partial class StatCard : ObservableObject
{
    public string LabelKey { get; }
    public string Glyph { get; }
    public string Accent { get; }
    [ObservableProperty] private string _value = "0";
    public StatCard(string labelKey, string glyph, string accent) { LabelKey = labelKey; Glyph = glyph; Accent = accent; }
}

public partial class DashboardViewModel : PageViewModel
{
    private readonly DeviceDirectory _dir;
    private readonly FileService _files;
    private readonly ActivityLog _log;
    private readonly SettingsService _settings;
    private readonly LocalizationService _loc;
    private readonly SessionContext _session;
    private readonly IDialogService _dlg;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };

    private readonly StatCard _total = new("Dash_TotalSystems", "\uE7F4", "Blue");
    private readonly StatCard _online = new("Dash_Online", "\uE701", "Cyan");
    private readonly StatCard _offline = new("Dash_Offline", "\uE711", "Purple");
    private readonly StatCard _fileCount = new("Dash_TotalFiles", "\uE8B7", "Mix");

    public ObservableCollection<StatCard> Stats { get; }
    public ObservableCollection<ActivityEntry> Recent { get; } = new();
    public ObservableCollection<PeerDevice> OnlineDevices { get; } = new();
    public ObservableCollection<DayBar> Last7 { get; } = new();
    private string _chartSignature = "";
    public string WelcomeName => _session.CurrentUser?.DisplayName ?? "";
    public bool CanUpload => _session.Can(Permission.Upload);
    [ObservableProperty] private bool _hasPeers;
    [ObservableProperty] private double _storagePercent;
    [ObservableProperty] private string _storageText = "";
    [ObservableProperty] private bool _hasActivity;

    public DashboardViewModel(DeviceDirectory dir, FileService files, ActivityLog log, SettingsService settings, LocalizationService loc,
                              SessionContext session, IDialogService dlg)
    {
        _dir = dir; _files = files; _log = log; _settings = settings; _loc = loc; _session = session; _dlg = dlg;
        Stats = new() { _total, _online, _offline, _fileCount };
        Refresh();
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
    }

    private void Refresh()
    {
        var devices = _dir.GetAll();
        _total.Value = devices.Count.ToString();
        _online.Value = devices.Count(d => d.IsOnline).ToString();
        _offline.Value = devices.Count(d => !d.IsOnline).ToString();
        _fileCount.Value = _files.Count().ToString();

        var online = devices.Where(d => d.IsOnline).ToList();
        if (online.Count != OnlineDevices.Count || online.Select(d => d.DeviceId).Except(OnlineDevices.Select(d => d.DeviceId)).Any())
        {
            OnlineDevices.Clear();
            foreach (var d in online) OnlineDevices.Add(d);
        }
        HasPeers = online.Any(d => !d.IsLocal);

        var all = _files.Query(null, null);
        var days = Enumerable.Range(0, 7).Select(i => DateTime.Today.AddDays(i - 6)).ToList();
        var counts = days.Select(d => all.Count(f => f.CreatedAt.Date == d)).ToList();
        var sig = string.Join(",", counts);
        if (sig != _chartSignature)
        {
            _chartSignature = sig;
            Last7.Clear();
            var max = Math.Max(1, counts.Max());
            for (int i = 0; i < 7; i++) Last7.Add(new DayBar(days[i].ToString("dd"), counts[i], 6 + counts[i] * 100.0 / max));
        }

        var recent = _log.Query(null, 8);
        if (recent.FirstOrDefault()?.Id != Recent.FirstOrDefault()?.Id || recent.Count != Recent.Count)
        {
            Recent.Clear();
            foreach (var r in recent) Recent.Add(r);
        }
        HasActivity = Recent.Count > 0;

        long used = _files.TotalSize(), free = 0;
        try { free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(_settings.StorageLocation))!).AvailableFreeSpace; } catch { }
        StoragePercent = used + free == 0 ? 0 : Math.Max(used * 100.0 / (used + free), used > 0 ? 1 : 0);
        StorageText = $"{ByteSize.Format(used)} {_loc.T("Dash_Used")}  ·  {ByteSize.Format(free)} {_loc.T("Dash_Free")}";
    }

    [RelayCommand] private void SendFiles() { if (_dlg.ShowSend()) Refresh(); }

    public override void Dispose() => _timer.Stop();
}

// ------------------------------------------------------------------ systems
public partial class SystemsViewModel : PageViewModel
{
    private readonly DeviceDirectory _dir;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private string _signature = "";

    public ObservableCollection<PeerDevice> Devices { get; } = new();
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private bool _isCards = true;

    public SystemsViewModel(DeviceDirectory dir)
    {
        _dir = dir;
        Reload();
        _timer.Tick += (_, _) => Reload();
        _timer.Start();
    }

    partial void OnSearchChanged(string value) { _signature = ""; Reload(); }

    private void Reload()
    {
        var q = Search.Trim();
        var list = _dir.GetAll().Where(d => q.Length == 0 ||
            new[] { d.DisplayName, d.ComputerName, d.UserName, d.IpAddress, d.MacAddress, d.OperatingSystem, d.DeviceType }
                .Any(s => s.Contains(q, StringComparison.OrdinalIgnoreCase))).ToList();
        var sig = string.Join("|", list.Select(d => $"{d.DeviceId}{d.Route}{d.IpAddress}{d.DisplayName}{(d.IsLocal ? "" : d.LastSeenAny.ToString("HHmmss"))}"));
        if (sig == _signature) return;
        _signature = sig;
        Devices.Clear();
        foreach (var d in list) Devices.Add(d);
    }

    public override void Dispose() => _timer.Stop();
}

// ------------------------------------------------------------------ files
public partial class FilesViewModel : PageViewModel
{
    private readonly FileService _files;
    private readonly IDialogService _dlg;
    private readonly LocalizationService _loc;
    private readonly SessionContext _session;
    private readonly SettingsService _settings;
    private readonly Action _onChanged;
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromSeconds(10) };

    public ObservableCollection<SharedFile> Files { get; } = new();
    public ObservableCollection<OutboxJob> Pending { get; } = new();
    [ObservableProperty] private bool _hasPending;
    private readonly Action _onOutbox;
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private string _filter = "All";
    [ObservableProperty] private bool _isGrid = true;
    [ObservableProperty] private SharedFile? _selected;

    public bool CanUpload => _session.Can(Permission.Upload);
    public bool CanDownload => _session.Can(Permission.Download);
    public bool CanDelete => _session.Can(Permission.Delete);
    public bool CanManage => _session.Can(Permission.ManageFiles);

    public FilesViewModel(FileService files, IDialogService dlg, LocalizationService loc, SessionContext session, SettingsService settings)
    {
        _files = files; _dlg = dlg; _loc = loc; _session = session; _settings = settings;
        _onChanged = () => Application.Current.Dispatcher.InvokeAsync(Reload);
        _files.FilesChanged += _onChanged;
        _onOutbox = () => Application.Current.Dispatcher.InvokeAsync(LoadPending);
        _files.OutboxChanged += _onOutbox;
        Reload();
        _refreshTimer.Tick += (_, _) => { if (_settings.AutoRefresh) Reload(); };
        _refreshTimer.Start();
    }

    partial void OnSearchChanged(string value) => Reload();
    partial void OnFilterChanged(string value) => Reload();

    private void LoadPending()
    {
        Pending.Clear();
        foreach (var j in _files.PendingJobs()) Pending.Add(j);
        HasPending = Pending.Count > 0;
    }

    [RelayCommand]
    private void CancelJob(OutboxJob job)
    {
        Run(() => _files.CancelJob(job.Id));
        LoadPending();
    }

    private void Reload()
    {
        LoadPending();
        var keep = Selected?.Id;
        var list = _files.Query(Search, Filter == "All" ? null : Filter);
        Files.Clear();
        foreach (var f in list) Files.Add(f);
        Selected = Files.FirstOrDefault(f => f.Id == keep);
    }

    private SharedFile? Need()
    {
        if (Selected == null) _dlg.Error(_loc.T("Err_NoSelection"));
        return Selected;
    }

    private bool Run(Action a)
    {
        try { a(); return true; }
        catch (Exception ex) { _dlg.Error(ErrorText.From(ex)); return false; }
    }

    [RelayCommand] private void Refresh() => Reload();

    [RelayCommand] private void Upload() { if (_dlg.ShowSend()) Reload(); }

    [RelayCommand]
    private void Download()
    {
        if (Need() is not { } f) return;
        var dest = _dlg.SaveAs(f.FileName);
        if (dest != null) Run(() => _files.Export(f, dest));
    }

    [RelayCommand] private void Preview() { if (Need() is { } f) _dlg.Preview(f); }

    [RelayCommand]
    private void Rename()
    {
        if (Need() is not { } f) return;
        var name = _dlg.Prompt(_loc.T("Btn_Rename"), _loc.T("Prompt_NewName"), f.FileName);
        if (!string.IsNullOrWhiteSpace(name) && name != f.FileName) { Run(() => _files.Rename(f, name)); Reload(); }
    }

    [RelayCommand]
    private void Delete()
    {
        if (Need() is not { } f) return;
        if (_dlg.Confirm(_loc.T("Msg_ConfirmDelete"))) { Run(() => _files.Delete(f)); Reload(); }
    }

    public override void Dispose() { _refreshTimer.Stop(); _files.FilesChanged -= _onChanged; _files.OutboxChanged -= _onOutbox; }
}

public partial class TargetItem : ObservableObject
{
    public PeerDevice Device { get; }
    [ObservableProperty] private bool _isSelected;
    public TargetItem(PeerDevice device) => Device = device;
}

public partial class SendFileViewModel : ObservableObject
{
    private readonly FileService _files;
    private readonly IDialogService _dlg;
    private readonly LocalizationService _loc;
    private readonly List<string> _tempDirs = new();
    private CancellationTokenSource? _cts;

    public ObservableCollection<TargetItem> Targets { get; } = new();
    public ObservableCollection<string> Paths { get; } = new();
    [ObservableProperty] private string _receiver = "";
    [ObservableProperty] private string _note = "";
    [ObservableProperty] private double _progress;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private string _speedText = "";
    [ObservableProperty] private bool _isBusy;
    public event Action<bool>? CloseRequested;

    public bool IsLocalSelected => Targets.Any(t => t.IsSelected && t.Device.IsLocal);
    public bool HasOfflineSelected => Targets.Any(t => t.IsSelected && !t.Device.IsLocal && !t.Device.IsOnline);

    public SendFileViewModel(FileService files, DeviceDirectory dir, IDialogService dlg, LocalizationService loc)
    {
        _files = files; _dlg = dlg; _loc = loc;
        // every known device is listed, also the offline ones: their files wait and are delivered automatically
        foreach (var d in dir.GetAll())
        {
            var item = new TargetItem(d);
            item.PropertyChanged += (_, _) => { OnPropertyChanged(nameof(IsLocalSelected)); OnPropertyChanged(nameof(HasOfflineSelected)); };
            Targets.Add(item);
        }
        var first = Targets.FirstOrDefault(t => !t.Device.IsLocal && t.Device.IsOnline);
        if (first != null) first.IsSelected = true;
    }

    /// <summary>Adds files; a dropped or chosen folder is packed into one .zip so its structure survives the transfer.</summary>
    public async Task AddPathsAsync(IEnumerable<string> paths)
    {
        foreach (var p in paths.ToList())
        {
            if (Directory.Exists(p))
            {
                Status = _loc.T("Send_Zipping");
                try
                {
                    var zip = await Task.Run(() => ZipFolder(p));
                    if (!Paths.Contains(zip)) Paths.Add(zip);
                    Status = "";
                }
                catch (Exception ex) { Status = ErrorText.From(ex); }
            }
            else if (File.Exists(p) && !Paths.Contains(p)) Paths.Add(p);
        }
    }

    private string ZipFolder(string dir)
    {
        var tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "NovaShare", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        lock (_tempDirs) _tempDirs.Add(tmp);
        var zip = System.IO.Path.Combine(tmp, FileNaming.Sanitize(new DirectoryInfo(dir).Name) + ".zip");
        System.IO.Compression.ZipFile.CreateFromDirectory(dir, zip, System.IO.Compression.CompressionLevel.Fastest, true);
        return zip;
    }

    public void Cleanup()
    {
        lock (_tempDirs)
        {
            foreach (var d in _tempDirs) { try { Directory.Delete(d, true); } catch { } }
            _tempDirs.Clear();
        }
    }

    [RelayCommand]
    private async Task BrowseAsync()
    {
        var picked = _dlg.PickFiles();
        if (picked != null) await AddPathsAsync(picked);
    }

    [RelayCommand]
    private async Task BrowseFolderAsync()
    {
        var folder = _dlg.PickFolder();
        if (folder != null) await AddPathsAsync(new[] { folder });
    }

    [RelayCommand] private void Remove(string path) => Paths.Remove(path);

    [RelayCommand]
    private async Task SendAsync()
    {
        var targets = Targets.Where(t => t.IsSelected).ToList();
        if (targets.Count == 0) { Status = _loc.T("Err_NoTarget"); return; }
        if (Paths.Count == 0) { Status = _loc.T("Err_NoFiles"); return; }
        IsBusy = true; Status = ""; SpeedText = ""; Progress = 0;
        _cts = new CancellationTokenSource();
        int queued = 0;
        var failures = new List<string>();
        try
        {
            var sizes = Paths.Select(p => new FileInfo(p).Length).ToArray();
            var sumSizes = Math.Max(1, sizes.Sum());
            var allTotal = sumSizes * targets.Count;
            var clock = System.Diagnostics.Stopwatch.StartNew();

            for (int ti = 0; ti < targets.Count; ti++)
            {
                var item = targets[ti];
                int targetIndex = ti;
                var progress = new Progress<(int Index, int Total, double Fraction)>(t =>
                {
                    var i = Math.Min(t.Index, sizes.Length - 1);
                    double done = targetIndex * (double)sumSizes + sizes.Take(i).Sum() + sizes[i] * t.Fraction;
                    Progress = done / allTotal * 100;
                    var secs = clock.Elapsed.TotalSeconds;
                    if (secs > 0.5 && done > 0)
                    {
                        var speed = done / secs;
                        var left = TimeSpan.FromSeconds(Math.Max(0, (allTotal - done) / speed));
                        SpeedText = $"{item.Device.DisplayName} ({targetIndex + 1}/{targets.Count})  ·  {ByteSize.Format((long)speed)}/s  ·  {left:mm\\:ss} {_loc.T("Send_Left")}";
                    }
                });
                try
                {
                    var result = await _files.SendAsync(Paths.ToList(), item.Device, Receiver.Trim(), Note.Trim(), progress, _cts.Token);
                    queued += result.Queued;
                    item.IsSelected = false;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { failures.Add($"{item.Device.DisplayName}: {ErrorText.From(ex)}"); }
            }

            if (failures.Count == 0)
            {
                if (queued > 0) _dlg.Info(string.Format(_loc.T("Send_Queued"), queued));
                CloseRequested?.Invoke(true);
            }
            else Status = string.Join("\n", failures); // devices that worked are unchecked, so "Send" retries only the failed ones
        }
        catch (OperationCanceledException) { Status = ""; }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private void Cancel()
    {
        if (IsBusy) _cts?.Cancel();
        else CloseRequested?.Invoke(false);
    }
}

// ------------------------------------------------------------------ users
public partial class UserEditModel : ObservableObject
{
    public int Id { get; set; }
    public bool IsNew { get; set; }
    [ObservableProperty] private string _username = "";
    [ObservableProperty] private string _displayName = "";
    [ObservableProperty] private string _password = "";
    [ObservableProperty] private bool _isAdmin;
    [ObservableProperty] private bool _isActive = true;
    [ObservableProperty] private bool _canUpload = true;
    [ObservableProperty] private bool _canDownload = true;
    [ObservableProperty] private bool _canDelete;
    [ObservableProperty] private bool _canManageFiles;

    public static UserEditModel From(User u) => new()
    {
        Id = u.Id, IsNew = false, Username = u.Username, DisplayName = u.DisplayName, IsAdmin = u.IsAdmin, IsActive = u.IsActive,
        CanUpload = u.CanUpload, CanDownload = u.CanDownload, CanDelete = u.CanDelete, CanManageFiles = u.CanManageFiles
    };

    public User ToUser() => new()
    {
        Id = Id, Username = Username.Trim(), DisplayName = DisplayName.Trim(), Role = IsAdmin ? UserRole.Administrator : UserRole.User,
        IsActive = IsActive, CanUpload = CanUpload, CanDownload = CanDownload, CanDelete = CanDelete, CanManageFiles = CanManageFiles
    };
}

public sealed class UserRow
{
    public User Model { get; }
    public UserRow(User u, LocalizationService loc)
    {
        Model = u;
        PermissionsText = u.IsAdmin ? loc.T("Perm_All") : string.Join(" · ", new[]
        {
            u.CanUpload ? loc.T("Perm_Upload") : null, u.CanDownload ? loc.T("Perm_Download") : null,
            u.CanDelete ? loc.T("Perm_Delete") : null, u.CanManageFiles ? loc.T("Perm_ManageFiles") : null
        }.Where(s => s != null)!);
        if (PermissionsText.Length == 0) PermissionsText = loc.T("Perm_None");
        RoleText = loc.T("Role_" + u.Role);
        StatusText = loc.T(u.IsActive ? "State_Active" : "State_Disabled");
    }
    public string Username => Model.Username;
    public string DisplayName => Model.DisplayName;
    public bool IsActive => Model.IsActive;
    public DateTime CreatedAt => Model.CreatedAt;
    public string RoleText { get; }
    public string StatusText { get; }
    public string PermissionsText { get; private set; }
}

public partial class UsersViewModel : PageViewModel
{
    private readonly AuthService _auth;
    private readonly IDialogService _dlg;
    private readonly LocalizationService _loc;

    public ObservableCollection<UserRow> Users { get; } = new();
    [ObservableProperty] private UserRow? _selected;

    public UsersViewModel(AuthService auth, IDialogService dlg, LocalizationService loc)
    {
        _auth = auth; _dlg = dlg; _loc = loc;
        Reload();
    }

    private void Reload()
    {
        var keep = Selected?.Model.Id;
        Users.Clear();
        try { foreach (var u in _auth.ListUsers()) Users.Add(new UserRow(u, _loc)); }
        catch (Exception ex) { _dlg.Error(ErrorText.From(ex)); }
        Selected = Users.FirstOrDefault(r => r.Model.Id == keep);
    }

    private bool Run(Action a)
    {
        try { a(); return true; }
        catch (Exception ex) { _dlg.Error(ErrorText.From(ex)); return false; }
    }

    private UserRow? Need()
    {
        if (Selected == null) _dlg.Error(_loc.T("Err_NoSelection"));
        return Selected;
    }

    /// <summary>Re-opens the editor with the same input until the service accepts it or the user cancels.</summary>
    private void EditLoop(UserEditModel model, Action<UserEditModel> apply)
    {
        while (_dlg.EditUser(model))
            if (Run(() => apply(model))) break;
        Reload();
    }

    [RelayCommand]
    private void Add() => EditLoop(new UserEditModel { IsNew = true }, m => _auth.CreateUser(m.ToUser(), m.Password));

    [RelayCommand]
    private void Edit()
    {
        if (Need() is { } r) EditLoop(UserEditModel.From(r.Model), m => _auth.UpdateUser(m.ToUser()));
    }

    [RelayCommand]
    private void ResetPassword()
    {
        if (Need() is not { } r) return;
        while (_dlg.Prompt(_loc.T("Btn_ResetPassword"), _loc.T("Lbl_NewPassword") + " — " + r.Username, "", true) is { } pw)
            if (Run(() => _auth.ResetPassword(r.Model.Id, pw))) break;
    }

    [RelayCommand]
    private void ToggleActive()
    {
        if (Need() is { } r) { Run(() => _auth.SetActive(r.Model.Id, !r.Model.IsActive)); Reload(); }
    }

    [RelayCommand]
    private void Delete()
    {
        if (Need() is not { } r) return;
        if (_dlg.Confirm(_loc.T("Msg_ConfirmDelete"))) { Run(() => _auth.DeleteUser(r.Model.Id)); Reload(); }
    }
}

// ------------------------------------------------------------------ activities
public partial class ActivitiesViewModel : PageViewModel
{
    private readonly ActivityLog _log;
    private readonly SettingsService _settings;
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    public ObservableCollection<ActivityEntry> Entries { get; } = new();
    [ObservableProperty] private string _search = "";

    public ActivitiesViewModel(ActivityLog log, SettingsService settings)
    {
        _log = log; _settings = settings; Reload();
        _refreshTimer.Tick += (_, _) => { if (_settings.AutoRefresh) Reload(); };
        _refreshTimer.Start();
    }

    public override void Dispose() => _refreshTimer.Stop();
    partial void OnSearchChanged(string value) => Reload();

    [RelayCommand]
    private void Reload()
    {
        Entries.Clear();
        foreach (var e in _log.Query(Search)) Entries.Add(e);
    }
}

// ------------------------------------------------------------------ settings
public partial class SettingsViewModel : PageViewModel
{
    private readonly SettingsService _s;
    private readonly LocalizationService _loc;
    private readonly ThemeService _theme;
    private readonly StartupService _startup;
    private readonly IDialogService _dlg;
    private readonly OnlineClient _online;
    private readonly TrustService _trust;
    private readonly bool _loading = true;

    [ObservableProperty] private string _language = "en";
    [ObservableProperty] private string _themeName = "Dark";
    [ObservableProperty] private string _accentName = "Aurora";
    [ObservableProperty] private bool _startWithWindows;
    [ObservableProperty] private bool _notifications;
    [ObservableProperty] private bool _animatedBackground;
    [ObservableProperty] private bool _autoRefresh;
    [ObservableProperty] private bool _onlineEnabled;
    [ObservableProperty] private bool _allowScreenView;
    [ObservableProperty] private bool _requireApproval;
    [ObservableProperty] private bool _confirmEveryFile;
    [ObservableProperty] private string _idleMinutes = "10";
    [ObservableProperty] private bool _hasTrusted;
    public ObservableCollection<TrustedDevice> TrustedItems { get; } = new();
    [ObservableProperty] private string _onlineServerUrl = "";
    [ObservableProperty] private string _storageLocation = "";
    [ObservableProperty] private string _networkKey = "";
    [ObservableProperty] private string _systemName = "";

    public SettingsViewModel(SettingsService s, LocalizationService loc, ThemeService theme, StartupService startup, IDialogService dlg, OnlineClient online, TrustService trust)
    {
        _s = s; _loc = loc; _theme = theme; _startup = startup; _dlg = dlg; _online = online; _trust = trust;
        Language = s.Language; ThemeName = s.Theme; AccentName = s.Accent; StartWithWindows = s.StartWithWindows; Notifications = s.Notifications; AnimatedBackground = s.AnimatedBackground; AutoRefresh = s.AutoRefresh; OnlineEnabled = s.OnlineEnabled; OnlineServerUrl = s.OnlineServerUrl;
        AllowScreenView = s.AllowScreenView; RequireApproval = s.RequireApproval; ConfirmEveryFile = s.ConfirmEveryFile; IdleMinutes = s.IdleLogoutMinutes.ToString();
        LoadTrusted();
        StorageLocation = s.StorageLocation; NetworkKey = s.NetworkKey; SystemName = s.SystemName;
        _loading = false;
    }

    partial void OnLanguageChanged(string value) { if (_loading) return; _s.Language = value; _loc.Apply(value); }
    partial void OnAccentNameChanged(string value) { if (_loading) return; _s.Accent = value; _theme.ApplyAccent(value); }
    partial void OnThemeNameChanged(string value) { if (_loading) return; _s.Theme = value; _theme.Apply(value); }
    partial void OnStartWithWindowsChanged(bool value) { if (_loading) return; _s.StartWithWindows = value; _startup.Apply(value); }
    partial void OnAllowScreenViewChanged(bool value) { if (!_loading) _s.AllowScreenView = value; }
    partial void OnRequireApprovalChanged(bool value) { if (!_loading) _s.RequireApproval = value; }
    partial void OnConfirmEveryFileChanged(bool value) { if (!_loading) _s.ConfirmEveryFile = value; }
    partial void OnIdleMinutesChanged(string value) { if (!_loading && int.TryParse(value, out var m)) _s.IdleLogoutMinutes = m; }

    private void LoadTrusted()
    {
        TrustedItems.Clear();
        foreach (var d in _trust.List()) TrustedItems.Add(d);
        HasTrusted = TrustedItems.Count > 0;
    }

    [RelayCommand]
    private void Forget(TrustedDevice device)
    {
        _trust.Forget(device.DeviceId);
        LoadTrusted();
    }

    partial void OnOnlineEnabledChanged(bool value)
    {
        if (_loading) return;
        if (value && !OnlineCrypto.IsKeyStrong(_s.NetworkKey)) { _dlg.Error(_loc.T("Err_OnlineKeyWeak")); OnlineEnabled = false; return; }
        _s.OnlineEnabled = value;
    }
    partial void OnOnlineServerUrlChanged(string value) { if (!_loading && value.Trim().Length > 0) _s.OnlineServerUrl = value.Trim(); }

    [RelayCommand]
    private async Task TestServerAsync()
    {
        try
        {
            var h = await _online.HealthAsync(CancellationToken.None);
            _dlg.Info(string.Format(_loc.T("Msg_ServerOk"), h.Php, ByteSize.Format(h.FreeBytes)));
        }
        catch (Exception ex) { _dlg.Error(ErrorText.From(ex)); }
    }

    partial void OnAutoRefreshChanged(bool value) { if (!_loading) _s.AutoRefresh = value; }
    partial void OnAnimatedBackgroundChanged(bool value) { if (!_loading) _s.AnimatedBackground = value; }
    partial void OnNotificationsChanged(bool value) { if (!_loading) _s.Notifications = value; }
    partial void OnSystemNameChanged(string value) { if (!_loading && value.Trim().Length > 0) _s.SystemName = value.Trim(); }
    partial void OnNetworkKeyChanged(string value) { if (!_loading && value.Length >= 4) _s.NetworkKey = value; }

    partial void OnStorageLocationChanged(string value)
    {
        if (_loading || string.IsNullOrWhiteSpace(value)) return;
        try { Directory.CreateDirectory(value); _s.StorageLocation = value; }
        catch (Exception ex) { _dlg.Error(ex.Message); }
    }

    [RelayCommand]
    private void Browse()
    {
        var p = _dlg.PickFolder();
        if (p != null) StorageLocation = p;
    }
}

// ------------------------------------------------------------------ messages
public partial class MessagesViewModel : PageViewModel
{
    private readonly MessageService _messages;
    private readonly DeviceDirectory _dir;
    private readonly LocalizationService _loc;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly Action _onChanged;
    private string _signature = "";

    public ObservableCollection<PeerDevice> Peers { get; } = new();
    public ObservableCollection<ChatMessage> Conversation { get; } = new();
    [ObservableProperty] private PeerDevice? _selectedPeer;
    [ObservableProperty] private string _draft = "";
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _isSending;
    [ObservableProperty] private bool _hasPeers;
    [ObservableProperty] private bool _hasMessages;

    public MessagesViewModel(MessageService messages, DeviceDirectory dir, LocalizationService loc)
    {
        _messages = messages; _dir = dir; _loc = loc;
        _onChanged = () => Application.Current.Dispatcher.InvokeAsync(ReloadConversation);
        _messages.MessagesChanged += _onChanged;
        ReloadPeers();
        SelectedPeer ??= Peers.FirstOrDefault();
        _timer.Tick += (_, _) => ReloadPeers();
        _timer.Start();
    }

    partial void OnSelectedPeerChanged(PeerDevice? value) => ReloadConversation();

    private void ReloadPeers()
    {
        var list = _dir.GetAll(false).ToList();
        var sig = string.Join("|", list.Select(d => $"{d.DeviceId}{d.Route}{d.DisplayName}"));
        if (sig == _signature) return;
        _signature = sig;
        var keep = SelectedPeer?.DeviceId;
        Peers.Clear();
        foreach (var d in list) Peers.Add(d);
        HasPeers = Peers.Count > 0;
        SelectedPeer = Peers.FirstOrDefault(p => p.DeviceId == keep) ?? Peers.FirstOrDefault();
    }

    private void ReloadConversation()
    {
        Conversation.Clear();
        if (SelectedPeer != null) foreach (var m in _messages.Conversation(SelectedPeer.DeviceId)) Conversation.Add(m);
        HasMessages = Conversation.Count > 0;
    }

    [RelayCommand]
    private async Task SendAsync()
    {
        if (SelectedPeer == null) { Status = _loc.T("Err_NoTarget"); return; }
        if (Draft.Trim().Length == 0) return;
        IsSending = true; Status = "";
        try { await _messages.SendAsync(SelectedPeer, Draft, CancellationToken.None); Draft = ""; }
        catch (Exception ex) { Status = ErrorText.From(ex); }
        finally { IsSending = false; }
    }

    [RelayCommand]
    private async Task SendClipboardAsync()
    {
        string text = "";
        try { if (Clipboard.ContainsText()) text = Clipboard.GetText(); } catch { }
        if (text.Trim().Length == 0) { Status = _loc.T("Err_ClipboardEmpty"); return; }
        Draft = text;
        await SendAsync();
    }

    [RelayCommand]
    private void Copy(ChatMessage message)
    {
        try { Clipboard.SetText(message.Text); } catch { }
    }

    public override void Dispose() { _timer.Stop(); _messages.MessagesChanged -= _onChanged; }
}

// ------------------------------------------------------------------ remote desktop (view-only, LAN only)
public partial class RemoteScreenItem : ObservableObject
{
    public PeerDevice Device { get; }
    public RemoteScreenItem(PeerDevice device) => Device = device;
}

public partial class RemoteDesktopViewModel : PageViewModel
{
    private readonly RemoteDesktopService _service;
    private readonly DeviceDirectory _dir;
    private readonly IDialogService _dlg;
    private readonly LocalizationService _loc;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private string _signature = "";

    public ObservableCollection<RemoteScreenItem> Devices { get; } = new();
    [ObservableProperty] private bool _hasDevices;

    public RemoteDesktopViewModel(RemoteDesktopService service, DeviceDirectory dir, IDialogService dlg, LocalizationService loc)
    {
        _service = service; _dir = dir; _dlg = dlg; _loc = loc;
        Reload();
        _timer.Tick += (_, _) => Reload();
        _timer.Start();
    }

    private void Reload()
    {
        // only devices visible on the LAN right now: this feature does not work over the internet route
        var list = _dir.GetAll(false).Where(d => d.IsOnLan).ToList();
        var sig = string.Join("|", list.Select(d => d.DeviceId));
        if (sig == _signature) return;
        _signature = sig;
        Devices.Clear();
        foreach (var d in list) Devices.Add(new RemoteScreenItem(d));
        HasDevices = Devices.Count > 0;
    }

    [RelayCommand]
    private void View(RemoteScreenItem item) => _dlg.ShowRemoteScreen(_service, item.Device);

    public override void Dispose() => _timer.Stop();
}

// ------------------------------------------------------------------ developer
public sealed record LinkItem(string Title, string Url);

public static class DeveloperInfo
{
    public const string Name = "Hossein Pourandi";
    public const string Initials = "HP";
    /// <summary>Fill in to show a contact e-mail on the Developer tab.</summary>
    public const string Email = "";
    public static readonly string[] Skills =
    {
        "C# / .NET", "WPF & MVVM", "WordPress Plugins", "Elementor", "PHP", "JavaScript", "SQLite", "UI / UX", "SEO", "Desktop Utilities"
    };
    public static readonly LinkItem[] Links = { new("seoirani.ir", "https://seoirani.ir") };
}

public partial class DeveloperViewModel : PageViewModel
{
    public string Name => DeveloperInfo.Name;
    public string Initials => DeveloperInfo.Initials;
    public string[] Skills => DeveloperInfo.Skills;
    public LinkItem[] Links => DeveloperInfo.Links;
    public string Email => DeveloperInfo.Email;
    public bool HasEmail => Email.Length > 0;

    [RelayCommand] private void OpenLink(string url) => Links_Open(url);
    [RelayCommand] private void OpenMail() => Links_Open("mailto:" + Email);
    private static void Links_Open(string url) => NovaShare.App.Services.Links.Open(url);
}
