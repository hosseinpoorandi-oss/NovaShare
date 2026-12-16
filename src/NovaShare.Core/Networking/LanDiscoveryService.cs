using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace NovaShare.Core.Networking;

/// <summary>UDP broadcast discovery on the local subnet(s). No internet access required.</summary>
public sealed class LanDiscoveryService : IDeviceDiscovery, IDisposable
{
    public const int DiscoveryPort = 45454;
    private sealed record Announcement(string App, int V, string DeviceId, string SystemName, string ComputerName, string UserName,
        string DeviceType, string MacAddress, string OperatingSystem, string OsVersion, int Port, bool IsHost = false);

    private readonly LocalDeviceProvider _local;
    private CancellationTokenSource? _cts;
    public event Action<PeerDevice>? PeerSeen;

    private readonly NetworkStatus _status;
    public LanDiscoveryService(LocalDeviceProvider local, NetworkStatus status) { _local = local; _status = status; }

    public void Start()
    {
        Stop();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _ = Task.Run(() => ListenLoopAsync(ct));
        _ = Task.Run(() => AnnounceLoopAsync(ct));
    }

    public void Stop() { _cts?.Cancel(); _cts = null; }
    public void Dispose() => Stop();

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var udp = new UdpClient { ExclusiveAddressUse = false };
                udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                udp.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
                _status.DiscoveryListening = true; _status.DiscoveryError = null;
                while (!ct.IsCancellationRequested)
                {
                    var res = await udp.ReceiveAsync(ct);
                    Handle(res);
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                _status.DiscoveryListening = false; _status.DiscoveryError = ex.Message;
                await Task.Delay(2000, ct).ContinueWith(_ => { });
            }
        }
    }

    private void Handle(UdpReceiveResult res)
    {
        try
        {
            if (res.Buffer.Length > 4096) return;
            var a = JsonSerializer.Deserialize<Announcement>(res.Buffer);
            if (a is not { App: "NovaShare" } || a.DeviceId == _local.DeviceId || a.Port is < 1 or > 65535) return;
            _status.LastPacketReceived = DateTime.Now; _status.PacketsReceived++;
            PeerSeen?.Invoke(new PeerDevice
            {
                DeviceId = a.DeviceId, SystemName = a.SystemName, ComputerName = a.ComputerName, UserName = a.UserName,
                DeviceType = a.DeviceType, MacAddress = a.MacAddress, OperatingSystem = a.OperatingSystem, OsVersion = a.OsVersion,
                Port = a.Port, IsHost = a.IsHost, IpAddress = res.RemoteEndPoint.Address.ToString(), LastSeen = DateTime.Now
            });
        }
        catch { /* ignore foreign / malformed packets */ }
    }

    private async Task AnnounceLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var d = _local.Get();
                var data = JsonSerializer.SerializeToUtf8Bytes(new Announcement("NovaShare", 1, d.DeviceId, d.SystemName, d.ComputerName,
                    d.UserName, d.DeviceType, d.MacAddress, d.OperatingSystem, d.OsVersion, d.Port, d.IsHost));
                int sentOn = 0;
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) continue;
                        try
                        {
                            var ip = ua.Address.GetAddressBytes(); var m = ua.IPv4Mask.GetAddressBytes();
                            var bc = new IPAddress(ip.Select((b, i) => (byte)(b | ~m[i])).ToArray());
                            using var u = new UdpClient(new IPEndPoint(ua.Address, 0)) { EnableBroadcast = true };
                            await u.SendAsync(data, data.Length, new IPEndPoint(bc, DiscoveryPort));
                            await u.SendAsync(data, data.Length, new IPEndPoint(IPAddress.Broadcast, DiscoveryPort));
                            sentOn++;
                        }
                        catch { }
                    }
                }
                _status.LastAnnounceSent = DateTime.Now; _status.AnnounceInterfaces = sentOn;
            }
            catch { }
            try { await Task.Delay(4000, ct); } catch (OperationCanceledException) { return; }
        }
    }
}
