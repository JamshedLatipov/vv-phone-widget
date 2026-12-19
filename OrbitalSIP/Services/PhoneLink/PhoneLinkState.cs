namespace OrbitalSIP.Services.PhoneLink;

public sealed class PhoneLinkStateMapper
{
    private readonly object _gate = new();
    private string? _uniqueCallId; private string? _uniqueId;      // uniqueId текущего звонка
    private HostCall? _last; private bool _endedSent = true;       // меняет ТОЛЬКО Advance

    /// <summary>Чистый снимок «как сейчас»: ничего не запоминает, `ended` не отдаёт. Для начального снимка новой вкладки.</summary>
    public StateFrame Peek(IPhoneLinkHost host)
    {
        lock (_gate)
        {
            var current = host.CurrentCall;
            return new StateFrame(0, RegistrationOf(host), current is { } c ? ToCall(c, StatusOf(c), UniqueFor(c)) : null);
        }
    }

    /// <summary>Снимок для рассылки. Переход звонка в Idle даёт ровно один `ended`, дальше `call:null`. Вызывает один публикатор.</summary>
    public StateFrame Advance(IPhoneLinkHost host)
    {
        lock (_gate)
        {
            var registration = RegistrationOf(host);
            var current = host.CurrentCall;
            if (current is { } c)
            {
                _last = c; _endedSent = false;
                return new StateFrame(0, registration, ToCall(c, StatusOf(c), UniqueFor(c)));
            }
            if (_last is { } ended && !_endedSent)
            {
                _endedSent = true;                                   // ровно один «ended», дальше call:null
                return new StateFrame(0, registration, ToCall(ended, LinkCallStatus.Ended, UniqueFor(ended)));
            }
            _last = null; _uniqueCallId = null; _uniqueId = null;
            return new StateFrame(0, registration, null);
        }
    }

    /// <summary>true — значение новое и относится к текущему звонку (после этого стоит разослать состояние).</summary>
    public bool SetUniqueId(string callId, string uniqueId)
    {
        lock (_gate)
        {
            if (_uniqueCallId == callId && _uniqueId == uniqueId) return false;
            if (_uniqueCallId != callId) _uniqueId = null;
            _uniqueCallId = callId; _uniqueId = uniqueId; return true;
        }
    }

    private string? UniqueFor(HostCall c) => _uniqueCallId == c.CallId ? _uniqueId : null;

    private static LinkRegistration RegistrationOf(IPhoneLinkHost host) => host.Registration switch
    {
        RegistrationState.Registered => LinkRegistration.Registered,
        RegistrationState.Unregistered when host.HasCredentials => LinkRegistration.Registering,
        _ => LinkRegistration.Unregistered,
    };

    private static LinkCallStatus StatusOf(HostCall c) => c.State switch
    {
        CallState.Active => LinkCallStatus.Active,
        CallState.OnHold => LinkCallStatus.Held,
        _ => LinkCallStatus.Ringing,
    };

    private static LinkCall ToCall(HostCall c, LinkCallStatus s, string? uniqueId) =>
        new(c.CallId, uniqueId, c.Direction, c.Number, s, c.Muted, c.StartedAt, c.AnsweredAt);
}
