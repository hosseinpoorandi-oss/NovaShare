using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace NovaShare.Core.Services;

public sealed class SessionContext
{
    public User? CurrentUser { get; private set; }
    public bool IsAuthenticated => CurrentUser != null;
    public bool IsAdmin => CurrentUser?.IsAdmin == true;
    public event Action? Changed;

    public void SignIn(User u) { CurrentUser = u; Changed?.Invoke(); }
    public void SignOut() { CurrentUser = null; Changed?.Invoke(); }
    public bool Can(Permission p) => CurrentUser?.Has(p) == true;
    public void Require(Permission p) { if (!Can(p)) throw new UnauthorizedAccessException(p.ToString()); }
    public void RequireAdmin() { if (!IsAdmin) throw new UnauthorizedAccessException("admin"); }
}

public sealed class SettingsService
{
    private readonly SettingsRepository _repo;
    private readonly Dictionary<string, string> _cache;
    private readonly object _gate = new();
    public event Action<string>? Changed;

    public const int TcpPort = 45455;

    public SettingsService(SettingsRepository repo) { _repo = repo; _cache = repo.All(); }

    public string Get(string key, string def = "") { lock (_gate) return _cache.TryGetValue(key, out var v) ? v : def; }
    public void Set(string key, string value)
    {
        lock (_gate) _cache[key] = value;
        _repo.Set(key, value);
        Changed?.Invoke(key);
    }
    private bool GetBool(string key, bool def) => Get(key, def ? "1" : "0") == "1";
    private void SetBool(string key, bool v) => Set(key, v ? "1" : "0");

    public string Language { get => Get("Language", "en"); set => Set("Language", value); }
    public string Theme { get => Get("Theme", "Dark"); set => Set("Theme", value); }
    public bool StartWithWindows { get => GetBool("StartWithWindows", true); set => SetBool("StartWithWindows", value); }
    public bool AllowScreenView { get => GetBool("AllowScreenView", true); set => SetBool("AllowScreenView", value); }
    public bool RequireApproval { get => GetBool("RequireApproval", true); set => SetBool("RequireApproval", value); }
    public bool ConfirmEveryFile { get => GetBool("ConfirmEveryFile", false); set => SetBool("ConfirmEveryFile", value); }
    /// <summary>Minutes without any input before the user is signed out (0 = never).</summary>
    public int IdleLogoutMinutes { get => int.TryParse(Get("IdleLogoutMinutes", "10"), out var v) ? v : 10; set => Set("IdleLogoutMinutes", value.ToString()); }
    public bool OnlineEnabled { get => GetBool("OnlineEnabled", false); set => SetBool("OnlineEnabled", value); }
    public string OnlineServerUrl { get => Get("OnlineServerUrl", "https://seoirani.ir/novashare/api.php"); set => Set("OnlineServerUrl", value); }
    public string Accent { get => Get("Accent", "Aurora"); set => Set("Accent", value); }
    public bool AutoRefresh { get => GetBool("AutoRefresh", true); set => SetBool("AutoRefresh", value); }
    public bool AnimatedBackground { get => GetBool("AnimatedBackground", true); set => SetBool("AnimatedBackground", value); }
    public bool Notifications { get => GetBool("Notifications", true); set => SetBool("Notifications", value); }
    public string StorageLocation { get => Get("StorageLocation", AppPaths.DefaultStorage); set => Set("StorageLocation", value); }
    /// <summary>Shared LAN passphrase: devices only exchange files with peers that know it.</summary>
    public string NetworkKey { get => Get("NetworkKey", "NovaShare-LAN"); set => Set("NetworkKey", value); }
    public string SystemName { get => Get("SystemName", Environment.MachineName); set => Set("SystemName", value); }
    /// <summary>True on the administrator's PC (the device that created the first admin account and owns all accounts).</summary>
    public bool IsHost { get => GetBool("IsHost", false); set => SetBool("IsHost", value); }
    public string ActiveTransport { get => Get("Transport", "LAN"); set => Set("Transport", value); }
    public string DeviceId
    {
        get
        {
            var id = Get("DeviceId");
            if (string.IsNullOrEmpty(id)) { id = Guid.NewGuid().ToString("N"); Set("DeviceId", id); }
            return id;
        }
    }
}

