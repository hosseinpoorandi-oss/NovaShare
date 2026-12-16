using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NovaShare.Core.Online;

/// <summary>Device description that is sealed before it is shown to the server.</summary>
public sealed class OnlineInfo
{
    public string DeviceId { get; set; } = "";
    public string SystemName { get; set; } = "";
    public string ComputerName { get; set; } = "";
    public string UserName { get; set; } = "";
    public string DeviceType { get; set; } = "";
    public string MacAddress { get; set; } = "";
    public string OperatingSystem { get; set; } = "";
    public string OsVersion { get; set; } = "";
    public bool IsHost { get; set; }
}

public sealed class OnlineMeta
{
    public string FileName { get; set; } = "";
    public long Size { get; set; }
    public string Sha256 { get; set; } = "";
    public string Sender { get; set; } = "";
    public string Receiver { get; set; } = "";
    public string Note { get; set; } = "";
    public string SenderDevice { get; set; } = "";
    public string SenderDeviceId { get; set; } = "";
    public string Text { get; set; } = "";
}

/// <summary>Tells the server "I am online" every 15 s and learns which other devices of the group are online (internet route).</summary>
public sealed class OnlinePresence : IDeviceDiscovery
{
    private readonly OnlineClient _client;
    private readonly SettingsService _settings;
    private readonly LocalDeviceProvider _local;
    private readonly NetworkStatus _status;
    private CancellationTokenSource? _cts;
    public event Action<PeerDevice>? PeerSeen;

    public OnlinePresence(OnlineClient client, SettingsService settings, LocalDeviceProvider local, NetworkStatus status)
    { _client = client; _settings = settings; _local = local; _status = status; }

    public void Start()
    {
        Stop();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _ = Task.Run(() => LoopAsync(ct));
    }

    public void Stop() { _cts?.Cancel(); _cts = null; }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                _status.OnlineEnabled = _settings.OnlineEnabled;
                if (!_settings.OnlineEnabled) _status.OnlineError = null;
                else if (!OnlineCrypto.IsKeyStrong(_settings.NetworkKey)) _status.OnlineError = "Err_OnlineKeyWeak";
                else await PingOnceAsync(ct);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { _status.OnlineError = ex.Message; }
            try { await Task.Delay(15_000, ct); } catch (OperationCanceledException) { return; }
        }
    }

    private async Task PingOnceAsync(CancellationToken ct)
    {
        var keys = OnlineCrypto.Derive(_settings.NetworkKey);
        var me = _local.Get();
        var info = new OnlineInfo
        {
            DeviceId = me.DeviceId, SystemName = me.SystemName, ComputerName = me.ComputerName, UserName = me.UserName, DeviceType = me.DeviceType,
            MacAddress = me.MacAddress, OperatingSystem = me.OperatingSystem, OsVersion = me.OsVersion, IsHost = me.IsHost
        };
        var sealedInfo = Convert.ToBase64String(OnlineCrypto.Seal(keys.EncKey, JsonSerializer.SerializeToUtf8Bytes(info), "info"));
        var devices = await _client.PingAsync(keys, me.DeviceId, sealedInfo, me.IsHost, ct);
        _status.OnlineLastPing = DateTime.Now; _status.OnlineError = null; _status.OnlineDevices = devices.Count(d => d.Age <= 45);

        foreach (var d in devices)
        {
            if (d.Age > 45) continue; // not heard from recently = offline
            try
            {
                var i = JsonSerializer.Deserialize<OnlineInfo>(OnlineCrypto.Open(keys.EncKey, Convert.FromBase64String(d.Info), "info"));
                if (i == null || i.DeviceId != d.Device) continue;
                PeerSeen?.Invoke(new PeerDevice
                {
                    DeviceId = d.Device, SystemName = i.SystemName, ComputerName = i.ComputerName, UserName = i.UserName, DeviceType = i.DeviceType,
                    MacAddress = i.MacAddress, OperatingSystem = i.OperatingSystem, OsVersion = i.OsVersion, IsHost = i.IsHost || d.Host, FromInternet = true
                });
            }
            catch { /* not decryptable with our key: belongs to somebody else, ignore */ }
        }
    }
}

