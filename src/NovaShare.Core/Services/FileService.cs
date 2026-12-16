using NovaShare.Core.Online;

namespace NovaShare.Core.Services;

public sealed class FileService
{
    private readonly FileRepository _files;
    private readonly ActivityLog _log;
    private readonly SettingsService _settings;
    private readonly TransportRegistry _transports;
    private readonly SessionContext _session;
    private readonly LocalDeviceProvider _local;
    private readonly OutboxRepository _outbox;
    private readonly DeviceDirectory _directory;
    private CancellationTokenSource? _outboxCts;

    public event Action<SharedFile>? FileReceived;
    public event Action? FilesChanged;
    public event Action? OutboxChanged;

    private sealed record SendOutcome(string? RemoteId, string Kind);

    public FileService(FileRepository files, ActivityLog log, SettingsService settings, TransportRegistry transports,
                       SessionContext session, LocalDeviceProvider local, OutboxRepository outbox, DeviceDirectory directory)
    {
        _files = files; _log = log; _settings = settings; _transports = transports; _session = session; _local = local;
        _outbox = outbox; _directory = directory;
    }

    /// <summary>Subscribes to all registered transports (called once by <see cref="NetworkHost"/>).</summary>
    public void Attach()
    {
        foreach (var t in _transports.All) { t.FileReceived += OnIncoming; t.DeliveryConfirmed += OnDelivery; }
    }

    private string? Visibility => _session.IsAdmin ? null : _session.CurrentUser?.Username ?? "\0";

    public List<SharedFile> Query(string? search, string? direction) => _files.Query(search, direction, Visibility);
    public long Count() => _files.Count(Visibility);
    public long TotalSize() => _files.TotalSize();

    public sealed record SendSummary(int Sent, int Queued);

    /// <summary>Which route can be used right now, or null when the file has to wait.</summary>
    private ITransferTransport? ChooseTransport(PeerDevice target)
    {
        if (target.IsOnLan) return _transports.ByKind("LAN");
        // internet server: also works while the receiver is offline - the file waits on the server until the receiver connects
        if (_settings.OnlineEnabled && OnlineCrypto.IsKeyStrong(_settings.NetworkKey)) return _transports.ByKind("ONLINE");
        return null;
    }

    /// <summary>
    /// Sends the files to one device. When the device cannot be reached now (offline, or this PC has no internet),
    /// the files are put in the outbox and are delivered automatically as soon as a route exists.
    /// </summary>
    public async Task<SendSummary> SendAsync(IReadOnlyList<string> paths, PeerDevice target, string receiver, string note,
                                             IProgress<(int Index, int Total, double Fraction)>? progress, CancellationToken ct)
    {
        _session.Require(Permission.Upload);
        var user = _session.CurrentUser!;
        int sent = 0, queued = 0;
        for (int i = 0; i < paths.Count; i++)
        {
            var src = paths[i];
            var info = new FileInfo(src);
            if (!info.Exists) throw new NovaException("Err_FileMissing");
            try
            {
                SendOutcome? outcome = null;
                bool delivered = target.IsLocal;
                if (!target.IsLocal)
                {
                    outcome = await TrySendNowAsync(target, info, user.Username, receiver, note, i, paths.Count, progress, ct);
                    delivered = outcome != null;
                }

                if (delivered)
                {
                    var stored = CopyIntoStorage(src, "Uploaded");
                    _files.Insert(new SharedFile
                    {
                        FileName = info.Name, StoredPath = stored, Size = info.Length, Extension = info.Extension, Direction = "Uploaded",
                        Sender = user.Username, Receiver = receiver, Note = note, PeerDevice = target.DisplayName, CreatedAt = DateTime.Now,
                        RemoteId = outcome?.RemoteId ?? "", Delivery = DeliveryFor(outcome), DeliveredAt = outcome != null && outcome.Kind != "ONLINE" ? DateTime.Now : null
                    });
                    _log.Log("Upload", $"{info.Name} ({ByteSize.Format(info.Length)}) → {target.DisplayName}");
                    sent++;
                }
                else
                {
                    var copy = CopyIntoStorage(src, "Outbox");
                    _outbox.Insert(new OutboxJob
                    {
                        TargetDeviceId = target.DeviceId, TargetName = target.DisplayName, FileName = info.Name, StoredPath = copy,
                        Size = info.Length, Sender = user.Username, Receiver = receiver, Note = note
                    });
                    _log.Log("Upload", $"{info.Name} → {target.DisplayName} (waiting to be delivered)");
                    queued++;
                    OutboxChanged?.Invoke();
                }
                progress?.Report((i, paths.Count, 1));
                FilesChanged?.Invoke();
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _log.Log("Error", $"Upload failed: {info.Name}: {ex.Message}");
                throw;
            }
        }
        return new SendSummary(sent, queued);
    }

