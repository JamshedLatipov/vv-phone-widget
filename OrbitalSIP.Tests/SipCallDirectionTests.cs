using OrbitalSIP.Services;
using Xunit;

namespace OrbitalSIP.Tests;

/// <summary>
/// The CRM link needs the direction of the call and the moment it started ringing, and
/// SipService has to give both back to "none" when the call is over. The inbound branch
/// (SipService.OnSIPRequest, the block that writes ActiveCallerId from the From header)
/// has no harness in this project; it is covered by reading: it sets Inbound next to it.
/// </summary>
public class SipCallDirectionTests
{
    [Fact]
    public async Task Outbound_call_is_marked_outbound_with_a_ringing_start_and_cleared_after_rollback()
    {
        using var registrar = new FakeSipRegistrar();   // answers 486 to the INVITE: the attempt ends in RollbackToIdle
        var sip = new SipService();
        try
        {
            sip.Start(new SipSettings { Server = "127.0.0.1", Port = registrar.Port.ToString(), Username = "u", Password = "p" });
            SipService.ActiveCallDirectionKind? seenDirection = null;
            DateTime? seenRinging = null;
            sip.CallStateChanged += s =>
            {
                if (s == CallState.Ringing) { seenDirection = sip.ActiveCallDirection; seenRinging = sip.ActiveCallRingingAt; }
            };

            var ok = await sip.CallAsync("100");

            Assert.False(ok);
            Assert.Equal(SipService.ActiveCallDirectionKind.Outbound, seenDirection);
            Assert.NotNull(seenRinging);
            Assert.Equal(CallState.Idle, sip.State);
            Assert.Equal(SipService.ActiveCallDirectionKind.None, sip.ActiveCallDirection);
            Assert.Null(sip.ActiveCallRingingAt);
        }
        finally { sip.Dispose(); }
    }
}
