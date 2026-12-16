using Microsoft.Data.Sqlite;

namespace NovaShare.Core.Data;

public sealed class UserRepository
{
    private readonly Database _db;
    public UserRepository(Database db) => _db = db;

    private const string Cols = "Id,Username,DisplayName,PasswordHash,Role,IsActive,CanUpload,CanDownload,CanDelete,CanManageFiles,CreatedAt";
    private static User Map(SqliteDataReader r) => new()
    {
        Id = r.GetInt32(0), Username = r.GetString(1), DisplayName = r.GetString(2), PasswordHash = r.GetString(3),
        Role = (UserRole)r.GetInt32(4), IsActive = r.GetInt32(5) == 1, CanUpload = r.GetInt32(6) == 1,
        CanDownload = r.GetInt32(7) == 1, CanDelete = r.GetInt32(8) == 1, CanManageFiles = r.GetInt32(9) == 1,
        CreatedAt = Dt.Parse(r.GetString(10))
    };
    private static int B(bool b) => b ? 1 : 0;

    public long Count() => _db.Count("SELECT COUNT(*) FROM Users");
    public List<User> All() => _db.Query($"SELECT {Cols} FROM Users ORDER BY Username", Map);
    public User? Get(int id) => _db.Query($"SELECT {Cols} FROM Users WHERE Id=@i", Map, ("@i", id)).FirstOrDefault();
    public User? GetByUsername(string name) => _db.Query($"SELECT {Cols} FROM Users WHERE Username=@u", Map, ("@u", name)).FirstOrDefault();

    public int Insert(User u) => (int)_db.Insert(
        "INSERT INTO Users(Username,DisplayName,PasswordHash,Role,IsActive,CanUpload,CanDownload,CanDelete,CanManageFiles,CreatedAt) VALUES(@u,@d,@p,@r,@a,@up,@dl,@de,@mf,@c)",
        ("@u", u.Username), ("@d", u.DisplayName), ("@p", u.PasswordHash), ("@r", (int)u.Role), ("@a", B(u.IsActive)),
        ("@up", B(u.CanUpload)), ("@dl", B(u.CanDownload)), ("@de", B(u.CanDelete)), ("@mf", B(u.CanManageFiles)), ("@c", Dt.Str(u.CreatedAt)));

    public void Update(User u) => _db.Execute(
        "UPDATE Users SET DisplayName=@d,Role=@r,IsActive=@a,CanUpload=@up,CanDownload=@dl,CanDelete=@de,CanManageFiles=@mf WHERE Id=@i",
        ("@d", u.DisplayName), ("@r", (int)u.Role), ("@a", B(u.IsActive)), ("@up", B(u.CanUpload)), ("@dl", B(u.CanDownload)),
        ("@de", B(u.CanDelete)), ("@mf", B(u.CanManageFiles)), ("@i", u.Id));

    public void SetPassword(int id, string hash) => _db.Execute("UPDATE Users SET PasswordHash=@p WHERE Id=@i", ("@p", hash), ("@i", id));
    public void Delete(int id) => _db.Execute("DELETE FROM Users WHERE Id=@i", ("@i", id));
}

public sealed class DeviceRepository
{
    private readonly Database _db;
    public DeviceRepository(Database db) => _db = db;

    public List<PeerDevice> All() => _db.Query(
        "SELECT DeviceId,SystemName,ComputerName,UserName,DeviceType,IpAddress,Port,MacAddress,OperatingSystem,OsVersion,LastSeen,IsHost FROM Devices",
        r => new PeerDevice
        {
            DeviceId = r.GetString(0), SystemName = r.IsDBNull(1) ? "" : r.GetString(1), ComputerName = r.IsDBNull(2) ? "" : r.GetString(2),
            UserName = r.IsDBNull(3) ? "" : r.GetString(3), DeviceType = r.IsDBNull(4) ? "" : r.GetString(4),
            IpAddress = r.IsDBNull(5) ? "" : r.GetString(5), Port = r.IsDBNull(6) ? 0 : r.GetInt32(6),
            MacAddress = r.IsDBNull(7) ? "" : r.GetString(7), OperatingSystem = r.IsDBNull(8) ? "" : r.GetString(8),
            OsVersion = r.IsDBNull(9) ? "" : r.GetString(9), LastSeen = r.IsDBNull(10) ? DateTime.MinValue : Dt.Parse(r.GetString(10)),
            IsHost = !r.IsDBNull(11) && r.GetInt32(11) == 1
        });

