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
// NOTE: do NOT `using GI_Subtitles.Views;` — MainWindow.xaml.cs declares its own
// Logger class in that namespace, which collides with Common.Logger. View types
// are fully-qualified where needed.

namespace GI_Subtitles
{
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App : Application
    {
        /// <summary>
        /// Process entry point. MUST be the first thing .NET calls — Velopack's
        /// installer/update machinery invokes the exe with hook args like
        /// <c>--veloapp-install</c>, <c>--veloapp-obsoleted</c>,
        /// <c>--veloapp-firstrun</c>, etc., and expects us to short-circuit
        /// *before* any WPF/UI state is materialised. <see cref="VelopackApp.Build"/>
        /// parses those args, runs the matching hook, and either exits the process
        /// (for one-shot modes) or returns and lets us continue with normal startup.
        ///
        /// Declared here because <c>GI-Subtitles.csproj</c> uses
        /// <c>&lt;StartupObject&gt;GI_Subtitles.App&lt;/StartupObject&gt;</c> and
        /// switches <c>App.xaml</c>'s build action to <c>Page</c> so the XAML
        /// toolchain doesn't auto-generate a competing Main.
        /// </summary>
        [STAThread]
        public static void Main(string[] args)
        {
            // Hooks intentionally minimal — all heavy lifting stays in OnStartup.
            // Logger isn't wired up yet at this point (that happens in OnStartup
            // via log4net config), so we don't log from here. If a Velopack hook
            // throws, the exception bubbles up and the installer reports it.
            // A Debug build asked for the end-to-end mode with an unusable folder: quit before anything opens the
            // real profile, rather than start on it.
            if (E2EMode.Refusal != null)
            {
                Console.Error.WriteLine(E2EMode.Refusal);
                Environment.Exit(E2ERefusedExitCode);
            }
            // Uninstall takes the "Start with Windows" entry with it (no logging in a hook: see above).
            // No install of a staged package at launch by Velopack itself: the start's update step installs it, behind its
            // loop guard and the banner's "Remind me later" (StartupUpdate), or the banner does (2026-12-02).
            var velopack = VelopackApp.Build()
                .SetAutoApplyOnStartup(false)
                .OnBeforeUninstallFastCallback(_ => GI_Subtitles.Services.Startup.WindowsStartup.RemoveForUninstall());
            // The E2E mode's app writes nothing outside its data folder, Velopack's shared log included.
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
            // An installer's hook must not wait at a message box: there the exception goes back to the installer.
            catch (Exception ex) when (!(args.Length > 0 && args[0].StartsWith("--veloapp-", StringComparison.OrdinalIgnoreCase)))
            {
                // A damaged library (a power cut leaves empty files) can stop WPF itself: only Windows' own box is left,
                // and no string dictionary. Later failures of the start: EndBrokenStart.
                Console.Error.WriteLine(ex);
                bool polish = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "pl";
                // A file Windows blocks is not damaged: installing again would change nothing.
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

        /// <summary>Held for the whole run; null in the end-to-end mode.</summary>
        private static GI_Subtitles.Services.Startup.SingleInstance _oneCopy;
        private bool _handedOver;

        /// <summary>Exit code when <see cref="E2EMode.Refusal"/> stops a start (Shutdown codes 1-4 are the startup gates and the sign-in).</summary>
        internal const int E2ERefusedExitCode = 5;

        /// <summary>Exit code when Windows blocked one of Kaption's files, after the player was told.</summary>
        internal const int FileBlockedExitCode = 7;

        /// <summary>Exit code of a start that ended on an unexpected error, after the player was told.</summary>
        internal const int StartFailedExitCode = 6;

        /// <summary>
        /// Process-wide licensing service. Constructed in <see cref="OnStartup"/> before
        /// any window ships. MainWindow / SettingsWindow read it directly — it's the
        /// source of truth for "is this install activated?" across the whole app.
        /// </summary>
        public static LicenseService LicenseService { get; private set; }

        /// <summary>Coarse startup progress flag the Dashboard observes while the
        /// initial translation pack is still being fetched on the background thread
        /// kicked off from <see cref="KickOffInitialDictionarySync"/>. Stays
        /// <see cref="InitialStartupStatus.DownloadingTranslations"/> until the task
        /// finishes (success OR failure — the UI must not sit on "Downloading…"
        /// forever if the network is dead).</summary>
        public enum InitialStartupStatus
        {
            /// <summary>Background sync hasn't been started for this process yet.</summary>
            Idle,
            /// <summary>Background sync is in flight — Dashboard shows a "please wait" state.</summary>
            DownloadingTranslations,
            /// <summary>Background sync finished (or was skipped because the account can't download paid packs).</summary>
            Ready,
        }

        /// <summary>Backing field for <see cref="StartupStatus"/>. Stored as an int so
        /// we can mark it <c>volatile</c> — C# doesn't let enum-typed fields use
        /// volatile directly, but enum-int round-trip is lossless. Writes come from
        /// both the UI thread (initial call in <c>OnStartup</c>) and the background
        /// thread (the sync task's <c>finally</c> that flips back to Ready). Without
        /// a memory barrier, a UI-thread reader could see a stale value indefinitely
        /// on architectures with relaxed ordering — volatile gives us the acquire
        /// semantics we need on read.</summary>
        private static volatile int _startupStatus = (int)InitialStartupStatus.Idle;

        /// <summary>Current startup progress state. UI code reads this to gate the
        /// Start button. Always safe to read from any thread.</summary>
        public static InitialStartupStatus StartupStatus => (InitialStartupStatus)_startupStatus;

        /// <summary>Fires on the UI thread whenever <see cref="StartupStatus"/> changes.
        /// SettingsWindow subscribes to refresh the Dashboard button + status badge.</summary>
        public static event EventHandler StartupStatusChanged;

        /// <summary>Handle to the background sync task kicked off from
        /// <see cref="KickOffInitialDictionarySync"/>. Non-null once activation has
        /// completed and a sync has been attempted; null on fresh boots before
        /// activation or when the app started without a license session. MainWindow's
        /// own post-load sync observes this instead of launching a duplicate.
        /// Assigned BEFORE <see cref="SetStartupStatus"/> flips to
        /// DownloadingTranslations so any reader seeing that state is guaranteed to
        /// find a non-null task to await.</summary>
        public static Task InitialSyncTask { get; private set; }

        /// <summary>False when that sync could not ask every source: the subtitle watch then tries again soon.</summary>
        public static bool InitialSyncComplete { get; private set; } = true;

        private static int _translationUpdateRequiresRestart;
        private static string _translationUpdateSummary = string.Empty;

        /// <summary>True when startup replaced language data that had already
        /// been loaded by an earlier Kaption session. The Settings window uses
        /// this to offer a safe restart after the background update completes.</summary>
        public static bool TranslationUpdateRequiresRestart =>
            Volatile.Read(ref _translationUpdateRequiresRestart) != 0;

        public static string TranslationUpdateSummary =>
            Volatile.Read(ref _translationUpdateSummary) ?? string.Empty;

        /// <summary>
        /// The Settings window handled the update it read (<paramref name="handledSummary"/>): the flag is spent. A sync
        /// that published another summary meanwhile keeps its flag.
        /// </summary>
        public static void ClearTranslationUpdateRestart(string handledSummary)
        {
            if (!string.Equals(Volatile.Read(ref _translationUpdateSummary), handledSummary, StringComparison.Ordinal)) return;
            Interlocked.Exchange(ref _translationUpdateRequiresRestart, 0);
            Volatile.Write(ref _translationUpdateSummary, string.Empty);
        }

        /// <summary>
        /// Path to the per-user crash log, written directly (unbuffered) by
        /// the exception handlers below so evidence survives process death.
        /// </summary>
        private static readonly string CrashLogPath = GameDataPaths.CrashLogFile;

        /// <summary>
        /// Write a fatal-crash entry directly to disk without going through log4net
        /// buffering. Used from unhandled-exception paths where the logger itself
        /// may be compromised, and from the migration code (low-frequency).
        /// Safe to call with null/garbage — swallows its own errors.
        ///
        /// Does NOT dedupe — the unhandled-exception handlers route through
        /// <see cref="ReportUnhandledException"/> which deduplicates once
        /// across all sinks. Direct callers (migration logging) write
        /// unconditionally.
        /// </summary>
        private const long CrashLogMaxBytes = 10L * 1024 * 1024; // 10 MB

        private static void WriteCrashLogDirect(string kind, string details)
        {
            WriteCrashLogDirectWithPrefix(kind, details, suppressionPrefix: null);
        }

        private static void WriteCrashLogDirectWithPrefix(string kind, string details, string suppressionPrefix)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(CrashLogPath) ?? ".");

                // Size guard: truncate if the file has grown past the cap.
                // Crash logs are diagnostic, not forensic — a recent tail
                // beats a runaway file.
                try
                {
                    var info = new FileInfo(CrashLogPath);
                    if (info.Exists && info.Length > CrashLogMaxBytes)
                    {
                        File.WriteAllText(CrashLogPath,
                            $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] LOG_RESET: previous file exceeded {CrashLogMaxBytes / (1024 * 1024)} MB, truncated.\n");
                    }
                }
                catch { /* best-effort */ }

                if (!string.IsNullOrEmpty(suppressionPrefix))
                {
                    File.AppendAllText(CrashLogPath,
                        $"\n[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] DEDUPE: {suppressionPrefix}\n");
                }
                File.AppendAllText(CrashLogPath,
                    $"\n[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {kind}: {details}\n");
            }
            catch { /* best-effort — don't let crash logging itself throw */ }
        }

