using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NovaShare.Core.Networking;

public sealed record ScreenViewer(string DeviceId, string Name);
internal sealed record ViewRequest(string DeviceId, string Viewer);

/// <summary>
/// View-only remote screen sharing, local network only. Administrators can watch (not control) another device's
/// screen. There is no per-session approval dialog by design (the person asked for a fixed on-screen banner instead):
/// whoever's software knows the network key can request a view, so this gives the same level of trust as the rest
/// of the LAN transfer - it is not a stronger identity check. The viewed device can turn this off at any time in
/// Settings, and the banner that appears while someone is watching includes a one-click "stop sharing" control.
/// </summary>
public sealed class RemoteDesktopService
{
    public const int Port = 45456;
    private readonly SettingsService _settings;
    private readonly LocalDeviceProvider _local;
    private readonly ConcurrentDictionary<string, ScreenViewer> _viewers = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private X509Certificate2? _cert;

    /// <summary>Raised whenever the set of people currently watching this device's screen changes.</summary>
    public event Action<IReadOnlyCollection<ScreenViewer>>? ViewersChanged;

    public RemoteDesktopService(SettingsService settings, LocalDeviceProvider local) { _settings = settings; _local = local; }

    public void Start()
    {
        _cert = SelfSignedCert.Create();
        _cts = new CancellationTokenSource();
        try { _listener = new TcpListener(IPAddress.Any, Port); _listener.Start(); }
        catch { _listener = null; return; }
        var ct = _cts.Token;
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync(ct);
                    _ = Task.Run(() => ServeAsync(client, ct));
                }
                catch (OperationCanceledException) { return; }
                catch { await Task.Delay(500); }
            }
        });
    }

    public void Stop() { _cts?.Cancel(); _listener?.Stop(); }

    // ---------------------------------------------------------------- the device being watched
    private async Task ServeAsync(TcpClient client, CancellationToken outerCt)
    {
        using var clientHandle = client;
        string key = "";
        try
        {
            client.NoDelay = true;
            using var ssl = new SslStream(client.GetStream(), false);
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = _cert, ClientCertificateRequired = false, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            }, outerCt);

            var certHash = _cert!.GetCertHash(HashAlgorithmName.SHA256);
            var hkey = RdCrypto.DeriveKey(_settings.NetworkKey);
            var nonceS = RandomNumberGenerator.GetBytes(32);
            await Wire.WriteAsync(ssl, nonceS, outerCt);
            var nonceC = await Wire.ReadAsync(ssl, outerCt, 64);
            var proofC = await Wire.ReadAsync(ssl, outerCt, 64);
            if (nonceC.Length != 32 || !CryptographicOperations.FixedTimeEquals(proofC, RdCrypto.Mac(hkey, (byte)'C', nonceS, nonceC, certHash))) return;
            await Wire.WriteAsync(ssl, RdCrypto.Mac(hkey, (byte)'S', nonceC, nonceS, certHash), outerCt);

            var req = JsonSerializer.Deserialize<ViewRequest>(await Wire.ReadAsync(ssl, outerCt, 4096));
            if (req == null) return;

            if (!_settings.AllowScreenView)
            {
                await Wire.WriteAsync(ssl, Encoding.UTF8.GetBytes("NO"), outerCt);
                return;
            }
            await Wire.WriteAsync(ssl, Encoding.UTF8.GetBytes("OK"), outerCt);

            key = client.Client.RemoteEndPoint?.ToString() ?? Guid.NewGuid().ToString();
            _viewers[key] = new ScreenViewer(req.DeviceId, req.Viewer);
            ViewersChanged?.Invoke(_viewers.Values.ToList());

            while (!outerCt.IsCancellationRequested && _settings.AllowScreenView)
            {
                byte[] jpeg;
                try { jpeg = ScreenCapture.CaptureJpeg(1280, 55); }
                catch { break; } // capture can fail transiently (e.g. display mode changing); end this session
                try { await Wire.WriteAsync(ssl, jpeg, outerCt); }
                catch { break; } // viewer disconnected
                await Task.Delay(180, outerCt); // roughly 5 frames per second - enough to watch, light on the network
            }
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            if (key.Length > 0 && _viewers.TryRemove(key, out _)) ViewersChanged?.Invoke(_viewers.Values.ToList());
        }
    }

    // ---------------------------------------------------------------- the administrator watching
    public async Task WatchAsync(PeerDevice target, Action<byte[]> onFrame, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(target.IpAddress)) throw new NovaException("Err_Unreachable");
        using var tcp = new TcpClient { NoDelay = true };
        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connectCts.CancelAfter(TimeSpan.FromSeconds(8));
            try { await tcp.ConnectAsync(IPAddress.Parse(target.IpAddress), Port, connectCts.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new NovaException("Err_Unreachable"); }
            catch (SocketException) { throw new NovaException("Err_Unreachable"); }
        }

        using var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "novashare", EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
        }, ct);

        var certHash = new X509Certificate2(ssl.RemoteCertificate!).GetCertHash(HashAlgorithmName.SHA256);
        var key = RdCrypto.DeriveKey(_settings.NetworkKey);
        using (var hs = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            hs.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                var nonceS = await Wire.ReadAsync(ssl, hs.Token, 64);
                var nonceC = RandomNumberGenerator.GetBytes(32);
                await Wire.WriteAsync(ssl, nonceC, hs.Token);
                await Wire.WriteAsync(ssl, RdCrypto.Mac(key, (byte)'C', nonceS, nonceC, certHash), hs.Token);
                var proofS = await Wire.ReadAsync(ssl, hs.Token, 64);
                if (!CryptographicOperations.FixedTimeEquals(proofS, RdCrypto.Mac(key, (byte)'S', nonceC, nonceS, certHash)))
                    throw new NovaException("Err_AuthFailed");
            }
            catch (Exception ex) when (ex is EndOfStreamException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                throw new NovaException("Err_AuthFailed");
            }
        }

        var me = _local.Get();
        await Wire.WriteAsync(ssl, JsonSerializer.SerializeToUtf8Bytes(new ViewRequest(me.DeviceId, me.DisplayName)), ct);
        var answer = Encoding.UTF8.GetString(await Wire.ReadAsync(ssl, ct, 64));
        if (answer != "OK") throw new NovaException("Err_ScreenDenied");

        while (!ct.IsCancellationRequested)
        {
            byte[] frame;
            try { frame = await Wire.ReadAsync(ssl, ct, 8 * 1024 * 1024); }
            catch (OperationCanceledException) { throw; }
            catch { return; } // the other side stopped sharing or disconnected
            onFrame(frame);
        }
    }
}