public sealed class ActivityLog
{
    private readonly ActivityRepository _repo;
    private readonly SessionContext _session;
    public ActivityLog(ActivityRepository repo, SessionContext session) { _repo = repo; _session = session; }

    public void Log(string type, string message, string? username = null)
    {
        try
        {
            _repo.Insert(new ActivityEntry
            {
                Type = type, Message = message, Timestamp = DateTime.Now,
                Username = username ?? _session.CurrentUser?.Username ?? "system"
            });
        }
        catch { /* logging must never crash the app */ }
    }

    /// <summary>Administrators see everything, other users only their own entries.</summary>
    public List<ActivityEntry> Query(string? search, int limit = 500) =>
        _repo.Query(search, _session.IsAdmin ? null : _session.CurrentUser?.Username ?? "\0", limit);
}

public sealed class AuthService : IAuthHost
{
    private readonly UserRepository _users;
    private readonly SessionContext _session;
    private readonly ActivityLog _log;
    private readonly SettingsService _settings;
    private readonly Dictionary<string, (int Fails, DateTime Until)> _fails = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Regex UsernameRx = new(@"^[A-Za-z0-9_.-]{3,32}$", RegexOptions.Compiled);

    public AuthService(UserRepository users, SessionContext session, ActivityLog log, SettingsService settings)
    { _users = users; _session = session; _log = log; _settings = settings; }

    public bool HasUsers => _users.Count() > 0;
    public bool NeedsSetup => !HasUsers;

    private User VerifyCredentials(string username, string password)
    {
        username = username.Trim();
        lock (_fails)
            if (_fails.TryGetValue(username, out var f) && f.Until > DateTime.UtcNow) throw new NovaException("Err_Locked");

        var u = _users.GetByUsername(username);
        if (u == null || !PasswordHasher.Verify(password, u.PasswordHash))
        {
            lock (_fails)
            {
                _fails.TryGetValue(username, out var f);
                var n = f.Fails + 1;
                _fails[username] = n >= 5 ? (0, DateTime.UtcNow.AddMinutes(5)) : (n, DateTime.MinValue);
            }
            _log.Log("Error", $"Failed login attempt for '{username}'", username);
            throw new NovaException("Err_BadCredentials");
        }
        if (!u.IsActive) throw new NovaException("Err_Disabled");
        lock (_fails) _fails.Remove(username);
        return u;
    }

    public User Login(string username, string password)
    {
        var u = VerifyCredentials(username, password);
        _session.SignIn(u);
        _log.Log("Login", "Signed in", u.Username);
        return u;
    }

    /// <summary>Server side of network sign-in. Only the administrator's PC answers.</summary>
    public RemoteLoginResult HandleRemoteLogin(string username, string password)
    {
        if (!_settings.IsHost) return new RemoteLoginResult(false, "Err_NotHost", null);
        try
        {
            var u = VerifyCredentials(username ?? "", password ?? "");
            _log.Log("Login", "Signed in from another device", u.Username);
            return new RemoteLoginResult(true, null, new RemoteUser(u.Username, u.DisplayName, u.PasswordHash, (int)u.Role,
                u.IsActive, u.CanUpload, u.CanDownload, u.CanDelete, u.CanManageFiles));
        }
        catch (NovaException ex) { return new RemoteLoginResult(false, ex.Message, null); }
    }

    /// <summary>Client side: stores/refreshes the account received from the administrator's PC (enables offline sign-in).</summary>
    public void CacheUser(RemoteUser r)
    {
        var u = new User
        {
            Username = r.Username, DisplayName = r.DisplayName, Role = (UserRole)r.Role, IsActive = r.IsActive,
            CanUpload = r.CanUpload, CanDownload = r.CanDownload, CanDelete = r.CanDelete, CanManageFiles = r.CanManageFiles
        };
        var existing = _users.GetByUsername(r.Username);
        if (existing == null) { u.PasswordHash = r.PasswordHash; _users.Insert(u); }
        else { u.Id = existing.Id; _users.Update(u); _users.SetPassword(existing.Id, r.PasswordHash); }
    }

