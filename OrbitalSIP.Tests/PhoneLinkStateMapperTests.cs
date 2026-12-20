using OrbitalSIP.Services;
using OrbitalSIP.Services.PhoneLink;
using Xunit;

namespace OrbitalSIP.Tests;

public class PhoneLinkStateMapperTests
{
    private static readonly DateTimeOffset Answered = new(2026, 12, 19, 9, 0, 4, TimeSpan.Zero);

    [Theory]
    [InlineData(CallState.Ringing, LinkCallDirection.Out, LinkCallStatus.Ringing)]
    [InlineData(CallState.IncomingRinging, LinkCallDirection.In, LinkCallStatus.Ringing)]
    [InlineData(CallState.Active, LinkCallDirection.In, LinkCallStatus.Active)]
    [InlineData(CallState.Active, LinkCallDirection.Out, LinkCallStatus.Active)]
    [InlineData(CallState.OnHold, LinkCallDirection.In, LinkCallStatus.Held)]
    public void Call_state_maps_to_status_and_keeps_the_direction(CallState state, LinkCallDirection dir, LinkCallStatus status)
    {
        var host = new FakePhoneLinkHost { CurrentCall = FakePhoneLinkHost.Call(state, dir) };
        var f = new PhoneLinkStateMapper().Advance(host);
        Assert.Equal(status, f.Call!.Status);
        Assert.Equal(dir, f.Call.Direction);
        Assert.Equal("+992931234567", f.Call.Number);          // as SIP gave it
    }

    [Fact]
    public void Idle_is_call_null()
    {
        var m = new PhoneLinkStateMapper();
        Assert.Null(m.Advance(new FakePhoneLinkHost()).Call);
        Assert.Null(m.Peek(new FakePhoneLinkHost()).Call);
    }

    [Theory]
    [InlineData(RegistrationState.Registered, true, LinkRegistration.Registered)]
    [InlineData(RegistrationState.Unregistered, true, LinkRegistration.Registering)]
    [InlineData(RegistrationState.Unregistered, false, LinkRegistration.Unregistered)]
    [InlineData(RegistrationState.Failed, true, LinkRegistration.Unregistered)]
    [InlineData(RegistrationState.Paused, true, LinkRegistration.Unregistered)]
    public void Registration_mapping(RegistrationState state, bool credentials, LinkRegistration expected)
    {
        var host = new FakePhoneLinkHost { Registration = state, HasCredentials = credentials };
        Assert.Equal(expected, new PhoneLinkStateMapper().Peek(host).Registration);
    }

    [Fact]
    public void Peek_is_pure_and_never_returns_ended()
    {
        var m = new PhoneLinkStateMapper();
        var host = new FakePhoneLinkHost { CurrentCall = FakePhoneLinkHost.Call(CallState.Active, answered: Answered) };
        m.Advance(host);
        host.CurrentCall = null;
        for (var i = 0; i < 3; i++) Assert.Null(m.Peek(host).Call);          // however many times, still call:null, and nothing is consumed
        var ended = m.Advance(host);
        Assert.Equal(LinkCallStatus.Ended, ended.Call!.Status);              // Peek did not eat the ended frame
        Assert.Equal("call-1", ended.Call.CallId);
        Assert.Equal(Answered, ended.Call.AnsweredAt);
        Assert.Equal(new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.Zero), ended.Call.StartedAt);
        Assert.Null(m.Advance(host).Call);                                   // exactly one ended, then null
    }

    [Fact]
    public void Ended_is_sent_exactly_once()
    {
        var m = new PhoneLinkStateMapper();
        var host = new FakePhoneLinkHost { CurrentCall = FakePhoneLinkHost.Call(CallState.Active) };
        Assert.Equal(LinkCallStatus.Active, m.Advance(host).Call!.Status);
        host.CurrentCall = null;
        Assert.Equal(LinkCallStatus.Ended, m.Advance(host).Call!.Status);
        Assert.Null(m.Advance(host).Call);
        Assert.Null(m.Advance(host).Call);
    }

    [Fact]
    public void Unique_id_is_per_call_and_does_not_move_to_the_next_one()
    {
        var m = new PhoneLinkStateMapper();
        var host = new FakePhoneLinkHost { CurrentCall = FakePhoneLinkHost.Call(CallState.Active, id: "a") };
        Assert.Null(m.Advance(host).Call!.UniqueId);
        Assert.True(m.SetUniqueId("a", "1765880000.123"));
        Assert.False(m.SetUniqueId("a", "1765880000.123"));                  // nothing new
        Assert.Equal("1765880000.123", m.Advance(host).Call!.UniqueId);
        Assert.Equal("1765880000.123", m.Peek(host).Call!.UniqueId);

        host.CurrentCall = null; m.Advance(host); m.Advance(host);
        host.CurrentCall = FakePhoneLinkHost.Call(CallState.Active, id: "b");
        Assert.Null(m.Advance(host).Call!.UniqueId);
    }

    [Fact]
    public void Answered_at_appears_only_when_the_host_reports_it()
    {
        var m = new PhoneLinkStateMapper();
        var host = new FakePhoneLinkHost { CurrentCall = FakePhoneLinkHost.Call(CallState.IncomingRinging) };
        Assert.Null(m.Advance(host).Call!.AnsweredAt);
        host.CurrentCall = FakePhoneLinkHost.Call(CallState.Active, answered: Answered);
        Assert.Equal(Answered, m.Advance(host).Call!.AnsweredAt);
    }

    [Fact]
    public void Call_id_is_stable_within_a_call_and_new_for_the_next()
    {
        var m = new PhoneLinkStateMapper();
        var host = new FakePhoneLinkHost { CurrentCall = FakePhoneLinkHost.Call(CallState.Active, id: "x") };
        Assert.Equal("x", m.Advance(host).Call!.CallId);
        Assert.Equal("x", m.Advance(host).Call!.CallId);
        host.CurrentCall = FakePhoneLinkHost.Call(CallState.Active, id: "y");
        Assert.Equal("y", m.Advance(host).Call!.CallId);
    }
}
