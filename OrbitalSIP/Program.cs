using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using OrbitalSIP.Services;
using Sentry;

namespace OrbitalSIP
{
    internal static class Program
    {
        /// <summary>Phone number passed on the command line at launch (tel: link), if any.</summary>
        public static string? InitialDialNumber { get; private set; }

        /// <summary>Raised when a tel: link is opened while the app is already running.</summary>
        public static event Action<string>? DialRequested;

        /// <summary>Raised when a second launch asks only to bring the window forward (<c>--open</c>, the proffi-phone: scheme).</summary>
        public static event Action? OpenRequested;

        [STAThread]
        public static void Main(string[] args)
        {
            // --open / proffi-phone: only brings the window forward: no number is taken from the arguments at all.
            var plan = TelPipe.PlanStartup(args, ExtractTelNumber);
            var number = plan.Number;

            using var mutex = new Mutex(true, "OrbitalSIP_SingleInstance", out bool createdNew);
            if (!createdNew)
            {
                // Another instance is already running — forward the number (or OPEN) to it and exit.
                if (plan.OpenOnly) SendLineToRunningInstance("OPEN");
                else if (!string.IsNullOrEmpty(number)) SendLineToRunningInstance(number!);
                return;
            }

            InitialDialNumber = number;
            StartPipeServer();

            using var _ = SentrySdk.Init(o =>
            {
                o.Dsn = "https://27b96d6e386862f38f9b01254edcfba8@o132137.ingest.us.sentry.io/4511144864514048";
                o.AutoSessionTracking = true;
                o.IsGlobalModeEnabled = true;
                // Capture unhandled exceptions automatically — no need to hook AppDomain manually.
                o.CaptureFailedRequests = false;

                o.Debug = false;
                o.TracesSampleRate = 0;
            });

            // Catch any unhandled exception on background threads / async voids —
            // report to Sentry AND write to the local crash log.
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                LogFatalException("UnhandledException", e.ExceptionObject as Exception);

            // Catch unobserved task exceptions (fire-and-forget Tasks that threw).
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                e.SetObserved(); // prevent process termination regardless

                // SocketException with OperationAborted (995) is expected during shutdown —
                // SIPSorcery's internal receive loops get cancelled when the transport is disposed.
                // Skip logging to avoid noisy crash reports.
                var inner = e.Exception.InnerException ?? e.Exception;
                if (inner is System.Net.Sockets.SocketException se &&
                    se.SocketErrorCode == System.Net.Sockets.SocketError.OperationAborted)
                    return;

                LogFatalException("UnobservedTaskException", e.Exception);
            };

            BuildAvaloniaApp()
                .StartWithClassicDesktopLifetime(args);
        }

        private static void LogFatalException(string source, Exception? ex)
        {
            if (ex != null)
                SentrySdk.CaptureException(ex);

            // Through CrashLog, not a bare append: the file it used to write was undated, so
            // the retention window could not see it and nothing ever swept it. See CrashLog.
            Services.Logging.CrashLog.Write(source, ex);
        }

        public static AppBuilder BuildAvaloniaApp()
            => AppBuilder.Configure<App>()
                .UsePlatformDetect()
                .LogToTrace();

        // ── tel: / callto: / sip: protocol handling ───────────────────────────

        /// <summary>Extracts a dialable phone number from a tel:/callto:/sip: URI argument.</summary>
        private static string? ExtractTelNumber(string[] args)
        {
            foreach (var a in args)
            {
                if (string.IsNullOrWhiteSpace(a)) continue;
                var s = a.Trim();
                foreach (var scheme in new[] { "tel:", "callto:", "sip:" })
                {
                    if (s.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
                        return NormalizeNumber(s.Substring(scheme.Length));
                }
            }
            return null;
        }

        /// <summary>Keeps only dial-relevant characters from a raw URI body.</summary>
        private static string NormalizeNumber(string raw) => TelPipe.NormalizeNumber(raw);

        /// <summary>Background pipe server: receives numbers and OPEN from secondary launches of the same user.</summary>
        private static void StartPipeServer()
        {
            var name = TelPipe.CurrentName();
            var t = new Thread(() =>
            {
                while (true)
                {
                    try
                    {
                        using var server = TelPipe.TryCreateServer(name);
                        if (server is null)
                        {
                            // Not an endless retry with a fatal report every 500 ms: log once and leave the thread.
                            Services.AppLogger.Log("TelPipe", "could not create the pipe server; secondary launches will not reach this instance");
                            return;
                        }
                        server.WaitForConnection();
                        using var reader = new StreamReader(server, Encoding.UTF8);
                        var line = reader.ReadLine();

                        // Normalised the same way the command-line path is. Whatever arrives here goes on to
                        // StartOutgoingCall, and SipService treats a destination containing '@' as a complete
                        // SIP URI — so an un-normalised line was an INVITE to an arbitrary host.
                        switch (TelPipe.ParseLine(line, NormalizeNumber))
                        {
                            case Dial d: DialRequested?.Invoke(d.Number); break;
                            case OpenWindow: OpenRequested?.Invoke(); break;
                        }
                    }
                    catch (Exception ex)
                    {
                        LogFatalException("PipeServer", ex);
                        Thread.Sleep(500);
                    }
                }
            })
            { IsBackground = true, Name = "OrbitalSIP-TelPipe" };
            t.Start();
        }

        /// <summary>Sends a line (a dialled number or OPEN) to the already-running instance of this user.</summary>
        private static void SendLineToRunningInstance(string line)
        {
            try
            {
                using var client = TelPipe.CreateClient(TelPipe.CurrentName());
                client.Connect(2000);
                using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };
                writer.WriteLine(line);
            }
            catch { /* running instance not ready — nothing we can do */ }
        }
    }
}
