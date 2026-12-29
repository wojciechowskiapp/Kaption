using OpenCvSharp;
using OpenCvSharp.Extensions;
using PaddleOCRSharp;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Path = System.IO.Path;
using GI_Subtitles.Services.Capture;
using GI_Subtitles.Services.Hints;
using System.Reflection;
using System.Threading.Tasks;
using System.Net;
using System.Diagnostics;
using System.Net.Http;
using GI_Subtitles.Core.Cache;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Core.Pooling;
using GI_Subtitles.Core.Runtime;
using GI_Subtitles.Core.UI;
using GI_Subtitles.Models;
using GI_Subtitles.Services.OCR;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Services.QuickTranslate;
using GI_Subtitles.Services.Translation;
using GI_Subtitles.Services.Usage;
using System.Globalization;
using GI_Subtitles.Common;
using GI_Subtitles.Services.Rendering;
using static GI_Subtitles.Core.Config.Config;
using System.Windows.Threading;
// Explicit alias: PaddleOCRSharp also exports a `Logger`, so a bare `Logger` is ambiguous here.
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    // GI_Subtitles.Views.Logger used to be declared here: a second static
    // Logger wrapping the SAME log4net logger name as
    // GI_Subtitles.Common.Logger. Because it sat in this namespace it won
    // name resolution over the Common one for every file under Views/, so
    // the two drifted apart silently — anything added to Common.Logger was
    // invisible here. Removed; all ten Views files already carry
    // `using GI_Subtitles.Common;` and now resolve to the single class.

    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>
    public partial class MainWindow : System.Windows.Window
    {
        /// <summary>
        /// Resource-lookup helper used by MainWindow-scoped ModernDialog calls
        /// so the Polish translations kick in when Strings.pl-PL.xaml is
        /// active. The English fallback keeps call sites safe if a key is
        /// missing at runtime.
        /// </summary>
        private static string LocalizedString(string key, string fallback)
            => System.Windows.Application.Current?.TryFindResource(key) as string ?? fallback;

        private static int OCR_TIMER = 0;
        private static int UI_TIMER = 0;
        private Mat _lastBinaryFrame = null;       // last frame for stability check
        private Mat _lastOcrBinaryFrame = null;    // frame at last OCR for subtitle-change check
        private volatile bool _isOcrRunning = false;
        private readonly OcrMemoryBackoff _ocrMemoryBackoff = new();
        private volatile bool _engineReady = false;
        private int _engineInitGeneration;
        private const int OcrInferenceTimeoutSeconds = 15;
        // Consecutive-timeout and rolling-window triggers both live in the
        // policy object so the escalation rule is testable without a window.
        private readonly GI_Subtitles.Services.OCR.OcrRecoveryPolicy _ocrRecoveryPolicy =
            new GI_Subtitles.Services.OCR.OcrRecoveryPolicy();
        private int _runtimeOcrRecoveryLevel;
        private int _runtimeOcrRecoveryInFlight;
        private readonly GI_Subtitles.Services.OCR.OcrDeviceLossPolicy _ocrDeviceLossPolicy = new();
        // Every other read has its own shorter limit, so a reader held longer than this hangs.
        private static readonly TimeSpan ReaderBusyLimit = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan QuickTranslateLimit = TimeSpan.FromSeconds(20);
        // A rebuild that failed while the old reader still works is not repeated at once.
        private const int RebuildHoldMs = 5 * 60_000;
        private long _rebuildHeldUntil;
        private int _rebuildFailureReported;
        // Set by a rebuild that failing reads asked for, until a read succeeds.
        private volatile bool _readsFailing;
        private static readonly TimeSpan[] LostDeviceRetries = { TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2) };
        private int _processorFailureTold;
        private const double ChangeThreshold = 0.01;

        // ── Feature flags ────────────────────────────────────────────────────
        //
        // TEMPORARY: Answer-translation is disabled for now while we stabilize the
        // core dialogue-translation path. The feature works end-to-end (OCR of a
        // separate answer region, translation via AnswerTranslationService, display
        // in the subtitle card) but introduced extra complexity — multiple OCR calls
        // per tick, window-height recalc when the answer panel appears/disappears,
        // and its own stability heuristics. Keeping it off lets us validate the
        // dialogue path without those confounders.
        //
        // To re-enable:
        //   1. Flip this flag to true.
        //   2. Unhide EnableAnswerTranslationCheckBox in SettingsWindow.xaml.
        //   3. Remove the "(temporarily disabled)" panel in SetupWizardWindow and
        //      restore normal step-2 navigation (see SetupWizardWindow.xaml.cs).
        // The underlying code (AnswerTranslationService, answer OCR, display path)
        // is fully intact — this gate is the only thing stopping it from running.
        internal const bool FeatureAnswerTranslationEnabled = false;
        private DateTime _lastOcrTime = DateTime.MinValue;
        private DateTime _nextOcrAttemptUtc = DateTime.MinValue;
        private int _ocrPipelineGeneration;
        private readonly object _ocrPipelineStateLock = new object();
        private int _emptyOcrRetryAttempts;
        // Live-reload: read from Config on each access so changes apply without restart.
        // Default 200ms matches the UI timer and was the stable pre-prediction value; going
        // tighter (150ms) amplified typewriter-phase re-triggers and caused visible flicker.
        // Per-game pacing. Genshin's typewriter wants a longer stability window;
        // HSR renders instantly and cycles lines faster so it wants a tighter
        // one. GameOcrTuning.* falls back to the user's Config override, then
        // the GameRegionProfile for Config["Game"], then a global default.
        private static TimeSpan MinOcrInterval =>
            TimeSpan.FromMilliseconds(GI_Subtitles.Services.Detection.GameOcrTuning.OcrIntervalMs());
        // Windowed stability: compare current frame against a frame from N ticks ago.
        // During typewriter animation, characters accumulate over the window → detectable change.
        // Default 5 (≈500ms window) — shrinking below this risked OCR firing on partial
        // typewriter frames, producing wrong partial matches and visible text flicker.
        private readonly Queue<Mat> _stabilityBuffer = new Queue<Mat>();
        private static int StabilityWindowSize => GI_Subtitles.Services.Detection.GameOcrTuning.StabilityWindow();
        // The "should we OCR this frame?" state machine. Lives in
        // Services/OCR/OcrTriggerGate.cs so that it has one implementation:
        // the benchmark harness (private) replays recorded frames through this same
        // class, so a change here shows up in the benchmark numbers automatically
        // instead of needing a copy kept in sync.
        private readonly GI_Subtitles.Services.OCR.OcrTriggerGate _ocrGate =
            new GI_Subtitles.Services.OCR.OcrTriggerGate(ChangeThreshold);
        // Keeps the match for a short line back while the game may still be typing a longer one.
        private readonly TypingWatch _typingWatch = new();
        // Track whether the currently displayed content came from a fully stable OCR
        private volatile bool _lastOcrWasFullyStable = false;
        // Per-game via GameOcrTuning; see GameRegionProfile.ForceOcrAfterSeconds.
        // Read each tick so a mid-session game switch picks up the new value.
        private static double ForceOcrAfterChangeSeconds
            => GI_Subtitles.Services.Detection.GameOcrTuning.ForceOcrAfterSeconds();
        // Predictive pre-display: show chain prediction before OCR confirms.
        // Gated behind Config("PredictivePreDisplay", false) — off by default because
        // replacing a wrong prediction with the actual OCR result causes a visible swap.
        // When enabled, _lastDisplayedWasPredicted suppresses the fade-in during the
        // predicted→actual handoff so the swap is instant instead of two fade animations.
        private volatile string _predictedContent = null;
        private volatile bool _lastDisplayedWasPredicted = false;
        private const double ClearStaleSubtitleSeconds = 0.3;
        private bool _isFallbackText = false;
        private string _detectedNpcName = "";
        string ocrText = "";
        private bool _rejectedLocalDialogue;
        private NotifyIcon notifyIcon;
        string lastHeader = null;
        string lastContent = null;
        // Track recently shown content to suppress blink when same text
        // re-appears after a brief empty OCR frame
        string _recentContent = null;
        DateTime _recentContentTime = DateTime.MinValue;
        private readonly Services.Translation.SubtitleResolver _subtitleResolver =
            new Services.Translation.SubtitleResolver(100);
        public System.Windows.Threading.DispatcherTimer OCRTimer = new System.Windows.Threading.DispatcherTimer();
        public System.Windows.Threading.DispatcherTimer UITimer = new System.Windows.Threading.DispatcherTimer();
        readonly bool debug = Config.Get<bool>("Debug", false);
        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        public static extern int SetWindowPos(IntPtr hWnd, int hWndInsertAfter, int x, int y, int Width, int Height, int flags);
        // SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE: keep the overlay topmost without taking the game's focus. Without
        // NOACTIVATE the OCR tick activated the overlay while Kaption still held foreground rights, e.g. ~0.1 s after
        // the fix window (Ctrl+Shift+E) handed focus back to the game.
        private const int TopmostNoActivate = 0x0001 | 0x0002 | 0x0010;
        [DllImport("User32.dll")]
        private static extern int GetDpiForSystem();
        [DllImport("user32.dll")]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll")]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        // Click-through Win32 interop
        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_LAYERED = 0x00080000;

        // Screen capture exclusion (Windows 10 2004+)
        [DllImport("user32.dll")]
        private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
        private const uint WDA_NONE = 0x00000000;
        private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

        // DWM flush — waits for compositor to render the current frame
        [DllImport("dwmapi.dll")]
        private static extern int DwmFlush();

        // DWM glass extension — creates transparency without WS_EX_LAYERED (allows WDA_EXCLUDEFROMCAPTURE)
        [DllImport("dwmapi.dll")]
        private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS pMarInset);

        [StructLayout(LayoutKind.Sequential)]
        private struct MARGINS
        {
            public int Left, Right, Top, Bottom;
        }

        private IntPtr _mainWindowHandle = IntPtr.Zero;
        private System.Windows.Threading.DispatcherTimer _clickThroughRestoreTimer;

        private const int HOTKEY_ID_1 = 9000; // Custom hotkey ID
        private const int HOTKEY_ID_2 = 9001; // Custom hotkey ID
        private const int HOTKEY_ID_3 = 9002; // Custom hotkey ID
        private const int HOTKEY_ID_4 = 9003;
        private const int HOTKEY_ID_5 = 9004;
        private const int HOTKEY_ID_6 = 9005;
        private const int HOTKEY_ID_7 = 9006;
        private const uint MOD_CTRL = 0x0002; // Ctrl key
        private const uint MOD_SHIFT = 0x0004; // Shift key
        private const uint VK_S = 0x53; // Virtual key code for S
        private const uint VK_R = 0x52; // Virtual key code for R
        private const uint VK_H = 0x48; // Virtual key code for H
        private const uint VK_D = 0x44;
        private const uint VK_E = 0x45; // Virtual key code for E
        private double Scale = GetDpiForSystem() / 96f;
        // Use an LRU cache to limit memory usage to 30 entries (mapping from image hash to OCR text)
        LRUCache<string, string> BitmapDict = new LRUCache<string, string>(30);
        // Cache for NPC names detected by color, keyed by image hash
        LRUCache<string, string> NpcNameCache = new LRUCache<string, string>(30);
        // Consecutive empty frames since the last dialogue. Past EmptyOcrCacheClearThreshold both
        // caches are flushed, so a finished dialogue's line can't come back on a later frame that
        // hashes the same (the Statue prompt used to ghost-pop minutes after the dialogue ended).
        private int _consecutiveEmptyOcrFrames = 0;
        /// <summary>What this run of translation has seen, for the Start card's session check: counters only.</summary>
        private readonly Services.Detection.SessionEvidence _sessionEvidence = new();
        /// <summary>A read finished and the next subtitle tick has not yet said what it came to.</summary>
        private bool _readAwaitingOutcome;
        private const int EmptyOcrCacheClearThreshold = 3;
        // Sensible defaults match SettingsWindow. Reading Config without a
        // fallback on a clean install returns null, which silently breaks
        // the pipeline — DictionarySync skips with "game or language not
        // configured", Inventory reports 0 packs, the missing-pack dialog
        // never fires, and the user sees nothing. Default to the same
        // tuple SettingsWindow assumes so first launch behaves like a user
        // who opened Settings once and hit Save.
        string InputLanguage = Config.Get("Input", "EN") ?? "EN";
        string OutputLanguage = Config.Get("Output", "PL") ?? "PL";
        string Game = Config.Get<string>("Game") ?? "Genshin";
        string version = Assembly.GetExecutingAssembly().GetName().Version.ToString();

        /// <summary>
        /// Background auto-updater. Non-blocking — started from MainWindow_Loaded
        /// after a 5-second settle delay so it doesn't fight with first-launch
        /// engine loading and UI painting.
        /// </summary>
        private readonly GI_Subtitles.Services.Update.UpdateService _updateService =
            new GI_Subtitles.Services.Update.UpdateService();
        private CancellationTokenSource _updateCheckCts;
        private GI_Subtitles.Services.Update.UpdateCheckResult _pendingUpdate;

        /// <summary>
        /// Cancellation source for the paid-dictionary sync background task.
        /// Cancelled on window close so a slow download doesn't keep the
        /// process alive after the user quit.
        /// </summary>
        private CancellationTokenSource _dictionarySyncCts;
        string dataDir = Services.Data.GameDataPaths.Root;
        internal INotifyIcon notify;
        SettingsWindow data;
        private System.Drawing.Rectangle screenBounds = Screen.PrimaryScreen.Bounds;
        bool ShowText = true;
        bool ChooseRegion = false;
        // Net8 migration: SocketsHttpHandler + 5-min pooled connection lifetime
        // so CF edge reshuffles don't pin us to a stale IP, + Brotli decompression
        // (new in SocketsHttpHandler on net6+) + HTTP/2 multiplexing. Same pattern
        // as KaptionApiClient.CreateHttpClient. See the deep-analysis doc §4.11.
        private static readonly HttpClient _sharedHttpClient = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate | System.Net.DecompressionMethods.Brotli,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            EnableMultipleHttp2Connections = true,
        }) { Timeout = TimeSpan.FromSeconds(30) };
        internal int _cachedFontSize;

        // ── The subtitle panel (Services/Rendering/SubtitleCard) and its parts, as the code has always named them. ──
        internal OutlinedTextBlock HeaderText => SubtitleBackground.HeaderText;
        internal OutlinedTextBlock SubtitleText => SubtitleBackground.SubtitleText;
        internal OutlinedTextBlock AnswerText => SubtitleBackground.AnswerText;
        internal Border AnswerSeparator => SubtitleBackground.AnswerSeparator;
        /// <summary>Look and position from Config (OverlayStyle); re-read by <see cref="ApplyOverlayStyle"/>.</summary>
        private OverlayStyle _overlayStyle = OverlayStyle.Default;
        /// <summary>Window height of a one-line subtitle with a name: the fixed edge's distance from the saved offset.</summary>
        private double _referenceWindowHeight = 90;
        private DateTime _lastBackdropSampleUtc = DateTime.MinValue;
        private int _backdropSampleBusy;
        private volatile int failedCount = 0;
        private bool usingRegion2 = false;

        // Quick-translate independent popup
        private QuickTranslatePopup _quickTranslatePopup;
        // Character overview for the popup's second tab: one detector per loaded catalog.
        private readonly object _detectorGate = new object();
        private CharacterCatalog _detectorCatalog;
        private CharacterDetector _detector;
        private MatcherTranslationLookup _characterLookupField;
        private MatcherTranslationLookup _characterLookup =>
            _characterLookupField ?? (_characterLookupField = new MatcherTranslationLookup(() => data?.Matcher));
        // Single-flight guard: rapid Ctrl+Q presses were stacking translucent
        // Screenshot.GetRegion overlays (visible as "white screen") and racing
        // parallel OCR pipelines. A press while one is in flight is a no-op;
        // the 300ms debounce also absorbs keyboard auto-repeat.
        private volatile bool _quickTranslateBusy;
        private DateTime _lastQuickTranslateUtc = DateTime.MinValue;

        // Subtitle layout engine
        private ISubtitleLayoutEngine _layoutEngine = new DefaultSubtitleLayoutEngine();

        // Answer region translation (volatile: written on Task.Run, read on UI thread)
        private volatile string[] _translatedAnswers;
        private readonly AnswerTranslationService _answerService = new AnswerTranslationService();
        private volatile bool _isAnswerOcrRunning;
        private DateTime _lastAnswerOcrTime = DateTime.MinValue;
        private long _lastAnswerPixelSum;

        // Screen capture backend — DXGI preferred (GPU), GDI fallback
        private IScreenCapture _captureBackend;
        private int _consecutiveDxgiNullFrames;
        private const int DxgiNullFramesBeforeFallback = 3;
        // DXGI dies whenever the secure desktop takes over (Ctrl+Alt+Del, UAC,
        // lock screen) and DuplicateOutput comes back 0x80070005. Before this,
        // the GDI fallback was permanent for the rest of the session — and GDI
        // is *also* dead on the secure desktop, so the app spent an hour
        // logging invalid-handle errors five times a second with no way back.
        // MinValue means "never fell back", which keeps machines that started
        // on GDI (no DXGI support at all) from probing forever.
        private DateTime _dxgiRetryAfterUtc = DateTime.MinValue;
        // The fast capture's screen while the dialogue area lies outside it; null when that is not why it is off.
        private Rectangle? _dxgiScreenLeft;
        private static readonly TimeSpan DxgiReinitRetryInterval = TimeSpan.FromSeconds(30);
        private readonly ThrottledLogger _captureFailureLog =
            new ThrottledLogger(TimeSpan.FromSeconds(60));
        private readonly ThrottledLogger _readFailureLog =
            new ThrottledLogger(TimeSpan.FromMinutes(10));
        private readonly ThrottledLogger _ocrTickFailureLog =
            new ThrottledLogger(TimeSpan.FromSeconds(60));
        /// <summary>"Show subtitles in recordings and streams", as last applied by <see cref="ApplyCaptureVisibility"/>.</summary>
        private bool _showInRecordings = CaptureVisibility.DefaultShowInRecordings;
        /// <summary>What Windows said when this window last asked to stay out of screen capture.</summary>
        private WindowsHideAnswer _windowsHideAnswer = WindowsHideAnswer.NotAsked;
        /// <summary>Where the overlay was at this tick's earlier reads and at the tick before; a frame can still show it there.</summary>
        private readonly OverlayAreaHistory _overlayAreaHistory = new(CaptureVisibility.HideSettleMs);
        /// <summary>Where a Ctrl+Q popup was when it closed, and until when reads still mask it (a frame can still show it).</summary>
        private System.Drawing.Rectangle _closedPopupArea;
        private long _closedPopupMaskedUntil;
        /// <summary>Just after Windows agreed to hide the overlay, frames composed before that can still show it: keep masking until then.</summary>
        private long _maskWhileHidingSettlesUntil;

        private volatile DetectedTextResult _lastDetectedText;

        // P2: Auto-hide subtitle after idle
        private bool _subtitleVisible = false;
        private DateTime _lastContentChangeTime = DateTime.MinValue;
        private bool _hiddenForFocusLoss = false;

        // Drag positioning / optional input pass-through.
        private bool _clickThroughEnabled = false;

        // ── OCR active-time accumulator (referrals) ──────────────
        //
        // The referral program credits the inviter with bonus paid-tier days
        // only when the invitee actually uses Kaption, not just when they sign
        // up. The backend expects the desktop to report cumulative "active OCR
        // seconds" since the previous heartbeat in the heartbeat body. We use
        // a UTC timestamp snapshot rather than a Stopwatch because:
        //   1. Stopwatch doesn't survive machine sleep/wake consistently across
        //      SKUs (some hypervisors freeze QPC, some don't).
        //   2. A timestamp-diff approach also naturally bounds the contribution
        //      from a single tick to the OCR interval (≤ a few hundred ms), so
        //      a hung timer can't inflate the counter by hours.
        // Access pattern: incremented from the UI thread in GetOCR ticks,
        // snapshot-and-reset from LicenseService heartbeat thread via
        // Interlocked.
        private long _ocrActiveMillisAccumulator = 0;
        private DateTime _ocrTickWindowStartUtc = DateTime.MinValue;

        // P2: Auto-pause when game minimized
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);


        public MainWindow()
        {
            Logger.Log.Debug("Start App");
            InitializeComponent();
            // Start with the main window fully transparent to avoid showing incomplete UI during heavy startup work.
            // Using Opacity instead of Visibility to ensure Loaded is still raised and initialization runs as usual.
            this.Opacity = 0;
            Loaded += MainWindow_Loaded;
            // NOTE: the legacy CheckAndUpdate(Update) call previously lived here.
            // It has been replaced by UpdateService, scheduled from
            // MainWindow_Loaded → StartBackgroundUpdateCheck() with a 5s settle
            // delay so it runs AFTER the first-launch experience, not during it.
            DispatcherTimer _hideButtonTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(2),
                IsEnabled = false
            };
            _hideButtonTimer.Tick += (s, e) =>
            {
                _hideButtonTimer.Stop();
            };
        }


        /// <summary>
        /// Publishes the handful of facts a support conversation always starts
        /// by asking for, so a diagnostic bundle answers them up front instead
        /// of costing a round-trip. Each provider is called on a background
        /// thread and individually guarded by the collector, so a subsystem
        /// that is mid-initialisation degrades to one "(failed)" line rather
        /// than sinking the bundle.
        /// </summary>
        private void RegisterDiagnosticState()
        {
            Services.Diagnostics.DiagnosticBundle.RegisterStateProvider(
                "Engine status", () => data?.Engine.ToString() ?? "(settings window not ready)");

            Services.Diagnostics.DiagnosticBundle.RegisterStateProvider(
                "Dialogue region", () => DescribeRegion(notify?.Region));

            Services.Diagnostics.DiagnosticBundle.RegisterStateProvider(
                "Alternate dialogue region", () => DescribeRegion(notify?.Region2));

            Services.Diagnostics.DiagnosticBundle.RegisterStateProvider(
                "Selected game", () => Config.Get<string>("Game", "(unset)"));

            Services.Diagnostics.DiagnosticBundle.RegisterStateProvider(
                "Pack target language", () => Config.Get("Output", "PL") ?? "PL");

            Services.Diagnostics.DiagnosticBundle.RegisterStateProvider(
                "Subtitles in recordings", () => $"{CaptureStatus} (Windows: {_windowsHideAnswer})");

            Services.Diagnostics.DiagnosticBundle.RegisterStateProvider(
                "PC", () => "\n" + (Services.Diagnostics.PcSnapshot.Current?.DescribeBlock(
                    Services.Diagnostics.PcSnapshot.Reader, Services.Diagnostics.PcCheck.Default.Stored) ?? "(not read yet)"));
        }

        /// <summary>
        /// A region that was never chosen is the single most common cause of
        /// "it does nothing", so say so in words rather than printing an empty
        /// array the reader has to interpret.
        /// </summary>
        private static string DescribeRegion(string[] region)
        {
            if (region == null || region.Length < 4 || region[1] == "0")
                return "not configured";
            return string.Join(", ", region);
        }

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            // Get the window handle
            IntPtr handle = new WindowInteropHelper(this).Handle;
            _mainWindowHandle = handle;

            RegisterDiagnosticState();
            // Listen to window messages
            HwndSource source = HwndSource.FromHwnd(handle);
            source.AddHook(WndProc);
            NeverTakeFocus(handle);
            // Click-through is OFF by default — WPF AllowsTransparency with Background="Transparent"
            // on the Grid already passes clicks through transparent areas to the game.
            // Only the opaque SubtitleBackground catches mouse input (for drag-to-reposition).
            // User can still toggle via Ctrl+Shift+D if needed.

            // In recordings or hidden from them, as the player chose; Windows may refuse to hide a see-through window,
            // and then MaskOverlayAreas blacks the overlay out of the frames the app reads.
            ApplyCaptureVisibility();

            _cachedFontSize = Config.Get<int>("Size", SubtitleOverlayDefaults.FontSize);
            ApplyOverlayStyle(relayout: false);

            // Initialize screen capture: try DXGI (GPU, fast) first, fall back to GDI
            var dxgi = new DxgiScreenCapture();
            if (dxgi.IsAvailable)
            {
                _captureBackend = dxgi;
                Logger.Log.Info("Using DXGI Desktop Duplication for screen capture (GPU-accelerated)");
            }
            else
            {
                dxgi.Dispose();
                _captureBackend = new GdiScreenCapture();
                Logger.Log.Info("Using GDI CopyFromScreen for screen capture (DXGI unavailable)");
            }

            notify = new INotifyIcon();
            notifyIcon = notify.InitializeNotifyIcon(Scale);
            // Construct SettingsWindow inside a guarded block so a corrupted
            // license session (no per-device file-protection secret available)
            // surfaces as "please sign in again" rather than as an opaque
            // SettingsWindow ctor crash. The factory throws on missing secret;
            // any path other than the foreground bootstrap getting us here is
            // a desync between LicenseService.CurrentActivation and disk that
            // we can't safely recover from in-process. Force a clean re-auth.
            try
            {
                data = new SettingsWindow(version, notify, Scale);
            }
            catch (InvalidOperationException ex) when (ex.Message.IndexOf("FileProtectionFactory.Create", StringComparison.Ordinal) >= 0)
            {
                Logger.Log.Error(
                    $"MainWindow_Loaded: file-protection secret missing — forcing sign-out. {ex.Message}");
                ForceReauthAndExit(
                    "Your sign-in needs to be refreshed.",
                    "Kaption couldn't load your session. Please launch the app again to sign in. Your translations and settings are preserved.");
                return;
            }
            data.InitializeKey(handle);
            InitHotkeyScope();
            notify.SetData(data);

            // Always kick off Load(): it runs GameDataBootstrapService first
            // (auto-downloads TextMapEN from GitHub + TextMapPL from R2 if
            // missing), then builds the matcher. Before v2.0 this was gated
            // on FileExists(), which silently did nothing on fresh installs —
            // that's the bug that left the matcher null and spammed
            // "Matcher not loaded yet, skipping translation".
            Task.Run(async () => await data.Load());

            // The old "upstream repo is newer than your pack" balloon was removed
            // 2026-11-02: packs arrive through the auto-updater, so it was never actionable.
            // Wire up Dashboard actions
            // A reload that applied a new output language: the background sync and the TextMap probe read the new one.
            var localPair = LocalSubtitlePair.Selected(Game, InputLanguage);
            data.OnStackApplied = (_, _, output) =>
            {
                OutputLanguage = output; // the regular pack, never the imported target
                if (localPair == data.ActiveLocalPair) return;
                localPair = data.ActiveLocalPair;
                // Invalidate in-flight OCR and cached answers as well as predictions. A still frame
                // needs another read even when the game text hasn't changed since the switch.
                ResetOcrPipelineState(clearImageCaches: true);
                lastContent = null;
                ForgetSpeaker();
                AnswerSeparator.Visibility = AnswerText.Visibility = Visibility.Collapsed;
            };
            data.OnToggleOCR = () =>
            {
                if (OCRTimer.IsEnabled)
                {
                    // STOP is always allowed — even a revoked user should be
                    // able to turn off what's already running.
                    OCRTimer.Stop();
                    UITimer.Stop();
                    EndReadingSession("subtitles stopped");
                    ResetOcrPipelineState(clearImageCaches: true);
                    ResetActiveOcrWindow();
                    HideSubtitleNow();
                    // Clear the "Continue anyway" override so the next Start
                    // gets a fresh overlap evaluation. Without this, a user
                    // who bypassed once stays bypassed for the whole app
                    // session — any new overlap created mid-session goes
                    // un-warned until they restart Kaption.
                    _overlapOverrideAccepted = false;
                    SwitchIcon("kaption.ico");
                }
                else
                {
                    // START is gated on: (1) a live license session, (2) the
                    // initial translation sync having finished, (3) the OCR
                    // engine having finished loading, (4) a capture region
                    // actually being configured (otherwise GetOCR crashes on
                    // notify.Region[1] IndexOutOfRange), and (5) the target
                    // game actually being running. Each gate surfaces its own
                    // localized dialog so the user knows which one tripped —
                    // silent failures here lead to a "it says OCR but nothing
                    // happens" support ticket.
                    if (!PassStartGates(() => { if (!OCRTimer.IsEnabled) data.OnToggleOCR(); })) return;
                    ResetOcrPipelineState(clearImageCaches: true);
                    UpdateWindowPosition();
                    ResetActiveOcrWindow();
                    StartOcrTimers();
                    SwitchIcon("kaption-running.ico");
                    // Show a "ready" placeholder so the box is visibly
                    // grabbable even before the first translation arrives.
                    // UpdateText replaces it the moment real content comes in.
                    ShowReadyPlaceholderIfEmpty();
                }
                data.UpdateDashboardStatus();
            };
            data.OnSelectRegion = () =>
            {
                if (!ChooseRegion)
                {
                    ChooseRegion = true;
                    bool saved = notify.ChooseRegion();
                    ChooseRegion = false;
                    // Cancelled: the frame is the same, and so is the line on screen.
                    if (!saved) return;
                    data.UpdateDashboardRegionInfo();
                    OnCaptureRegionUserChange(dialogOwner: data);
                }
            };
            data.OnCaptureRegionUserChanged = () => OnCaptureRegionUserChange(dialogOwner: data);
            data.OnOverlaySizeUserChanged = () => OnOverlaySizeUserChange(dialogOwner: data);
            data.OnShowRegion = () =>
            {
                notify.ShowRegionOverlay();
            };
            data.OnToggleSubtitles = () =>
            {
                ToggleSubtitles();
                // Silent: the hint card's echo answers a key, the window shows the state.
                OnHintSubtitlesToggledInWindow();
                data.UpdateDashboardStatus();
            };
            data.IsOcrRunning = () => OCRTimer.IsEnabled;
            data.IsGameRunning = () => _watchPrimed ? _lastGameRunning : null;
            data.IsSubtitleVisible = () => ShowText;
            data.IsEngineReady = () => _engineReady;
            data.OverlayScreenAreas = OverlayAreasForOneOffRead;
            data.OnOpenSetupWizard = () => ShowSetupWizard();
            InitAutoStart();
            InitFarmCard();
            InitGuessNotify();
            InitSubtitleUsage();
            InitStamina();
            InitAssist();
            InitOverlayReadCheck();
            InitHints();
            InitChatActivity();

            // Always open settings window on startup (non-modal so UI stays responsive)
            // The end-to-end suite drives it through UI Automation and must not take the focus from whoever uses the PC.
            if (Common.E2EMode.IsActive) data.ShowActivated = false;
            // Started by Windows (--tray): the window stays closed and Kaption waits in the tray; auto-start
            // translates once the game is on screen. A setup that ran in this launch always ends in the window.
            bool quietStart = App.StartedInTray && App.FirstRunOutcome == Views.OnboardingWindow.Outcome.None;
            if (!quietStart) data.Show();
            if (App.FirstRunOutcome == Views.OnboardingWindow.Outcome.Characters) data.ShowCharactersPage();
            App.FirstRunOutcome = Views.OnboardingWindow.Outcome.None;
            InitNewStoryNotice();
            InitRestartNotice();
            InitStartupNotices(windowShown: !quietStart);

            // Put the first-run wizard above its Settings owner. Previously it
            // was shown first and then immediately covered by this larger window.
            if (!quietStart &&
                !Config.Get("SetupCompleted", false) &&
                !Config.Get("SetupDismissed", false))
                ShowSetupWizard();

            // Schedule the auto-updater. 5-second internal delay happens inside
            // StartBackgroundUpdateCheck so this call is fire-and-forget.
            StartBackgroundUpdateCheck();

            // Schedule the paid-dictionary sync. Pulls newer .gisub-dist files
            // from the backend, decrypts via the distribution key, re-encrypts
            // machine-bound, drops them into %APPDATA%\Kaption\<Game>\.
            // Fire-and-forget — failures (offline, no paid tier, etc.) only
            // log; OCR keeps working with whatever's already cached locally.
            StartBackgroundDictionarySync();
            data.StartSubtitleWatch();

            // Wire the Dashboard's "Retry" / "Fallback to CPU" buttons on the
            // engine-failure banner. Flipping UseGpuOcr here means the retry
            // loop doesn't re-fail on the same DirectML path that blew up
            // the first time.
            data.OnRetryEngineLoad = (forceCpu) =>
            {
                if (forceCpu)
                {
                    try { Config.Set("UseGpuOcr", false); }
                    catch (Exception ex) { Logger.Log.Warn($"Retry-as-CPU: failed to persist UseGpuOcr=false: {ex.Message}"); }
                }
                else
                {
                    // Plain "Retry" is an explicit "try the GPU again", same as
                    // re-ticking the GPU checkbox in Settings, so it doubles as
                    // the quarantine reset. Covers the case where the engine
                    // banner is up and Settings is the last place the user looks.
                    GI_Subtitles.Services.OCR.OcrGpuQuarantine.Clear("user pressed Retry on the engine banner");
                }
                KickOffEngineInit();
            };

            // Load OCR engine on a background Task so MainWindow_Loaded
            // returns in milliseconds even though ONNX DirectML
            // InferenceSession construction can take 2–10 seconds on cold
            // boot. Status transitions (Loading → Ready / Failed) are
            // surfaced on data.Engine + data.EngineStatusChanged, which the
            // Dashboard and the tray icon follow.
            KickOffEngineInit();

            OCRTimer.Interval = MinOcrInterval;
            OCRTimer.Tick += GetOCR;    // Delegate: method to execute


            UITimer.Interval = TimeSpan.FromMilliseconds(Config.Get<int>("UiRefreshInterval", SubtitleOverlayDefaults.UiRefreshIntervalMs));
            UITimer.Tick += UpdateText;    // Delegate: method to execute

            // Wire OCR-active-seconds reporting to the heartbeat so the
            // referral program can credit inviters for real usage. Safe to
            // call even when LicenseService is momentarily null (first
            // launch race) — we simply skip registration and the server
            // sees body-less heartbeats like before.
            try
            {
                App.LicenseService?.SetActiveSecondsReporter(
                    provider: SnapshotActiveSeconds,
                    onAcknowledged: _ => ResetActiveSeconds());
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Could not wire active-seconds reporter: {ex.Message}");
            }

            SetWindowPos(new WindowInteropHelper(this).Handle, -1, 0, 0, 0, 0, TopmostNoActivate);
            this.Width = screenBounds.Width;
            this.Top = screenBounds.Bottom / Scale - this.Height;
            this.Left = screenBounds.Left / Scale;
            // Apply saved capture region position immediately so overlay doesn't start at bottom
            if (notify?.Region != null && notify.Region.Length >= 4 && notify.Region[1] != "0")
            {
                UpdateWindowPosition();
            }

            // Panel opacity, face, outline and spacing were applied with the style above (ApplyOverlayStyle).

            // P2: idle-hide timer — fade out subtitle after 1s of no new text
            InitOverlayPanel();

            // Nothing on the overlay while the reader loads or when it fails: the line sat over whatever was on screen.
            // Start and the tray icon say it, and a start explains what is wrong.
            this.Opacity = 1;
            SubtitleBackground.Opacity = 0;
        }

        /// <summary>
        /// Kick off (or restart) the background OCR engine init. Fires on a
        /// <see cref="Task.Run"/> so MainWindow_Loaded returns immediately and
        /// the UI stays responsive while ONNX Runtime spins up DirectML
        /// sessions (2–10 s on cold boot). Status transitions are published
        /// via <see cref="SettingsWindow.SetEngineStatus"/> so the Dashboard
        /// pill can react without a polling timer.
        ///
        /// Used by the initial Loaded path AND by the Dashboard's Retry /
        /// "Fallback to CPU" buttons — safe to call repeatedly; the previous
        /// engine (if any) is disposed inside <see cref="SettingsWindow.LoadEngine()"/>
        /// before the new InferenceSessions are built. Errors are reported
        /// to Sentry via <see cref="CrashReportingService.ReportException"/>
        /// <summary>
        /// Recovery path for "session loaded but file-protection secret is
        /// missing" — a desync between LicenseService.CurrentActivation and
        /// the on-disk activation.dat that we can't safely reconcile in
        /// process. Show a clear message, sign the user out (clears the
        /// activation), and exit. Next launch lands on LoginWindow with a
        /// clean slate.
        ///
        /// Translations and game data on disk are preserved — only the
        /// activation.dat is cleared. After re-auth the foreground bootstrap
        /// fetches a fresh per-device secret and DictionarySync sees the
        /// existing files as up-to-date (sha matches).
        /// </summary>
        private void ForceReauthAndExit(string title, string body)
        {
            try
            {
                ModernDialog.Error(
                    owner: null,
                    title: title,
                    body: body,
                    technicalDetails: null);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"ForceReauthAndExit: dialog failed: {ex.Message}");
            }

            try
            {
                App.LicenseService?.SignOut();
                Logger.Log.Info("ForceReauthAndExit: SignOut complete, exiting with code 4 for re-auth.");
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"ForceReauthAndExit: SignOut failed: {ex.Message}");
            }

            try
            {
                System.Windows.Application.Current.Shutdown(4);
            }
            catch
            {
                Environment.Exit(4);
            }
        }

        private void KickOffEngineInit(
            bool forceCpuForSession = false,
            string profileOverride = null,
            int runtimeRecoveryLevel = 0,
            string deviceLossNote = null,
            int lostDeviceRetry = 0)
        {
            // Volatile flag flips back off here (not inside the catch) so
            // any OCR tick that fires during the retry window sees the
            // correct state — _engineReady=false while init is in flight.
            _engineReady = false;
            if (runtimeRecoveryLevel > 0 || data.Engine == SettingsWindow.EngineStatus.Failed) _readsFailing = true;
            data.SetEngineStatus(SettingsWindow.EngineStatus.Loading);
            int generation = Interlocked.Increment(ref _engineInitGeneration);

            Task.Run(() =>
            {
                try
                {
                    data.LoadEngine(
                        forceCpuForSession ? false : (bool?)null,
                        profileOverride,
                        releaseCurrentFirst: deviceLossNote != null);
                    if (generation != Volatile.Read(ref _engineInitGeneration))
                    {
                        Logger.Log.Debug("Ignoring completion from a superseded OCR-engine initialization.");
                        return;
                    }
                    _ocrRecoveryPolicy.Reset();
                    Interlocked.Exchange(ref _rebuildHeldUntil, 0);
                    // A line that waits out a pause after failed reads is read now.
                    lock (_ocrPipelineStateLock) _nextOcrAttemptUtc = DateTime.MinValue;
                    _readsFailing = false;
                    _engineReady = true;
                    if (data.engine is { } ready)
                        Services.Diagnostics.PcCheck.Default.ReaderReady(new Services.Diagnostics.ReaderFacts(
                            ready.ExecutionProvider, ready.ModelName, ready.IsUsingGpu, (long)ready.LastWarmUp.TotalMilliseconds));
                    Interlocked.Exchange(ref _runtimeOcrRecoveryLevel, runtimeRecoveryLevel);
                    Interlocked.Exchange(ref _runtimeOcrRecoveryInFlight, 0);
                    if (deviceLossNote != null)
                    {
                        PaddleOCREngine rebuilt = data.engine;
                        Logger.Log.Warn($"OCR recovered from a lost GPU device ({deviceLossNote}): reading again on " +
                                        $"{(rebuilt?.IsUsingGpu == true ? "the GPU" : "the processor")} " +
                                        $"(provider {rebuilt?.ExecutionProvider ?? "unknown"}).");
                    }
                    Logger.Log.Debug("OCR engine loaded and ready");
                    NotifyGpuQuarantineIfJustEngaged();
                    data.SetEngineStatus(SettingsWindow.EngineStatus.Ready);
                    // Dashboard refresh is redundant with the event handler
                    // (OnEngineStatusChanged calls UpdateDashboardStatus) but
                    // cheap, and belt-and-braces matters on a cold boot
                    // where the first refresh drives the first visible pill.
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (generation != Volatile.Read(ref _engineInitGeneration)) return;
                        if (runtimeRecoveryLevel == 1 && data.engine is { IsUsingGpu: false })
                            _ocrMemoryBackoff.SwitchedToProcessor(Services.Diagnostics.SystemMemory.NearlyFull);
                        data.UpdateDashboardStatus();
                    }));
                }
                catch (Exception ex)
                {
                    if (generation != Volatile.Read(ref _engineInitGeneration))
                    {
                        if (Logger.IsDebugEnabled)
                        {
                            Logger.Log.Debug($"Ignoring failure from a superseded OCR-engine initialization: {ex.Message}");
                        }
                        return;
                    }
                    // Both profiles need the blocked file. Use the same notice and report as the startup probe.
                    if (TryHandleInitBlock(ex, generation)) return;
                    // Warn, not Error: SentryAppender forwards Error lines, and the
                    // ReportException below is this failure's single Sentry event.
                    // Its [CRASH-REPORT] line keeps the full trace in app.log.
                    Logger.Log.Warn("Failed to load OCR engine: " +
                        ((ex as OcrRuntimeUnavailableException)?.Summary ?? ex.Message));
                    if (data.engine is { IsDisposed: false } old)
                    {
                        Logger.Log.Warn($"The reader in use goes on ({old.ExecutionProvider}, {old.ModelName}); " +
                                        $"no new rebuild for {RebuildHoldMs / 60_000} min.");
                        // Once a run: failing reads ask for the rebuild again after every hold.
                        if (Interlocked.Exchange(ref _rebuildFailureReported, 1) == 0) ReportEngineInitFailure(ex);
                        Interlocked.Exchange(ref _rebuildHeldUntil, Environment.TickCount64 + RebuildHoldMs);
                        // Alive is not working: when its reads fail, Start says so until one succeeds.
                        if (_readsFailing) data.SetEngineStatus(SettingsWindow.EngineStatus.Failed, ex);
                        else data.SetEngineStatus(SettingsWindow.EngineStatus.Ready);
                        _engineReady = true;
                        Interlocked.Exchange(ref _runtimeOcrRecoveryInFlight, 0);
                        Dispatcher.BeginInvoke(new Action(() => data.UpdateDashboardStatus()));
                        return;
                    }
                    Interlocked.Exchange(ref _runtimeOcrRecoveryInFlight, 0);
                    // A lost device can take a while to come back (a driver update). Not when the runtime itself is
                    // gone: only a restart loads it again.
                    if (deviceLossNote != null && lostDeviceRetry < LostDeviceRetries.Length &&
                        ex is not OcrRuntimeUnavailableException)
                    {
                        TimeSpan wait = LostDeviceRetries[lostDeviceRetry];
                        Logger.Log.Warn($"Building the reader again in {wait.TotalSeconds:0} s.");
                        _ = Task.Delay(wait).ContinueWith(_ => Dispatcher.BeginInvoke(new Action(() =>
                        {
                            // Someone pressed Try again meanwhile: theirs counts.
                            if (generation == Volatile.Read(ref _engineInitGeneration))
                                KickOffEngineInit(forceCpuForSession, profileOverride, runtimeRecoveryLevel,
                                    deviceLossNote, lostDeviceRetry + 1);
                        })), TaskScheduler.Default);
                        data.SetEngineStatus(SettingsWindow.EngineStatus.Failed, ex);
                        Dispatcher.BeginInvoke(new Action(() => data.UpdateDashboardStatus()));
                        return;
                    }
                    ReportEngineInitFailure(ex);
                    data.SetEngineStatus(SettingsWindow.EngineStatus.Failed, ex);
                    Dispatcher.BeginInvoke(new Action(() => data.UpdateDashboardStatus()));
                }
            });
        }

        /// <summary>
        /// Surfaces a single tray balloon the first time Kaption decides this
        /// machine's GPU can't drive OCR. Silent afterwards — the quarantine
        /// then simply persists across launches and the reason stays in
        /// app.log. Called after every successful engine load; the
        /// consume-once flag inside OcrGpuQuarantine keeps it to one balloon.
        /// </summary>
        private void NotifyGpuQuarantineIfJustEngaged()
        {
            if (!GI_Subtitles.Services.OCR.OcrGpuQuarantine.TryConsumeUserNotice())
                return;

            Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    notify?.ShowBalloonTip(
                        LocalizedString("Notice_GpuFallback_Title", "Kaption switched to the processor"),
                        LocalizedString(
                            "Notice_GpuFallback_Body",
                            "Your graphics card couldn't read the dialogue reliably, so Kaption is using the processor instead. Translation keeps working."));
                }
                catch (Exception ex)
                {
                    Logger.Log.Warn($"GPU-quarantine balloon failed: {ex.Message}");
                }
            }));
        }

        /// <summary>
        /// The PC check found that reading cannot keep up: one tray balloon, built like the GPU notice. It answers what
        /// is happening right now, so it does not go through NoticeGate; PcCheck keeps it to one a run and a week.
        /// </summary>
        private void NotePcCheck(bool tellNow)
        {
            if (tellNow) ShowPcCheckBalloon(Services.Diagnostics.PcCheck.Default.Stored?.Reason ?? Services.Diagnostics.PcReason.ReadingSlow);
        }

        private void ShowPcCheckBalloon(Services.Diagnostics.PcReason reason)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    var (key, fallback) = Services.Diagnostics.PcAdvice.LineFor(reason, data?.CurrentReaderState() ?? default);
                    if (key == null) return;
                    if (notify?.ShowBalloonTip(
                            LocalizedString("PcCheck_Balloon_Title", "Subtitles can't keep up"),
                            LocalizedString(key, fallback)) == true)
                        Services.Diagnostics.PcCheck.Default.BalloonShown(reason);
                }
                catch (Exception ex)
                {
                    Logger.Log.Warn($"PC check balloon failed: {ex.Message}");
                }
            }));
        }

        /// <summary>
        /// Surface to telemetry: we only see GPU-init failures on the user's machine, so server-side visibility matters.
        /// CrashReportingService honors the user's opt-in, so this is a no-op if crash reporting is disabled.
        /// </summary>
        private static void ReportEngineInitFailure(Exception error)
        {
            try { GI_Subtitles.Services.Observability.CrashReportingService.ReportException(error, "engine-init"); }
            catch (Exception reportEx) { Logger.Log.Warn($"Could not report engine-init failure: {reportEx.Message}"); }
        }

        internal Func<Exception, bool> HandleReaderFileBlock { get; set; } = App.ShowReaderBlockOnUi;

        // The notice ends the app, so a newer start of the reader that is already queued must win.
        private bool TryHandleInitBlock(Exception error, int generation)
        {
            if (Services.Startup.AppControlBlock.Find(error) is null) return false;
            if (!Dispatcher.HasShutdownStarted)
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (generation == Volatile.Read(ref _engineInitGeneration)) HandleReaderFileBlock(error);
                }));
            return true;
        }

        private bool TryHandleReaderBlock(Exception error, PaddleOCREngine engine)
        {
            if (Services.Startup.AppControlBlock.Find(error) is not { } block) return false;

            // Before or after inference there is no owning reader. The caller checks the
            // pipeline under its lock. Keep that identity across the dispatcher hop.
            int generation = Volatile.Read(ref _ocrPipelineGeneration);
            void HandleOnUi()
            {
                if (engine == null)
                {
                    if (generation == Volatile.Read(ref _ocrPipelineGeneration)) HandleReaderFileBlock(error);
                    return;
                }
                if (!_engineReady || !ReferenceEquals(engine, data?.engine)) return;
                if (block.IsDirectML && engine.IsUsingGpu) ScheduleOcrRuntimeRecovery(error);
                else HandleReaderFileBlock(error);
            }
            // The UI can also report a failure from inside the pipeline lock. Defer once,
            // then check ownership immediately before claiming the notice on the dispatcher.
            if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(HandleOnUi));
            return true;
        }

        /// <summary>
        /// A read that threw is not an empty one: no picture becomes the baseline, so the line on screen is read again
        /// after a pause that grows. Call under <see cref="_ocrPipelineStateLock"/>.
        /// </summary>
        /// <param name="engine">The reader when the failure is its own; null when it never had the picture or was done.</param>
        /// <returns>True after a memory reset or a Windows refusal. Leave the last line on screen.</returns>
        private bool AfterFailedRead(Exception error, bool cancelled, PaddleOCREngine engine)
        {
            if (TryHandleReaderBlock(error, engine))
            {
                _lastOcrBinaryFrame?.Dispose();
                _lastOcrBinaryFrame = null;
                return true;
            }
            // A lost device first: a hung GPU may throw only after the watchdog fired, and the timeout ladder would
            // blame a GPU that is not at fault.
            bool deviceLost = TryRecoverFromOcrDeviceLoss(error, engine, "read");
            bool replaced = engine != null && !ReferenceEquals(engine, data?.engine);
            bool counts = engine != null && !replaced && _engineReady &&
                          Volatile.Read(ref _runtimeOcrRecoveryInFlight) == 0;

            if (!deviceLost && OcrMemoryBackoff.IsAllocationFailure(error))
            {
                PauseAfterOcrAllocationFailure("inference", error, gpuRead: counts && engine.IsUsingGpu);
                // With memory to spare on the PC it is the card's own that is full, and waiting may never free it.
                if (counts && engine.IsUsingGpu && !Services.Diagnostics.SystemMemory.NearlyFull &&
                    _ocrRecoveryPolicy.RecordError())
                    ScheduleOcrRuntimeRecovery(error);
                return true;
            }

            _lastOcrBinaryFrame?.Dispose();
            _lastOcrBinaryFrame = null;
            // The reader that replaced this one starts clean and at once.
            if (deviceLost || replaced) return false;

            bool timedOut = cancelled || IsOcrTimeout(error);
            _nextOcrAttemptUtc = DateTime.UtcNow + _ocrRecoveryPolicy.NextPause(timedOut);
            if (_readFailureLog.ShouldLog(timedOut ? "timeout" : error.GetType().FullName + "|" + error.Message, out _))
            {
                string reader = $"provider={data?.engine?.ExecutionProvider ?? "unknown"}, model={data?.engine?.ModelName ?? "unknown"}";
                if (timedOut)
                    Logger.Log.Warn($"OCR exceeded the {OcrInferenceTimeoutSeconds}s live-frame limit; {reader}. {error.Message}");
                else if (engine != null || !_engineReady) // A rebuild took the reader away just before the read.
                    Logger.Log.Warn($"OCR read failed; {reader}. {error}");
                else // Not the reader but our own code around it, which no rebuild mends.
                    Logger.Log.Error($"Handling a read failed; {reader}.", error);
            }

            bool recover = false;
            if (timedOut)
            {
                NotePcCheck(Services.Diagnostics.PcCheck.Default.RecordTimeout(OcrInferenceTimeoutSeconds * 1000.0));
                if (counts) recover = _ocrRecoveryPolicy.RecordTimeout(DateTime.UtcNow).ShouldRecover;
            }
            else if (counts) recover = _ocrRecoveryPolicy.RecordError();
            if (recover) ScheduleOcrRuntimeRecovery(timedOut ? null : error);
            return false;
        }

        private static bool IsOcrTimeout(Exception error)
        {
            for (Exception current = error; current != null; current = current.InnerException)
            {
                if (current is OperationCanceledException || current is TimeoutException)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Runtime safety net for a provider which initializes successfully but
        /// repeatedly stalls or fails on real frames.
        ///
        /// Level 1 (GPU → CPU) lasts for the session. A stall is also kept as a
        /// strike, and a second session with one quarantines the GPU for this
        /// version (<see cref="OcrGpuQuarantine.RuntimeStall"/>), so a card that
        /// always stalls is not tried at every launch. Reads that threw give no
        /// strike. Level 2 (v6 → v4 on CPU) stays session-local: the model
        /// preference is the user's own choice and a CPU stall is far more
        /// likely to be transient machine load.
        /// The user's <c>UseGpuOcr</c> value is never overwritten.
        /// </summary>
        /// <param name="readError">What the reads threw; null when they timed out.</param>
        private void ScheduleOcrRuntimeRecovery(Exception readError)
        {
            PaddleOCREngine current = data?.engine;
            if (current == null)
                return;

            int nextLevel;
            string profileOverride;
            string reason;
            if (current.IsUsingGpu)
            {
                nextLevel = 1;
                profileOverride = null;
                reason = readError == null
                    ? "DirectML timed out repeatedly; rebuilding the selected OCR model on CPU"
                    : "DirectML read failed; rebuilding the selected OCR model on CPU for this session";
            }
            else if (readError != null)
            {
                // Nothing left to switch to: the pauses keep trying. Once a run at Error, a person should look.
                if (Interlocked.Exchange(ref _processorFailureTold, 1) == 0)
                    Logger.Log.Error("OCR reads keep failing on the processor", readError);
                return;
            }
            else if (current.ModelName?.IndexOf("v6", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                nextLevel = 2;
                profileOverride = OcrModelProfiles.CompatibilityId;
                reason = "PP-OCRv6 timed out repeatedly on CPU; loading the compatibility model";
            }
            else
            {
                // Once per run: a Warn line, one report and the Start line (PcCheck), plus the tray at most once a week.
                if (Services.Diagnostics.PcCheck.Default.RecoveryExhausted())
                    ShowPcCheckBalloon(Services.Diagnostics.PcReason.RecoveryExhausted);
                return;
            }

            if (nextLevel <= Volatile.Read(ref _runtimeOcrRecoveryLevel) ||
                Environment.TickCount64 < Volatile.Read(ref _rebuildHeldUntil) ||
                Interlocked.CompareExchange(ref _runtimeOcrRecoveryInFlight, 1, 0) != 0)
                return;

            Logger.Log.Warn(reason + ".");
            if (nextLevel == 1)
            {
                OcrGpuQuarantine.RuntimeStall(
                    $"DirectML stalled on live frames (model {current.ModelName ?? "unknown"}, " +
                    $"{OcrInferenceTimeoutSeconds}s watchdog)",
                    counts: readError == null && !Services.Diagnostics.SystemMemory.NearlyFull);
            }
            KickOffEngineInit(
                forceCpuForSession: true,
                profileOverride: profileOverride,
                runtimeRecoveryLevel: nextLevel);
        }

        /// <summary>
        /// A read failed because Windows took the GPU device away: the DirectML sessions never work again,
        /// so rebuild them once (GPU, else the processor for this session; never the quarantine, the GPU is not at
        /// fault). True when <paramref name="error"/> was a device loss, which the caller then logs as Warn, not Error.
        /// </summary>
        /// <param name="failedEngine">The engine the read ran on: a late failure from a replaced one changes nothing.</param>
        private bool TryRecoverFromOcrDeviceLoss(Exception error, PaddleOCREngine failedEngine, string where)
        {
            if (!GI_Subtitles.Services.OCR.OcrDeviceLoss.IsDeviceLost(error)) return false;
            if (failedEngine == null || !ReferenceEquals(failedEngine, data?.engine))
            {
                Logger.Log.Warn($"OCR {where} failed on a lost GPU device, on a reader that was already replaced.");
                return true;
            }
            if (!failedEngine.IsUsingGpu) return false;

            // In-flight first, so a read that loses this race does not use up the GPU rebuild.
            if (Interlocked.CompareExchange(ref _runtimeOcrRecoveryInFlight, 1, 0) != 0)
            {
                Logger.Log.Warn($"OCR {where} failed on a lost GPU device; the reader is already being rebuilt.");
                return true;
            }

            Count(UsageItems.ReaderDeviceLost);
            bool onGpu = _ocrDeviceLossPolicy.Decide(DateTime.UtcNow) ==
                         GI_Subtitles.Services.OCR.OcrDeviceLossAction.RebuildOnGpu;
            Logger.Log.Warn(
                $"OCR {where} failed: the GPU device was lost ({error.GetType().Name}: {error.Message}). " +
                (onGpu
                    ? "Rebuilding the reader on the GPU."
                    : $"Lost again within {GI_Subtitles.Services.OCR.OcrDeviceLossPolicy.Cooldown.TotalMinutes:F0} min; " +
                      "reading on the processor until Kaption restarts."));
            void Rebuild() => KickOffEngineInit(
                forceCpuForSession: !onGpu,
                runtimeRecoveryLevel: onGpu ? 0 : 1,
                deviceLossNote: onGpu ? "GPU tried again" : "lost twice in a short time");
            if (Dispatcher.CheckAccess()) Rebuild();
            else Dispatcher.BeginInvoke(new Action(Rebuild));
            return true;
        }

        // Memo for the foreground process name. See ResolveForegroundProcessName.
        private IntPtr _fgCachedWindow = IntPtr.Zero;
        private uint _fgCachedPid;
        private string _fgCachedProcessName = string.Empty;

        // Reused by GetForegroundTarget; the OCR tick is single-threaded on the
        // WPF dispatcher, so one buffer is safe and saves a 256-char allocation
        // on every tick.
        private readonly StringBuilder _fgTitleBuffer = new StringBuilder(256);

        /// <summary>
        /// Foreground process name for <paramref name="pid"/>, memoized on
        /// (<paramref name="hwnd"/>, <paramref name="pid"/>).
        ///
        /// <para><b>Why the memo matters more than it looks.</b>
        /// <see cref="Process.GetProcessById"/> resolves through
        /// <c>NtQuerySystemInformation(SystemProcessInformation)</c>, which
        /// snapshots every process and every thread on the machine under kernel
        /// scheduler locks — hundreds of processes, thousands of threads, a
        /// query-then-fill retry, and a few hundred KB of returned data. It is
        /// 0.5-3 ms. <see cref="GetForegroundTarget"/> is called on every timer
        /// tick, BEFORE the re-entrancy gate, so it ran 10-17 times a second
        /// regardless of whether OCR was even eligible — to answer a question
        /// that changes when the user alt-tabs.</para>
        ///
        /// <para>Keyed on the window handle as well as the PID because a PID can
        /// in principle be recycled; requiring both to be unchanged makes a
        /// stale hit require handle reuse AND pid reuse simultaneously.</para>
        /// </summary>
        private string ResolveForegroundProcessName(IntPtr hwnd, uint pid)
        {
            if (pid == 0) return string.Empty;
            if (hwnd == _fgCachedWindow && pid == _fgCachedPid) return _fgCachedProcessName;

            string resolved = string.Empty;
            try
            {
                using var process = Process.GetProcessById((int)pid);
                resolved = process.ProcessName;
            }
            catch (Exception ex)
            {
                if (Logger.IsDebugEnabled)
                {
                    Logger.Log.Debug($"Foreground process lookup failed for PID {pid}: {ex.Message}");
                }
                // Cache the failure too. A PID we cannot open (elevated, or
                // already exited) would otherwise re-pay the full snapshot cost
                // on every subsequent tick for as long as it stays foreground.
            }

            _fgCachedWindow = hwnd;
            _fgCachedPid = pid;
            _fgCachedProcessName = resolved;
            return resolved;
        }

        private volatile IntPtr _foregroundGameForChat;
        private GI_Subtitles.Services.Detection.ForegroundTarget GetForegroundTarget()
        {
            IntPtr fg = GetForegroundWindow();
            _foregroundWindow = fg;
            var target = ClassifyForegroundWindow(fg);
            _foregroundGameForChat = target == GI_Subtitles.Services.Detection.ForegroundTarget.Game ? fg : IntPtr.Zero;
            return target;
        }

        /// <summary>The game, Kaption or something else, for a window in front (UI thread: shares the memo and buffer).</summary>
        private GI_Subtitles.Services.Detection.ForegroundTarget ClassifyForegroundWindow(IntPtr fg)
        {
            try
            {
                if (fg == IntPtr.Zero)
                    return GI_Subtitles.Services.Detection.ForegroundTarget.Other;

                GetWindowThreadProcessId(fg, out uint fgPid);
                StringBuilder sb = _fgTitleBuffer;
                sb.Clear();
                GetWindowText(fg, sb, sb.Capacity);
                string processName = ResolveForegroundProcessName(fg, fgPid);

                string gameKey = Config.Get<string>("Game", Game ?? "Genshin");
                var profile = GI_Subtitles.Services.Detection.GameRegionProfile.Get(gameKey);
                return GI_Subtitles.Services.Detection.GameForegroundClassifier.Classify(
                    fgPid,
                    (uint)Environment.ProcessId,
                    processName,
                    _knownGameProcessIds.Contains(fgPid),
                    sb.ToString(),
                    profile,
                    _gameGateBypassedThisSession,
                    Config.Get("DevSkipGameGate", false));
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Foreground-window classification failed: {ex.Message}");
                return GI_Subtitles.Services.Detection.ForegroundTarget.Other;
            }
        }

        public void GetOCR(object sender, EventArgs e)
        {
            // Apply per-game/user pacing to the actual capture timer, not only
            // to the inference throttle. This is especially important for HSR,
            // whose short lines can disappear before a hard-coded 200 ms tick.
            TimeSpan desiredCaptureInterval = MinOcrInterval;
            if (OCRTimer.Interval != desiredCaptureInterval)
                OCRTimer.Interval = desiredCaptureInterval;

            WarmDialogueContextIfNew();

            if (notify.isContextMenuOpen)
            {
                return;
            }
            // Runtime guard is in "drag me" mode — the subtitle box is
            // showing its last translation over the dialogue area and the
            // user is about to move it. Running OCR here would feed the
            // existing translated text straight back into the matcher, so
            // the guard pauses the loop entirely until the user resolves
            // the overlap. CheckRuntimeOverlapAndApply (called from
            // layout updates + Window_MouseDown drag-completion) is what
            // clears this flag.
            if (_inRuntimeOverlapDragMode)
            {
                return;
            }
            // Credit this tick toward the referral active-seconds accumulator
            // BEFORE the foreground check so the window anchor advances
            // regardless of whether we actually OCR'd. Gating on foreground
            // would keep the anchor stuck while the user alt-tabs, and the
            // NEXT in-foreground tick would then credit the whole absence.
            AccumulateActiveOcrTick();

            // Pause capture for every non-game foreground window. Keep the
            // overlay visible while Kaption's own settings are focused (live
            // appearance preview), but hide it on desktop/other applications.
            var foregroundTarget = GetForegroundTarget();
            if (foregroundTarget != GI_Subtitles.Services.Detection.ForegroundTarget.Game)
            {
                if (foregroundTarget == GI_Subtitles.Services.Detection.ForegroundTarget.Other &&
                    !_hiddenForFocusLoss && _subtitleVisible)
                {
                    _hiddenForFocusLoss = true;
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        SubtitleBackground.Visibility = Visibility.Collapsed;
                    }));
                }
                else if (foregroundTarget == GI_Subtitles.Services.Detection.ForegroundTarget.Kaption &&
                         _hiddenForFocusLoss && _subtitleVisible)
                {
                    _hiddenForFocusLoss = false;
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        SubtitleBackground.BeginAnimation(OpacityProperty, null);
                        SubtitleBackground.Opacity = 1;
                        SubtitleBackground.Visibility = Visibility.Visible;
                    }));
                }
                return;
            }
            // Game regained focus — restore subtitle if it was hidden for focus loss
            if (_hiddenForFocusLoss)
            {
                _hiddenForFocusLoss = false;
                if (_subtitleVisible)
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        SubtitleBackground.BeginAnimation(OpacityProperty, null);
                        SubtitleBackground.Opacity = 1;
                        SubtitleBackground.Visibility = Visibility.Visible;
                    }));
                }
            }
            // The dialogue frame (Ctrl+Shift+D) is drawn over the area being read, and Windows 10 keeps it in the
            // capture: nothing is read through it. While the frame still took the foreground, the check above
            // paused these ten seconds the same way. Below that check, so a player who leaves the game while the
            // frame is up still has the subtitle hidden behind them, and shown again when they are back.
            if (notify.IsRegionOverlayOpen)
            {
                return;
            }
            // The game's window moved or changed size: no read until it is still and the area is placed on it again.
            if (HoldReadForDialogueArea()) return;
            if (_ocrMemoryBackoff.Paused(Environment.TickCount64)) return;
            if (Interlocked.Exchange(ref OCR_TIMER, 1) == 0)
            {
                if (!_engineReady || data?.LocalReaderMismatch == true) { Interlocked.Exchange(ref OCR_TIMER, 0); return; }
                // Belt-and-braces: Start-path gates should have prevented us
                // from entering the loop without a region, but if Region is
                // ever wiped at runtime (e.g. user re-runs Select Region and
                // cancels mid-flow), bail out cleanly and halt the timer rather
                // than throw IndexOutOfRangeException 5× per second until the
                // log rotates. The user still has Stop available and can fix
                // the region via Dashboard → Select Region.
                if (!HasConfiguredRegion())
                {
                    Interlocked.Exchange(ref OCR_TIMER, 0);
                    try
                    {
                        OCRTimer.Stop();
                        UITimer.Stop();
                        EndReadingSession("region cleared");
                        HideSubtitleNow();
                        SwitchIcon("kaption.ico");
                        Logger.Log.Warn("OCR stopped: capture region was cleared while running.");
                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            NotifyStoppedByApp();
                            data?.UpdateDashboardStatus();
                        }));
                    }
                    catch (Exception ex) { Logger.Log.Warn($"Auto-stop after region loss failed: {ex.Message}"); }
                    return;
                }
                // Subtitles over the game's text: the read check runs here when one is due. It lets input through
                // while it waits, so a tick that ran one reads nothing and the next tick starts from the guards above.
                if (RunOverlayReadCheckIfDue()) { Interlocked.Exchange(ref OCR_TIMER, 0); return; }
                // Scope the runtime into SustainedLowLatency for the duration of the tick so
                // GC avoids blocking Gen2 / LOH compactions while capture + preprocess + OCR
                // are running. Disposed via using => previous mode restored even if we throw.
                // See Core/Runtime/LatencyModeScope.cs for why restore is load-bearing.
                using (LatencyModeScope.SustainedLowLatency())
                {
                try
                {
                    // One capture tick: its reads (dialogue, answers, the screen watch) share one entry of mask history.
                    _overlayAreaHistory.NextTick();
                    FitDetectorToArea();
                    Bitmap target;
                    bool isRegion2Valid = notify.Region2 != null && notify.Region2.Length == 4 &&
                                         int.TryParse(notify.Region2[2], out int region2Width) && region2Width > 0 &&
                                         int.TryParse(notify.Region2[3], out int region2Height) && region2Height > 0;

                    if (failedCount > 4 && isRegion2Valid)
                    {
                        if (usingRegion2)
                        {
                            target = CaptureAndMask(notify.Region);
                        }
                        else
                        {
                            target = CaptureAndMask(notify.Region2);
                        }
                        Interlocked.Exchange(ref failedCount, 0);
                        usingRegion2 = !usingRegion2;
                    }
                    else
                    {
                        if (usingRegion2 && isRegion2Valid)
                        {
                            target = CaptureAndMask(notify.Region2);
                        }
                        else
                        {
                            target = CaptureAndMask(notify.Region);
                        }
                    }

                    // Capture answer region alongside main region (both on UI thread).
                    // Feature flag short-circuits before the Config read so the entire
                    // answer pipeline (region capture → OCR → translation → display)
                    // stays cold while the feature is temporarily off.
                    Bitmap answerTarget = null;
                    bool answerEnabled = FeatureAnswerTranslationEnabled
                        && Config.Get("EnableAnswerTranslation", false);
                    var answerRegion = notify.AnswerRegion;
                    bool isAnswerRegionValid = answerEnabled && answerRegion != null && answerRegion.Length == 4 &&
                        int.TryParse(answerRegion[2], out int ansRegW) && ansRegW > 0 &&
                        int.TryParse(answerRegion[3], out int ansRegH) && ansRegH > 0;
                    if (isAnswerRegionValid)
                    {
                        try { answerTarget = CaptureAndMask(answerRegion); }
                        catch (Exception ex)
                        {
                            if (!App.TryHandleFileBlock(ex)) Logger.Log.Error($"Answer capture failed: {ex.Message}");
                        }
                    }

                    // What else the player asked Kaption to read off the game screen (the stamina number): the screen
                    // watch copies the small rectangles that are due out of the frame these captures already hold and
                    // reads them off this thread (MainWindow.Assist.cs). After the dialogue captures, so their frame
                    // is untouched; one comparison when nothing is switched on.
                    _assist?.OnCaptureTick();

                    bool passedToOcr = false;
                    Mat frameMat = null;
                    Mat currentBinary = null;
                    Mat diffFrame = null;
                    try
                    {
                        // DXGI access can be revoked transiently (Ctrl+Alt+Del, UAC prompt,
                        // display mode change, vendor driver update). When that happens the
                        // backend re-initializes on the next call, but the current frame may
                        // come back null. Fall through to the finally block (which disposes
                        // target/answerTarget/frameMat/etc.) instead of letting
                        // BitmapConverter.ToMat throw ArgumentNullException("src") on null.
                        if (target == null)
                        {
                            Logger.Log.Debug("Capture returned null bitmap (transient DXGI state) — skipping tick");
                            _sessionEvidence.OnGameFrame(black: true, Environment.TickCount64);
                        }
                        else
                        {
                        frameMat = target.ToMat();
                        currentBinary = PreprocessToBinary(frameMat);

                        if (currentBinary == null || currentBinary.Empty())
                        {
                            NoteGameFrame(frameMat, 0);
                            if (!_isOcrRunning)
                            {
                                if (IsOcrIntervalReady())
                                {
                                    SetWindowPos(new WindowInteropHelper(this).Handle, -1, 0, 0, 0, 0, TopmostNoActivate);
                                    TriggerOcrAsync(frameMat.Clone(), target, answerTarget, null);
                                    passedToOcr = true;
                                }
                                else if (debug)
                                {
                                    Logger.Log.Debug("Skip OCR (fallback) due to min interval limit");
                                }
                            }
                        }
                        else
                        {
                            int currentForegroundPixels = Cv2.CountNonZero(currentBinary);
                            NoteGameFrame(frameMat, currentForegroundPixels);
                            // Change vs previous frame, as fed to OcrTriggerGate:
                            //   null              = no previous frame yet (counts as stable)
                            //   PositiveInfinity  = incomparable (size/channel change) => maximally changed
                            double? changeVsPrevious = null;
                            if (_lastBinaryFrame != null)
                            {

                                if (currentBinary.Size() != _lastBinaryFrame.Size() ||
            currentBinary.Channels() != _lastBinaryFrame.Channels())
                                {
                                    changeVsPrevious = double.PositiveInfinity;
                                    if (debug)
                                    {
                                        Logger.Log.Debug("Last binary frame size mismatch, reset cache");
                                    }
                                }
                                else
                                {
                                    diffFrame = MatPool.Default.Rent(
                                        currentBinary.Rows, currentBinary.Cols, currentBinary.Type());
                                    Cv2.Absdiff(currentBinary, _lastBinaryFrame, diffFrame);
                                    int nonZeroPrev = Cv2.CountNonZero(diffFrame);
                                    double changePrev = BinaryFrameMetrics.NormalizedChangeRatio(
                                        nonZeroPrev,
                                        currentForegroundPixels,
                                        Cv2.CountNonZero(_lastBinaryFrame),
                                        diffFrame.Rows * diffFrame.Cols);
                                    if (debug)
                                    {
                                        Logger.Log.Debug($"Subtitle changeRatio(prev)={changePrev:F4}");
                                    }
                                    changeVsPrevious = changePrev;
                                }

                            }

                            double? changeVsOcrBaseline = null;
                            if (_lastOcrBinaryFrame != null)
                            {
                                if (currentBinary.Size() != _lastOcrBinaryFrame.Size() ||
            currentBinary.Channels() != _lastOcrBinaryFrame.Channels())
                                {
                                    changeVsOcrBaseline = double.PositiveInfinity;
                                    if (debug)
                                    {
                                        Logger.Log.Debug("Last binary frame size mismatch, run ocr");
                                    }
                                }
                                else
                                {
                                    Mat diffToOcr = MatPool.Default.Rent(
                                        currentBinary.Rows, currentBinary.Cols, currentBinary.Type());
                                    try
                                    {
                                        Cv2.Absdiff(currentBinary, _lastOcrBinaryFrame, diffToOcr);
                                        int nonZeroOcr = Cv2.CountNonZero(diffToOcr);
                                        double changeOcr = BinaryFrameMetrics.NormalizedChangeRatio(
                                            nonZeroOcr,
                                            currentForegroundPixels,
                                            Cv2.CountNonZero(_lastOcrBinaryFrame),
                                            diffToOcr.Rows * diffToOcr.Cols);
                                        if (debug)
                                        {
                                            Logger.Log.Debug($"Subtitle changeRatio(ocr)={changeOcr:F4}");
                                        }
                                        changeVsOcrBaseline = changeOcr;
                                    }
                                    finally
                                    {
                                        MatPool.Default.Return(diffToOcr);
                                    }
                                }
                            }

                            if (_lastBinaryFrame != null)
                            {
                                _lastBinaryFrame.Dispose();
                            }
                            _lastBinaryFrame = currentBinary.Clone();

                            // Windowed stability catches typewriter animation: characters
                            // accumulate across the window even when single-frame diffs
                            // (~0.3%/char) stay under the threshold.
                            _stabilityBuffer.Enqueue(currentBinary.Clone());
                            double? changeOverWindowRatio = null;
                            if (_stabilityBuffer.Count > StabilityWindowSize)
                            {
                                Mat oldFrame = _stabilityBuffer.Dequeue();
                                if (currentBinary.Size() == oldFrame.Size() &&
                                    currentBinary.Channels() == oldFrame.Channels())
                                {
                                    Mat windowDiff = MatPool.Default.Rent(
                                        currentBinary.Rows, currentBinary.Cols, currentBinary.Type());
                                    try
                                    {
                                        Cv2.Absdiff(currentBinary, oldFrame, windowDiff);
                                        int nonZero = Cv2.CountNonZero(windowDiff);
                                        double changeOverWindow = BinaryFrameMetrics.NormalizedChangeRatio(
                                            nonZero,
                                            currentForegroundPixels,
                                            Cv2.CountNonZero(oldFrame),
                                            windowDiff.Rows * windowDiff.Cols);
                                        changeOverWindowRatio = changeOverWindow;
                                        if (debug)
                                        {
                                            Logger.Log.Debug($"Stability window changeRatio={changeOverWindow:F4}");
                                        }
                                    }
                                    finally
                                    {
                                        MatPool.Default.Return(windowDiff);
                                    }
                                }
                                oldFrame.Dispose();
                            }

                            var gateDecision = _ocrGate.Evaluate(new GI_Subtitles.Services.OCR.OcrTriggerGate.Inputs
                            {
                                ChangeVsPrevious = changeVsPrevious,
                                ChangeVsOcrBaseline = changeVsOcrBaseline,
                                ChangeOverWindow = changeOverWindowRatio,
                                HasSingleChainPrediction = data.ContextEngine?.IsLoaded == true
                                    && data.ContextEngine.HasSingleChainPrediction,
                                StableFramesChain = GI_Subtitles.Services.Detection.GameOcrTuning.StableFramesChain(),
                                StableFramesDefault = GI_Subtitles.Services.Detection.GameOcrTuning.StableFramesDefault(),
                                ForceOcrAfterSeconds = ForceOcrAfterChangeSeconds,
                                NowUtc = DateTime.UtcNow,
                            });

                            bool changedVsOcr = gateDecision.ChangedVsOcr;
                            bool isStableOverWindow = gateDecision.StableOverWindow;
                            bool forceOcr = gateDecision.Forced;

                            // The line that was held back is whole: show it now, not on the next UI tick.
                            if (_typingWatch.Look(_lastOcrBinaryFrame, currentBinary, changedVsOcr)) UpdateText(null, null);

                            if (gateDecision.ChangedVsOcrJustStarted
                                && Config.Get("PredictivePreDisplay", false)
                                && data.ContextEngine?.IsLoaded == true
                                && data.ContextEngine.HasSingleChainPrediction)
                            {
                                var pred = data.ContextEngine.GetSingleChainPrediction();
                                if (pred != null && !string.IsNullOrEmpty(pred.Value.Translation))
                                {
                                    _predictedContent = SubtitleComposer.Prediction(
                                        LayersFor(data.Matcher), pred.Value.EnText, pred.Value.Translation);
                                    if (Logger.IsDebugEnabled)
                                    {
                                        Logger.Log.Debug(Logger.Dialogue($"Predictive pre-display: \"{pred.Value.Translation}\""));
                                    }
                                }
                            }
                            else if (!changedVsOcr)
                            {
                                _predictedContent = null;
                            }

                            if (gateDecision.ReadyForOcr)
                            {
                                if (!_isOcrRunning && IsOcrIntervalReady())
                                {
                                    _ocrGate.NotifyOcrStarted();
                                    _typingWatch.ReadStarted(forceOcr &&
                                        Services.Detection.GameRegionProfile.ForCurrentGame().WatchesTyping);
                                    _lastOcrWasFullyStable = isStableOverWindow;

                                    if (Logger.IsDebugEnabled)
                                    {
                                        Logger.Log.Debug(forceOcr
                                            ? $"Forced OCR re-check (screen changed >{ForceOcrAfterChangeSeconds:F1}s without stability)"
                                            : isStableOverWindow
                                                ? "Subtitle stable over window, start OCR"
                                                : $"Subtitle eager preview ({gateDecision.StableFramesNeeded}+ stable frames), start OCR");
                                    }
                                    SetWindowPos(new WindowInteropHelper(this).Handle, -1, 0, 0, 0, 0, TopmostNoActivate);
                                    var readFrame = frameMat.Clone();
                                    Mat baseline;
                                    try { baseline = currentBinary.Clone(); }
                                    catch
                                    {
                                        readFrame.Dispose();
                                        throw;
                                    }
                                    TriggerOcrAsync(readFrame, target, answerTarget, baseline);
                                    passedToOcr = true;
                                }
                                else if (debug)
                                {
                                    // Fires on every 100 ms tick while an OCR pass is in flight,
                                    // so it must stay behind the Debug flag: ungated it floods
                                    // the in-memory ring buffer that feeds diagnostic bundles.
                                    Logger.Log.Debug("Subtitle changed/stable but skip OCR due to running or min interval limit");
                                }
                            }
                            else
                            {
                                // Clear stale subtitle when screen has changed but OCR hasn't run yet
                                // This prevents the old translation from lingering during dialogue transitions
                                if (changedVsOcr && _ocrGate.ChangedVsOcrSince > DateTime.MinValue
                                    && (DateTime.UtcNow - _ocrGate.ChangedVsOcrSince).TotalSeconds > ClearStaleSubtitleSeconds
                                    && ocrText.Length > 1)
                                {
                                    ocrText = "";
                                    _translatedAnswers = null;
                                    _predictedContent = null;
                                }

                                if (debug)
                                {
                                    Logger.Log.Debug("Subtitle considered unstable or unchanged vs OCR, skip OCR");
                                }
                            }
                        }
                        } // end else (target != null)
                    }
                    finally
                    {
                        bool answerPassedToAsync = false;

                        // Independent answer region polling: when dialogue is stable
                        // (not triggering full OCR) but answer region may have changed
                        if (!passedToOcr && answerTarget != null && ocrText.Length > 1 && !GameUiTextFilter.IsLikelyGameUI(ocrText)
                            && !_isAnswerOcrRunning && !_isOcrRunning
                            && (DateTime.UtcNow - _lastAnswerOcrTime).TotalMilliseconds > 400)
                        {
                            // Quick change detection: pixel sum comparison
                            try
                            {
                                using (var answerMat = answerTarget.ToMat())
                                using (var gray = new Mat())
                                {
                                    Cv2.CvtColor(answerMat, gray, OpenCvSharp.ColorConversionCodes.BGR2GRAY);
                                    long pixelSum = (long)gray.Sum().Val0;
                                    if (Math.Abs(pixelSum - _lastAnswerPixelSum) > pixelSum / 20) // >5% change
                                    {
                                        _lastAnswerPixelSum = pixelSum;
                                        RunAnswerOnlyOcrAsync(answerTarget);
                                        answerPassedToAsync = true;
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                if (!App.TryHandleFileBlock(ex)) Logger.Log.Error($"Answer change detection failed: {ex.Message}");
                            }
                        }

                        if (!passedToOcr)
                        {
                            ReleaseCapturedBitmap(target);
                            // answerTarget is also pool-rented now — Return instead of Dispose
                            // so both buckets stay populated across ticks.
                            if (!answerPassedToAsync) ReleaseCapturedBitmap(answerTarget);
                        }

                        frameMat?.Dispose();
                        currentBinary?.Dispose();
                        if (diffFrame != null)
                        {
                            MatPool.Default.Return(diffFrame);
                        }
                    }
                }
                catch (Exception ex) when (OcrMemoryBackoff.IsAllocationFailure(ex))
                {
                    PauseAfterOcrAllocationFailure("capture", ex);
                }
                catch (Exception ex)
                {
                    // Per-tick catch-all. Throttled per distinct exception so a
                    // stuck capture backend can't write a stack trace 5×/s for
                    // an hour; a genuinely new failure still logs immediately.
                    string key = ex.GetType().FullName + "|" + ex.Message;
                    if (!App.TryHandleFileBlock(ex) && _ocrTickFailureLog.ShouldLog(key, out int suppressed))
                    {
                        if (suppressed > 0)
                            Logger.Log.Error($"OCR tick failed{_ocrTickFailureLog.SuppressionSuffix(suppressed)}", ex);
                        else
                            Logger.Log.Error(ex);
                    }
                }
                } // end using LatencyModeScope — restore default GC latency before releasing tick gate
                Interlocked.Exchange(ref OCR_TIMER, 0);
            }
        }

        public void UpdateWindowPosition()
        {
            // Guard against fresh installs where notify.Region is empty/null
            // because the user hasn't picked a capture region yet. Returning
            // early is safe — Main window just keeps its default placement
            // until a region is configured. Without this guard, clicking
            // "Start translating" in the setup wizard before selecting a
            // region crashed with IndexOutOfRangeException.
            // Mirrors the same check already present in UpdateWindowHeightAndTop.
            if (notify?.Region == null || notify.Region.Length < 4 || _dragging) return;

            // Base vertical position near the OCR region; precise Top/Height
            // will be adjusted later. Default matches the layout-engine
            // PadVertical default below so a fresh install lands the overlay
            // in the same spot whichever path renders it first. The old
            // `Config.GetPad()` (no arg, default 0) caused the overlay to
            // start at the raw OCR-region top until the user nudged the
            // slider, which then wrote the pad and re-rendered correctly.
            //
            // The default is per-game: -140 clears a Genshin dialogue panel
            // but not the taller overlay that Zenless's long centred captions
            // wrap to. See GameRegionProfile.SubtitlePadVertical.
            // 2.6: the panel grows away from the game's dialogue (OverlayPlacement); a one-line subtitle with a name
            // still lands where this offset always put it.
            double baseTop = OverlayPlacement.WindowTop(
                Convert.ToInt16(notify.Region[1]) / Scale,
                Convert.ToInt16(notify.Region[3]) / Scale,
                Config.GetPad(Services.Detection.GameRegionProfile.ForCurrentGame().SubtitlePadVertical),
                _referenceWindowHeight,
                this.Height > 0 && !double.IsNaN(this.Height) ? this.Height : _referenceWindowHeight);

            if (PanelScreen() is var (screen, scale, centre))
            {
                // Width based on OCR region width with extra padding
                double width = Convert.ToInt16(notify.Region[2]) / scale + 200;

                // Automatic mode: centred on the game's window, so the panel stays over a windowed game. The offset a drag
                // saves is measured from this same centre (PersistManualPadAfterDrag), so an area change never moves it.
                this.Left = OverlayPlacement.WindowLeft(centre, width, ReachablePad(scale, centre));
                this.Width = width;
                this.Top = baseTop;
            }
            // Height is now content-driven; do not hard-code here

            // Runtime overlap guard: if Config.Pad puts the overlay inside
            // the capture region, hide it and show the red alert. Mirrors
            // the call at the end of UpdateWindowHeightAndTop.
            CheckRuntimeOverlapAndApply();
        }

        /// <summary>
        /// True when the user has a 4-component capture region configured
        /// (picked via the setup wizard or Dashboard -> Select region).
        /// Used to gate flows that would otherwise crash on empty Region.
        /// </summary>
        private bool HasConfiguredRegion()
        {
            return GI_Subtitles.Services.Detection.CaptureRegionValidator.TryParse(
                notify?.Region, out _, out _, out _, out _);
        }

        /// <summary>
        /// Adjust window Height and Top based on actual subtitle content size.
        /// Uses the layout engine for safe zone protection (MaxHeight, auto-shrink, screen clamping).
        /// </summary>
        internal void UpdateWindowHeightAndTop()
        {
            Dispatcher.BeginInvoke(new Action(UpdateWindowHeightAndTopNow), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        /// <summary>
        /// The same layout, done now: UpdateText calls this so the window is sized and placed in the same frame as the
        /// new line. (Queued at Loaded priority it ran after the render, so every line change showed one frame of the
        /// new text in the old panel, then the panel jumped.)
        /// </summary>
        internal void UpdateWindowHeightAndTopNow()
        {
            try
            {
                if (notify?.Region == null || notify.Region.Length < 4 || _dragging) return;

                // The monitor the panel is on (UpdateWindowPosition): the game's, for a windowed game across two.
                Screen targetScreen = PanelScreen()?.Screen ?? Screen.PrimaryScreen;

                double screenScale = GetScaleForScreen(targetScreen);
                int fontSize = Config.Get<int>("Size", SubtitleOverlayDefaults.FontSize);
                double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;

                // Get detected text blocks for Embedded Illusion mode
                var detectedBlocks = _lastDetectedText?.DialogueBlocks;

                var layoutParams = new SubtitleLayoutParams
                {
                    Text = SubtitleText.Text,
                    // A pair with nobody named stands in the name's place and takes the same height.
                    Header = HeaderText.Visibility == Visibility.Visible ? HeaderText.Text : SubtitleBackground.WordText.Text,
                    FontSize = fontSize,
                    CaptureRegion = new int[]
                    {
                        Convert.ToInt16(notify.Region[0]),
                        Convert.ToInt16(notify.Region[1]),
                        Convert.ToInt16(notify.Region[2]),
                        Convert.ToInt16(notify.Region[3])
                    },
                    Scale = Scale,
                    // Per-game default; a user-set Pad still wins.
                    PadVertical = Config.GetPad(
                        Services.Detection.GameRegionProfile.ForCurrentGame().SubtitlePadVertical),
                    PadHorizontal = Config.GetPadHorizontal(0),
                    ScreenBounds = new System.Windows.Rect(
                        targetScreen.Bounds.Left / screenScale,
                        targetScreen.Bounds.Top / screenScale,
                        targetScreen.Bounds.Width / screenScale,
                        targetScreen.Bounds.Height / screenScale),
                    MaxHeight = Config.Get<int>("MaxOverlayHeight", SubtitleOverlayDefaults.MaxOverlayHeight),
                    MaxWidth = Config.Get<int>("MaxOverlayWidth", SubtitleOverlayDefaults.MaxOverlayWidth),
                    AutoShrinkText = Config.Get<bool>("AutoShrinkText", SubtitleOverlayDefaults.AutoShrinkText),
                    MinFontSize = SubtitleOverlayDefaults.MinFontSize,
                    StrokeThickness = SubtitleText.StrokeThickness,
                    PixelsPerDip = pixelsPerDip,
                    DetectedBlocks = detectedBlocks,
                    PreferredMaxLines = SubtitleOverlayDefaults.PreferredMaxLines,
                };
                // Auto-shrink measures the real panel: this face, its spacing and the balanced lines.
                layoutParams.MeasureContent = (size, textWidth) => MeasurePanelAt(size, textWidth, layoutParams);

                var layout = _layoutEngine.CalculateLayout(layoutParams);

                // Font size: the saved size, or what auto-shrink chose (the tag and answers follow).
                SubtitleBackground.SetTextSize(layout.EffectiveFontSize);

                // Apply max text width constraint
                if (layout.EffectiveMaxTextWidth > 0)
                {
                    SubtitleText.MaxTextWidth = layout.EffectiveMaxTextWidth;
                    HeaderText.MaxTextWidth = layout.EffectiveMaxTextWidth;
                    AnswerText.MaxTextWidth = layout.EffectiveMaxTextWidth;
                }

                {
                    // Content-driven height with screen clamping
                    SubtitleBackground.Measure(new System.Windows.Size(this.ActualWidth, double.PositiveInfinity));
                    double contentHeight = SubtitleBackground.DesiredSize.Height;
                    if (contentHeight <= 0)
                        contentHeight = fontSize + 30;

                    double desiredHeight = contentHeight + 10;

                    // Expand max height for visible answer section
                    double effectiveMaxHeight = layout.Height;
                    if (AnswerText.Visibility == Visibility.Visible && effectiveMaxHeight > 0)
                    {
                        AnswerText.Measure(new System.Windows.Size(this.ActualWidth, double.PositiveInfinity));
                        effectiveMaxHeight += AnswerText.DesiredSize.Height + AnswerSeparator.Height + 20;
                    }

                    // Apply MaxHeight clamp from layout engine
                    if (effectiveMaxHeight > 0 && desiredHeight > effectiveMaxHeight)
                        desiredHeight = effectiveMaxHeight;

                    double screenTop = targetScreen.Bounds.Top / screenScale;
                    double screenBottom = targetScreen.Bounds.Bottom / screenScale;
                    // The edge nearest the game's dialogue stays put; the panel grows away from it.
                    double regionTop = Convert.ToInt16(notify.Region[1]) / Scale;
                    double regionHeight = Convert.ToInt16(notify.Region[3]) / Scale;
                    SubtitleBackground.GrowsUpward = OverlayPlacement.GrowsUpward(regionTop, regionHeight, layoutParams.PadVertical, _referenceWindowHeight);
                    double newTop = OverlayPlacement.WindowTop(regionTop, regionHeight, layoutParams.PadVertical, _referenceWindowHeight, desiredHeight);

                    if (newTop < screenTop)
                        newTop = screenTop;
                    if (newTop + desiredHeight > screenBottom)
                        newTop = screenBottom - desiredHeight;

                    this.Top = newTop;
                    this.Height = desiredHeight;
                }

                // Runtime overlap guard: the layout engine has just
                // placed the overlay — if it ended up inside a capture
                // region (because the user moved the region, grew the
                // overlay, or the region sits so close to the overlay's
                // clamped position that there's no room), hide the
                // subtitle and show a red alert until the user fixes
                // it. Runs on every layout update so it self-recovers
                // the moment the region moves clear.
                CheckRuntimeOverlapAndApply();
                SampleBackdropSoon(force: true);
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"Error updating window height/top: {ex}");
            }
        }

        /// <summary>The whole panel at a font size, measured without touching the panel on screen.</summary>
        private SubtitleContentMeasure MeasurePanelAt(double size, double textWidth, SubtitleLayoutParams p)
        {
            var style = _overlayStyle;
            double face = OverlayFonts.FaceScale(style.FontFamily);
            var family = OverlayFonts.Resolve(style.FontFamily);
            // The width the engine will hand the text (its MaxWidth rule), never wider than the window leaves inside the panel.
            double windowText = this.ActualWidth > 0 ? this.ActualWidth - style.Padding.Left - style.Padding.Right : double.PositiveInfinity;
            double maxWidth = textWidth > 0 && !double.IsInfinity(textWidth) ? Math.Min(textWidth, windowText) : windowText;
            var line = OutlinedTextBlock.MeasureText(p.Text, size * face, family, style.Weight, FontStyles.Normal,
                maxWidth, style.StrokeThickness, p.PixelsPerDip, style.Tracking, true, out int lines);
            double height = style.Padding.Top + style.Padding.Bottom + line.Height;
            double width = line.Width;
            if (!string.IsNullOrEmpty(p.Header))
            {
                double headerSize = Math.Max(11, Math.Round(size * 0.68)) * face;
                var name = OutlinedTextBlock.MeasureText(p.Header, headerSize, family, FontWeights.SemiBold, FontStyles.Normal,
                    maxWidth, Math.Round(style.StrokeThickness * 0.6, 2), p.PixelsPerDip);
                height += name.Height + 9 * style.Scale;
                width = Math.Max(width, name.Width + 16 * style.Scale);
            }
            return new SubtitleContentMeasure(new System.Windows.Size(width + style.Padding.Left + style.Padding.Right, height), lines);
        }

        /// <summary>
        /// Re-reads the subtitle look and position from Config (Wygląd napisów calls this after every change) and lays the
        /// panel out again.
        /// </summary>
        internal void ApplyOverlayStyle(bool relayout = true)
        {
            try
            {
                _overlayStyle = OverlayStyle.FromConfig();
                _cachedFontSize = _overlayStyle.Size;
                SubtitleBackground.ApplyStyle(_overlayStyle);
                _referenceWindowHeight = SubtitleCard.ReferenceHeight(_overlayStyle, VisualTreeHelper.GetDpi(this).PixelsPerDip) + 10;
                if (!relayout) return;
                UpdateWindowPosition();
                UpdateWindowHeightAndTopNow();
                CheckRuntimeOverlapAndApply(byPlayer: true);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"ApplyOverlayStyle: {ex.Message}");
            }
        }

        /// <summary>
        /// Measures how bright the game is behind the panel (right after a new line, else at most about once a second)
        /// so the panel can darken over bright scenes. Off the UI thread; nothing on the capture path.
        /// </summary>
        private void SampleBackdropSoon(bool force = false)
        {
            if (!_overlayStyle.AutoDarken || !_subtitleVisible || SubtitleBackground.Visibility != Visibility.Visible) return;
            var now = DateTime.UtcNow;
            double since = (now - _lastBackdropSampleUtc).TotalMilliseconds;
            if (since < (force ? 250 : 1200)) return;
            if (Interlocked.Exchange(ref _backdropSampleBusy, 1) == 1) return;
            _lastBackdropSampleUtc = now;
            try
            {
                if (SubtitleBackground.ActualWidth <= 0 || SubtitleBackground.ActualHeight <= 0 || PresentationSource.FromVisual(this) == null)
                {
                    Interlocked.Exchange(ref _backdropSampleBusy, 0);
                    return;
                }
                var topLeft = SubtitleBackground.PointToScreen(new System.Windows.Point(0, 0));
                var bottomRight = SubtitleBackground.PointToScreen(new System.Windows.Point(SubtitleBackground.ActualWidth, SubtitleBackground.ActualHeight));
                int x = (int)topLeft.X, y = (int)topLeft.Y, w = (int)(bottomRight.X - topLeft.X), h = (int)(bottomRight.Y - topLeft.Y);
                Task.Run(() =>
                {
                    double? luminance = null;
                    try { luminance = BackdropSampler.Sample(x, y, w, h); }
                    finally { Interlocked.Exchange(ref _backdropSampleBusy, 0); }
                    if (luminance is double value)
                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            var settle = new System.Windows.Media.Animation.DoubleAnimation(value, SubtitleCard.Fade(300));
                            SubtitleBackground.BeginAnimation(SubtitleCard.BackdropLuminanceProperty, settle);
                        }));
                });
            }
            catch (Exception)
            {
                Interlocked.Exchange(ref _backdropSampleBusy, 0);
            }
        }

        /// <summary>Session check: one frame read with the game in front. Black is looked for only when nothing is lit.</summary>
        private void NoteGameFrame(Mat frame, int litPixels)
        {
            // An accepted overlap blacks the overlay's rectangle out of the capture: that black is Kaption's, not the game's.
            bool black = litPixels == 0 && !_overlapOverrideAccepted && Services.Detection.FrameBlackness.IsBlack(frame);
            _sessionEvidence.OnGameFrame(black, Environment.TickCount64);
        }

        public void UpdateText(object sender, EventArgs e)
        {
            // OCR is deliberately paused in overlap-recovery mode. The normal
            // UI loop must pause as well: otherwise its empty-content/idle
            // logic overwrites the drag hint and fades the subtitle container
            // to zero a moment after we made it interactive.
            if (_inRuntimeOverlapDragMode)
            {
                EnsureRuntimeOverlapHandleVisible();
                return;
            }

            if (Interlocked.Exchange(ref UI_TIMER, 1) == 0)
            {
                try
                {
                    var layers = LayersFor(data?.Matcher);
                    _subtitleResolver.RequireDialogueEvidence =
                        Services.Detection.GameRegionProfile.ForCurrentGame().RequiresDialogueEvidence;
                    bool hasOcrText = ocrText.Length > 1;
                    bool gameUi = hasOcrText && GameUiTextFilter.IsLikelyGameUI(ocrText, _detectedNpcName);
                    SubtitleResolution resolution = default;
                    if (hasOcrText && !gameUi)
                    {
                        _subtitleResolver.SetPlayerName(Config.Get<string>("PlayerName", ""), Services.Games.GameRegistry.PackNameToken(Config.Get("Game", Game)));
                        resolution = _subtitleResolver.Resolve(
                            ocrText, _detectedNpcName, data.ContextEngine, data.Matcher, data.contentDict, _typingWatch.HeldRead);
                    }

                    // Session check: a read is counted once, by what it came to. Counters only, nothing allocated.
                    if (_readAwaitingOutcome && resolution.Source != ResolutionSource.StillTyping)
                    {
                        _readAwaitingOutcome = false;
                        var outcome = Services.Detection.SessionEvidence.Classify(ocrText, _detectedNpcName, resolution, gameUi);
                        _sessionEvidence.OnRead(outcome, ocrText);
                        NoteAreaRead(outcome);
                        // Subtitles over the game's text: was that the app's own line? Before the line on screen changes.
                        WatchForOwnLine();
                    }

                    // Community fixes, then the player's own, over the pack (exact key, no allocation); with no text
                    // read yet the chain prediction; the player's name last.
                    string playerName = Config.Get<string>("PlayerName", "");
                    var nameTokens = Services.Games.GameRegistry.PlayerNameTokens(Config.Get("Game", Game));
                    var shown = SubtitleComposer.Compose(resolution, hasOcrText, _predictedContent, layers, playerName, nameTokens);
                    string header = shown.Header;
                    string content = shown.Content;
                    bool displayingPrediction = shown.IsPrediction;
                    // Clear prediction once OCR confirms (content is set from OCR match)
                    if (!string.IsNullOrEmpty(content) && _predictedContent != null && hasOcrText)
                        _predictedContent = null;

                    _isFallbackText = false;

                    // For "fix this line": a matched line, before the player's name goes in.
                    if (shown.Records && layers != null)
                        RememberShownLine(layers, shown.Key, shown.Layered, shown.PackText);

                    if (_lineCounter.IsNew(shown, resolution.IsPartial, ocrText, data?.Matcher?.isEng != false, DateTime.UtcNow))
                    {
                        data?.CountTranslatedLine();
                        CountUsageLine();
                        NoteHintLineShown();
                    }

                    // For "Lesson from your last game": the pack's texts, without fixes or the player's name.
                    if (ShowText) data?.Study.Shown(shown, resolution.IsPartial, data.ContextEngine, data.contentDict);

                    // Only the painted text changes. A fix still edits the complete pack line.
                    var words = data?.ActiveLearnWords;
                    LearnMode mode = words?.Mode ?? LearnMode.Full;
                    string pair = words?.Pair(shown, resolution.IsPartial) ?? "";
                    bool tagOnly = false; // words only, and this line is being typed or has none: the tag says it was read
                    if (mode == LearnMode.Words)
                    {
                        (content, pair) = (WordOfTheLine(shown, resolution.IsPartial, pair), "");
                        tagOnly = shown.Records && content.Length == 0;
                        header = tagOnly ? WordsTag() : "";
                        displayingPrediction = false;
                    }
                    // This read gave the line before any brief empty read is filled in below.
                    bool readGaveTheLine = hasOcrText && !displayingPrediction && !string.IsNullOrEmpty(content);
                    bool modeChanged = SetLearnMode(mode);
                    bool uncertainLocal = data?.Matcher?.LocalExactOnly == true && (_rejectedLocalDialogue || hasOcrText && content.Length == 0);
                    if (!_placeholderActive && (modeChanged && content.Length == 0 && !tagOnly || uncertainLocal))
                    {
                        _idleHideTimer.Stop();
                        // Switching modes on an empty frame must still let the idle timer
                        // reset the old dialogue context, even after hiding the overlay.
                        _quietLearnLine |= _subtitleVisible;
                        if (_subtitleVisible)
                        {
                            SubtitleBackground.BeginAnimation(OpacityProperty, null);
                            SubtitleBackground.Opacity = 0;
                            SubtitleBackground.Visibility = Visibility.Hidden;
                            _subtitleVisible = false;
                        }
                    }
                    // When content becomes empty but subtitle is visible, keep showing
                    // the current text to prevent flicker from brief empty OCR frames.
                    // But restart the idle timer so the subtitle hides after the delay.
                    else if (string.IsNullOrEmpty(content) && !tagOnly && !(string.IsNullOrEmpty(lastContent) && string.IsNullOrEmpty(lastHeader)))
                    {
                        content = lastContent;
                        header = lastHeader;
                        // Nudge idle timer: if not already running, start countdown
                        if (_subtitleVisible && !_idleHideTimer.IsEnabled)
                        {
                            _lastContentChangeTime = DateTime.UtcNow;
                            _idleHideTimer.Start();
                        }
                    }
                    else if (tagOnly || !string.IsNullOrEmpty(content))
                    {
                        // Real content arrived — stop idle timer, reset timestamp
                        _idleHideTimer.Stop();
                        _lastContentChangeTime = DateTime.UtcNow;
                    }

                    // Check whether the content has changed (mainly check content, which is the main text)
                    // No line yet (null) and an empty read ("") are the same: the ready box stays.
                    bool contentChanged = (content ?? "") != (lastContent ?? "");
                    bool headerChanged = (header ?? "") != (lastHeader ?? "");
                    // A tag replaces what the panel still holds: the ready box, or a line that went quiet.
                    contentChanged |= tagOnly && !string.IsNullOrEmpty(SubtitleText.Text);
                    // The same line keeps its pair through an empty read or one that looks half typed again.
                    if (pair.Length == 0 && !contentChanged && !modeChanged) pair = _linePair;
                    _selfRead.LineDecided(ocrText, readGaveTheLine, contentChanged);

                    // Consolidate layout updates: each call queues a Dispatcher.BeginInvoke
                    // which runs Measure/layout and sets Height/Top. Calling it 2-4 times per
                    // UpdateText tick caused visible window "jumping". Set this flag at any
                    // point that would require a re-layout and fire exactly one call at the end.
                    bool needsLayoutUpdate = false;

                    if (contentChanged || headerChanged)
                    {
                        // Set header and content separately
                        if (headerChanged)
                        {
                            lastHeader = header;
                            if (!string.IsNullOrEmpty(header))
                            {
                                HeaderText.Text = header;
                                HeaderText.Visibility = Visibility.Visible;
                                // The tag takes the speaker's element colour only when the character data already knows them.
                                SubtitleBackground.SetSpeakerHue(tagOnly ? null : SpeakerHue.For(Game, _detectedNpcName));
                            }
                            else
                            {
                                HeaderText.Visibility = Visibility.Collapsed;
                            }
                        }

                        if (contentChanged)
                        {
                            lastContent = content;

                            // Check if this is the same content that was just showing
                            // (e.g., brief empty OCR frame caused a clear, now same text is back).
                            // Skip the fade-in animation to prevent visible blink.
                            bool isRecentRestore = !string.IsNullOrEmpty(content) &&
                                content == _recentContent &&
                                (DateTime.UtcNow - _recentContentTime).TotalSeconds < SubtitleOverlayDefaults.RecentRestoreSeconds;

                            // If the previous frame painted a graph-based prediction and the current
                            // frame is the real OCR-confirmed translation, swap WITHOUT fade-in.
                            // This kills the "double fade-in" flicker that was visible when prediction
                            // differed from actual OCR. See Fix #2 in the flicker remediation pass.
                            bool isPredictionRefinement = _lastDisplayedWasPredicted && ocrText.Length > 1
                                && !displayingPrediction;

                            if (mode == LearnMode.Words && content.Length > 0) WordsWereSeen();

                            if (!isRecentRestore && !isPredictionRefinement)
                            {
                                // Animate text change: quick fade in
                                SubtitleText.Opacity = 0;
                                SubtitleText.Text = content;
                                var textFadeIn = new System.Windows.Media.Animation.DoubleAnimation(0, 1, SubtitleCard.Fade(SubtitleOverlayDefaults.TextFadeInMs));
                                SubtitleText.BeginAnimation(OpacityProperty, textFadeIn);
                            }
                            else
                            {
                                // Restore/refinement without animation
                                SubtitleText.Text = content;
                                SubtitleText.BeginAnimation(OpacityProperty, null);
                                SubtitleText.Opacity = 1;
                            }
                            // First real translation replaces the ready-
                            // placeholder. Not strictly required — we already
                            // assigned `content` to SubtitleText.Text above —
                            // but clears the internal placeholder flag so the
                            // next OCR stop doesn't re-blank text the user
                            // is actively reading.
                            if (_placeholderActive) ForgetReadyBox();

                            // Track whether what we're painting is a prediction — next update
                            // consults this to decide whether to skip the fade-in handoff.
                            _lastDisplayedWasPredicted = displayingPrediction;

                            // Track recent content
                            if (!string.IsNullOrEmpty(content))
                            {
                                _recentContent = content;
                                _recentContentTime = DateTime.UtcNow;
                            }
                            SubtitleBackground.SetTextSize(_cachedFontSize);

                            // Apply visual style: italic + semi-transparent for fallback, normal for translation
                            if (_isFallbackText)
                            {
                                SubtitleText.FontStyle = FontStyles.Italic;
                                SubtitleText.Foreground = OverlayTokens.Brush(OverlayTokens.Text, 180);
                            }
                            else
                            {
                                SubtitleText.FontStyle = FontStyles.Normal;
                                SubtitleText.Foreground = OverlayTokens.Brush(OverlayTokens.Text);

                                // Log matched translation to dialogue log (skip for predicted display —
                                // wait until OCR confirms the actual match to avoid logging guesses).
                                if (!displayingPrediction && mode != LearnMode.Words)
                                    Services.DialogueLog.Log(header, content);
                            }
                        }

                        // Mark for layout update — actual call issued once at the end of UpdateText.
                        bool hasContent2 = !string.IsNullOrEmpty(content) || !string.IsNullOrEmpty(header);
                        if (hasContent2) needsLayoutUpdate = true;
                    }

                    needsLayoutUpdate |= PaintPair(pair, contentChanged, headerChanged);

                    // --- Answer Translation Display (runs every tick, independent of content changes) ---
                    // Belt-and-suspenders: only render answers if the feature flag is on,
                    // the user has explicitly enabled it in config, AND an answer region is
                    // configured. The feature flag (first clause) short-circuits both Config
                    // reads and region parsing while the feature is temporarily disabled.
                    bool answerDisplayAllowed = FeatureAnswerTranslationEnabled
                        && mode != LearnMode.Words
                        && Config.Get("EnableAnswerTranslation", false)
                        && notify?.AnswerRegion != null && notify.AnswerRegion.Length == 4
                        && int.TryParse(notify.AnswerRegion[2], out int _ansW) && _ansW > 0
                        && int.TryParse(notify.AnswerRegion[3], out int _ansH) && _ansH > 0;
                    var answers = answerDisplayAllowed ? _translatedAnswers : null; // snapshot volatile ref
                    if (answers != null && answers.Length > 0 && !string.IsNullOrEmpty(lastContent))
                    {
                        // Set visibility BEFORE text + measure so the consolidated
                        // UpdateWindowHeightAndTop below includes the answer section in the
                        // window height calculation.
                        bool wasHidden = AnswerSeparator.Visibility != Visibility.Visible;
                        if (wasHidden)
                        {
                            AnswerSeparator.Visibility = Visibility.Visible;
                            AnswerText.Visibility = Visibility.Visible;
                        }

                        string answerDisplay = string.Join("\n", answers.Select(a => $"\u25B8 {a}"));
                        if (!string.IsNullOrEmpty(playerName))
                            answerDisplay = answerDisplay.Replace("Traveler", playerName).Replace("traveler", playerName);
                        if (AnswerText.Text != answerDisplay || wasHidden)
                        {
                            AnswerText.Text = answerDisplay;
                            needsLayoutUpdate = true;
                        }
                    }
                    else if (AnswerSeparator.Visibility == Visibility.Visible)
                    {
                        AnswerSeparator.Visibility = Visibility.Collapsed;
                        AnswerText.Visibility = Visibility.Collapsed;
                        needsLayoutUpdate = true;
                    }

                    // Single consolidated layout update for this UpdateText tick.
                    // Replaces 2-4 separate UpdateWindowHeightAndTop() calls that used to fire
                    // on content change, header change, and answer show/hide — each of which
                    // queued its own Dispatcher.BeginInvoke and produced visible window jumps.
                    if (needsLayoutUpdate) UpdateWindowHeightAndTopNow();

                    // Always check show/hide — even when content hasn't changed, hide if empty
                    bool hasContent = !string.IsNullOrEmpty(lastContent) || !string.IsNullOrEmpty(lastHeader);
                    if (hasContent)
                    {
                        _quietLearnLine = false;
                        if (!_subtitleVisible)
                        {
                            _idleHideTimer.Stop();
                            _lastContentChangeTime = DateTime.UtcNow;
                            SubtitleBackground.Visibility = Visibility.Visible;
                            SubtitleBackground.BeginAnimation(OpacityProperty, null);
                            var fadeIn = new System.Windows.Media.Animation.DoubleAnimation(0, 1, SubtitleCard.Fade(tagOnly ? 0 : SubtitleOverlayDefaults.ContainerFadeInMs));
                            SubtitleBackground.BeginAnimation(OpacityProperty, fadeIn);
                            _subtitleVisible = true;
                        }
                    }
                    else if (_placeholderActive)
                    {
                        CountReadyBoxDown();
                    }
                    else
                    {
                        // No content — start fade-out timer if not already running
                        if ((_subtitleVisible || _quietLearnLine) && !_idleHideTimer.IsEnabled)
                        {
                            _idleHideTimer.Start();
                        }
                    }
                    // Switched while nobody talks: the sample shows what the new choice looks like.
                    if (modeChanged && !hasContent && OCRTimer.IsEnabled)
                    {
                        if (!_placeholderActive) SubtitleText.Text = string.Empty; // a line that went quiet leaves its words in the hidden panel
                        ShowReadyPlaceholderIfEmpty();
                    }
                    // The scene behind the panel changes as the camera moves: look again about once a second.
                    if (hasContent && _subtitleVisible) SampleBackdropSoon();
                    // Forced OCR (in GetOCR) ensures re-check even when screen won't stabilize.
                }
                catch (Exception ex)
                {
                    Logger.Log.Error(ex);
                }
                Interlocked.Exchange(ref UI_TIMER, 0);
            }
        }

        /// <summary>
        /// Update the header position by dynamically calculating the upward offset based on the actual height of the content (supports multiple lines)
        /// </summary>
        private void UpdateHeaderPosition()
        {
            // Header is now inside a StackPanel above SubtitleText,
            // so layout is automatic. Just trigger a height/position refresh.
            UpdateWindowHeightAndTop();
        }

        /// <summary>
        /// Blacks the subtitle panel and the Ctrl+Q popup out of a frame the app is about to read, so it never reads its
        /// own Polish line. The panel counts while any of it shows, a fade included, where it is drawn in screen pixels
        /// (right on mixed-DPI monitors); the areas of the previous read are covered too, because a frame can be one
        /// composition older than the layout.
        /// </summary>
        private void MaskOverlayAreas(Bitmap bitmap, int captureX, int captureY, int captureW, int captureH)
        {
            try
            {
                // The frame came from the capture backend: OwnAreasInFrame leaves the subtitle panel out while the read
                // check's proof holds, and nothing else.
                var now = OwnAreasInFrame();
                var before = _overlayAreaHistory.Observe(now, Environment.TickCount64);
                OverlayMask.Apply(bitmap, new System.Drawing.Rectangle(captureX, captureY, captureW, captureH), now, before);
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"MaskOverlayAreas error: {ex}");
            }
        }

        /// <summary>
        /// Where Kaption draws over the game right now, in screen pixels: the subtitle panel while any of it shows (a fade
        /// included), the Ctrl+Q popup while it is open and for a moment after it closed, and the hint card while a read can
        /// show it. Every read of the screen blacks these out (the dialogue read,
        /// Ctrl+Q, the dialogue-area search, the build card's UID read), so Kaption never reads its own text. Call on
        /// the UI thread. Of this window only the panel
        /// counts: the window is the dialogue area's width plus 200 DIP and see-through beside the panel, where the game,
        /// and its UID, show.
        /// </summary>
        /// <param name="throughCaptureBackend">
        /// The read goes through the capture backend: the subtitle panel is left out while the read check's proof holds
        /// for that very reader (PanelProvenOutOfReads, MainWindow.ReadCheck.cs), asked here, at the read. Only the
        /// panel: the Ctrl+Q popup and the hint card are other windows that nothing was proven about, and a one-off
        /// screen copy still sees the panel.
        /// </param>
        internal IReadOnlyList<System.Drawing.Rectangle> OverlayScreenAreas(bool throughCaptureBackend = false)
        {
            List<System.Drawing.Rectangle> areas = SubtitleAndPopupAreas(withoutPanel: throughCaptureBackend && PanelProvenOutOfReads);
            // The hint card and its strip, only while a read can show them (each window keeps Windows' own answer).
            areas.AddRange(HintAreasInFrame());
            // A one-off screen copy has no guarantee that Windows hid the conversation or draft.
            AddChatAreas(areas, throughCaptureBackend);
            return areas;
        }

        /// <summary>
        /// The subtitle panel and the Ctrl+Q popup, as <see cref="OverlayScreenAreas"/> describes them. Without the
        /// panel only for a read that is proven not to see it; the hint card's placement asks for the panel always.
        /// </summary>
        private List<System.Drawing.Rectangle> SubtitleAndPopupAreas(bool withoutPanel = false)
        {
            var areas = new List<System.Drawing.Rectangle>(2);
            try
            {
                var panel = SubtitleBackground;
                if (!withoutPanel && IsVisible && Opacity > 0 && panel != null && panel.IsVisible && panel.Opacity > 0
                    && PresentationSource.FromVisual(this) != null)
                {
                    var area = PanelScreenArea(this, panel);
                    if (area.Width > 0 && area.Height > 0) areas.Add(area);
                }
            }
            catch (Exception ex)
            {
                Logger.Log.Info($"Overlay bounds unavailable: {ex.Message}");
            }
            var popup = _quickTranslatePopup;
            if (popup != null && popup.IsVisible)
            {
                var bounds = popup.PhysicalBounds;
                if (bounds.Width > 0 && bounds.Height > 0) areas.Add(bounds);
            }
            if (Environment.TickCount64 < _closedPopupMaskedUntil && _closedPopupArea.Width > 0 && _closedPopupArea.Height > 0)
                areas.Add(_closedPopupArea);
            return areas;
        }

        /// <summary>
        /// What a one-off read of the screen blacks out (Ctrl+Q, the dialogue-area search, the build card's UID read):
        /// <see cref="OverlayScreenAreas"/> plus where the last capture ticks saw the panels, while that is fresh, because
        /// the frame such a read gets can be a composition behind. Call on the UI thread.
        /// </summary>
        internal IReadOnlyList<System.Drawing.Rectangle> OverlayAreasForOneOffRead() =>
            _overlayAreaHistory.WithRecent(OverlayScreenAreas(), Environment.TickCount64);

        /// <summary>
        /// The panel <paramref name="card"/> draws, in screen pixels, inside <paramref name="window"/>: the control's box,
        /// widened to the panel it draws while a size change settles (SubtitleCard.PanelWidth and PanelHeight), plus a few
        /// pixels of anti-aliased edge. Both must be on screen (PointToScreen).
        /// </summary>
        internal static System.Drawing.Rectangle PanelScreenArea(FrameworkElement window, SubtitleCard card)
        {
            var windowBox = ScreenBox(window, new System.Windows.Rect(0, 0, window.ActualWidth, window.ActualHeight));
            double w = card.ActualWidth, h = card.ActualHeight;
            if (w <= 0 || h <= 0) return windowBox;
            double pw = double.IsNaN(card.PanelWidth) ? w : Math.Max(w, card.PanelWidth);
            double ph = double.IsNaN(card.PanelHeight) ? h : Math.Max(h, card.PanelHeight);
            var drawn = new System.Windows.Rect((w - pw) / 2, card.GrowsUpward ? h - ph : 0, pw, ph);
            drawn.Inflate(4, 4);
            var painted = System.Drawing.Rectangle.Intersect(windowBox, ScreenBox(card, drawn));
            return painted.Width > 0 && painted.Height > 0 ? painted : windowBox;
        }

        /// <summary>A rectangle in <paramref name="visual"/>'s coordinates, as screen pixels.</summary>
        private static System.Drawing.Rectangle ScreenBox(System.Windows.Media.Visual visual, System.Windows.Rect rect)
        {
            var a = visual.PointToScreen(rect.TopLeft);
            var b = visual.PointToScreen(rect.BottomRight);
            return System.Drawing.Rectangle.FromLTRB(
                (int)Math.Floor(Math.Min(a.X, b.X)), (int)Math.Floor(Math.Min(a.Y, b.Y)),
                (int)Math.Ceiling(Math.Max(a.X, b.X)), (int)Math.Ceiling(Math.Max(a.Y, b.Y)));
        }

        /// <summary>
        /// Captures a screen region and masks any overlay windows within it to prevent OCR feedback loops.
        /// </summary>
        private Bitmap CaptureAndMask(string[] region)
        {
            if (region == null || region.Length < 4) return CaptureRegionFromBackend(region);

            if (int.TryParse(region[0], out int x) && int.TryParse(region[1], out int y) &&
                int.TryParse(region[2], out int w) && int.TryParse(region[3], out int h))
            {
                Bitmap bmp = CaptureRegionFromBackend(region);
                if (bmp != null && OwnWindowsCanBeInFrame)
                    MaskOverlayAreas(bmp, x, y, w, h);
                return bmp;
            }
            return CaptureRegionFromBackend(region);
        }

        /// <summary>
        /// Capture a screen region using the active backend (DXGI or GDI).
        /// DXGI is preferred (GPU-accelerated, respects WDA_EXCLUDEFROMCAPTURE).
        /// Rents a <see cref="Bitmap"/> from <see cref="BitmapPool.Default"/>; the caller
        /// MUST return it via <see cref="ReleaseCapturedBitmap"/> (not <see cref="IDisposable.Dispose"/>)
        /// so the pool can hand it to the next tick.
        /// </summary>
        private Bitmap CaptureRegionFromBackend(string[] region)
        {
            if (region == null || region.Length < 4)
            {
                Logger.Log.Error($"Invalid region array: length={region?.Length ?? 0}");
                throw new ArgumentException("Region array must have at least 4 elements", nameof(region));
            }

            if (!int.TryParse(region[0], out int x) ||
                !int.TryParse(region[1], out int y) ||
                !int.TryParse(region[2], out int width) ||
                !int.TryParse(region[3], out int height))
            {
                Logger.Log.Error($"Invalid region values: x={region[0]}, y={region[1]}, width={region[2]}, height={region[3]}");
                throw new ArgumentException("Region values must be valid integers", nameof(region));
            }

            if (width <= 0 || height <= 0)
            {
                Logger.Log.Error($"Invalid region dimensions: width={width}, height={height}");
                throw new ArgumentException($"Region dimensions must be positive: width={width}, height={height}");
            }

            // If a previous tick demoted us to GDI because DXGI died, probe
            // whether the desktop came back before spending this tick on the
            // slower (and, on a secure desktop, equally dead) path.
            TryRestoreDxgiCapture();

            // Rent a destination from the pool, copy screen pixels into it. On backend
            // failure we either fall back to GDI (DXGI→GDI once) or rethrow — either way
            // the rented bitmap goes back to the pool first so we don't leak a bucket slot
            // on transient errors.
            Bitmap rented = BitmapPool.Default.Rent(width, height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                Bitmap captured = _captureBackend.CaptureRegionInto(x, y, width, height, rented);
                if (captured == null)
                {
                    BitmapPool.Default.ReturnCapture(ref rented);
                    if (_captureBackend is DxgiScreenCapture)
                    {
                        int failures = ++_consecutiveDxgiNullFrames;
                        if (failures >= DxgiNullFramesBeforeFallback)
                        {
                            return SwitchCaptureToGdiAndRetry(
                                x, y, width, height,
                                $"DXGI returned {failures} consecutive empty frames");
                        }
                    }
                    return null;
                }
                _consecutiveDxgiNullFrames = 0;
                return captured;
            }
            catch (Exception ex)
            {
                BitmapPool.Default.ReturnCapture(ref rented);

                // If DXGI fails at runtime, fall back to GDI (same fallback semantics as before).
                if (_captureBackend is DxgiScreenCapture dxgi)
                {
                    // A region on another monitor is permanent for as long as
                    // that region is configured, so it must NOT arm the 30s
                    // DXGI re-probe — that would flap between backends forever
                    // for every multi-monitor user. OnDialogueAreaChanged asks again.
                    _dxgiScreenLeft = ex is DxgiRegionOutsideOutputException ? dxgi.OutputBounds : null;
                    return SwitchCaptureToGdiAndRetry(
                        x, y, width, height, ex.Message,
                        allowDxgiRetry: !(ex is DxgiRegionOutsideOutputException));
                }
                // Throttled: on a secure desktop this fires on every tick
                // (5×/s) for as long as the prompt is up, and the message is
                // identical every time.
                if (_captureFailureLog.ShouldLog(ex.Message, out int suppressed))
                {
                    Logger.Log.Error(
                        $"Capture failed: x={x}, y={y}, w={width}, h={height}: {ex.Message}" +
                        _captureFailureLog.SuppressionSuffix(suppressed));
                }
                throw;
            }
        }

        /// <summary>
        /// Re-probes DXGI at most every <see cref="DxgiReinitRetryInterval"/>
        /// after a fallback so a transient loss (secure desktop, UAC prompt,
        /// display-mode change) doesn't strand the session on GDI forever.
        /// Runs on the OCR tick, i.e. the UI thread, same as every other
        /// <c>_captureBackend</c> mutation.
        /// </summary>
        private void TryRestoreDxgiCapture()
        {
            if (_dxgiRetryAfterUtc == DateTime.MinValue) return;   // never fell back
            if (!(_captureBackend is GdiScreenCapture)) return;    // already recovered
            if (DateTime.UtcNow < _dxgiRetryAfterUtc) return;

            // Re-arm before probing so a throwing constructor can't turn this
            // into a per-tick retry.
            _dxgiRetryAfterUtc = DateTime.UtcNow + DxgiReinitRetryInterval;

            DxgiScreenCapture candidate = null;
            try
            {
                candidate = new DxgiScreenCapture();
                if (!candidate.IsAvailable)
                {
                    // The constructor already logged why (DuplicateOutput
                    // 0x80070005 while the secure desktop owns the session, in
                    // the common case). Two lines a minute, not five a second.
                    candidate.Dispose();
                    return;
                }

                IScreenCapture previous = _captureBackend;
                _captureBackend = candidate;
                candidate = null;
                previous?.Dispose();
                OnOverlayReaderReplaced();
                _consecutiveDxgiNullFrames = 0;
                _dxgiRetryAfterUtc = DateTime.MinValue;
                _captureFailureLog.ResetAll();
                Logger.Log.Info("DXGI Desktop Duplication recovered; screen capture is back on the GPU path.");
            }
            catch (Exception ex)
            {
                candidate?.Dispose();
                if (Logger.IsDebugEnabled)
                {
                    Logger.Log.Debug($"DXGI re-init attempt failed: {ex.Message}");
                }
            }
        }

        /// <summary>The dialogue area came back to the screen the fast capture reads: the next tick goes back to it.</summary>
        private void RestoreFastCaptureFor(string[] area)
        {
            if (_dxgiScreenLeft is not { } screen ||
                !GI_Subtitles.Services.Detection.CaptureRegionValidator.TryParse(area, out int x, out int y, out int width, out int height) ||
                !screen.Contains(new Rectangle(x, y, width, height)))
                return;
            _dxgiScreenLeft = null;
            _dxgiRetryAfterUtc = DateTime.UtcNow;
        }

        /// <param name="allowDxgiRetry">
        /// False when the fallback cause is permanent for the current region
        /// (capture rectangle on a monitor this backend cannot duplicate), so
        /// <see cref="TryRestoreDxgiCapture"/> stays disarmed.
        /// </param>
        private Bitmap SwitchCaptureToGdiAndRetry(
            int x, int y, int width, int height, string reason, bool allowDxgiRetry = true)
        {
            Logger.Log.Warn($"DXGI capture unavailable, falling back to GDI: {reason}");
            _captureBackend?.Dispose();
            _captureBackend = new GdiScreenCapture();
            OnOverlayReaderReplaced();
            _consecutiveDxgiNullFrames = 0;
            _dxgiRetryAfterUtc = allowDxgiRetry
                ? DateTime.UtcNow + DxgiReinitRetryInterval
                : DateTime.MinValue;

            Bitmap fallbackRented = BitmapPool.Default.Rent(
                width, height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                Bitmap captured = _captureBackend.CaptureRegionInto(
                    x, y, width, height, fallbackRented);
                if (captured == null)
                {
                    BitmapPool.Default.ReturnCapture(ref fallbackRented);
                    return null;
                }
                return captured;
            }
            catch
            {
                BitmapPool.Default.ReturnCapture(ref fallbackRented);
                throw;
            }
        }

        /// <summary>
        /// Static helper for external callers (test harnesses, one-shot Quick Translate).
        /// Uses GDI capture and rents the destination from <see cref="BitmapPool.Default"/>
        /// so the returned bitmap participates in pool recycling. Callers MUST release
        /// the bitmap via <see cref="ReleaseCapturedBitmap"/> rather than
        /// <see cref="IDisposable.Dispose"/>; Dispose-then-Return is safe (the pool drops
        /// already-disposed instances silently) but skips the reuse benefit.
        /// </summary>
        public static Bitmap CaptureRegion(string[] region)
        {
            if (region == null || region.Length < 4)
                throw new ArgumentException("Region array must have at least 4 elements", nameof(region));

            if (!int.TryParse(region[0], out int x) || !int.TryParse(region[1], out int y) ||
                !int.TryParse(region[2], out int width) || !int.TryParse(region[3], out int height))
                throw new ArgumentException("Region values must be valid integers", nameof(region));

            if (width <= 0 || height <= 0)
                throw new ArgumentException($"Region dimensions must be positive: {width}x{height}");

            return CaptureRegion(x, y, width, height);
        }

        private static Bitmap CaptureRegion(int x, int y, int width, int height)
        {
            Bitmap rented = BitmapPool.Default.Rent(width, height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            Bitmap captured = null;
            try
            {
                using (var gdi = new GdiScreenCapture())
                    captured = gdi.CaptureRegionInto(x, y, width, height, rented);
                return captured;
            }
            finally
            {
                if (captured != rented) BitmapPool.Default.Return(rented);
            }
        }

        /// <summary>
        /// Return a Bitmap obtained from <see cref="CaptureRegion"/> back to the shared pool.
        /// Safe to pass <c>null</c>. Use this on the capture hot path instead of
        /// <see cref="IDisposable.Dispose"/> — the backend now rents its destination from
        /// the pool and writes screen pixels into it directly, so the instance you got is
        /// already owned by <see cref="BitmapPool.Default"/> and Return puts it back in
        /// rotation. MaxPerKey caps growth; extras are disposed automatically.
        /// </summary>
        public static void ReleaseCapturedBitmap(Bitmap bitmap)
        {
            BitmapPool.Default.Return(bitmap);
        }

        /// <summary>
        /// Check whether OCR can be executed according to the minimum interval.
        /// If allowed, this method will also update the last OCR time.
        /// </summary>
        /// <returns>true if OCR is allowed now; otherwise false.</returns>
        private bool IsOcrIntervalReady()
        {
            var now = DateTime.UtcNow;
            if (now < _nextOcrAttemptUtc)
                return false;
            if (now - _lastOcrTime < MinOcrInterval)
            {
                return false;
            }

            _lastOcrTime = now;
            return true;
        }

        private void PauseAfterOcrAllocationFailure(string stage, Exception error, bool gpuRead = false)
        {
            var decision = _ocrMemoryBackoff.Record(Environment.TickCount64, gpuRead);
            // Retry the same region without discarding the last published dialogue.
            lock (_ocrPipelineStateLock)
            {
                DropOcrFrames(ref _ocrPipelineGeneration, ref _lastBinaryFrame, ref _lastOcrBinaryFrame, _stabilityBuffer, _ocrGate);
            }
            BitmapPool.Default.ReleaseIdle();
            MatPool.Default.ReleaseIdle();
            Logger.Log.Warn($"Not enough memory during {stage} ({error.GetType().Name}: {error.Message}). Retrying OCR in {decision.DelaySeconds}s.");
            if (!decision.Notify) return;
            try
            {
                notify?.ShowBalloonTip(
                    LocalizedString("Notice_OcrMemory_Title", "Not enough memory to read dialogue"),
                    LocalizedString("Notice_OcrMemory_Body", "Kaption will try again automatically. Closing unused apps may help."));
            }
            catch (Exception)
            {
                Logger.Log.Warn("Could not display the low memory notice.");
            }
        }

        // Call under _ocrPipelineStateLock. Invalidate in-flight reads before dropping their comparison history.
        internal static void DropOcrFrames(ref int generation, ref Mat previous, ref Mat baseline, Queue<Mat> stability, OcrTriggerGate gate)
        {
            Interlocked.Increment(ref generation);
            previous?.Dispose();
            previous = null;
            baseline?.Dispose();
            baseline = null;
            while (stability.Count > 0)
                stability.Dequeue()?.Dispose();
            gate.Reset();
        }

        /// <summary>
        /// Drops every frame-derived decision. Region/model/start-stop changes
        /// must not inherit a baseline or image hash from the previous run.
        /// Incrementing the generation also prevents an in-flight old OCR task
        /// from publishing its baseline after a reset.
        /// </summary>
        private void ResetOcrPipelineState(bool clearImageCaches)
        {
            lock (_ocrPipelineStateLock)
            {
                DropOcrFrames(ref _ocrPipelineGeneration, ref _lastBinaryFrame, ref _lastOcrBinaryFrame, _stabilityBuffer, _ocrGate);
                _lastOcrTime = DateTime.MinValue;
                _nextOcrAttemptUtc = DateTime.MinValue;
                _lastOcrWasFullyStable = false;
                _detectedNpcName = string.Empty;
                _lastDetectedText = null;
                _typingWatch.Reset();
                ocrText = string.Empty;
                _rejectedLocalDialogue = false;
                _translatedAnswers = null;
                _predictedContent = null;
                _subtitleResolver.ClearCache();
                _lastAnswerPixelSum = 0;
                Interlocked.Exchange(ref failedCount, 0);
                usingRegion2 = false;
                Interlocked.Exchange(ref _consecutiveEmptyOcrFrames, 0);
                _emptyOcrRetryAttempts = 0;

                if (clearImageCaches)
                {
                    BitmapDict.Clear();
                    NpcNameCache.Clear();
                }
            }
        }

        // ══════════════════════════════════════════════════════════════════
        //  OCR ACTIVE-TIME ACCUMULATOR (referrals bonus-days)
        // ══════════════════════════════════════════════════════════════════

        /// <summary>
        /// Invoked on each OCR tick to advance the "active since last
        /// heartbeat" accumulator. Computes wall-clock elapsed since the
        /// previous tick and adds it to the counter, bounded per-call so a
        /// paused timer (sleep / UAC prompt) can't suddenly contribute a
        /// giant slab.
        ///
        /// Called from <see cref="GetOCR"/> only while <see cref="OCRTimer"/>
        /// is running — a stopped timer stops accruing.
        /// </summary>
        private void AccumulateActiveOcrTick()
        {
            var now = DateTime.UtcNow;
            var prev = _ocrTickWindowStartUtc;
            _ocrTickWindowStartUtc = now;

            if (prev == DateTime.MinValue) return;   // first tick of a run
            var delta = now - prev;
            if (delta <= TimeSpan.Zero) return;
            // Per-tick ceiling ≈ 3× the configured OCR interval. If the machine
            // slept or the dispatcher starved, we don't credit the full gap.
            int maxDeltaMs = Math.Max(1000, GI_Subtitles.Services.Detection.GameOcrTuning.OcrIntervalMs() * 3);
            long ms = (long)delta.TotalMilliseconds;
            if (ms > maxDeltaMs) ms = maxDeltaMs;
            Interlocked.Add(ref _ocrActiveMillisAccumulator, ms);
        }

        /// <summary>
        /// Reporter called by <see cref="Services.Security.LicenseService"/>
        /// immediately before a heartbeat POST. Returns the number of active
        /// OCR seconds to ship (0 = field omitted). Thread-safe: read-only
        /// snapshot via <see cref="Interlocked.Read"/>.
        /// </summary>
        private int SnapshotActiveSeconds()
        {
            long ms = Interlocked.Read(ref _ocrActiveMillisAccumulator);
            if (ms <= 0) return 0;
            long seconds = ms / 1000;
            if (seconds > 3600) seconds = 3600; // server caps at this anyway
            return (int)seconds;
        }

        /// <summary>
        /// Reset the accumulator after a heartbeat succeeded. Subtracts the
        /// exact number of milliseconds represented by <paramref name="_"/>
        /// rather than zeroing, so seconds that accumulated between the
        /// snapshot and this call stay in the bucket for next heartbeat.
        /// </summary>
        private void ResetActiveSeconds()
        {
            // Simple and correct: zero-out is fine because the snapshot is
            // taken immediately before the POST, and OCR-tick additions
            // between snapshot and POST-completion are insignificant (≤ one
            // heartbeat RTT of a ~200ms tick = a few hundred ms). The server
            // caps at 3600 anyway, so the "correct" subtraction semantics
            // would make no user-visible difference.
            Interlocked.Exchange(ref _ocrActiveMillisAccumulator, 0);
        }

        /// <summary>
        /// Reset the per-tick window anchor when OCR starts or stops. Without
        /// this, a Start after a long pause would credit the entire pause
        /// interval to the first post-Start tick.
        /// </summary>
        private void ResetActiveOcrWindow()
        {
            _ocrTickWindowStartUtc = DateTime.MinValue;
        }

        /// <summary>
        /// Stop OCR immediately, idempotently: the server ended the sign-in
        /// (<see cref="OnSignedOut"/>). Marshals to the UI thread so it's safe
        /// to call from any context.
        /// </summary>
        public void ForceStopOcr()
        {
            if (!Dispatcher.CheckAccess())
            {
                try { Dispatcher.BeginInvoke((Action)ForceStopOcr); }
                catch (Exception ex) { Logger.Log.Warn($"ForceStopOcr dispatch failed: {ex.Message}"); }
                return;
            }
            try
            {
                bool wasRunning = OCRTimer != null && OCRTimer.IsEnabled;
                if (OCRTimer != null && OCRTimer.IsEnabled) OCRTimer.Stop();
                if (UITimer != null && UITimer.IsEnabled) UITimer.Stop();
                if (wasRunning) EndReadingSession("stopped by the account check");
                ResetActiveOcrWindow();
                ResetOcrPipelineState(clearImageCaches: true);
                HideSubtitleNow();
                _overlapOverrideAccepted = false;
                try { SwitchIcon("kaption.ico"); } catch { /* non-fatal */ }
                try { data?.UpdateDashboardStatus(); } catch { /* non-fatal */ }
                if (wasRunning)
                {
                    Logger.Log.Info("OCR stopped by license-state change.");
                    NotifyStoppedByApp();
                }
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"ForceStopOcr: {ex}");
            }
        }

        /// <summary>
        /// First gate of every start: no game switch waiting for the restart (the subtitles in memory are the other
        /// game's), then the session. Ctrl+Q asks only for the session: it may still be used in the loaded game.
        /// </summary>
        private bool TryGateOcrStart(Action onceRenewed = null)
        {
            if (!GameSwitchPending()) return TryGateSession(onceRenewed);
            OfferGameSwitchRestart();
            return false;
        }

        /// <summary>
        /// License-aware gate for every "start OCR" entry point (Dashboard
        /// button, global hotkey, Setup Wizard). Returns true when OCR may
        /// start; returns false (and handles the UX) when the local session
        /// is missing (sign-in window), or past its days or clock-rolled (the
        /// server is asked again). On the happy path also
        /// fires an opportunistic heartbeat so a server-side revocation is
        /// surfaced within ~30 minutes of activity instead of up to an hour.
        ///
        /// STOP paths deliberately do NOT call this — a revoked user should
        /// still be able to turn off whatever is running.
        /// </summary>
        /// <param name="onceRenewed">The start itself, for when the server renews the session it stopped at.</param>
        private bool TryGateSession(Action onceRenewed = null)
        {
            var svc = App.LicenseService;
            if (svc == null)
            {
                Logger.Log.Warn("OCR start blocked: LicenseService not initialized.");
                GI_Subtitles.Views.ModernDialog.Info(
                    owner: this,
                    title: LocalizedString("Dialog_StillStarting_Title", "Still starting up"),
                    body: LocalizedString("Dialog_StillStarting_Body", "Kaption is still getting ready. Please try again in a moment."));
                return false;
            }

            if (svc.IsActivated)
            {
                // Fire-and-forget opportunistic re-check; a 401 reaches
                // App.OnActivationStateChanged, so it is not handled here.
                _ = svc.EnsureFreshAsync(TimeSpan.FromMinutes(30), CancellationToken.None);
                return true;
            }

            if (!svc.IsSignedOut)
            {
                Logger.Log.Info("OCR start blocked: the stored session is past its days here — asking the server.");
                AskServerAboutSession(onceRenewed);
                return false;
            }
            if (_sessionQuestionOpen) return false;   // a hotkey reaches here behind the sign-in window

            Logger.Log.Info("OCR start blocked: signed out — opening the sign-in.");
            _sessionQuestionOpen = true;
            try
            {
                var login = new Views.LoginWindow(svc, appRunning: true) { Owner = this };
                // App.OnActivationStateChanged starts the heartbeat again for the new session.
                return login.ShowDialog() == true && svc.IsActivated;
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"TryGateOcrStart: re-login dialog failed: {ex}");
                GI_Subtitles.Views.ModernDialog.Error(
                    owner: this,
                    title: LocalizedString("Dialog_SignInOpenFailed_Title", "Couldn't open sign-in"),
                    body: LocalizedString("Dialog_SignInOpenFailed_Body", "Kaption couldn't open the sign-in window. Please close the app and launch it again."),
                    technicalDetails: ex.ToString());
                return false;
            }
            finally
            {
                _sessionQuestionOpen = false;
            }
        }

        /// <summary>
        /// Block OCR start when the initial paid-dictionary download hasn't
        /// finished yet. Without this gate, clicking Start on a fresh install a
        /// second after login fires the matcher against an empty Polish pack and
        /// the user sees English subtitles. Returns true when the sync is done
        /// (or was never scheduled because the account can't download paid packs)
        /// and OCR can proceed.
        /// </summary>
        private bool TryGateInitialDictionarySync()
        {
            if (App.StartupStatus != App.InitialStartupStatus.DownloadingTranslations)
                return true;

            Logger.Log.Info("OCR start blocked: startup language update still in flight.");
            GI_Subtitles.Views.ModernDialog.Info(
                owner: this,
                title: LocalizedString("Dialog_StillDownloading_Title", "Subtitles are still downloading"),
                body: LocalizedString("Dialog_StillDownloading_Body", "Kaption is checking for new subtitles and downloading them. Try again when it's done."));
            return false;
        }

        /// <summary>Also a reader shown as Failed that goes on after a failed rebuild: only a read can clear that.</summary>
        private bool ReaderUsable =>
            _engineReady && data?.Engine is SettingsWindow.EngineStatus.Ready or SettingsWindow.EngineStatus.Failed;

        /// <summary>
        /// Block OCR start when the OCR engine hasn't finished initializing,
        /// or the last init attempt threw. Without this gate, a click on
        /// Start during the 2–10 s cold-boot window would pass the other
        /// four gates, flip the OCRTimer on, and then short-circuit inside
        /// <see cref="GetOCR"/> on the <c>_engineReady</c> check — leaving
        /// the user staring at a ticking timer with no translations and no
        /// explanation. Surfacing a localized "still loading" / "failed"
        /// dialog makes the failure mode obvious.
        ///
        /// <para>On <see cref="SettingsWindow.EngineStatus.Failed"/>, the
        /// dialog points at the Dashboard's Retry banner rather than
        /// offering its own retry — one CTA location means no "where did I
        /// click Retry?" confusion. The data.Show() pulls the Dashboard
        /// above the wizard/main window so the banner is visible.</para>
        /// </summary>
        private bool TryGateEngineReady()
        {
            if (ReaderUsable)
                return true;
            var state = data?.Engine ?? SettingsWindow.EngineStatus.Loading;

            if (state == SettingsWindow.EngineStatus.Failed)
            {
                Logger.Log.Info("OCR start blocked: engine init failed.");
                try { if (data != null && !data.IsVisible) data.Show(); }
                catch { /* non-fatal */ }
                var err = data?.LastEngineError;
                // A failed ONNX Runtime load is cached for the process, so Retry cannot help here.
                if (err is GI_Subtitles.Services.OCR.OcrRuntimeUnavailableException runtimeGone)
                {
                    GI_Subtitles.Views.ModernDialog.Error(
                        owner: this,
                        title: LocalizedString("Dash_EngineFailed_Runtime_Title", "The text reader can't start"),
                        body: string.Format(
                            LocalizedString("Dash_EngineFailed_Runtime_Body", "Windows couldn't load a component Kaption needs to read on-screen text (error {0}). Try restarting Kaption first. If it keeps happening, check that your antivirus hasn't quarantined any Kaption files, then reinstall from kaption.one."),
                            runtimeGone.ErrorCode),
                        technicalDetails: err.ToString());
                    return false;
                }
                GI_Subtitles.Views.ModernDialog.Error(
                    owner: this,
                    title: LocalizedString("Dialog_EngineFailed_Title", "The text reader didn't start"),
                    body: LocalizedString("Dialog_EngineFailed_Body", "Open Home and click Try again. If the graphics card keeps failing, click Run on the processor there instead."),
                    technicalDetails: err?.ToString());
                return false;
            }

            Logger.Log.Info("OCR start blocked: engine still initializing.");
            GI_Subtitles.Views.ModernDialog.Info(
                owner: this,
                title: LocalizedString("Dialog_EngineLoading_Title", "The text reader is still starting"),
                body: LocalizedString("Dialog_EngineLoading_Body", "Kaption is still starting the text reader. It takes a few seconds, then you can start translating."));
            return false;
        }

        private bool TryGateMatcherReady()
        {
            if (data?.IsMatcherReady == true)
                return true;

            if (data?.LocalReaderMismatch == true)
            {
                ModernDialog.Info(owner: this, title: LocalizedString("LocalMap_Title", "Subtitles from local files"),
                    body: LocalSourceText.RequiresV6(data.ActiveLocalPair?.Source) ? data.LocalV6Notice
                        : LocalizedString("Dash_Status_RestartRequired", "Selected, restart required"));
                return false;
            }

            if (data?.LocalIndexUnavailable == true)
            {
                ModernDialog.Warn(owner: this, title: LocalizedString("LocalMap_Title", "Subtitles from local files"),
                    body: LocalizedString("LocalMap_Unavailable", "Open Game and subtitles and import the files again or return to a Kaption pack."));
                return false;
            }

            if (data?.PackUnreadable == true)
            {
                data.ShowStartPage();
                ModernDialog.Warn(owner: this, title: LocalizedString("shell_Card_PackUnreadable", "Kaption couldn't read the subtitles"),
                    body: data.PackDamaged
                        ? LocalizedString("Dialog_PackUnreadable_Body", "The subtitles on this PC are probably damaged. Home has a button that downloads them again.")
                        : LocalizedString("Dialog_PackUnreadable_Body_Other", "Something went wrong while loading the subtitles. Home has a button to try again."));
                return false;
            }

            if (data?.Matcher?.Loaded == true)
            {
                Logger.Log.Info("OCR start blocked: translation matcher has zero entries.");
                try { if (!data.IsVisible) data.Show(); }
                catch { /* non-fatal */ }
                string game = Config.Get("Game", Game);
                if (GI_Subtitles.Services.Translation.PackAvailability.IsComing(game, Config.Get("Output", "PL")))
                {
                    // A beta game whose first pack is not out: nothing to download, so no "download it" advice.
                    GI_Subtitles.Views.ModernDialog.Info(
                        owner: this,
                        title: LocalizedString("Dialog_PackComing_Title", "Subtitles are on the way"),
                        body: string.Format(System.Globalization.CultureInfo.CurrentUICulture,
                            LocalizedString("Dialog_PackComing_Body_Format",
                                "Subtitles for {0} are coming soon. When they're out, Kaption downloads them by itself, and you can start translating."),
                            Services.Detection.GameRegionProfile.DisplayNameOf(game)));
                    return false;
                }
                GI_Subtitles.Views.ModernDialog.Warn(
                    owner: this,
                    title: LocalizedString("Dash_Status_TranslationDataMissing", "No subtitles loaded"),
                    body: LocalizedString("Dialog_MatcherMissing_Body", "There are no subtitles for this game on your PC yet. Go to Home and press Download subtitles."));
                return false;
            }

            Logger.Log.Info("OCR start blocked: translation matcher is still loading.");
            GI_Subtitles.Views.ModernDialog.Info(
                owner: this,
                title: LocalizedString("Dialog_StillStarting_Title", "Still starting up"),
                body: LocalizedString("Dialog_MatcherLoading_Body", "Kaption is still loading the subtitles. Try again in a moment."));
            return false;
        }

        /// <summary>
        /// Block OCR start when the user hasn't picked a capture region yet.
        /// Without this gate, <see cref="GetOCR"/> crashes on
        /// <c>notify.Region[1]</c> with an IndexOutOfRangeException every tick —
        /// each failure is swallowed by the dispatcher's unhandled-exception
        /// handler, but the OCRTimer keeps firing, so the log fills with the
        /// same exception 4–5 times per second until the user stops OCR. The
        /// Setup Wizard's Start path already has this check inline (pointing
        /// the user back to its Region step); this helper covers the Dashboard
        /// button, the Ctrl+Shift+S hotkey, and the Ctrl+` force-OCR path.
        /// </summary>
        private bool TryGateRegionConfigured()
        {
            if (HasConfiguredRegion()) return true;
            // Automatic mode places the game's frame by itself; only a missing game window stops the start.
            if (TryPlaceAreaOnStart(out var why)) return true;

            if (_areaMode == GI_Subtitles.Services.Detection.DialogueAreaMode.Auto
                && GI_Subtitles.Services.Detection.DialogueArea.MayPlace(AreaContext(busy: false)))
            {
                Logger.Log.Info($"OCR start blocked: no dialogue frame yet and none could be placed ({why}).");
                // What stops it decides what is said: a game that is not there is started, one that is there but small,
                // minimised or off the screen is not. A player in the cloud has no game window to place it on: the way
                // on, marking it by hand, is named under the sentence.
                (string title, string body) = why switch
                {
                    GI_Subtitles.Services.Detection.AreaPlaceFailure.Minimised => (
                        LocalizedString("Dialog_AreaMinimised_Title", "The game is minimised"),
                        LocalizedString("Dialog_AreaMinimised_Body", "Bring it back to the screen and Kaption will set the dialogue frame.")),
                    GI_Subtitles.Services.Detection.AreaPlaceFailure.TooSmall => (
                        LocalizedString("Dialog_AreaTooSmall_Title", "The game's window is too small"),
                        LocalizedString("Dialog_AreaTooSmall_Body", "Make it bigger and Kaption will set the dialogue frame.")),
                    GI_Subtitles.Services.Detection.AreaPlaceFailure.OffScreen => (
                        LocalizedString("Dialog_AreaOffScreen_Title", "The game's window is partly off the screen"),
                        LocalizedString("Dialog_AreaOffScreen_Body", "Move it back onto the screen and Kaption will set the dialogue frame.")),
                    _ => (
                        LocalizedString("Dialog_AreaStartGame_Title", "Start the game first"),
                        LocalizedString("Dialog_AreaStartGame_Body", "Start the game and Kaption will set the dialogue frame.")),
                };
                bool markIt = GI_Subtitles.Views.ModernDialog.Confirm(
                    owner: this,
                    title: title,
                    body: why == GI_Subtitles.Services.Detection.AreaPlaceFailure.NoWindow
                        ? body + "\n\n" + LocalizedString("Dialog_AreaStartGame_Cloud", "Playing in the cloud, like GeForce Now? The game doesn't run on this PC, so mark the frame by hand.")
                        : body,
                    primaryText: LocalizedString("Dialog_AreaStartGame_Mark", "Mark it myself"),
                    secondaryText: LocalizedString("Common_OK", "OK"),
                    severity: GI_Subtitles.Views.DialogSeverity.Info,
                    dangerousPrimary: true);
                if (!markIt) return false;
                data?.OnSelectRegion?.Invoke();
                return HasConfiguredRegion();
            }

            Logger.Log.Info("OCR start blocked: no capture region configured.");
            GI_Subtitles.Views.ModernDialog.Warn(
                owner: this,
                title: LocalizedString("Dialog_RegionMissing_Title", "No dialogue frame yet"),
                body: LocalizedString("Dialog_RegionMissing_Body", "Before you start translating, mark where the game's dialogue shows up on screen."),
                details: LocalizedString("Dialog_RegionMissing_Details", "Open Game and subtitles and choose \u201cSet automatically\u201d, or \u201cAdjust the frame\u201d to mark it by hand. Then try again."));
            return false;
        }

        /// <summary>
        /// Block OCR start when the target game's process isn't running. Reading
        /// a region from a non-existent window is legal but gives no signal —
        /// the user would see "OCR running" with no subtitles and no indication
        /// why. This surfaces a plain error ("start the game first") so the
        /// failure mode is obvious.
        ///
        /// Uses the configured Game key (defaults to "Genshin") to look up the
        /// profile's ProcessNames. Unknown games (no process names registered)
        /// are allowed through so we never block on something we can't check.
        /// </summary>
        private bool TryGateGameRunning()
        {
            try
            {
                // Dev escape hatch for testing against recorded gameplay
                // video when the target game isn't installed locally. Set
                // "DevSkipGameGate": true in %APPDATA%\Kaption\Config.json.
                // Intentionally not exposed in the UI — end users should
                // never need this; a stray true here would silently hide
                // the "Game isn't running" feedback.
                if (Config.Get("DevSkipGameGate", false))
                {
                    // Debug-level: the gate is hit on every OCR-start request
                    // (Dashboard click, hotkey, force-OCR), so Info spams the
                    // log several times a second in dev testing. A one-time
                    // startup banner would be nicer, but keeping per-call at
                    // Debug preserves an audit trail for support sessions
                    // without polluting INFO-level logs.
                    Logger.Log.Debug("TryGateGameRunning: bypassed by DevSkipGameGate=true (Config.json).");
                    return true;
                }

                string gameKey = Config.Get<string>("Game", "Genshin");
                var profile = GI_Subtitles.Services.Detection.GameRegionProfile.Get(gameKey);
                if (profile?.ProcessNames == null || profile.ProcessNames.Length == 0)
                    return true; // Unknown game — we can't verify, so don't block.

                // Auto-start's own start: the watcher has just seen the game (off the UI thread), so no listing here.
                if (_autoStartStarting && _lastGameRunning && _gameProbe.GamePid != 0)
                {
                    _knownGameProcessIds.Clear();
                    _knownGameProcessIds.Add(_gameProbe.GamePid);
                    return true;
                }

                _knownGameProcessIds.Clear();
                foreach (var procName in profile.ProcessNames)
                {
                    if (string.IsNullOrWhiteSpace(procName)) continue;
                    try
                    {
                        var processes = System.Diagnostics.Process.GetProcessesByName(procName);
                        try
                        {
                            foreach (var process in processes)
                            {
                                try { _knownGameProcessIds.Add((uint)process.Id); }
                                catch { /* process may exit during enumeration */ }
                            }
                        }
                        finally
                        {
                            foreach (var process in processes) process.Dispose();
                        }

                        // A generic executable (WuWa's Unreal shell) is the game only with one of the game's titles.
                        if (profile.RequiresWindowTitle && _knownGameProcessIds.Count > 0)
                            _knownGameProcessIds.IntersectWith(GI_Subtitles.Services.Detection.GameProcessMatch.GameProcesses(profile, _knownGameProcessIds));

                        if (_knownGameProcessIds.Count > 0)
                            return true;
                    }
                    catch (Exception ex)
                    {
                        // If process enumeration itself is broken (AV hook, policy
                        // restriction), don't strand the user — let them through.
                        Logger.Log.Warn($"TryGateGameRunning: GetProcessesByName({procName}) threw: {ex.Message}");
                        return true;
                    }
                }

                // Session-scoped escape hatch: once the user confirms "I'm on
                // cloud gaming / I know what I'm doing", we stop re-asking
                // within this app run. Next app launch reverts to the gate.
                if (_gameGateBypassedThisSession)
                {
                    if (Logger.IsDebugEnabled)
                    {
                        Logger.Log.Debug($"TryGateGameRunning: bypassed via prior session grant (game '{gameKey}' not local).");
                    }
                    return true;
                }

                string titled = profile.RequiresWindowTitle ? $" with a window titled {string.Join(" / ", profile.WindowTitles ?? Array.Empty<string>())}" : "";
                Logger.Log.Info($"OCR start blocked: no process match for '{gameKey}' ({string.Join(", ", profile.ProcessNames)}){titled}.");
                bool bypass = GI_Subtitles.Views.ModernDialog.Confirm(
                    owner: this,
                    title: LocalizedString("Dialog_GameNotFound_Title", "Game isn't running"),
                    body: LocalizedString("Dialog_GameNotFound_Body", "Kaption can't find the game window. Start the game, wait for the main menu, then click Start translating."),
                    details: LocalizedString("Dialog_GameNotFound_Details", "Playing via GeForce Now or another cloud gaming service? The game doesn't run on this PC, so click Continue anyway to start."),
                    primaryText: LocalizedString("Dialog_GameNotFound_Primary", "Continue anyway"),
                    secondaryText: LocalizedString("Dialog_GameNotFound_Secondary", "Cancel"),
                    severity: GI_Subtitles.Views.DialogSeverity.Warn,
                    dangerousPrimary: true);

                if (bypass)
                {
                    _gameGateBypassedThisSession = true;
                    Logger.Log.Info($"TryGateGameRunning: user granted bypass for '{gameKey}' (cloud gaming / advanced setup).");
                    return true;
                }
                return false;
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"TryGateGameRunning threw: {ex.Message}");
                return true; // Fail open — don't strand the user on a buggy check.
            }
        }

        /// <summary>
        /// Show the Genshin display-mode setup tip on the user's first
        /// "Start OCR" press per install. After they click "Got it" the
        /// Config flag persists and they never see it again.
        ///
        /// Replaces the old detection-based warning that tried to tell
        /// exclusive fullscreen from borderless from outside the game
        /// process — unreliable because Windows 10/11 Fullscreen
        /// Optimizations make even "exclusive" mode DWM-composed. Now we
        /// just educate every new user about the right setup once and
        /// trust them to apply it.
        ///
        /// "Got it" button is held disabled for 2 seconds inside the
        /// dialog so muscle-memory Enter doesn't dismiss before the eyes
        /// scan the steps. Cancel lets the user back out without
        /// acknowledging — they'll see the tip again next time.
        /// </summary>
        private bool TryGateFullscreenTip()
        {
            try
            {
                // The tip names one game's menu paths and labels; its manifest says which (desktop.displayModeTip).
                if (!Services.Games.GameRegistry.ShowsDisplayModeTip(Config.Get("Game", Game ?? "Genshin")))
                    return true;

                if (Config.Get("FullscreenTipAcknowledged", false))
                    return true;

                // No modal. The tip sits on Start with "Rozumiem"; the next start passes. New installs
                // acknowledge it in the setup window's game step and never see this.
                Logger.Log.Info("TryGateFullscreenTip: showing the display-mode notice on Start.");
                data?.ShowDisplayModeNotice();
                return false;
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"TryGateFullscreenTip threw: {ex.Message}");
                return true; // Fail open — never block OCR on a UI bug.
            }
        }

        /// <summary>
        /// Block OCR start when the subtitle overlay's bounds intersect any of
        /// the configured capture regions. When that happens OCR reads its own
        /// translated output → translates it → reads THAT → forever. The
        /// existing MaskOverlayAreas defense blacks out the overlap in the
        /// captured bitmap before OCR, which stops the literal loop but also
        /// destroys the very text we wanted to read — so the user sees
        /// "translation broken" without understanding why. This gate surfaces
        /// the real problem and points them at the fix.
        ///
        /// <para>Uses the overlay's LIVE bounds when it has rendered at least
        /// once, falls back to a conservative layout-engine projection when
        /// it hasn't (first-run wizard Start). The session override matches
        /// the cloud-gaming bypass pattern: once the user deliberately clicks
        /// "Continue anyway", we stop nagging until they change the region or
        /// the overlay — which clears the flag automatically — or restart the
        /// app.</para>
        /// </summary>
        /// <summary>
        /// Starts both timers and records the pacing that will be used.
        ///
        /// <para>Exists because there are three start paths — the Dashboard
        /// button, Ctrl+Shift+S, and the Setup Wizard — and the diagnostic was
        /// first added to only one of them. It landed on the wizard, which runs
        /// on a first launch and therefore on an install that cannot yet have a
        /// stale Config pin: precisely the population that did NOT need it. The
        /// returning users the log line was written for saw nothing.</para>
        ///
        /// <para>One line, at start, not per tick. "Subtitles feel slow" is
        /// usually a pinned Config key suppressing the per-game profile for
        /// every game at once, and nothing in the log used to say so. A fourth
        /// start path added later inherits this by construction.</para>
        /// </summary>
        private void StartOcrTimers()
        {
            Logger.Log.Info(Services.Detection.GameOcrTuning.Describe());
            WarmDialogueContextIfNew();
            // A new run of translation: the session check starts from nothing.
            _sessionEvidence.Reset();
            StartAreaRun();
            _readAwaitingOutcome = false;
            data?.ResetSessionCheck();
            // Subtitles over the game's text: the first capture tick proves it by reading (a no-op without the key).
            OnTranslationStarting();
            Services.Diagnostics.PcCheck.Default.SessionStarted();
            OCRTimer.Start();
            UITimer.Start();
            Count(UsageItems.StartOk);
            OnHintRunStarted();
        }

        /// <summary>Subtitles stopped, from any path: the reading summary for the session goes to app.log.</summary>
        private static void EndReadingSession(string why)
        {
            try { Services.Diagnostics.PcCheck.Default.EndSession(why); }
            catch (Exception ex) { Logger.Log.Warn($"Reading summary skipped: {ex.Message}"); }
        }

        /// <summary>
        /// Loads the dialogue graph on a pool thread instead of inside the first matched line's UI tick
        /// (1.9-2.5 s on Genshin). Also called per OCR tick: a game or pack switch, or an engine that was
        /// still preparing at start, hands over a new engine while OCR keeps running. Never before OCR runs,
        /// so a session that never translates keeps the lazy-load RAM saving.
        /// </summary>
        /// <remarks>Holds no engine reference, so a replaced engine's graph can be collected. WarmUpAsync is
        /// once per Load: on a resident graph it is one volatile read, mid-load it returns the running task.</remarks>
        private void WarmDialogueContextIfNew()
        {
            _ = data?.ContextEngine?.WarmUpAsync();
        }

        /// <summary>
        /// What the overlap dialogs and the red alert say. In automatic mode the frame is the game's own, so the advice is
        /// to move the subtitles, never to draw the frame again.
        /// </summary>
        private string OverlapBody() => _areaMode == GI_Subtitles.Services.Detection.DialogueAreaMode.Auto
            ? LocalizedString("Dialog_OverlayInRegion_Body_Auto", "The subtitles sit on the game's dialogue, so Kaption would read its own translation. Drag them higher or lower and translation picks up again.")
            : LocalizedString("Dialog_OverlayInRegion_Body", "The subtitle box is sitting on top of the game's dialogue, so Kaption would start reading its own translation and loop forever. Drag the subtitle box out of the way, change its position in Subtitle style, or press Ctrl+Shift+R to mark the dialogue frame again. Translation resumes as soon as the box is clear.");

        private string OverlapDetails() => _areaMode == GI_Subtitles.Services.Detection.DialogueAreaMode.Auto
            ? LocalizedString("Dialog_OverlayInRegion_Details_Auto", "Still overlapping? On Subtitle style, move the subtitles with the Up and down slider.")
            : LocalizedString("Dialog_OverlayInRegion_Details", "Still overlapping after moving it? On Subtitle style, move the subtitles higher with Up and down, or lower Max height under Advanced. Guide with pictures: kaption.one/how-to/region#overlap");

        private bool TryGateOverlayNotInRegion()
        {
            try
            {
                if (_overlapOverrideAccepted) return true;
                if (notify == null) return true;

                var check = EvaluateOverlayRegionOverlap();
                if (!check.HasOverlap) return true;

                Logger.Log.Info($"OCR start blocked: overlay overlaps {check.Kind} region "
                                + $"(overlay={check.OverlayRect}, region={check.RegionRect}, projected={check.OverlayWasProjected}).");

                bool bypass = GI_Subtitles.Views.ModernDialog.Confirm(
                    owner: this,
                    title: LocalizedString("Dialog_OverlayInRegion_Title", "⚠ Subtitles cover the game's dialogue"),
                    body: OverlapBody(),
                    details: OverlapDetails(),
                    primaryText: LocalizedString("Dialog_OverlayInRegion_Primary", "Continue anyway"),
                    secondaryText: _areaMode == GI_Subtitles.Services.Detection.DialogueAreaMode.Auto
                        ? LocalizedString("Dialog_OverlayInRegion_SecondaryAuto", "I'll move the subtitles")
                        : LocalizedString("Dialog_OverlayInRegion_Secondary", "Mark the frame again"),
                    severity: GI_Subtitles.Views.DialogSeverity.Warn,
                    dangerousPrimary: true);

                if (bypass)
                {
                    _overlapOverrideAccepted = true;
                    Logger.Log.Info("TryGateOverlayNotInRegion: user granted bypass (overlap tolerated this session).");
                    return true;
                }

                // In automatic mode the frame is right and the subtitles are what moves: no picker.
                if (_areaMode == GI_Subtitles.Services.Detection.DialogueAreaMode.Auto) return false;

                // User chose "Mark the frame again" — fire the region picker instead
                // of just saying no. Cheaper than making them dig through menus
                // to find the button after the dialog already told them what
                // to do.
                try
                {
                    if (!ChooseRegion)
                    {
                        ChooseRegion = true;
                        bool saved = notify.ChooseRegion();
                        ChooseRegion = false;
                        if (saved)
                        {
                            NotifyRegionChanged();
                            data?.UpdateDashboardRegionInfo();
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Log.Warn($"TryGateOverlayNotInRegion: re-pick region failed: {ex.Message}");
                }
                return false;
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"TryGateOverlayNotInRegion threw: {ex.Message}");
                return true; // Fail open — never strand the user on a validator bug.
            }
        }

        /// <summary>
        /// Compute overlap between the overlay and the three capture regions,
        /// using live rendered bounds when available and layout-engine
        /// projection otherwise. Shared by the gate and the region-change
        /// event handlers so a single code path owns the math and the
        /// projection-vs-live decision.
        /// </summary>
        internal GI_Subtitles.Services.Validation.OverlapCheckResult EvaluateOverlayRegionOverlap()
        {
            // Overlay bounds: prefer actual rendered size; fall back to a
            // projection for first-run wizard / brand-new overlays that
            // haven't laid out yet.
            System.Windows.Rect overlayRect;
            bool projected;

            if (this.IsLoaded && this.ActualWidth > 0 && this.ActualHeight > 0)
            {
                // The size just asked for, not the last laid-out one: a new line sets Top and Height together and is
                // checked before the window's layout pass. With the panel growing away from the dialogue (2.6), Top
                // moves with every line, so the stale height made a shorter line look like it reached into the area.
                double width = !double.IsNaN(this.Width) && this.Width > 0 ? this.Width : this.ActualWidth;
                double height = !double.IsNaN(this.Height) && this.Height > 0 ? this.Height : this.ActualHeight;
                overlayRect = new System.Windows.Rect(
                    this.Left * Scale,
                    this.Top * Scale,
                    width * Scale,
                    height * Scale);
                projected = false;
            }
            else
            {
                overlayRect = ProjectOverlayFromDialogueRegion();
                projected = true;
            }

            return GI_Subtitles.Services.Validation.OverlayRegionValidator.Check(
                overlayRect,
                notify?.Region,
                notify?.Region2,
                notify?.AnswerRegion,
                projected);
        }

        /// <summary>
        /// Call after any code path that mutates the capture region. Clears
        /// the overlap-override flag so the next OCR start revalidates with
        /// the new geometry.
        /// </summary>
        internal void NotifyRegionChanged()
        {
            _overlapOverrideAccepted = false;
        }

        /// <summary>
        /// Post-change notification: clears the session override and, if the
        /// new region creates an overlay-in-region overlap, surfaces a
        /// non-blocking Warn dialog so the user sees the problem BEFORE they
        /// try to start OCR and hit the gate. Called from every region-edit
        /// call site (Dashboard "Select Region", Ctrl+Shift+R hotkey, wizard,
        /// auto-detect). Safe to call with any <paramref name="dialogOwner"/>
        /// (Settings window, Setup Wizard, MainWindow) — the dialog centres
        /// on it.
        /// </summary>
        internal void OnCaptureRegionUserChange(System.Windows.Window dialogOwner)
        {
            ResetOcrPipelineState(clearImageCaches: true);
            // A new dialogue area is a new trial: what the old one read says nothing about it.
            _sessionEvidence.Reset();
            data?.ResetSessionCheck();
            // Early start only: the OCR tick is what catches every way the area changes (auto-fill, onboarding).
            if (_engineReady) FitDetectorToArea();
            ShowOverlapWarnIfNeeded(dialogOwner, clearOverride: true);
        }

        // The engine and area FitDetectorToArea last settled; UI thread only.
        private PaddleOCREngine _detectorFitEngine;
        private string[] _detectorFitArea;
        private int _detectorFitInFlight;

        /// <summary>
        /// DirectML keeps one fast detector shape per session, the first it ran, so an area picked after the engine
        /// loaded read about four times slower until a restart (audit B1). When the dialogue area's shape differs,
        /// rebuild the detector in the background. Free on the tick while nothing changed: every area change
        /// replaces <c>notify.Region</c>.
        /// </summary>
        private void FitDetectorToArea()
        {
            PaddleOCREngine engine = data?.engine;
            string[] area = notify?.Region;
            if (engine == null || area == null) return;
            if (ReferenceEquals(engine, _detectorFitEngine) && ReferenceEquals(area, _detectorFitArea)) return;
            if (!GI_Subtitles.Services.Detection.CaptureRegionValidator.TryParse(area, out _, out _, out int width, out int height))
                return;
            if (engine.NeedsDetectorFor(new OpenCvSharp.Size(width, height)))
            {
                // One rebuild at a time; a change during it is picked up on a later tick.
                if (Interlocked.CompareExchange(ref _detectorFitInFlight, 1, 0) != 0) return;
                SettingsWindow settings = data;
                Task.Run(() =>
                {
                    try
                    {
                        settings.FitDetectorToArea(() =>
                            GI_Subtitles.Services.Detection.CaptureRegionValidator.TryParse(
                                notify?.Region, out _, out _, out int w, out int h)
                                ? new OpenCvSharp.Size(w, h)
                                : null);
                    }
                    catch (Exception ex)
                    {
                        Logger.Log.Warn($"OCR detector fit to the dialogue area failed: {ex.Message}");
                    }
                    finally
                    {
                        Volatile.Write(ref _detectorFitInFlight, 0);
                        // An area settled while this ran was judged against the old shape: judge it again.
                        try
                        {
                            Dispatcher.BeginInvoke(new Action(() =>
                            {
                                _detectorFitEngine = null;
                                _detectorFitArea = null;
                            }));
                        }
                        catch (Exception ex) { Logger.Log.Warn($"OCR detector fit: could not reset its check: {ex.Message}"); }
                    }
                });
            }
            _detectorFitEngine = engine;
            _detectorFitArea = area;
        }

        /// <summary>
        /// Post-change notification for Settings → Display edits that resize
        /// or reposition the overlay (MaxOverlayHeight/Width, Pad). Fires the
        /// same Warn dialog as the capture-region path so the user gets
        /// symmetric coverage: changing EITHER side of the equation surfaces
        /// the warning. Clears the session override because the new overlay
        /// geometry might have made the previously-accepted overlap worse OR
        /// better — either way, re-evaluate on next Start.
        /// </summary>
        internal void OnOverlaySizeUserChange(System.Windows.Window dialogOwner)
            => ShowOverlapWarnIfNeeded(dialogOwner, clearOverride: true);

        /// <summary>
        /// Called when OCR starts. If the subtitle box has no content yet
        /// (fresh launch, game not in a dialogue scene), show a small
        /// placeholder so the box is visibly on screen and the user can
        /// grab + reposition it BEFORE any dialogue appears. The first
        /// real translation overwrites the placeholder naturally via
        /// UpdateText; stopping OCR clears it in
        /// <see cref="ClearReadyPlaceholderIfActive"/>.
        /// </summary>
        private void ShowReadyPlaceholderIfEmpty()
        {
            try
            {
                if (_inRuntimeOverlapDragMode) return; // drag-fix owns the text
                if (!ShowText) return;
                if (SubtitleText == null) return;
                if (!string.IsNullOrWhiteSpace(SubtitleText.Text) && SubtitleText.Text != _readyPlaceholderText)
                    return; // real translation already on screen — don't overwrite

                _readyPlaceholderText = BeginReadyBox();
                SubtitleText.Text = _readyPlaceholderText;
                SubtitleText.Visibility = System.Windows.Visibility.Visible;
                if (SubtitleBackground != null)
                {
                    SubtitleBackground.BeginAnimation(OpacityProperty, null);
                    SubtitleBackground.Opacity = 1;
                    SubtitleBackground.Visibility = System.Windows.Visibility.Visible;
                }
                _subtitleVisible = true;
                // Force the window to a reasonable size so the placeholder
                // renders at a grabbable scale on first draw.
                if (this.ActualWidth < 320) this.Width = 360;
                if (this.ActualHeight < 48) this.Height = 56;
                _placeholderActive = true;
                UpdateWindowHeightAndTop();
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"ShowReadyPlaceholderIfEmpty: {ex.Message}");
            }
        }

        /// <summary>
        /// Clear the ready-placeholder when real translation arrives or
        /// when OCR stops. Safe to call when there's no active placeholder.
        /// </summary>
        private void ClearReadyPlaceholderIfActive()
        {
            if (!_placeholderActive) return;
            try
            {
                if (SubtitleText != null && SubtitleText.Text == _readyPlaceholderText)
                {
                    SubtitleText.Text = string.Empty;
                    HidePanelNow();
                }
                ForgetReadyBox();
            }
            catch { /* cosmetic, never fatal */ }
        }

        private bool _placeholderActive;
        private string _readyPlaceholderText;

        /// <summary>
        /// Runtime guard — call after every layout recomputation
        /// (<see cref="UpdateWindowPosition"/>, <see cref="UpdateWindowHeightAndTop"/>).
        /// If the overlay's bounds now intersect any capture region, HIDE the
        /// overlay (zero opacity) and show a persistent red alert banner
        /// pointing at the fix. When the overlap clears on a subsequent tick
        /// (user redrew the region, bumped padding, shrank MaxHeight), the
        /// overlay is restored.
        ///
        /// <para>Why hide instead of mask: MaskOverlayAreas paints overlap
        /// pixels black in the OCR bitmap — that stops the literal feedback
        /// loop but the user still sees garbled output over their dialogue.
        /// Hiding the overlay removes the source of the loop entirely AND
        /// makes the failure mode explicit ("subtitle is gone, banner says
        /// why"). MaskOverlayAreas stays as a belt-and-braces for timing
        /// windows where the overlay renders one frame before this guard
        /// runs.</para>
        ///
        /// <para>Session override: respects <see cref="_overlapOverrideAccepted"/>.
        /// If the user has deliberately clicked "Continue anyway" on the
        /// start-OCR gate, the runtime guard also steps aside — we don't
        /// second-guess a deliberate decision.</para>
        /// </summary>
        /// <param name="byPlayer">The player moved something. While translation is stopped only that turns the box red.</param>
        private void CheckRuntimeOverlapAndApply(bool byPlayer = false)
        {
            try
            {
                if (_overlapOverrideAccepted)
                {
                    // User clicked "Continue anyway" on the start-OCR gate.
                    // Step aside — don't second-guess a deliberate choice.
                    if (_overlapAlertOverlay != null && _overlapAlertOverlay.IsShown)
                        _overlapAlertOverlay.Hide();
                    if (_inRuntimeOverlapDragMode) ExitRuntimeOverlapState();
                    return;
                }

                var check = EvaluateOverlayRegionOverlap();
                if (check.HasOverlap)
                {
                    if (byPlayer || _inRuntimeOverlapDragMode || OCRTimer.IsEnabled) EnterRuntimeOverlapState(check);
                }
                else
                {
                    ExitRuntimeOverlapState();
                }
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"CheckRuntimeOverlapAndApply: {ex.Message}");
            }
        }

        private void EnterRuntimeOverlapState(GI_Subtitles.Services.Validation.OverlapCheckResult check)
        {
            // Keep the subtitle box VISIBLE but wrap it in a red "drag me"
            // treatment so the user can grab it and move it out of the way.
            // Hiding the overlay (old behaviour) made the failure mode
            // obvious but denied the user the most natural fix — drag.
            // OCR is paused via the _inRuntimeOverlapDragMode flag (see
            // GetOCR's early-return) so the overlay's text can't start a
            // feedback loop while the user repositions.
            if (!_inRuntimeOverlapDragMode)
            {
                _inRuntimeOverlapDragMode = true;
                _overlapAway = _hotkeyScopeTimer != null
                    && ClassifyForegroundWindow(GetForegroundWindow()) == GI_Subtitles.Services.Detection.ForegroundTarget.Other;
                ApplyPanelVisibility();
                try
                {
                    if (SubtitleBackground != null)
                    {
                        _subtitleBgBeforeOverlap = SubtitleBackground.Background;
                        _subtitleMinWidthBeforeOverlap = SubtitleBackground.MinWidth;
                        _subtitleMinHeightBeforeOverlap = SubtitleBackground.MinHeight;

                        // Dark red tint with solid border so the box is
                        // unmistakeable against any game background.
                        SubtitleBackground.Background = new System.Windows.Media.SolidColorBrush(
                            System.Windows.Media.Color.FromArgb(0xE0, 0xB0, 0x1F, 0x1F));
                        SubtitleBackground.BorderBrush = System.Windows.Media.Brushes.Red;
                        SubtitleBackground.BorderThickness = new System.Windows.Thickness(3);
                        SubtitleBackground.Cursor = System.Windows.Input.Cursors.SizeAll;
                        // Force a grabbable size — without this the Border
                        // collapses to just its padding (~38×26 px) when the
                        // translator is paused and SubtitleText goes blank,
                        // and the user sees nothing to drag.
                        SubtitleBackground.MinWidth = 480;
                        SubtitleBackground.MinHeight = 90;
                    }

                    // Replace the (possibly blank) translation text with a
                    // drag hint so the red box has readable, clickable
                    // content and the user knows what to do. Save the
                    // previous text/header so we can restore when overlap
                    // clears. CRITICAL: also force Visibility on every
                    // element in the chain — any one collapsed node makes
                    // the whole thing disappear and the user sees nothing
                    // to grab. We restore originals on exit.
                    if (SubtitleText != null)
                    {
                        _subtitleTextBeforeOverlap = SubtitleText.Text;
                        _subtitleTextVisibilityBeforeOverlap = SubtitleText.Visibility;
                        SubtitleText.Text = LocalizedString(
                            "Runtime_OverlapDragHint",
                            "⇕  Drag me out of the dialogue area");
                        SubtitleText.Visibility = System.Windows.Visibility.Visible;
                    }
                    if (HeaderText != null)
                    {
                        _headerTextBeforeOverlap = HeaderText.Text;
                        _headerVisibilityBeforeOverlap = HeaderText.Visibility;
                        HeaderText.Text = string.Empty;
                        HeaderText.Visibility = System.Windows.Visibility.Collapsed;
                        SubtitleBackground.HidePair();
                    }
                    // SubtitleBackground can be collapsed by the game-
                    // lost-focus path (GetOCR ~line 694). It can also be
                    // hidden by the "toggle subtitles" hotkey. Either way,
                    // in drag-fix mode we override both.
                    if (SubtitleBackground != null)
                    {
                        _subtitleBgVisibilityBeforeOverlap = SubtitleBackground.Visibility;
                        // The panel is hidden by opacity between lines; remember it so leaving this state hides it again
                        // instead of leaving an empty panel on screen.
                        _subtitleBgOpacityBeforeOverlap = SubtitleBackground.Opacity;
                        SubtitleBackground.Visibility = System.Windows.Visibility.Visible;
                    }
                    // Force MainWindow itself visible + opaque. Some config
                    // paths drop Opacity (e.g. user slider for "subtle"
                    // overlays) or collapse the window entirely when the
                    // game isn't foreground. In drag-fix mode the user has
                    // to see it to grab it.
                    _opacityBeforeOverlap = this.Opacity;
                    if (this.Opacity < 1.0) this.Opacity = 1.0;
                    if (this.Visibility != System.Windows.Visibility.Visible)
                        this.Visibility = System.Windows.Visibility.Visible;
                    // Clear any focus-loss hide flag so the SubtitleBackground
                    // doesn't get re-collapsed on the next timer tick.
                    _hiddenForFocusLoss = false;
                    // Force a reasonable window size so the box is obviously
                    // visible regardless of what the layout engine computed
                    // from the now-hint-only text content.
                    if (this.ActualWidth < 480) this.Width = 520;
                    if (this.ActualHeight < 90) this.Height = 110;

                    // While in drag-fix mode the box MUST be hit-testable
                    // even if the user had previously enabled click-through
                    // — otherwise the drag attempt falls through to the
                    // game and nothing happens.
                    _clickThroughRestoreTimer?.Stop();
                    SetClickThrough(false);
                }
                catch (Exception ex) { Logger.Log.Warn($"EnterRuntimeOverlapState visual: {ex.Message}"); }
            }

            // Reassert on every overlap check, not only on the transition.
            // A fade animation or queued layout callback may have been
            // scheduled before the guard became active.
            EnsureRuntimeOverlapHandleVisible();
            if (_overlapAway) return;

            if (_overlapAlertOverlay == null)
                _overlapAlertOverlay = new OverlapAlertOverlay(Scale);

            // Unified with the gate/warn dialog: one Title + Body string for
            // every user-facing "box covers dialogue" surface (dialog, warn,
            // runtime alert). Short badge variant lives in Overlap_Badge_Warning.
            string title = LocalizedString("Dialog_OverlayInRegion_Title",
                "⚠ Subtitles cover the game's dialogue");
            string body = OverlapBody();

            _overlapAlertOverlay.Show(
                regionScreenPx: check.RegionRect,
                intersectionScreenPx: check.IntersectionRect,
                titleText: title,
                bodyText: body);
        }

        /// <summary>
        /// Keep the actual subtitle HWND visible and grabbable for as long as
        /// the red overlap warning is active. This cancels animations queued
        /// by the normal subtitle lifetime logic and restores the drag hint
        /// without altering the text saved for restoration after the move.
        /// </summary>
        private void EnsureRuntimeOverlapHandleVisible()
        {
            if (!_inRuntimeOverlapDragMode)
                return;

            try
            {
                _idleHideTimer?.Stop();

                if (SubtitleText != null)
                {
                    SubtitleText.BeginAnimation(OpacityProperty, null);
                    SubtitleText.Opacity = 1;
                    SubtitleText.Text = LocalizedString(
                        "Runtime_OverlapDragHint",
                        "⇕  Drag me out of the dialogue area");
                    SubtitleText.Visibility = System.Windows.Visibility.Visible;
                }

                if (SubtitleBackground != null)
                {
                    SubtitleBackground.BeginAnimation(OpacityProperty, null);
                    SubtitleBackground.Opacity = 1;
                    SubtitleBackground.Visibility = System.Windows.Visibility.Visible;
                    SubtitleBackground.MinWidth = Math.Max(480, SubtitleBackground.MinWidth);
                    SubtitleBackground.MinHeight = Math.Max(90, SubtitleBackground.MinHeight);
                }

                this.BeginAnimation(OpacityProperty, null);
                this.Opacity = 1;
                if (this.Visibility != System.Windows.Visibility.Visible)
                    this.Visibility = System.Windows.Visibility.Visible;
                if (this.ActualWidth < 480) this.Width = 520;
                if (this.ActualHeight < 90) this.Height = 110;

                _subtitleVisible = true;
                _hiddenForFocusLoss = false;
                SetClickThrough(false);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"EnsureRuntimeOverlapHandleVisible: {ex.Message}");
            }
        }

        private void ExitRuntimeOverlapState()
        {
            if (_inRuntimeOverlapDragMode)
            {
                _inRuntimeOverlapDragMode = false;
                ApplyPanelVisibility();
                try
                {
                    if (SubtitleBackground != null)
                    {
                        // Restore the original brush; fall back to the XAML
                        // default if we somehow lost the reference.
                        SubtitleBackground.Background = _subtitleBgBeforeOverlap ??
                            new System.Windows.Media.SolidColorBrush(
                                System.Windows.Media.Color.FromArgb(0xB0, 0, 0, 0));
                        SubtitleBackground.BorderBrush = null;
                        SubtitleBackground.BorderThickness = new System.Windows.Thickness(0);
                        SubtitleBackground.Cursor = System.Windows.Input.Cursors.Hand;
                        SubtitleBackground.MinWidth = _subtitleMinWidthBeforeOverlap;
                        SubtitleBackground.MinHeight = _subtitleMinHeightBeforeOverlap;
                    }
                    _subtitleBgBeforeOverlap = null;

                    // Restore the original texts + visibility. We deliberately
                    // don't re-measure the window here — the next OCR tick
                    // (now unpaused) will call UpdateWindowHeightAndTop and
                    // resize the box to fit whatever new translation comes
                    // in. Until then the box shows the prior translation.
                    if (SubtitleText != null)
                    {
                        if (_subtitleTextBeforeOverlap != null)
                            SubtitleText.Text = _subtitleTextBeforeOverlap;
                        SubtitleText.Visibility = _subtitleTextVisibilityBeforeOverlap;
                    }
                    _subtitleTextBeforeOverlap = null;

                    if (HeaderText != null)
                    {
                        if (_headerTextBeforeOverlap != null)
                            HeaderText.Text = _headerTextBeforeOverlap;
                        HeaderText.Visibility = _headerVisibilityBeforeOverlap;
                    }
                    _headerTextBeforeOverlap = null;

                    if (SubtitleBackground != null)
                    {
                        SubtitleBackground.Visibility = _subtitleBgVisibilityBeforeOverlap;
                        // The drag hint forced the panel opaque; with no line on screen it goes back to hidden (an empty
                        // panel used to stay behind after the overlap cleared).
                        SubtitleBackground.BeginAnimation(OpacityProperty, null);
                        SubtitleBackground.Opacity = _subtitleBgOpacityBeforeOverlap;
                        _subtitleVisible = _subtitleBgVisibilityBeforeOverlap == System.Windows.Visibility.Visible && _subtitleBgOpacityBeforeOverlap > 0;
                    }

                    // Restore opacity only if the user had a lower preference.
                    if (_opacityBeforeOverlap > 0)
                        this.Opacity = _opacityBeforeOverlap;

                    // Restore click-through to the user's configured state.
                    SetClickThrough(_clickThroughEnabled);
                }
                catch (Exception ex) { Logger.Log.Warn($"ExitRuntimeOverlapState visual: {ex.Message}"); }
            }

            if (_overlapAlertOverlay != null && _overlapAlertOverlay.IsShown)
                _overlapAlertOverlay.Hide();
        }

        private void ShowOverlapWarnIfNeeded(System.Windows.Window dialogOwner, bool clearOverride)
        {
            try
            {
                if (clearOverride) NotifyRegionChanged();

                // Refresh the runtime overlap state whenever the user
                // changes region or overlay geometry. Without this, the
                // runtime red alert continues to show the OLD region
                // outline even after the user fixes things with
                // Ctrl+Shift+R or by tweaking Settings — and the drag-fix
                // mode never exits because nothing re-evaluates. Running
                // this before the Warn dialog means the dialog ALSO
                // reflects the new state (if the user's edit resolved the
                // overlap, the warning simply doesn't fire).
                CheckRuntimeOverlapAndApply(byPlayer: true);

                var check = EvaluateOverlayRegionOverlap();
                if (!check.HasOverlap) return;

                Logger.Log.Info($"User-edit overlap warning: overlay overlaps {check.Kind} region "
                                + $"(overlay={check.OverlayRect}, region={check.RegionRect}, projected={check.OverlayWasProjected}).");

                // Warn (not Confirm): this fires AFTER the edit, so there's
                // no "continue or cancel" decision to make — we're just
                // telling the user what they just did. The actual blocking
                // happens at the OCR-start gate.
                GI_Subtitles.Views.ModernDialog.Warn(
                    owner: dialogOwner ?? this,
                    title: LocalizedString("Dialog_OverlayInRegion_Title", "⚠ Subtitles cover the game's dialogue"),
                    body: OverlapBody(),
                    details: OverlapDetails());
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"ShowOverlapWarnIfNeeded: {ex.Message}");
            }
        }

        /// <summary>
        /// Project the overlay rectangle for the current dialogue region,
        /// using MainWindow's screen + DPI context. Returns Rect.Empty when
        /// no region is configured or the screen lookup fails — callers must
        /// guard against the empty case.
        /// </summary>
        private System.Windows.Rect ProjectOverlayFromDialogueRegion()
        {
            try
            {
                var region = GI_Subtitles.Services.Validation.OverlayRegionValidator.ParseRegion(notify?.Region);
                if (region.IsEmpty) return System.Windows.Rect.Empty;

                Screen targetScreen = null;
                foreach (var screen in Screen.AllScreens)
                {
                    if (screen.WorkingArea.Contains(
                            new System.Drawing.Point((int)region.X, (int)region.Y)))
                    {
                        targetScreen = screen;
                        break;
                    }
                }
                if (targetScreen == null) targetScreen = Screen.PrimaryScreen;

                var screenBounds = new System.Windows.Rect(
                    targetScreen.Bounds.Left,
                    targetScreen.Bounds.Top,
                    targetScreen.Bounds.Width,
                    targetScreen.Bounds.Height);

                return GI_Subtitles.Services.Validation.OverlayRegionValidator
                    .ProjectOverlayRectUsingConfig(region, screenBounds, Scale);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"ProjectOverlayFromDialogueRegion failed: {ex.Message}");
                return System.Windows.Rect.Empty;
            }
        }

        /// <summary>
        /// Opens the setup wizard window. Can be called on first run or via Dashboard.
        /// </summary>
        private Views.OnboardingWindow _setupWindow;

        /// <summary>"Uruchom kreator" (Help, status bar): the setup window over the running app.</summary>
        private void ShowSetupWizard()
        {
            if (_setupWindow != null)
            {
                if (_setupWindow.WindowState == WindowState.Minimized) _setupWindow.WindowState = WindowState.Normal;
                _setupWindow.Activate();
                return;
            }
            var w = new Views.OnboardingWindow(App.LicenseService, Views.Shell.OnboardingMode.Rerun)
            {
                ChooseRegion = () => notify.ChooseRegion(),
                SwitchGame = id => data?.SwitchGame(id),
                AutoStartChanged = on =>
                {
                    data?.AutoStartSettingChanged?.Invoke(on);
                    data?.RefreshAutoStartControls();
                },
            };
            data?.ConnectSetup(w);
            w.RegionChanged = () =>
            {
                // DialogueAreaStore.Changed already gave the reader the new area.
                data?.UpdateDashboardRegionInfo();
                OnCaptureRegionUserChange(dialogOwner: w);
            };
            try
            {
                w.Owner = data;
                w.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            catch { /* owner is cosmetic */ }
            w.Closed += (_, __) =>
            {
                var outcome = w.Result;
                _setupWindow = null;
                data?.RefreshAutoStartControls(); // "Start with Windows" may have been ticked on the last step
                if (outcome == Views.OnboardingWindow.Outcome.Characters) data?.ShowCharactersPage();
                else if (outcome == Views.OnboardingWindow.Outcome.Start) data?.ShowStartPage();
            };
            _setupWindow = w;
            w.Show();
            w.Activate();
        }

        /// <summary>
        /// Force an immediate OCR + translation, bypassing stability checks and interval throttle.
        /// Triggered by hotkey.
        /// </summary>
        private void ForceOcrTranslate()
        {
            if (_isOcrRunning) return;

            // Same gates as the regular Start path — a force-OCR hotkey press
            // with no region configured was crashing inside CaptureAndMask.
            // Show the same localized dialog so the user knows which precondition
            // is missing rather than getting silent no-ops.
            if (!TryGateOcrStart()) return;
            if (!TryGateInitialDictionarySync()) return;
            if (!TryGateEngineReady()) return;
            if (!TryGateMatcherReady()) return;
            if (!TryGateRegionConfigured()) return;
            if (!TryGateGameRunning()) return;
            if (!TryGateFullscreenTip()) return;
            if (!TryGateOverlayNotInRegion()) return;

            Bitmap target = null;
            Mat frameMat = null;
            try
            {
                _overlayAreaHistory.NextTick();
                target = CaptureAndMask(notify.Region);
                if (target == null) return;

                frameMat = target.ToMat();
                if (frameMat == null || frameMat.Empty())
                {
                    return;
                }

                _lastOcrTime = DateTime.UtcNow;
                SetWindowPos(new WindowInteropHelper(this).Handle, -1, 0, 0, 0, 0, TopmostNoActivate);
                TriggerOcrAsync(frameMat, target, null, null);
                Count(UsageItems.ForceRead);
                frameMat = null;
                target = null;
            }
            catch (Exception ex)
            {
                if (!App.TryHandleFileBlock(ex)) Logger.Log.Error($"ForceOcrTranslate error: {ex}");
            }
            finally
            {
                frameMat?.Dispose();
                ReleaseCapturedBitmap(target);
            }
        }

        private ItemGlossary ForegroundItemGlossary(IntPtr foreground)
        {
            if (foreground == IntPtr.Zero) return null;
            GetWindowThreadProcessId(foreground, out uint pid);
            string processName = ResolveForegroundProcessName(foreground, pid);
            if (!ItemGlossary.KnowsProcess(processName)) return null;
            var title = new StringBuilder(256);
            GetWindowText(foreground, title, title.Capacity);
            return ItemGlossary.ForWindow(processName, title.ToString());
        }

        /// <summary>Capture the tooltip as the player saw it before moving the mouse to draw the selection.</summary>
        private static Bitmap PickQuickTranslateFrame(IntPtr foreground, out System.Drawing.Rectangle selection)
        {
            try
            {
                var rect = Screenshot.Screenshot.PickSnapshot(out var pixels, out var origin);
                return QuickTranslateArea.TryFromPicker(rect, out selection)
                    ? QuickTranslateArea.Crop(pixels, origin, selection) : null;
            }
            finally { RestoreForeground(foreground); }
        }

        /// <summary>Ctrl+Q picks from the frozen frame. Ctrl+Shift+Q reads the last area once, or opens the picker.</summary>
        private async Task QuickTranslateRegion(bool repeat = false)
        {
            if (_quickTranslateBusy || (DateTime.UtcNow - _lastQuickTranslateUtc).TotalMilliseconds < 300) return;
            if (!TryGateEngineReady()) return;
            _lastQuickTranslateUtc = DateTime.UtcNow;
            _quickTranslateBusy = true;

            Bitmap target = null;
            OpenCvSharp.Mat frameMat = null;
            try
            {
                // A click in the last popup gave it focus. Closing it returns focus to the game.
                CloseQuickTranslatePopup();
                IntPtr foreground = GetForegroundWindow();
                var glossary = ForegroundItemGlossary(foreground);
                // Item lookups have their own exact phrases and never use another game's pack or cards.
                if (glossary == null && !TryGateMatcherReady()) return;
                var masks = OverlayAreasForOneOffRead();
                System.Drawing.Rectangle selection;
                if (repeat && QuickTranslateArea.TryLoad(out selection, glossary?.GameId))
                {
                    target = CaptureRegion(selection.X, selection.Y, selection.Width, selection.Height);
                    if (target == null) return;
                }
                else
                {
                    target = PickQuickTranslateFrame(foreground, out selection);
                    if (target == null) return;
                    QuickTranslateArea.Save(selection, glossary?.GameId);
                }

                // Mask the panels visible at the time of capture, even if they closed during the drag.
                OverlayMask.Apply(target, selection, masks);
                frameMat = target.ToMat();
                if (frameMat == null || frameMat.Empty()) return;

                var engine = data.engine;
                var matcher = glossary == null ? data.Matcher : null;
                // The picker can outlive a recovery that swapped in the compatibility reader.
                if (matcher?.LocalExactOnly == true && SettingsWindow.ReaderMustRestart(engine?.ModelName, data.ActiveLocalPair?.Source)) return;
                var layers = matcher == null ? null : LayersFor(matcher);
                var mat = frameMat;
                var bitmap = target;
                frameMat = null; // ownership moves to the worker, which releases both
                target = null;
                var (segments, lines) = await Task.Run(() => RecognizeQuickTranslate(engine, matcher, layers, mat, bitmap, glossary));

                ShowQuickTranslatePopup(segments, selection, glossary?.Name);
                if (glossary == null) Count(repeat ? UsageItems.QuickTranslateAgain : UsageItems.QuickTranslateNew);
                if (glossary == null && lines.Count > 0) _ = AttachCharacterOverviewAsync(_quickTranslatePopup, lines);
            }
            catch (Exception ex)
            {
                if (!App.TryHandleFileBlock(ex)) Logger.Log.Error($"QuickTranslate error: {ex}");
            }
            finally
            {
                frameMat?.Dispose();
                ReleaseCapturedBitmap(target);
                _quickTranslateBusy = false;
            }
        }

        private (IReadOnlyList<QuickTranslateSegment> segments, IReadOnlyList<string> lines) RecognizeQuickTranslate(
            PaddleOCREngine engine, OptimizedMatcher matcher, GI_Subtitles.Services.Community.TranslationLayers layers,
            OpenCvSharp.Mat frame, System.Drawing.Bitmap captured, ItemGlossary glossary)
        {
            var none = (Array.Empty<QuickTranslateSegment>(), (IReadOnlyList<string>)Array.Empty<string>());
            try
            {
                if (engine == null) return none;
                using var limit = new CancellationTokenSource(QuickTranslateLimit);
                OCRResult ocr = engine.DetectTextFromMat(frame, limit.Token);
                // Removing just one uncertain block could turn a negation into a positive match.
                if (glossary == null && matcher?.LocalExactOnly == true &&
                    ocr?.TextBlocks?.Any(block => !LocalSourceText.IsConfident(block.Score)) == true) return none;
                var lines = QuickTranslateSegmenter.OrderLines(
                    (ocr?.TextBlocks ?? new List<PaddleOCRSharp.TextBlock>()).Select(ToQuickTranslateLine));
                if (lines.Count == 0)
                {
                    // Says so in a normal bundle; "no text" was otherwise invisible at INFO (KAP-EF8C-C5CF).
                    Logger.Log.Info($"QuickTranslate: 0 lines read in {frame.Width}x{frame.Height} ({engine.ExecutionProvider}).");
                    return none;
                }
                if (glossary != null) return (glossary.Translate(lines), lines);
                if (matcher == null)
                    return (new[] { QuickTranslateSegment.Unmatched(string.Join("\n", lines)) }, lines);

                var clock = Stopwatch.StartNew();
                var probe = QuickTranslateSegmenter.ProbeWith(matcher);
                var segments = QuickTranslateSegmenter.Segment(lines, layers?.Over(probe) ?? probe);
                Logger.Log.Info($"QuickTranslate: {lines.Count} lines → {segments.Count} segments " +
                                $"({segments.Count(s => s.IsMatched)} matched) in {clock.ElapsedMilliseconds} ms");
                return (segments, lines);
            }
            catch (Exception ex)
            {
                if (TryHandleReaderBlock(ex, engine) || TryRecoverFromOcrDeviceLoss(ex, engine, "quick translate")) return none;
                if (IsOcrTimeout(ex)) Logger.Log.Warn($"QuickTranslate gave up after {QuickTranslateLimit.TotalSeconds:0} s: {ex.Message}");
                else Logger.Log.Error($"QuickTranslate OCR error: {ex}");
                return none;
            }
            finally
            {
                frame?.Dispose();
                ReleaseCapturedBitmap(captured); // pooled: return it, never Dispose
            }
        }

        private static (string text, float top, float left, float height) ToQuickTranslateLine(PaddleOCRSharp.TextBlock block)
        {
            var points = block?.BoxPoints;
            if (points == null || points.Length == 0) return (block?.Text, 0f, 0f, 0f);
            float top = points.Min(p => p.Y);
            return (block.Text, top, points.Min(p => p.X), points.Max(p => p.Y) - top);
        }

        /// <summary>
        /// Recognises the character behind a skill panel and adds the Overview tab. Runs after the
        /// popup is up, so the translation never waits on it; a closed or replaced popup is skipped.
        /// </summary>
        private async Task AttachCharacterOverviewAsync(QuickTranslatePopup popup, IReadOnlyList<string> lines)
        {
            if (popup == null) return;
            try
            {
                string game = Config.Get("Game", Game) ?? Game;
                var lookup = _characterLookup;
                var icons = CharacterImageCache.ForGame(game);
                // Disk checks and image decoding stay off the UI thread, which also paces the overlay.
                var found = await Task.Run(async () =>
                {
                    var catalog = await CharacterCatalogService.GetAsync(game).ConfigureAwait(false);
                    if (catalog.IsEmpty) return default;
                    var (record, automatic, skill) = DetectorFor(catalog).ForPopup(lines);
                    if (record == null) return default;
                    var m = CharacterOverviewBuilder.Build(record, catalog, lookup, skill?.Variant);
                    CharacterIcons.ApplyCached(m, icons);
                    CharacterOverviewViewModel.PrepareVisuals(m);
                    return (model: m, record, automatic, skill);
                });

                var model = found.model;
                if (model == null || !ReferenceEquals(popup, _quickTranslatePopup) || !popup.IsVisible) return;
                Func<string> plain = () => model.ToPlainText(key => TryFindResource(key) as string);
                QuickTranslateContext Context() => new(model, found.record, lines, found.skill, tentative: !found.automatic);
                popup.SetCharacter(new CharacterOverviewView(model), Context(), plain, found.automatic);

                // Images not on disk yet: render now, swap in the full view once they arrive.
                if (await CharacterOverviewViewModel.FetchVisualsAsync(model, icons))
                {
                    await Task.Run(() => CharacterOverviewViewModel.PrepareVisuals(model));
                    if (ReferenceEquals(popup, _quickTranslatePopup) && popup.IsVisible)
                        popup.SetCharacter(new CharacterOverviewView(model), Context(), plain);
                }
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Character overview not attached: {ex.Message}");
            }
        }

        private CharacterDetector DetectorFor(CharacterCatalog catalog)
        {
            lock (_detectorGate)
            {
                if (!ReferenceEquals(_detectorCatalog, catalog))
                {
                    _detectorCatalog = catalog;
                    _detector = new CharacterDetector(catalog);
                }
                return _detector;
            }
        }

        private void ShowQuickTranslatePopup(IReadOnlyList<QuickTranslateSegment> segments, System.Drawing.Rectangle selection, string itemGame)
        {
            CloseQuickTranslatePopup();
            try
            {
                var popup = new QuickTranslatePopup(segments, QuickTranslateSettings.Load(), selection, itemGame);
                // Its own timer, a click or a new Ctrl+Q: every close leaves its place masked for a moment.
                popup.Closing += (s, e) => RememberClosingPopup(popup);
                popup.GuideOpened += () => data?.EndCharactersIntro("used");
                popup.Closed += (s, e) =>
                {
                    if (ReferenceEquals(_quickTranslatePopup, s)) _quickTranslatePopup = null;
                };
                _quickTranslatePopup = popup;
                popup.Show();
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"QuickTranslate popup failed: {ex}");
                CloseQuickTranslatePopup();
            }
        }

        private void CloseQuickTranslatePopup()
        {
            var popup = _quickTranslatePopup;
            _quickTranslatePopup = null;
            if (popup == null) return;
            RememberClosingPopup(popup);
            try { popup.CloseNow(); }
            catch (Exception ex) { Logger.Log.Warn($"QuickTranslate popup close: {ex.Message}"); }
        }

        /// <summary>The next frame can still show a popup that is closing: reads keep masking its place for a moment (OverlayScreenAreas).</summary>
        private void RememberClosingPopup(QuickTranslatePopup popup)
        {
            try
            {
                if (popup == null || !popup.IsVisible) return;
                var bounds = popup.PhysicalBounds;
                if (bounds.Width <= 0 || bounds.Height <= 0) return;
                _closedPopupArea = bounds;
                _closedPopupMaskedUntil = Environment.TickCount64 + CaptureVisibility.HideSettleMs;
            }
            catch (Exception ex) { Logger.Log.Info($"QuickTranslate popup bounds at close: {ex.Message}"); }
        }

        /// <summary>The region picker activates itself; hand focus back to the game afterwards.</summary>
        private static void RestoreForeground(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                if (IsWindow(hwnd)) SetForegroundWindow(hwnd);
            }
            catch (Exception ex)
            {
                if (Logger.IsDebugEnabled) Logger.Log.Debug($"RestoreForeground: {ex.Message}");
            }
        }

        /// <summary>
        /// Async trigger OCR: execute the time-consuming OCR and hash matching logic in the background thread, only call when the subtitle pixel changes significantly.
        /// </summary>
        /// <param name="frameToProcess">Image Mat for OCR (caller has already Clone)</param>
        /// <param name="target">Original screenshot Bitmap, saved to a file in debug mode</param>
        /// <param name="answerTarget">Optional answer region bitmap (null if no answer region configured)</param>
        private async void TriggerOcrAsync(
            Mat frameToProcess, Bitmap target, Bitmap answerTarget, Mat binaryBaseline)
        {
            _isOcrRunning = true;
            int pipelineGeneration = Volatile.Read(ref _ocrPipelineGeneration);
            bool commitBaseline = false;
            bool retryFrame = false;
            string processedFrameHash = string.Empty;
            string detectedText = string.Empty;
            bool rejectedLocalDialogue = false;
            string detectedNpcName = string.Empty;
            DetectedTextResult detectedTextLayout = null;
            string[] detectedAnswers = null;
            bool clearAnswers = false;
            bool wasCacheHit = false;
            bool fadedRead = false;
            bool inferenceAttempted = false;
            long readTicks = 0;
            bool readerBusy = false;
            Exception inferenceError = null;
            PaddleOCREngine readEngine = null;
            var cts = new CancellationTokenSource(
                TimeSpan.FromSeconds(OcrInferenceTimeoutSeconds));
            try
            {
                await Task.Run(() =>
                {
                    cts.Token.ThrowIfCancellationRequested();
                    try
                    {
                        if (frameToProcess == null || frameToProcess.Empty())
                        {
                            return;
                        }

                        string bitStr = ImageProcessor.ComputeRobustHash(frameToProcess);
                        processedFrameHash = bitStr;

                        if (BitmapDict.TryGetValue(bitStr, out string cachedOcrText))
                        {
                            wasCacheHit = true;
                            detectedText = cachedOcrText;
                            detectedNpcName = NpcNameCache.TryGetValue(bitStr, out string cachedNpc) ? cachedNpc : "";
                        }
                        else
                        {
                            // Exact hash only. A fuzzy fallback here kept touching stale LRU entries and
                            // showed old lines on similar frames; the stability gate already makes frames identical.
                            inferenceAttempted = true;
                            readEngine = data.engine;
                            long readStart = Stopwatch.GetTimestamp();
                            long waitStart = readStart;
                            OCRResult ocrResult;
                            while (!readEngine.TryDetectTextFromMat(frameToProcess, out ocrResult, cts.Token))
                            {
                                // Another read (Ctrl+Q, a number on screen) holds the reader. The next capture tick
                                // brings a newer picture; Ctrl+1 has only this one, so it waits for its turn.
                                if (binaryBaseline != null ||
                                    Stopwatch.GetElapsedTime(waitStart).TotalSeconds > OcrInferenceTimeoutSeconds)
                                {
                                    readerBusy = true;
                                    return;
                                }
                                Thread.Sleep(20);
                                cts.CancelAfter(TimeSpan.FromSeconds(OcrInferenceTimeoutSeconds));
                                readStart = Stopwatch.GetTimestamp();
                            }
                            readTicks = Stopwatch.GetTimestamp() - readStart;

                            // Speaker-name vs dialogue split. Which signal separates
                            // them is per-game: Genshin and Star Rail print the name
                            // in an accent colour, Zenless prints it in the same white
                            // as the body and has to be split on layout geometry
                            // instead. Resolving per tick is free — the factory hands
                            // back shared stateless instances.
                            if (ocrResult.TextBlocks != null && ocrResult.TextBlocks.Count > 0)
                            {
                                var classifier = Services.OCR.Classification.TextBlockClassifierFactory
                                    .Create(Config.Get<string>("Game", "Genshin"));
                                var detectedResult = classifier.Classify(
                                    frameToProcess, ocrResult.TextBlocks);

                                detectedNpcName = detectedResult.NpcName;
                                detectedText = detectedResult.DialogueText;
                                detectedTextLayout = detectedResult;
                                if (data.Matcher?.LocalExactOnly == true &&
                                    (SettingsWindow.ReaderMustRestart(readEngine.ModelName, data.ActiveLocalPair?.Source) ||
                                     !LocalSourceText.CanRead(detectedResult.DialogueBlocks)))
                                {
                                    rejectedLocalDialogue = detectedResult.DialogueBlocks.Count > 0;
                                    detectedNpcName = detectedText = string.Empty;
                                    detectedTextLayout = null;
                                }

                                // A line read while the box fades is no line: its binary frame is already black, so
                                // committing it would hide the fade-out from the change gate (OcrReadEvidence).
                                if (binaryBaseline != null && detectedText.Length > 1 &&
                                    Services.Detection.GameRegionProfile.ForCurrentGame().RejectsFadedReads &&
                                    OcrReadEvidence.IsFaded(Cv2.CountNonZero(binaryBaseline),
                                        OcrReadEvidence.BodyArea(detectedResult.DialogueBlocks)))
                                {
                                    if (Logger.IsDebugEnabled) Logger.Log.Debug(Logger.Dialogue($"Faded read ignored: \"{detectedText}\""));
                                    fadedRead = true;
                                    detectedText = string.Empty;
                                    detectedNpcName = string.Empty;
                                    detectedTextLayout = null;
                                }

                                if (Logger.IsDebugEnabled)
                                {
                                    Logger.Log.Debug(Logger.Dialogue($"Text classification ({classifier.GetType().Name}): " +
                                        $"NPC=\"{detectedNpcName}\", " +
                                        $"Dialogue=\"{detectedText}\", DialogueBlocks={detectedResult.DialogueBlocks.Count}"));
                                }
                            }
                            else
                            {
                                detectedText = data.Matcher?.LocalExactOnly == true ? "" : ocrResult.Text ?? string.Empty;
                            }

                            if (debug)
                            {
                                try
                                {
                                    string fileName = DateTime.Now.ToString("yyyy-MM-dd_HH_mm_ss_ffffff") + ".png";
                                    Logger.Log.Debug(fileName);
                                    target.Save(Path.Combine(dataDir, fileName));
                                    if (Logger.IsDebugEnabled)
                                    {
                                        Logger.Log.Debug(Logger.Dialogue($"OCR Text: {detectedText}"));
                                    }
                                }
                                catch (Exception ex)
                                {
                                    Logger.Log.Error($"Failed to save debug image: {ex}");
                                }
                            }

                        }

                        if (Logger.IsDebugEnabled)
                        {
                            Logger.Log.Debug(Logger.Dialogue($"OCR Content: {detectedText}"));
                        }

                        // --- Answer Region OCR (validates/supplements graph predictions) ---
                        // Skip answer OCR when dialogue text is game UI (menus, stats, etc.)
                        if (FeatureAnswerTranslationEnabled && answerTarget != null &&
                            detectedText.Length > 1 && !GameUiTextFilter.IsLikelyGameUI(detectedText))
                        {
                            PaddleOCREngine answerEngine = data.engine;
                            try
                            {
                                using (var answerMat = answerTarget.ToMat())
                                {
                                    var answerOcr = answerEngine.DetectTextFromMat(answerMat, cts.Token);
                                    if (answerOcr?.TextBlocks != null && answerOcr.TextBlocks.Count > 0)
                                    {
                                        var answerLines = MergeAnswerBlocks(answerOcr.TextBlocks);
                                        if (answerLines.Length > 0)
                                        {
                                            var ocrTranslated = _answerService.TranslateAnswers(
                                                answerLines, data.contentDict, data.Matcher, data.ContextEngine);
                                            // Only override graph predictions if OCR produced
                                            // better results (more matches or fewer ~unmatched~)
                                            if (ocrTranslated.Length > 0)
                                            {
                                                detectedAnswers = ocrTranslated;
                                            }
                                            // else: keep existing predictions from graph
                                        }
                                        if (Logger.IsDebugEnabled)
                                        {
                                            Logger.Log.Debug($"Answer OCR: {answerLines.Length} merged lines, translated: {detectedAnswers?.Length ?? 0}");
                                        }
                                    }
                                    // else: OCR found nothing — keep graph predictions if any
                                }
                            }
                            catch (Exception ex)
                            {
                                if (!TryHandleReaderBlock(ex, answerEngine) && !TryRecoverFromOcrDeviceLoss(ex, answerEngine, "answer read"))
                                    Logger.Log.Error($"Answer OCR failed: {ex.Message}");
                                // Keep existing predictions on error
                            }
                        }
                        else if (detectedText.Length <= 1)
                        {
                            clearAnswers = true;
                        }
                    }
                    catch (Exception ex)
                    {
                        inferenceError = ex;
                    }
                }, cts.Token);

                // After OCR, update the window position, preview, and force immediate translation
                if (Dispatcher.HasShutdownStarted)
                {
                    return;
                }
                Dispatcher.Invoke(() =>
                {
                    try
                    {
                        lock (_ocrPipelineStateLock)
                        {
                            if (pipelineGeneration != Volatile.Read(ref _ocrPipelineGeneration))
                            {
                                Logger.Log.Debug("Discarding OCR result from a reset pipeline generation.");
                                return;
                            }

                            if (readerBusy)
                            {
                                // Nothing was read and nothing changes: the next tick asks again.
                                if (readEngine.BusyFor < ReaderBusyLimit) return;
                                inferenceError = new TimeoutException("Another read has not let go of the reader.");
                            }

                            bool readFailed = inferenceError != null;
                            if (readFailed)
                            {
                                // Past its own work (readTicks) the reader is not what failed.
                                if (AfterFailedRead(inferenceError, cts.IsCancellationRequested, readTicks == 0 ? readEngine : null))
                                    return;
                                detectedText = string.Empty;
                                detectedNpcName = string.Empty;
                                detectedTextLayout = null;
                            }
                            else if (inferenceAttempted)
                            {
                                _ocrRecoveryPolicy.RecordSuccess();
                                _readsFailing = false;
                                // Later, not under the lock: a listener may open a dialog.
                                if (_engineReady && data.Engine == SettingsWindow.EngineStatus.Failed)
                                    Dispatcher.BeginInvoke(new Action(() =>
                                    {
                                        if (_engineReady) data.SetEngineStatus(SettingsWindow.EngineStatus.Ready);
                                    }));
                                // The text read alone (not the cache, not the answer area): one number into a fixed array.
                                NotePcCheck(Services.Diagnostics.PcCheck.Default.RecordRead(
                                    Stopwatch.GetElapsedTime(0, readTicks).TotalMilliseconds, detectedText.Length > 1));
                            }

                            _rejectedLocalDialogue = rejectedLocalDialogue;
                            ocrText = detectedText;
                            if (!readFailed) _readAwaitingOutcome = true;
                            _detectedNpcName = detectedNpcName;
                            _lastDetectedText = detectedTextLayout;
                            // Ctrl+1 brings no picture to compare with and shows what it read.
                            if (binaryBaseline == null || detectedText.Length < 2) _typingWatch.Reset();
                            else _typingWatch.ReadFinished(binaryBaseline, _lastBinaryFrame, detectedTextLayout?.DialogueBlocks);

                            // Publish caches only after the generation guard. A
                            // superseded region/model task must never restore its
                            // state after ResetOcrPipelineState.
                            if (!wasCacheHit && detectedText.Length > 1 &&
                                !string.IsNullOrEmpty(processedFrameHash))
                            {
                                BitmapDict[processedFrameHash] = detectedText;
                                if (!string.IsNullOrEmpty(detectedNpcName))
                                    NpcNameCache[processedFrameHash] = detectedNpcName;
                            }

                            if (readFailed)
                            {
                                // Not an empty read: AfterFailedRead set when this picture is read again.
                            }
                            else if (detectedText.Length < 2)
                            {
                                Interlocked.Increment(ref failedCount);
                                int empties = Interlocked.Increment(ref _consecutiveEmptyOcrFrames);
                                _emptyOcrRetryAttempts++;
                                retryFrame = _emptyOcrRetryAttempts <= OcrTriggerGate.EmptyReadRetries;
                                commitBaseline = !retryFrame;
                                if (commitBaseline)
                                    _emptyOcrRetryAttempts = 0;
                                if (empties == EmptyOcrCacheClearThreshold)
                                {
                                    BitmapDict.Clear();
                                    NpcNameCache.Clear();
                                    Logger.Log.Debug(
                                        $"OCR caches cleared after {EmptyOcrCacheClearThreshold} empty frames.");
                                }
                            }
                            else
                            {
                                Interlocked.Exchange(ref _consecutiveEmptyOcrFrames, 0);
                                _emptyOcrRetryAttempts = 0;
                                commitBaseline = true;
                            }

                            if (detectedAnswers != null)
                            {
                                _translatedAnswers = detectedAnswers;
                                _lastAnswerOcrTime = DateTime.UtcNow;
                            }
                            else if (clearAnswers)
                            {
                                _translatedAnswers = null;
                                _predictedContent = null;
                            }

                            if (binaryBaseline != null && commitBaseline)
                            {
                                _lastOcrBinaryFrame?.Dispose();
                                _lastOcrBinaryFrame = binaryBaseline;
                                binaryBaseline = null;
                                _ocrGate.NotifyBaselineCommitted();
                                _nextOcrAttemptUtc = DateTime.MinValue;
                            }
                            else if (retryFrame)
                            {
                                // A fading line is read again at the next interval: the next line may be fading in.
                                _nextOcrAttemptUtc = fadedRead ? DateTime.MinValue : DateTime.UtcNow + OcrTriggerGate.EmptyReadPause;
                                Logger.Log.Debug("OCR returned no usable text; scheduling a same-frame retry.");
                            }
                        }

                        UpdateWindowPosition();

                        // Force immediate translation instead of waiting for next UI timer tick (saves 0-200ms)
                        UpdateText(null, null);
                        HideForcedLineLater();
                    }
                    catch (Exception ex)
                    {
                        Logger.Log.Error(ex);
                    }
                });
            }
            catch (OperationCanceledException ex)
            {
                // The work never started within the limit (no free pool thread): the PC is too busy, the reader is
                // not to blame.
                lock (_ocrPipelineStateLock)
                {
                    if (pipelineGeneration == Volatile.Read(ref _ocrPipelineGeneration))
                        AfterFailedRead(ex, cancelled: true, engine: null);
                }
            }
            catch (Exception ex)
            {
                if (!App.TryHandleFileBlock(ex)) Logger.Log.Error($"Unexpected OCR pipeline failure: {ex}");
            }
            finally
            {
                _isOcrRunning = false;
                frameToProcess?.Dispose();
                binaryBaseline?.Dispose();
                // The only place that returns the capture.
                ReleaseCapturedBitmap(target);
                // answerTarget is pool-rented (see CaptureRegionFromBackend) — Return instead
                // of Dispose so the answer bucket is reused next tick.
                ReleaseCapturedBitmap(answerTarget);
                cts.Dispose();
            }
        }

        /// <summary>
        /// Merge OCR text blocks into logical answer lines by spatial proximity.
        /// Blocks within the same speech bubble (small vertical gap) are joined.
        /// </summary>
        private string[] MergeAnswerBlocks(List<PaddleOCRSharp.TextBlock> blocks)
        {
            if (blocks == null || blocks.Count == 0)
                return Array.Empty<string>();

            // Compute center Y and height for each block
            var items = blocks
                .Where(b => !string.IsNullOrWhiteSpace(b.Text) && b.BoxPoints != null && b.BoxPoints.Length == 4)
                .Select(b =>
                {
                    float minY = Math.Min(Math.Min(b.BoxPoints[0].Y, b.BoxPoints[1].Y),
                                          Math.Min(b.BoxPoints[2].Y, b.BoxPoints[3].Y));
                    float maxY = Math.Max(Math.Max(b.BoxPoints[0].Y, b.BoxPoints[1].Y),
                                          Math.Max(b.BoxPoints[2].Y, b.BoxPoints[3].Y));
                    return new { Text = b.Text.Trim(), Top = minY, Bottom = maxY, Height = maxY - minY };
                })
                .Where(x => x.Text.Length > 0)
                .OrderBy(x => x.Top)
                .ToList();

            if (items.Count == 0)
                return Array.Empty<string>();

            // Average line height — used to determine merge threshold.
            // Only merge lines within the SAME speech bubble (very tight gap).
            // Genshin answer bubbles have ~1x line height gap between them,
            // while wrapped text within a bubble has ~0.2x gap.
            float avgHeight = items.Average(x => x.Height);
            float mergeThreshold = avgHeight * 0.35f;

            var merged = new List<string>();
            string current = items[0].Text;
            float currentBottom = items[0].Bottom;

            for (int i = 1; i < items.Count; i++)
            {
                float gap = items[i].Top - currentBottom;
                if (gap < mergeThreshold)
                {
                    // Same answer — merge with space
                    current += " " + items[i].Text;
                }
                else
                {
                    // New answer
                    merged.Add(current);
                    current = items[i].Text;
                }
                currentBottom = items[i].Bottom;
            }
            merged.Add(current);

            return merged.Where(l => l.Length > 1).ToArray();
        }

        /// <summary>
        /// Run answer-only OCR independently of dialogue OCR.
        /// Called when answer region content changes while dialogue is stable.
        /// </summary>
        private async void RunAnswerOnlyOcrAsync(Bitmap answerBitmap)
        {
            if (_isAnswerOcrRunning) return;
            _isAnswerOcrRunning = true;
            try
            {
                await Task.Run(() =>
                {
                    var answerEngine = data?.engine;
                    try
                    {
                        using (var answerMat = answerBitmap.ToMat())
                        {
                            var answerOcr = answerEngine.DetectTextFromMat(answerMat);
                            if (answerOcr?.TextBlocks != null && answerOcr.TextBlocks.Count > 0)
                            {
                                var answerLines = MergeAnswerBlocks(answerOcr.TextBlocks);
                                if (answerLines.Length > 0)
                                {
                                    var ocrTranslated = _answerService.TranslateAnswers(
                                        answerLines, data.contentDict, data.Matcher, data.ContextEngine);
                                    if (ocrTranslated.Length > 0)
                                        _translatedAnswers = ocrTranslated;
                                }
                                if (Logger.IsDebugEnabled)
                                {
                                    Logger.Log.Debug($"Answer-only OCR: {answerLines.Length} lines, translated: {_translatedAnswers?.Length ?? 0}");
                                }
                            }
                            // else: keep graph predictions if any
                        }
                    }
                    catch (Exception ex)
                    {
                        if (!TryHandleReaderBlock(ex, answerEngine)) Logger.Log.Error($"Answer-only OCR failed: {ex.Message}");
                    }
                });
            }
            finally
            {
                _isAnswerOcrRunning = false;
                _lastAnswerOcrTime = DateTime.UtcNow;
                // answerBitmap comes from the pool-rented capture path — Return to pool.
                ReleaseCapturedBitmap(answerBitmap);
            }
        }

        private Mat PreprocessToBinary(Mat src)
            => GI_Subtitles.Services.OCR.ImageProcessor.PreprocessToBinary(src);

        private void Window_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                return;
            }

            bool wasInDragFixMode = _inRuntimeOverlapDragMode;
            if (wasInDragFixMode && _overlapAlertOverlay?.IsShown == true)
            {
                // Once the click reached the real subtitle window, get the
                // full-screen diagnostic HWND out of the drag operation. If
                // the user drops inside the region it is recreated below.
                _overlapAlertOverlay.Hide();
            }

            DragPanel(e);

            // If the user just dragged the subtitle box out of the runtime
            // overlap state, re-evaluate it. If clear now, translation
            // resumes; if still inside the region, the red treatment + alert
            // return immediately.
            if (wasInDragFixMode)
            {
                CheckRuntimeOverlapAndApply();
            }
        }

        /// <summary>
        /// After the user hand-drags the subtitle box, compute a new
        /// <c>Pad</c> (vertical offset relative to the dialogue area) from
        /// the window's current Top so the next auto-layout tick doesn't
        /// snap it back. Horizontal offset is similarly preserved. This is
        /// deliberately called once after drop, never from LocationChanged.
        /// </summary>
        private void PersistManualPadAfterDrag()
        {
            try
            {
                if (notify?.Region == null || notify.Region.Length < 4) return;
                if (!int.TryParse(notify.Region[0], out _)) return;
                if (!int.TryParse(notify.Region[1], out int regionY)) return;
                if (!int.TryParse(notify.Region[2], out int regionW)) return;

                // Pad is stored in logical (DIP) units — the same space
                // this.Left / this.Top live in. Formula mirrors what
                // UpdateWindowPosition used to APPLY a pad: the final
                // Top = regionY/scale + Pad, so Pad = Top - regionY/scale.
                double scale = Scale > 0 ? Scale : 1.0;
                int regionH = notify.Region.Length > 3 && int.TryParse(notify.Region[3], out int h) ? h : 0;
                int newPadV = OverlayPlacement.PadFor(this.Top, this.ActualHeight > 0 ? this.ActualHeight : this.Height,
                    regionY / scale, regionH / scale, _referenceWindowHeight);

                // Horizontal pad: the panel is centred where UpdateWindowPosition centres it (the game's window in
                // automatic mode, the monitor otherwise) and moved by this offset. Measured from any other centre, the
                // next area change put the panel somewhere else than where it was dropped.
                int newPadH = Config.GetPadHorizontal(0);
                if (PanelScreen() is var (_, screenScale, centre))
                    newPadH = OverlayPlacement.HorizontalPadFor(this.Left, centre, regionW / screenScale + 200);

                Config.Set("Pad", new int[] { newPadV, newPadH });
                Logger.Log.Info($"Overlay drag: saved new Pad = [{newPadV},{newPadH}] (top={this.Top}, left={this.Left}).");
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"PersistManualPadAfterDrag: {ex.Message}");
            }
        }


        private void MainWindow_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            // Stop the OCR pump BEFORE disposing the engine so no new
            // DetectTextFromMat call kicks off during teardown. The engine's
            // gate serialises Dispose vs. in-flight Run, but halting fresh
            // ticks keeps shutdown snappy — we only wait on the current Run.
            try { OCRTimer?.Stop(); } catch { }
            try { UITimer?.Stop(); } catch { }
            EndReadingSession("app exit");
            CloseQuickTranslatePopup();
            try { ResetOcrPipelineState(clearImageCaches: true); } catch { }
            try { _captureBackend?.Dispose(); } catch { }
            _captureBackend = null;

            notifyIcon.Dispose();
            notifyIcon = null;
            StopHotkeyScope();
            data.UnregisterAllHotkeys();
            data.RealClose();

            // Drain pooled native buffers before the process exits so Mat finalizers
            // don't race with OpenCvSharp's native unloader on shutdown.
            try { BitmapPool.Default.Dispose(); } catch (Exception ex) { Logger.Log.Warn($"BitmapPool dispose failed: {ex.Message}"); }
            try { MatPool.Default.Dispose(); } catch (Exception ex) { Logger.Log.Warn($"MatPool dispose failed: {ex.Message}"); }
        }

        public void SwitchIcon(string iconName)
        {
            // Running/stopped from the start paths; the Start page refines it (amber while busy).
            notify?.SetTrayState(iconName != null && iconName.Contains("running", StringComparison.OrdinalIgnoreCase)
                ? Core.UI.TrayState.Translating : Core.UI.TrayState.Idle);
        }

        private const int WM_HOTKEY = 0x0312;

        // Handle window messages
        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_MOUSEACTIVATE)
            {
                handled = true;
                return new IntPtr(MA_NOACTIVATE);
            }
            if (msg == WM_HOTKEY)
            {
                if (IsStaleScopedHotkey(wParam.ToInt32()))
                {
                    handled = true;
                    return IntPtr.Zero;
                }
                NoteHintKey(wParam.ToInt32());
                if (wParam.ToInt32() == HOTKEY_ID_1)
                {
                    bool wasRunning = OCRTimer.IsEnabled;
                    if (OCRTimer.IsEnabled)
                    {
                        OCRTimer.Stop();
                        UITimer.Stop();
                        EndReadingSession("subtitles stopped");
                        ResetOcrPipelineState(clearImageCaches: true);
                        ResetActiveOcrWindow();
                        HideSubtitleNow();
                        _overlapOverrideAccepted = false;
                        SwitchIcon("kaption.ico");
                    }
                    else if (PassStartGates(PressAgain(HOTKEY_ID_1)))
                    {
                        ResetOcrPipelineState(clearImageCaches: true);
                        UpdateWindowPosition();
                        ShowReadyPlaceholderIfEmpty();
                        ResetActiveOcrWindow();
                        StartOcrTimers();
                        SwitchIcon("kaption-running.ico");
                    }
                    NotifyUserToggled(wasRunning);
                    data.UpdateDashboardStatus();
                    // A stop by accident looks like a broken app: the card says what the key did.
                    if (wasRunning && !OCRTimer.IsEnabled) RequestHint(HintRequest.TranslationStopped);
                    handled = true;
                }
                else if (wParam.ToInt32() == HOTKEY_ID_2)
                {
                    if (!ChooseRegion)
                    {
                        ChooseRegion = true;
                        bool saved = notify.ChooseRegion();
                        ChooseRegion = false;
                        if (saved)
                        {
                            data.UpdateDashboardRegionInfo();
                            OnCaptureRegionUserChange(dialogOwner: data?.IsVisible == true ? (System.Windows.Window)data : this);
                        }
                    }
                }
                else if (wParam.ToInt32() == HOTKEY_ID_3)
                {
                    ToggleSubtitles();
                    data.UpdateDashboardStatus();
                    OnHintSubtitlesToggledByKey(ShowText);
                }
                else if (wParam.ToInt32() == HOTKEY_ID_4)
                {
                    // Ctrl+Shift+D was historically two features in one — it
                    // showed the region overlay AND toggled click-through as
                    // a side effect. Users who just wanted to peek at the
                    // region ended up with a subtitle box they couldn't
                    // drag anymore and no way to know why. Split so this
                    // hotkey only does the diagnostic (show region); the
                    // subtitle box stays draggable by default.
                    notify.ShowRegionOverlay();
                    // The same ten-second look also shows the sheet of shortcuts. Nothing is switched.
                    RequestHint(HintRequest.Sheet);
                    handled = true;
                }
                else if (wParam.ToInt32() == HOTKEY_ID_5)
                {
                    // Force-OCR-now (backtick). Same license gate as the
                    // OCR-start paths — no OCR without a live session.
                    if (TryGateOcrStart(PressAgain(HOTKEY_ID_5)))
                        ForceOcrTranslate();
                    handled = true;
                }
                else if (wParam.ToInt32() == HOTKEY_ID_6)
                {
                    // Quick-translate popup (Ctrl+Q). One-shot OCR → same gate.
                    // Discard the Task: the handler owns its own single-flight
                    // guard and exceptions are logged inside.
                    if (TryGateSession(PressAgain(HOTKEY_ID_6)))
                        _ = QuickTranslateRegion();
                    handled = true;
                }
                else if (wParam.ToInt32() == HOTKEY_ID_7)
                {
                    // Repeat the last quick-translate area (Ctrl+Shift+Q).
                    if (TryGateSession(PressAgain(HOTKEY_ID_7)))
                        _ = QuickTranslateRegion(repeat: true);
                    handled = true;
                }
                else if (wParam.ToInt32() == HOTKEY_ID_8)
                {
                    // Fix the last subtitle (Ctrl+Shift+E): no OCR, so no start gates.
                    OpenSuggestFix(fromHotkey: true);
                    handled = true;
                }
                else if (wParam.ToInt32() == Core.Input.HotkeySettingsManager.PlayerChatHotkeyId)
                {
                    ShowPlayerChat(fromHotkey: true);
                    handled = true;
                }
            }
            return IntPtr.Zero;
        }



        // Voice-playback feature (PlayAudio/PlayAudioFromUrl/StopAudio) was removed —
        // it downloaded audio from mp3.2langs.com (a Chinese-project CDN) and used NAudio
        // for output. The feature is not applicable to the EN→PL translation use case.

        public static double GetScaleForScreen(Screen screen)
        {
            // Get the center point of the screen's working area
            System.Drawing.Point screenCenter = new System.Drawing.Point(
                screen.Bounds.Left + screen.Bounds.Width / 2,
                screen.Bounds.Top + screen.Bounds.Height / 2
            );

            // Get the screen handle
            IntPtr monitorHandle = NativeMethods.MonitorFromPoint(screenCenter, 2); // MONITOR_DEFAULTTONEAREST

            // Get DPI value
            uint dpiX, dpiY;
            NativeMethods.GetDpiForMonitor(monitorHandle, NativeMethods.MonitorDpiType.EffectiveDpi, out dpiX, out dpiY);

            // Calculate scale factor (base DPI is 96)
            return dpiX / 96.0;
        }


        // ───────────────────────────────────────────────────────────────────
        //  Auto-updater (SHA-256 verified, non-blocking)
        //  Replaces the legacy Config("Update") JSON manifest flow. All the
        //  heavy lifting lives in Services/Update/UpdateService.cs — this is
        //  just the UI hookup.
        // ───────────────────────────────────────────────────────────────────

        /// <summary>
        /// Kick off a background paid-dictionary sync ~10s after MainWindow is
        /// loaded. Non-blocking, single-shot. Pulls anything new from the
        /// backend and re-encrypts machine-bound for the local cache.
        /// Cancelled on window close.
        /// </summary>
        private void StartBackgroundDictionarySync()
        {
            _dictionarySyncCts?.Cancel();
            if (LocalSubtitlePair.Selected(Game, InputLanguage) != null) return;
            _dictionarySyncCts = new CancellationTokenSource();
            var ct = _dictionarySyncCts.Token;

            _ = Task.Run(async () =>
            {
                try
                {
                    // App.OnStartup already kicks off the primary sync the moment
                    // activation completes — running in parallel with MainWindow
                    // construction + the OCR engine load. If that task is still
                    // in flight we wait on it here instead of starting a duplicate
                    // (which would race on the manifest file and waste bandwidth).
                    // When it's already done we proceed directly to the post-sync
                    // inventory/upstream checks below.
                    var primary = App.InitialSyncTask;
                    if (primary != null)
                    {
                        try { await primary.ConfigureAwait(false); }
                        catch { /* App.KickOffInitialDictionarySync already logged */ }
                    }
                    else
                    {
                        // Fallback path: no primary sync ran (LicenseService was
                        // missing at App.OnStartup, or the session became valid
                        // mid-session after a re-login). 1s settle is enough to
                        // let MainWindow finish laying out before we hit the
                        // network — the old 10s delay was overkill now that the
                        // primary sync doesn't race with this one.
                        await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);

                        var license = App.LicenseService;
                        if (license == null)
                        {
                            Logger.Log.Info("DictionarySync: skipped — no LicenseService yet.");
                            return;
                        }

                        var sync = new GI_Subtitles.Services.Translation.DictionarySyncService(
                            new GI_Subtitles.Services.Network.KaptionApiClient(),
                            license,
                            GI_Subtitles.Services.Security.FileProtectionFactory.Create());

                        // Community fixes alongside the pack; never throws.
                        _ = GI_Subtitles.Services.Community.CommunitySync.SyncAsync(
                            license.CurrentActivation?.DeviceSessionJwt, Game, OutputLanguage, ct);
                        var result = await sync.SyncAsync(Game, OutputLanguage, ct).ConfigureAwait(false);
                        Logger.Log.Info(
                            $"DictionarySync (fallback): done — downloaded={result.Downloaded} " +
                            $"upToDate={result.UpToDate} skipped={result.Skipped} failed={result.Failed}");
                        foreach (var msg in result.Messages)
                            Logger.Log.Info($"DictionarySync: {msg}");
                    }

                    // After sync settles, check whether the configured target
                    // language actually has anything the OCR pipeline can
                    // translate with. Worth one extra inventory scan: catches
                    // the case where a fresh install has no local cache AND
                    // the backend doesn't have a pack for this tier yet.
                    // Language-agnostic — when we add Korean/Arabic/etc. this
                    // same path fires for them.
                    await CheckTargetLanguageAvailabilityAsync(ct).ConfigureAwait(false);

                    // Finally: check upstream game-data (DimbreathBot for
                    // Genshin, Dimbreath's GitLab for HSR) for a newer
                    // TextMap<Input>/<Output>.json. Conditional-GET-driven
                    // so a repeat launch is cheap. When something actually
                    // updates, prompt the user to restart — the matcher
                    // caches were blown away inside the service and the
                    // rebuild on next launch picks up the fresh plaintext.
                    await CheckUpstreamGameDataAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Window closing — benign.
                }
                catch (Exception ex)
                {
                    // Top-level safety net. The service catches network errors
                    // internally; only logic errors reach here.
                    Logger.Log.Warn($"DictionarySync: unexpected failure: {ex.Message}");
                }
            });
        }

        /// <summary>
        /// Surface a modal warning when the user's configured target language
        /// has no pack available — not locally, not from the backend for their
        /// tier. Designed to be language-agnostic so future non-English target
        /// languages (Korean, Arabic, etc.) reuse this same gate without code
        /// changes — the message pulls the display name from the inventory
        /// service's language table.
        ///
        /// Fires exactly once per process lifetime (sentinel flag on
        /// <see cref="_missingPackWarned"/>), after the DictionarySync
        /// background task has had a chance to pull anything new. Silent when
        /// the pack is already present, when a tier-accessible remote pack
        /// exists (sync will grab it), or when DictionarySync hasn't run yet.
        /// </summary>
        private async Task CheckTargetLanguageAvailabilityAsync(CancellationToken ct)
        {
            if (_missingPackWarned || LocalSubtitlePair.Selected(Game, InputLanguage) != null) return;

            try
            {
                var inventory = new GI_Subtitles.Services.Translation.DictionaryInventoryService(
                    new GI_Subtitles.Services.Network.KaptionApiClient(),
                    App.LicenseService);
                var scan = await inventory.ScanAsync(ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) return;

                bool isSignedIn = App.LicenseService?.CurrentActivation != null;

                // On the UI thread: the message's text comes from the string dictionaries, and the ModernDialog opens on
                // the dispatcher and centres over MainWindow (falls back to top-of-screen when no owner is known).
                await Dispatcher.InvokeAsync(() =>
                {
                    // Two checks can pass the entry guard while the dispatcher is busy; the flag is read and set here,
                    // on the UI thread, so only the first shows the dialog.
                    if (_missingPackWarned || LocalSubtitlePair.Selected(Game, InputLanguage) != null) return;
                    string message = GI_Subtitles.Services.Translation.DictionaryInventoryService.ExplainMissingPack(
                        scan, Game, OutputLanguage, isSignedIn, scan.RemoteQueryOk);
                    if (string.IsNullOrEmpty(message)) return; // pack present or on the way
                    _missingPackWarned = true;

                    // Fully-qualify Application — MainWindow's using block
                    // pulls in System.Windows.Forms, so a bare `Application`
                    // reference is ambiguous in this file.
                    var wpfApp = System.Windows.Application.Current;
                    GI_Subtitles.Views.ModernDialog.Warn(
                        owner: wpfApp?.MainWindow == this ? this : null,
                        title: LocalizedString("Dialog_PackMissing_Title", "Translation pack missing"),
                        body: message,
                        details: LocalizedString("Dialog_PackMissing_Details", "You can change the target language under Game and subtitles."));
                });
            }
            catch (OperationCanceledException) { /* window closing */ }
            catch (Exception ex)
            {
                Logger.Log.Warn($"CheckTargetLanguageAvailability failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Sentinel — we only want to nag the user once per process. If they
        /// ignore the dialog and nothing changes, repeating it on every sync
        /// pass would be a hostile UX. Reset would happen on an explicit
        /// "retry" button if we ever wire one up.
        /// </summary>
        private bool _missingPackWarned;

        /// <summary>
        /// Session-scoped bypass for the "game isn't running" gate. Set to
        /// true after the user explicitly clicks "Continue anyway" on the
        /// Dialog_GameNotFound confirm (e.g. when playing via GeForce Now or
        /// another cloud-gaming service where the game process is not local).
        /// Resets on app restart — never persisted — so a one-time dev test
        /// or a session on a friend's PC doesn't permanently disarm the gate.
        /// </summary>
        private bool _gameGateBypassedThisSession;
        private readonly HashSet<uint> _knownGameProcessIds = new HashSet<uint>();

        /// <summary>
        /// Session-scoped bypass for the overlay-overlap gate. True after the
        /// user explicitly accepted "Continue anyway" on the
        /// Dialog_OverlayInRegion confirm. Cleared automatically whenever the
        /// user edits the capture region OR the overlay size/position — those
        /// edits can make the situation either better or worse, so we
        /// revalidate fresh.
        /// </summary>
        private bool _overlapOverrideAccepted;

        /// <summary>
        /// Persistent red alert shown while the runtime overlap guard is
        /// active. Built lazily on first overlap and reused across flip-
        /// flops (show/hide — the window itself stays allocated until app
        /// shutdown).
        /// </summary>
        private OverlapAlertOverlay _overlapAlertOverlay;

        /// <summary>
        /// True while the runtime guard has the subtitle box in "drag me
        /// out of the way" mode: overlay stays visible but is wrapped in
        /// a red border and translation updates are paused so the user
        /// can grab it and move it to a safe position. Cleared when
        /// overlap resolves (either by the user dragging the box or by
        /// them redrawing the capture region).
        /// </summary>
        private bool _inRuntimeOverlapDragMode;

        /// <summary>
        /// Saved background brush of <c>SubtitleBackground</c> from before
        /// the runtime guard swapped it to the red "drag me" treatment.
        /// Null when the overlay is in its normal state.
        /// </summary>
        private System.Windows.Media.Brush _subtitleBgBeforeOverlap;

        /// <summary>
        /// Saved SubtitleText content from before the drag-fix overlay
        /// replaced it with the drag hint. Restored on exit. Null when
        /// the overlay is in its normal state.
        /// </summary>
        private string _subtitleTextBeforeOverlap;
        private string _headerTextBeforeOverlap;
        private System.Windows.Visibility _headerVisibilityBeforeOverlap;
        private System.Windows.Visibility _subtitleTextVisibilityBeforeOverlap;
        private System.Windows.Visibility _subtitleBgVisibilityBeforeOverlap;
        /// <summary>The panel's opacity before the drag hint forced it opaque (0 between lines), restored on exit.</summary>
        private double _subtitleBgOpacityBeforeOverlap = 1;
        private double _opacityBeforeOverlap = 1.0;
        private double _subtitleMinWidthBeforeOverlap;
        private double _subtitleMinHeightBeforeOverlap;

        /// <summary>
        /// Ask upstream (public game-data mirrors) whether the TextMap
        /// JSON files on disk are stale. If any were refreshed, the
        /// service already deleted the stale matcher caches; we just
        /// prompt the user to restart so VoiceContentHelper rebuilds
        /// cleanly from the new plaintext.
        ///
        /// Runs once per process (see <see cref="_gameDataUpdateChecked"/>),
        /// non-blocking, never throws. Throttled internally so repeat
        /// launches don't hit GitHub/GitLab more than once every 6 hours.
        /// </summary>
        private async Task CheckUpstreamGameDataAsync(CancellationToken ct)
        {
            if (_gameDataUpdateChecked || LocalSubtitlePair.Selected(Game, InputLanguage) != null) return;
            _gameDataUpdateChecked = true;

            try
            {
                var updater = new GI_Subtitles.Services.Translation.GameDataUpdateService();
                var result = await updater.CheckAndUpdateAsync(Game, InputLanguage, OutputLanguage, ct)
                                          .ConfigureAwait(false);

                if (!result.AnyUpdated) return;

                // One refreshed file is enough to make the merged matcher cache stale (the service already deleted it).
                // The new files load in this process while the subtitles keep running: no restart, no dialog.
                var updated = result.Languages.Where(l => l.Outcome == GI_Subtitles.Services.Translation.GameDataUpdateOutcome.Updated)
                    .Select(l => (l.Game, l.Language)).ToList();
                if (data != null)
                    await data.ReloadTranslationAsync(SettingsWindow.ScopeFor(updated), "the public TextMap was refreshed");
            }
            catch (OperationCanceledException) { /* shutting down */ }
            catch (Exception ex)
            {
                Logger.Log.Warn($"CheckUpstreamGameDataAsync failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Sentinel — the upstream-check is idempotent inside
        /// <see cref="GI_Subtitles.Services.Translation.GameDataUpdateService"/>
        /// (throttle + conditional GET), but we also gate it per-process to
        /// avoid showing the restart dialog twice if somebody wires it to
        /// another trigger later.
        /// </summary>
        private bool _gameDataUpdateChecked;

        /// <summary>
        /// How often the background update check fires after the initial
        /// startup probe. 6h strikes the balance: fast enough that a user who
        /// keeps the app running all day catches a release published during
        /// their session, slow enough that we aren't hammering the feed.
        /// </summary>
        private const double UpdateCheckIntervalHours = 6.0;

        /// <summary>
        /// Kick off an initial update check 5 s after MainWindow loads, then
        /// re-check every <see cref="UpdateCheckIntervalHours"/>. Each run is
        /// protected by <see cref="_updateCheckBusy"/> so a long-running probe
        /// can't overlap with the next tick. Cancelled on window close.
        /// </summary>
        private void StartBackgroundUpdateCheck()
        {
            _updateCheckCts?.Cancel();
            _updateCheckCts = new CancellationTokenSource();
            var ct = _updateCheckCts.Token;

            _ = Task.Run(async () =>
            {
                try
                {
                    // 5 s settle so we don't compete with engine loading,
                    // dictionary downloads, and first-paint work.
                    await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                    await RunSingleUpdateProbeAsync(ct).ConfigureAwait(false);

                    // Then re-probe every N hours until cancellation.
                    var interval = TimeSpan.FromHours(UpdateCheckIntervalHours);
                    while (!ct.IsCancellationRequested)
                    {
                        await Task.Delay(interval, ct).ConfigureAwait(false);
                        await RunSingleUpdateProbeAsync(ct).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    // Window is closing — benign.
                }
                catch (Exception ex)
                {
                    // CheckAsync already swallows network errors; anything that
                    // reaches here is genuinely unexpected. Log, don't surface.
                    Logger.Log.Warn($"Background update check failed: {ex.Message}");
                }
            });
        }

        /// <summary>
        /// Single update probe — shared by the startup check and the periodic
        /// re-check. Guarded by a volatile busy flag so a slow network call
        /// on one tick can't stack against the next.
        /// </summary>
        private volatile bool _updateCheckBusy;
        private async Task RunSingleUpdateProbeAsync(CancellationToken ct)
        {
            if (_updateCheckBusy) return;
            _updateCheckBusy = true;
            try
            {
                var result = await _updateService.CheckAsync(ct).ConfigureAwait(false);
                if (result == null || result.Status == GI_Subtitles.Services.Update.UpdateStatus.NoUpdate)
                    return;

                if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                {
                    // BeginInvoke (not Invoke): HandleUpdateCheckResult only
                    // mutates local state and pops UI — nothing the caller
                    // needs to wait on. Invoke blocks this Task on the UI
                    // dispatcher which is fine 99% of the time but becomes
                    // a cross-thread freeze when UI is saturated (OCR tick,
                    // file dialog, etc.). Fire-and-forget is safer.
                    try { _ = Dispatcher.BeginInvoke(new Action(() => HandleUpdateCheckResult(result))); }
                    catch (System.ComponentModel.Win32Exception) { /* window gone */ }
                    catch (TaskCanceledException) { /* dispatcher shutting down */ }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Update probe failed: {ex.Message}");
            }
            finally
            {
                _updateCheckBusy = false;
            }
        }

        private void HandleUpdateCheckResult(GI_Subtitles.Services.Update.UpdateCheckResult result)
        {
            _pendingUpdate = result;

            // Optional update. Honour the 24h skip contract. (Forced-update /
            // min-supported-version path was dropped in the Velopack migration —
            // Velopack's own update flow replaced it.)
            if (!_updateService.ShouldNag(result))
            {
                Logger.Log.Info($"Update {result.Info.Version} is available but user skipped within 24h.");
                return;
            }

            // Same version as the last one we showed a banner for? Don't
            // re-notify (the banner is still visible inside the Settings
            // window). Otherwise we'd stack balloons every check interval.
            if (string.Equals(_lastNotifiedUpdateVersion, result.Info?.Version, StringComparison.Ordinal))
            {
                Logger.Log.Info($"Update {result.Info.Version} already surfaced — skipping re-notify.");
                return;
            }
            _lastNotifiedUpdateVersion = result.Info?.Version;

            // Primary surface: system-tray balloon (visible even when the
            // Settings window is closed — the user can't miss it). Click opens
            // Settings so they can see the banner + install buttons.
            string title = TryFindResource("Update_Balloon_Title") as string ?? "Kaption update available";
            string bodyFormat = TryFindResource("Update_Balloon_Body_Format") as string
                                ?? "Version {0} is ready to install. Click to open Settings.";
            string body = string.Format(bodyFormat, result.Info?.Version ?? "?");
            notify?.ShowBalloonTip(title, body, onClick: () =>
            {
                try
                {
                    if (data != null)
                    {
                        if (!data.IsVisible) data.Show();
                        data.Activate();
                    }
                }
                catch (Exception ex) { Logger.Log.Warn($"Balloon → Settings open failed: {ex.Message}"); }
            });

            // Secondary surface (persistent): the in-Settings banner. Stays
            // available so a user who missed the balloon still finds the
            // update + install buttons when they open Settings.
            if (data != null)
            {
                data.ShowUpdateBanner(
                    result.Info.Version,
                    result.Info.ReleaseNotesUrl,
                    // BeginUpdateInstall is async Task — discarded intentionally
                    // because the Install button is fire-and-forget from the UI's
                    // perspective. The method itself shuts the app down on success.
                    onInstall: () => { _ = BeginUpdateInstall(result); },
                    onWhatsNew: () => ShowReleaseNotesAsync(result),
                    onRemindLater: () =>
                    {
                        _updateService.RememberSkipped(result);
                        data.HideUpdateBanner();
                    });
            }
        }

        /// <summary>
        /// Last version we already surfaced a balloon for — prevents the
        /// periodic timer from re-firing the same notification every
        /// <see cref="UpdateCheckIntervalHours"/>. Reset (to null) on user
        /// "Remind me later" if the app keeps running long enough to hit
        /// the 24h skip expiry.
        /// </summary>
        private string _lastNotifiedUpdateVersion;

        /// <summary>
        /// Fetches release notes from <c>release_notes_url</c> and shows them in a
        /// simple modal. Falls back to a short stub on any failure so the user
        /// never sees a hung "Loading…" dialog.
        /// </summary>
        private async Task ShowReleaseNotesAsync(GI_Subtitles.Services.Update.UpdateCheckResult result)
        {
            string notes;
            if (string.IsNullOrWhiteSpace(result.Info.ReleaseNotesUrl))
            {
                notes = $"Version {result.Info.Version} is available.";
            }
            else
            {
                try
                {
                    using (var req = new HttpRequestMessage(HttpMethod.Get, result.Info.ReleaseNotesUrl))
                    using (var resp = await _sharedHttpClient.SendAsync(req).ConfigureAwait(true))
                    {
                        if (resp.IsSuccessStatusCode)
                        {
                            notes = await resp.Content.ReadAsStringAsync().ConfigureAwait(true);
                            if (string.IsNullOrWhiteSpace(notes))
                                notes = $"Version {result.Info.Version} is available.";
                        }
                        else
                        {
                            Logger.Log.Warn($"Release-notes fetch HTTP {(int)resp.StatusCode}.");
                            notes = $"Version {result.Info.Version} is available.\n\n(Release notes could not be loaded.)";
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Log.Warn($"Release-notes fetch failed: {ex.Message}");
                    notes = $"Version {result.Info.Version} is available.\n\n(Release notes could not be loaded.)";
                }
            }

            // Branded modal — the `details` argument puts the long release-notes
            // text in the subdued sub-paragraph slot so the top line stays
            // scannable. Full text scrolls inside the dialog's body area.
            GI_Subtitles.Views.ModernDialog.Info(
                owner: this,
                title: string.Format(
                    LocalizedString("Update_WhatsNew_Title_Format", "Kaption {0} — What's new"),
                    result.Info.Version),
                body: notes);
        }

        /// <summary>
        /// Download → apply → restart. UI-driven: shows a progress dialog while
        /// Velopack streams the delta (or full, on fallback), then calls
        /// ApplyUpdatesAndRestart which exits the app and relaunches it on the
        /// new version. We don't have to shut down ourselves — Velopack's
        /// updater waits for our process to die before it swaps files.
        /// </summary>
        private async Task BeginUpdateInstall(GI_Subtitles.Services.Update.UpdateCheckResult result)
        {
            if (result?.Info == null || result.VelopackInfo == null) return;

            var progressDialog = new System.Windows.Window
            {
                Title = string.Format(
                    LocalizedString("Update_Downloading_Title_Format", "Kaption — Downloading {0}"),
                    result.Info.Version),
                Width = 420, Height = 140,
                WindowStartupLocation = System.Windows.WindowStartupLocation.CenterScreen,
                ResizeMode = System.Windows.ResizeMode.NoResize,
                Owner = System.Windows.Application.Current.MainWindow,
                Topmost = true,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1E, 0x22, 0x2E)),
            };
            var panel = new System.Windows.Controls.StackPanel { Margin = new System.Windows.Thickness(16) };
            var label = new System.Windows.Controls.TextBlock
            {
                Text = LocalizedString("Update_Downloading", "Downloading update…"),
                Foreground = System.Windows.Media.Brushes.White,
                FontSize = 13,
                Margin = new System.Windows.Thickness(0, 0, 0, 10),
            };
            var bar = new System.Windows.Controls.ProgressBar
            {
                Minimum = 0, Maximum = 100, Height = 18, Value = 0,
            };
            panel.Children.Add(label);
            panel.Children.Add(bar);
            progressDialog.Content = panel;
            progressDialog.Show();

            var progress = new Progress<double>(p =>
            {
                bar.Value = p * 100;
                if (p >= 1.0) label.Text = LocalizedString("Update_Applying", "Applying…");
            });

            try
            {
                bool downloaded = await _updateService
                    .DownloadAsync(result, progress, CancellationToken.None)
                    .ConfigureAwait(true);

                if (!downloaded)
                {
                    progressDialog.Close();
                    GI_Subtitles.Views.ModernDialog.Error(
                        owner: this,
                        title: LocalizedString("Update_Failed_Title", "Update failed"),
                        body: LocalizedString("Dialog_UpdateDownloadFailed_Body", "The update couldn't be downloaded. Please check your internet connection and try again later."));
                    return;
                }

                bool restartQueued = _updateService.VerifyAndInstall(result);
                progressDialog.Close();

                if (!restartQueued)
                {
                    GI_Subtitles.Views.ModernDialog.Error(
                        owner: this,
                        title: LocalizedString("Update_Failed_Title", "Update failed"),
                        body: LocalizedString("Dialog_UpdateRestartFailed_Body", "The update downloaded successfully but the restart couldn't be queued. Please try again later."));
                    return;
                }

                // Velopack has spawned the updater and is waiting for us to
                // exit. Shut down cleanly so file-swap can proceed without
                // "file in use" errors — Velopack will re-launch Kaption once
                // the swap completes.
                Logger.Log.Info("Update apply+restart queued, shutting down.");
                System.Windows.Application.Current.Shutdown(0);
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"Update install failed: {ex}");
                try { progressDialog.Close(); } catch { /* already closed */ }

                GI_Subtitles.Views.ModernDialog.Error(
                    owner: this,
                    title: LocalizedString("Update_Failed_Title", "Update failed"),
                    body: LocalizedString("Dialog_UpdateInstallFailed_Body", "We couldn't finish updating Kaption. Try again later; if the problem persists, please reinstall."),
                    technicalDetails: ex.ToString());
            }
        }
        /// <summary>
        /// Attempts to make a window invisible to screen capture APIs (Windows 10 2004+).
        /// Returns true if the API call succeeded.
        /// </summary>
        internal static bool TryExcludeFromCapture(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero) return false;
            try
            {
                return SetWindowDisplayAffinity(hWnd, WDA_EXCLUDEFROMCAPTURE);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Undoes <see cref="TryExcludeFromCapture"/>: the window is in screen capture again.</summary>
        internal static bool TryShowInCapture(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero) return false;
            try
            {
                return SetWindowDisplayAffinity(hWnd, WDA_NONE);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Applies "Show subtitles in recordings and streams" to the subtitle overlay at once: on, the overlay stops
        /// asking Windows to hide it; off, it asks again. Only this window follows the setting; the region picker, the
        /// Ctrl+Q popup, the farm card, the fix window and the overlap alert always ask to stay hidden.
        /// </summary>
        internal void ApplyCaptureVisibility()
        {
            ApplyWindowsHiding();
            ApplyDuplicationExclusion();
        }

        /// <summary>The part of <see cref="ApplyCaptureVisibility"/> that asks Windows to hide the overlay from screen capture, or to show it.</summary>
        private void ApplyWindowsHiding()
        {
            bool show = CaptureVisibility.ShowInRecordings;
            var answer = WindowsHideAnswer.NotAsked;
            if (_mainWindowHandle != IntPtr.Zero)
            {
                if (CaptureVisibility.AsksWindowsToHide(show))
                    answer = TryExcludeFromCapture(_mainWindowHandle) ? WindowsHideAnswer.Hidden : WindowsHideAnswer.Refused;
                else
                    answer = CaptureVisibility.AfterAskingToShow(TryShowInCapture(_mainWindowHandle), _windowsHideAnswer);
            }
            // Windows hides the window from the next composed frame on; the frames already on their way still show it.
            if (answer == WindowsHideAnswer.Hidden && _windowsHideAnswer != WindowsHideAnswer.Hidden)
                _maskWhileHidingSettlesUntil = Environment.TickCount64 + CaptureVisibility.HideSettleMs;
            _showInRecordings = show;
            _windowsHideAnswer = answer;
            Logger.Log.Info($"Subtitles in recordings: {CaptureVisibility.Status(show, answer)} (setting {(show ? "on" : "off")}, Windows: {answer}).");
        }

        /// <summary>
        /// Whether a frame the app reads can show its own overlay, and so has to be masked. Only one case is safe to
        /// leave alone: Windows hides the overlay and the frame came from DXGI. A GDI read does not promise that, and
        /// recordings that show the overlay never do.
        /// </summary>
        private bool OverlayCanBeInFrame =>
            // Subtitles over the text: only the read check lets the panel out of the mask (OverlayScreenAreas), never
            // Windows' answer alone.
            _readProof.Wanted
            || CaptureVisibility.MasksOverlay(_showInRecordings, _windowsHideAnswer, _captureBackend is DxgiScreenCapture)
            || Environment.TickCount64 < _maskWhileHidingSettlesUntil;

        private bool ChatCanBeInFrame(bool throughCaptureBackend) =>
            _chatPanel?.HasVisibleHost == true &&
            (_playerChat?.CanBeInFrame(throughCaptureBackend && _captureBackend is DxgiScreenCapture) ?? true);

        private void AddChatAreas(List<System.Drawing.Rectangle> areas, bool throughCaptureBackend)
        {
            if (_chatPanel is not { } panel) return;
            if (ChatCanBeInFrame(throughCaptureBackend) && panel.HostBounds is { Width: > 0, Height: > 0 } chat)
            {
                // Classification uses UI-thread state. Other readers can reuse a known foreground
                // game only while it still has focus. Otherwise keep masking the entire host.
                var game = _foregroundGameForChat;
                var client = System.Drawing.Rectangle.Empty;
                if (game != IntPtr.Zero && game == GetForegroundWindow() && panel.BehindGame(game))
                    GI_Subtitles.Services.Detection.GameWindowDetector.TryGetClientArea(game, out client);
                PlayerChatView.AddReadMask(areas, chat, client, panel.IsFloating);
            }
            if (panel.PrivatePopupBounds is { Width: > 0, Height: > 0 } tip) areas.Add(tip);
        }

        // Each window has its own capture exclusion result.
        private bool ChatNeedsMask => ChatCanBeInFrame(true) || _chatPanel?.HasPrivatePopup == true;
        private bool OwnWindowsCanBeInFrame => OverlayCanBeInFrame || HintWindowsCanBeInFrame() || ChatNeedsMask;

        /// <summary>
        /// What a read through the capture backend blacks out (the tick's reads and the screen watch, which copies
        /// from the tick's frame). A window Windows keeps out of the frame is left out, so the subtitle panel is not
        /// blacked out on the hint card's account, nor the other way round; and the subtitle panel alone is left out
        /// while the read check's proof holds for that reader.
        /// </summary>
        private IReadOnlyList<System.Drawing.Rectangle> OwnAreasInFrame()
        {
            if (OverlayCanBeInFrame) return OverlayScreenAreas(throughCaptureBackend: true);
            var hints = HintAreasInFrame();
            if (!ChatNeedsMask) return hints;
            var areas = new List<System.Drawing.Rectangle>(hints);
            AddChatAreas(areas, true);
            return areas;
        }

        /// <summary>What a screen recording shows right now, for the line under the setting.</summary>
        internal CaptureStatus CaptureStatus => CaptureVisibility.Status(_showInRecordings, _windowsHideAnswer);

        /// <summary>
        /// Enables or disables click-through mode on the overlay window.
        /// When enabled, mouse input passes through the window to whatever is beneath it.
        /// </summary>
        private void SetClickThrough(bool enable)
        {
            if (_mainWindowHandle == IntPtr.Zero)
                return;

            int exStyle = GetWindowLong(_mainWindowHandle, GWL_EXSTYLE);
            if (enable)
                exStyle |= WS_EX_TRANSPARENT | WS_EX_LAYERED;
            else
                exStyle &= ~WS_EX_TRANSPARENT;
            SetWindowLong(_mainWindowHandle, GWL_EXSTYLE, exStyle);
        }

        /// <summary>
        /// Temporarily disables click-through for a given number of seconds, then re-enables it.
        /// Called when the user wants to reposition the overlay via the drag handle.
        /// </summary>
        private void TemporarilyDisableClickThrough(int seconds = 8)
        {
            SetClickThrough(false);

            if (_clickThroughRestoreTimer == null)
            {
                _clickThroughRestoreTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(seconds)
                };
                _clickThroughRestoreTimer.Tick += (s, e) =>
                {
                    _clickThroughRestoreTimer.Stop();
                    // Never make the subtitle HWND transparent while the
                    // overlap recovery UI expects the user to drag it.
                    SetClickThrough(_clickThroughEnabled && !_inRuntimeOverlapDragMode);
                };
            }
            else
            {
                _clickThroughRestoreTimer.Stop();
                _clickThroughRestoreTimer.Interval = TimeSpan.FromSeconds(seconds);
            }
            _clickThroughRestoreTimer.Start();
        }

        public class NativeMethods
        {
            public enum MonitorDpiType
            {
                EffectiveDpi = 0,
                AngularDpi = 1,
                RawDpi = 2
            }

            [DllImport("Shcore.dll")]
            public static extern int GetDpiForMonitor(IntPtr hmonitor, MonitorDpiType dpiType, out uint dpiX, out uint dpiY);

            [DllImport("User32.dll")]
            public static extern IntPtr MonitorFromPoint(System.Drawing.Point pt, uint flags);
        }
    }
}
