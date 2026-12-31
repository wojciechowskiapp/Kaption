using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Globalization;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Common;
using GI_Subtitles.Core.Logging;
using GI_Subtitles.Services.Data;
using GI_Subtitles.Services.Security;
using GI_Subtitles.Services.Observability;
using GI_Subtitles.Services.Startup;
using static GI_Subtitles.Core.Config.Config;
using Velopack;

namespace GI_Subtitles
{
    public partial class App : Application
    {
        // Velopack must handle installer hooks before WPF creates any UI.
        // Logging starts only after the hooks return. Let the installer handle hook failures.
        [STAThread]
        public static void Main(string[] args)
        {
            if (args is [Services.Capture.MagnifierWorker.Argument])
            {
                Services.Capture.MagnifierWorker.Run();
                return;
            }

            // Refuse an invalid E2E folder before anything opens the real profile.
            if (E2EMode.Refusal != null)
            {
                Console.Error.WriteLine(E2EMode.Refusal);
                Environment.Exit(E2ERefusedExitCode);
            }
            // StartupUpdate handles staged installs so the retry limit
            // and “Remind me later” still apply.
            var velopack = VelopackApp.Build()
                .SetAutoApplyOnStartup(false)
                .OnBeforeUninstallFastCallback(_ => GI_Subtitles.Services.Startup.WindowsStartup.RemoveForUninstall());
            // Keep E2E writes inside the test folder, including Velopack's shared log.
            if (GI_Subtitles.Services.Update.VelopackStartup.LocatorFor(E2EMode.IsActive) is { } locator)
                velopack.SetLocator(locator);

            App app;
            try
            {
                velopack.Run();
                Logger.ConfigureFromFile();
                app = new App();
                app.InitializeComponent();
            }
            // Installer hooks must return errors to the installer without waiting for a dialog.
            catch (Exception ex) when (!(args.Length > 0 && args[0].StartsWith("--veloapp-", StringComparison.OrdinalIgnoreCase)))
            {
                // A damaged library can prevent WPF and its resource dictionaries from loading.
                Console.Error.WriteLine(ex);
                bool polish = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "pl";
                // Reinstalling cannot clear a Windows policy block.
                if (AppControlBlock.Find(ex) is { } block)
                {
                    try
                    {
                        if (!CrashReportingService.IsInitialized) CrashReportingService.Initialize();
                        CrashReportingService.ReportException(ex, block.Context, endsApp: true);
                        CrashReportingService.Shutdown();
                    }
                    catch { /* a blocked component can also prevent reporting */ }
                    ShowPlainBlockNotice(block);
                    Environment.Exit(FileBlockedExitCode);
                    return;
                }
                string body = polish
                    ? "Jeden z plików Kaption jest uszkodzony. Zainstaluj Kaption ponownie z kaption.one, ustawienia zostaną."
                    : "One of Kaption's files is damaged. Install Kaption again from kaption.one, your settings stay.";
                PlainMessageBox(IntPtr.Zero, body,
                    polish ? "Nie udało się uruchomić Kaption" : "Kaption couldn't start", 0x10 /* MB_ICONERROR */);
                Environment.Exit(StartFailedExitCode);
                return;
            }
            app.Run();
        }

        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int PlainMessageBox(IntPtr owner, string text, string caption, uint type);

        // Hold the instance guard for the process lifetime. E2E runs can opt out.
        private static GI_Subtitles.Services.Startup.SingleInstance _oneCopy;
        private bool _handedOver;

        // Exit codes 1–4 are reserved for startup checks and sign-in.
        internal const int E2ERefusedExitCode = 5;

        internal const int FileBlockedExitCode = 7;

        internal const int StartFailedExitCode = 6;

        public static LicenseService LicenseService { get; private set; }

        public enum InitialStartupStatus
        {
            Idle,
            DownloadingTranslations,
            // Ready also covers skipped and failed downloads so the dashboard never waits indefinitely.
            Ready,
        }

        // The UI and the sync worker both publish status changes.
        private static volatile int _startupStatus = (int)InitialStartupStatus.Idle;

        public static InitialStartupStatus StartupStatus => (InitialStartupStatus)_startupStatus;

        // Raised on the UI thread.
        public static event EventHandler StartupStatusChanged;

        // Publish the task before DownloadingTranslations so MainWindow
        // can await it without starting a second sync.
        public static Task InitialSyncTask { get; private set; }

        // The subtitle watch retries soon if startup could not reach every source.
        public static bool InitialSyncComplete { get; private set; } = true;

        private static int _translationUpdateRequiresRestart;
        private static string _translationUpdateSummary = string.Empty;

        // Offer a restart only when the update replaced data that was already loaded.
        public static bool TranslationUpdateRequiresRestart =>
            Volatile.Read(ref _translationUpdateRequiresRestart) != 0;

        public static string TranslationUpdateSummary =>
            Volatile.Read(ref _translationUpdateSummary) ?? string.Empty;

        // A newer sync may have published another restart request while the prompt was open.
        public static void ClearTranslationUpdateRestart(string handledSummary)
        {
            if (!string.Equals(Volatile.Read(ref _translationUpdateSummary), handledSummary, StringComparison.Ordinal)) return;
            Interlocked.Exchange(ref _translationUpdateRequiresRestart, 0);
            Volatile.Write(ref _translationUpdateSummary, string.Empty);
        }

        private static string CrashLogPath => GameDataPaths.CrashLogFile;

        // Write directly in case log4net has failed. Only ReportUnhandledException filters duplicates.
        private const long CrashLogMaxBytes = 10L * 1024 * 1024;

        private static void WriteCrashLogDirect(string kind, string details)
        {
            WriteCrashLogDirectWithPrefix(kind, details, suppressionPrefix: null);
        }

        private static void WriteCrashLogDirectWithPrefix(string kind, string details, string suppressionPrefix)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(CrashLogPath) ?? ".");

                // Keep repeated crashes from filling the disk.
                try
                {
                    var info = new FileInfo(CrashLogPath);
                    if (info.Exists && info.Length > CrashLogMaxBytes)
                    {
                        File.WriteAllText(CrashLogPath,
                            $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] LOG_RESET: previous file exceeded {CrashLogMaxBytes / (1024 * 1024)} MB, truncated.\n");
                    }
                }
                catch { }