    public void Upsert(PeerDevice d) => _db.Execute("""
        INSERT INTO Devices(DeviceId,SystemName,ComputerName,UserName,DeviceType,IpAddress,Port,MacAddress,OperatingSystem,OsVersion,LastSeen,IsHost)
        VALUES(@id,@sn,@cn,@un,@dt,@ip,@po,@mac,@os,@ov,@ls,@h)
        ON CONFLICT(DeviceId) DO UPDATE SET SystemName=@sn,ComputerName=@cn,UserName=@un,DeviceType=@dt,IpAddress=@ip,Port=@po,
          MacAddress=@mac,OperatingSystem=@os,OsVersion=@ov,LastSeen=@ls,IsHost=@h
        """,
        ("@id", d.DeviceId), ("@sn", d.SystemName), ("@cn", d.ComputerName), ("@un", d.UserName), ("@dt", d.DeviceType),
        ("@ip", d.IpAddress), ("@po", d.Port), ("@mac", d.MacAddress), ("@os", d.OperatingSystem), ("@ov", d.OsVersion),
        ("@ls", Dt.Str(d.LastSeen)), ("@h", d.IsHost ? 1 : 0));
}

public sealed class FileRepository
{
    private readonly Database _db;
    public FileRepository(Database db) => _db = db;

    private const string Cols = "Id,FileName,StoredPath,Size,Extension,Direction,Sender,Receiver,Note,PeerDevice,CreatedAt,RemoteId,Delivery,DeliveredAt";
    private static string S(SqliteDataReader r, int i) => r.IsDBNull(i) ? "" : r.GetString(i);
    private static SharedFile Map(SqliteDataReader r) => new()
    {
        Id = r.GetInt32(0), FileName = r.GetString(1), StoredPath = r.GetString(2), Size = r.GetInt64(3), Extension = S(r, 4),
        Direction = r.GetString(5), Sender = S(r, 6), Receiver = S(r, 7), Note = S(r, 8), PeerDevice = S(r, 9), CreatedAt = Dt.Parse(r.GetString(10)),
        RemoteId = S(r, 11), Delivery = S(r, 12), DeliveredAt = r.IsDBNull(13) ? null : Dt.Parse(r.GetString(13))
    };

    public int Insert(SharedFile f) => (int)_db.Insert(
        "INSERT INTO Files(FileName,StoredPath,Size,Extension,Direction,Sender,Receiver,Note,PeerDevice,CreatedAt,RemoteId,Delivery,DeliveredAt) VALUES(@n,@p,@s,@e,@d,@se,@re,@no,@pd,@c,@ri,@dv,@da)",
        ("@n", f.FileName), ("@p", f.StoredPath), ("@s", f.Size), ("@e", f.Extension), ("@d", f.Direction), ("@se", f.Sender),
        ("@re", f.Receiver), ("@no", f.Note), ("@pd", f.PeerDevice), ("@c", Dt.Str(f.CreatedAt)),
        ("@ri", f.RemoteId), ("@dv", f.Delivery), ("@da", f.DeliveredAt is { } t ? Dt.Str(t) : null));

    /// <param name="visibleTo">null = everything (administrator); otherwise only files the user sent/received or addressed to nobody.</param>
    public List<SharedFile> Query(string? search, string? direction, string? visibleTo)
    {
        var like = string.IsNullOrWhiteSpace(search) ? null : $"%{search.Trim()}%";
        return _db.Query($"""
            SELECT {Cols} FROM Files
            WHERE (@d IS NULL OR Direction=@d)
              AND (@q IS NULL OR FileName LIKE @q OR Note LIKE @q OR Sender LIKE @q OR Receiver LIKE @q)
              AND (@u IS NULL OR Sender=@u COLLATE NOCASE OR Receiver=@u COLLATE NOCASE OR Receiver IS NULL OR Receiver='')
            ORDER BY CreatedAt DESC
            """, Map, ("@d", direction), ("@q", like), ("@u", visibleTo));
    }

