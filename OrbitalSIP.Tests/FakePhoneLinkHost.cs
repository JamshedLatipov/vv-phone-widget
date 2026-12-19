using OrbitalSIP.Services;
using OrbitalSIP.Services.PhoneLink;

namespace OrbitalSIP.Tests;

public sealed class FakePhoneLinkHost : IPhoneLinkHost
{
    public RegistrationState Registration { get; set; } = RegistrationState.Registered;
    public bool HasCredentials { get; set; } = true;
    public HostCall? CurrentCall { get; set; }
    public string? CallerNumberForTransfer => CurrentCall?.Number;

    public int Hangups, Holds, Mutes, Transfers, Dials;
    public bool? LastHold, LastMute;
    public (TransferTargetKindWire Kind, string Target)? LastTransfer;
    public string? LastDial;
    public bool TransferResult = true, DialResult = true;
    public Exception? TransferThrows;

    public void Hangup() => Hangups++;
    public void SetHold(bool on) { Holds++; LastHold = on; }
    public void SetMuted(bool on) { Mutes++; LastMute = on; }
    public Task<bool> TransferAsync(TransferTargetKindWire kind, string target, CancellationToken ct)
    {
        Transfers++; LastTransfer = (kind, target);
        if (TransferThrows is not null) throw TransferThrows;
        return Task.FromResult(TransferResult);
    }
    public Task<bool> DialAsync(string number, CancellationToken ct) { Dials++; LastDial = number; return Task.FromResult(DialResult); }

    public static HostCall Call(CallState state, LinkCallDirection dir = LinkCallDirection.In, bool muted = false, string id = "call-1", DateTimeOffset? answered = null) =>
        new(id, dir, "+992931234567", state, muted, new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.Zero), answered);
}