                if (!string.IsNullOrEmpty(suppressionPrefix))
                {
                    File.AppendAllText(CrashLogPath,
                        $"\n[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] DEDUPE: {suppressionPrefix}\n");
                }
                File.AppendAllText(CrashLogPath,
                    $"\n[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {kind}: {details}\n");
            }
            catch { /* Crash logging must never throw. */ }
        }

        // A WPF layout fault can recur on every Measure pass.
        // Suppress repeats across all three sinks together.
        private static void ReportUnhandledException(
            string crashKind, string logPrefix, Exception ex, string sentryContextTag)
        {
            string details = ex?.ToString() ?? "(null)";
            string fingerprint = CrashSpamGuard.Fingerprint(crashKind, details);
            if (!CrashSpamGuard.ShouldWrite(fingerprint, out string suppressionPrefix))
                return;

            try
            {
                if (suppressionPrefix != null)
                    Logger.Log.Warn($"DEDUPE: {suppressionPrefix}");
                // ReportException sends the exception separately. Keep this line local.
                SentryAppender.LogWithoutForwarding(() => Logger.Log.Error($"{logPrefix}: {details}"));
            }
            catch { /* logger may be torn down */ }

            WriteCrashLogDirectWithPrefix(crashKind, details, suppressionPrefix);

            try { CrashReportingService.ReportException(ex, contextTag: sentryContextTag); }
            catch { /* Sentry ingest failures shouldn't propagate */ }

            FlushLog4Net();
        }

        // One lock protects the fingerprints and their pending repeat counts.
        internal static class CrashSpamGuard
        {
            private const int SlotCount = 8;
            private static readonly TimeSpan Window = TimeSpan.FromSeconds(60);
            private static readonly object _lock = new object();
            private static readonly Slot[] _slots = new Slot[SlotCount];

            private struct Slot
            {
                public string Fingerprint;
                public DateTime LastSeenUtc;
                public int SuppressedCount;
            }

            public static string Fingerprint(string kind, string details)
            {
                if (string.IsNullOrEmpty(details))
                    return kind ?? "(null)";

                int atIdx = details.IndexOf("\n   at ", StringComparison.Ordinal);
                string slice;
                if (atIdx >= 0)
                {
                    int eol = details.IndexOf('\n', atIdx + 1);
                    slice = eol > atIdx
                        ? details.Substring(atIdx, eol - atIdx)
                        : details.Substring(atIdx);
                }
                else
                {
                    int len = Math.Min(details.Length, 200);
                    slice = details.Substring(0, len);
                }
                return (kind ?? "(null)") + "::" + slice;
            }

            public static bool ShouldWrite(string fingerprint, out string suppressionPrefix)
            {
                suppressionPrefix = null;
                if (string.IsNullOrEmpty(fingerprint))
                    return true;

                DateTime now = DateTime.UtcNow;
                lock (_lock)
                {
                    int oldestIdx = 0;
                    DateTime oldestTime = DateTime.MaxValue;

                    for (int i = 0; i < SlotCount; i++)
                    {
                        if (_slots[i].Fingerprint == fingerprint)
                        {
                            if ((now - _slots[i].LastSeenUtc) < Window)
                            {
                                _slots[i].SuppressedCount++;
                                _slots[i].LastSeenUtc = now;
                                return false;
                            }
                            if (_slots[i].SuppressedCount > 0)
                            {
                                suppressionPrefix =
                                    $"previous entry repeated {_slots[i].SuppressedCount} more time(s) within the {Window.TotalSeconds:N0}s window";
                            }
                            _slots[i].LastSeenUtc = now;
                            _slots[i].SuppressedCount = 0;
                            return true;
                        }

                        if (_slots[i].LastSeenUtc < oldestTime)
                        {
                            oldestTime = _slots[i].LastSeenUtc;
                            oldestIdx = i;
                        }
                    }

                    // Report suppressed repeats before evicting their slot.
                    if (_slots[oldestIdx].SuppressedCount > 0
                        && _slots[oldestIdx].Fingerprint != null)
                    {
                        suppressionPrefix =
                            $"evicted entry [{Truncate(_slots[oldestIdx].Fingerprint, 80)}] had {_slots[oldestIdx].SuppressedCount} pending suppression(s)";
                    }
                    _slots[oldestIdx].Fingerprint = fingerprint;
                    _slots[oldestIdx].LastSeenUtc = now;
                    _slots[oldestIdx].SuppressedCount = 0;
                    return true;
                }
            }

            private static string Truncate(string s, int max) =>
                string.IsNullOrEmpty(s) || s.Length <= max ? s : s.Substring(0, max) + "…";
        }

        private static void FlushLog4Net()
        {
            try
            {
                foreach (var appender in log4net.LogManager.GetRepository().GetAppenders())
                {
                    if (appender is log4net.Appender.BufferingAppenderSkeleton buf)
                        buf.Flush();
                }
            }
            catch { /* swallow — logger state may be torn down already */ }
        }

        // Log here because log4net shuts down before our ProcessExit handler.
        protected override void OnExit(ExitEventArgs e)
        {
            StopAnsweringOtherStarts();
            // Only the running instance owns app.log.
            if (!_handedOver)
            {
                Config.FlushPending();
                Services.Community.SuggestionSubmitter.SaveAtExit();
                try { Logger.Log.Info($"=== Application exit: code={e.ApplicationExitCode} ==="); } catch { }
            }
            base.OnExit(e);
        }

        // Letting the dispatcher handle a startup error can leave the process
        // running without a window or tray icon.
        protected override void OnStartup(StartupEventArgs e)
        {
            // Closing a startup dialog can briefly leave WPF with no windows and trigger shutdown.
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _drawing = new GI_Subtitles.Services.Startup.DrawingRecovery(e.Args, StartAgainBecauseDrawingStopped,
                SayDrawingStopped, tray: () => !AppWindowInUse());
            try { RunStart(e); }
            catch (Exception ex) { if (!_drawing.Handle(ex)) EndBrokenStart(ex); }
        }

        private void RunStart(StartupEventArgs e)
        {
            if (!ClaimOneCopy(e.Args)) return;

            // The region picker's log lives with every other file of the app (the E2E suite's folder in its test mode).
            global::Screenshot.SelectionLog.Write = message => Logger.Log.Info("Marking an area: " + message);

            // No Chinese OCR model ships. Reset CHS so the UI shows
            // the English fallback actually in use.
            try
            {
                if (string.Equals(Config.Get("Input", "EN"), "CHS", StringComparison.OrdinalIgnoreCase))
                {
                    Config.Set("Input", "EN");
                }
            }
            catch { }

            // The process ID distinguishes launches that share a log.
            int pid = System.Diagnostics.Process.GetCurrentProcess().Id;
            Logger.Log.Info($"=== Process start: PID={pid}, version={System.Reflection.Assembly.GetExecutingAssembly().GetName().Version} ===");
            // Local CPU details help distinguish expected startup delays without AVX2 from faults.
            try { Logger.Log.Info(GI_Subtitles.Services.Diagnostics.CpuBaseline.DescribeCurrent()); }
            catch (Exception ex) { Logger.Log.Warn($"CPU line skipped: {ex.Message}"); }
            // Collect hardware details off the UI thread.
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    Logger.Log.Info(GI_Subtitles.Services.Diagnostics.PcSnapshot.CaptureCurrent().Describe());
                    GI_Subtitles.Services.Diagnostics.PcCheck.Default.Refresh();
                }
                catch (Exception ex) { Logger.Log.Warn($"PC line skipped: {ex.Message}"); }
            });
            StartedInTray = GI_Subtitles.Services.Startup.StartupArguments.IsTrayStart(e.Args);
            GameSwitchedTo = GI_Subtitles.Services.Startup.StartupArguments.GameSwitchedTo(e.Args);
            bool afterDrawingStopped = GI_Subtitles.Services.Startup.StartupArguments.IsAfterDrawingStopped(e.Args);
            if (afterDrawingStopped) Logger.Log.Info("Started again because Windows had stopped drawing the last copy's windows.");
            else if (GameSwitchedTo != null) Logger.Log.Info($"Started again for the game the player opened: {GameSwitchedTo}.");
            else if (StartedInTray) Logger.Log.Info("Started with Windows (--tray): the app window stays closed.");
            GI_Subtitles.Core.Runtime.RamDiag.LogCheckpoint("process start");
            GI_Subtitles.Core.Runtime.RamDiag.StartPeriodicLog();

            // Always log the developer bypass so a build that skips
            // the running-game check is identifiable.
            try
            {
                if (Config.Get("DevSkipGameGate", false))
                {
                    Logger.Log.Warn("DevSkipGameGate=true — game-running OCR gate is disabled. This is a developer/testing flag; disable it for end-user installs.");
                }
            }
            catch { }

            // Initialize before registering handlers.
            // The service checks consent and the DSN before sending.
            CrashReportingService.Initialize();

            // Sentry buffers events in memory and needs a final flush before exit.
            AppDomain.CurrentDomain.ProcessExit += (s, a) =>
            {
                Config.FlushPending();
                Logger.Log.Info($"=== Process exit (normal): PID={pid} ===");
                try { CrashReportingService.Shutdown(); } catch { }
                FlushLog4Net();
            };

            AppDomain.CurrentDomain.UnhandledException += (s, args) =>
            {
                var ex = args.ExceptionObject as Exception;
                // A terminating thread may no longer have a dispatcher to open a window.
                if (args.IsTerminating && _blockNotice.TryHandle(ex, block =>
                {
                    WriteCrashLogDirect("FATAL", $"Windows file refusal ({block.Context}, 0x{block.Code:X8})");
                    ShowPlainBlockNotice(block);
                }, requireLibraryLoad: true)) return;
                string msg = ex?.ToString() ?? args.ExceptionObject?.ToString() ?? "Unknown error";
                try { SentryAppender.LogWithoutForwarding(() => Logger.Log.Error($"FATAL unhandled exception (terminating={args.IsTerminating}): {msg}")); } catch { }
                WriteCrashLogDirect(args.IsTerminating ? "FATAL" : "UNHANDLED", msg);
                try { CrashReportingService.ReportException(ex, contextTag: args.IsTerminating ? "fatal" : "unhandled", endsApp: args.IsTerminating); } catch { }
                FlushLog4Net();
                if (args.IsTerminating)
                {
                    try
                    {
                        // Keep technical details collapsed and the error
                        // visible even as other windows close.
                        GI_Subtitles.Views.ModernDialog.Error(
                            owner: null,
                            title: L("Dialog_AppCrash_Title", "Kaption needs to close"),
                            body: L("Dialog_AppCrash_Body", "An unexpected error forced Kaption to quit. A copy of the full report was saved to:") + "\n" + CrashLogPath,
                            technicalDetails: ex?.ToString());
                    }
                    catch { }
                }
            };
            DispatcherUnhandledException += (s, args) =>
            {
                if (_drawing.Handle(args.Exception))
                {
                    args.Handled = true;
                    return;
                }
                if (_mainWindowLoading)
                {
                    // A failed overlay load can leave the player without a window or tray icon.
                    args.Handled = true;
                    _mainWindowLoading = false;
                    EndBrokenStart(args.Exception);
                    return;
                }
                if (!TryHandleFileBlock(args.Exception, requireLibraryLoad: true))
                    ReportUnhandledException("UI", "Unhandled UI exception", args.Exception, "ui");
                args.Handled = true;
            };
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (s, args) =>
            {
                // A failed attempt can be collected after the active reader has already recovered.
                ReportUnhandledException("TASK", "Unobserved task exception", args.Exception, "task");
                args.SetObserved();
            };

            Directory.SetCurrentDirectory(AppContext.BaseDirectory);
            if (E2EMode.IsActive)
                Logger.Log.Warn($"E2E mode: data in {GameDataPaths.Root}; sign-in, first-run windows and the startup sync are skipped.");

            Logger.RegisterInMemoryAppender();

            // Check consent on each Error or Fatal event so opting out takes effect immediately.
            Logger.RegisterSentryAppender();

            Logger.ApplyConfiguredLevel();

            try
            {
                _startupUpdate = CreateStartupUpdate();
                _startupUpdate.BeginCheck();
            }
            catch (Exception ex) { Logger.Log.Warn($"Update at start: could not set up: {ex.Message}"); }

            // Migrate after logging starts and before any window reads settings.
            GI_Subtitles.Core.Config.ConfigMigrations.RunAll();

            LoadUILanguageResources();

            // Apply the palette before setup or the licence dialog. Auto follows Windows.
            GI_Subtitles.Themes.ThemeService.Initialize();

            // An update can repair a broken startup. After a drawing failure,
            // restore subtitles without waiting for a download.
            if (!afterDrawingStopped && RunStartupUpdateEarly() == GI_Subtitles.Services.Update.StartupUpdateOutcome.Restarting)
            {
                Shutdown(0);
                return;
            }

            if ((GI_Subtitles.Services.Startup.AppControlBlock.FindBlockedReference(typeof(App).Assembly)
                 ?? GI_Subtitles.Services.Startup.AppControlBlock.FindBlockedLibrary()) is Exception blocked)
            {
                _blockNotice.TryHandle(blocked, QuitBecauseWindowsBlockedAFile);
                return;
            }

            // Warn before showing setup again. This run cannot save settings,
            // so a restart can recover the profile.
            if (!E2EMode.IsActive && Config.SettingsUnreadable && CloseBecauseSettingsAreHeld())
            {
                EndFailedStart(5);
                return;
            }

            // Setup satisfies the checks below. E2E runs exercise the shell signed out.
            if (!E2EMode.IsActive && GI_Subtitles.Views.Shell.OnboardingFlow.IsFirstRunNeeded())
            {
                int setupExit = RunFirstRunSetup();
                if (setupExit != 0)
                {
                    EndFailedStart(setupExit);
                    return;
                }
            }

            // The silent installer leaves acceptance to the app. Bump CurrentEulaVersion for material changes.
            if (!E2EMode.IsActive && !EnsureEulaAccepted())
            {
                EndFailedStart(2);
                return;
            }

            // Require a valid sign-in before showing the main window.
            if (!E2EMode.IsActive && !EnsureActivated())
            {
                // A nonzero exit tells the launcher that sign-in was cancelled.
                EndFailedStart(1);
                return;
            }

            // Defer missing or renewed crash-report consent until the app window is in front
            // to avoid interrupting a game or tray startup.
            SetCrashReportId();

            // FileProtectionFactory requires the 32-byte device key from /api/app/file-protection-key
            // before the matcher, dictionary sync or settings window can load.
            if (!E2EMode.IsActive && !EnsureFileProtectionSecret())
            {
                EndFailedStart(3);
                return;
            }
            if (!E2EMode.IsActive) StartLicenseWatch();
            if (InitialSyncTask == null && !E2EMode.IsActive) WipeLegacyProtectedCacheFiles(); // the first-run setup already did

            // Start the download alongside window and OCR initialization.
            // The dashboard must wait for the first pack or the matcher may start empty.
            if (InitialSyncTask == null && !E2EMode.IsActive) KickOffInitialDictionarySync();

            // Changing the mode is safe once the dialogs close.
            // WPF checks for shutdown on the next window close.
            try
            {
                ShutdownMode = ShutdownMode.OnLastWindowClose;
            }
            catch (InvalidOperationException)
            {
                // The setter throws after shutdown begins. WPF keeps Application.IsShuttingDown internal.
                Logger.Log.Info("Startup: shutdown already in progress, MainWindow not created.");
                return;
            }

            base.OnStartup(e);

            // WPF loads StartupUri after OnStartup even if a dialog triggered shutdown.
            // Create the window here and leave StartupUri unset to avoid a second overlay.
            var main = new Views.MainWindow();
            MainWindow = main;
            if (E2EMode.IsActive)
            {
                // Let UI Automation drive the app without taking focus from the desktop user.
                main.ShowActivated = false;
                System.Windows.Input.InputManager.Current.PreProcessInput += E2EMode.DropDesktopInput;
                // Use the tray's shutdown path because UI Automation cannot drive the tray menu.
                var quit = new EventWaitHandle(false, EventResetMode.AutoReset, E2EMode.QuitEventName(pid));
                ThreadPool.RegisterWaitForSingleObject(quit, (_, _) => Dispatcher.BeginInvoke(new Action(() => Shutdown())),
                    null, Timeout.Infinite, executeOnlyOnce: true);
            }
            _mainWindowLoading = true;
            main.Loaded += (_, _) =>   // runs only when the window's own handler got through
            {
                _mainWindowLoading = false;
                _startupUpdate?.StartSucceeded();
                _oneCopy?.Started();
                if (afterDrawingStopped) main.SayWindowsAreBack();
            };
            main.Show();
        }

        private bool _mainWindowLoading;

        // During shutdown, new launches must wait for this instance to exit.
        internal static void StopAnsweringOtherStarts() => _oneCopy?.Dispose();

        private bool ClaimOneCopy(string[] args)
        {
            if (E2EMode.OneCopyName is not { } name) return true;
            _oneCopy = new GI_Subtitles.Services.Startup.SingleInstance(name,
                showWindow: answer => Dispatcher.BeginInvoke(new Action(() =>
                {
                    answer();
                    ShowForAnotherStart();
                })),
                otherCopies: () => GI_Subtitles.Services.Startup.SingleInstance.OtherCopies(
                    Path.GetFileNameWithoutExtension(Environment.ProcessPath), Environment.ProcessPath));
            var claim = _oneCopy.Claim(
                quiet: GI_Subtitles.Services.Startup.StartupArguments.IsTrayStart(args),
                restarted: GI_Subtitles.Services.Startup.StartupArguments.IsRestart(args));
            foreach (string note in _oneCopy.Notes) Logger.Log.Warn($"One copy: {note}");
            if (claim == GI_Subtitles.Services.Startup.StartClaim.Running) return true;

            if (claim == GI_Subtitles.Services.Startup.StartClaim.Unreachable)
            {
                LoadUILanguageResources();
                GI_Subtitles.Themes.ThemeService.Initialize();
                GI_Subtitles.Views.ModernDialog.Info(
                    owner: null,
                    title: L("Dialog_AlreadyRunning_Title", "Kaption is already running"),
                    body: L("Dialog_AlreadyRunning_Body",
                        "It was probably started as administrator, so it can't be opened from here. Look for its icon next " +
                        "to the clock, or quit it there and start Kaption again."));
            }
            _handedOver = true;
            Shutdown(0);
            return false;
        }

        private void ShowForAnotherStart()
        {
            if (_drawing.Stopped && TryUseExplicitShutdown())
            {
                Logger.Log.Info("Kaption was started again and this one's windows have stopped: making way for a new one.");
                RestartAfterDrawingStopped();
                return;
            }
            Logger.Log.Info("Kaption was started again: showing the running one.");
            if (MainWindow is not Views.MainWindow) StartedInTray = false;   // still starting: the app window opens when it is ready
            if (System.Windows.Interop.ComponentDispatcher.IsThreadModal &&
                Windows.OfType<Window>().LastOrDefault(TakesInput) is { } dialog)
            {
                if (dialog.WindowState == WindowState.Minimized) dialog.WindowState = WindowState.Normal;
                dialog.Activate();
            }
            else if (MainWindow is not Views.MainWindow main || !main.ShowStartPage())
            {
                StartedInTray = false;
            }
        }

        private GI_Subtitles.Services.Startup.DrawingRecovery _drawing;

        // Keep this below the replacement process's 15-second wait in SingleInstance.
        private static readonly TimeSpan CloseAfterDrawingStopped = TimeSpan.FromSeconds(10);

        private bool StartAgainBecauseDrawingStopped(string arguments, Exception error)
        {
            if (!TryUseExplicitShutdown()) return true;   // closing anyway (Windows is shutting down): nothing to bring back
            if (!Views.AppRestartPrompt.Relaunch(arguments)) return false;
            StopAnsweringOtherStarts();   // an answer would send the new copy away
            EndIfStillOpen();             // before the report: sending it takes time off the new copy's wait
            ReportDrawingStopped(error, "Kaption starts itself again, once", "drawing-restart", endsApp: true);
            Shutdown(0);
            return true;
        }

        private static void RestartAfterDrawingStopped() => StartAgain(GI_Subtitles.Services.Startup.StartupArguments.Restarted);

        // If the replacement fails to launch, keep this instance running.
        internal static bool StartAgain(string arguments)
        {
            if (!Views.AppRestartPrompt.Relaunch(arguments)) return false;
            StopAnsweringOtherStarts();
            EndIfStillOpen();
            Current?.Shutdown(0);
            return true;
        }

        // A failed window close must not leave the last subtitle on screen.
        private static void EndIfStillOpen() => new Thread(() =>
        {
            Thread.Sleep(CloseAfterDrawingStopped);
            Environment.Exit(0);
        }) { IsBackground = true, Name = "Kaption close after a drawing fault" }.Start();

        private void SayDrawingStopped(Exception error)
        {
            ReportDrawingStopped(error, "not starting again by itself", "drawing-stopped", endsApp: false);
            // Defer window access until the rendering fault handler returns.
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!TryUseExplicitShutdown()) return;
                if (MainWindow is Views.MainWindow main && !_mainWindowLoading)
                {
                    if (!main.SayWindowsStopped(RestartAfterDrawingStopped)) Logger.Log.Warn("No tray icon to tell the player from.");
                    try { main.Hide(); }   // else its last line stays on the game
                    catch (Exception ex) { Logger.Log.Warn($"The overlay could not be hidden: {ex.Message}"); }   // it can throw the same fault
                    return;
                }
                // During startup even our own dialogs would be blank.
                PlainMessageBox(IntPtr.Zero,
                    L("Dialog_DrawingStopped_Body", "Windows can't draw Kaption's windows right now. Restart your PC, then start Kaption again."),
                    L("Dialog_StartFailed_Title", "Kaption couldn't start"), 0x10 /* MB_ICONERROR */);
                EndFailedStart(StartFailedExitCode);
            }));
        }

        private static void ReportDrawingStopped(Exception error, string answer, string tag, bool endsApp)
        {
            Logger.Log.Warn($"Windows stopped drawing Kaption's windows: {answer}.");
            // The tags distinguish successful recovery from a repeated drawing failure.
            try { CrashReportingService.ReportException(error, contextTag: tag, endsApp: endsApp); } catch { }
        }

        // Reopen the app window only if it was open and no game was in front.
        private bool AppWindowInUse() =>
            Windows.OfType<Views.SettingsWindow>().Any(w => w.IsVisible) && !GI_Subtitles.Services.Guess.GuessNoticeGate.AnyGameInFront();

        private static bool TakesInput(Window window) =>
            window.IsVisible && window is not Views.MainWindow
            && IsWindowEnabled(new System.Windows.Interop.WindowInteropHelper(window).Handle);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool IsWindowEnabled(IntPtr window);

        // This prompt can run before LicenseService exists. A failed prompt counts as no consent.
        private bool EnsureEulaAccepted()
        {
            try
            {
                if (Views.EulaAcceptanceWindow.IsAcceptanceCurrent())
                {
                    return true;
                }

                Logger.Log.Info(
                    $"EULA gate: acceptance absent or older than v{Views.EulaAcceptanceWindow.CurrentEulaVersion}, prompting.");
                var win = new Views.EulaAcceptanceWindow();
                bool? ok = win.ShowDialog();
                if (ok != true || !win.Accepted)
                {
                    Logger.Log.Info("EULA gate: user declined or dismissed. Exiting.");
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"EULA gate failed to run: {ex}");
                try
                {
                    GI_Subtitles.Views.ModernDialog.Error(
                        owner: null,
                        title: L("Dialog_StartFailed_Title", "Kaption couldn't start"),
                        body: L("Dialog_StartFailed_Welcome_Body", "We couldn't show the welcome screen. Reinstall Kaption or write to us at contact@kaption.one."),
                        technicalDetails: ex.ToString());
                }
                catch { }
                return false;
            }
        }

        private bool EnsureActivated()
        {
            try
            {
                LicenseService ??= new LicenseService();
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"Could not construct LicenseService: {ex}");
                LicenseService = null;
                GI_Subtitles.Views.ModernDialog.Error(
                    owner: null,
                    title: L("Dialog_StartFailed_Title", "Kaption couldn't start"),
                    body: L("Dialog_StartFailed_Account_Body", "Kaption couldn't prepare the sign-in to your account. Reinstalling the app usually fixes this."),
                    technicalDetails: ex.ToString());
                return false;
            }

            if (LicenseService.IsActivated)
            {
                Logger.Log.Info("Activation check: existing session valid, skipping login window.");
                return true;
            }
            if (!LicenseService.IsSignedOut)
            {
                // Only the server can renew a session after expiry or a clock change.
                // Run off the UI thread because the dispatcher is not pumping yet.
                bool active = Task.Run(() => LicenseService.ConfirmSessionAsync(SessionAnswerLimit)).GetAwaiter().GetResult();
                Logger.Log.Info($"Activation check: asked the server about an old session (active={active}, refused={LicenseService.IsSignedOut}).");
                // If the server is unreachable, open the app
                // and let the heartbeat retry while subtitles wait.
                if (!LicenseService.IsSignedOut) return true;
            }
            Logger.Log.Info("Activation check: need sign-in.");
            return ShowSignInAtStart();
        }

        internal static readonly TimeSpan SessionAnswerLimit = TimeSpan.FromSeconds(5);
        // Allow three 10-second attempts plus the delays between them.
        internal static readonly TimeSpan FileKeyLimit = TimeSpan.FromSeconds(35);

        private SessionWatch _sessionWatch;

        /// <summary>Crash reports carry the install's random id, never the email.</summary>
        private static void SetCrashReportId()
        {
            try
            {
                if (LicenseService?.CurrentActivation is { } activation)
                    CrashReportingService.SetUserContext(activation.ActivationId, activation.Email);
            }
            catch (Exception ex) { Logger.Log.Warn($"SetUserContext failed: {ex.Message}"); }
        }

        // Start the heartbeat after the file-key check so a 401 cannot open a second sign-in dialog.
        private void StartLicenseWatch()
        {
            try
            {
                LicenseService.StartHeartbeatTimer();
                _sessionWatch = new SessionWatch(LicenseService);
                LicenseService.ActivationStateChanged += OnActivationStateChanged;
                _ = GI_Subtitles.Views.Shell.DeviceKeyBootstrap.EnsureAsync(LicenseService, FileKeyLimit);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Could not start heartbeat timer: {ex.Message}");
            }
        }

        private bool ShowSignInAtStart()
        {
            try
            {
                var login = new Views.LoginWindow(LicenseService);
                bool? ok = login.ShowDialog();
                if (ok != true)
                {
                    Logger.Log.Info("Activation: user declined sign-in, shutting down.");
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"LoginWindow failed: {ex}");
                GI_Subtitles.Views.ModernDialog.Error(
                    owner: null,
                    title: L("Dialog_SignInOpenFailed_Title", "Couldn't open sign-in"),
                    body: L("Dialog_SignInOpenFailed_Body", "Kaption couldn't open the sign-in window. Please close the app and launch it again."),
                    technicalDetails: ex.ToString());
                return false;
            }
        }

        // Only one writer may raise the UI event for a given transition.
        private static void SetStartupStatus(InitialStartupStatus next)
        {
            int prev = Interlocked.Exchange(ref _startupStatus, (int)next);
            if (prev == (int)next) return;

            var app = Current;
            if (app == null)
            {
                try { StartupStatusChanged?.Invoke(null, EventArgs.Empty); } catch { }
                return;
            }

            if (app.Dispatcher.CheckAccess())
            {
                try { StartupStatusChanged?.Invoke(null, EventArgs.Empty); } catch { }
            }
            else
            {
                try { app.Dispatcher.BeginInvoke((Action)(() => StartupStatusChanged?.Invoke(null, EventArgs.Empty))); }
                catch (Exception ex) { Logger.Log.Warn($"StartupStatusChanged marshal failed: {ex.Message}"); }
            }
        }

        // Signing in again during a sync must not start a second writer to the manifest.
        private static int _initialSyncInFlight;

        // Setup returns 0 to continue, 1 for no sign-in,
        // 2 for a declined licence or 3 for a missing key.
        private int RunFirstRunSetup()
        {
            try
            {
                LicenseService ??= new LicenseService();
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"Could not construct LicenseService: {ex}");
                GI_Subtitles.Views.ModernDialog.Error(
                    owner: null,
                    title: L("Dialog_StartFailed_Title", "Kaption couldn't start"),
                    body: L("Dialog_StartFailed_Account_Body", "Kaption couldn't prepare the sign-in to your account. Reinstalling the app usually fixes this."),
                    technicalDetails: ex.ToString());
                return 1;
            }
            var setup = new Views.OnboardingWindow(LicenseService, GI_Subtitles.Views.Shell.OnboardingMode.FirstRun)
            {
                StartSync = () =>
                {
                    WipeLegacyProtectedCacheFiles();
                    KickOffInitialDictionarySync(beforeAnyPackLoad: true);
                },
                InitialSync = () => InitialSyncTask,
            };
            setup.ShowFirstRun();
            FirstRunOutcome = setup.Result;
            Logger.Log.Info($"First-run setup closed: exit={setup.ExitCode}, outcome={setup.Result}.");
            return setup.ExitCode;
        }

        // Tray startup hides the app window but still shows setup and sign-in when required.
        internal static bool StartedInTray { get; private set; }

        internal static string GameSwitchedTo { get; private set; }

        // MainWindow consumes the setup destination once.
        internal static Views.OnboardingWindow.Outcome FirstRunOutcome { get; set; }

        private bool EnsureFileProtectionSecret()
        {
            // Discard a rejected session and retry with a fresh sign-in
            // to avoid reloading the same token on restart.
            bool? outcome = EnsureFileProtectionSecretOnce(closeWhenRefused: true);
            if (outcome.HasValue) return outcome.Value;
            Logger.Log.Warn("EnsureFileProtectionSecret: the server refused the stored sign-in; opening the sign-in.");
            if (!ShowSignInAtStart()) return false;
            return EnsureFileProtectionSecretOnce(closeWhenRefused: false) == true;
        }

        // Null signals a rejected session when closeWhenRefused is set.
        private bool? EnsureFileProtectionSecretOnce(bool closeWhenRefused)
        {
            try
            {
                var activation = LicenseService?.CurrentActivation;
                if (activation == null)
                {
                    Logger.Log.Warn("EnsureFileProtectionSecret: no activation — refusing to proceed.");
                    return false;
                }
                if (activation.HasDeviceFileProtectionSecret)
                {
                    Logger.Log.Info(
                        "EnsureFileProtectionSecret: cached secret present, fast path — no dialog. " +
                        $"(scheme={activation.DeviceFileProtectionSchemeVersion}, " +
                        $"iters={activation.DeviceFileProtectionPbkdf2Iterations}, " +
                        $"expires={activation.DeviceFileProtectionExpiresAtUnixMs})");
                    return true;
                }
                if (string.IsNullOrEmpty(activation.DeviceSessionJwt))
                {
                    Logger.Log.Warn("EnsureFileProtectionSecret: no DeviceSessionJwt — re-login required.");
                    return false;
                }

                Logger.Log.Info(
                    "EnsureFileProtectionSecret: no cached secret — showing modal bootstrap dialog. " +
                    $"(secretLen={activation.DeviceFileProtectionSecret?.Length ?? 0}, " +
                    $"scheme={activation.DeviceFileProtectionSchemeVersion}, " +
                    $"iters={activation.DeviceFileProtectionPbkdf2Iterations})");

                var dialog = new Views.FileProtectionBootstrapWindow(
                    LicenseService, activation.DeviceSessionJwt, closeWhenRefused);
                bool? result = dialog.ShowDialog();
                if (closeWhenRefused && dialog.SessionRefused && result != true) return null;

                // The dialog can succeed even if saving the key failed.
                // Check before FileProtectionFactory throws.
                bool ok = result == true;
                bool secretLanded = LicenseService?.CurrentActivation?.HasDeviceFileProtectionSecret == true;
                Logger.Log.Info(
                    $"EnsureFileProtectionSecret: dialog returned {ok}, " +
                    $"in-memory secret present={secretLanded}.");

                if (ok && !secretLanded)
                {
                    Logger.Log.Error(
                        "EnsureFileProtectionSecret: dialog claimed success but no secret in memory — " +
                        "treating as failure to avoid an opaque downstream crash.");
                    return false;
                }
                return ok;
            }
            catch (Exception ex)
            {
                Logger.Log.Error(
                    $"EnsureFileProtectionSecret: unexpected {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        // The app can no longer decrypt v1 or v3 caches.
        // Sync rebuilds them and keeps v2 server-key files.
        private void WipeLegacyProtectedCacheFiles()
        {
            try
            {
                string root = GameDataPaths.Root;
                if (!Directory.Exists(root))
                    return;

                int deleted = 0;
                int kept = 0;
                foreach (string path in Directory.EnumerateFiles(
                             root, "*.gisub", SearchOption.AllDirectories))
                {
                    try
                    {
                        byte version = GI_Subtitles.Services.Security.ProtectedFileFormat.PeekFormatVersion(path);
                        if (version is GI_Subtitles.Services.Security.ProtectedFileFormat.HeaderVersion1Legacy
                            or GI_Subtitles.Services.Security.ProtectedFileFormat.HeaderVersion3Legacy)
                        {
                            File.Delete(path);
                            deleted++;
                            continue;
                        }

                        kept++;
                    }
                    catch (Exception ex)
                    {
                        Logger.Log.Warn(
                            $"WipeLegacyProtectedCacheFiles: failed on {path}: {ex.Message}");
                    }
                }

                if (deleted > 0)
                {
                    Logger.Log.Info(
                        $"WipeLegacyProtectedCacheFiles: deleted {deleted} legacy .gisub files, kept {kept} v2 files.");
                }
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"WipeLegacyProtectedCacheFiles: top-level: {ex.Message}");
            }
        }

        private static string ResolveInitialOutputLanguage()
        {
            // A null output language would skip the initial sync. Polish is the default before setup.
            return Config.Get("Output", "PL") ?? "PL";
        }

        // Setup runs before the matcher loads any packs, so replacing one here needs no restart.
        private static void KickOffInitialDictionarySync(bool beforeAnyPackLoad = false)
        {
            if (Interlocked.CompareExchange(ref _initialSyncInFlight, 1, 0) != 0)
            {
                Logger.Log.Info("InitialDictionarySync: already in flight, skipping re-kickoff.");
                return;
            }

            try
            {
                var license = LicenseService;
                string game = Config.Get("Game", "Genshin") ?? "Genshin";
                string inputLang = Config.Get("Input", "EN") ?? "EN";
                string outputLang = ResolveInitialOutputLanguage();
                if (string.IsNullOrWhiteSpace(game) ||
                    string.IsNullOrWhiteSpace(inputLang) ||
                    string.IsNullOrWhiteSpace(outputLang) ||
                    Services.Translation.LocalSubtitlePair.Selected(game, inputLang) != null)
                {
                    SetStartupStatus(InitialStartupStatus.Ready);
                    Interlocked.Exchange(ref _initialSyncInFlight, 0);
                    return;
                }

                var startSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var task = Task.Run(async () =>
                {
                    // Do not let a very fast no-op/error path reach Ready before
                    // InitialSyncTask and DownloadingTranslations are published.
                    await startSignal.Task.ConfigureAwait(false);
                    InitialSyncComplete = false;
                    try
                    {
                        // Bypass the six-hour limit at startup.
                        // Conditional GET keeps unchanged packs cheap to check.
                        var refresh = await GI_Subtitles.Services.Translation.SubtitleRefresh.RunAsync(
                            license, game, inputLang, outputLang, force: true, CancellationToken.None).ConfigureAwait(false);
                        InitialSyncComplete = refresh.Complete;
                        var updatedExisting = refresh.Updated.Select(u => $"{u.Game}/{u.Language}").Distinct(StringComparer.OrdinalIgnoreCase).ToList();

                        if (updatedExisting.Count > 0 && beforeAnyPackLoad)
                        {
                            // Settle the restart decision before Ready can trigger a prompt.
                            Logger.Log.Info("First-run setup: the pack was updated before anything loaded it; no restart needed.");
                        }
                        else if (updatedExisting.Count > 0)
                        {
                            Volatile.Write(ref _translationUpdateSummary, string.Join(Environment.NewLine, updatedExisting));
                            Interlocked.Exchange(ref _translationUpdateRequiresRestart, 1);
                        }
                    }
                    catch (Exception ex)
                    {
                        // Cached subtitles remain usable while the watch retries.
                        Logger.Log.Warn($"InitialDictionarySync failed (non-fatal): {ex.Message}");
                    }
                    finally
                    {
                        // Release before notifying subscribers so a Ready
                        // handler can start another sync.
                        Interlocked.Exchange(ref _initialSyncInFlight, 0);
                        SetStartupStatus(InitialStartupStatus.Ready);
                    }
                });
                InitialSyncTask = task;
                SetStartupStatus(InitialStartupStatus.DownloadingTranslations);
                startSignal.TrySetResult(true);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Could not schedule initial dictionary sync: {ex.Message}");
                Interlocked.Exchange(ref _initialSyncInFlight, 0);
                SetStartupStatus(InitialStartupStatus.Ready);
            }
        }

        // UI thread only. A new sign-in still needs its first pack check.
        private bool _syncOwed;

        // Losing a session pauses reading without closing the app or opening a dialog.
        private async void OnActivationStateChanged(object sender, EventArgs e)
        {
            try
            {
                if (!Dispatcher.CheckAccess())
                {
                    _ = Dispatcher.BeginInvoke((Action)(() => OnActivationStateChanged(sender, e)));
                    return;
                }
                var main = MainWindow as Views.MainWindow;
                var change = _sessionWatch.Next();
                if (change == SessionChange.SignedOut)
                {
                    Logger.Log.Warn("Signed out while running: reading stops until the next sign-in.");
                    _syncOwed = false;
                    main?.OnSignedOut();
                    return;
                }
                if (change == SessionChange.SignedIn)
                {
                    Logger.Log.Info("Signed in again while running.");
                    Services.Community.SuggestionSubmitter.Shared.Kick();
                    _syncOwed = true;
                    SetCrashReportId();
                    LicenseService.StartHeartbeatTimer();
                }
                main?.OnSessionRefreshed();
                // A new session needs a key to seal downloaded packs. A later heartbeat can supply it.
                bool key = await GI_Subtitles.Views.Shell.DeviceKeyBootstrap.EnsureAsync(LicenseService, FileKeyLimit);
                if (!key || !_syncOwed) return;
                _syncOwed = false;
                KickOffInitialDictionarySync();
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"Handling a changed sign-in failed: {ex}");
            }
        }

        private readonly FileBlockNotice _blockNotice = new();

        // The startup probe, a reader retry and a window can all see the same cached loader failure.
        internal sealed class FileBlockNotice
        {
            private int _state; // 0 idle, 1 queued, 2 displaying or displayed

            public bool TryHandle(Exception error, Action<AppControlBlock.Refusal> show, bool requireLibraryLoad = false,
                Action<Action> enqueue = null)
            {
                if (AppControlBlock.Find(error, requireLibraryLoad) is not { } block) return false;
                void Display()
                {
                    if (Interlocked.Exchange(ref _state, 2) == 2) return;
                    try { CrashReportingService.ReportException(error, block.Context, endsApp: true); }
                    catch { /* reporting must not prevent the help window */ }
                    show(block);
                }
                if (enqueue == null) Display(); // a terminating thread can take over a pending notice
                else if (Interlocked.CompareExchange(ref _state, 1, 0) == 0) enqueue(Display);
                return true;
            }
        }

        // A late reader load may run off the UI thread, under a lock or in a retry. Never wait here for the UI.
        internal static bool TryHandleFileBlock(Exception error, bool requireLibraryLoad = false)
        {
            return Current is App app && app._blockNotice.TryHandle(error, app.QuitBecauseWindowsBlockedAFile, requireLibraryLoad, show =>
            {
                if (!app.Dispatcher.HasShutdownStarted)
                    app.Dispatcher.BeginInvoke(show);
            });
        }

        // Display in this dispatcher turn so a queued reset cannot invalidate the checked generation.
        internal static bool ShowReaderBlockOnUi(Exception error) =>
            Current is App app && app.Dispatcher.CheckAccess() && !app.Dispatcher.HasShutdownStarted &&
            app._blockNotice.TryHandle(error, app.QuitBecauseWindowsBlockedAFile);

        private static void ShowPlainBlockNotice(AppControlBlock.Refusal block)
        {
            bool polish = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "pl";
            string file = block.File ?? "Kaption";
            string text = (polish, block.Antivirus) switch
            {
                (true, true) => $"Antywirus zablokował {file}. Wyjątek w tym alercie rozważ tylko wtedy, gdy producent antywirusa potwierdzi fałszywy alarm dla tej kopii pliku.",
                (true, false) => $"Windows zablokował {file}. Sprawdź, czy pomoże aktualizacja Kaption. Inteligentna kontrola aplikacji nie obsługuje wyjątków.",
                (false, true) => $"Your antivirus blocked {file}. Only consider an exception in this alert if the antivirus provider confirms a false alarm for this copy.",
                _ => $"Windows blocked {file}. Check whether a Kaption update can help. Smart App Control doesn’t allow individual exceptions."
            };
            text += polish
                ? $"\nkaption.one/pl/security/#{block.HelpAnchor}"
                : $"\nkaption.one/security/#{block.HelpAnchor}";
            PlainMessageBox(IntPtr.Zero, text, "Kaption", 0x10);
        }

        private void QuitBecauseWindowsBlockedAFile(AppControlBlock.Refusal block)
        {
            // Closing the only window must leave EndFailedStart in charge of repair and the exit code.
            if (!TryUseExplicitShutdown()) return;
            string file = block.File ?? L("Dialog_FileBlocked_Unknown", "the blocked file");
            bool antivirus = block.Antivirus;
            Logger.Log.Warn($"Startup: {block.Context} blocked {block.File ?? "an unnamed file"} (0x{block.Code:X8}).");
            try
            {
                bool open = GI_Subtitles.Views.ModernDialog.Confirm(
                    owner: null,
                    title: antivirus
                        ? L("Dialog_AntivirusBlocked_Title", "Your antivirus blocked a Kaption file")
                        : L("Dialog_AppControlBlocked_Title", "Windows blocked a Kaption file"),
                    body: string.Format(antivirus
                        ? L("Dialog_AntivirusBlocked_Body",
                            "Check the alert for {0}. If your antivirus provider confirms a false alarm for this copy, you can consider an exception in this alert.")
                        : L("Dialog_AppControlBlocked_Body",
                            "Kaption needs {0} to show subtitles. Check whether an update can help. Smart App Control doesn’t allow exceptions for individual files."), file),
                    primaryText: L("Dialog_AppControlBlocked_Open", "Open the help page"),
                    secondaryText: L("Common_Close", "Close"),
                    severity: GI_Subtitles.Views.DialogSeverity.Error);
                if (open)
                    Views.Shell.SiteUrl.Open(L("Dialog_FileBlocked_Url", "https://kaption.one/security/") + "#" + block.HelpAnchor);
            }
            catch (Exception dialogEx)
            {
                Logger.Log.Warn($"Startup: the App Control notice failed: {dialogEx.GetType().Name}");
                ShowPlainBlockNotice(block);
            }
            EndFailedStart(4);
        }

        private GI_Subtitles.Services.Update.StartupUpdate _startupUpdate;

        private static GI_Subtitles.Services.Update.StartupUpdate CreateStartupUpdate() => new(
            new GI_Subtitles.Services.Update.UpdateService(),
            new GI_Subtitles.Services.Update.UpdateAttemptStore(
                Path.Combine(GameDataPaths.Root, GI_Subtitles.Services.Update.UpdateAttemptStore.FileName)),
            new Views.StartupUpdateWindowUi(),
            System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(),
            GI_Subtitles.Services.Update.StartupUpdateOptions.Default,
            enabled: !E2EMode.IsActive);

        private GI_Subtitles.Services.Update.StartupUpdateOutcome RunStartupUpdateEarly()
        {
            try { return _startupUpdate?.RunEarly(UpdateRestartArgs) ?? GI_Subtitles.Services.Update.StartupUpdateOutcome.NotRun; }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Update at start: {ex.Message}; the start goes on.");
                return GI_Subtitles.Services.Update.StartupUpdateOutcome.NotRun;
            }
        }

        // Preserve tray startup across updates. Never replay installer arguments.
        private static string[] UpdateRestartArgs =>
            StartedInTray ? new[] { GI_Subtitles.Services.Startup.StartupArguments.Tray } : null;

        // Retry the update check for a possible repair unless shutdown has begun or the player declined the licence.
        // Restarting after a refusal would ask for consent again.
        private void EndFailedStart(int code)
        {
            // A retry must wait for this instance to exit.
            StopAnsweringOtherStarts();
            if (code != 2 && TryUseExplicitShutdown())
            {
                try { _startupUpdate?.RepairBeforeExit(UpdateRestartArgs); }
                catch (Exception ex) { Logger.Log.Warn($"Update at a failed start: {ex.Message}"); }
            }
            Shutdown(code);
        }

        // Isolate each recovery step because a damaged file can break reporting or the dialog itself.
        private void EndBrokenStart(Exception ex)
        {
            if (!TryUseExplicitShutdown())
            {
                // Skip the error dialog during Windows shutdown.
                try { Logger.Log.Info($"Startup: stopped by the shutdown ({ex.GetType().Name})."); } catch { }
                return;
            }
            if (_blockNotice.TryHandle(ex, QuitBecauseWindowsBlockedAFile)) return;
            try { ReportUnhandledException("START", "Kaption could not start", ex, "start"); }
            catch { /* the logger may be what is broken */ }
            string title = L("Dialog_StartFailed_Title", "Kaption couldn't start");
            string body = L("Dialog_StartFailed_Body",
                "Something went wrong while it was starting. Try once more. If it happens again, install Kaption again from " +
                "kaption.one (your settings stay) or write to us at contact@kaption.one.");
            try { GI_Subtitles.Views.ModernDialog.Error(owner: null, title: title, body: body, technicalDetails: ex.ToString()); }
            catch (Exception)
            {
                try { MessageBox.Show(body, title, MessageBoxButton.OK, MessageBoxImage.Error); } catch { }
            }
            try { EndFailedStart(StartFailedExitCode); }
            catch (Exception) { Environment.Exit(StartFailedExitCode); }
        }

        /// <summary>Keep WPF running after the last window closes. The setter refuses once shutdown has begun.</summary>
        private bool TryUseExplicitShutdown()
        {
            try
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        private static bool CloseBecauseSettingsAreHeld()
        {
            try
            {
                return GI_Subtitles.Views.ModernDialog.Confirm(
                    owner: null,
                    title: L("Dialog_SettingsUnreadable_Title", "Your settings didn't open this time"),
                    body: L("Dialog_SettingsUnreadable_Body",
                        "Kaption couldn't read your settings file just now (another program may be using it), so it left " +
                        "the file untouched. Close Kaption and start it again in a moment to try once more. If you carry " +
                        "on, Kaption uses default settings and won't save settings this time."),
                    primaryText: L("Dialog_SettingsUnreadable_Close", "Close Kaption"),
                    secondaryText: L("Dialog_SettingsUnreadable_Continue", "Carry on"),
                    severity: GI_Subtitles.Views.DialogSeverity.Warn);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Startup: the held-settings notice failed: {ex.Message}");
                return false;
            }
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern ushort GetUserDefaultUILanguage();

        internal static string WindowsDisplayLanguage()
        {
            try { return new CultureInfo(GetUserDefaultUILanguage()).Name; }
            catch { return CultureInfo.InstalledUICulture.Name; }
        }

        // Crash handlers may run before the language dictionaries load.
        private static string L(string key, string fallback)
        {
            try { return Current?.TryFindResource(key) as string ?? fallback; }
            catch { return fallback; }
        }

        private void LoadUILanguageResources()
        {
            try
            {
                // Unsupported saved languages fall back to English.
                string uiLang = GI_Subtitles.Views.Shell.UiLanguage.Normalize(Config.Get("UILang", "en-US"));
                var culture = new CultureInfo(uiLang);
                CultureInfo.DefaultThreadCurrentCulture = culture;
                CultureInfo.DefaultThreadCurrentUICulture = culture;

                var defaultRd = this.Resources.MergedDictionaries
                    .FirstOrDefault(d => d.Source != null && d.Source.OriginalString.Contains("Resources/Strings"));
                if (defaultRd != null)
                {
                    this.Resources.MergedDictionaries.Remove(defaultRd);
                }

                // Use Polish Windows settings only until the player chooses a language.
                string savedUiLang = Config.Get<string>("UILang");
                if (string.IsNullOrEmpty(savedUiLang))
                {
                    // Read Windows directly because CurrentUICulture already reflects the app's choice.
                    var osLocale = WindowsDisplayLanguage();
                    if (osLocale.StartsWith("pl", StringComparison.OrdinalIgnoreCase))
                    {
                        uiLang = "pl-PL";
                        Config.Set("UILang", uiLang);
                        try
                        {
                            culture = new CultureInfo(uiLang);
                            CultureInfo.DefaultThreadCurrentCulture = culture;
                            CultureInfo.DefaultThreadCurrentUICulture = culture;
                        }
                        catch { /* fall through to en-US */ }
                    }
                }

                // WPF searches merged dictionaries in reverse.
                // Load English first as the fallback for missing keys.
                var enBase = new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/Resources/Strings.en-US.xaml", UriKind.Absolute)
                };
                this.Resources.MergedDictionaries.Add(enBase);

                if (!string.Equals(uiLang, "en-US", StringComparison.OrdinalIgnoreCase))
                {
                    var rd = new ResourceDictionary();
                    switch (uiLang)
                    {
                        case "pl-PL":
                            rd.Source = new Uri("pack://application:,,,/Resources/Strings.pl-PL.xaml", UriKind.Absolute);
                            break;
                        default:
                            rd = null;
                            break;
                    }
                    if (rd != null)
                    {
                        this.Resources.MergedDictionaries.Add(rd);
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"Failed to load UI language resources: {ex.Message}");
                try
                {
                    var rd = new ResourceDictionary();
                    rd.Source = new Uri("pack://application:,,,/Resources/Strings.en-US.xaml", UriKind.Absolute);
                    this.Resources.MergedDictionaries.Add(rd);
                }
                catch
                {
                    Logger.Log.Error($"Failed to load fallback UI language resources: {ex.Message}");
                }
            }
        }
    }
}
