using System.Security.Cryptography;
using System.Text;

namespace OrbitalSIP.Services.PhoneLink;

public enum HandshakeVerdict { Upgrade, Forbidden, NotFound, BadRequest, TooLarge, Timeout }
public sealed record HandshakeResult(HandshakeVerdict Verdict, string? AcceptKey = null, string? Origin = null);

public static class PhoneLinkHandshake
{
    private const string WsGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private static bool IsToken(string s) =>
        s.Length > 0 && s.All(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~');

    public static HandshakeResult Evaluate(string head, int port, IReadOnlyCollection<string> allowedOrigins)
    {
        if (head.Any(c => c is < ' ' and not '\r' and not '\n' || c > '~')) return new(HandshakeVerdict.BadRequest); // непечатное и не-ASCII
        if (head.Replace("\r\n", "").Contains('\n') || head.Replace("\r\n", "").Contains('\r')) return new(HandshakeVerdict.BadRequest); // одиночные \n / \r
        var lines = head.Split("\r\n");
        var request = lines[0].Split(' ');
        if (request.Length != 3 || request[0] != "GET" || request[2] != "HTTP/1.1") return new(HandshakeVerdict.BadRequest);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            if (line.Length == 0) continue;
            if (line[0] is ' ' or '\t') return new(HandshakeVerdict.BadRequest);     // obs-fold
            var colon = line.IndexOf(':');
            if (colon <= 0) return new(HandshakeVerdict.BadRequest);
            var name = line[..colon];
            if (!IsToken(name)) return new(HandshakeVerdict.BadRequest);              // в том числе пробел перед ':'
            // OWS вокруг значения по RFC 9110 обрезается; точное равенство Host/Origin проверяют правила ниже
            if (!headers.TryAdd(name, line[(colon + 1)..].Trim(' ', '\t'))) return new(HandshakeVerdict.BadRequest); // дубли: Host, Origin и прочие
        }
        if (headers.TryGetValue("Transfer-Encoding", out _) || (headers.TryGetValue("Content-Length", out var cl) && cl != "0"))
            return new(HandshakeVerdict.BadRequest);                                   // у GET апгрейда тела быть не может

        headers.TryGetValue("Host", out var host);
        if (!PhoneLinkRules.HostMatches(host, port)) return new(HandshakeVerdict.Forbidden);
        headers.TryGetValue("Origin", out var origin);
        if (!PhoneLinkRules.OriginMatches(allowedOrigins, origin)) return new(HandshakeVerdict.Forbidden);
        if (request[1] != PhoneLinkConstants.Path) return new(HandshakeVerdict.NotFound);

        if (!headers.TryGetValue("Upgrade", out var up) || !up.Equals("websocket", StringComparison.OrdinalIgnoreCase)
            || !headers.TryGetValue("Connection", out var conn) || !conn.Split(',').Any(t => t.Trim().Equals("upgrade", StringComparison.OrdinalIgnoreCase))
            || !headers.TryGetValue("Sec-WebSocket-Version", out var ver) || ver != "13"
            || !headers.TryGetValue("Sec-WebSocket-Key", out var key) || !IsKey(key)
            || !headers.TryGetValue("Sec-WebSocket-Protocol", out var protos)
            || !protos.Split(',').Any(p => p.Trim() == PhoneLinkConstants.Subprotocol))
            return new(HandshakeVerdict.BadRequest);

        return new(HandshakeVerdict.Upgrade, Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + WsGuid))), origin);
    }

    private static bool IsKey(string key)
    {
        try { return Convert.FromBase64String(key).Length == 16; } catch (FormatException) { return false; }
    }

    /// <summary>Читает голову запроса до пустой строки: не больше 8 КБ и не дольше таймаута; тело не читается. <c>Leftover</c> — байты за `\r\n\r\n` в том же чтении (их быть не должно).</summary>
    public static async Task<(HandshakeVerdict? Failure, string? Head, int Leftover)> ReadHeadAsync(Stream stream, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var buffer = new byte[PhoneLinkConstants.MaxHeaderBytes];
        var used = 0;
        try
        {
            while (true)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(used, buffer.Length - used), cts.Token);
                if (n == 0) return (HandshakeVerdict.BadRequest, null, 0);
                used += n;
                var end = Encoding.Latin1.GetString(buffer, 0, used).IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (end >= 0) return (null, Encoding.Latin1.GetString(buffer, 0, end), used - (end + 4));
                if (used == buffer.Length) return (HandshakeVerdict.TooLarge, null, 0);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (HandshakeVerdict.Timeout, null, 0); }
        catch (IOException) { return (HandshakeVerdict.BadRequest, null, 0); }
    }

    public static Task WriteStatusAsync(Stream stream, int status, CancellationToken ct)
    {
        var text = status switch { 403 => "Forbidden", 404 => "Not Found", 408 => "Request Timeout", 503 => "Service Unavailable", _ => "Bad Request" };
        return WriteAsync(stream, $"HTTP/1.1 {status} {text}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", ct);
    }

    public static Task WriteUpgradeAsync(Stream stream, string acceptKey, CancellationToken ct) =>
        WriteAsync(stream, $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {acceptKey}\r\nSec-WebSocket-Protocol: {PhoneLinkConstants.Subprotocol}\r\n\r\n", ct);

    private static async Task WriteAsync(Stream stream, string text, CancellationToken ct)
    {
        var bytes = Encoding.ASCII.GetBytes(text);
        await stream.WriteAsync(bytes, ct);
        await stream.FlushAsync(ct);
    }
}
