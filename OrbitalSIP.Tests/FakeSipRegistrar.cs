using System.Net;
using SIPSorcery.SIP;
using SIPSorcery.SIP.App;

namespace OrbitalSIP.Tests;

    /// <summary>A loopback "registrar" that answers 200 OK to every REGISTER and records the Expires of each one.</summary>
    public sealed class FakeSipRegistrar : IDisposable
    {
        public readonly SIPTransport Transport = new();
        public readonly List<int> Expires = new();
        public int Port { get; }

        public FakeSipRegistrar()
        {
            Transport.AddSIPChannel(new SIPUDPChannel(new IPEndPoint(IPAddress.Loopback, 0)));
            Port = Transport.GetSIPChannels().First().Port;
            Transport.SIPTransportRequestReceived += async (local, remote, req) =>
            {
                if (req.Method == SIPMethodsEnum.INVITE)
                {
                    await Transport.SendResponseAsync(SIPResponse.GetResponse(req, SIPResponseStatusCodesEnum.BusyHere, null));
                    return;
                }
                if (req.Method != SIPMethodsEnum.REGISTER) return;
                var contactExpires = req.Header.Contact?.FirstOrDefault()?.Expires ?? -1;
                var expires = (int)(req.Header.Expires >= 0 ? req.Header.Expires : contactExpires);
                lock (Expires) Expires.Add(expires);
                var ok = SIPResponse.GetResponse(req, SIPResponseStatusCodesEnum.Ok, null);
                ok.Header.Expires = expires;
                if (req.Header.Contact?.Count > 0) ok.Header.Contact = req.Header.Contact;
                await Transport.SendResponseAsync(ok);
            };
        }

        public int[] Snapshot() { lock (Expires) return Expires.ToArray(); }
        public void Dispose() { Transport.Shutdown(); Transport.Dispose(); }
    }
