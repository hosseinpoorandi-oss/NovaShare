using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace NovaShare.Core.Networking;

/// <summary>
/// Direct device-to-device transfer over TCP (also carries sign-in requests to the administrator's PC).
/// Security: TLS 1.2/1.3 (self-signed cert) + mutual challenge/response using the shared network key (HMAC-SHA256),
/// bound to the server certificate hash so a man-in-the-middle cannot relay the handshake; every file is SHA-256 verified.
/// </summary>
public sealed class LanTransferTransport : ITransferTransport, IRemoteAuthClient, IConnectionTester
{
    private readonly IIncomingGate _gate;
    public string Kind => "LAN";
    public event EventHandler<IncomingFile>? FileReceived;
    public event EventHandler<IncomingText>? TextReceived;
    public event EventHandler<DeliveryReceipt>? DeliveryConfirmed; // the LAN route confirms delivery directly ("OK" from the receiver)

    private sealed record Request(string Type, string FileName = "", long Size = 0, string Sender = "", string Receiver = "",
        string Note = "", string SenderDevice = "", string Username = "", string Password = "", string SenderDeviceId = "");

    private sealed class Conn : IDisposable
    {
        public TcpClient Tcp { get; }
        public SslStream Ssl { get; }
        public Conn(TcpClient tcp, SslStream ssl) { Tcp = tcp; Ssl = ssl; }
        public void Dispose() { Ssl.Dispose(); Tcp.Dispose(); }
    }

    private readonly SettingsService _settings;
    private readonly LocalDeviceProvider _local;
    private readonly IAuthHost _authHost;
    private readonly NetworkStatus _status;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private X509Certificate2? _cert;

    public LanTransferTransport(SettingsService settings, LocalDeviceProvider local, IAuthHost authHost, NetworkStatus status, IIncomingGate gate)
    { _settings = settings; _local = local; _authHost = authHost; _status = status; _gate = gate; }

