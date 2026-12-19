using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using OrbitalSIP.Services.PhoneLink;
using Xunit;

namespace OrbitalSIP.Tests;

public class PhoneLinkHandshakeTests
{
    private const int Port = 47810;
    private const string Origin = "https://crm.test";
    private static readonly string[] Allowed = { Origin };
    private const string Key = "dGhlIHNhbXBsZSBub25jZQ==";

    private static readonly JsonNode Fixture = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "phone-link-v1.json")))!;

    /// <summary>A correct request by default; any header can be replaced (null removes it).</summary>
    private static string Head(string? method = "GET", string? path = "/phone-link", string? version = "HTTP/1.1",
        IDictionary<string, string?>? over = null, params string[] extraLines)
    {
        var h = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Host"] = $"127.0.0.1:{Port}",
            ["Origin"] = Origin,
            ["Upgrade"] = "websocket",
            ["Connection"] = "Upgrade",
            ["Sec-WebSocket-Version"] = "13",
            ["Sec-WebSocket-Key"] = Key,
            ["Sec-WebSocket-Protocol"] = PhoneLinkConstants.Subprotocol,
        };
        if (over is not null) foreach (var (k, v) in over) h[k] = v;
        var sb = new StringBuilder($"{method} {path} {version}");
        foreach (var (k, v) in h) if (v is not null) sb.Append("\r\n").Append(k).Append(": ").Append(v);
        foreach (var l in extraLines) sb.Append("\r\n").Append(l);
        return sb.ToString();
    }

    private static HandshakeResult Eval(string head, string[]? allowed = null) => PhoneLinkHandshake.Evaluate(head, Port, allowed ?? Allowed);
    private static HandshakeVerdict Verdict(string head, string[]? allowed = null) => Eval(head, allowed).Verdict;

    [Fact]
    public void Correct_request_upgrades_with_the_RFC6455_accept_key()
    {
        var r = Eval(Head());
        Assert.Equal(HandshakeVerdict.Upgrade, r.Verdict);
        Assert.Equal("s3pPLMBiTxaQ9kYGzzhZRbK+xOo=", r.AcceptKey);
    }

    [Fact]
    public void Origin_rows_of_the_fixture()
    {
        foreach (var row in Fixture["origins"]!.AsArray())
        {
            var allowed = row!["allowed"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray();
            var origin = row["origin"]?.GetValue<string>();
            var expected = row["match"]!.GetValue<bool>() ? HandshakeVerdict.Upgrade : HandshakeVerdict.Forbidden;
            if (origin is not null && origin != origin.Trim()) continue;   // OWS around a header value is trimmed by the parser (RFC 9110)
            var over = new Dictionary<string, string?> { ["Origin"] = origin };
            Assert.True(expected == Verdict(Head(over: over), allowed), $"origin={origin ?? "<none>"}");
        }
    }

    [Fact]
    public void Host_rows_of_the_fixture()
    {
        foreach (var row in Fixture["hosts"]!.AsArray())
        {
            var host = row!["host"]?.GetValue<string>();
            if (host is not null && host != host.Trim()) continue;   // "127.0.0.1:47810 " is refused by HostMatches (rules test); the head parser trims OWS first
            var expected = row["ok"]!.GetValue<bool>() ? HandshakeVerdict.Upgrade : HandshakeVerdict.Forbidden;
            var over = new Dictionary<string, string?> { ["Host"] = host };
            Assert.True(expected == Verdict(Head(over: over)), $"host={host ?? "<none>"}");
        }
    }

    [Fact]
    public void Missing_Origin_is_forbidden() =>
        Assert.Equal(HandshakeVerdict.Forbidden, Verdict(Head(over: new Dictionary<string, string?> { ["Origin"] = null })));

    [Fact]
    public void Duplicated_Origin_or_Host_is_a_bad_request()
    {
        Assert.Equal(HandshakeVerdict.BadRequest, Verdict(Head(extraLines: $"Origin: {Origin}")));
        Assert.Equal(HandshakeVerdict.BadRequest, Verdict(Head(extraLines: $"Host: 127.0.0.1:{Port}")));
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/phone-link/")]
    [InlineData("/phone-link?x=1")]
    [InlineData("/PHONE-LINK")]
    public void Wrong_path_is_not_found(string path) => Assert.Equal(HandshakeVerdict.NotFound, Verdict(Head(path: path)));

    [Fact]
    public void Bad_origin_wins_over_a_wrong_path()
    {
        var over = new Dictionary<string, string?> { ["Origin"] = "https://evil.example" };
        Assert.Equal(HandshakeVerdict.Forbidden, Verdict(Head(path: "/", over: over)));
    }

    [Fact]
    public void Upgrade_conditions_are_all_required()
    {
        static Dictionary<string, string?> O(string k, string? v) => new() { [k] = v };
        Assert.Equal(HandshakeVerdict.BadRequest, Verdict(Head(over: O("Upgrade", null))));
        Assert.Equal(HandshakeVerdict.BadRequest, Verdict(Head(over: O("Connection", "keep-alive"))));
        Assert.Equal(HandshakeVerdict.BadRequest, Verdict(Head(over: O("Sec-WebSocket-Version", "8"))));
        Assert.Equal(HandshakeVerdict.BadRequest, Verdict(Head(over: O("Sec-WebSocket-Key", "not base64!"))));
        Assert.Equal(HandshakeVerdict.BadRequest, Verdict(Head(over: O("Sec-WebSocket-Key", Convert.ToBase64String(new byte[8])))));
        Assert.Equal(HandshakeVerdict.BadRequest, Verdict(Head(over: O("Sec-WebSocket-Protocol", null))));
        Assert.Equal(HandshakeVerdict.BadRequest, Verdict(Head(over: O("Sec-WebSocket-Protocol", "other.v1"))));
        Assert.Equal(HandshakeVerdict.Upgrade, Verdict(Head(over: O("Sec-WebSocket-Protocol", "other.v1, proffi-phone.v1"))));
        Assert.Equal(HandshakeVerdict.Upgrade, Verdict(Head(over: O("Connection", "keep-alive, Upgrade"))));
    }

    [Fact]
    public void Method_version_and_header_shape()
    {
        Assert.Equal(HandshakeVerdict.BadRequest, Verdict(Head(method: "POST")));
        Assert.Equal(HandshakeVerdict.BadRequest, Verdict(Head(version: "HTTP/1.0")));
        Assert.Equal(HandshakeVerdict.BadRequest, Verdict(Head(extraLines: "no-colon-here")));
    }

    [Fact]
    public void Strict_head_parsing()
    {
        Assert.Equal(HandshakeVerdict.BadRequest, Verdict(Head(extraLines: "X-Thing : value")));          // space before ':'
        Assert.Equal(HandshakeVerdict.BadRequest, Verdict(Head(extraLines: "X Thing: value")));           // name outside the token set
        Assert.Equal(HandshakeVerdict.BadRequest, Verdict(Head(extraLines: " folded-continuation")));     // obs-fold
        Assert.Equal(HandshakeVerdict.BadRequest, Verdict(Head(extraLines: "\tfolded-continuation")));
        Assert.Equal(HandshakeVerdict.BadRequest, Verdict(Head().Replace("\r\nOrigin", "\nOrigin")));     // bare \n
        Assert.Equal(HandshakeVerdict.BadRequest, Verdict(Head(extraLines: "Content-Length: 5")));
        Assert.Equal(HandshakeVerdict.Upgrade, Verdict(Head(extraLines: "Content-Length: 0")));
        Assert.Equal(HandshakeVerdict.BadRequest, Verdict(Head(extraLines: "Transfer-Encoding: chunked")));
        Assert.Equal(HandshakeVerdict.BadRequest, Verdict(Head(extraLines: "X-Bin: a\u0001b")));          // control character
        Assert.Equal(HandshakeVerdict.BadRequest, Verdict(Head(extraLines: "X-Utf: \u00e9")));            // non-ASCII
    }

    [Fact]
    public async Task Oversized_head_is_too_large()
    {
        var bytes = Encoding.ASCII.GetBytes("GET /phone-link HTTP/1.1\r\nX-Pad: " + new string('a', 9000));
        var (failure, _, _) = await PhoneLinkHandshake.ReadHeadAsync(new MemoryStream(bytes), TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.Equal(HandshakeVerdict.TooLarge, failure);
    }

    [Fact]
    public async Task Stream_closed_mid_head_is_a_bad_request()
    {
        var bytes = Encoding.ASCII.GetBytes("GET /phone-link HTTP/1.1\r\nHost: x");
        var (failure, _, _) = await PhoneLinkHandshake.ReadHeadAsync(new MemoryStream(bytes), TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.Equal(HandshakeVerdict.BadRequest, failure);
    }

    private sealed class DripStream : Stream
    {
        private readonly byte[] _data; private int _pos; private readonly int _delayMs;
        public DripStream(byte[] data, int delayMs) { _data = data; _delayMs = delayMs; }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_pos >= _data.Length) { await Task.Delay(Timeout.Infinite, ct); }
            await Task.Delay(_delayMs, ct);
            buffer.Span[0] = _data[_pos++];
            return 1;
        }
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Slow_client_times_out()
    {
        var stream = new DripStream(Encoding.ASCII.GetBytes(Head() + "\r\n\r\n"), 100);
        var (failure, _, _) = await PhoneLinkHandshake.ReadHeadAsync(stream, TimeSpan.FromMilliseconds(300), CancellationToken.None);
        Assert.Equal(HandshakeVerdict.Timeout, failure);
    }

    [Fact]
    public async Task Bytes_after_the_blank_line_are_reported_as_leftover()
    {
        var bytes = Encoding.ASCII.GetBytes(Head() + "\r\n\r\nx");
        var (failure, head, leftover) = await PhoneLinkHandshake.ReadHeadAsync(new MemoryStream(bytes), TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.Null(failure);
        Assert.Equal(Head(), head);
        Assert.Equal(1, leftover);
    }
}
