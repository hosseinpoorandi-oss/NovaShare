using System.Security.Cryptography;
using System.Text;

namespace NovaShare.Core.Online;

public sealed record OnlineKeys(string GroupId, byte[] EncKey);

/// <summary>
/// Everything that goes through the web server is sealed here first (AES-256-GCM).
/// The group id (a bearer value that lets devices find each other on the server) and the encryption key are both derived
/// from the network key with different salts, so the server can never compute the encryption key.
/// </summary>
public static class OnlineCrypto
{
    public const string DefaultKey = "NovaShare-LAN";
    private static readonly object Gate = new();
    private static string _cachedFor = "";
    private static OnlineKeys? _cached;

    /// <summary>The group id is derived from the key, so a guessable key would let strangers join the group.</summary>
    public static bool IsKeyStrong(string key) => key.Length >= 10 && !string.Equals(key, DefaultKey, StringComparison.Ordinal);

    public static OnlineKeys Derive(string networkKey)
    {
        lock (Gate)
        {
            if (_cached != null && _cachedFor == networkKey) return _cached;
            var enc = Rfc2898DeriveBytes.Pbkdf2(networkKey, Encoding.UTF8.GetBytes("NovaShare.online.enc.v1"), 100_000, HashAlgorithmName.SHA256, 32);
            var grp = Rfc2898DeriveBytes.Pbkdf2(networkKey, Encoding.UTF8.GetBytes("NovaShare.online.group.v1"), 100_000, HashAlgorithmName.SHA256, 32);
            var gid = Convert.ToHexString(HMACSHA256.HashData(grp, Encoding.UTF8.GetBytes("group"))).ToLowerInvariant();
            _cachedFor = networkKey;
            return _cached = new OnlineKeys(gid, enc);
        }
    }

    /// <summary>nonce(12) + ciphertext + tag(16). The associated data binds a chunk to its transfer and position.</summary>
    public static byte[] Seal(byte[] key, byte[] plain, string aad)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plain, cipher, tag, Encoding.UTF8.GetBytes(aad));
        var result = new byte[12 + cipher.Length + 16];
        nonce.CopyTo(result, 0); cipher.CopyTo(result, 12); tag.CopyTo(result, 12 + cipher.Length);
        return result;
    }

    public static byte[] Open(byte[] key, byte[] data, string aad)
    {
        if (data.Length < 28) throw new CryptographicException("short data");
        var plain = new byte[data.Length - 28];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(data.AsSpan(0, 12), data.AsSpan(12, plain.Length), data.AsSpan(data.Length - 16), plain, Encoding.UTF8.GetBytes(aad));
        return plain;
    }
}