    public Task StartAsync(CancellationToken ct = default)
    {
        _cert = SelfSignedCert.Create();
        _cts = new CancellationTokenSource();
        try
        {
            _listener = new TcpListener(IPAddress.Any, SettingsService.TcpPort);
            _listener.Start();
            _status.TransferListening = true; _status.TransferError = null;
        }
        catch (Exception ex)
        {
            _status.TransferListening = false; _status.TransferError = ex.Message;
            return Task.CompletedTask;
        }
        var token = _cts.Token;
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync(token);
                    _ = Task.Run(() => HandleAsync(client, token));
                }
                catch (OperationCanceledException) { return; }
                catch { await Task.Delay(500); }
            }
        });
        return Task.CompletedTask;
    }

    public Task StopAsync() { _cts?.Cancel(); _listener?.Stop(); return Task.CompletedTask; }

    // ------------------------------------------------------------------ server side
    private async Task HandleAsync(TcpClient client, CancellationToken ct)
    {
        using var _ = client;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        string? partFile = null;
        try
        {
            client.NoDelay = true;
            using var ssl = new SslStream(client.GetStream(), false);
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = _cert, ClientCertificateRequired = false,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            }, cts.Token);

            _status.ConnectionsAccepted++;
            var certHash = _cert!.GetCertHash(HashAlgorithmName.SHA256);
            var key = DeriveKey(_settings.NetworkKey);
            var nonceS = RandomNumberGenerator.GetBytes(32);
            await Wire.WriteAsync(ssl, nonceS, cts.Token);
            var nonceC = await Wire.ReadAsync(ssl, cts.Token, 64);
            var proofC = await Wire.ReadAsync(ssl, cts.Token, 64);
            if (nonceC.Length != 32 || !CryptographicOperations.FixedTimeEquals(proofC, Mac(key, (byte)'C', nonceS, nonceC, certHash)))
                { _status.RecordAuthFailure((client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "?"); return; } // wrong network key: drop silently
            await Wire.WriteAsync(ssl, Mac(key, (byte)'S', nonceC, nonceS, certHash), cts.Token);

            var h = JsonSerializer.Deserialize<Request>(await Wire.ReadAsync(ssl, cts.Token, 64 * 1024));
            if (h == null) return;

            if (h.Type == "login")
            {
                var res = _authHost.HandleRemoteLogin(h.Username, h.Password);
                await Wire.WriteAsync(ssl, JsonSerializer.SerializeToUtf8Bytes(res), cts.Token);
                return;
            }
            if (h.Type == "text")
            {
                if (h.Note.Length is > 0 and <= 8000)
                {
                    cts.CancelAfter(TimeSpan.FromMinutes(3)); // time for the user to answer the approval question
                    if (await _gate.AllowAsync(new IncomingRequest(h.SenderDeviceId, h.SenderDevice, h.Sender, "text", "", h.Note.Length), cts.Token))
                    {
                        await Wire.WriteAsync(ssl, Encoding.UTF8.GetBytes("OK"), cts.Token);
                        TextReceived?.Invoke(this, new IncomingText(h.Note, h.Sender, h.SenderDeviceId, h.SenderDevice));
                    }
                    else await Wire.WriteAsync(ssl, Encoding.UTF8.GetBytes("NO"), cts.Token);
                }
                else await Wire.WriteAsync(ssl, Encoding.UTF8.GetBytes("ERR:text"), cts.Token);
                return;
            }
            if (h.Type != "file") return;

            cts.CancelAfter(TimeSpan.FromMinutes(3)); // time for the user to answer the approval question
            var dir = Path.Combine(_settings.StorageLocation, "Received");
            Directory.CreateDirectory(dir);
            if (h.Size < 0 || h.Size > FreeSpace(dir))
            {
                await Wire.WriteAsync(ssl, Encoding.UTF8.GetBytes("ERR:space"), cts.Token);
                return;
            }
            if (!await _gate.AllowAsync(new IncomingRequest(h.SenderDeviceId, h.SenderDevice, h.Sender, "file", h.FileName, h.Size), cts.Token))
            {
                await Wire.WriteAsync(ssl, Encoding.UTF8.GetBytes("NO"), cts.Token);
                return;
            }
            await Wire.WriteAsync(ssl, Encoding.UTF8.GetBytes("GO"), cts.Token);
            cts.CancelAfter(TimeSpan.FromHours(12));

            partFile = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".part");
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var fs = new FileStream(partFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buf = new byte[81920];
                long remaining = h.Size;
                while (remaining > 0)
                {
                    int n = await ssl.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, remaining)), cts.Token);
                    if (n == 0) throw new EndOfStreamException();
                    sha.AppendData(buf, 0, n);
                    await fs.WriteAsync(buf.AsMemory(0, n), cts.Token);
                    remaining -= n;
                }
            }
            var expected = await Wire.ReadAsync(ssl, cts.Token, 64);
            if (!CryptographicOperations.FixedTimeEquals(expected, sha.GetHashAndReset()))
            {
                await Wire.WriteAsync(ssl, Encoding.UTF8.GetBytes("ERR:hash"), cts.Token);
                return;
            }

            var finalPath = FileNaming.Unique(dir, h.FileName);
            File.Move(partFile, finalPath); partFile = null;
            await Wire.WriteAsync(ssl, Encoding.UTF8.GetBytes("OK"), cts.Token);
            FileReceived?.Invoke(this, new IncomingFile(finalPath, Path.GetFileName(finalPath), h.Size, h.Sender, h.Receiver, h.Note, h.SenderDevice));
        }
        catch { /* connection errors are expected on a LAN; nothing to report */ }
        finally { try { if (partFile != null) File.Delete(partFile); } catch { } }
    }

    // ------------------------------------------------------------------ client side
    private async Task<Conn> OpenAsync(PeerDevice target, string networkKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(target.IpAddress)) throw new NovaException("Err_Unreachable");
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                connectCts.CancelAfter(TimeSpan.FromSeconds(8));
                try { await tcp.ConnectAsync(IPAddress.Parse(target.IpAddress), target.Port > 0 ? target.Port : SettingsService.TcpPort, connectCts.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new NovaException("Err_Unreachable"); }
                catch (SocketException) { throw new NovaException("Err_Unreachable"); }
            }

            var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true); // identity is proven by the HMAC handshake below
            try
            {
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "novashare", EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                }, ct);

                var certHash = new X509Certificate2(ssl.RemoteCertificate!).GetCertHash(HashAlgorithmName.SHA256);
                var key = DeriveKey(networkKey);
                using var hs = CancellationTokenSource.CreateLinkedTokenSource(ct);
                hs.CancelAfter(TimeSpan.FromSeconds(15));
                try
                {
                    var nonceS = await Wire.ReadAsync(ssl, hs.Token, 64);
                    var nonceC = RandomNumberGenerator.GetBytes(32);
                    await Wire.WriteAsync(ssl, nonceC, hs.Token);
                    await Wire.WriteAsync(ssl, Mac(key, (byte)'C', nonceS, nonceC, certHash), hs.Token);
                    var proofS = await Wire.ReadAsync(ssl, hs.Token, 64);
                    if (!CryptographicOperations.FixedTimeEquals(proofS, Mac(key, (byte)'S', nonceC, nonceS, certHash)))
                        throw new NovaException("Err_AuthFailed");
                }
                catch (Exception ex) when (ex is EndOfStreamException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
                {
                    throw new NovaException("Err_AuthFailed"); // peer dropped us: network key mismatch
                }
                return new Conn(tcp, ssl);
            }
            catch { ssl.Dispose(); throw; }
        }
        catch { tcp.Dispose(); throw; }
    }

    /// <summary>Waits for the receiver's answer; the receiver may be asking its user, so this can take minutes.</summary>
    private static async Task<string> ReadAnswerAsync(SslStream ssl, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromMinutes(3.5));
        try { return Encoding.UTF8.GetString(await Wire.ReadAsync(ssl, cts.Token, 256)); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new NovaException("Err_Declined"); }
    }

    public async Task<string?> SendFileAsync(PeerDevice target, OutgoingFile file, IProgress<double>? progress, CancellationToken ct)
    {
        using var conn = await OpenAsync(target, _settings.NetworkKey, ct);
        var ssl = conn.Ssl;

        var header = new Request("file", file.FileName, file.Size, file.Sender, file.Receiver, file.Note, _local.Get().DisplayName, SenderDeviceId: _local.DeviceId);
        await Wire.WriteAsync(ssl, JsonSerializer.SerializeToUtf8Bytes(header), ct);

        var answer = await ReadAnswerAsync(ssl, ct);
        if (answer == "NO") throw new NovaException("Err_Declined");
        if (answer.StartsWith("ERR:space")) throw new IOException("Remote disk is full");
        if (answer != "GO") throw new IOException("Transfer rejected: " + answer);

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var fs = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true))
        {
            var buf = new byte[81920]; long sent = 0; int n;
            while ((n = await fs.ReadAsync(buf, ct)) > 0)
            {
                sha.AppendData(buf, 0, n);
                await ssl.WriteAsync(buf.AsMemory(0, n), ct);
                sent += n;
                progress?.Report(file.Size == 0 ? 1 : (double)sent / file.Size);
            }
        }
        await Wire.WriteAsync(ssl, sha.GetHashAndReset(), ct);
        var result = Encoding.UTF8.GetString(await Wire.ReadAsync(ssl, ct, 256));
        if (result != "OK") throw new IOException(result.StartsWith("ERR:space") ? "Remote disk is full" : "Transfer rejected: " + result);
        return null;
    }

    public async Task SendTextAsync(PeerDevice target, OutgoingText msg, CancellationToken ct)
    {
        using var conn = await OpenAsync(target, _settings.NetworkKey, ct);
        var req = new Request("text", Note: msg.Text, Sender: msg.Sender, SenderDevice: _local.Get().DisplayName, SenderDeviceId: msg.SenderDeviceId);
        await Wire.WriteAsync(conn.Ssl, JsonSerializer.SerializeToUtf8Bytes(req), ct);
        var res = await ReadAnswerAsync(conn.Ssl, ct);
        if (res == "NO") throw new NovaException("Err_Declined");
        if (res != "OK") throw new IOException("Message rejected");
    }

    public async Task<ConnectionTestResult> TestAsync(PeerDevice target, CancellationToken ct)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var conn = await OpenAsync(target, _settings.NetworkKey, ct);
            return new ConnectionTestResult(true, true, clock.ElapsedMilliseconds, null);
        }
        catch (NovaException ex) when (ex.Message == "Err_Unreachable") { return new ConnectionTestResult(false, false, clock.ElapsedMilliseconds, ex.Message); }
        catch (NovaException ex) { return new ConnectionTestResult(true, false, clock.ElapsedMilliseconds, ex.Message); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return new ConnectionTestResult(true, false, clock.ElapsedMilliseconds, ex.Message); }
    }

    public async Task<RemoteLoginResult> LoginAsync(PeerDevice host, string networkKey, string username, string password, CancellationToken ct)
    {
        using var conn = await OpenAsync(host, networkKey, ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            await Wire.WriteAsync(conn.Ssl, JsonSerializer.SerializeToUtf8Bytes(new Request("login", Username: username, Password: password)), cts.Token);
            var bytes = await Wire.ReadAsync(conn.Ssl, cts.Token, 64 * 1024);
            return JsonSerializer.Deserialize<RemoteLoginResult>(bytes) ?? new RemoteLoginResult(false, "Err_Unreachable", null);
        }
        catch (Exception ex) when (ex is EndOfStreamException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new NovaException("Err_Unreachable");
        }
    }

    // ------------------------------------------------------------------ helpers
    private static byte[] DeriveKey(string networkKey) =>
        Rfc2898DeriveBytes.Pbkdf2(networkKey, Encoding.UTF8.GetBytes("NovaShare.LAN.v1"), 50_000, HashAlgorithmName.SHA256, 32);

    private static byte[] Mac(byte[] key, byte role, byte[] first, byte[] second, byte[] certHash)
    {
        var data = new byte[1 + first.Length + second.Length + certHash.Length];
        data[0] = role;
        first.CopyTo(data, 1); second.CopyTo(data, 1 + first.Length); certHash.CopyTo(data, 1 + first.Length + second.Length);
        return HMACSHA256.HashData(key, data);
    }

    private static long FreeSpace(string dir)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dir))!).AvailableFreeSpace; }
        catch { return long.MaxValue; }
    }
}

internal static class Wire
{
    public static async Task WriteAsync(Stream s, byte[] data, CancellationToken ct)
    {
        await s.WriteAsync(BitConverter.GetBytes(data.Length), ct);
        await s.WriteAsync(data, ct);
        await s.FlushAsync(ct);
    }

    public static async Task<byte[]> ReadAsync(Stream s, CancellationToken ct, int max)
    {
        var lenBuf = new byte[4];
        await s.ReadExactlyAsync(lenBuf, ct);
        int n = BitConverter.ToInt32(lenBuf);
        if (n < 0 || n > max) throw new InvalidDataException("bad frame");
        var buf = new byte[n];
        await s.ReadExactlyAsync(buf, ct);
        return buf;
    }
}

internal static class SelfSignedCert
{
    public static X509Certificate2 Create()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=NovaShare", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        using var tmp = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        // Round-trip through PFX so the private key is usable by SslStream on Windows.
        return new X509Certificate2(tmp.Export(X509ContentType.Pfx, "ns"), "ns", X509KeyStorageFlags.UserKeySet);
    }
}
