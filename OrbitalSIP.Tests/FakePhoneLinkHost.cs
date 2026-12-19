using OrbitalSIP.Services;
using OrbitalSIP.Services.PhoneLink;

namespace OrbitalSIP.Tests;

public sealed class FakePhoneLinkHost : IPhoneLinkHost
{
    public RegistrationState Registration { get; set; } = RegistrationState.Registered;
    public bool HasCredentials { get; set; } = true;

    private HostCall? _call;
    /// <summary>A controlled race: runs once, right after the executor has read the current call and before it acts.</summary>
    public Action? AfterNextRead;
    public HostCall? CurrentCall
    {
        get
        {
            var c = _call;
            var hook = AfterNextRead; AfterNextRead = null;
            hook?.Invoke();
            return c;
        }
        set => _call = value;
    }

    public int Hangups, Holds, Mutes, Transfers, Dials;
    public bool? LastHold, LastMute;
    public string? LastCallId;
    public (TransferTargetKindWire Kind, string Target)? LastTransfer;
    public string? LastDial;
    public HostOp TransferResult = HostOp.Ok;
    public HostOp MuteResult = HostOp.Ok;
    public bool DialResult = true;
    public Exception? TransferThrows;

    /// <summary>A host that does NOT check the id (the executor must not rely on it): shows the executor's own guard.</summary>
    public bool HostTrustsCallId;
    private bool Current(string callId) => HostTrustsCallId || (_call is not null && _call.CallId == callId);

    public HostOp Hangup(string callId) { if (!Current(callId)) return HostOp.NoActiveCall; Hangups++; LastCallId = callId; return HostOp.Ok; }
    public HostOp SetHold(string callId, bool on) { if (!Current(callId)) return HostOp.NoActiveCall; Holds++; LastHold = on; LastCallId = callId; return HostOp.Ok; }
    public HostOp SetMuted(string callId, bool on) { if (!Current(callId)) return HostOp.NoActiveCall; Mutes++; LastMute = on; LastCallId = callId; return MuteResult; }
    public Task<HostOp> TransferAsync(string callId, TransferTargetKindWire kind, string target, CancellationToken ct)
    {
        if (!Current(callId)) return Task.FromResult(HostOp.NoActiveCall);
        Transfers++; LastTransfer = (kind, target); LastCallId = callId;
        if (TransferThrows is not null) throw TransferThrows;
        return Task.FromResult(TransferResult);
    }
    public Task<bool> DialAsync(string number, CancellationToken ct) { Dials++; LastDial = number; return Task.FromResult(DialResult); }

    public static HostCall Call(CallState state, LinkCallDirection dir = LinkCallDirection.In, bool muted = false, string id = "call-1", DateTimeOffset? answered = null) =>
        new(id, dir, "+992931234567", state, muted, new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.Zero), answered);
}
