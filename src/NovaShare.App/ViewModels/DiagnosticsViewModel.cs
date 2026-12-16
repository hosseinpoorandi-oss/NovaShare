using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Threading;

namespace NovaShare.App.ViewModels;

public sealed record StatusLine(string Label, string Detail, string State);

public partial class PeerRow : ObservableObject
{
    public string DeviceId { get; }
    public PeerDevice Device { get; private set; }
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _address = "";
    [ObservableProperty] private bool _isOnline;
    [ObservableProperty] private bool _isHost;
    [ObservableProperty] private string _route = "";
    [ObservableProperty] private string _lastSeen = "";
    [ObservableProperty] private string _testText = "";
    /// <summary>"", "ok", "key" (reached, key rejected) or "fail" (not reachable).</summary>
    [ObservableProperty] private string _testState = "";
    [ObservableProperty] private bool _isTesting;

    public PeerRow(PeerDevice d) { DeviceId = d.DeviceId; Device = d; }

    public void Update(PeerDevice d, string lastSeen)
    {
        Device = d; Name = d.DisplayName; IsOnline = d.IsOnline; Route = d.Route; IsHost = d.IsHost; LastSeen = lastSeen;
        Address = $"{d.IpAddress}:{(d.Port > 0 ? d.Port : SettingsService.TcpPort)}";
    }
}

