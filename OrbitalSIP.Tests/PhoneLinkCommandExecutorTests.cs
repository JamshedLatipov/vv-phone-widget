using OrbitalSIP.Services;
using OrbitalSIP.Services.PhoneLink;
using Xunit;

namespace OrbitalSIP.Tests;

public class PhoneLinkCommandExecutorTests
{
    private static DateTimeOffset _now = new(2026, 12, 19, 9, 0, 0, TimeSpan.Zero);
    private static (PhoneLinkCommandExecutor E, FakePhoneLinkHost H) Make(HostCall? call = null)
    {
        _now = new(2026, 12, 19, 9, 0, 0, TimeSpan.Zero);
        var h = new FakePhoneLinkHost { CurrentCall = call };
        return (new PhoneLinkCommandExecutor(h, () => _now), h);
    }
    private static Task<AckCode?> Run(PhoneLinkCommandExecutor e, CommandFrame c) => e.ExecuteAsync(c, CancellationToken.None);

    [Fact]
    public async Task Hangup()
    {
        var (e, h) = Make();
        Assert.Equal(AckCode.NoActiveCall, await Run(e, new HangupCommand("1", "call-1")));
        Assert.Equal(0, h.Hangups);
        h.CurrentCall = FakePhoneLinkHost.Call(CallState.IncomingRinging);
        Assert.Null(await Run(e, new HangupCommand("2", "call-1")));
        Assert.Equal(1, h.Hangups);
    }

    [Theory]
    [InlineData(CallState.Ringing)]
    [InlineData(CallState.IncomingRinging)]
    public async Task Hold_and_mute_need_an_answered_call(CallState state)
    {
        var (e, h) = Make(FakePhoneLinkHost.Call(state));
        Assert.Equal(AckCode.NoActiveCall, await Run(e, new HoldCommand("1", "call-1", true)));
        Assert.Equal(AckCode.NoActiveCall, await Run(e, new MuteCommand("2", "call-1", true)));
        Assert.Equal(AckCode.NoActiveCall, await Run(e, new TransferCommand("3", "call-1", "100", TransferTargetKindWire.Extension)));
        Assert.Equal(0, h.Holds + h.Mutes + h.Transfers);
    }

    [Fact]
    public async Task Hold_is_a_state_not_a_toggle()
    {
        var (e, h) = Make(FakePhoneLinkHost.Call(CallState.Active));
        Assert.Null(await Run(e, new HoldCommand("1", "call-1", true)));
        Assert.Equal((1, true), (h.Holds, h.LastHold));
        h.CurrentCall = FakePhoneLinkHost.Call(CallState.OnHold);
        Assert.Null(await Run(e, new HoldCommand("2", "call-1", true)));          // already on hold: no second call
        Assert.Equal(1, h.Holds);
        Assert.Null(await Run(e, new HoldCommand("3", "call-1", false)));
        Assert.Equal((2, false), (h.Holds, h.LastHold));
    }

    [Fact]
    public async Task Mute_is_a_state_not_a_toggle()
    {
        var (e, h) = Make(FakePhoneLinkHost.Call(CallState.Active, muted: false));
        Assert.Null(await Run(e, new MuteCommand("1", "call-1", true)));
        Assert.Equal((1, true), (h.Mutes, h.LastMute));
        h.CurrentCall = FakePhoneLinkHost.Call(CallState.Active, muted: true);
        Assert.Null(await Run(e, new MuteCommand("2", "call-1", true)));
        Assert.Equal(1, h.Mutes);
        Assert.Null(await Run(e, new MuteCommand("3", "call-1", false)));
        Assert.Equal(2, h.Mutes);
    }

    [Fact]
    public async Task Transfer_passes_kind_and_target_and_maps_failures()
    {
        var (e, h) = Make(FakePhoneLinkHost.Call(CallState.Active));
        Assert.Null(await Run(e, new TransferCommand("1", "call-1", "support", TransferTargetKindWire.Queue)));
        Assert.Equal((TransferTargetKindWire.Queue, "support"), h.LastTransfer);
        h.TransferResult = HostOp.Failed;
        Assert.Equal(AckCode.Failed, await Run(e, new TransferCommand("2", "call-1", "op-34", TransferTargetKindWire.Extension)));
        h.TransferThrows = new InvalidOperationException("boom");
        Assert.Equal(AckCode.Failed, await Run(e, new TransferCommand("3", "call-1", "op-34", TransferTargetKindWire.Extension)));
        h.CurrentCall = FakePhoneLinkHost.Call(CallState.OnHold);
        h.TransferThrows = null; h.TransferResult = HostOp.Ok;
        Assert.Null(await Run(e, new TransferCommand("4", "call-1", "op-34", TransferTargetKindWire.Extension)));
    }

    [Theory]
    [InlineData("123@evil.example")]
    [InlineData("sip:100")]
    [InlineData("*123#")]
    [InlineData("١٢٣٤٥٦٧")]
    [InlineData("1234567\n")]
    [InlineData("12")]
    public async Task Dial_with_a_number_that_fails_the_strict_rule_never_reaches_the_host(string number)
    {
        var (e, h) = Make();
        Assert.Equal(AckCode.BadArgs, await Run(e, new DialCommand("1", number)));
        Assert.Equal(0, h.Dials);
    }

    [Fact]
    public async Task Dial_normalises_and_passes_the_number()
    {
        var (e, h) = Make();
        Assert.Null(await Run(e, new DialCommand("1", "+992 93 123-45-67")));
        Assert.Equal("+992931234567", h.LastDial);
    }

