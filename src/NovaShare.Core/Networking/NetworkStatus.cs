namespace NovaShare.Core.Networking;

/// <summary>Live health of the network layer, shown on the diagnostics page.</summary>
public sealed class NetworkStatus
{
    private readonly object _gate = new();
    private readonly List<(DateTime Time, string Ip)> _authFailures = new();

    public DateTime StartedAt { get; } = DateTime.Now;
    public bool DiscoveryListening { get; set; }
    public string? DiscoveryError { get; set; }
    public bool TransferListening { get; set; }
    public string? TransferError { get; set; }
    public DateTime? LastAnnounceSent { get; set; }
    public int AnnounceInterfaces { get; set; }
    public DateTime? LastPacketReceived { get; set; }
    public long PacketsReceived { get; set; }
    public long ConnectionsAccepted { get; set; }
    public bool OnlineEnabled { get; set; }
    public DateTime? OnlineLastPing { get; set; }
    public string? OnlineError { get; set; }
    public int OnlineDevices { get; set; }

    public void RecordAuthFailure(string ip)
    {
        lock (_gate)
        {
            _authFailures.Add((DateTime.Now, ip));
            if (_authFailures.Count > 10) _authFailures.RemoveAt(0);
        }
    }

    public List<(DateTime Time, string Ip)> AuthFailures() { lock (_gate) return _authFailures.ToList(); }
}
