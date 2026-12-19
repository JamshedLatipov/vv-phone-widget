using OrbitalSIP.Models;

namespace OrbitalSIP.Services.PhoneLink;

/// <summary>A thin adapter from SipService to <see cref="IPhoneLinkHost"/>; the logic lives in the mapper and the executor.</summary>
public sealed class SipPhoneLinkHost : IPhoneLinkHost
{
    private readonly SipService _sip;
    private readonly Func<TransferRequest, CancellationToken, Task<bool>> _transfer;
    private readonly Func<string, Task<bool>> _dialOnUi;
    private readonly Func<bool> _hasCredentials;
    private readonly object _gate = new();
    private DateTime? _callKey;
    private string? _callId;

    public SipPhoneLinkHost(SipService sip, Func<TransferRequest, CancellationToken, Task<bool>> transfer,
        Func<string, Task<bool>> dialOnUi, Func<bool> hasCredentials)
    {
        _sip = sip; _transfer = transfer; _dialOnUi = dialOnUi; _hasCredentials = hasCredentials;
    }

    public RegistrationState Registration => _sip.RegistrationStatus;
    public bool HasCredentials => _hasCredentials();
    public string? CallerNumberForTransfer => _sip.ActiveCallerId;

    public HostCall? CurrentCall
    {
        get
        {
            var state = _sip.State;
            if (state == CallState.Idle) return null;
            var ringing = _sip.ActiveCallRingingAt;
            var answered = _sip.ActiveCallStartedAt;
            string id;
            lock (_gate)
            {
                if (_callId is null || _callKey != ringing) { _callKey = ringing; _callId = Guid.NewGuid().ToString(); }
                id = _callId;
            }
            var direction = _sip.ActiveCallDirection == SipService.ActiveCallDirectionKind.Inbound ? LinkCallDirection.In : LinkCallDirection.Out;
            var started = ringing ?? answered ?? DateTime.Now;
            return new HostCall(id, direction, _sip.ActiveCallerId ?? "", state, _sip.IsMuted,
                new DateTimeOffset(started), answered is { } a ? new DateTimeOffset(a) : null);
        }
    }

    public void Hangup() => _sip.Hangup();
    public void SetHold(bool on) => _sip.SetHold(on);
    public void SetMuted(bool on) => _sip.SetMuted(on);

    public Task<bool> TransferAsync(TransferTargetKindWire kind, string target, CancellationToken ct) =>
        _transfer(new TransferRequest(MapKind(kind), target, _sip.ActiveCallerId ?? ""), ct);

    public Task<bool> DialAsync(string number, CancellationToken ct) => _dialOnUi(number);

    /// <summary>Explicit on purpose: an unknown value must not silently become an extension.</summary>
    public static TransferTargetKind MapKind(TransferTargetKindWire kind) => kind switch
    {
        TransferTargetKindWire.Extension => TransferTargetKind.Extension,
        TransferTargetKindWire.Queue => TransferTargetKind.Queue,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
}