    [Fact]
    public async Task Dial_refuses_when_not_registered_or_busy_and_reports_a_host_refusal()
    {
        var (e, h) = Make();
        h.Registration = RegistrationState.Failed;
        Assert.Equal(AckCode.NotRegistered, await Run(e, new DialCommand("1", "101")));
        _now = _now.AddSeconds(3);
        h.Registration = RegistrationState.Registered;
        h.CurrentCall = FakePhoneLinkHost.Call(CallState.Ringing);
        Assert.Equal(AckCode.Busy, await Run(e, new DialCommand("2", "101")));
        _now = _now.AddSeconds(3);
        h.CurrentCall = null; h.DialResult = false;
        Assert.Equal(AckCode.Failed, await Run(e, new DialCommand("3", "101")));
        Assert.Equal(1, h.Dials);
    }

    [Fact]
    public async Task Dial_is_rate_limited_per_application_not_per_connection()
    {
        var (e, h) = Make();
        Assert.Null(await Run(e, new DialCommand("1", "101")));
        _now = _now.AddSeconds(1);
        Assert.Equal(AckCode.RateLimited, await Run(e, new DialCommand("2", "102")));
        _now = _now.AddSeconds(1);   // 2 s after the first
        Assert.Null(await Run(e, new DialCommand("3", "103")));
        Assert.Equal(2, h.Dials);
    }

    [Fact]
    public async Task Dial_checks_run_in_the_documented_order()
    {
        // bad_args beats rate_limited beats not_registered beats busy
        var (e, h) = Make(FakePhoneLinkHost.Call(CallState.Active));
        h.Registration = RegistrationState.Failed;
        Assert.Equal(AckCode.BadArgs, await Run(e, new DialCommand("1", "abc")));
        Assert.Equal(AckCode.NotRegistered, await Run(e, new DialCommand("2", "101")));   // arms the rate limit
        Assert.Equal(AckCode.RateLimited, await Run(e, new DialCommand("3", "101")));     // limit outranks not_registered
        _now = _now.AddSeconds(3);
        Assert.Equal(AckCode.NotRegistered, await Run(e, new DialCommand("4", "101")));   // not_registered outranks busy
        h.Registration = RegistrationState.Registered;
        _now = _now.AddSeconds(3);
        Assert.Equal(AckCode.Busy, await Run(e, new DialCommand("5", "101")));
    }

    // ── review: a command is for one call, never for "whatever is current now" ──
    [Fact]
    public async Task A_command_for_another_call_is_no_active_call_and_does_nothing()
    {
        var (e, h) = Make(FakePhoneLinkHost.Call(CallState.Active, id: "B"));
        Assert.Equal(AckCode.NoActiveCall, await Run(e, new HangupCommand("1", "A")));
        Assert.Equal(AckCode.NoActiveCall, await Run(e, new HoldCommand("2", "A", true)));
        Assert.Equal(AckCode.NoActiveCall, await Run(e, new MuteCommand("3", "A", true)));
        Assert.Equal(AckCode.NoActiveCall, await Run(e, new TransferCommand("4", "A", "100", TransferTargetKindWire.Extension)));
        Assert.Equal(0, h.Hangups + h.Holds + h.Mutes + h.Transfers);
    }

    [Fact]
    public async Task The_executor_guards_the_id_itself_even_when_the_host_would_not()
    {
        var (e, h) = Make(FakePhoneLinkHost.Call(CallState.Active, id: "B"));
        h.HostTrustsCallId = true;
        Assert.Equal(AckCode.NoActiveCall, await Run(e, new HangupCommand("1", "A")));
        Assert.Equal(AckCode.NoActiveCall, await Run(e, new HoldCommand("2", "A", true)));
        Assert.Equal(AckCode.NoActiveCall, await Run(e, new MuteCommand("3", "A", true)));
        Assert.Equal(AckCode.NoActiveCall, await Run(e, new TransferCommand("4", "A", "100", TransferTargetKindWire.Extension)));
        Assert.Equal(0, h.Hangups + h.Holds + h.Mutes + h.Transfers);
    }

    [Fact]
    public async Task The_call_may_change_between_the_check_and_the_action_the_host_still_refuses()
    {
        // A ends and B starts after the executor looked: the host re-checks the id with the SIP leg and refuses.
        var (e, h) = Make(FakePhoneLinkHost.Call(CallState.Active, id: "A"));
        h.AfterNextRead = () => h.CurrentCall = FakePhoneLinkHost.Call(CallState.Active, id: "B");
        Assert.Equal(AckCode.NoActiveCall, await Run(e, new HangupCommand("1", "A")));
        Assert.Equal(0, h.Hangups);

        h.CurrentCall = FakePhoneLinkHost.Call(CallState.Active, id: "A");
        h.AfterNextRead = () => h.CurrentCall = FakePhoneLinkHost.Call(CallState.Active, id: "B");
        Assert.Equal(AckCode.NoActiveCall, await Run(e, new MuteCommand("2", "A", true)));
        Assert.Equal(0, h.Mutes);

        h.CurrentCall = FakePhoneLinkHost.Call(CallState.Active, id: "A");
        h.AfterNextRead = () => h.CurrentCall = FakePhoneLinkHost.Call(CallState.Active, id: "B");
        Assert.Equal(AckCode.NoActiveCall, await Run(e, new TransferCommand("3", "A", "100", TransferTargetKindWire.Extension)));
        Assert.Equal(0, h.Transfers);
    }

    [Fact]
    public async Task A_device_that_refuses_the_mute_is_reported_failed()
    {
        var (e, h) = Make(FakePhoneLinkHost.Call(CallState.Active));
        h.MuteResult = HostOp.Failed;
        Assert.Equal(AckCode.Failed, await Run(e, new MuteCommand("1", "call-1", true)));
    }
}
