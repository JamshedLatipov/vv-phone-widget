using OrbitalSIP.Services;
using Xunit;

namespace OrbitalSIP.Tests;

/// <summary>A command is for one call. SipService hands out an id at the claim of Idle and checks it in the lock that picks the SIP leg.</summary>
public class SipCallIdentityTests
{
    private sealed class FakeCapture : SipService.ICaptureControl
    {
        public volatile bool Recording = true;
        public ManualResetEventSlim ResumeEntered = new(false);
        public ManualResetEventSlim ResumeMayFinish = new(true);
        public void Pause() => Recording = false;
        public void Resume() { ResumeEntered.Set(); ResumeMayFinish.Wait(30000); Recording = true; }
    }

    [Fact]
    public async Task A_dial_that_is_refused_up_front_is_reported_false()
    {
        var sip = new SipService();
        try
        {
            var refused = new List<bool>();
            Assert.False(await sip.CallAsync("100", refused.Add));        // not started: no transport
            Assert.Equal(new[] { false }, refused);
        }
        finally { sip.Dispose(); }
    }

    // One real call attempt (the fake PBX answers 486 and SIPSorcery then holds the transaction for ~32 s): it is used
    // for everything about the id, so the file costs one wait, not four.
    [Fact]
    public async Task The_id_lives_from_the_claim_to_the_end_and_a_command_with_a_stale_or_foreign_id_does_nothing()
    {
        using var registrar = new FakeSipRegistrar();
        var sip = new SipService();
        try
        {
            sip.Start(new SipSettings { Server = "127.0.0.1", Port = registrar.Port.ToString(), Username = "u", Password = "p" });
            Assert.Null(sip.ActiveCallId);
            Assert.Null(sip.GetCallSnapshot());
            string? id = null; bool? foreignHangup = null, foreignMute = null; CallState? stateAfterForeign = null;
            var accepted = new List<bool>();
            sip.CallStateChanged += s =>
            {
                if (s != CallState.Ringing) return;
                id = sip.GetCallSnapshot()?.CallId;
                foreignHangup = sip.Hangup("some-other-call");
                foreignMute = sip.SetMuted(true, "some-other-call");
                stateAfterForeign = sip.State;
            };

            await sip.CallAsync("100", accepted.Add);

            Assert.Equal(new[] { true }, accepted);                        // the SIP layer took it
            Assert.False(string.IsNullOrEmpty(id));
            Assert.False(foreignHangup);                                   // another id: the call is not touched
            Assert.False(foreignMute);
            Assert.Equal(CallState.Ringing, stateAfterForeign);
            Assert.Null(sip.ActiveCallId);                                 // gone with the call
            Assert.Null(sip.GetCallSnapshot());
            Assert.False(sip.SetMuted(true, id));                          // the id of the finished call reaches nothing
            Assert.False(sip.SetHold(true, id));
            Assert.False(sip.Hangup(id));
            Assert.False(sip.IsMuted);
        }
        finally { sip.Dispose(); }
    }

    [Fact]
    public async Task Commands_naming_another_call_change_nothing()
    {
        var sip = new SipService();
        try
        {
            Assert.False(sip.Hangup("not-the-call"));
            Assert.False(sip.SetHold(true, "not-the-call"));
            Assert.False(sip.SetMuted(true, "not-the-call"));
            Assert.False(sip.IsMuted);
            Assert.False(await sip.BlindTransferAsync("100", "not-the-call"));
        }
        finally { sip.Dispose(); }
    }

    [Fact]
    public async Task Two_callers_never_leave_the_flag_and_the_microphone_disagreeing()
    {
        // The window un-mutes (the device is slow to resume) while a CRM tab mutes. Before the gate the second saw the
        // device "still paused", skipped the pause, and the first then resumed it: flag muted, microphone live.
        var sip = new SipService();
        var capture = new FakeCapture();
        try
        {
            sip.AttachCaptureForTest(capture);
            sip.SetMuted(true);                                           // muted, device paused
            Assert.False(capture.Recording);

            capture.ResumeMayFinish.Reset();
            var window = Task.Run(() => sip.SetMuted(false));
            Assert.True(capture.ResumeEntered.Wait(5000));                // the window is inside the slow Resume
            var crm = Task.Run(() => sip.SetMuted(true));
            Assert.NotEqual(crm, await Task.WhenAny(crm, Task.Delay(300)));                                  // the CRM waits for its turn
            capture.ResumeMayFinish.Set();
            await Task.WhenAll(window, crm).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(sip.IsMuted);
            Assert.False(capture.Recording);                              // flag and device agree: muted
        }
        finally { sip.Dispose(); }
    }

    [Fact]
    public void A_device_that_fails_leaves_the_flag_where_the_device_is_and_still_tells_everybody()
    {
        var sip = new SipService();
        var raised = 0;
        sip.MuteChanged += () => raised++;
        try
        {
            sip.AttachCaptureForTest(new ThrowingCapture());
            Assert.True(sip.SetMuted(true));
            Assert.False(sip.IsMuted);                                    // the device did not pause: not muted
            Assert.Equal(1, raised);                                      // views repaint from the real state
        }
        finally { sip.Dispose(); }
    }

    [Fact]
    public async Task A_microphone_driver_that_never_returns_does_not_keep_the_call_from_ending()
    {
        var sip = new SipService();
        var capture = new FakeCapture();
        try
        {
            sip.AttachCaptureForTest(capture);
            sip.SetMuted(true);
            capture.ResumeMayFinish.Reset();                              // Resume now hangs
            var stuck = Task.Run(() => sip.SetMuted(false));
            Assert.True(capture.ResumeEntered.Wait(5000));

            var cleanup = Task.Run(sip.CleanupMedia);                     // what OnCallEnded does on the way to Idle
            await cleanup.WaitAsync(TimeSpan.FromSeconds(5));             // not forever: bounded wait, then on without the gate

            Assert.False(sip.IsMuted);
            capture.ResumeMayFinish.Set();
            await stuck.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { capture.ResumeMayFinish.Set(); sip.Dispose(); }
    }

    private sealed class ThrowingCapture : SipService.ICaptureControl
    {
        public void Pause() => throw new InvalidOperationException("device");
        public void Resume() => throw new InvalidOperationException("device");
    }
}
