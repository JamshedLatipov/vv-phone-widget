namespace OrbitalSIP.Services.PhoneLink;

/// <summary>
/// Executes what a CRM tab asks for over <see cref="IPhoneLinkHost"/>. The tab is not trusted: the dial number is
/// normalised again here, hold/mute are states (not toggles), and every call command names the call it is meant for.
/// A command for a call that is not the current one is answered `no_active_call` and does nothing.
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

    private static AckCode? Map(HostOp op) => op switch
    {
        HostOp.Ok => null,
        HostOp.NoActiveCall => AckCode.NoActiveCall,
        _ => AckCode.Failed,
    };

    public async Task<AckCode?> ExecuteAsync(CommandFrame command, CancellationToken ct)
    {
        var call = _host.CurrentCall;
        switch (command)
        {
            case HangupCommand h:
                if (call is null || call.CallId != h.CallId) return AckCode.NoActiveCall;
                return Map(_host.Hangup(h.CallId));
            case HoldCommand h:
                if (!Answered(call, h.CallId)) return AckCode.NoActiveCall;
                if ((call!.State == CallState.OnHold) == h.On) return null;
                return Map(_host.SetHold(h.CallId, h.On));
            case MuteCommand m:
                if (!Answered(call, m.CallId)) return AckCode.NoActiveCall;
                if (call!.Muted == m.On) return null;
                return Map(_host.SetMuted(m.CallId, m.On));      // idempotent in the host too, under the audio gate
            case TransferCommand t:
                if (!Answered(call, t.CallId)) return AckCode.NoActiveCall;
                try { return Map(await _host.TransferAsync(t.CallId, t.Kind, t.Target, ct).ConfigureAwait(false)); }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { return AckCode.Failed; }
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
                catch (OperationCanceledException) { throw; }
                catch (Exception) { return AckCode.Failed; }
            }
            default:
                return AckCode.Unsupported;
        }
    }

    private static bool Answered(HostCall? call, string callId) =>
        call is { State: CallState.Active or CallState.OnHold } && call.CallId == callId;
}
