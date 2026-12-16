using System.Globalization;
using Microsoft.Data.Sqlite;

namespace NovaShare.Core.Data;

public static class AppPaths
{
    public static string DataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NovaShare");
    public static string DbPath => Path.Combine(DataDir, "novashare.db");
    public static string DefaultStorage => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "NovaShare");
}

internal static class Dt
{
    public static string Str(DateTime d) => d.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
    public static DateTime Parse(string s) => DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToLocalTime();
}

/// <summary>Thin SQLite helper. A fresh pooled connection is used per call, so it is thread-safe.</summary>
public sealed class Database
{
    private readonly string _cs;

    public Database(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _cs = new SqliteConnectionStringBuilder { DataSource = path, Pooling = true }.ToString();
    }

    public SqliteConnection Open()
    {
        var c = new SqliteConnection(_cs);
        c.Open();
        return c;
    }

    public void Initialize()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS Users(
              Id INTEGER PRIMARY KEY AUTOINCREMENT, Username TEXT NOT NULL UNIQUE COLLATE NOCASE,
              DisplayName TEXT NOT NULL, PasswordHash TEXT NOT NULL, Role INTEGER NOT NULL,
              IsActive INTEGER NOT NULL, CanUpload INTEGER NOT NULL, CanDownload INTEGER NOT NULL,
              CanDelete INTEGER NOT NULL, CanManageFiles INTEGER NOT NULL, CreatedAt TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS Devices(
              DeviceId TEXT PRIMARY KEY, SystemName TEXT, ComputerName TEXT, UserName TEXT, DeviceType TEXT,
              IpAddress TEXT, Port INTEGER, MacAddress TEXT, OperatingSystem TEXT, OsVersion TEXT, LastSeen TEXT);
            CREATE TABLE IF NOT EXISTS Files(
              Id INTEGER PRIMARY KEY AUTOINCREMENT, FileName TEXT NOT NULL, StoredPath TEXT NOT NULL, Size INTEGER NOT NULL,
              Extension TEXT, Direction TEXT NOT NULL, Sender TEXT, Receiver TEXT, Note TEXT, PeerDevice TEXT, CreatedAt TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS Activities(
              Id INTEGER PRIMARY KEY AUTOINCREMENT, Timestamp TEXT NOT NULL, Username TEXT, Type TEXT NOT NULL, Message TEXT);
            CREATE TABLE IF NOT EXISTS Settings(Key TEXT PRIMARY KEY, Value TEXT);
            CREATE TABLE IF NOT EXISTS Messages(
              Id INTEGER PRIMARY KEY AUTOINCREMENT, PeerDeviceId TEXT NOT NULL, PeerName TEXT, Outgoing INTEGER NOT NULL,
              Sender TEXT, Text TEXT NOT NULL, CreatedAt TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS Outbox(
              Id INTEGER PRIMARY KEY AUTOINCREMENT, TargetDeviceId TEXT NOT NULL, TargetName TEXT, FileName TEXT NOT NULL, StoredPath TEXT NOT NULL,
              Size INTEGER NOT NULL, Sender TEXT, Receiver TEXT, Note TEXT, CreatedAt TEXT NOT NULL, Attempts INTEGER NOT NULL DEFAULT 0, LastError TEXT);
            CREATE TABLE IF NOT EXISTS Trusted(
              DeviceId TEXT PRIMARY KEY, Name TEXT, State TEXT NOT NULL, CreatedAt TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS IX_Messages_Peer ON Messages(PeerDeviceId, Id);
            CREATE INDEX IF NOT EXISTS IX_Activities_Time ON Activities(Timestamp DESC);
            CREATE INDEX IF NOT EXISTS IX_Files_Time ON Files(CreatedAt DESC);
            """;
        cmd.ExecuteNonQuery();
        foreach (var alter in new[]
        {
            "ALTER TABLE Devices ADD COLUMN IsHost INTEGER NOT NULL DEFAULT 0",
            "ALTER TABLE Files ADD COLUMN RemoteId TEXT",
            "ALTER TABLE Files ADD COLUMN Delivery TEXT",
            "ALTER TABLE Files ADD COLUMN DeliveredAt TEXT"
        })
        {
            try { using var m = c.CreateCommand(); m.CommandText = alter; m.ExecuteNonQuery(); }
            catch (SqliteException) { /* column already exists */ }
        }
    }

    private static SqliteCommand Make(SqliteConnection c, string sql, (string Name, object? Value)[] args)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return cmd;
    }

    public int Execute(string sql, params (string Name, object? Value)[] args)
    {
        using var c = Open(); using var cmd = Make(c, sql, args);
        return cmd.ExecuteNonQuery();
    }

    public long Insert(string sql, params (string Name, object? Value)[] args)
    {
        using var c = Open();
        using (var cmd = Make(c, sql, args)) cmd.ExecuteNonQuery();
        using var id = c.CreateCommand(); id.CommandText = "SELECT last_insert_rowid()";
        return (long)id.ExecuteScalar()!;
    }

    public List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params (string Name, object? Value)[] args)
    {
        using var c = Open(); using var cmd = Make(c, sql, args);
        using var r = cmd.ExecuteReader();
        var list = new List<T>();
        while (r.Read()) list.Add(map(r));
        return list;
    }

    public long Count(string sql, params (string Name, object? Value)[] args)
    {
        using var c = Open(); using var cmd = Make(c, sql, args);
        var o = cmd.ExecuteScalar();
        return o is null or DBNull ? 0 : Convert.ToInt64(o);
    }
}
