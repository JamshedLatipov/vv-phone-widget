using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Markup.Xaml;
using Avalonia.Controls.ApplicationLifetimes;
using OrbitalSIP.Services;
using OrbitalSIP.Services.PhoneLink;

namespace OrbitalSIP
{
    public class App : Application
    {
        /// <summary>Application-wide SIP stack singleton.</summary>
        public static readonly SipService   SipService   = new SipService();
        /// <summary>Application-wide sound player singleton.</summary>
        public static readonly SoundService SoundService = new SoundService();
        public static readonly StatusService StatusService = new StatusService();
        public static readonly ScriptService ScriptService = new ScriptService();
        public static readonly LoggedCallService LoggedCallService = new LoggedCallService();
        public static readonly LeadService LeadService = new LeadService();
        public static readonly TaskService TaskService = new TaskService();
        public static readonly CallInfoService CallInfoService = new CallInfoService();
        public static readonly FlowsService FlowsService = new FlowsService();
        public static readonly SmsService SmsService = new SmsService();
        public static readonly GlobalHotkeyService GlobalHotkeys = new GlobalHotkeyService();
        /// <summary>Keeps the two survey entry points — the active-call button and the
        /// campaign auto-open — from stacking two windows over the same call.</summary>
        public static readonly Models.SingleWindowGuard SurveySessions = new Models.SingleWindowGuard();
        /// <summary>One task window at a time; the button no longer blocks itself by
        /// being modal.</summary>
        public static readonly Models.SingleWindowGuard TaskWindows = new Models.SingleWindowGuard();
        /// <summary>One script list at a time — it opens from the active call and from
        /// the call history, and neither knows about the other.</summary>
        public static readonly Models.SingleWindowGuard ScriptWindows = new Models.SingleWindowGuard();
        /// <summary>One transfer picker at a time. It used to be an inline panel with
        /// no such question to ask; now that it is a window, it needs the same guard
        /// as the other three.</summary>
        public static readonly Models.SingleWindowGuard TransferWindows = new Models.SingleWindowGuard();
        public static readonly UpdateService        Updater       = new UpdateService();
        /// <summary>The one poll behind the bottom-nav badge counts — and behind the
        /// dialer's stats panel, which used to fetch the same URL on a timer of its own.</summary>
        public static readonly NavBadgeService      NavBadges     = new NavBadgeService();

        /// <summary>The link to CRM browser tabs (PhoneLink). Null until the first sign-in.</summary>
        public static PhoneLinkService? PhoneLink { get; private set; }
        /// <summary>Set by MainWindow: what the link may do on the UI thread (dial, transfer).</summary>
        public static PhoneLinkUi? PhoneLinkUi { get; set; }
        private static readonly object PhoneLinkGate = new();

        /// <summary>Builds the link on first use (the token and URL are read lazily on every request) and starts it.</summary>
        public static void StartPhoneLink()
        {
            PhoneLinkService link;
            lock (PhoneLinkGate)
            {
                PhoneLink ??= new PhoneLinkService(
                    new PhoneLinkRegistrar(BackendHttp.CreateClient(TimeSpan.FromSeconds(5)),
                        () => SipService.CurrentSettings.AccessToken, () => SipService.CurrentSettings.BackendUrl),
                    new SipPhoneLinkHost(SipService,
                        (callId, request, ct) => PhoneLinkUi is { } ui ? ui.Transfer(callId, request, ct) : Task.FromResult<bool?>(false),
                        (number, ct) => PhoneLinkUi is { } ui ? ui.DialOnUi(number, ct) : Task.FromResult(false),
                        () => !string.IsNullOrEmpty(SipService.CurrentSettings.Username) && !string.IsNullOrEmpty(SipService.CurrentSettings.Password)),
                    UpdateService.CurrentVersion.ToString(3),
                    number => ScriptService.GetChannelUniqueIdAsync(number, notifyErrors: false),
                    budget => SipService.UnregisterAsync(budget),
                    () => SipService.CurrentSettings.LinkEnabled,
                    () => PhoneLinkRules.ParsePortRange(SipService.CurrentSettings.LinkPortRange),
                    PhoneLinkTimings.Default);
                link = PhoneLink;
            }
            link.Start();
        }

        /// <summary>Stops the link on exit. Not on the UI thread: await continuations would return to a blocked context and the budget would run out doing nothing.</summary>
        public static void StopPhoneLinkOnExit()
        {
            var link = PhoneLink;
            if (link is null) return;
            // One stop for the whole exit, however many paths (button, tray, ProcessExit) reach here: they all wait for the same task.
            Task stop;
            lock (PhoneLinkGate) stop = _exitStop ??= Task.Run(() => link.StopAsync(PhoneLinkConstants.CloseLoggedOut));
            try { stop.Wait(ExitBudget); }
            catch (Exception ex) { AppLogger.Log("PhoneLink", $"stop on exit failed ({ex.GetType().Name})"); }
        }

        private static Task? _exitStop;
        /// <summary>The service's own stop deadline plus a little: a stop that overran has already aborted its sockets.</summary>
        private static readonly TimeSpan ExitBudget = PhoneLinkTimings.Default.StopBudget + TimeSpan.FromMilliseconds(200);

        public override void Initialize()
        {
            AvaloniaXamlLoader.Load(this);
        }

