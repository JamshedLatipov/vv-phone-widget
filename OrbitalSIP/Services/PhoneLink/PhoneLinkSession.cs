using System.Text;
using System.Threading.Channels;
using System.Net.WebSockets;

namespace OrbitalSIP.Services.PhoneLink;

public sealed class PhoneLinkSession
{
    private enum Kind { Text, Binary, Close, TooBig, BadUtf8 }

    private static readonly UTF8Encoding Strict = new(false, true);
    private readonly WebSocket _ws;
    private readonly PhoneLinkServer _server;
    private readonly PhoneLinkServerOptions _o;
    private readonly IPhoneLinkTokenVerifier _verifier;
    private readonly IPhoneLinkCommandSink _sink;
    private readonly Action<string> _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly Channel<ServerFrame> _out = Channel.CreateBounded<ServerFrame>(new BoundedChannelOptions(256) { SingleReader = true });
    private readonly Queue<long> _cmdStamps = new();
    private readonly Dictionary<string, AckCode?> _seen = new();
    private readonly Queue<string> _seenOrder = new();
    private Task _writer = Task.CompletedTask;
    /// <summary>The Origin the tab connected with (compared to the CRM's list whenever it changes).</summary>
    public string? Origin { get; }
    private bool _authenticated;
    private int _closed;
    /// <summary>Completed by the writer once `auth_ok` has really left (true) or failed to (false): commands are read only after that.</summary>
    private readonly TaskCompletionSource<bool> _authOkSent = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public PhoneLinkSession(WebSocket ws, PhoneLinkServer server, PhoneLinkServerOptions o,
        IPhoneLinkTokenVerifier verifier, IPhoneLinkCommandSink sink, Action<string> log, string? origin = null)
    { _ws = ws; _server = server; _o = o; _verifier = verifier; _sink = sink; _log = log; Origin = origin; }

    internal void AbortNow() => Abort();

    public async Task RunAsync(Action onAuthenticatedOrDone)
    {
        _writer = Task.Run(WriteLoopAsync);
        Enqueue(new HelloFrame(PhoneLinkConstants.Protocol, _o.AppVersion, _o.LinkId));
        var authDeadline = Environment.TickCount64 + (long)_o.AuthTimeout.TotalMilliseconds;
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                // The limit is a timer racing the receive, NOT a token passed into ReceiveAsync: cancelling a pending
                // ManagedWebSocket.ReceiveAsync aborts the socket, and the tab would see 1006 instead of 4003 / 1000.
                var limit = _authenticated ? _o.IdleTimeout : TimeSpan.FromMilliseconds(Math.Max(1, authDeadline - Environment.TickCount64));
                var receive = ReceiveAsync(_cts.Token);
                _ = receive.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);   // never an unobserved task exception
                using var timerCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                var timer = Task.Delay(limit, timerCts.Token);
                if (await Task.WhenAny(receive, timer).ConfigureAwait(false) != receive && !receive.IsCompleted)
                {
                    await CloseAsync(_authenticated ? PhoneLinkConstants.CloseNormal : PhoneLinkConstants.CloseAuthTimeout).ConfigureAwait(false);
                    await Task.WhenAny(receive, Task.Delay(1000)).ConfigureAwait(false);   // the tab's close reply, if it sends one
                    return;
                }
                timerCts.Cancel();
                (Kind kind, string? text) read = await receive.ConfigureAwait(false);

