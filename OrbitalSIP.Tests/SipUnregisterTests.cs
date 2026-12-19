using System.Net;
using OrbitalSIP.Services;
using SIPSorcery.SIP;
using SIPSorcery.SIP.App;
using Xunit;

namespace OrbitalSIP.Tests;

public class SipUnregisterTests
{
    private static SIPTransport NewClientTransport()
    {
        var t = new SIPTransport();
        t.AddSIPChannel(new SIPUDPChannel(new IPEndPoint(IPAddress.Loopback, 0)));
        return t;
    }

    private static async Task<bool> WaitAsync(Func<bool> cond, int ms)
    {
        var end = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < end) { if (cond()) return true; await Task.Delay(20); }
        return cond();
    }

    [Fact]
    public async Task Stop_of_the_registration_agent_reports_what_the_library_really_sends()
    {
        using var registrar = new FakeSipRegistrar();
        var client = NewClientTransport();
        try
        {
            var reg = new SIPRegistrationUserAgent(client, "u", "p", $"127.0.0.1:{registrar.Port}", 120);
            reg.Start();
            Assert.True(await WaitAsync(() => registrar.Snapshot().Length >= 1, 3000), "no first REGISTER");
            reg.Stop();
            await Task.Delay(2000);
            Assert.Contains(0, registrar.Snapshot());
        }
        finally { client.Shutdown(); client.Dispose(); }
    }

    [Fact]
    public async Task SipService_UnregisterAsync_withdraws_the_registration_on_the_pbx()
    {
        using var registrar = new FakeSipRegistrar();
        var sip = new SipService();
        try
        {
            sip.Start(new SipSettings { Server = "127.0.0.1", Port = registrar.Port.ToString(), Username = "u", Password = "p" });
            Assert.True(await WaitAsync(() => sip.RegistrationStatus == RegistrationState.Registered, 4000), "never registered");

            await sip.UnregisterAsync(TimeSpan.FromSeconds(2));

            Assert.True(await WaitAsync(() => registrar.Snapshot().Contains(0), 2000), "no REGISTER with Expires 0 reached the PBX");
            Assert.Equal(RegistrationState.Unregistered, sip.RegistrationStatus);
        }
        finally { sip.Dispose(); }
    }
}
