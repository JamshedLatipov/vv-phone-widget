using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OrbitalSIP.Services.PhoneLink;

public enum ConfigStatus { Ok, NoOrigin, NotSupported, NoToken, Transient }

/// <summary>`Origins` is filled only for `Ok` (for `NoOrigin` it is empty).</summary>
public sealed record ConfigResult(ConfigStatus Status, IReadOnlyList<string> Origins);

public enum RegisterOutcome { Ok, Rejected, NotSupported, NoToken, Transient }

/// <summary>
/// The CRM side of the link: /api/phone-link/{config,register,verify}. The token and the address are read on EVERY request
/// (SipService.Start(settings) replaces its settings object, a captured one goes stale). Nothing secret reaches the log:
/// no token, no confirm, no Bearer, no bodies; exceptions are logged by type only.
/// </summary>
public sealed class PhoneLinkRegistrar : IPhoneLinkTokenVerifier
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan VerifyTimeout = TimeSpan.FromSeconds(3);

    private readonly HttpClient _http;
    private readonly Func<string?> _accessToken;
    private readonly Func<string?> _baseUrl;
    private readonly Action<string> _log;

    public PhoneLinkRegistrar(HttpClient http, Func<string?> accessToken, Func<string?> baseUrl, Action<string>? log = null)
    {
        _http = http; _accessToken = accessToken; _baseUrl = baseUrl;
        _log = log ?? (line => AppLogger.Log("PhoneLink", line));
    }

    private bool TryPrepare(HttpMethod method, string path, out HttpRequestMessage? request, out bool noToken)
    {
        request = null; noToken = false;
        var token = _accessToken();
        if (string.IsNullOrWhiteSpace(token)) { noToken = true; return false; }
        var baseUrl = _baseUrl()?.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(baseUrl)) return false;
        request = new HttpRequestMessage(method, baseUrl + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return true;
    }

    private static async Task<JsonNode?> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return JsonNode.Parse(text);
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException or InvalidOperationException) { return null; }
    }

    // ── GET /api/phone-link/config ─────────────────────────────────────────
    public async Task<ConfigResult> GetConfigAsync(CancellationToken ct)
    {
        if (!TryPrepare(HttpMethod.Get, "/api/phone-link/config", out var request, out var noToken))
            return new ConfigResult(noToken ? ConfigStatus.NoToken : ConfigStatus.Transient, Array.Empty<string>());
        using (request)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(RequestTimeout);
            try
            {
                using var response = await _http.SendAsync(request!, cts.Token).ConfigureAwait(false);
                var code = (int)response.StatusCode;
                _log($"config -> {code}");
                if (code is 404 or 501) return new ConfigResult(ConfigStatus.NotSupported, Array.Empty<string>());
                if (code == 503)
                {
                    var err = await ReadJsonAsync(response, cts.Token).ConfigureAwait(false);
                    return err?["code"]?.GetValue<string>() == "PHONE_LINK_ORIGIN_UNSET"
                        ? new ConfigResult(ConfigStatus.NoOrigin, Array.Empty<string>())
                        : new ConfigResult(ConfigStatus.Transient, Array.Empty<string>());
                }
                if (!response.IsSuccessStatusCode) return new ConfigResult(ConfigStatus.Transient, Array.Empty<string>());

                var body = await ReadJsonAsync(response, cts.Token).ConfigureAwait(false);
                if (body?["webOrigins"] is not JsonArray arr) return new ConfigResult(ConfigStatus.NoOrigin, Array.Empty<string>());
                var origins = new List<string>();
                foreach (var item in arr)
                {
                    if (item is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrEmpty(s)) origins.Add(s);
                    else return new ConfigResult(ConfigStatus.NoOrigin, Array.Empty<string>());      // a list with a non-string is not a list we trust
                }
                return origins.Count == 0
                    ? new ConfigResult(ConfigStatus.NoOrigin, Array.Empty<string>())
                    : new ConfigResult(ConfigStatus.Ok, origins);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException)
            {
                _log($"config failed ({ex.GetType().Name})");
                return new ConfigResult(ConfigStatus.Transient, Array.Empty<string>());
            }
        }
    }

    // ── POST /api/phone-link/register ──────────────────────────────────────
    public async Task<RegisterOutcome> RegisterAsync(int port, string linkId, string appVersion, CancellationToken ct)
    {
        if (!TryPrepare(HttpMethod.Post, "/api/phone-link/register", out var request, out var noToken))
            return noToken ? RegisterOutcome.NoToken : RegisterOutcome.Transient;
        using (request)
        {
            var body = new JsonObject { ["port"] = port, ["linkId"] = linkId, ["appVersion"] = appVersion, ["protocol"] = PhoneLinkConstants.Protocol };
            request!.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(RequestTimeout);
            try
            {
                using var response = await _http.SendAsync(request, cts.Token).ConfigureAwait(false);
                var code = (int)response.StatusCode;
                _log($"register -> {code}");
                if (response.IsSuccessStatusCode) return RegisterOutcome.Ok;
                return code switch
                {
                    400 or 401 or 403 => RegisterOutcome.Rejected,
                    404 or 501 => RegisterOutcome.NotSupported,
                    _ => RegisterOutcome.Transient,
                };
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException)
            {
                _log($"register failed ({ex.GetType().Name})");
                return RegisterOutcome.Transient;
            }
        }
    }

    // ── DELETE /api/phone-link/register/:linkId ────────────────────────────
    /// <summary>Never throws. A linkId outside the allowed alphabet is not sent at all (it goes into the path).</summary>
    public async Task UnregisterAsync(string linkId, TimeSpan budget)
    {
        if (!PhoneLinkRules.IsLinkId(linkId)) return;
        if (!TryPrepare(HttpMethod.Delete, "/api/phone-link/register/" + linkId, out var request, out _)) return;
        using (request)
        {
            using var cts = new CancellationTokenSource(budget);
            try
            {
                using var response = await _http.SendAsync(request!, cts.Token).ConfigureAwait(false);
                _log($"unregister -> {(int)response.StatusCode}");
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException)
            {
                _log($"unregister failed ({ex.GetType().Name})");
            }
        }
    }

    // ── POST /api/phone-link/verify ────────────────────────────────────────
    /// <summary>Never throws: any network trouble is Invalid. The token travels only in the body.</summary>
    public async Task<VerifyResult> VerifyAsync(string token, string linkId, CancellationToken ct)
    {
        var invalid = new VerifyResult(VerifyOutcome.Invalid);
        if (!TryPrepare(HttpMethod.Post, "/api/phone-link/verify", out var request, out _)) return invalid;
        using (request)
        {
            var body = new JsonObject { ["token"] = token, ["linkId"] = linkId };
            request!.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(VerifyTimeout);
            try
            {
                using var response = await _http.SendAsync(request, cts.Token).ConfigureAwait(false);
                var code = (int)response.StatusCode;
                _log($"verify -> {code}");
                var json = await ReadJsonAsync(response, cts.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    var confirm = json?["confirm"] is JsonValue v && v.TryGetValue<string>(out var c) ? c : null;
                    // a CRM that does not hand out `confirm` is an old one: the tab could not be shown that this is the real app
                    return json?["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var okValue) && okValue
                           && confirm is not null && PhoneLinkRules.IsConfirm(confirm)
                        ? new VerifyResult(VerifyOutcome.Ok, confirm)
                        : invalid;
                }
                if (code == 403)
                {
                    var reason = json?["params"]?["reason"] is JsonValue r && r.TryGetValue<string>(out var rs) ? rs : null;
                    return reason switch
                    {
                        "other_user" => new VerifyResult(VerifyOutcome.OtherUser),
                        "expired" => new VerifyResult(VerifyOutcome.Expired),
                        "link_mismatch" => new VerifyResult(VerifyOutcome.LinkMismatch),
                        _ => invalid,
                    };
                }
                return invalid;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException)
            {
                _log($"verify failed ({ex.GetType().Name})");
                return invalid;
            }
        }
    }
}
