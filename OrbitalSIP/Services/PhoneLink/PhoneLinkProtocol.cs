using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OrbitalSIP.Services.PhoneLink;

public static class PhoneLinkConstants
{
    public const int Protocol = 1;
    public const string Subprotocol = "proffi-phone.v1";
    public const string Path = "/phone-link";
    public const int PortMin = 47810;
    public const int PortMax = 47829;
    public const int MaxFrameBytes = 8192;
    public const int MaxHeaderBytes = 8192;
    public const int MaxTokenChars = 4096;
    public const int MaxUnauthenticated = 3;
    public const int MaxTabs = 3;
    public const int MaxCommandsPerSecond = 30;
    public const int CloseNormal = 1000, CloseTooBig = 1009;
    public const int CloseLoggedOut = 4001, CloseAuthFailed = 4002, CloseAuthTimeout = 4003, CloseTooManyTabs = 4004, CloseBadFrame = 4005;
    public static readonly string[] Capabilities = { "hangup", "hold", "mute", "transfer", "dial" };
}

public enum AckCode { NoActiveCall, NotRegistered, Busy, Unsupported, BadArgs, Failed, RateLimited }
public enum AuthFailedReason { OtherUser, Expired, Invalid, LinkMismatch }
public enum LinkRegistration { Registered, Unregistered, Registering }
public enum LinkCallStatus { Ringing, Active, Held, Ended }
public enum LinkCallDirection { In, Out }
public enum TransferTargetKindWire { Extension, Queue }

public sealed record LinkCall(
    string CallId, string? UniqueId, LinkCallDirection Direction, string Number,
    LinkCallStatus Status, bool Muted, DateTimeOffset StartedAt, DateTimeOffset? AnsweredAt);

// ── кадры приложения ───────────────────────────────────────────────────────
public abstract record ServerFrame;
public sealed record HelloFrame(int Protocol, string AppVersion, string LinkId) : ServerFrame;
public sealed record AuthOkFrame(IReadOnlyList<string> Capabilities, string Confirm) : ServerFrame;
public sealed record AuthFailedFrame(AuthFailedReason Reason) : ServerFrame;
public sealed record StateFrame(int Seq, LinkRegistration Registration, LinkCall? Call) : ServerFrame;
/// <summary>`Code == null` — команда выполнена.</summary>
public sealed record AckFrame(string Id, AckCode? Code) : ServerFrame;
public sealed record PongFrame(long T) : ServerFrame;

// ── кадры вкладки ──────────────────────────────────────────────────────────
public abstract record ClientFrame;
public sealed record AuthFrame(string Token) : ClientFrame;
public sealed record PingFrame(long T) : ClientFrame;
public abstract record CommandFrame(string Id) : ClientFrame;
/// <summary>Команды управления звонком несут callId того звонка, который вкладка видела в `state` (1–64 символа): чужому звонку команда не достаётся.</summary>
public abstract record CallCommandFrame(string Id, string CallId) : CommandFrame(Id);
public sealed record HangupCommand(string Id, string CallId) : CallCommandFrame(Id, CallId);
public sealed record HoldCommand(string Id, string CallId, bool On) : CallCommandFrame(Id, CallId);
public sealed record MuteCommand(string Id, string CallId, bool On) : CallCommandFrame(Id, CallId);
public sealed record TransferCommand(string Id, string CallId, string Target, TransferTargetKindWire Kind) : CallCommandFrame(Id, CallId);
public sealed record DialCommand(string Id, string Number) : CommandFrame(Id);

public enum PhoneLinkParseError { Malformed, UnknownCommand, BadArgs }
public sealed record PhoneLinkParseFailure(PhoneLinkParseError Kind, string? Id);

public static class PhoneLinkProtocol
{
    private static readonly string[] AckNames = { "no_active_call", "not_registered", "busy", "unsupported", "bad_args", "failed", "rate_limited" };
    private static readonly string[] ReasonNames = { "other_user", "expired", "invalid", "link_mismatch" };
    private static readonly string[] RegistrationNames = { "registered", "unregistered", "registering" };
    private static readonly string[] StatusNames = { "ringing", "active", "held", "ended" };

    public static string Name(AckCode code) => AckNames[(int)code];

