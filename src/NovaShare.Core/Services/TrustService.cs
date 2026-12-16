namespace NovaShare.Core.Services;

public enum ApprovalResult { Decline, Accept, AcceptAndTrust, Block }

/// <summary>
/// Decides whether something coming from another device may be accepted: blocked devices are refused,
/// unknown devices (and, optionally, every file) are put to the user through <see cref="Prompt"/>.
/// </summary>
public sealed class TrustService : IIncomingGate
{
    private readonly TrustRepository _repo;
    private readonly SettingsService _settings;
    private readonly ActivityLog _log;
    private readonly SemaphoreSlim _one = new(1, 1); // one question at a time; later files of the same device see the answer

    /// <summary>Set by the application: shows the question and returns the answer.</summary>
    public Func<IncomingRequest, CancellationToken, Task<ApprovalResult>>? Prompt { get; set; }

    public TrustService(TrustRepository repo, SettingsService settings, ActivityLog log) { _repo = repo; _settings = settings; _log = log; }

    public async Task<bool> AllowAsync(IncomingRequest req, CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            var state = _repo.Get(req.DeviceId)?.State ?? "";
            if (state == "blocked")
            {
                _log.Log("Error", $"Refused {req.Kind} from blocked device {req.DeviceName}", "system");
                return false;
            }
            bool trusted = state == "trusted";
            bool ask = (_settings.RequireApproval && !trusted) || (req.Kind == "file" && _settings.ConfirmEveryFile);
            if (!ask) return true;
            if (Prompt == null) return trusted;

            var answer = await Prompt(req, ct);
            switch (answer)
            {
                case ApprovalResult.AcceptAndTrust:
                    if (req.DeviceId.Length > 0) _repo.Set(req.DeviceId, req.DeviceName, "trusted");
                    return true;
                case ApprovalResult.Block:
                    if (req.DeviceId.Length > 0) _repo.Set(req.DeviceId, req.DeviceName, "blocked");
                    _log.Log("Error", $"Blocked device {req.DeviceName}", "system");
                    return false;
                case ApprovalResult.Accept:
                    return true;
                default:
                    _log.Log("Error", $"Declined {req.Kind} from {req.DeviceName}", "system");
                    return false;
            }
        }
        finally { _one.Release(); }
    }

    public List<TrustedDevice> List() => _repo.All();
    public void Forget(string deviceId) => _repo.Delete(deviceId);
}
