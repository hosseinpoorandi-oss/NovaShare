namespace NovaShare.Core.Services;

/// <summary>Short text messages between devices (chat, links, clipboard text). Sent over the active transport.</summary>
public sealed class MessageService
{
    public const int MaxLength = 8000;
    private readonly MessageRepository _repo;
    private readonly TransportRegistry _transports;
    private readonly SessionContext _session;
    private readonly LocalDeviceProvider _local;
    private readonly ActivityLog _log;

    public event Action<ChatMessage>? MessageReceived;
    public event Action? MessagesChanged;

    public MessageService(MessageRepository repo, TransportRegistry transports, SessionContext session, LocalDeviceProvider local, ActivityLog log)
    { _repo = repo; _transports = transports; _session = session; _local = local; _log = log; }

    public void Attach()
    {
        foreach (var t in _transports.All) t.TextReceived += OnIncoming;
    }

    public async Task SendAsync(PeerDevice target, string text, CancellationToken ct)
    {
        text = text.Trim();
        if (text.Length == 0) return;
        if (text.Length > MaxLength) throw new NovaException("Err_MsgTooLong");
        var user = _session.CurrentUser?.Username ?? "";
        await _transports.For(target).SendTextAsync(target, new OutgoingText(text, user, _local.DeviceId), ct);
        _repo.Insert(new ChatMessage { PeerDeviceId = target.DeviceId, PeerName = target.DisplayName, Outgoing = true, Sender = user, Text = text });
        MessagesChanged?.Invoke();
    }

    private void OnIncoming(object? sender, IncomingText m)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(m.SenderDeviceId)) return;
            var chat = new ChatMessage { PeerDeviceId = m.SenderDeviceId, PeerName = m.SenderDevice, Outgoing = false, Sender = m.Sender, Text = m.Text };
            chat.Id = _repo.Insert(chat);
            _log.Log("Receive", $"Message from {m.Sender}@{m.SenderDevice}", "system");
            MessageReceived?.Invoke(chat);
            MessagesChanged?.Invoke();
        }
        catch { }
    }

    public List<ChatMessage> Conversation(string peerDeviceId) => _repo.ForPeer(peerDeviceId, 300);
}