        public override void OnFrameworkInitializationCompleted()
        {
            var startupSettings = SipSettings.Load();
            var initI18n = Services.I18nService.Instance;
            initI18n.LoadLanguage(startupSettings.Language);
            BackendHttp.WarnIfInsecure(startupSettings.BackendUrl);

            BackendAuth.SessionReady += () => StartPhoneLink();
            // Session ended: the CRM link goes (tabs, listener), the SIP registration does NOT (it is withdrawn only on exit or
            // an explicit sign-out, exactly as before the link existed). The task is observed: it cannot take the app down mid-call.
            BackendAuth.SessionExpired += () => _ = Task.Run(async () =>
            {
                try { if (PhoneLink is { } l) await l.StopAsync(PhoneLinkConstants.CloseLoggedOut, PhoneLinkStopMode.SessionEnded).ConfigureAwait(false); }
                catch (Exception ex) { AppLogger.Log("PhoneLink", $"stop on session end failed ({ex.GetType().Name})"); }
            });
            SipService.CallStateChanged += _ => PhoneLink?.NotifyChanged();
            SipService.RegistrationStatusChanged += _ => PhoneLink?.NotifyChanged();
            SipService.MuteChanged += () => PhoneLink?.NotifyChanged();
            AppDomain.CurrentDomain.ProcessExit += (_, __) => StopPhoneLinkOnExit();

            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                // Forward call-state changes to the sound service.
                SipService.CallStateChanged += SoundService.OnStateChanged;

                // The lead panel's per-call cache has to survive a collapse/expand but not
                // the call itself — see ActiveCallView.ForgetCachedCall.
                SipService.CallStateChanged += state =>
                {
                    if (state == CallState.Idle) Views.ActiveCallView.ForgetCachedCall();
                };
                BackendAuth.SessionExpired += Views.ActiveCallView.ForgetCachedCall;

                desktop.MainWindow = new MainWindow();
                App.GlobalHotkeys.ApplySettings(startupSettings);
                App.GlobalHotkeys.Start(startupSettings);

                // Silent one-shot update check — shows a dot on the Settings button if
                // a newer release is available. Fire-and-forget; errors are swallowed inside.
                _ = Task.Run(() => App.Updater.SilentCheckAsync());

                // Audio self-test: verify mic + speakers can actually open in the SIP
                // format. Warns via the banner if the microphone/speakers are missing or
                // can't be opened (the waveInOpen failure that caused one-way audio).
                AudioDeviceCheck.RunInBackground();

                desktop.Exit += (_, __) =>
                {
                    // Also stopped by MainWindow.ShutdownApp, but that is the in-app exit
                    // button only: the tray menu's Exit calls desktop.Shutdown() directly,
                    // and this handler is the one path both of them go through.
                    // ONE deadline for the whole exit (link, disposals, log): past it the process goes anyway.
                    var exitStarted = Environment.TickCount64;
                    TimeSpan Left() => TimeSpan.FromMilliseconds(Math.Max(0, 3000 - (Environment.TickCount64 - exitStarted)));
                    StopPhoneLinkOnExit();
                    static void Safe(Action a) { try { a(); } catch (Exception ex) { AppLogger.Log("Exit", $"dispose failed ({ex.GetType().Name})"); } }
                    Safe(App.NavBadges.Dispose);
                    Safe(App.Updater.Dispose);
                    Safe(App.GlobalHotkeys.Stop);                 // the keyboard hook is removed on the thread that installed it
                    var rest = Task.Run(() =>
                    {
                        Safe(SoundService.Dispose);
                        Safe(SipService.Dispose);
                        Safe(ScriptService.Dispose);
                        Safe(LeadService.Dispose);
                        Safe(TaskService.Dispose);
                        Safe(CallInfoService.Dispose);
                        Safe(FlowsService.Dispose);
                        Safe(SmsService.Dispose);
                    });
                    if (!rest.Wait(Left())) AppLogger.Log("Exit", "disposals did not finish within the exit deadline");
                    AppLogger.Shutdown(TimeSpan.FromMilliseconds(Math.Max(200, Left().TotalMilliseconds)));   // last, so everything above still gets logged
                };
            }

            base.OnFrameworkInitializationCompleted();
        }

        // These three go through MainWindow's own HideToTray/ShowFromTray rather than
        // the bare Window.Hide()/Show() the tray used before: the task, survey, scripts
        // and SMS windows are owned by MainWindow, and hiding or showing it bare would
        // leave them stranded — see HideToTray and ShowFromTray for why.

        private void TrayIcon_Clicked(object? sender, EventArgs e)
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && desktop.MainWindow is MainWindow mainWindow)
            {
                if (mainWindow.IsVisible)
                    mainWindow.HideToTray();
                else
                    mainWindow.ShowFromTray();
            }
        }

        private void MenuShow_Click(object? sender, EventArgs e)
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && desktop.MainWindow is MainWindow mainWindow)
            {
                mainWindow.ShowFromTray();
            }
        }

        private void MenuHide_Click(object? sender, EventArgs e)
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && desktop.MainWindow is MainWindow mainWindow)
            {
                mainWindow.HideToTray();
            }
        }

        private void MenuExit_Click(object? sender, EventArgs e)
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                desktop.Shutdown();
            }
        }
    }
}