    public SharedFile? Get(int id) => _db.Query($"SELECT {Cols} FROM Files WHERE Id=@i", Map, ("@i", id)).FirstOrDefault();
    public long Count(string? visibleTo) => _db.Count(
        "SELECT COUNT(*) FROM Files WHERE @u IS NULL OR Sender=@u COLLATE NOCASE OR Receiver=@u COLLATE NOCASE OR Receiver IS NULL OR Receiver=''", ("@u", visibleTo));
    public long TotalSize() => _db.Count("SELECT COALESCE(SUM(Size),0) FROM Files");
    public void Rename(int id, string name, string path) => _db.Execute("UPDATE Files SET FileName=@n,StoredPath=@p WHERE Id=@i", ("@n", name), ("@p", path), ("@i", id));
    public void Delete(int id) => _db.Execute("DELETE FROM Files WHERE Id=@i", ("@i", id));
    public void MarkDelivery(string remoteId, string state, DateTime at) =>
        _db.Execute("UPDATE Files SET Delivery=@d, DeliveredAt=@a WHERE RemoteId=@r", ("@d", state), ("@a", Dt.Str(at)), ("@r", remoteId));
}

public sealed class ActivityRepository
{
    private readonly Database _db;
    public ActivityRepository(Database db) => _db = db;

    public void Insert(ActivityEntry a) => _db.Execute(
        "INSERT INTO Activities(Timestamp,Username,Type,Message) VALUES(@t,@u,@y,@m)",
        ("@t", Dt.Str(a.Timestamp)), ("@u", a.Username), ("@y", a.Type), ("@m", a.Message));

    public List<ActivityEntry> Query(string? search, string? onlyUser, int limit)
    {
        var like = string.IsNullOrWhiteSpace(search) ? null : $"%{search.Trim()}%";
        return _db.Query("""
            SELECT Id,Timestamp,Username,Type,Message FROM Activities
            WHERE (@u IS NULL OR Username=@u COLLATE NOCASE)
              AND (@q IS NULL OR Username LIKE @q OR Type LIKE @q OR Message LIKE @q)
            ORDER BY Id DESC LIMIT @l
            """,
            r => new ActivityEntry
            {
                Id = r.GetInt32(0), Timestamp = Dt.Parse(r.GetString(1)), Username = r.IsDBNull(2) ? "" : r.GetString(2),
                Type = r.GetString(3), Message = r.IsDBNull(4) ? "" : r.GetString(4)
            }, ("@u", onlyUser), ("@q", like), ("@l", limit));
    }
}

public sealed class SettingsRepository
{
    private readonly Database _db;
    public SettingsRepository(Database db) => _db = db;
    public Dictionary<string, string> All() =>
        _db.Query("SELECT Key,Value FROM Settings", r => (r.GetString(0), r.IsDBNull(1) ? "" : r.GetString(1))).ToDictionary(t => t.Item1, t => t.Item2);
    public void Set(string key, string value) =>
        _db.Execute("INSERT INTO Settings(Key,Value) VALUES(@k,@v) ON CONFLICT(Key) DO UPDATE SET Value=@v", ("@k", key), ("@v", value));
}

public sealed class MessageRepository
{
    private readonly Database _db;
    public MessageRepository(Database db) => _db = db;

    public int Insert(ChatMessage m) => (int)_db.Insert(
        "INSERT INTO Messages(PeerDeviceId,PeerName,Outgoing,Sender,Text,CreatedAt) VALUES(@p,@n,@o,@s,@t,@c)",
        ("@p", m.PeerDeviceId), ("@n", m.PeerName), ("@o", m.Outgoing ? 1 : 0), ("@s", m.Sender), ("@t", m.Text), ("@c", Dt.Str(m.CreatedAt)));