    private static string DeliveryFor(SendOutcome? o) => o == null ? "" : o.Kind == "ONLINE" ? "pending" : "delivered";

    private async Task<SendOutcome?> TrySendNowAsync(PeerDevice target, FileInfo info, string sender, string receiver, string note, int index, int total,
                                             IProgress<(int Index, int Total, double Fraction)>? progress, CancellationToken ct)
    {
        var transport = ChooseTransport(target);
        if (transport == null) return null;
        var p = new Progress<double>(f => progress?.Report((index, total, f)));
        try
        {
            var remoteId = await transport.SendFileAsync(target, new OutgoingFile(info.FullName, info.Name, info.Length, sender, receiver, note, _local.DeviceId), p, ct);
            return new SendOutcome(remoteId, transport.Kind);
        }
        catch (NovaException ex) when (ex.Message is "Err_Unreachable" or "Err_OnlineUnreachable") { return null; }
    }

    // ---------------------------------------------------------------- outbox
    public List<OutboxJob> PendingJobs()
    {
        var all = _outbox.All();
        return _session.IsAdmin ? all : all.Where(j => string.Equals(j.Sender, _session.CurrentUser?.Username, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    public void CancelJob(int id)
    {
        var job = _outbox.Get(id);
        if (job == null) return;
        if (!_session.IsAdmin && !string.Equals(job.Sender, _session.CurrentUser?.Username, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException();
        try { if (File.Exists(job.StoredPath)) File.Delete(job.StoredPath); } catch { }
        _outbox.Delete(id);
        _log.Log("Delete", $"{job.FileName} (waiting to be delivered to {job.TargetName})");
        OutboxChanged?.Invoke();
    }

    public void StartOutbox()
    {
        _outboxCts?.Cancel();
        _outboxCts = new CancellationTokenSource();
        var ct = _outboxCts.Token;
        _ = Task.Run(() => OutboxLoopAsync(ct));
    }

    public void StopOutbox() => _outboxCts?.Cancel();

    private async Task OutboxLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await ProcessOutboxAsync(ct); }
            catch (OperationCanceledException) { return; }
            catch { }
            try { await Task.Delay(TimeSpan.FromSeconds(10), ct); } catch (OperationCanceledException) { return; }
        }
    }

    private async Task ProcessOutboxAsync(CancellationToken ct)
    {
        foreach (var job in _outbox.All())
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(job.StoredPath)) { _outbox.Delete(job.Id); OutboxChanged?.Invoke(); continue; }
            var target = _directory.Find(job.TargetDeviceId);
            if (target == null) continue;
            var transport = ChooseTransport(target);
            if (transport == null) continue; // still no route: keep waiting
            try
            {
                var remoteId = await transport.SendFileAsync(target, new OutgoingFile(job.StoredPath, job.FileName, job.Size, job.Sender, job.Receiver, job.Note, _local.DeviceId), null, ct);
                var dir = Path.Combine(_settings.StorageLocation, "Uploaded");
                Directory.CreateDirectory(dir);
                var dest = FileNaming.Unique(dir, job.FileName);
                File.Move(job.StoredPath, dest);
                _files.Insert(new SharedFile
                {
                    FileName = job.FileName, StoredPath = dest, Size = job.Size, Extension = Path.GetExtension(job.FileName), Direction = "Uploaded",
                    Sender = job.Sender, Receiver = job.Receiver, Note = job.Note, PeerDevice = job.TargetName, CreatedAt = DateTime.Now,
                    RemoteId = remoteId ?? "", Delivery = transport.Kind == "ONLINE" ? "pending" : "delivered",
                    DeliveredAt = transport.Kind == "ONLINE" ? null : DateTime.Now
                });
                _outbox.Delete(job.Id);
                _log.Log("Upload", $"{job.FileName} ({ByteSize.Format(job.Size)}) → {job.TargetName} (delivered from the waiting list)", job.Sender);
                OutboxChanged?.Invoke(); FilesChanged?.Invoke();
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { _outbox.RecordError(job.Id, ex is NovaException ? ex.Message : ex.Message); OutboxChanged?.Invoke(); }
        }
    }

    private void OnDelivery(object? sender, DeliveryReceipt r)
    {
        try
        {
            _files.MarkDelivery(r.RemoteId, r.Declined ? "declined" : "delivered", r.At);
            _log.Log("Upload", r.Declined ? "A receiver declined a file" : "A receiver downloaded a file", "system");
            FilesChanged?.Invoke();
        }
        catch { }
    }

    private void OnIncoming(object? sender, IncomingFile f)
    {
        try
        {
            var shared = new SharedFile
            {
                FileName = f.FileName, StoredPath = f.StoredPath, Size = f.Size, Extension = Path.GetExtension(f.FileName),
                Direction = "Received", Sender = f.Sender, Receiver = f.Receiver, Note = f.Note, PeerDevice = f.SenderDevice, CreatedAt = DateTime.Now
            };
            shared.Id = _files.Insert(shared);
            _log.Log("Receive", $"{f.FileName} ({ByteSize.Format(f.Size)}) ← {f.Sender}@{f.SenderDevice}",
                string.IsNullOrEmpty(f.Receiver) ? "system" : f.Receiver);
            FileReceived?.Invoke(shared);
            FilesChanged?.Invoke();
        }
        catch (Exception ex) { _log.Log("Error", $"Receive failed: {ex.Message}", "system"); }
    }

    public void Export(SharedFile f, string destination)
    {
        _session.Require(Permission.Download);
        if (!File.Exists(f.StoredPath)) throw new NovaException("Err_FileMissing");
        File.Copy(f.StoredPath, destination, true);
        _log.Log("Download", $"{f.FileName} → {destination}");
    }

    public void Delete(SharedFile f)
    {
        _session.Require(Permission.Delete);
        try { if (File.Exists(f.StoredPath)) File.Delete(f.StoredPath); } catch { }
        _files.Delete(f.Id);
        _log.Log("Delete", f.FileName);
        FilesChanged?.Invoke();
    }

    public void Rename(SharedFile f, string newName)
    {
        _session.Require(Permission.ManageFiles);
        newName = newName.Trim();
        if (newName.Length == 0 || newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new NovaException("Err_BadName");
        var dir = Path.GetDirectoryName(f.StoredPath)!;
        var target = FileNaming.Unique(dir, newName);
        if (File.Exists(f.StoredPath)) File.Move(f.StoredPath, target);
        _files.Rename(f.Id, newName, target);
        _log.Log("Rename", $"{f.FileName} → {newName}");
        FilesChanged?.Invoke();
    }

    private string CopyIntoStorage(string src, string sub)
    {
        var dir = Path.Combine(_settings.StorageLocation, sub);
        Directory.CreateDirectory(dir);
        var dest = FileNaming.Unique(dir, Path.GetFileName(src));
        File.Copy(src, dest);
        return dest;
    }
}

public static class FileNaming
{
    public static string Sanitize(string name)
    {
        name = Path.GetFileName(name ?? "");
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return string.IsNullOrWhiteSpace(name) ? "file" : name;
    }

    public static string Unique(string dir, string name)
    {
        name = Sanitize(name);
        var path = Path.Combine(dir, name);
        if (!File.Exists(path)) return path;
        var stem = Path.GetFileNameWithoutExtension(name); var ext = Path.GetExtension(name);
        for (int i = 1; ; i++)
        {
            path = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(path)) return path;
        }
    }
}

/// <summary>Starts/stops everything that talks to the network (discovery + active transport).</summary>
public sealed class NetworkHost
{
    private readonly IEnumerable<IDeviceDiscovery> _discoveries;
    private readonly TransportRegistry _transports;
    private readonly FileService _files;
    private readonly DeviceDirectory _directory;
    private readonly MessageService _messages;
    public NetworkHost(IEnumerable<IDeviceDiscovery> discoveries, TransportRegistry transports, FileService files, DeviceDirectory directory, MessageService messages)
    { _discoveries = discoveries; _transports = transports; _files = files; _directory = directory; _messages = messages; }

    public void Start()
    {
        _files.Attach();
        _files.StartOutbox();
        _messages.Attach();
        foreach (var d in _discoveries) d.Start();
        foreach (var t in _transports.All) _ = t.StartAsync();
    }

    public async Task StopAsync()
    {
        _files.StopOutbox();
        foreach (var d in _discoveries) d.Stop();
        foreach (var t in _transports.All) await t.StopAsync();
    }
}
