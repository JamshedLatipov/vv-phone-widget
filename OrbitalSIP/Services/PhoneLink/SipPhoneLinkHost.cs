using OrbitalSIP.Models;

namespace OrbitalSIP.Services.PhoneLink;

/// <summary>A thin adapter from SipService to <see cref="IPhoneLinkHost"/>; the logic lives in the mapper and the executor.</summary>
public sealed class SipPhoneLinkHost : IPhoneLinkHost
{
    private readonly SipService _sip;
    private readonly Func<string, TransferRequest, CancellationToken, Task<bool?>> _transfer;
    private readonly Func<string, CancellationToken, Task<bool>> _dialOnUi;
    private readonly Func<bool> _hasCredentials;

    /// <param name="transfer">(callId, request, ct) -> true done, false failed, null the call is gone.</param>
    public SipPhoneLinkHost(SipService sip, Func<string, TransferRequest, CancellationToken, Task<bool?>> transfer,
        Func<string, CancellationToken, Task<bool>> dialOnUi, Func<bool> hasCredentials)
    {
        _sip = sip; _transfer = transfer; _dialOnUi = dialOnUi; _hasCredentials = hasCredentials;
    }

    public RegistrationState Registration => _sip.RegistrationStatus;
    public bool HasCredentials => _hasCredentials();

    public HostCall? CurrentCall
    {
        get
        {
            if (_sip.GetCallSnapshot() is not { } s) return null;
            var direction = s.Direction == SipService.ActiveCallDirectionKind.Inbound ? LinkCallDirection.In : LinkCallDirection.Out;
            var started = s.RingingAt ?? s.AnsweredAt ?? DateTime.Now;
            return new HostCall(s.CallId, direction, s.CallerId, s.State, s.Muted,
                new DateTimeOffset(started), s.AnsweredAt is { } a ? new DateTimeOffset(a) : null);
        }
    }

    public HostOp Hangup(string callId) => _sip.Hangup(callId) ? HostOp.Ok : HostOp.NoActiveCall;
    public HostOp SetHold(string callId, bool on) => _sip.SetHold(on, callId) ? HostOp.Ok : HostOp.NoActiveCall;

    public HostOp SetMuted(string callId, bool on)
    {
        if (!_sip.SetMuted(on, callId)) return HostOp.NoActiveCall;
        return _sip.IsMuted == on ? HostOp.Ok : HostOp.Failed;    // the device refused: the answer says so
    }

    public async Task<HostOp> TransferAsync(string callId, TransferTargetKindWire kind, string target, CancellationToken ct)
    {
        var done = await _transfer(callId, new TransferRequest(MapKind(kind), target, _sip.ActiveCallerId ?? ""), ct).ConfigureAwait(false);
        return done switch { true => HostOp.Ok, false => HostOp.Failed, null => HostOp.NoActiveCall };
    }

    public Task<bool> DialAsync(string number, CancellationToken ct) => _dialOnUi(number, ct);

    /// <summary>Explicit on purpose: an unknown value must not silently become an extension.</summary>
    public static TransferTargetKind MapKind(TransferTargetKindWire kind) => kind switch
    {
        TransferTargetKindWire.Extension => TransferTargetKind.Extension,
        TransferTargetKindWire.Queue => TransferTargetKind.Queue,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
}