public partial class DiagnosticsViewModel : PageViewModel
{
    private readonly NetworkStatus _status;
    private readonly DeviceDirectory _dir;
    private readonly LocalDeviceProvider _local;
    private readonly SettingsService _settings;
    private readonly IConnectionTester _tester;
    private readonly LocalizationService _loc;
    private readonly OnlineClient _online;
    private readonly IDialogService _dlg;
    private readonly SessionContext _session;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };

    public ObservableCollection<StatusLine> Lines { get; } = new();
    public ObservableCollection<PeerRow> Peers { get; } = new();
    public ObservableCollection<string> Hints { get; } = new();
    [ObservableProperty] private bool _hasServerUsage;
    [ObservableProperty] private string _serverUsageText = "";
    [ObservableProperty] private string _serverUsageDetail = "";
    [ObservableProperty] private double _serverUsagePercent;
    public bool IsAdmin => _session.IsAdmin;
    [ObservableProperty] private bool _hasPeers;
    [ObservableProperty] private bool _hasHints;

    public DiagnosticsViewModel(NetworkStatus status, DeviceDirectory dir, LocalDeviceProvider local, SettingsService settings,
                                IConnectionTester tester, LocalizationService loc, OnlineClient online, IDialogService dlg, SessionContext session)
    {
        _online = online; _dlg = dlg; _session = session;
        _status = status; _dir = dir; _local = local; _settings = settings; _tester = tester; _loc = loc;
        Refresh();
        _ = LoadUsageAsync();
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
    }

    private string T(string key) => _loc.T(key);

    private string Ago(DateTime t)
    {
        var s = Math.Max(0, (int)(DateTime.Now - t).TotalSeconds);
        return s < 60 ? string.Format(T("Diag_AgoSec"), s) : string.Format(T("Diag_AgoMin"), s / 60);
    }

    /// <summary>Short fingerprint of the network key: compare it on every device without revealing the key.</summary>
    private string KeyFingerprint() =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("NovaShare.fingerprint:" + _settings.NetworkKey)))[..8];

    private (bool Writable, string Text) CheckStorage()
    {
        var path = _settings.StorageLocation;
        string free = "";
        try { free = $" · {ByteSize.Format(new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace)} {T("Diag_Free")}"; } catch { }
        try
        {
            Directory.CreateDirectory(path);
            var probe = Path.Combine(path, $".probe-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "x"); File.Delete(probe);
            return (true, $"{path} — {T("Diag_Writable")}{free}");
        }
        catch { return (false, $"{path} — {T("Diag_NotWritable")}"); }
    }

    [RelayCommand]
    private void Refresh()
    {
        var me = _local.Get();
        var lines = new List<StatusLine>
        {
            new(T("Diag_ThisDevice"), $"{me.DisplayName} · {me.IpAddress} · {me.MacAddress}", "info"),
            new(T("Diag_Role"), T(_settings.IsHost ? "Diag_RoleHost" : "Diag_RoleMember"), "info"),
            new(T("Diag_Udp"), _status.DiscoveryListening ? T("Diag_Listening") : (_status.DiscoveryError ?? T("Diag_NotListening")),
                _status.DiscoveryListening ? "ok" : "fail"),
            new(T("Diag_Tcp"), _status.TransferListening ? T("Diag_Listening") : (_status.TransferError ?? T("Diag_NotListening")),
                _status.TransferListening ? "ok" : "fail"),
            new(T("Diag_Announce"), _status.LastAnnounceSent is { } a ? $"{Ago(a)} · {_status.AnnounceInterfaces} {T("Diag_Interfaces")}" : T("Diag_Never"),
                _status.LastAnnounceSent != null && _status.AnnounceInterfaces > 0 ? "ok" : "fail"),
            new(T("Diag_Packets"), _status.LastPacketReceived is { } r ? $"{Ago(r)} · {_status.PacketsReceived}" : T("Diag_Never"),
                _status.LastPacketReceived != null ? "ok" : "warn"),
            new(T("Diag_KeyFp"), KeyFingerprint(), "info"),
        };
        string onlineDetail; string onlineState;
        if (!_settings.OnlineEnabled) { onlineDetail = T("Diag_OnlineOff"); onlineState = "info"; }
        else if (_status.OnlineError != null) { onlineDetail = T(_status.OnlineError); onlineState = "fail"; }
        else if (_status.OnlineLastPing is { } ping) { onlineDetail = $"{Ago(ping)} · {_status.OnlineDevices} {T("Diag_OnlineDevices")}"; onlineState = "ok"; }
        else { onlineDetail = T("Diag_Never"); onlineState = "warn"; }
        lines.Add(new(T("Diag_Online"), onlineDetail, onlineState));
        var storage = CheckStorage();
        lines.Add(new(T("Diag_Storage"), storage.Text, storage.Writable ? "ok" : "fail"));
        Lines.Clear();
        foreach (var l in lines) Lines.Add(l);

        // devices (rows are updated in place so test results are not lost)
        foreach (var d in _dir.GetAll(false))
        {
            var seen = d.LastSeenAny == DateTime.MinValue ? T("Diag_Never") : Ago(d.LastSeenAny);
            var row = Peers.FirstOrDefault(p => p.DeviceId == d.DeviceId);
            if (row == null) { row = new PeerRow(d); Peers.Add(row); }
            row.Update(d, seen);
        }
        HasPeers = Peers.Count > 0;
        BuildHints();
    }

    private void BuildHints()
    {
        var h = new List<string>();
        if (!_status.TransferListening) h.Add(T("Diag_Hint_Tcp"));
        if (!_status.DiscoveryListening) h.Add(T("Diag_Hint_Udp"));
        if (_status.LastAnnounceSent != null && _status.AnnounceInterfaces == 0) h.Add(T("Diag_Hint_NoNic"));
        if (_status.LastPacketReceived == null && (DateTime.Now - _status.StartedAt).TotalSeconds > 20) h.Add(T("Diag_Hint_NoPackets"));
        var fails = _status.AuthFailures().Where(f => (DateTime.Now - f.Time).TotalMinutes < 10).ToList();
        if (fails.Count > 0) h.Add($"{T("Diag_Hint_Key")} ({string.Join(", ", fails.Select(f => f.Ip).Distinct())})");
        if (Peers.Any(p => p.TestState == "key")) h.Add(T("Diag_Hint_KeyPeer"));
        if (Peers.Any(p => p.TestState == "fail" && p.IsOnline)) h.Add(T("Diag_Hint_Firewall"));
        if (h.Count == 0 && Peers.Any(p => p.IsOnline)) h.Add(T("Diag_Hint_Ok"));

        if (!h.SequenceEqual(Hints))
        {
            Hints.Clear();
            foreach (var x in h) Hints.Add(x);
        }
        HasHints = Hints.Count > 0;
    }

    [RelayCommand]
    private async Task TestAsync(PeerRow row)
    {
        if (row.IsTesting) return;
        row.IsTesting = true; row.TestState = ""; row.TestText = T("Diag_Testing");
        try
        {
            var r = await _tester.TestAsync(row.Device, CancellationToken.None);
            if (r.Authenticated) { row.TestState = "ok"; row.TestText = $"{T("Diag_TestOk")} · {r.Milliseconds} ms"; }
            else if (r.Reachable) { row.TestState = "key"; row.TestText = r.Error == "Err_AuthFailed" ? T("Err_AuthFailed") : (r.Error ?? T("Err_AuthFailed")); }
            else { row.TestState = "fail"; row.TestText = T("Diag_TestUnreachable"); }
        }
        catch (Exception ex) { row.TestState = "fail"; row.TestText = ex.Message; }
        finally { row.IsTesting = false; BuildHints(); }
    }

    [RelayCommand]
    private async Task TestAllAsync() => await Task.WhenAll(Peers.ToList().Select(p => TestAsync(p)));

    private async Task LoadUsageAsync()
    {
        if (!_settings.OnlineEnabled || !OnlineCrypto.IsKeyStrong(_settings.NetworkKey)) { HasServerUsage = false; return; }
        try
        {
            var u = await _online.UsageAsync(OnlineCrypto.Derive(_settings.NetworkKey), CancellationToken.None);
            ServerUsageText = $"{ByteSize.Format(u.GroupBytes)} / {ByteSize.Format(u.GroupQuota)}";
            ServerUsagePercent = u.GroupQuota == 0 ? 0 : Math.Min(100, u.GroupBytes * 100.0 / u.GroupQuota);
            ServerUsageDetail = string.Format(T("Diag_UsageDetail"), u.GroupFiles, ByteSize.Format(u.TotalBytes), ByteSize.Format(u.Free), Math.Max(1, u.TtlHours / 24));
        }
        catch (Exception ex) { ServerUsageText = ErrorText.From(ex); ServerUsagePercent = 0; ServerUsageDetail = ""; }
        HasServerUsage = true;
    }

    [RelayCommand] private Task RefreshUsageAsync() => LoadUsageAsync();

    [RelayCommand]
    private async Task PurgeServerAsync()
    {
        if (!_session.IsAdmin || !_dlg.Confirm(T("Msg_ConfirmPurge"))) return;
        try
        {
            var n = await _online.PurgeAsync(OnlineCrypto.Derive(_settings.NetworkKey), CancellationToken.None);
            _dlg.Info(string.Format(T("Msg_Purged"), n));
        }
        catch (Exception ex) { _dlg.Error(ErrorText.From(ex)); }
        await LoadUsageAsync();
    }

    [RelayCommand]
    private async Task TestServerAsync()
    {
        try
        {
            var h = await _online.HealthAsync(CancellationToken.None);
            _dlg.Info(string.Format(T("Msg_ServerOk"), h.Php, ByteSize.Format(h.FreeBytes)));
        }
        catch (Exception ex) { _dlg.Error(ErrorText.From(ex)); }
    }

    /// <summary>Plain-text report that can be pasted into a message when asking for help.</summary>
    [RelayCommand]
    private void CopyReport()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"NovaShare diagnostics — {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        foreach (var l in Lines) sb.AppendLine($"[{l.State}] {l.Label}: {l.Detail}");
        sb.AppendLine();
        foreach (var p in Peers) sb.AppendLine($"{p.Name} ({p.Address}) online={p.IsOnline} host={p.IsHost} lastSeen={p.LastSeen} test={p.TestState} {p.TestText}");
        sb.AppendLine();
        foreach (var x in Hints) sb.AppendLine("- " + x);
        try { Clipboard.SetText(sb.ToString()); } catch { }
    }

    public override void Dispose() => _timer.Stop();
}