                switch (read.kind)
                {
                    case Kind.Close: await CloseAsync(PhoneLinkConstants.CloseNormal).ConfigureAwait(false); return;
                    case Kind.TooBig: await CloseAsync(PhoneLinkConstants.CloseTooBig).ConfigureAwait(false); return;
                    case Kind.Binary or Kind.BadUtf8: await CloseAsync(PhoneLinkConstants.CloseBadFrame).ConfigureAwait(false); return;
                }
                if (!PhoneLinkProtocol.TryParseClientFrame(read.text!, out var frame, out var failure))
                {
                    if (!_authenticated || failure!.Kind == PhoneLinkParseError.Malformed || failure.Id is null)
                    { await CloseAsync(PhoneLinkConstants.CloseBadFrame).ConfigureAwait(false); return; }
                    // Same rule as for a good command: an id answers once, whatever the first answer was.
                    if (_seen.TryGetValue(failure.Id, out var prior)) { Enqueue(new AckFrame(failure.Id, prior)); continue; }
                    var refusal = failure.Kind == PhoneLinkParseError.BadArgs ? AckCode.BadArgs : AckCode.Unsupported;
                    Remember(failure.Id, refusal);
                    Enqueue(new AckFrame(failure.Id, refusal));
                    continue;
                }
                if (!_authenticated)
                {
                    if (frame is not AuthFrame auth) { await CloseAsync(PhoneLinkConstants.CloseBadFrame).ConfigureAwait(false); return; }   // команда и ping до auth_ok — 4005
                    if (!await AuthenticateAsync(auth.Token).ConfigureAwait(false)) return;
                    // No command is read before `auth_ok` is on the wire: a command acted on without the tab ever seeing
                    // the confirmation would be an action nobody can account for.
                    var sent = await Task.WhenAny(_authOkSent.Task, Task.Delay(_o.SendTimeout + TimeSpan.FromSeconds(1), _cts.Token)).ConfigureAwait(false);
                    if (sent != _authOkSent.Task || !_authOkSent.Task.Result) { Abort(); return; }
                    _authenticated = true;
                    onAuthenticatedOrDone();
                    continue;
                }
                if (!await HandleAuthenticatedAsync(frame!).ConfigureAwait(false)) return;
            }
        }
        catch (Exception ex) when (ex is IOException or WebSocketException or ObjectDisposedException or OperationCanceledException)
        { /* обрыв — штатно */ }
        finally
        {
            onAuthenticatedOrDone();
            _server.Remove(this);
            // However the session ends (a network drop included) the writer is told there is nothing more and given a
            // moment to finish; a writer parked on an empty queue would otherwise outlive the connection.
            Interlocked.Exchange(ref _closed, 1);
            _out.Writer.TryComplete();
            try { await Task.WhenAny(_writer, Task.Delay(500)).ConfigureAwait(false); } catch (Exception) { }
            _cts.Cancel();
            _cts.Dispose();
        }
    }

    private async Task<bool> AuthenticateAsync(string token)
    {
        // формат токена и общий предел verify проверяются ДО обращения в CRM: мусор с подделанным Origin не должен жечь запросы под Bearer оператора
        if (!PhoneLinkRules.IsTokenShape(token) || !_server.TryTakeVerifyBudget())
        { Enqueue(new AuthFailedFrame(AuthFailedReason.Invalid)); await CloseAsync(PhoneLinkConstants.CloseAuthFailed).ConfigureAwait(false); return false; }

        using var c = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        c.CancelAfter(TimeSpan.FromSeconds(4));
        VerifyResult result;
        try { result = await _verifier.VerifyAsync(token, _o.LinkId, c.Token).ConfigureAwait(false); }
        catch (Exception) { result = new VerifyResult(VerifyOutcome.Invalid); }

        if (result.Outcome != VerifyOutcome.Ok || result.Confirm is null || !PhoneLinkRules.IsConfirm(result.Confirm))
        {
            var reason = result.Outcome switch
            {
                VerifyOutcome.OtherUser => AuthFailedReason.OtherUser,
                VerifyOutcome.Expired => AuthFailedReason.Expired,
                VerifyOutcome.LinkMismatch => AuthFailedReason.LinkMismatch,
                _ => AuthFailedReason.Invalid,
            };
            Enqueue(new AuthFailedFrame(reason));
            await CloseAsync(PhoneLinkConstants.CloseAuthFailed).ConfigureAwait(false);
            return false;
        }
        _server.RefundVerifyBudget();
        // принять, поставить `auth_ok` и чистый начальный снимок — всё под одним замком сервера (порядок кадров и seq)
        if (!_server.TryAdmit(this, result.Confirm)) { await CloseAsync(PhoneLinkConstants.CloseTooManyTabs).ConfigureAwait(false); return false; }   // auth_ok не отдаётся
        return true;
    }

    private async Task<bool> HandleAuthenticatedAsync(ClientFrame frame)
    {
        if (frame is PingFrame ping) { Enqueue(new PongFrame(ping.T)); return true; }
        if (frame is not CommandFrame cmd) { await CloseAsync(PhoneLinkConstants.CloseBadFrame).ConfigureAwait(false); return false; }

        var now = Environment.TickCount64;
        while (_cmdStamps.Count > 0 && now - _cmdStamps.Peek() > 1000) _cmdStamps.Dequeue();
        if (_cmdStamps.Count >= PhoneLinkConstants.MaxCommandsPerSecond) { await CloseAsync(PhoneLinkConstants.CloseBadFrame).ConfigureAwait(false); return false; }
        _cmdStamps.Enqueue(now);

        // повтор id — не выполнять заново, повторить прежний ack (отклонение 14)
        if (_seen.TryGetValue(cmd.Id, out var previous)) { Enqueue(new AckFrame(cmd.Id, previous)); return true; }

        AckCode? code;
        if (cmd is DialCommand d)
        {
            var number = PhoneLinkRules.NormalizeDialNumber(d.Number);   // вкладке не доверяем: нормализуем ещё раз
            code = number is null ? AckCode.BadArgs : await ExecuteAsync(d with { Number = number }).ConfigureAwait(false);
        }
        else code = await ExecuteAsync(cmd).ConfigureAwait(false);

        Remember(cmd.Id, code);
        Enqueue(new AckFrame(cmd.Id, code));
        return true;
    }

    private async Task<AckCode?> ExecuteAsync(CommandFrame cmd)
    {
        using var c = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        c.CancelAfter(TimeSpan.FromSeconds(3));
        try { return await _sink.ExecuteAsync(cmd, c.Token).ConfigureAwait(false); }
        catch (Exception) { return AckCode.Failed; }       // и таймаут, и исключение: ответ уходит всегда; текст исключения не логируется
    }

    private void Remember(string id, AckCode? code)
    {
        _seen[id] = code; _seenOrder.Enqueue(id);
        while (_seenOrder.Count > 64) _seen.Remove(_seenOrder.Dequeue());
    }

    /// <summary>Копит кадр до EndOfMessage; сверх 8192 байт — TooBig. Ровно 8192 допустимо.</summary>
    private async Task<(Kind, string?)> ReceiveAsync(CancellationToken ct)
    {
        var buffer = new byte[PhoneLinkConstants.MaxFrameBytes];
        var used = 0;
        while (true)
        {
            var r = await _ws.ReceiveAsync(buffer.AsMemory(used), ct).ConfigureAwait(false);
            if (r.MessageType == WebSocketMessageType.Close) return (Kind.Close, null);
            if (r.MessageType == WebSocketMessageType.Binary) return (Kind.Binary, null);
            used += r.Count;
            if (r.EndOfMessage) break;
            if (used == buffer.Length) return (Kind.TooBig, null);      // буфер полон, а сообщение не кончилось
        }
        try { return (Kind.Text, Strict.GetString(buffer, 0, used)); }
        catch (DecoderFallbackException) { return (Kind.BadUtf8, null); }
    }

    /// <summary>Ставит кадр в очередь вкладки; не блокирует. Очередь полна → вкладка не читает, соединение рвётся.</summary>
    internal void Enqueue(ServerFrame frame)
    {
        if (Volatile.Read(ref _closed) == 1) return;                 // закрываемся: очередь дописывается, новое не принимаем
        if (!_out.Writer.TryWrite(frame)) Abort();
    }

    private async Task WriteLoopAsync()
    {
        try
        {
            await foreach (var frame in _out.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                using var t = new CancellationTokenSource(_o.SendTimeout);          // на каждый кадр — 2 с
                try { await _ws.SendAsync(Encoding.UTF8.GetBytes(PhoneLinkProtocol.Serialize(frame)), WebSocketMessageType.Text, true, t.Token).ConfigureAwait(false); }
                catch (Exception) { _authOkSent.TrySetResult(false); Abort(); return; }
                if (frame is AuthOkFrame) _authOkSent.TrySetResult(true);
            }
        }
        catch (Exception) { _authOkSent.TrySetResult(false); Abort(); }
        finally { _authOkSent.TrySetResult(false); }
    }

    private void Abort()
    {
        try { _ws.Abort(); } catch (Exception) { }
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>Дописывает очередь, затем закрывает кадром Close с кодом (≤ 1 с); пустой текст закрытия. Идемпотентно.</summary>
    public async Task CloseAsync(int code)
    {
        if (Interlocked.Exchange(ref _closed, 1) == 1) return;
        _out.Writer.TryComplete();
        await Task.WhenAny(_writer, Task.Delay(1000)).ConfigureAwait(false);
        try
        {
            using var t = new CancellationTokenSource(1000);
            await _ws.CloseOutputAsync((WebSocketCloseStatus)code, null, t.Token).ConfigureAwait(false);
        }
        catch (Exception) { Abort(); }
        _server.Remove(this);
    }
}