    public void DisableCached(string username)
    {
        var u = _users.GetByUsername(username.Trim());
        if (u == null) return;
        u.IsActive = false; _users.Update(u);
    }

    public void Logout()
    {
        if (_session.CurrentUser != null) _log.Log("Logout", "Signed out");
        _session.SignOut();
    }

    /// <summary>Only possible while no user exists (first run, "sign up as administrator"). This device becomes the host.</summary>
    public void CreateInitialAdmin(string username, string password)
    {
        if (HasUsers) throw new UnauthorizedAccessException();
        Validate(username, password);
        _users.Insert(new User
        {
            Username = username.Trim(), DisplayName = username.Trim(), PasswordHash = PasswordHasher.Hash(password),
            Role = UserRole.Administrator, IsActive = true, CanUpload = true, CanDownload = true, CanDelete = true, CanManageFiles = true
        });
        _settings.IsHost = true;
        _log.Log("UserMgmt", $"Administrator '{username.Trim()}' created", username.Trim());
    }

    // ---- user management: administrator signed in on the administrator's PC only
    private void RequireManage()
    {
        _session.RequireAdmin();
        if (!_settings.IsHost) throw new NovaException("Err_UsersOnlyHost");
    }

    public List<User> ListUsers() { RequireManage(); return _users.All(); }

    public void CreateUser(User u, string password)
    {
        RequireManage();
        Validate(u.Username, password);
        if (_users.GetByUsername(u.Username.Trim()) != null) throw new NovaException("Err_UsernameTaken");
        u.Username = u.Username.Trim();
        if (string.IsNullOrWhiteSpace(u.DisplayName)) u.DisplayName = u.Username;
        u.PasswordHash = PasswordHasher.Hash(password);
        u.CreatedAt = DateTime.Now;
        _users.Insert(u);
        _log.Log("UserMgmt", $"User '{u.Username}' created");
    }

    public void UpdateUser(User u)
    {
        RequireManage();
        var existing = _users.Get(u.Id) ?? throw new NovaException("Err_NoSelection");
        if (existing.IsAdmin && (!u.IsAdmin || !u.IsActive)) EnsureNotLastAdmin(existing);
        if (string.IsNullOrWhiteSpace(u.DisplayName)) u.DisplayName = existing.Username;
        _users.Update(u);
        _log.Log("UserMgmt", $"User '{existing.Username}' updated");
    }

    public void SetActive(int id, bool active)
    {
        RequireManage();
        var u = _users.Get(id) ?? throw new NovaException("Err_NoSelection");
        if (!active) { if (u.Id == _session.CurrentUser?.Id) throw new NovaException("Err_Self"); EnsureNotLastAdmin(u); }
        u.IsActive = active;
        _users.Update(u);
        _log.Log("UserMgmt", $"User '{u.Username}' {(active ? "activated" : "disabled")}");
    }

    public void ResetPassword(int id, string newPassword)
    {
        RequireManage();
        if (newPassword.Length < 8) throw new NovaException("Err_PasswordShort");
        var u = _users.Get(id) ?? throw new NovaException("Err_NoSelection");
        _users.SetPassword(id, PasswordHasher.Hash(newPassword));
        _log.Log("UserMgmt", $"Password reset for '{u.Username}'");
    }

    public void DeleteUser(int id)
    {
        RequireManage();
        var u = _users.Get(id) ?? throw new NovaException("Err_NoSelection");
        if (u.Id == _session.CurrentUser?.Id) throw new NovaException("Err_Self");
        EnsureNotLastAdmin(u);
        _users.Delete(id);
        _log.Log("UserMgmt", $"User '{u.Username}' deleted");
    }

    private void EnsureNotLastAdmin(User target)
    {
        if (target.IsAdmin && target.IsActive && _users.All().Count(x => x.IsAdmin && x.IsActive) <= 1)
            throw new NovaException("Err_LastAdmin");
    }