    // ── сериализация (приложение → вкладка) ────────────────────────────────
    public static string Serialize(ServerFrame frame)
    {
        var o = new JsonObject { ["v"] = 1 };
        switch (frame)
        {
            case HelloFrame f:
                o["type"] = "hello"; o["protocol"] = f.Protocol; o["appVersion"] = f.AppVersion; o["linkId"] = f.LinkId; break;
            case AuthOkFrame f:
                o["type"] = "auth_ok"; o["capabilities"] = new JsonArray(f.Capabilities.Select(c => (JsonNode)c).ToArray()); o["confirm"] = f.Confirm; break;
            case AuthFailedFrame f:
                o["type"] = "auth_failed"; o["reason"] = ReasonNames[(int)f.Reason]; break;
            case StateFrame f:
                o["type"] = "state"; o["seq"] = f.Seq; o["registration"] = RegistrationNames[(int)f.Registration];
                o["call"] = f.Call is null ? null : CallToJson(f.Call); break;
            case AckFrame f:
                o["type"] = "ack"; o["id"] = f.Id; o["ok"] = f.Code is null;
                if (f.Code is { } code) o["code"] = AckNames[(int)code]; break;
            case PongFrame f:
                o["type"] = "pong"; o["t"] = f.T; break;
            default:
                throw new ArgumentOutOfRangeException(nameof(frame));
        }
        return o.ToJsonString();
    }

    private static string Iso(DateTimeOffset t) =>
        t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static JsonObject CallToJson(LinkCall c)
    {
        var o = new JsonObject
        {
            ["callId"] = c.CallId, ["uniqueId"] = c.UniqueId,
            ["direction"] = c.Direction == LinkCallDirection.In ? "in" : "out",
            ["number"] = c.Number, ["status"] = StatusNames[(int)c.Status], ["muted"] = c.Muted,
            ["startedAt"] = Iso(c.StartedAt),
        };
        if (c.AnsweredAt is { } a) o["answeredAt"] = Iso(a);
        return o;
    }

