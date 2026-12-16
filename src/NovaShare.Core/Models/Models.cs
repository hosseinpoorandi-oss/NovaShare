namespace NovaShare.Core.Models;

public enum UserRole { Administrator = 0, User = 1 }
public enum Permission { Upload, Download, Delete, ManageFiles }

/// <summary>Exception whose message is a localization key (e.g. "Err_BadCredentials").</summary>
public sealed class NovaException : Exception
{
    public NovaException(string key) : base(key) { }
}

public sealed class User
{
    public int Id { get; set; }
    public string Username { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public UserRole Role { get; set; } = UserRole.User;
    public bool IsActive { get; set; } = true;
    public bool CanUpload { get; set; } = true;
    public bool CanDownload { get; set; } = true;
    public bool CanDelete { get; set; }
    public bool CanManageFiles { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    public bool IsAdmin => Role == UserRole.Administrator;

    public bool Has(Permission p) => IsAdmin || p switch
    {
        Permission.Upload => CanUpload,
        Permission.Download => CanDownload,
        Permission.Delete => CanDelete,
        Permission.ManageFiles => CanManageFiles,
        _ => false
    };
}

public sealed class PeerDevice
{
    public string DeviceId { get; set; } = "";
    public string SystemName { get; set; } = "";
    public string ComputerName { get; set; } = "";
    public string UserName { get; set; } = "";
    public string DeviceType { get; set; } = "";
    public string IpAddress { get; set; } = "";
    public int Port { get; set; }
    public string MacAddress { get; set; } = "";
    public string OperatingSystem { get; set; } = "";
    public string OsVersion { get; set; } = "";
    /// <summary>Last time the device was heard on the local network.</summary>
    public DateTime LastSeen { get; set; } = DateTime.MinValue;
    /// <summary>Last time the device was reported online by the internet server.</summary>
    public DateTime LastSeenOnline { get; set; } = DateTime.MinValue;
    /// <summary>Set by the presence source that created this object (not stored).</summary>
    public bool FromInternet { get; set; }
    public bool IsLocal { get; set; }
    /// <summary>True when this device is the administrator's PC that owns the user accounts.</summary>
    public bool IsHost { get; set; }

    public const int OnlineWindowSeconds = 15;
    public const int InternetWindowSeconds = 60;
    public bool IsOnLan => !IsLocal && (DateTime.Now - LastSeen).TotalSeconds < OnlineWindowSeconds;
    public bool IsOnInternet => !IsLocal && (DateTime.Now - LastSeenOnline).TotalSeconds < InternetWindowSeconds;
    public bool IsOnline => IsLocal || IsOnLan || IsOnInternet;
    /// <summary>"LAN" is preferred whenever the device is visible on the local network; otherwise "Internet".</summary>
    public string Route => IsLocal || IsOnLan ? "LAN" : IsOnInternet ? "Internet" : "Offline";
    public DateTime LastSeenAny => LastSeen > LastSeenOnline ? LastSeen : LastSeenOnline;
    public string DisplayName => string.IsNullOrWhiteSpace(SystemName) ? ComputerName : SystemName;
}

public sealed class SharedFile
{
    public int Id { get; set; }
    public string FileName { get; set; } = "";
    public string StoredPath { get; set; } = "";
    public long Size { get; set; }
    public string Extension { get; set; } = "";
    /// <summary>"Uploaded" or "Received".</summary>
    public string Direction { get; set; } = "Uploaded";
    public string Sender { get; set; } = "";
    public string Receiver { get; set; } = "";
    public string Note { get; set; } = "";
    public string PeerDevice { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    /// <summary>Id of the transfer on the internet server (empty for LAN transfers); used to match delivery receipts.</summary>
    public string RemoteId { get; set; } = "";
    /// <summary>"" (not applicable), "pending" (waiting on the server), "delivered" or "declined".</summary>
    public string Delivery { get; set; } = "";
    public DateTime? DeliveredAt { get; set; }

    public string SizeText => ByteSize.Format(Size);
    public string TypeText => Extension.TrimStart('.').ToUpperInvariant();
}

public sealed class ActivityEntry
{
    public int Id { get; set; }
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public string Username { get; set; } = "";
    /// <summary>Login, Logout, Upload, Download, Receive, Delete, Rename, UserMgmt, Settings, Error.</summary>
    public string Type { get; set; } = "";
    public string Message { get; set; } = "";
}

public sealed class TrustedDevice
{
    public string DeviceId { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>"trusted" or "blocked".</summary>
    public string State { get; set; } = "trusted";
    public DateTime CreatedAt { get; set; } = DateTime.Now;
}

public sealed class OutboxJob
{
    public int Id { get; set; }
    public string TargetDeviceId { get; set; } = "";
    public string TargetName { get; set; } = "";
    public string FileName { get; set; } = "";
    public string StoredPath { get; set; } = "";
    public long Size { get; set; }
    public string Sender { get; set; } = "";
    public string Receiver { get; set; } = "";
    public string Note { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public int Attempts { get; set; }
    public string LastError { get; set; } = "";
}

public sealed class ChatMessage
{
    public int Id { get; set; }
    public string PeerDeviceId { get; set; } = "";
    public string PeerName { get; set; } = "";
    public bool Outgoing { get; set; }
    public string Sender { get; set; } = "";
    public string Text { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.Now;
}

public static class ByteSize
{
    public static string Format(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes; int i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{bytes} B" : $"{v:0.##} {units[i]}";
    }
}

public sealed record RemoteUser(string Username, string DisplayName, string PasswordHash, int Role, bool IsActive,
    bool CanUpload, bool CanDownload, bool CanDelete, bool CanManageFiles);
public sealed record RemoteLoginResult(bool Ok, string? Error, RemoteUser? User);
