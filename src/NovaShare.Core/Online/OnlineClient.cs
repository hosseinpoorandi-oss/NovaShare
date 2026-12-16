using System.Text;
using System.Text.Json;

namespace NovaShare.Core.Online;

public sealed record OnlineDevice(string Device, string Info, bool Host, int Age);
public sealed record InboxItem(string Id, string From, string Kind, string Meta, long Size, int Chunks);
public sealed record ServerHealth(string Php, string Version, long FreeBytes);
public sealed record ReceiptItem(string Id, long At, bool Declined);
public sealed record ServerUsage(int GroupFiles, long GroupBytes, long GroupQuota, long TotalBytes, long TotalQuota, long Free, int DevicesOnline, int TtlHours);

/// <summary>Thin HTTPS client for server/novashare/api.php.</summary>
public sealed class OnlineClient
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };
    private readonly SettingsService _settings;
    public OnlineClient(SettingsService settings) => _settings = settings;

    private string BaseUrl => _settings.OnlineServerUrl.Trim();

    private HttpRequestMessage Req(HttpMethod method, string action, string query, OnlineKeys? keys, HttpContent? content = null)
    {
        var url = $"{BaseUrl}{(BaseUrl.Contains('?') ? "&" : "?")}action={action}{query}";
        var r = new HttpRequestMessage(method, url) { Content = content };
        if (keys != null) r.Headers.Add("X-NS-Group", keys.GroupId);
        return r;
    }

    private static StringContent Json(object o) => new(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json");

    private static async Task<JsonElement> SendJsonAsync(HttpRequestMessage req, CancellationToken ct)
    {
        string text;
        try
        {
            using var resp = await Http.SendAsync(req, ct);
            text = await resp.Content.ReadAsStringAsync(ct);
        }
        catch (HttpRequestException) { throw new NovaException("Err_OnlineUnreachable"); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new NovaException("Err_OnlineUnreachable"); }

        JsonElement root;
        try { using var doc = JsonDocument.Parse(text); root = doc.RootElement.Clone(); }
        catch (JsonException) { throw new NovaException("Err_OnlineServer"); }
        if (!root.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True)
        {
            var code = root.TryGetProperty("error", out var e) ? e.GetString() : "";
            throw new NovaException(code switch { "too_large" => "Err_OnlineTooLarge", "quota" => "Err_OnlineQuota", _ => "Err_OnlineServer" });
        }
        return root;
    }

    public async Task<ServerHealth> HealthAsync(CancellationToken ct)
    {
        var r = await SendJsonAsync(Req(HttpMethod.Get, "health", "", null), ct);
        return new ServerHealth(r.GetProperty("php").GetString() ?? "", r.GetProperty("version").GetString() ?? "", r.GetProperty("free").GetInt64());
    }

    public async Task<List<OnlineDevice>> PingAsync(OnlineKeys k, string deviceId, string infoB64, bool host, CancellationToken ct)
    {
        var r = await SendJsonAsync(Req(HttpMethod.Post, "ping", $"&device={deviceId}", k, Json(new { info = infoB64, host })), ct);
        var list = new List<OnlineDevice>();
        foreach (var d in r.GetProperty("devices").EnumerateArray())
            list.Add(new OnlineDevice(d.GetProperty("device").GetString() ?? "", d.GetProperty("info").GetString() ?? "",
                d.GetProperty("host").GetInt32() == 1, d.GetProperty("age").GetInt32()));
        return list;
    }

    public async Task<string> InitAsync(OnlineKeys k, string from, string to, string kind, long size, int chunks, CancellationToken ct)
    {
        var r = await SendJsonAsync(Req(HttpMethod.Post, "send_init", "", k, Json(new { from, to, kind, size, chunks })), ct);
        return r.GetProperty("id").GetString() ?? throw new NovaException("Err_OnlineServer");
    }

    public async Task ChunkAsync(OnlineKeys k, string id, int n, byte[] data, CancellationToken ct)
    {
        var content = new ByteArrayContent(data);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        await SendJsonAsync(Req(HttpMethod.Post, "send_chunk", $"&id={id}&n={n}", k, content), ct);
    }

    public Task DoneAsync(OnlineKeys k, string id, string metaB64, CancellationToken ct) =>
        SendJsonAsync(Req(HttpMethod.Post, "send_done", "", k, Json(new { id, meta = metaB64 })), ct);

    public async Task<List<InboxItem>> InboxAsync(OnlineKeys k, string deviceId, CancellationToken ct)
    {
        var r = await SendJsonAsync(Req(HttpMethod.Get, "inbox", $"&device={deviceId}", k), ct);
        var list = new List<InboxItem>();
        foreach (var i in r.GetProperty("items").EnumerateArray())
            list.Add(new InboxItem(i.GetProperty("id").GetString() ?? "", i.GetProperty("from").GetString() ?? "", i.GetProperty("kind").GetString() ?? "file",
                i.GetProperty("meta").GetString() ?? "", i.GetProperty("size").GetInt64(), i.GetProperty("chunks").GetInt32()));
        return list;
    }

    public async Task<byte[]> GetChunkAsync(OnlineKeys k, string id, string deviceId, int n, CancellationToken ct)
    {
        try
        {
            using var resp = await Http.SendAsync(Req(HttpMethod.Get, "get_chunk", $"&id={id}&device={deviceId}&n={n}", k), ct);
            if (!resp.IsSuccessStatusCode) throw new NovaException("Err_OnlineServer");
            return await resp.Content.ReadAsByteArrayAsync(ct);
        }
        catch (HttpRequestException) { throw new NovaException("Err_OnlineUnreachable"); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new NovaException("Err_OnlineUnreachable"); }
    }

    public Task AckAsync(OnlineKeys k, string id, string deviceId, CancellationToken ct, bool declined = false) =>
        SendJsonAsync(Req(HttpMethod.Post, "ack", "", k, Json(new { id, device = deviceId, declined })), ct);

    public async Task<List<ReceiptItem>> ReceiptsAsync(OnlineKeys k, string deviceId, CancellationToken ct)
    {
        var r = await SendJsonAsync(Req(HttpMethod.Get, "receipts", $"&device={deviceId}", k), ct);
        var list = new List<ReceiptItem>();
        foreach (var i in r.GetProperty("items").EnumerateArray())
            list.Add(new ReceiptItem(i.GetProperty("id").GetString() ?? "", i.GetProperty("at").GetInt64(), i.GetProperty("status").GetString() == "declined"));
        return list;
    }

    public async Task<ServerUsage> UsageAsync(OnlineKeys k, CancellationToken ct)
    {
        var r = await SendJsonAsync(Req(HttpMethod.Get, "usage", "", k), ct);
        return new ServerUsage(r.GetProperty("group_files").GetInt32(), r.GetProperty("group_bytes").GetInt64(), r.GetProperty("group_quota").GetInt64(),
            r.GetProperty("total_bytes").GetInt64(), r.GetProperty("total_quota").GetInt64(), r.GetProperty("free").GetInt64(),
            r.GetProperty("devices_online").GetInt32(), r.GetProperty("ttl_hours").GetInt32());
    }

    public async Task<int> PurgeAsync(OnlineKeys k, CancellationToken ct) =>
        (await SendJsonAsync(Req(HttpMethod.Post, "purge", "", k, Json(new { })), ct)).GetProperty("deleted").GetInt32();
}
