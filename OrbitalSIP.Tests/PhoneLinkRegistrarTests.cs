using System.Net;
using System.Text;
using OrbitalSIP.Services.PhoneLink;
using Xunit;

namespace OrbitalSIP.Tests;

public class PhoneLinkRegistrarTests
{
    private const string Bearer = "bearer-fixture-value";
    private const string Link = "Qm9v1k2L3m4N5o6P7q8R9s";
    private const string Confirm = "Zk3pQ7wX9mB2nV5cL8dH1a";
    private const string TokenFixture = "aaaa.bbbb.cccc";

    private sealed record Seen(HttpMethod Method, string Url, string? Auth, string? Body);

    private sealed class Handler : HttpMessageHandler
    {
        public readonly List<Seen> Requests = new();
        public Func<HttpRequestMessage, Task<HttpResponseMessage>> Respond = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            Requests.Add(new Seen(request.Method, request.RequestUri!.ToString(), request.Headers.Authorization?.ToString(), body));
            return await Respond(request);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static (PhoneLinkRegistrar R, Handler H, List<string> Log) Make(string? token = Bearer, Func<string?>? baseUrl = null)
    {
        var h = new Handler();
        var log = new List<string>();
        var r = new PhoneLinkRegistrar(new HttpClient(h), () => token, baseUrl ?? (() => "https://crm.test/"), log.Add);
        return (r, h, log);
    }

    // 1 — config
    [Fact]
    public async Task Config_ok_lists_the_origins()
    {
        var (r, h, _) = Make();
        h.Respond = _ => Task.FromResult(Json(HttpStatusCode.OK, """{"webOrigins":["https://a.tj","https://b.tj"]}"""));
        var c = await r.GetConfigAsync(CancellationToken.None);
        Assert.Equal(ConfigStatus.Ok, c.Status);
        Assert.Equal(new[] { "https://a.tj", "https://b.tj" }, c.Origins);
        var seen = Assert.Single(h.Requests);
        Assert.Equal("https://crm.test/api/phone-link/config", seen.Url);
        Assert.Equal("Bearer " + Bearer, seen.Auth);
    }

    [Theory]
    [InlineData("""{"webOrigins":[]}""")]
    [InlineData("""{}""")]
    [InlineData("""{"webOrigins":"https://a.tj"}""")]
    [InlineData("""{"webOrigins":[1,2]}""")]
    [InlineData("""{"webOrigins":["https://a.tj",2]}""")]
    [InlineData("not json")]
    public async Task Config_without_a_usable_list_is_NoOrigin(string body)
    {
        var (r, h, _) = Make();
        h.Respond = _ => Task.FromResult(Json(HttpStatusCode.OK, body));
        var c = await r.GetConfigAsync(CancellationToken.None);
        Assert.Equal(ConfigStatus.NoOrigin, c.Status);
        Assert.Empty(c.Origins);
    }

    [Fact]
    public async Task Config_503_origin_unset_is_NoOrigin_other_503_is_transient()
    {
        var (r, h, _) = Make();
        h.Respond = _ => Task.FromResult(Json(HttpStatusCode.ServiceUnavailable, """{"message":"x","code":"PHONE_LINK_ORIGIN_UNSET"}"""));
        Assert.Equal(ConfigStatus.NoOrigin, (await r.GetConfigAsync(CancellationToken.None)).Status);
        h.Respond = _ => Task.FromResult(Json(HttpStatusCode.ServiceUnavailable, """{"message":"x","code":"PHONE_LINK_UNAVAILABLE"}"""));
        Assert.Equal(ConfigStatus.Transient, (await r.GetConfigAsync(CancellationToken.None)).Status);
    }