    // ── разбор кадра вкладки (вкладка → приложение) ────────────────────────
    public static bool TryParseClientFrame(string json, out ClientFrame? frame, out PhoneLinkParseFailure? failure)
    {
        frame = null; failure = null;
        JsonElement root;
        try { using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 }); root = doc.RootElement.Clone(); }
        catch (JsonException) { failure = new(PhoneLinkParseError.Malformed, null); return false; }
        if (root.ValueKind != JsonValueKind.Object || !TryInt(root, "v", out var v) || v != 1
            || !TryString(root, "type", out var type))
        { failure = new(PhoneLinkParseError.Malformed, null); return false; }

        if (type == "auth")
        {
            if (TryString(root, "token", out var token) && token.Length is > 0 and <= PhoneLinkConstants.MaxTokenChars)
            { frame = new AuthFrame(token); return true; }
            failure = new(PhoneLinkParseError.Malformed, null); return false;
        }
        if (type == "ping")
        {
            if (TryLong(root, "t", out var t)) { frame = new PingFrame(t); return true; }
            failure = new(PhoneLinkParseError.Malformed, null); return false;
        }
        if (!type.StartsWith("cmd.", StringComparison.Ordinal)
            || !TryString(root, "id", out var id) || !PhoneLinkRules.IsCommandId(id))
        { failure = new(PhoneLinkParseError.Malformed, null); return false; }

        var hasCallId = TryString(root, "callId", out var callId) && callId.Length is >= 1 and <= 64;
        switch (type)
        {
            case "cmd.hangup" when hasCallId: frame = new HangupCommand(id, callId); return true;
            case "cmd.hold" when hasCallId && TryBool(root, "on", out var h): frame = new HoldCommand(id, callId, h); return true;
            case "cmd.mute" when hasCallId && TryBool(root, "on", out var m): frame = new MuteCommand(id, callId, m); return true;
            case "cmd.transfer"
                when hasCallId && TryString(root, "target", out var target) && PhoneLinkRules.IsTransferTarget(target)
                     && TryString(root, "targetKind", out var kind) && (kind == "extension" || kind == "queue"):
                frame = new TransferCommand(id, callId, target, kind == "queue" ? TransferTargetKindWire.Queue : TransferTargetKindWire.Extension);
                return true;
            case "cmd.dial" when TryString(root, "number", out var number): frame = new DialCommand(id, number); return true;
            case "cmd.hangup" or "cmd.hold" or "cmd.mute" or "cmd.transfer" or "cmd.dial":
                failure = new(PhoneLinkParseError.BadArgs, id); return false;
            default:
                failure = new(PhoneLinkParseError.UnknownCommand, id); return false;
        }
    }

    // ── разбор кадра приложения (нужен тестам и клиенту-двойнику) ──────────
    public static bool TryParseServerFrame(string json, out ServerFrame? frame)
    {
        frame = null;
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object || !TryInt(r, "v", out var v) || v != 1 || !TryString(r, "type", out var type)) return false;
            switch (type)
            {
                case "hello" when TryInt(r, "protocol", out var p) && p >= 1
                                  && TryString(r, "appVersion", out var ver) && PhoneLinkRules.IsAppVersion(ver)
                                  && TryString(r, "linkId", out var link) && PhoneLinkRules.IsLinkId(link):
                    frame = new HelloFrame(p, ver, link); return true;
                case "auth_ok" when r.TryGetProperty("capabilities", out var caps) && caps.ValueKind == JsonValueKind.Array
                                    && caps.EnumerateArray().All(c => c.ValueKind == JsonValueKind.String && PhoneLinkConstants.Capabilities.Contains(c.GetString()))
                                    && TryString(r, "confirm", out var confirm) && PhoneLinkRules.IsConfirm(confirm):
                    frame = new AuthOkFrame(caps.EnumerateArray().Select(c => c.GetString()!).ToArray(), confirm); return true;
                case "auth_failed" when TryString(r, "reason", out var reason) && Array.IndexOf(ReasonNames, reason) is var ri and >= 0:
                    frame = new AuthFailedFrame((AuthFailedReason)ri); return true;
                case "state" when TryInt(r, "seq", out var seq) && seq >= 0
                                  && TryString(r, "registration", out var reg) && Array.IndexOf(RegistrationNames, reg) is var gi and >= 0
                                  && r.TryGetProperty("call", out var call):
                {
                    LinkCall? parsed = null;
                    if (call.ValueKind != JsonValueKind.Null && (parsed = ParseCall(call)) is null) return false;
                    frame = new StateFrame(seq, (LinkRegistration)gi, parsed); return true;
                }
                case "ack" when TryString(r, "id", out var id) && id.Length > 0 && r.TryGetProperty("ok", out var ok)
                                && ok.ValueKind is JsonValueKind.True or JsonValueKind.False:
                {
                    if (ok.GetBoolean()) { frame = new AckFrame(id, null); return true; }
                    if (TryString(r, "code", out var code) && Array.IndexOf(AckNames, code) is var ci and >= 0)
                    { frame = new AckFrame(id, (AckCode)ci); return true; }
                    return false;
                }
                case "pong" when TryLong(r, "t", out var t): frame = new PongFrame(t); return true;
                default: return false;
            }
        }
        catch (JsonException) { return false; }
    }

    private static LinkCall? ParseCall(JsonElement c)
    {
        var si = -1;
        if (c.ValueKind != JsonValueKind.Object || !TryString(c, "callId", out var callId) || callId.Length == 0
            || !TryString(c, "number", out var number) || number.Length == 0
            || !TryString(c, "startedAt", out var started) || !DateTimeOffset.TryParse(started, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var startedAt)
            || !TryString(c, "direction", out var dir) || (dir != "in" && dir != "out")
            || !TryString(c, "status", out var status) || (si = Array.IndexOf(StatusNames, status)) < 0
            || !TryBool(c, "muted", out var muted)) return null;
        string? uniqueId = null;
        if (!c.TryGetProperty("uniqueId", out var u)) return null;
        if (u.ValueKind == JsonValueKind.String && u.GetString()!.Length > 0) uniqueId = u.GetString();
        else if (u.ValueKind != JsonValueKind.Null) return null;
        DateTimeOffset? answered = null;
        if (c.TryGetProperty("answeredAt", out var a))
        {
            if (a.ValueKind != JsonValueKind.String || !DateTimeOffset.TryParse(a.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)) return null;
            answered = at;
        }
        return new LinkCall(callId, uniqueId, dir == "in" ? LinkCallDirection.In : LinkCallDirection.Out, number, (LinkCallStatus)si, muted, startedAt, answered);
    }

    private static bool TryString(JsonElement e, string name, out string value)
    {
        value = ""; return e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String && (value = p.GetString()!) is not null;
    }
    private static bool TryInt(JsonElement e, string name, out int value)
    {
        value = 0; return e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out value);
    }
    private static bool TryLong(JsonElement e, string name, out long value)
    {
        value = 0; return e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out value);
    }
    private static bool TryBool(JsonElement e, string name, out bool value)
    {
        value = false;
        if (!e.TryGetProperty(name, out var p) || p.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        value = p.GetBoolean(); return true;
    }
}
