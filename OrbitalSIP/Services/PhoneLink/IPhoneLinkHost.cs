namespace OrbitalSIP.Services.PhoneLink;

public sealed record HostCall(
    string CallId, LinkCallDirection Direction, string Number,
    CallState State, bool Muted, DateTimeOffset StartedAt, DateTimeOffset? AnsweredAt);

public interface IPhoneLinkHost
{
    RegistrationState Registration { get; }
    bool HasCredentials { get; }
    HostCall? CurrentCall { get; }               // null — Idle
    string? CallerNumberForTransfer { get; }     // SipService.ActiveCallerId
    void Hangup();
    void SetHold(bool on);
    void SetMuted(bool on);
    Task<bool> TransferAsync(TransferTargetKindWire kind, string target, CancellationToken ct); // true — перевод выполнен
    /// <summary>Ставит набор в очередь UI-потока; true — звонок начат, false — UI отказал (например, нет учётных данных).</summary>
    Task<bool> DialAsync(string number, CancellationToken ct);
}
