namespace NovaShare.Core.Services;

/// <summary>
/// Sign-in orchestration.
/// Administrator's PC: accounts are local and authoritative.
/// Any other device: the account is verified by the administrator's PC over the LAN and cached locally,
/// so permission changes apply on the next sign-in and the user can still sign in when the admin PC is off.
/// </summary>
public sealed class SignInService
{
    private readonly AuthService _auth;
    private readonly DeviceDirectory _directory;
    private readonly IRemoteAuthClient _client;
    private readonly SettingsService _settings;

    public SignInService(AuthService auth, DeviceDirectory directory, IRemoteAuthClient client, SettingsService settings)
    { _auth = auth; _directory = directory; _client = client; _settings = settings; }

    public async Task<User> SignInAsync(string username, string password, string? networkKey, CancellationToken ct)
    {
        if (_settings.IsHost) return _auth.Login(username, password);

        var key = string.IsNullOrWhiteSpace(networkKey) ? _settings.NetworkKey : networkKey.Trim();
        var hosts = await WaitForHostsAsync(_auth.HasUsers ? 3 : 8, ct);

        NovaException? last = null;
        foreach (var host in hosts)
        {
            try
            {
                var res = await _client.LoginAsync(host, key, username.Trim(), password, ct);
                if (res.Ok && res.User != null)
                {
                    _settings.NetworkKey = key;
                    _auth.CacheUser(res.User);
                    return _auth.Login(username, password);
                }
                if (res.Error == "Err_NotHost") continue;
                if (res.Error == "Err_Disabled") _auth.DisableCached(username);
                throw new NovaException(res.Error ?? "Err_BadCredentials");
            }
            catch (NovaException ex) when (ex.Message is "Err_Unreachable" or "Err_AuthFailed") { last = ex; }
        }

        if (_auth.HasUsers) return _auth.Login(username, password); // admin PC offline: cached account
        throw last ?? new NovaException("Err_NoHost");
    }

    private async Task<List<PeerDevice>> WaitForHostsAsync(int seconds, CancellationToken ct)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            var hosts = _directory.GetAll(false).Where(d => d.IsHost && d.IsOnline).ToList();
            if (hosts.Count > 0 || DateTime.UtcNow >= until) return hosts;
            await Task.Delay(400, ct);
        }
    }
}
