using OrbitalSIP.Services;
using Xunit;

namespace OrbitalSIP.Tests;

/// <summary>SipService is the single source of truth for the microphone: windows and CRM tabs learn about changes from MuteChanged.</summary>
public class SipMuteEventTests
{
    [Fact]
    public void Event_is_raised_only_when_the_value_changes()
    {
        var sip = new SipService();
        try
        {
            var count = 0;
            sip.MuteChanged += () => count++;

            sip.SetMuted(true);
            sip.SetMuted(true);
            Assert.Equal(1, count);

            sip.SetMuted(false);
            Assert.Equal(2, count);
            Assert.False(sip.IsMuted);
        }
        finally { sip.Dispose(); }
    }

    [Fact]
    public async Task Mute_reset_at_the_end_of_a_call_raises_the_event()
    {
        using var registrar = new FakeSipRegistrar();
        var sip = new SipService();
        try
        {
            sip.Start(new SipSettings { Server = "127.0.0.1", Port = registrar.Port.ToString(), Username = "u", Password = "p" });
            sip.SetMuted(true);
            var count = 0;
            sip.MuteChanged += () => count++;

            await sip.CallAsync("100");   // refused with 486 -> RollbackToIdle -> CleanupMedia resets the per-call toggles

            Assert.False(sip.IsMuted);
            Assert.Equal(1, count);
        }
        finally { sip.Dispose(); }
    }
}
