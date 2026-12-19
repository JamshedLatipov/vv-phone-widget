namespace OrbitalSIP.Services.PhoneLink;

/// <summary>
/// Executes what a CRM tab asks for over <see cref="IPhoneLinkHost"/>. The tab is not trusted: the dial number is
/// normalised again here, and hold/mute are states (not toggles), so a repeated command changes nothing.
/// </summary>
public sealed class PhoneLinkCommandExecutor : IPhoneLinkCommandSink
{
    private readonly IPhoneLinkHost _host;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _dialGate = new();
    private DateTimeOffset _lastDial = DateTimeOffset.MinValue;

    public PhoneLinkCommandExecutor(IPhoneLinkHost host, Func<DateTimeOffset>? clock = null)
    {
        _host = host;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public async Task<AckCode?> ExecuteAsync(CommandFrame command, CancellationToken ct)
    {
        var call = _host.CurrentCall;
        switch (command)
        {
            case HangupCommand:
                if (call is null) return AckCode.NoActiveCall;
                _host.Hangup(); return null;
            case HoldCommand h:
                if (call is not { State: CallState.Active or CallState.OnHold }) return AckCode.NoActiveCall;
                if ((call.State == CallState.OnHold) != h.On) _host.SetHold(h.On);
                return null;
            case MuteCommand m:
                if (call is not { State: CallState.Active or CallState.OnHold }) return AckCode.NoActiveCall;
                if (call.Muted != m.On) _host.SetMuted(m.On);
                return null;
            case TransferCommand t:
                if (call is not { State: CallState.Active or CallState.OnHold }) return AckCode.NoActiveCall;
                try { return await _host.TransferAsync(t.Kind, t.Target, ct).ConfigureAwait(false) ? null : AckCode.Failed; }
                catch (Exception ex) when (ex is not OperationCanceledException) { return AckCode.Failed; }
            case DialCommand d:
            {
                var number = PhoneLinkRules.NormalizeDialNumber(d.Number);
                if (number is null) return AckCode.BadArgs;
                var now = _clock();
                lock (_dialGate)
                {
                    if (now - _lastDial < TimeSpan.FromSeconds(2)) return AckCode.RateLimited;
                    _lastDial = now;
                }
                if (_host.Registration != RegistrationState.Registered) return AckCode.NotRegistered;
                if (call is not null) return AckCode.Busy;
                try { return await _host.DialAsync(number, ct).ConfigureAwait(false) ? null : AckCode.Failed; }
                catch (Exception ex) when (ex is not OperationCanceledException) { return AckCode.Failed; }
            }
            default:
                return AckCode.Unsupported;
        }
    }
}