    private static void Validate(string username, string password)
    {
        if (!UsernameRx.IsMatch(username?.Trim() ?? "")) throw new NovaException("Err_UsernameInvalid");
        if ((password ?? "").Length < 8) throw new NovaException("Err_PasswordShort");
    }
}

/// <summary>Builds the description of this machine that is announced on the LAN.</summary>
public sealed class LocalDeviceProvider
{
    private readonly SettingsService _settings;
    private readonly string _deviceType;
    public LocalDeviceProvider(SettingsService settings, string deviceType) { _settings = settings; _deviceType = deviceType; }

    public string DeviceId => _settings.DeviceId;

    public PeerDevice Get()
    {
        var nic = PrimaryNic();
        var mac = nic?.GetPhysicalAddress().ToString() ?? "";
        var ip = nic?.GetIPProperties().UnicastAddresses
            .FirstOrDefault(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)?.Address.ToString() ?? "127.0.0.1";
        var v = Environment.OSVersion.Version;
        return new PeerDevice
        {
            DeviceId = _settings.DeviceId,
            SystemName = _settings.SystemName,
            ComputerName = Environment.MachineName,
            UserName = Environment.UserName,
            DeviceType = _deviceType,
            IpAddress = ip,
            Port = SettingsService.TcpPort,
            MacAddress = string.Join(":", Enumerable.Range(0, mac.Length / 2).Select(i => mac.Substring(i * 2, 2))),
            OperatingSystem = OperatingSystem.IsWindows() ? (v.Build >= 22000 ? "Windows 11" : "Windows 10") : RuntimeInformation.OSDescription,
            OsVersion = v.ToString(),
            LastSeen = DateTime.Now,
            IsLocal = true,
            IsHost = _settings.IsHost
        };
    }

    private static NetworkInterface? PrimaryNic() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up
                    && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
        .OrderByDescending(n => n.GetIPProperties().GatewayAddresses.Any())
        .FirstOrDefault();
}

/// <summary>Merges discovered LAN peers with persisted devices and this machine.</summary>
public sealed class DeviceDirectory
{
    private readonly DeviceRepository _repo;
    private readonly LocalDeviceProvider _local;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, PeerDevice> _peers = new();
    public event Action? Changed;

    public DeviceDirectory(DeviceRepository repo, LocalDeviceProvider local, IEnumerable<IDeviceDiscovery> discoveries)
    {
        _repo = repo; _local = local;
        foreach (var d in repo.All()) if (d.DeviceId != local.DeviceId) _peers[d.DeviceId] = d;
        foreach (var discovery in discoveries) discovery.PeerSeen += OnSeen;
    }

    /// <summary>Merges sightings from the local network and from the internet server into one entry per device.</summary>
    private void OnSeen(PeerDevice d)
    {
        var now = DateTime.Now;
        var merged = _peers.AddOrUpdate(d.DeviceId,
            _ => { if (d.FromInternet) d.LastSeenOnline = now; else d.LastSeen = now; return d; },
            (_, old) =>
            {
                old.SystemName = d.SystemName; old.ComputerName = d.ComputerName; old.UserName = d.UserName; old.DeviceType = d.DeviceType;
                old.MacAddress = d.MacAddress; old.OperatingSystem = d.OperatingSystem; old.OsVersion = d.OsVersion; old.IsHost = d.IsHost;
                if (d.FromInternet) old.LastSeenOnline = now;
                else { old.IpAddress = d.IpAddress; old.Port = d.Port; old.LastSeen = now; }
                return old;
            });
        try { _repo.Upsert(merged); } catch { }
        Changed?.Invoke();
    }

    public PeerDevice? Find(string deviceId) => _peers.TryGetValue(deviceId, out var d) ? d : null;

    public IReadOnlyList<PeerDevice> GetAll(bool includeLocal = true)
    {
        var list = _peers.Values.OrderByDescending(p => p.IsOnline).ThenBy(p => p.DisplayName).ToList();
        if (includeLocal) list.Insert(0, _local.Get());
        return list;
    }
}