/// <summary>
/// Internet route: files and messages are cut into 4 MB pieces, sealed on this device and stored on the web server until the
/// receiving device downloads and decrypts them. Used only when the other device is not reachable on the local network.
/// </summary>
public sealed class OnlineTransferTransport : ITransferTransport
{
    public string Kind => "ONLINE";
    public event EventHandler<IncomingFile>? FileReceived;
    public event EventHandler<IncomingText>? TextReceived;
    public event EventHandler<DeliveryReceipt>? DeliveryConfirmed;

    private readonly IIncomingGate _gate;
    private const int ChunkSize = 4 * 1024 * 1024;
    private readonly OnlineClient _client;
    private readonly SettingsService _settings;
    private readonly LocalDeviceProvider _local;
    private readonly NetworkStatus _status;
    private readonly HashSet<string> _done = new();
    private readonly Dictionary<string, int> _failures = new();
    private CancellationTokenSource? _cts;

    public OnlineTransferTransport(OnlineClient client, SettingsService settings, LocalDeviceProvider local, NetworkStatus status, IIncomingGate gate)
    { _client = client; _settings = settings; _local = local; _status = status; _gate = gate; }

    public Task StartAsync(CancellationToken ct = default)
    {
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _ = Task.Run(() => PollLoopAsync(token));
        return Task.CompletedTask;
    }

    public Task StopAsync() { _cts?.Cancel(); return Task.CompletedTask; }

    private OnlineKeys Keys()
    {
        if (!_settings.OnlineEnabled) throw new NovaException("Err_OnlineDisabled");
        if (!OnlineCrypto.IsKeyStrong(_settings.NetworkKey)) throw new NovaException("Err_OnlineKeyWeak");
        return OnlineCrypto.Derive(_settings.NetworkKey);
    }