internal static class RdCrypto
{
    public static byte[] DeriveKey(string networkKey) =>
        Rfc2898DeriveBytes.Pbkdf2(networkKey, Encoding.UTF8.GetBytes("NovaShare.RemoteDesktop.v1"), 50_000, HashAlgorithmName.SHA256, 32);

    public static byte[] Mac(byte[] key, byte role, byte[] first, byte[] second, byte[] certHash)
    {
        var data = new byte[1 + first.Length + second.Length + certHash.Length];
        data[0] = role;
        first.CopyTo(data, 1); second.CopyTo(data, 1 + first.Length); certHash.CopyTo(data, 1 + first.Length + second.Length);
        return HMACSHA256.HashData(key, data);
    }
}

/// <summary>Captures the whole (virtual, multi-monitor) desktop and returns it as a scaled-down JPEG.</summary>
internal static class ScreenCapture
{
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    private const int SM_XVIRTUALSCREEN = 76, SM_YVIRTUALSCREEN = 77, SM_CXVIRTUALSCREEN = 78, SM_CYVIRTUALSCREEN = 79;

    public static byte[] CaptureJpeg(int maxWidth, long quality)
    {
        int x = GetSystemMetrics(SM_XVIRTUALSCREEN), y = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int w = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN)), h = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));

        using var full = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(full)) g.CopyFromScreen(x, y, 0, 0, new Size(w, h));

        double scale = w > maxWidth ? (double)maxWidth / w : 1.0;
        Bitmap? resized = null;
        var toSave = full;
        if (scale < 1.0)
        {
            int nw = Math.Max(1, (int)(w * scale)), nh = Math.Max(1, (int)(h * scale));
            resized = new Bitmap(nw, nh, PixelFormat.Format24bppRgb);
            using var g2 = Graphics.FromImage(resized);
            g2.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
            g2.DrawImage(full, 0, 0, nw, nh);
            toSave = resized;
        }
        try
        {
            using var ms = new MemoryStream();
            var encoder = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
            using var eps = new EncoderParameters(1);
            eps.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
            toSave.Save(ms, encoder, eps);
            return ms.ToArray();
        }
        finally { resized?.Dispose(); }
    }
}