        /// <summary>
        /// Centralised unhandled-exception sink. Routes a single dedupe
        /// decision across all three reporting paths (log4net file appender,
        /// crash.log direct write, Sentry upload) so a repeating exception
        /// can only spam each sink once per dedupe window.
        ///
        /// Pre-CrashSpamGuard, a WPF layout exception that fired on every
        /// Measure pass could write 200 MB of identical stack traces in
        /// seconds across all three sinks. Now: first occurrence writes,
        /// subsequent occurrences within 60 s increment a counter, and the
        /// next distinct exception (or window expiry) flushes the count
        /// as a single "previous entry repeated N more time(s)" prefix.
        /// </summary>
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
                // ReportException below sends the exception itself; this line stays local.
                SentryAppender.LogWithoutForwarding(() => Logger.Log.Error($"{logPrefix}: {details}"));
            }
            catch { /* logger may be torn down */ }

            WriteCrashLogDirectWithPrefix(crashKind, details, suppressionPrefix);

            try { CrashReportingService.ReportException(ex, contextTag: sentryContextTag); }
            catch { /* Sentry ingest failures shouldn't propagate */ }

            FlushLog4Net();
        }

        /// <summary>
        /// Multi-slot dedupe helper for repeating-exception storms. A WPF
        /// layout exception fires on every Measure pass — left unchecked it
        /// can produce hundreds of MB of identical stack traces in seconds
        /// across crash.log + app.log + Sentry uploads. This guard tracks
        /// the last few distinct fingerprints and suppresses re-emission
        /// within a short window, surfacing a "[N more times]" summary when
        /// the next distinct entry comes through.
        ///
        /// Lock-based (a single coarse lock around the small array). Crash
        /// logging is low-frequency by design — a few calls per second at
        /// most — so contention is a non-issue and the simpler design wins
        /// over a lock-free implementation.
        /// </summary>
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

            /// <summary>
            /// Build a stable signature: kind + topmost stack frame (or, if
            /// there's no stack trace, the first 200 chars of <paramref
            /// name="details"/>). Stable enough that the same crash repeating
            /// produces the same fingerprint, distinct enough that two
            /// different crashes don't collide.
            /// </summary>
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

            /// <summary>
            /// Returns true when the caller should write this entry. False
            /// means "duplicate within window — suppress". On true,
            /// <paramref name="suppressionPrefix"/> is non-null when there
            /// are pending suppressed counts to flush before the new line.
            /// </summary>
            public static bool ShouldWrite(string fingerprint, out string suppressionPrefix)
            {
                suppressionPrefix = null;
                if (string.IsNullOrEmpty(fingerprint))
                    return true; // can't dedupe without a key

                DateTime now = DateTime.UtcNow;
                lock (_lock)
                {
                    int oldestIdx = 0;
                    DateTime oldestTime = DateTime.MaxValue;

                    for (int i = 0; i < SlotCount; i++)
                    {
                        if (_slots[i].Fingerprint == fingerprint)
                        {
                            // Existing slot: inside window → suppress.
                            // Outside window → flush count and re-arm.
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

                    // Not in any slot — evict the LRU. If the evicted slot
                    // has pending suppressions, surface them on the new
                    // entry so the count isn't silently lost.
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

        /// <summary>
        /// Force any buffered log4net appenders to flush pending entries to disk.
        /// The file appender is already configured with <c>immediateFlush=true</c>
        /// (see app.config), so this is primarily a safety net for buffering-style
        /// appenders such as the in-memory Logs-tab appender. log4net 2.0.17
        /// doesn't expose a public <c>IFlushable</c> interface, so we only handle
        /// the well-known <see cref="log4net.Appender.BufferingAppenderSkeleton"/>
        /// base type — any derived buffering appenders in our process (there are
        /// none currently, but future additions like AdoNet/Smtp would be covered).
        /// </summary>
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

        /// <summary>
        /// The quit, logged while log4net still runs: the ProcessExit line below comes after log4net's own shutdown
        /// handler and never reaches app.log.
        /// </summary>
        protected override void OnExit(ExitEventArgs e)
        {
            StopAnsweringOtherStarts();
            // A start that was handed over never ran, and app.log belongs to the copy that does.
            if (!_handedOver)
            {
                try { Logger.Log.Info($"=== Application exit: code={e.ApplicationExitCode} ==="); } catch { /* best-effort */ }
            }
            base.OnExit(e);
        }

        /// <summary>
        /// The start itself is <see cref="RunStart"/>. An error that leaves it would reach the dispatcher's handler, which
        /// keeps the process alive with no window and no tray icon: here it is said and the process ends.
        /// </summary>
        protected override void OnStartup(StartupEventArgs e)
        {
            // Suspend WPF's auto-shutdown while the pre-MainWindow dialogs run: each
            // dialog close would take Windows.Count to zero and shut the app down.
            // Restored at the end of RunStart, just before MainWindow is created.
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
            global::Screenshot.DebugLogger.Folder = GameDataPaths.Root;

            // One-shot migration: older builds let users pick CHS as source language
            // but no Chinese PaddleOCR model ships, so it silently fell back to EN.
            // Reset stranded configs so the Translations tab doesn't show a no-pill
            // selection state after the CHS option is removed from the UI.
            try
            {
                if (string.Equals(Config.Get("Input", "EN"), "CHS", StringComparison.OrdinalIgnoreCase))
                {
                    Config.Set("Input", "EN");
                }
            }
            catch { /* best-effort migration */ }

            // Process-lifecycle heartbeat. Correlates user bug reports with log files
            // when multiple instances have run.
            int pid = System.Diagnostics.Process.GetCurrentProcess().Id;
            Logger.Log.Info($"=== Process start: PID={pid}, version={System.Reflection.Assembly.GetExecutingAssembly().GetName().Version} ===");
            // Local log only: tells a "slow start" report on a CPU without AVX2 apart from a real fault.
            try { Logger.Log.Info(GI_Subtitles.Services.Diagnostics.CpuBaseline.DescribeCurrent()); }
            catch (Exception ex) { Logger.Log.Warn($"CPU line skipped: {ex.Message}"); }
            // The PC facts: memory, cores, processor, graphics cards, Windows. Off the UI thread, once.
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
            bool afterDrawingStopped = GI_Subtitles.Services.Startup.StartupArguments.IsAfterDrawingStopped(e.Args);
            if (afterDrawingStopped) Logger.Log.Info("Started again because Windows had stopped drawing the last copy's windows.");
            else if (StartedInTray) Logger.Log.Info("Started with Windows (--tray): the app window stays closed.");
            GI_Subtitles.Core.Runtime.RamDiag.LogCheckpoint("process start");
            GI_Subtitles.Core.Runtime.RamDiag.StartBackgroundMonitor();

            // Loud, unmissable notice when a developer flag is active in a shipped
            // build. DevSkipGameGate bypasses the "target game must be running"
            // gate on every OCR-start path. It exists so contributors can test
            // the pipeline without launching Genshin, not so resellers can fork
            // the binary and ship it without the gate. Logging here means the
            // flag cannot hide silently in a rebrand fork — the warning lands
            // on disk on every boot and reaches crash-reporting correlation.
            try
            {
                if (Config.Get("DevSkipGameGate", false))
                {
                    Logger.Log.Warn("DevSkipGameGate=true — game-running OCR gate is disabled. This is a developer/testing flag; disable it for end-user installs.");
                }
            }
            catch { /* best-effort warn */ }

            // Crash reporting. Reads Config["CrashReportingEnabled"] +
            // Config["SentryDsn"] and starts the Sentry SDK (our kaption-desktop
            // project, EU region) only when both are set. Kept before exception handlers so they can forward
            // unconditionally; the service checks consent internally.
            CrashReportingService.Initialize();

            // Ensure final flush on normal process exit so any trailing logs
            // land on disk AND any queued crash events reach Sentry. Sentry
            // batches events in memory; without a Shutdown() the last crash
            // before a clean quit never actually leaves the machine.
            AppDomain.CurrentDomain.ProcessExit += (s, a) =>
            {
                Logger.Log.Info($"=== Process exit (normal): PID={pid} ===");
                try { CrashReportingService.Shutdown(); } catch { /* best-effort */ }
                FlushLog4Net();
            };

            // Global exception handlers — log, notify user, prevent crash where possible.
            // Each handler writes to BOTH the structured log (via Logger) AND a direct
            // unbuffered crash.log so evidence survives even if log4net state is broken.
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
                // Log to main log first (immediateFlush=true means this lands on disk).
                try { SentryAppender.LogWithoutForwarding(() => Logger.Log.Error($"FATAL unhandled exception (terminating={args.IsTerminating}): {msg}")); } catch { }
                // Then unbuffered direct write — guaranteed even if logger is broken.
                WriteCrashLogDirect(args.IsTerminating ? "FATAL" : "UNHANDLED", msg);
                // Forward to CrashReportingService → Sentry SDK → Sentry (EU).
                // Service checks consent + DSN presence internally; when either
                // is missing it writes a local [CRASH-REPORT:*] log line and
                // returns without touching the network.
                try { CrashReportingService.ReportException(ex, contextTag: args.IsTerminating ? "fatal" : "unhandled", endsApp: args.IsTerminating); } catch { }
                FlushLog4Net();
                if (args.IsTerminating)
                {
                    try
                    {
                        // Branded dialog; pops up at the top of the screen so
                        // the user sees it even if Kaption's own windows are
                        // already being torn down by the OS. The technical
                        // details sit behind an expander so ordinary users
                        // aren't greeted with a stack trace.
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
                    // The overlay window sets up the tray icon and the app window as it loads: without them nothing is left to click.
                    args.Handled = true;
                    _mainWindowLoading = false;
                    EndBrokenStart(args.Exception);
                    return;
                }
                if (!TryHandleFileBlock(args.Exception, requireLibraryLoad: true))
                    ReportUnhandledException("UI", "Unhandled UI exception", args.Exception, "ui");
                args.Handled = true; // Prevent crash — log and continue
            };
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (s, args) =>
            {
                // A failed attempt can be collected after the active reader has already recovered.
                ReportUnhandledException("TASK", "Unobserved task exception", args.Exception, "task");
                args.SetObserved(); // Prevent crash
            };

            Directory.SetCurrentDirectory(AppContext.BaseDirectory);
            if (E2EMode.IsActive)
                Logger.Log.Warn($"E2E mode: data in {GameDataPaths.Root}; sign-in, first-run windows and the startup sync are skipped.");

            // Register in-memory log appender for the Logs tab
            Logger.RegisterInMemoryAppender();

            // Bridge log4net → Sentry. Every Logger.Log.Error /
            // Fatal call site is now automatically forwarded — including
            // exceptions swallowed in local try/catch blocks (e.g.
            // INotifyIcon.ChooseRegion) that previously never reached the
            // dashboard. Consent is checked per-Append against
            // CrashReportingService.IsEnabled, so the appender no-ops when
            // the user opted out. Must come AFTER CrashReportingService.Initialize.
            Logger.RegisterSentryAppender();

#if DEBUG
            // Debug builds: bump root level to DEBUG unconditionally so every
            // Logger.Log.Debug(...) call lands in app.log + the in-memory
            // Logs tab. Runs BEFORE ApplyConfiguredLevel so a Config.LogLevel
            // override (e.g. WARN while chasing one signal) still wins —
            // this is only the debug-build default, not a hard-code.
            {
                var repo = (log4net.Repository.Hierarchy.Hierarchy)log4net.LogManager.GetRepository();
                repo.Root.Level = log4net.Core.Level.Debug;
                repo.RaiseConfigurationChanged(System.EventArgs.Empty);
                Logger.Log.Info("Logger: DEBUG build — root level defaulted to DEBUG (Config.LogLevel still overrides).");
            }
#endif

            // Honour a user-set Config.LogLevel override (default is INFO
            // from app.config; advanced users can set DEBUG for diagnosis
            // without editing the bundled config file).
            Logger.ApplyConfiguredLevel();

            // Updates come first (owner, 2026-12-02): ask the feed now, in the background, while the start sets up;
            // RunEarly below waits for the answer before anything that can stop a start.
            try
            {
                _startupUpdate = CreateStartupUpdate();
                _startupUpdate.BeginCheck();
            }
            catch (Exception ex) { Logger.Log.Warn($"Update at start: could not set up: {ex.Message}"); }

            // Versioned Config.json migrations. Runs once per install
            // per version tick — safe to call on every launch, the
            // ConfigMigrationVersion pointer makes repeat runs a no-op.
            // Keep this AFTER logger setup so migration log lines land
            // in app.log, and BEFORE any UI component reads settings.
            GI_Subtitles.Core.Config.ConfigMigrations.RunAll();

            // Load UI language resources before MainWindow is created
            LoadUILanguageResources();

            // Palette before the first window (EULA/onboarding included): Auto follows Windows, dark otherwise.
            GI_Subtitles.Themes.ThemeService.Initialize();

            // A newer version is downloaded, applied and started before any window below can stop this start, so a
            // release can always repair a start that fails. Every failure here is a Warn and the start goes on.
            // Not after a drawing fault: a game is probably on, and its subtitles should not wait for a download.
            if (!afterDrawingStopped && RunStartupUpdateEarly() == GI_Subtitles.Services.Update.StartupUpdateOutcome.Restarting)
            {
                // Velopack has already ended the process inside the call; this only runs if it returned.
                Shutdown(0);
                return;
            }

            // Smart App Control (Windows 11) or an antivirus blocks a file Kaption needs: say so now, before setup and sign-in.
            if ((GI_Subtitles.Services.Startup.AppControlBlock.FindBlockedReference(typeof(App).Assembly)
                 ?? GI_Subtitles.Services.Startup.AppControlBlock.FindBlockedLibrary()) is Exception blocked)
            {
                _blockNotice.TryHandle(blocked, QuitBecauseWindowsBlockedAFile);
                return;
            }

            // Config.json was there but held at this start: without a word the player would meet setup and the licence
            // again and think their settings were gone. Nothing is saved this run, so a restart gets them back.
            if (!E2EMode.IsActive && Config.SettingsUnreadable && CloseBecauseSettingsAreHeld())
            {
                EndFailedStart(5);
                return;
            }

            // ── First run: one setup window (language + licence → game → sign-in → key + pack → done). ──
            // It records the same acceptance, activation and key as the windows below, which then pass instantly.
            // E2E mode (Debug builds only): no sign-in, licence or setup windows; the suite checks the shell signed out.
            if (!E2EMode.IsActive && GI_Subtitles.Views.Shell.OnboardingFlow.IsFirstRunNeeded())
            {
                int setupExit = RunFirstRunSetup();
                if (setupExit != 0)
                {
                    EndFailedStart(setupExit);
                    return;
                }
            }

            // ── First-run legal acceptance (Step -1 in the install experience) ──
            // Velopack's installer is silent by design (delta updates reuse the
            // same bootstrapper, we don't want to re-ask on every patch). So
            // the EULA + Privacy Policy acceptance lives here, gated on a
            // version integer — bump EulaAcceptanceWindow.CurrentEulaVersion
            // when the text meaningfully changes and every user sees the
            // prompt again. This also rolls the crash-reporting opt-in into
            // the same dialog so we don't ask twice on a fresh install.
            if (!E2EMode.IsActive && !EnsureEulaAccepted())
            {
                EndFailedStart(2);
                return;
            }

            // ── Licensing gate (Step 0 in the install experience) ────────────
            // Must run BEFORE MainWindow shows. Without a sign-in on this PC, or
            // with one the server refuses, block the main UI behind the
            // LoginWindow until they sign in (or quit).
            if (!E2EMode.IsActive && !EnsureActivated())
            {
                // User quit instead of signing in. Exit cleanly with non-zero
                // code so any parent process (installer, launcher) can tell the
                // app didn't start normally.
                EndFailedStart(1);
                return;
            }

            // A profile that never answered the crash-report question, or answered an older text, is asked by the
            // privacy question from the main window once it is in front (SettingsWindow.PcCheck.cs), never here before
            // it: a start with Windows into the tray or a running game must not get a modal.

            SetCrashReportId();

            // Per-device file-protection secret: foreground blocking fetch.
            // ServerKeyFileProtectionService is the only encryption path in
            // the source-available release — it depends on a 32-byte secret
            // issued per-device by /api/app/file-protection-key. We MUST
            // have one before any consumer of FileProtectionFactory is
            // constructed (matcher load, dictionary sync, settings window).
            //
            // If the user has cached one from a previous launch, this is an
            // instant no-op. Otherwise a modal "Preparing translations…"
            // dialog runs the fetch with 3 retries; failure shows Retry/Quit.
            //
            // We also wipe any leftover v1/v3 .gisub files (encrypted under
            // the retired AppSecret scheme) so the next sync re-encrypts
            // them under the per-device key.
            if (!E2EMode.IsActive && !EnsureFileProtectionSecret())
            {
                EndFailedStart(3);
                return;
            }
            if (!E2EMode.IsActive) StartLicenseWatch();
            if (InitialSyncTask == null && !E2EMode.IsActive) WipeLegacyProtectedCacheFiles(); // the first-run setup already did

            // Kick off the first dictionary sync BEFORE MainWindow materialises so
            // the network round-trip runs in parallel with WPF window construction
            // and the OCR engine load. Previously the sync lived inside
            // MainWindow_Loaded behind a 10-second settle delay — meaning a user
            // on a fresh install could click Start before any Polish pack had
            // touched disk, and the matcher silently came up empty. Setting
            // StartupStatus to DownloadingTranslations here lets the Dashboard
            // render a "please wait" state the moment SettingsWindow shows.
            // The first-run setup has already run (and awaited) it.
            if (InitialSyncTask == null && !E2EMode.IsActive) KickOffInitialDictionarySync();

            // Hand lifetime back to WPF's default. Just flipping the mode
            // doesn't trigger a shutdown — that only happens on a Window-close
            // event. Our pre-MainWindow dialogs are already closed, so this is
            // safe. From here on, closing MainWindow (created below) will exit
            // the app normally.
            try
            {
                ShutdownMode = ShutdownMode.OnLastWindowClose;
            }
            catch (InvalidOperationException)
            {
                // The setter throws once Shutdown() has been called (session end, or a
                // declined re-login during a dialog); Application.IsShuttingDown is internal.
                Logger.Log.Info("Startup: shutdown already in progress, MainWindow not created.");
                return;
            }

            base.OnStartup(e);

            // Created here, not via StartupUri: WPF loads StartupUri after OnStartup
            // returns even when a startup dialog has already shut the app down.
            var main = new Views.MainWindow();
            MainWindow = main;
            if (E2EMode.IsActive)
            {
                // UI Automation drives the windows; keys and clicks from someone using the PC are dropped, focus stays theirs.
                main.ShowActivated = false;
                System.Windows.Input.InputManager.Current.PreProcessInput += E2EMode.DropDesktopInput;
                // The suite quits the way the tray's Quit does (Application.Shutdown); the tray menu is not automatable.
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

        /// <summary>True from showing the main window until its load handler has finished.</summary>
        private bool _mainWindowLoading;

        /// <summary>Kaption is closing or restarting: another start waits for it to end instead of being sent here.</summary>
        internal static void StopAnsweringOtherStarts() => _oneCopy?.Dispose();

        /// <summary>False when this start must end here: another copy runs and has shown its window, or cannot be reached.</summary>
        private bool ClaimOneCopy(string[] args)
        {
            if (E2EMode.OneCopyName is not { } name) return true;
            string onlyThisBuild = E2EMode.IsActive ? Environment.ProcessPath : null;
            _oneCopy = new GI_Subtitles.Services.Startup.SingleInstance(name,
                showWindow: answer => Dispatcher.BeginInvoke(new Action(() =>
                {
                    answer();
                    ShowForAnotherStart();
                })),
                otherCopies: () => GI_Subtitles.Services.Startup.SingleInstance.OtherCopies(
                    Path.GetFileNameWithoutExtension(Environment.ProcessPath), onlyThisBuild));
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

        /// <summary>The player started Kaption again: whatever it has open comes to the front, else the Start page.</summary>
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
            // While a dialog runs (setup, sign-in, a question), the app window behind it takes no clicks.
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

        /// <summary>What happens when Windows stops drawing this copy's windows; set first thing in OnStartup.</summary>
        private GI_Subtitles.Services.Startup.DrawingRecovery _drawing;

        /// <summary>How long this copy may take to close before it is ended; the new one waits 15 s for it (SingleInstance).</summary>
        private static readonly TimeSpan CloseAfterDrawingStopped = TimeSpan.FromSeconds(10);

        /// <summary>Starts a new copy and closes this one, whose windows can no longer show anything. Settings are on disk already.</summary>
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

        /// <summary>The player asked for a new copy: a click on the tray notice, or Kaption started by hand.</summary>
        private static void RestartAfterDrawingStopped()
        {
            // No new copy (memory is full, say): this one keeps its tray icon for another try. Relaunch logs why.
            if (!Views.AppRestartPrompt.Relaunch(GI_Subtitles.Services.Startup.StartupArguments.Restarted)) return;
            StopAnsweringOtherStarts();
            EndIfStillOpen();
            Current?.Shutdown(0);
        }

        /// <summary>A window that fails while it closes must not keep this copy, and the old line on the game, alive.</summary>
        private static void EndIfStillOpen() => new Thread(() =>
        {
            Thread.Sleep(CloseAfterDrawingStopped);
            Environment.Exit(0);
        }) { IsBackground = true, Name = "Kaption close after a drawing fault" }.Start();

        /// <summary>It happened again, or the new copy could not be started: this one stays and the tray says what to do.</summary>
        private void SayDrawingStopped(Exception error)
        {
            ReportDrawingStopped(error, "not starting again by itself", "drawing-stopped", endsApp: false);
            // Not inside the handler of the fault: what is below touches windows.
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
                // Still starting: there is nothing to click, and a dialog of ours would be empty.
                PlainMessageBox(IntPtr.Zero,
                    L("Dialog_DrawingStopped_Body", "Windows can't draw Kaption's windows right now. Restart your PC, then start Kaption again."),
                    L("Dialog_StartFailed_Title", "Kaption couldn't start"), 0x10 /* MB_ICONERROR */);
                EndFailedStart(StartFailedExitCode);
            }));
        }

        private static void ReportDrawingStopped(Exception error, string answer, string tag, bool endsApp)
        {
            Logger.Log.Warn($"Windows stopped drawing Kaption's windows: {answer}.");
            // One event per fault: whether the new copy draws, or meets it again, is what the two tags tell apart.
            try { CrashReportingService.ReportException(error, contextTag: tag, endsApp: endsApp); } catch { /* best-effort */ }
        }

        /// <summary>The player has the app window open and no game in front: a new copy opens it again.</summary>
        private bool AppWindowInUse() =>
            Windows.OfType<Views.SettingsWindow>().Any(w => w.IsVisible) && !GI_Subtitles.Services.Guess.GuessNoticeGate.AnyGameInFront();

        private static bool TakesInput(Window window) =>
            window.IsVisible && window is not Views.MainWindow
            && IsWindowEnabled(new System.Windows.Interop.WindowInteropHelper(window).Handle);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool IsWindowEnabled(IntPtr window);

        /// <summary>
        /// Show the legal acceptance window if the user hasn't accepted the
        /// current <see cref="Views.EulaAcceptanceWindow.CurrentEulaVersion"/>.
        /// Returns true when the app may proceed, false when the user declined.
        ///
        /// Safe to call before LicenseService exists — the dialog is stateless
        /// and only touches Config. If anything goes wrong constructing or
        /// showing the window we log and fall through to the "not accepted"
        /// path; the user will see the dialog again next launch, which is
        /// better than silently bypassing a legal gate.
        /// </summary>
        private bool EnsureEulaAccepted()
        {
            try
            {
                if (Views.EulaAcceptanceWindow.IsAcceptanceCurrent())
                {
                    // Common path on every launch after the first.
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
                // Don't let a buggy prompt let us through without consent —
                // fail closed.
                try
                {
                    GI_Subtitles.Views.ModernDialog.Error(
                        owner: null,
                        title: L("Dialog_StartFailed_Title", "Kaption couldn't start"),
                        body: L("Dialog_StartFailed_Welcome_Body", "We couldn't show the welcome screen. Reinstall Kaption or write to us at contact@kaption.one."),
                        technicalDetails: ex.ToString());
                }
                catch { /* best effort */ }
                return false;
            }
        }

        /// <summary>
        /// Ensure the app has a valid license session before MainWindow runs.
        /// Returns true if the app is activated (existing or freshly), false if the
        /// user declined to sign in. Never throws — licensing failures are logged
        /// and surfaced via the LoginWindow UI.
        /// </summary>
        private bool EnsureActivated()
        {
            try
            {
                LicenseService ??= new LicenseService();
            }
            catch (Exception ex)
            {
                // Should be impossible — LicenseService ctor swallows load failures.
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
                // Past its days or a clock that moved: the server decides, it renews a sign-in of any age. Off this thread,
                // because nothing here pumps the dispatcher yet.
                bool active = Task.Run(() => LicenseService.ConfirmSessionAsync(SessionAnswerLimit)).GetAwaiter().GetResult();
                Logger.Log.Info($"Activation check: asked the server about an old session (active={active}, refused={LicenseService.IsSignedOut}).");
                // No answer: Kaption opens and Start says why subtitles wait; the heartbeat asks again.
                if (!LicenseService.IsSignedOut) return true;
            }
            Logger.Log.Info("Activation check: need sign-in.");
            return ShowSignInAtStart();
        }

        /// <summary>How long a start or a click waits for the server's word on a stored sign-in.</summary>
        internal static readonly TimeSpan SessionAnswerLimit = TimeSpan.FromSeconds(5);
        /// <summary>How long a quiet fetch of the file key may take: its three tries of 10 s and the waits between.</summary>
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

        /// <summary>
        /// The background heartbeat and what follows a change of the sign-in, once the start-up gates are through: during the file-key
        /// gate a heartbeat 401 would open a second sign-in next to the gate's own (2026-12-02).
        /// </summary>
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

        /// <summary>The sign-in window before the app is up; false when the player closed it or it failed to open.</summary>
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

        /// <summary>
        /// Set <see cref="StartupStatus"/> and marshal the change event onto the UI
        /// thread. Safe to call from anywhere. Uses <c>Interlocked.Exchange</c> so
        /// the "did it actually change" check is atomic relative to other writers —
        /// without it, two background threads racing to flip to Ready could both
        /// fire the event (harmless but wasteful). Subscribers run via the WPF
        /// dispatcher so they never see a half-updated state.
        /// </summary>
        private static void SetStartupStatus(InitialStartupStatus next)
        {
            int prev = Interlocked.Exchange(ref _startupStatus, (int)next);
            if (prev == (int)next) return; // already in this state — no event needed

            var app = Current;
            if (app == null)
            {
                try { StartupStatusChanged?.Invoke(null, EventArgs.Empty); } catch { /* subscriber bug — not ours */ }
                return;
            }

            if (app.Dispatcher.CheckAccess())
            {
                try { StartupStatusChanged?.Invoke(null, EventArgs.Empty); } catch { /* subscriber bug — not ours */ }
            }
            else
            {
                try { app.Dispatcher.BeginInvoke((Action)(() => StartupStatusChanged?.Invoke(null, EventArgs.Empty))); }
                catch (Exception ex) { Logger.Log.Warn($"StartupStatusChanged marshal failed: {ex.Message}"); }
            }
        }

        /// <summary>
        /// Serializes <see cref="KickOffInitialDictionarySync"/> against itself so
        /// a re-activation race (session revoked + re-login fires OnActivationStateChanged
        /// while an older sync is still in flight) can't end up with two overlapping
        /// syncs fighting over the manifest file. The re-entrancy check is
        /// cheap — just CAS the flag. The field is also the place where we
        /// latch the "a sync has ever been attempted" state.
        /// </summary>
        private static int _initialSyncInFlight; // 0 = idle, 1 = running

        /// <summary>
        /// Foreground blocking fetch of the per-device file-protection secret.
        /// Returns true if a usable secret is available (already cached, or
        /// freshly fetched), false if the user chose to quit. The factory
        /// in <see cref="FileProtectionFactory.Create"/> throws if no secret
        /// is provisioned, so this gate must not be skipped before any
        /// encryption consumer is built.
        ///
        /// Fast paths (no UI):
        ///   * No activation yet → return false; activation gate ran before
        ///     this and would have exited already, so this is defensive.
        ///   * Activation already has a secret → return true; past its date
        ///     StartLicenseWatch renews it without a window.
        ///   * No DeviceSessionJwt to authenticate the call → return false
        ///     (re-login on next launch).
        ///
        /// Slow path: show <see cref="FileProtectionBootstrapWindow"/> as
        /// modal pre-MainWindow dialog. The window owns the retry loop,
        /// progress UI, and Retry/Quit buttons; it returns DialogResult=true
        /// on success, false on user quit.
        /// </summary>
        /// <summary>
        /// The first-run setup window. Returns the old chain's exit codes when it is closed early (2 licence
        /// declined, 1 not signed in, 3 no file key), 0 when the app may start.
        /// </summary>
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

        /// <summary>
        /// True when this process was started with <c>--tray</c> ("Start with Windows"): the tray icon and the overlay
        /// come up, the app window stays closed until the player opens it. Start-up gates and windows that need an
        /// answer (sign-in, setup) still show.
        /// </summary>
        internal static bool StartedInTray { get; private set; }

        /// <summary>Where the first-run setup asked to land (Start or Characters); MainWindow reads it once.</summary>
        internal static Views.OnboardingWindow.Outcome FirstRunOutcome { get; set; }

        private bool EnsureFileProtectionSecret()
        {
            // The first try may meet a stored sign-in the server refuses (a token past its 30 days, a revoked device): the
            // key window forgets it and closes, the sign-in opens here, and a second try uses the new session. Before
            // 2026-12-02 the window said "restart to sign in" and every restart loaded the same refused token.
            bool? outcome = EnsureFileProtectionSecretOnce(closeWhenRefused: true);
            if (outcome.HasValue) return outcome.Value;
            Logger.Log.Warn("EnsureFileProtectionSecret: the server refused the stored sign-in; opening the sign-in.");
            if (!ShowSignInAtStart()) return false;
            return EnsureFileProtectionSecretOnce(closeWhenRefused: false) == true;
        }

        /// <summary>One try; null only with <paramref name="closeWhenRefused"/>, when the server refused the session.</summary>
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

                // Verify the secret actually landed — robust against the
                // bootstrap returning success-but-not-persisted (e.g., disk
                // save failure that LicenseService.SetFileProtectionSecret
                // logs as Warn but reports as success). The factory throws
                // on missing secret, which produces an opaque crash on
                // SettingsWindow ctor — surface it loudly here instead.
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

        /// <summary>
        /// Sweep the user's <c>%APPDATA%\Kaption</c> tree for legacy-format
        /// <c>.gisub</c> files (v1 = retired CBC AppSecret, v3 = retired CTR
        /// AppSecret) and delete them. Files written under the new server-key
        /// scheme (v2) are kept.
        ///
        /// Why we delete instead of re-encrypt: the v1/v3 AppSecret-based
        /// scheme is retired and there is no remaining code path that can
        /// decrypt files written under it. The cache rebuilds itself on
        /// next sync — translation packs re-download from R2, matcher
        /// blobs rebuild from the dialogue graph. One-time cost on the
        /// first launch of the source-available release; ~30 s of disk
        /// I/O + a download.
        ///
        /// Idempotent — a launch where every file is already v2 is a fast
        /// directory walk with no deletes. Best-effort: any IO failure logs
        /// a warning and the rest of OnStartup continues.
        /// </summary>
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
                        bool isV3 = false;
                        try { isV3 = GI_Subtitles.Services.Security.ProtectedFileFormatV3.HasV3Header(path); }
                        catch { /* fall through; non-v3 magic is fine */ }

                        if (isV3)
                        {
                            File.Delete(path);
                            deleted++;
                            continue;
                        }

                        byte version = GI_Subtitles.Services.Security.ProtectedFileFormat.PeekFormatVersion(path);
                        if (version == GI_Subtitles.Services.Security.ProtectedFileFormat.HeaderVersion1Legacy)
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

        /// <summary>
        /// Resolve the default output (target) language for the initial sync. Today
        /// (v2.0, EN→PL) we always use Polish. If/when more target languages ship,
        /// the Setup Wizard writes <c>Config["Output"]</c> explicitly, so this
        /// fallback is only relevant for the gap between install and wizard
        /// completion. Keeping the hardcoded "PL" behind a helper makes the
        /// eventual swap (e.g. to OS-locale detection) a one-line change rather
        /// than a grep-and-replace across the codebase.
        /// </summary>
        private static string ResolveInitialOutputLanguage()
        {
            // `Config.Get("Output", "PL") ?? "PL"` matches the pattern used across
            // MainWindow + SettingsWindow: empty-string keys would otherwise slip
            // past the default-value parameter and make SyncAsync no-op.
            return Config.Get("Output", "PL") ?? "PL";
        }

        /// <summary>
        /// Check public game data and sync the licensed dictionary on a background
        /// thread so the network round-trips run alongside window construction.
        /// <see cref="StartupStatus"/> goes to
        /// <see cref="InitialStartupStatus.DownloadingTranslations"/> on entry and
        /// back to <see cref="InitialStartupStatus.Ready"/> on any exit path
        /// (success, skip, or failure) so the UI never sticks on "Downloading…"
        /// if the network is flaky. Safe to call again after a re-activation —
        /// an in-flight sync short-circuits the new call.
        /// </summary>
        /// <param name="beforeAnyPackLoad">The first-run setup's sync: nothing in this process has loaded a pack yet and the
        /// matcher waits for this task (SettingsWindow.Load), so a pack it replaces needs no restart, even when the
        /// player left the setup while the download still ran.</param>
        private static void KickOffInitialDictionarySync(bool beforeAnyPackLoad = false)
        {
            // Single-flight: if an earlier sync is still running, leave it alone.
            // Re-activation (session revoked → re-login) hits this path; we'd
            // rather let the original sync finish and pick up the new entitlements
            // on the next relaunch than risk overlapping writes to the manifest.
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

                // Assign the task BEFORE flipping the status flag so any reader
                // that observes DownloadingTranslations is guaranteed to find a
                // non-null InitialSyncTask to await. (Publish-then-announce.)
                var startSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var task = Task.Run(async () =>
                {
                    // Do not let a very fast no-op/error path reach Ready before
                    // InitialSyncTask and DownloadingTranslations are published.
                    await startSignal.Task.ConfigureAwait(false);
                    InitialSyncComplete = false;
                    try
                    {
                        // Startup is the one place where we deliberately bypass the
                        // six-hour throttle. Conditional GET keeps an unchanged launch
                        // cheap while still discovering a language update immediately.
                        var refresh = await GI_Subtitles.Services.Translation.SubtitleRefresh.RunAsync(
                            license, game, inputLang, outputLang, force: true, CancellationToken.None).ConfigureAwait(false);
                        InitialSyncComplete = refresh.Complete;
                        var updatedExisting = refresh.Updated.Select(u => $"{u.Game}/{u.Language}").Distinct(StringComparer.OrdinalIgnoreCase).ToList();

                        if (updatedExisting.Count > 0 && beforeAnyPackLoad)
                        {
                            // Decided before Ready below, so the startup restart prompt never sees a flag it should not.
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
                        // Don't let a failed sync block startup — users can still
                        // use whatever's already in the local cache, and the
                        // subtitle watch tries again in a few minutes.
                        Logger.Log.Warn($"InitialDictionarySync failed (non-fatal): {ex.Message}");
                    }
                    finally
                    {
                        // Clear the in-flight flag BEFORE flipping the public
                        // status — that way a subscriber that immediately calls
                        // KickOffInitialDictionarySync from its handler (e.g. to
                        // force a re-sync on network reconnect) won't trip the
                        // single-flight guard.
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

        /// <summary>A sign-in made while Kaption runs has not looked for new packs yet. UI thread.</summary>
        private bool _syncOwed;

        /// <summary>
        /// The sign-in changed while Kaption runs. Never closes the app and never opens a window: a sign-in that is gone
        /// stops reading, and Start and one tray notice say so. A new one goes on where the old one stopped.
        /// </summary>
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
                    _syncOwed = true;
                    SetCrashReportId();
                    LicenseService.StartHeartbeatTimer();
                }
                main?.OnSessionRefreshed();
                // Before the sync: a new sign-in has no key yet, and the packs it downloads are sealed with it. A key that
                // comes only with a later heartbeat still starts the sync.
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

        // The reader has already yielded to this dispatcher and checked its generation.
        // Claim and show now so a queued reset cannot slip in before a second UI operation.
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

        /// <summary>The start's update step (<see cref="GI_Subtitles.Services.Update.StartupUpdate"/>); set first thing in OnStartup.</summary>
        private GI_Subtitles.Services.Update.StartupUpdate _startupUpdate;

        private static GI_Subtitles.Services.Update.StartupUpdate CreateStartupUpdate() => new(
            new GI_Subtitles.Services.Update.UpdateService(),
            new GI_Subtitles.Services.Update.UpdateAttemptStore(
                Path.Combine(GameDataPaths.Root, GI_Subtitles.Services.Update.UpdateAttemptStore.FileName)),
            new Views.StartupUpdateWindowUi(),
            System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(),
            GI_Subtitles.Services.Update.StartupUpdateOptions.Default,
            enabled: !E2EMode.IsActive);

        /// <summary>The early step; whatever goes wrong in it, the start goes on.</summary>
        private GI_Subtitles.Services.Update.StartupUpdateOutcome RunStartupUpdateEarly()
        {
            try { return _startupUpdate?.RunEarly(UpdateRestartArgs) ?? GI_Subtitles.Services.Update.StartupUpdateOutcome.NotRun; }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Update at start: {ex.Message}; the start goes on.");
                return GI_Subtitles.Services.Update.StartupUpdateOutcome.NotRun;
            }
        }

        /// <summary>What the updated app starts with: only <c>--tray</c>, when this start had it (never Velopack's hook args).</summary>
        private static string[] UpdateRestartArgs =>
            StartedInTray ? new[] { GI_Subtitles.Services.Startup.StartupArguments.Tray } : null;

        /// <summary>
        /// Every start that ends on a failed gate ends here: one more look for the release that repairs it (when the
        /// early step got no answer), then the exit code. Not for 2 (the licence declined: the player chose to leave and a
        /// restart would ask again), and not once Windows has begun shutting the app down.
        /// </summary>
        private void EndFailedStart(int code)
        {
            // "Try once more", says the dialog: that click must wait for this copy to end, not be told that Kaption runs.
            StopAnsweringOtherStarts();
            if (code != 2 && TryUseExplicitShutdown())
            {
                try { _startupUpdate?.RepairBeforeExit(UpdateRestartArgs); }
                catch (Exception ex) { Logger.Log.Warn($"Update at a failed start: {ex.Message}"); }
            }
            Shutdown(code);
        }

        /// <summary>
        /// The start ran into an error nothing expected: report it, tell the player, look for a release that repairs it,
        /// quit. Every step is on its own, since a missing or damaged file can break any of them.
        /// </summary>
        private void EndBrokenStart(Exception ex)
        {
            if (!TryUseExplicitShutdown())
            {
                // Windows is closing the app under the start: nothing to say to the player.
                try { Logger.Log.Info($"Startup: stopped by the shutdown ({ex.GetType().Name})."); } catch { /* best-effort */ }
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
                try { MessageBox.Show(body, title, MessageBoxButton.OK, MessageBoxImage.Error); } catch { /* best effort */ }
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

        /// <summary>Asks whether to close and start again (true) or carry on with default settings that are not saved.</summary>
        private static bool CloseBecauseSettingsAreHeld()
        {
            try
            {
                // OnStartup set ShutdownMode to OnExplicitShutdown, so closing this window does not end the app.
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

        /// <summary>"pl-PL" when Windows shows its UI in Polish; never throws.</summary>
        internal static string WindowsDisplayLanguage()
        {
            try { return new CultureInfo(GetUserDefaultUILanguage()).Name; }
            catch { return CultureInfo.InstalledUICulture.Name; }
        }

        /// <summary>The string in the UI language, or the English fallback before the dictionaries load (crash
        /// handler) or when the lookup itself fails.</summary>
        private static string L(string key, string fallback)
        {
            try { return Current?.TryFindResource(key) as string ?? fallback; }
            catch { return fallback; }
        }

        /// <summary>
        /// Load UI language resources based on Config["UILang"] before any UI components are created
        /// </summary>
        private void LoadUILanguageResources()
        {
            try
            {
                // Polish or English: a value from an older build (zh-CN, ja-JP) or a hand edit reads as English.
                string uiLang = GI_Subtitles.Views.Shell.UiLanguage.Normalize(Config.Get("UILang", "en-US"));
                var culture = new CultureInfo(uiLang);
                CultureInfo.DefaultThreadCurrentCulture = culture;
                CultureInfo.DefaultThreadCurrentUICulture = culture;

                // Remove the default string dictionary App.xaml merges (English); the en-US base and the
                // chosen overlay are added below in the order the lookup needs.
                var defaultRd = this.Resources.MergedDictionaries
                    .FirstOrDefault(d => d.Source != null && d.Source.OriginalString.Contains("Resources/Strings"));
                if (defaultRd != null)
                {
                    this.Resources.MergedDictionaries.Remove(defaultRd);
                }

                // First-launch auto-detection: if the user hasn't chosen a UI language yet
                // AND the OS locale is Polish, default to pl-PL. User can change later in
                // Settings. We detect "not saved" by calling Get<string> without a default —
                // it returns null for absent keys. After this runs once, UILang is persisted.
                string savedUiLang = Config.Get<string>("UILang");
                if (string.IsNullOrEmpty(savedUiLang))
                {
                    // The Windows display language itself: CurrentUICulture was already overwritten above.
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

                // Load en-US as the BASE dictionary first so that any key missing from the
                // selected locale cleanly falls back to English instead of surfacing the
                // raw resource key in the UI. WPF walks MergedDictionaries in reverse
                // order for lookups, so whatever we add next wins over en-US whenever the
                // key is defined. This matters most for pl-PL (first non-en locale shipped
                // on the v2.0 timeline — not every string lands in the initial drop).
                var enBase = new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/Resources/Strings.en-US.xaml", UriKind.Absolute)
                };
                this.Resources.MergedDictionaries.Add(enBase);

                // Only overlay a second dictionary when the requested culture differs from
                // en-US. Duplicating the same dictionary would just waste memory.
                if (!string.Equals(uiLang, "en-US", StringComparison.OrdinalIgnoreCase))
                {
                    var rd = new ResourceDictionary();
                    switch (uiLang)
                    {
                        case "pl-PL":
                            rd.Source = new Uri("pack://application:,,,/Resources/Strings.pl-PL.xaml", UriKind.Absolute);
                            break;
                        default:
                            // Unknown culture — keep only en-US base.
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
                    // en-US is the maintained source of truth — safest fallback.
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