    // ---------------------------------------------------------------- receive
    private async Task PollLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_settings.OnlineEnabled && OnlineCrypto.IsKeyStrong(_settings.NetworkKey)) await PollOnceAsync(ct);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { _status.OnlineError = ex.Message; }
            try { await Task.Delay(10_000, ct); } catch (OperationCanceledException) { return; }
        }
    }

    private async Task PollOnceAsync(CancellationToken ct)
    {
        var keys = Keys();
        var me = _local.DeviceId;

        try // receipts for files that this device sent and the receiver has now downloaded (or declined)
        {
            foreach (var r in await _client.ReceiptsAsync(keys, me, ct))
                DeliveryConfirmed?.Invoke(this, new DeliveryReceipt(r.Id, DateTimeOffset.FromUnixTimeSeconds(r.At).LocalDateTime, r.Declined));
        }
        catch (OperationCanceledException) { throw; }
        catch { /* a failed receipt request must not stop receiving */ }

        foreach (var item in await _client.InboxAsync(keys, me, ct))
        {
            lock (_done) if (_done.Contains(item.Id)) continue;
            if (_failures.TryGetValue(item.Id, out var f) && f >= 3) continue;
            try
            {
                await ReceiveAsync(keys, me, item, ct);
                lock (_done) _done.Add(item.Id);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _failures[item.Id] = _failures.GetValueOrDefault(item.Id) + 1;
                _status.OnlineError = ex.Message;
            }
        }
    }

    private async Task ReceiveAsync(OnlineKeys keys, string me, InboxItem item, CancellationToken ct)
    {
        var meta = JsonSerializer.Deserialize<OnlineMeta>(Encoding.UTF8.GetString(
            OnlineCrypto.Open(keys.EncKey, Convert.FromBase64String(item.Meta), "meta"))) ?? throw new InvalidDataException("meta");

        var allowed = await _gate.AllowAsync(new IncomingRequest(meta.SenderDeviceId, meta.SenderDevice, meta.Sender, item.Kind, meta.FileName, meta.Size), ct);
        if (!allowed)
        {
            await _client.AckAsync(keys, item.Id, me, ct, declined: true); // deletes it from the server and tells the sender
            return;
        }

        if (item.Kind == "text")
        {
            TextReceived?.Invoke(this, new IncomingText(meta.Text, meta.Sender, meta.SenderDeviceId, meta.SenderDevice));
            await _client.AckAsync(keys, item.Id, me, ct);
            return;
        }

        var dir = Path.Combine(_settings.StorageLocation, "Received");
        Directory.CreateDirectory(dir);
        string? part = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var fs = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                for (int n = 0; n < item.Chunks; n++)
                {
                    var enc = await _client.GetChunkAsync(keys, item.Id, me, n, ct);
                    var plain = OnlineCrypto.Open(keys.EncKey, enc, $"{item.Id}:{n}");
                    sha.AppendData(plain);
                    await fs.WriteAsync(plain, ct);
                }
            }
            if (!CryptographicOperations.FixedTimeEquals(sha.GetHashAndReset(), Convert.FromHexString(meta.Sha256)))
                throw new IOException("Downloaded file is damaged");

            var final = FileNaming.Unique(dir, meta.FileName);
            File.Move(part, final);
            part = null;
            FileReceived?.Invoke(this, new IncomingFile(final, Path.GetFileName(final), meta.Size, meta.Sender, meta.Receiver, meta.Note, meta.SenderDevice));
            await _client.AckAsync(keys, item.Id, me, ct);
        }
        finally { if (part != null) { try { File.Delete(part); } catch { } } }
    }

    // ---------------------------------------------------------------- send
    private static async Task RetryAsync(Func<Task> action, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { await action(); return; }
            catch (NovaException ex) when (attempt < 3 && ex.Message is "Err_OnlineUnreachable" or "Err_OnlineServer") { await Task.Delay(1500 * attempt, ct); }
        }
    }

    public async Task<string?> SendFileAsync(PeerDevice target, OutgoingFile file, IProgress<double>? progress, CancellationToken ct)
    {
        var keys = Keys();
        var me = _local.Get();
        int chunks = (int)((file.Size + ChunkSize - 1) / ChunkSize);
        var id = await _client.InitAsync(keys, me.DeviceId, target.DeviceId, "file", file.Size, chunks, ct);

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var fs = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        var buf = new byte[ChunkSize];
        for (int n = 0; n < chunks; n++)
        {
            int read = 0;
            while (read < buf.Length)
            {
                int r = await fs.ReadAsync(buf.AsMemory(read, buf.Length - read), ct);
                if (r == 0) break;
                read += r;
            }
            sha.AppendData(buf, 0, read);
            var sealedChunk = OnlineCrypto.Seal(keys.EncKey, buf.AsSpan(0, read).ToArray(), $"{id}:{n}");
            int index = n;
            await RetryAsync(() => _client.ChunkAsync(keys, id, index, sealedChunk, ct), ct);
            progress?.Report((double)(n + 1) / chunks);
        }

        var meta = new OnlineMeta
        {
            FileName = file.FileName, Size = file.Size, Sha256 = Convert.ToHexString(sha.GetHashAndReset()), Sender = file.Sender,
            Receiver = file.Receiver, Note = file.Note, SenderDevice = me.DisplayName, SenderDeviceId = me.DeviceId
        };
        var sealedMeta = Convert.ToBase64String(OnlineCrypto.Seal(keys.EncKey, JsonSerializer.SerializeToUtf8Bytes(meta), "meta"));
        await RetryAsync(() => _client.DoneAsync(keys, id, sealedMeta, ct), ct);
        progress?.Report(1);
        return id;
    }

    public async Task SendTextAsync(PeerDevice target, OutgoingText message, CancellationToken ct)
    {
        var keys = Keys();
        var me = _local.Get();
        var id = await _client.InitAsync(keys, me.DeviceId, target.DeviceId, "text", message.Text.Length, 0, ct);
        var meta = new OnlineMeta { Text = message.Text, Sender = message.Sender, SenderDevice = me.DisplayName, SenderDeviceId = me.DeviceId };
        var sealedMeta = Convert.ToBase64String(OnlineCrypto.Seal(keys.EncKey, JsonSerializer.SerializeToUtf8Bytes(meta), "meta"));
        await RetryAsync(() => _client.DoneAsync(keys, id, sealedMeta, ct), ct);
    }
}