    [Theory]
    [InlineData(404, ConfigStatus.NotSupported)]
    [InlineData(501, ConfigStatus.NotSupported)]
    [InlineData(500, ConfigStatus.Transient)]
    [InlineData(502, ConfigStatus.Transient)]
    public async Task Config_status_mapping(int status, ConfigStatus expected)
    {
        var (r, h, _) = Make();
        h.Respond = _ => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status));
        Assert.Equal(expected, (await r.GetConfigAsync(CancellationToken.None)).Status);
    }

    [Fact]
    public async Task Config_network_failure_is_transient()
    {
        var (r, h, _) = Make();
        h.Respond = _ => throw new HttpRequestException("no route");
        Assert.Equal(ConfigStatus.Transient, (await r.GetConfigAsync(CancellationToken.None)).Status);
    }

    // 2 — register
    [Fact]
    public async Task Register_posts_the_exact_body_with_the_bearer()
    {
        var (r, h, _) = Make();
        Assert.Equal(RegisterOutcome.Ok, await r.RegisterAsync(47810, Link, "1.0.39", CancellationToken.None));
        var seen = Assert.Single(h.Requests);
        Assert.Equal(HttpMethod.Post, seen.Method);
        Assert.Equal("https://crm.test/api/phone-link/register", seen.Url);
        Assert.Equal("Bearer " + Bearer, seen.Auth);
        Assert.Equal($$"""{"port":47810,"linkId":"{{Link}}","appVersion":"1.0.39","protocol":1}""", seen.Body);
    }

    [Theory]
    [InlineData(400, RegisterOutcome.Rejected)]
    [InlineData(401, RegisterOutcome.Rejected)]
    [InlineData(403, RegisterOutcome.Rejected)]
    [InlineData(404, RegisterOutcome.NotSupported)]
    [InlineData(501, RegisterOutcome.NotSupported)]
    [InlineData(429, RegisterOutcome.Transient)]
    [InlineData(503, RegisterOutcome.Transient)]
    public async Task Register_status_mapping(int status, RegisterOutcome expected)
    {
        var (r, h, _) = Make();
        h.Respond = _ => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status));
        Assert.Equal(expected, await r.RegisterAsync(47810, Link, "1.0.39", CancellationToken.None));
    }

    [Fact]
    public async Task Register_network_failure_is_transient()
    {
        var (r, h, _) = Make();
        h.Respond = _ => throw new HttpRequestException("down");
        Assert.Equal(RegisterOutcome.Transient, await r.RegisterAsync(47810, Link, "1.0.39", CancellationToken.None));
    }

    // 3 — unregister
    [Fact]
    public async Task Unregister_sends_delete_and_never_waits_longer_than_the_budget()
    {
        var (r, h, _) = Make();
        await r.UnregisterAsync(Link, TimeSpan.FromSeconds(2));
        var seen = Assert.Single(h.Requests);
        Assert.Equal(HttpMethod.Delete, seen.Method);
        Assert.Equal("https://crm.test/api/phone-link/register/" + Link, seen.Url);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var hanging = new PhoneLinkRegistrar(new HttpClient(new HangingHandler()), () => Bearer, () => "https://crm.test");
        await hanging.UnregisterAsync(Link, TimeSpan.FromSeconds(2));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2.6), $"took {sw.Elapsed}");
    }

    private sealed class HangingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage();
        }
    }

    [Theory]
    [InlineData("../../x")]
    [InlineData("Qm9v1k2L3m4N5o6P7q8R9/")]
    [InlineData("Qm9v1k2L3m4N5o6P7q8R9s?x=1")]
    public async Task Unregister_with_a_link_id_outside_the_alphabet_sends_nothing(string linkId)
    {
        var (r, h, _) = Make();
        await r.UnregisterAsync(linkId, TimeSpan.FromSeconds(1));
        Assert.Empty(h.Requests);
    }

    // 4 — verify
    [Fact]
    public async Task Verify_ok_returns_the_confirm_and_keeps_the_token_in_the_body_only()
    {
        var (r, h, log) = Make();
        h.Respond = _ => Task.FromResult(Json(HttpStatusCode.OK, $$"""{"ok":true,"confirm":"{{Confirm}}"}"""));
        var v = await r.VerifyAsync(TokenFixture, Link, CancellationToken.None);
        Assert.Equal(new VerifyResult(VerifyOutcome.Ok, Confirm), v);
        var seen = Assert.Single(h.Requests);
        Assert.Equal("https://crm.test/api/phone-link/verify", seen.Url);
        Assert.DoesNotContain(TokenFixture, seen.Url);
        Assert.Equal($$"""{"token":"{{TokenFixture}}","linkId":"{{Link}}"}""", seen.Body);
        foreach (var secret in new[] { TokenFixture, Confirm, Bearer })
            Assert.DoesNotContain(log, line => line.Contains(secret));
    }

    [Theory]
    [InlineData("""{"ok":true}""")]
    [InlineData("""{"ok":true,"confirm":"short"}""")]
    [InlineData("""{"ok":false,"confirm":"Zk3pQ7wX9mB2nV5cL8dH1a"}""")]
    [InlineData("not json")]
    public async Task Verify_200_without_a_proper_confirm_is_invalid(string body)
    {
        var (r, h, _) = Make();
        h.Respond = _ => Task.FromResult(Json(HttpStatusCode.OK, body));
        var v = await r.VerifyAsync(TokenFixture, Link, CancellationToken.None);
        Assert.Equal(VerifyOutcome.Invalid, v.Outcome);
        Assert.Null(v.Confirm);
    }

    [Theory]
    [InlineData("other_user", VerifyOutcome.OtherUser)]
    [InlineData("expired", VerifyOutcome.Expired)]
    [InlineData("invalid", VerifyOutcome.Invalid)]
    [InlineData("link_mismatch", VerifyOutcome.LinkMismatch)]
    [InlineData("whatever", VerifyOutcome.Invalid)]
    public async Task Verify_403_reason_mapping(string reason, VerifyOutcome expected)
    {
        var (r, h, _) = Make();
        h.Respond = _ => Task.FromResult(Json(HttpStatusCode.Forbidden, $$$"""{"message":"x","code":"PHONE_LINK_VERIFY_REFUSED","params":{"reason":"{{{reason}}}"}}"""));
        var v = await r.VerifyAsync(TokenFixture, Link, CancellationToken.None);
        Assert.Equal(expected, v.Outcome);
        Assert.Null(v.Confirm);
    }

    [Fact]
    public async Task Verify_403_without_reason_and_other_statuses_are_invalid()
    {
        var (r, h, _) = Make();
        h.Respond = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        Assert.Equal(VerifyOutcome.Invalid, (await r.VerifyAsync(TokenFixture, Link, CancellationToken.None)).Outcome);
        foreach (var code in new[] { 401, 503 })
        {
            h.Respond = _ => Task.FromResult(new HttpResponseMessage((HttpStatusCode)code));
            Assert.Equal(VerifyOutcome.Invalid, (await r.VerifyAsync(TokenFixture, Link, CancellationToken.None)).Outcome);
        }
        h.Respond = _ => throw new HttpRequestException("down");
        Assert.Equal(VerifyOutcome.Invalid, (await r.VerifyAsync(TokenFixture, Link, CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task Verify_that_hangs_gives_up_after_three_seconds()
    {
        var r = new PhoneLinkRegistrar(new HttpClient(new HangingHandler()), () => Bearer, () => "https://crm.test");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(VerifyOutcome.Invalid, (await r.VerifyAsync(TokenFixture, Link, CancellationToken.None)).Outcome);
        Assert.InRange(sw.Elapsed.TotalSeconds, 2.5, 4.5);
    }

    // 5 — no bearer
    [Fact]
    public async Task Without_a_bearer_nothing_is_sent()
    {
        foreach (var t in new string?[] { null, "", "  " })
        {
            var (r, h, _) = Make(t);
            Assert.Equal(ConfigStatus.NoToken, (await r.GetConfigAsync(CancellationToken.None)).Status);
            Assert.Equal(RegisterOutcome.NoToken, await r.RegisterAsync(47810, Link, "1.0.39", CancellationToken.None));
            Assert.Equal(VerifyOutcome.Invalid, (await r.VerifyAsync(TokenFixture, Link, CancellationToken.None)).Outcome);
            await r.UnregisterAsync(Link, TimeSpan.FromSeconds(1));
            Assert.Empty(h.Requests);
        }
    }

    // 6 — lazy address and token
    [Fact]
    public async Task Address_and_token_are_read_on_every_request()
    {
        var url = "https://one.test";
        var token = "first";
        var h = new Handler();
        var r = new PhoneLinkRegistrar(new HttpClient(h), () => token, () => url, _ => { });
        await r.RegisterAsync(47810, Link, "1.0.39", CancellationToken.None);
        url = "https://two.test/"; token = "second";
        await r.RegisterAsync(47810, Link, "1.0.39", CancellationToken.None);
        Assert.Equal("https://one.test/api/phone-link/register", h.Requests[0].Url);
        Assert.Equal("https://two.test/api/phone-link/register", h.Requests[1].Url);
        Assert.Equal("Bearer first", h.Requests[0].Auth);
        Assert.Equal("Bearer second", h.Requests[1].Auth);
    }
}
