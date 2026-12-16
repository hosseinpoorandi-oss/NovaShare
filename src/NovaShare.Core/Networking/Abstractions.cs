namespace NovaShare.Core.Networking;

public sealed record OutgoingFile(string Path, string FileName, long Size, string Sender, string Receiver, string Note, string SenderDeviceId);
public sealed record OutgoingText(string Text, string Sender, string SenderDeviceId);
public sealed record IncomingText(string Text, string Sender, string SenderDeviceId, string SenderDevice);
public sealed record DeliveryReceipt(string RemoteId, DateTime At, bool Declined);

/// <summary>What the receiving side asks the user before anything is accepted from another device.</summary>
public sealed record IncomingRequest(string DeviceId, string DeviceName, string Sender, string Kind, string Description, long Size);

public interface IIncomingGate
{
    Task<bool> AllowAsync(IncomingRequest request, CancellationToken ct);
}

public sealed record IncomingFile(string StoredPath, string FileName, long Size, string Sender, string Receiver, string Note, string SenderDevice);

/// <summary>
/// The seam that keeps NovaShare extensible. Version 1 ships only <see cref="LanTransferTransport"/>.
/// A future "Online" transport (relay server, cloud, ...) implements this same interface, is registered in
/// <see cref="TransportRegistry"/>, and the rest of the app (UI, database, permissions) stays untouched.
/// </summary>
public interface ITransferTransport
{
    string Kind { get; }
    event EventHandler<IncomingFile>? FileReceived;
    event EventHandler<IncomingText>? TextReceived;
    /// <summary>Raised on the sending device when the receiver has downloaded (or declined) a file that was relayed by the server.</summary>
    event EventHandler<DeliveryReceipt>? DeliveryConfirmed;
    Task SendTextAsync(PeerDevice target, OutgoingText message, CancellationToken ct);
    Task StartAsync(CancellationToken ct = default);
    Task StopAsync();
    /// <summary>Returns the transfer id when the route keeps delivery receipts (internet server); null otherwise.</summary>
    Task<string?> SendFileAsync(PeerDevice target, OutgoingFile file, IProgress<double>? progress, CancellationToken ct);
}

/// <summary>Finds other devices. LAN uses UDP broadcast; an online version could query a directory service.</summary>
public interface IDeviceDiscovery
{
    event Action<PeerDevice>? PeerSeen;
    void Start();
    void Stop();
}

/// <summary>Implemented by the administrator's PC: verifies credentials for devices that sign in over the network.</summary>
public interface IAuthHost
{
    RemoteLoginResult HandleRemoteLogin(string username, string password);
}

/// <summary>Asks an administrator PC to verify an account (used by non-admin devices).</summary>
public interface IRemoteAuthClient
{
    Task<RemoteLoginResult> LoginAsync(PeerDevice host, string networkKey, string username, string password, CancellationToken ct);
}

public sealed record ConnectionTestResult(bool Reachable, bool Authenticated, long Milliseconds, string? Error);

/// <summary>Checks whether a peer can be reached and accepts our network key (used by diagnostics).</summary>
public interface IConnectionTester
{
    Task<ConnectionTestResult> TestAsync(PeerDevice target, CancellationToken ct);
}

public sealed class TransportRegistry
{
    private readonly Dictionary<string, ITransferTransport> _map = new(StringComparer.OrdinalIgnoreCase);
    private readonly SettingsService _settings;
    public TransportRegistry(IEnumerable<ITransferTransport> transports, SettingsService settings)
    {
        _settings = settings;
        foreach (var t in transports) _map[t.Kind] = t;
    }
    public IEnumerable<ITransferTransport> All => _map.Values;
    /// <summary>Route choice: local network when the device is visible there, otherwise the internet server.</summary>
    public ITransferTransport For(PeerDevice target)
    {
        if (target.IsOnLan && _map.TryGetValue("LAN", out var lan)) return lan;
        if (target.IsOnInternet && _map.TryGetValue("ONLINE", out var online)) return online;
        // offline: with the internet server enabled the file/message waits there until the device comes online
        if (_settings.OnlineEnabled && _map.TryGetValue("ONLINE", out var relay)) return relay;
        return _map["LAN"];
    }

    public ITransferTransport? ByKind(string kind) => _map.TryGetValue(kind, out var t) ? t : null;

    public ITransferTransport Active => _map.TryGetValue(_settings.ActiveTransport, out var t) ? t : _map["LAN"];
}
