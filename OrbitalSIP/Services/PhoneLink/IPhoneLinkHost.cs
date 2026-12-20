
namespace OrbitalSIP.Services.PhoneLink;

public sealed record HostCall(
    string CallId, LinkCallDirection Direction, string Number,
    CallState State, bool Muted, DateTimeOffset StartedAt, DateTimeOffset? AnsweredAt);

/// <summary>NoActiveCall: the call with that id is gone (or never was) — nothing was done.</summary>
public enum HostOp { Ok, NoActiveCall, Failed }

public interface IPhoneLinkHost
{
    RegistrationState Registration { get; }
    bool HasCredentials { get; }
    HostCall? CurrentCall { get; }               // null — Idle
    /// <summary>Every operation names the call it is for; the host checks it in the same lock that picks the SIP leg.</summary>
    HostOp Hangup(string callId);
    HostOp SetHold(string callId, bool on);
    HostOp SetMuted(string callId, bool on);
    Task<HostOp> TransferAsync(string callId, TransferTargetKindWire kind, string target, CancellationToken ct);
    /// <summary>Queues the dial on the UI thread; true only when the SIP layer took the call to start. False — refused (no credentials, busy, cancelled).</summary>
    Task<bool> DialAsync(string number, CancellationToken ct);
}