    public List<ChatMessage> ForPeer(string peerDeviceId, int limit) => _db.Query(
        "SELECT Id,PeerDeviceId,PeerName,Outgoing,Sender,Text,CreatedAt FROM (SELECT * FROM Messages WHERE PeerDeviceId=@p ORDER BY Id DESC LIMIT @l) ORDER BY Id",
        r => new ChatMessage
        {
            Id = r.GetInt32(0), PeerDeviceId = r.GetString(1), PeerName = r.IsDBNull(2) ? "" : r.GetString(2), Outgoing = r.GetInt32(3) == 1,
            Sender = r.IsDBNull(4) ? "" : r.GetString(4), Text = r.GetString(5), CreatedAt = Dt.Parse(r.GetString(6))
        }, ("@p", peerDeviceId), ("@l", limit));
}

public sealed class OutboxRepository
{
    private readonly Database _db;
    public OutboxRepository(Database db) => _db = db;

    private static string S(Microsoft.Data.Sqlite.SqliteDataReader r, int i) => r.IsDBNull(i) ? "" : r.GetString(i);
    private const string Cols = "Id,TargetDeviceId,TargetName,FileName,StoredPath,Size,Sender,Receiver,Note,CreatedAt,Attempts,LastError";
    private static OutboxJob Map(Microsoft.Data.Sqlite.SqliteDataReader r) => new()
    {
        Id = r.GetInt32(0), TargetDeviceId = r.GetString(1), TargetName = S(r, 2), FileName = r.GetString(3), StoredPath = r.GetString(4),
        Size = r.GetInt64(5), Sender = S(r, 6), Receiver = S(r, 7), Note = S(r, 8), CreatedAt = Dt.Parse(r.GetString(9)),
        Attempts = r.GetInt32(10), LastError = S(r, 11)
    };

    public int Insert(OutboxJob j) => (int)_db.Insert(
        "INSERT INTO Outbox(TargetDeviceId,TargetName,FileName,StoredPath,Size,Sender,Receiver,Note,CreatedAt) VALUES(@t,@tn,@f,@p,@s,@se,@re,@no,@c)",
        ("@t", j.TargetDeviceId), ("@tn", j.TargetName), ("@f", j.FileName), ("@p", j.StoredPath), ("@s", j.Size), ("@se", j.Sender),
        ("@re", j.Receiver), ("@no", j.Note), ("@c", Dt.Str(j.CreatedAt)));

    public List<OutboxJob> All() => _db.Query($"SELECT {Cols} FROM Outbox ORDER BY Id", Map);
    public OutboxJob? Get(int id) => _db.Query($"SELECT {Cols} FROM Outbox WHERE Id=@i", Map, ("@i", id)).FirstOrDefault();
    public void Delete(int id) => _db.Execute("DELETE FROM Outbox WHERE Id=@i", ("@i", id));
    public void RecordError(int id, string error) => _db.Execute("UPDATE Outbox SET Attempts=Attempts+1, LastError=@e WHERE Id=@i", ("@e", error), ("@i", id));
}

public sealed class TrustRepository
{
    private readonly Database _db;
    public TrustRepository(Database db) => _db = db;

    private static TrustedDevice Map(Microsoft.Data.Sqlite.SqliteDataReader r) => new()
    {
        DeviceId = r.GetString(0), Name = r.IsDBNull(1) ? "" : r.GetString(1), State = r.GetString(2), CreatedAt = Dt.Parse(r.GetString(3))
    };

    public TrustedDevice? Get(string deviceId) =>
        string.IsNullOrEmpty(deviceId) ? null : _db.Query("SELECT DeviceId,Name,State,CreatedAt FROM Trusted WHERE DeviceId=@d", Map, ("@d", deviceId)).FirstOrDefault();
    public List<TrustedDevice> All() => _db.Query("SELECT DeviceId,Name,State,CreatedAt FROM Trusted ORDER BY Name", Map);
    public void Set(string deviceId, string name, string state) => _db.Execute(
        "INSERT INTO Trusted(DeviceId,Name,State,CreatedAt) VALUES(@d,@n,@s,@c) ON CONFLICT(DeviceId) DO UPDATE SET Name=@n, State=@s",
        ("@d", deviceId), ("@n", name), ("@s", state), ("@c", Dt.Str(DateTime.Now)));
    public void Delete(string deviceId) => _db.Execute("DELETE FROM Trusted WHERE DeviceId=@d", ("@d", deviceId));
}
