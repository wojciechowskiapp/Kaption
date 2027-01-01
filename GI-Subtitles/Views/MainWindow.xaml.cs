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
using GI_Subtitles.Core.Monitors;
using GI_Subtitles.Services.OCR.Classification;
using GI_Subtitles.Services.Rendering;
using static GI_Subtitles.Core.Config.Config;
using System.Windows.Threading;
// PaddleOCRSharp also defines Logger.
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    public partial class MainWindow : System.Windows.Window
    {
        private static string LocalizedString(string key, string fallback)
            => System.Windows.Application.Current?.TryFindResource(key) as string ?? fallback;

        private static int OCR_TIMER = 0;
        private static int UI_TIMER = 0;
        private Mat _lastBinaryFrame = null;
        private Mat _lastOcrBinaryFrame = null;
        private volatile bool _isOcrRunning = false;
        private readonly OcrMemoryBackoff _ocrMemoryBackoff = new();
        private volatile bool _engineReady = false;
        private int _engineInitGeneration;
        private const int OcrInferenceTimeoutSeconds = 15;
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

        private DateTime _lastOcrTime = DateTime.MinValue;
        private DateTime _nextOcrAttemptUtc = DateTime.MinValue;
        private int _ocrPipelineGeneration;
        private readonly object _ocrPipelineStateLock = new object();
        private int _emptyOcrRetryAttempts;
        // Genshin types gradually, while Star Rail cycles through complete lines quickly.
        // At 150 ms, partial lines flickered. The 200 ms default matches the UI timer.
        private static TimeSpan MinOcrInterval =>
            TimeSpan.FromMilliseconds(GI_Subtitles.Services.Detection.GameOcrTuning.OcrIntervalMs());
        // Five ticks (about 500 ms) let small changes accumulate
        // before OCR mistakes a partial line for a complete one.
        private readonly Queue<Mat> _stabilityBuffer = new Queue<Mat>();
        private static int StabilityWindowSize => GI_Subtitles.Services.Detection.GameOcrTuning.StabilityWindow();
        private readonly GI_Subtitles.Services.OCR.OcrTriggerGate _ocrGate =
            new GI_Subtitles.Services.OCR.OcrTriggerGate(ChangeThreshold);
        // Keeps the match for a short line back
        // while the game may still be typing a longer one.
        private readonly TypingWatch _typingWatch = new();
        private volatile bool _lastOcrWasFullyStable = false;
        // Read the active game's pacing each tick so a switch takes effect immediately.
        private static double ForceOcrAfterChangeSeconds
            => GI_Subtitles.Services.Detection.GameOcrTuning.ForceOcrAfterSeconds();
        // Predictions default to off because correcting a guess visibly swaps the subtitle.
        private volatile string _predictedContent = null;
        private volatile bool _lastDisplayedWasPredicted = false;
        // Longer than a slow PC needs for one read, or the panel would blink there.
        private const double ClearStaleSubtitleSeconds = 3;
        // What the comparison frame says: a blank picture between two looks at the same line must not lose it.
        private (string Text, string Speaker, DetectedTextResult Layout) _baselineRead;
        private bool _isFallbackText = false;
        private string _detectedNpcName = "";
        private PrintedNames _printedNames;
        private string _printedNamesGame;
        private readonly System.Threading.Lock _printedNamesLock = new();
        string ocrText = "";
        private bool _rejectedLocalDialogue;
        private Core.UI.TrayIcon notifyIcon;
        string lastHeader = null;
        string lastContent = null;
        // Avoid blinking when a brief empty read interrupts the same line.
        string _recentContent = null;
        DateTime _recentContentTime = DateTime.MinValue;
        private readonly Services.Translation.SubtitleResolver _subtitleResolver =
            new Services.Translation.SubtitleResolver(100);
        public System.Windows.Threading.DispatcherTimer OCRTimer = new System.Windows.Threading.DispatcherTimer();
        public System.Windows.Threading.DispatcherTimer UITimer = new System.Windows.Threading.DispatcherTimer();
        readonly bool debug = Config.Get<bool>("Debug", false);
        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        public static extern int SetWindowPos(IntPtr hWnd, int hWndInsertAfter, int x, int y, int Width, int Height, int flags);
        // SWP_NOACTIVATE keeps the next OCR tick from taking focus back from the game.
        private const int TopmostNoActivate = 0x0001 | 0x0002 | 0x0010;
        [DllImport("User32.dll")]
        private static extern int GetDpiForSystem();
        [DllImport("user32.dll")]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll")]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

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

        [DllImport("dwmapi.dll")]
        private static extern int DwmFlush();

        private IntPtr _mainWindowHandle = IntPtr.Zero;

        private const int HOTKEY_ID_1 = 9000;
        private const int HOTKEY_ID_2 = 9001;
        private const int HOTKEY_ID_3 = 9002;
        private const int HOTKEY_ID_4 = 9003;
        private const int HOTKEY_ID_5 = 9004;
        private const int HOTKEY_ID_6 = 9005;
        private const int HOTKEY_ID_7 = 9006;
        private const uint MOD_CTRL = 0x0002;
        private const uint MOD_SHIFT = 0x0004;
        private double Scale = GetDpiForSystem() / 96f;
        LRUCache<string, string> BitmapDict = new LRUCache<string, string>(30);
        LRUCache<string, DetectedTextResult> ReadLayouts = new LRUCache<string, DetectedTextResult>(30);
        // Clear both caches after dialogue ends
        // so a later hash match cannot resurrect an old line.
        private int _consecutiveEmptyOcrFrames = 0;
        private readonly Services.Detection.SessionEvidence _sessionEvidence = new();
        // A completed read still awaits its outcome from the next subtitle tick.
        private bool _readAwaitingOutcome;
        // Retain text for a note only if the game was in front at capture time.
        private bool _readFromGame;
        private IntPtr _readWindow;
        private const int EmptyOcrCacheClearThreshold = 3;
        // Match Settings defaults on a fresh install.
        // Null game or language silently skips sync and the missing-pack prompt.
        string InputLanguage = Config.Get("Input", "EN") ?? "EN";
        string OutputLanguage = Config.Get("Output", "PL") ?? "PL";
        string Game = Config.Get<string>("Game") ?? "Genshin";
        string version = Assembly.GetExecutingAssembly().GetName().Version.ToString();

        // Give startup five seconds to paint the UI
        // and load the engine before checking for updates.
        private readonly GI_Subtitles.Services.Update.UpdateService _updateService =
            new GI_Subtitles.Services.Update.UpdateService();
        private CancellationTokenSource _updateCheckCts;
        private GI_Subtitles.Services.Update.UpdateCheckResult _pendingUpdate;

        // Cancel on close so a slow download cannot keep Kaption running.
        private CancellationTokenSource _dictionarySyncCts;
        string dataDir = Services.Data.GameDataPaths.Root;
        internal INotifyIcon notify;
        SettingsWindow data;
        private System.Drawing.Rectangle screenBounds = Screen.PrimaryScreen.Bounds;
        bool ShowText = true;
        bool ChooseRegion = false;
        // Renew pooled connections every five minutes to follow Cloudflare IP changes.
        private static readonly HttpClient _sharedHttpClient = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate | System.Net.DecompressionMethods.Brotli,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            EnableMultipleHttp2Connections = true,
        }) { Timeout = TimeSpan.FromSeconds(30) };
        internal int _cachedFontSize;

        internal OutlinedTextBlock HeaderText => SubtitleBackground.HeaderText;
        internal OutlinedTextBlock SubtitleText => SubtitleBackground.SubtitleText;
        private OverlayStyle _overlayStyle = OverlayStyle.Default;
        // A one-line subtitle with a name sets the fixed edge's distance from the saved offset.
        private double _referenceWindowHeight = 90;
        private DateTime _lastBackdropSampleUtc = DateTime.MinValue;
        private int _backdropSampleBusy;
        private readonly DialogueAreaTurn _areaTurn = new();
        private int _lateReads;

        private QuickTranslatePopup _quickTranslatePopup;
        private readonly object _detectorGate = new object();
        private CharacterCatalog _detectorCatalog;
        private CharacterDetector _detector;
        private MatcherTranslationLookup _characterLookupField;
        private MatcherTranslationLookup _characterLookup =>
            _characterLookupField ?? (_characterLookupField = new MatcherTranslationLookup(() => data?.Matcher));
        // Overlapping pickers turn the screen white and race OCR.
        // The 300 ms delay also absorbs key repeats.
        private volatile bool _quickTranslateBusy;
        private DateTime _lastQuickTranslateUtc = DateTime.MinValue;

        private ISubtitleLayoutEngine _layoutEngine = new DefaultSubtitleLayoutEngine();

        private IScreenCapture _captureBackend;
        private int _consecutiveDxgiNullFrames;
        private const int DxgiNullFramesBeforeFallback = 3;
        // The secure desktop can deny both DXGI and GDI. Retry DXGI after access returns.
        // MinValue leaves machines that started on GDI alone.
        private DateTime _dxgiRetryAfterUtc = DateTime.MinValue;
        private bool _dxgiOneMoreTry;
        // Remember the DXGI monitor only when the area lies outside it.
        private Rectangle? _dxgiScreenLeft;
        private static readonly TimeSpan DxgiReinitRetryInterval = TimeSpan.FromSeconds(30);
        private readonly ThrottledLogger _captureFailureLog =
            new ThrottledLogger(TimeSpan.FromSeconds(60));
        private readonly ThrottledLogger _readFailureLog =
            new ThrottledLogger(TimeSpan.FromMinutes(10));
        private readonly ThrottledLogger _ocrTickFailureLog =
            new ThrottledLogger(TimeSpan.FromSeconds(60));
        private bool _showInRecordings = CaptureVisibility.DefaultShowInRecordings;
        private WindowsHideAnswer _windowsHideAnswer = WindowsHideAnswer.NotAsked;
        // Frames can show the panel at an earlier position from this tick or the previous one.
        private readonly OverlayAreaHistory _overlayAreaHistory = new(CaptureVisibility.HideSettleMs);
        // Keep masking closed popups until previously composed frames have cleared.
        private System.Drawing.Rectangle _closedPopupArea;
        private long _closedPopupMaskedUntil;
        // Frames composed before Windows accepted capture exclusion may still show the overlay.
        private long _maskWhileHidingSettlesUntil;

        private volatile DetectedTextResult _lastDetectedText;

        private bool _subtitleVisible = false;
        private DateTime _lastContentChangeTime = DateTime.MinValue;
        private bool _hiddenForFocusLoss = false;


        // Referral credit uses active OCR seconds since the last heartbeat. The UI caps UTC
        // intervals across sleep and stalls. The heartbeat thread resets the count atomically.
        private long _ocrActiveMillisAccumulator = 0;
        // Use the line's first appearance to measure subtitle delay in the player's report.
        private readonly Services.Diagnostics.LineClock _lineClock = new();
        private DateTime _ocrTickWindowStartUtc = DateTime.MinValue;

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int capacity);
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
            // Opacity hides startup work while still letting WPF raise Loaded.
            this.Opacity = 0;
            Loaded += MainWindow_Loaded;
        }

        // Diagnostic providers run independently on a worker
        // so one unready service cannot spoil the bundle.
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

        private static string DescribeRegion(string[] region)
        {
            if (region == null || region.Length < 4 || region[1] == "0")
                return "not configured";
            return string.Join(", ", region);
        }

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            IntPtr handle = new WindowInteropHelper(this).Handle;
            _mainWindowHandle = handle;

            RegisterDiagnosticState();
            RegisterPlayerReport();
            HwndSource source = HwndSource.FromHwnd(handle);
            source.AddHook(WndProc);
            NeverTakeFocus(handle);
            // Transparent areas pass clicks to the game. Keep the subtitle itself draggable.

            // Windows may refuse to hide transparent windows from capture,
            // so we also mask our own reads.
            ApplyCaptureVisibility();

            _cachedFontSize = Config.Get<int>("Size", SubtitleOverlayDefaults.FontSize);
            ApplyOverlayStyle(relayout: false);

            var dxgi = DxgiScreenCapture.ForScreen(Screen.PrimaryScreen.Bounds);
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
            // A missing device secret means the session and disk disagree.
            // Signing in again restores the key.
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

            // Setup always ends in Settings, even on a tray launch.
            bool quietStart = App.StartedInTray && App.FirstRunOutcome == Views.OnboardingWindow.Outcome.None;
            InitLoading(quietStart);
            if (!_loading.Waits) LoadSubtitles();

            // Background sync and the TextMap probe must follow the new output language.
            var localPair = LocalSubtitlePair.Selected(Game, InputLanguage);
            data.OnStackApplied = (_, _, output) =>
            {
                OutputLanguage = output; // the regular pack, never the imported target
                // While nothing is read, these would keep the old search index in memory.
                _layersMatcher = null;
                _subtitleResolver.ClearCache();
                if (localPair == data.ActiveLocalPair) return;
                localPair = data.ActiveLocalPair;
                // A language change needs a fresh read even if the frame is identical.
                ResetOcrPipelineState(clearImageCaches: true);
                lastContent = null;
                ForgetSpeaker();
            };
            data.OnToggleOCR = () =>
            {
                if (OCRTimer.IsEnabled)
                {
                    // Revocation must never prevent players from stopping translation.
                    OCRTimer.Stop();
                    UITimer.Stop();
                    EndReadingSession("subtitles stopped");
                    ResetOcrPipelineState(clearImageCaches: true);
                    ResetActiveOcrWindow();
                    HideSubtitleNow();
                    // “Continue anyway” applies to this run only.
                    // Check for overlap again at the next start.
                    _overlapOverrideAccepted = false;
                    SwitchIcon("kaption.ico");
                }
                else
                {
                    // Each failed gate explains what blocked the start.
                    // An empty region would crash GetOCR on every tick.
                    if (!PassStartGates(() => { if (!OCRTimer.IsEnabled) data.OnToggleOCR(); })) return;
                    ResetOcrPipelineState(clearImageCaches: true);
                    UpdateWindowPosition();
                    ResetActiveOcrWindow();
                    StartOcrTimers();
                    SwitchIcon("kaption-running.ico");
                    // Keep the panel draggable before the first translation arrives.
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

            // UI Automation must leave focus with whoever is using the PC.
            if (Common.E2EMode.IsActive) data.ShowActivated = false;
            if (!quietStart) data.Show();
            if (App.FirstRunOutcome == Views.OnboardingWindow.Outcome.Characters) data.ShowCharactersPage();
            App.FirstRunOutcome = Views.OnboardingWindow.Outcome.None;
            InitNewStoryNotice();
            InitRestartNotice();
            InitAfterPlay();
            InitStartupNotices(windowShown: !quietStart);
            SayGameSwitched();

            // Show the wizard last so its larger owner cannot cover it.
            if (!quietStart &&
                !Config.Get("SetupCompleted", false) &&
                !Config.Get("SetupDismissed", false))
                ShowSetupWizard();

            StartBackgroundUpdateCheck();

            // Store downloaded packs under the machine key.
            // Offline OCR can keep using cached packs.
            StartBackgroundDictionarySync();
            data.StartSubtitleWatch();

            data.OnRetryEngineLoad = (forceCpu) =>
            {
                if (forceCpu)
                {
                    try { Config.Set("UseGpuOcr", false); }
                    catch (Exception ex) { Logger.Log.Warn($"Retry-as-CPU: failed to persist UseGpuOcr=false: {ex.Message}"); }
                }
                else
                {
                    // Retry explicitly asks to try the GPU again, so it clears quarantine.
                    GI_Subtitles.Services.OCR.OcrGpuQuarantine.Clear("user pressed Retry on the engine banner");
                }
                KickOffEngineInit();
            };

            // A cold DirectML session can take 2–10 seconds to start.
            // Keep that work off the UI thread.
            if (!_loading.Waits) KickOffEngineInit();

            OCRTimer.Interval = MinOcrInterval;
            OCRTimer.Tick += GetOCR;

            UITimer.Interval = TimeSpan.FromMilliseconds(Config.Get<int>("UiRefreshInterval", SubtitleOverlayDefaults.UiRefreshIntervalMs));
            UITimer.Tick += UpdateText;

            // A missing license service at first launch leaves heartbeats without usage data.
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
            // Apply saved capture region position immediately
            // so overlay doesn't start at bottom
            if (notify?.Region != null && notify.Region.Length >= 4 && notify.Region[1] != "0")
            {
                UpdateWindowPosition();
            }

            InitOverlayPanel();

            // Keep reader status in Start and the tray so it never covers the player's screen.
            this.Opacity = 1;
            SubtitleBackground.Opacity = 0;
        }

        // Clear only the activation. Signing in again restores the device secret
        // without deleting packs or game data.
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
            // Clear readiness before scheduling the retry so intervening OCR ticks see it.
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
                    // Refresh immediately so the first dashboard
                    // render has the current engine state.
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
                    // Both profiles need the blocked file.
                    // Use the same notice and report as the startup probe.
                    if (TryHandleInitBlock(ex, generation)) return;
                    // Error would send a second Sentry event alongside ReportException.
                    Logger.Log.Warn("Failed to load OCR engine: " +
                        ((ex as OcrRuntimeUnavailableException)?.Summary ?? ex.Message));
                    if (data.engine is { IsDisposed: false } old)
                    {
                        Logger.Log.Warn($"The reader in use goes on ({old.ExecutionProvider}, {old.ModelName}); " +
                                        $"no new rebuild for {RebuildHoldMs / 60_000} min.");
                        // Once a run: failing reads ask for the rebuild again after every hold.
                        if (Interlocked.Exchange(ref _rebuildFailureReported, 1) == 0) ReportEngineInitFailure(ex);
                        Interlocked.Exchange(ref _rebuildHeldUntil, Environment.TickCount64 + RebuildHoldMs);
                        // A live reader can still be failing.
                        // Keep the warning until a read succeeds.
                        if (_readsFailing) data.SetEngineStatus(SettingsWindow.EngineStatus.Failed, ex);
                        else data.SetEngineStatus(SettingsWindow.EngineStatus.Ready);
                        _engineReady = true;
                        Interlocked.Exchange(ref _runtimeOcrRecoveryInFlight, 0);
                        Dispatcher.BeginInvoke(new Action(() => data.UpdateDashboardStatus()));
                        return;
                    }
                    Interlocked.Exchange(ref _runtimeOcrRecoveryInFlight, 0);
                    // A driver update can temporarily remove a device.
                    // A missing runtime needs a process restart.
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

        // Announce quarantine once, even though it persists across launches.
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

        // This responds to a slow read, so PcCheck limits it
        // to once per run and week outside NoticeGate.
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

        // Crash reports require the player's consent.
        private static void ReportEngineInitFailure(Exception error)
        {
            try { GI_Subtitles.Services.Observability.CrashReportingService.ReportException(error, "engine-init"); }
            catch (Exception reportEx) { Logger.Log.Warn($"Could not report engine-init failure: {reportEx.Message}"); }
        }

        internal Func<Exception, bool> HandleReaderFileBlock { get; set; } = App.ShowReaderBlockOnUi;

        // The notice ends the app, so a newer start of the
        // reader that is already queued must win.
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

            // Outside inference there is no owning reader.
            // Carry the locked pipeline identity across the dispatcher hop.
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
            // The UI may hold the pipeline lock.
            // Defer the notice and recheck ownership on the dispatcher.
            if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(HandleOnUi));
            return true;
        }

        // Under _ocrPipelineStateLock, leave the baseline unchanged so a failed read retries the same picture.
        // A null engine means failure outside inference. True keeps the last line after memory reset or Windows refusal.
        private bool AfterFailedRead(Exception error, bool cancelled, PaddleOCREngine engine)
        {
            if (TryHandleReaderBlock(error, engine))
            {
                _lastOcrBinaryFrame?.Dispose();
                _lastOcrBinaryFrame = null;
                return true;
            }
            // Check device loss before timeout
            // so a late driver error cannot count against the GPU.
            bool deviceLost = TryRecoverFromOcrDeviceLoss(error, engine, "read");
            bool replaced = engine != null && !ReferenceEquals(engine, data?.engine);
            bool counts = engine != null && !replaced && _engineReady &&
                          Volatile.Read(ref _runtimeOcrRecoveryInFlight) == 0;

            if (!deviceLost && OcrMemoryBackoff.IsAllocationFailure(error))
            {
                PauseAfterOcrAllocationFailure("inference", error, gpuRead: counts && engine.IsUsingGpu);
                // With memory to spare on the PC it is the card's own that is full,
                // and waiting may never free it.
                if (counts && engine.IsUsingGpu && !Services.Diagnostics.SystemMemory.NearlyFull &&
                    _ocrRecoveryPolicy.RecordError())
                    ScheduleOcrRuntimeRecovery(error);
                return true;
            }

            _lastOcrBinaryFrame?.Dispose();
            _lastOcrBinaryFrame = null;
            // Ignore failures from a replaced reader.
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
                else // Rebuilding cannot fix errors outside the reader.
                    Logger.Log.Error($"Handling a read failed; {reader}.", error);
            }

            bool recover = false;
            if (timedOut)
            {
                Services.Diagnostics.RunStats.Default.ReadTimedOut(OcrInferenceTimeoutSeconds * 1000.0);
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

        // Repeated GPU stalls can trigger quarantine across sessions. Read exceptions do not count.
        // CPU model fallback lasts one session. Neither fallback changes user preferences.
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
                // No fallback remains. Retry with backoff and report once per run.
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
                // Report once per run and show the tray notice at most weekly.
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

        // Device loss invalidates DirectML sessions. Rebuild once on GPU, then use CPU without penalizing the card.
        // Ignore late failures from a replaced engine.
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

        private IntPtr _fgCachedWindow = IntPtr.Zero;
        private uint _fgCachedPid;
        private string _fgCachedProcessName = string.Empty;

        // All ticks run on the dispatcher, so they can share a 256-character buffer.
        private readonly StringBuilder _fgTitleBuffer = new StringBuilder(256);

        // GetProcessById snapshots all processes and threads (0.5–3 ms per call, 10–17 ticks/s).
        // Pair the PID with the window handle to guard against PID reuse.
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
                // Cache failures too so an elevated foreground process
                // does not force a snapshot every tick.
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

        // UI thread only. Shares the foreground cache and buffer.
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
                var target = GI_Subtitles.Services.Detection.GameForegroundClassifier.Classify(
                    fgPid,
                    (uint)Environment.ProcessId,
                    processName,
                    _knownGameProcessIds.Contains(fgPid),
                    sb.ToString(),
                    profile,
                    Config.Get("DevSkipGameGate", false));
                if (target != GI_Subtitles.Services.Detection.ForegroundTarget.Other || !_gameGateBypassedThisSession) return target;

                sb.Clear();
                if (_playbackWindow.Handle == 0) GetClassName(fg, sb, sb.Capacity);
                return _playbackWindow.Observe(fg, fgPid, sb.ToString());
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Foreground-window classification failed: {ex.Message}");
                return GI_Subtitles.Services.Detection.ForegroundTarget.Other;
            }
        }

        public void GetOCR(object sender, EventArgs e)
        {
            if (_playbackWindow is { Handle: not 0 } playback)
            {
                if (GetWindowThreadProcessId(playback.Handle, out uint pid) == 0 || !playback.StillOpen(pid))
                {
                    StopReadingForChange();
                    return;
                }
            }
            // A fixed 200 ms capture interval can miss short Star Rail lines
            // even with faster inference.
            TimeSpan desiredCaptureInterval = MinOcrInterval;
            if (OCRTimer.Interval != desiredCaptureInterval)
                OCRTimer.Interval = desiredCaptureInterval;

            WarmDialogueContextIfNew();

            if (notify.IsMenuOpen)
            {
                return;
            }
            // Pause while the player drags the panel clear
            // or OCR will read its own translation.
            if (_inRuntimeOverlapDragMode)
            {
                Services.Diagnostics.RunStats.Default.Held(Services.Diagnostics.HeldBy.SubtitlesOnDialogue, Environment.TickCount64);
                if (_readProof.Wanted && GetForegroundTarget() == GI_Subtitles.Services.Detection.ForegroundTarget.Game)
                {
                    // Without reads nothing else would follow the game to the main screen or bring the fast reader back.
                    // After either the panel may stay.
                    HoldReadForDialogueArea();
                    TryRestoreDxgiCapture();
                    if (_readProof.Undecided) SettlePanel();
                }
                return;
            }
            // Advance the referral clock before the focus check
            // so returning to the game cannot credit time away.
            AccumulateActiveOcrTick();

            // Keep the overlay visible over Settings for live previews,
            // but hide it over other apps.
            var foregroundTarget = GetForegroundTarget();
            if (foregroundTarget != GI_Subtitles.Services.Detection.ForegroundTarget.Game)
            {
                Services.Diagnostics.RunStats.Default.Held(Services.Diagnostics.HeldBy.GameNotInFront, Environment.TickCount64);
                _lineClock.Reset(); // the time away is not a late subtitle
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
            // The game's window moved or changed size: no read
            // until it is still and the area is placed on it again.
            if (HoldReadForDialogueArea())
            {
                Services.Diagnostics.RunStats.Default.Held(Services.Diagnostics.HeldBy.GameWindow, Environment.TickCount64);
                return;
            }
            if (_ocrMemoryBackoff.Paused(Environment.TickCount64))
            {
                Services.Diagnostics.RunStats.Default.Held(Services.Diagnostics.HeldBy.MemoryShort, Environment.TickCount64);
                return;
            }
            if (Interlocked.Exchange(ref OCR_TIMER, 1) == 0)
            {
                if (!_engineReady || data?.LocalReaderMismatch == true) { Interlocked.Exchange(ref OCR_TIMER, 0); return; }
                // A cancelled selection can clear the region mid-run.
                // Stop before indexing it on every tick.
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
                // The read check pumps input while waiting.
                // Recheck all guards next tick before capturing.
                if (RunOverlayReadCheckIfDue()) { Interlocked.Exchange(ref OCR_TIMER, 0); return; }
                // Avoid blocking Gen2 collections during OCR.
                // Restore the previous GC mode before releasing the tick gate.
                using (LatencyModeScope.SustainedLowLatency())
                {
                try
                {
                    // One capture tick: its reads (dialogue,
                    // the screen watch) share one entry of mask history.
                    _overlayAreaHistory.NextTick();
                    FitDetectorToArea();
                    Bitmap target;
                    bool isRegion2Valid = notify.Region2 is { Length: 4 };
                    if (isRegion2Valid && _areaTurn.WantsGlance(Environment.TickCount64)) GlanceAtSecondArea();
                    if (isRegion2Valid && !_isOcrRunning && _areaTurn.Switch(Environment.TickCount64))
                    {
                        // A blank picture of one area must not pass for an unchanged picture of the other.
                        lock (_ocrPipelineStateLock)
                            DropOcrFrames(ref _ocrPipelineGeneration, ref _lastBinaryFrame, ref _lastOcrBinaryFrame, _stabilityBuffer, _ocrGate);
                        _emptyOcrRetryAttempts = 0;
                        _nextOcrAttemptUtc = DateTime.MinValue;
                        _typingWatch.Reset();
                        _readAwaitingOutcome = false;
                    }
                    string[] region = isRegion2Valid && _areaTurn.Second ? notify.Region2 : notify.Region;
                    long capturedAt = Environment.TickCount64;
                    target = CaptureAndMask(region);

                    // Copy only requested regions after dialogue capture
                    // so the worker never changes its frame.
                    _assist?.OnCaptureTick();
                    LookForAnswers();

                    bool passedToOcr = false;
                    BitmapView view = null;
                    Mat currentBinary = null;
                    bool binaryKept = false;
                    Mat diffFrame = null;
                    try
                    {
                        // UAC, display changes and driver updates can interrupt DXGI for one frame.
                        // Never pass null to ToMat.
                        if (target == null)
                        {
                            Logger.Log.Debug("Capture returned null bitmap (transient DXGI state) — skipping tick");
                            _sessionEvidence.OnGameFrame(black: true, Environment.TickCount64);
                            Services.Diagnostics.RunStats.Default.NoPicture(Environment.TickCount64);
                        }
                        else
                        {
                        view = new BitmapView(target);
                        FollowScene(view.Mat, region, capturedAt);
                        currentBinary = ImageProcessor.PreprocessToBinary(view.Mat, out int currentForegroundPixels,
                            Services.Detection.GameRegionProfile.ForCurrentGame().RejectsFadedReads);

                        if (currentBinary == null || currentBinary.Empty())
                        {
                            NoteGameFrame(view.Mat, 0);
                            if (!_isOcrRunning)
                            {
                                if (IsOcrIntervalReady())
                                {
                                    SetWindowPos(new WindowInteropHelper(this).Handle, -1, 0, 0, 0, 0, TopmostNoActivate);
                                    Services.Diagnostics.RunStats.Default.ReadStarted(Services.Diagnostics.ReadStart.Unprepared);
                                    TriggerOcrAsync(view.TakeCopy(), target, null, gameInFront: true);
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
                            NoteGameFrame(view.Mat, currentForegroundPixels);
                            diffFrame = MatPool.Default.Rent(currentBinary.Rows, currentBinary.Cols, currentBinary.Type());
                            double? Change(Mat other) => BinaryFrameMetrics.Change(currentBinary, currentForegroundPixels, other, diffFrame);
                            double? changeVsPrevious = Change(_lastBinaryFrame);
                            double? changeVsOcrBaseline = Change(_lastOcrBinaryFrame);

                            // The queue owns the frames, the previous frame included.
                            _stabilityBuffer.Enqueue(currentBinary);
                            binaryKept = true;
                            _lastBinaryFrame = currentBinary;
                            double? changeOverWindowRatio = null;
                            if (_stabilityBuffer.Count > StabilityWindowSize)
                            {
                                Mat oldFrame = _stabilityBuffer.Dequeue();
                                try { changeOverWindowRatio = Change(oldFrame); }
                                finally { MatPool.Default.Return(oldFrame); }
                            }
                            if (debug)
                                Logger.Log.Debug($"Subtitle changeRatio(prev)={changeVsPrevious:F4}, (ocr)={changeVsOcrBaseline:F4}, (window)={changeOverWindowRatio:F4}");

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

                            _lineClock.Tick(_isOcrRunning, gateDecision.ConsecutiveStableFrames == 0, changedVsOcr, DateTime.UtcNow);

                            if (!changedVsOcr && !_isOcrRunning && ocrText.Length < 2 && _baselineRead.Text is { Length: > 1 })
                            {
                                (ocrText, _detectedNpcName, _lastDetectedText) = _baselineRead;
                                _rejectedLocalDialogue = false;
                                _emptyOcrRetryAttempts = 0;
                                _nextOcrAttemptUtc = DateTime.MinValue;
                            }
                            else if (changedVsOcr && ocrText.Length > 1 && _ocrGate.ChangedVsOcrSince > DateTime.MinValue
                                && (DateTime.UtcNow - _ocrGate.ChangedVsOcrSince).TotalSeconds > ClearStaleSubtitleSeconds)
                            {
                                ocrText = "";
                                _predictedContent = null;
                            }

                            // The line that was held back is whole: show it now,
                            // not on the next UI tick.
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
                                    Services.Diagnostics.RunStats.Default.ReadStarted(forceOcr ? Services.Diagnostics.ReadStart.Forced
                                        : isStableOverWindow ? Services.Diagnostics.ReadStart.Still : Services.Diagnostics.ReadStart.Early);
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
                                    Mat baseline = currentBinary.Clone();
                                    TriggerOcrAsync(view.TakeCopy(), target, baseline, gameInFront: true);
                                    passedToOcr = true;
                                }
                                else
                                {
                                    if (_isOcrRunning) Services.Diagnostics.RunStats.Default.WaitedForReader();
                                    // At one message per 100 ms tick this would crowd
                                    // other diagnostics out of the ring buffer.
                                    if (debug) Logger.Log.Debug("Subtitle changed/stable but skip OCR due to running or min interval limit");
                                }
                            }
                            else
                            {
                                if (debug)
                                {
                                    Logger.Log.Debug("Subtitle considered unstable or unchanged vs OCR, skip OCR");
                                }
                            }
                            PrepareRowWidths(changedVsOcr);
                        }
                        }
                    }
                    finally
                    {
                        view?.Dispose();
                        if (!passedToOcr) ReleaseCapturedBitmap(target);

                        if (!binaryKept) currentBinary?.Dispose();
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
                    // Throttle repeated capture failures without hiding a new exception.
                    string key = ex.GetType().FullName + "|" + ex.Message;
                    if (!App.TryHandleFileBlock(ex) && _ocrTickFailureLog.ShouldLog(key, out int suppressed))
                    {
                        if (suppressed > 0)
                            Logger.Log.Error($"OCR tick failed{_ocrTickFailureLog.SuppressionSuffix(suppressed)}", ex);
                        else
                            Logger.Log.Error(ex);
                    }
                }
                }
                Interlocked.Exchange(ref OCR_TIMER, 0);
            }
        }

        private void GlanceAtSecondArea()
        {
            Bitmap picture = CaptureAndMask(notify.Region2);
            if (picture == null) return;
            Mat lit = null;
            try
            {
                using var view = new BitmapView(picture);
                lit = ImageProcessor.PreprocessToBinary(view.Mat, out int foreground, rejectFades: true);
                if (lit != null) _areaTurn.Glanced(Environment.TickCount64, foreground, lit.Rows * lit.Cols);
            }
            finally
            {
                if (lit != null) MatPool.Default.Return(lit);
                ReleaseCapturedBitmap(picture);
            }
        }

        public void UpdateWindowPosition()
        {
            // New installs have no region yet.
            // Keep the default placement until one is selected.
            if (notify?.Region == null || notify.Region.Length < 4 || _dragging) return;

            // Match the layout engine's per-game padding.
            // Genshin's -140 leaves too little room for wrapped Zenless lines.
            double panelScale = PanelScale;
            double baseTop = OverlayPlacement.WindowTop(
                Convert.ToInt32(notify.Region[1]) / panelScale,
                Config.GetPad(Services.Detection.GameRegionProfile.ForCurrentGame().SubtitlePadVertical),
                _referenceWindowHeight,
                this.Height > 0 && !double.IsNaN(this.Height) ? this.Height - 2 * _shadeRoom : _referenceWindowHeight) - _shadeRoom;

            if (PanelScreen() is var (screen, scale, centre))
            {
                double width = Convert.ToInt32(notify.Region[2]) / scale + 2 * StageSide;

                // Measure drag offsets from the game window's centre
                // so changing the capture area cannot move the panel.
                this.Width = width;
                (this.Left, this.Top) = _fitPlace != null
                    ? (Convert.ToInt32(notify.Region[0]) / scale - StageSide, Convert.ToInt32(notify.Region[1]) / scale - SubtitleCard.ShadeY)
                    : (OverlayPlacement.WindowLeft(centre, width, ReachablePad(scale, centre)), baseTop);
                _panelPlaced = true;
            }

            CheckRuntimeOverlapAndApply();
        }

        private bool HasConfiguredRegion()
        {
            return GI_Subtitles.Services.Detection.CaptureRegionValidator.TryParse(
                notify?.Region, out _, out _, out _, out _);
        }

        internal void UpdateWindowHeightAndTop()
        {
            Dispatcher.BeginInvoke(new Action(UpdateWindowHeightAndTopNow), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        // Size the panel in the same frame as the text.
        // Loaded priority renders one frame at the old size.
        internal void UpdateWindowHeightAndTopNow()
        {
            try
            {
                if (notify?.Region == null || notify.Region.Length < 4 || _dragging) return;

                // Use the game's monitor when a windowed game spans two screens.
                Screen targetScreen = PanelScreen()?.Screen ?? Screen.PrimaryScreen;

                double screenScale = GetScaleForScreen(targetScreen);
                int fontSize = Config.Get<int>("Size", SubtitleOverlayDefaults.FontSize);
                double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;

                int pad = Config.GetPad(Services.Detection.GameRegionProfile.ForCurrentGame().SubtitlePadVertical);
                double regionTop = Convert.ToInt32(notify.Region[1]) / screenScale;
                double regionHeight = Convert.ToInt32(notify.Region[3]) / screenScale;

                var layoutParams = new SubtitleLayoutParams
                {
                    Text = SubtitleText.Text,
                    // A pair with nobody named stands in the name's place
                    // and takes the same height.
                    Header = HeaderText.Visibility == Visibility.Visible ? HeaderText.Text : SubtitleBackground.WordText.Text,
                    FontSize = fontSize,
                    CaptureRegion = new int[]
                    {
                        Convert.ToInt32(notify.Region[0]),
                        Convert.ToInt32(notify.Region[1]),
                        Convert.ToInt32(notify.Region[2]),
                        Convert.ToInt32(notify.Region[3])
                    },
                    Scale = screenScale,
                    PadVertical = pad,
                    PadHorizontal = Config.GetPadHorizontal(0),
                    RoomForPanel = OverlayPlacement.Room(regionTop, regionHeight, pad, _referenceWindowHeight,
                        targetScreen.Bounds.Top / screenScale, targetScreen.Bounds.Bottom / screenScale),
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
                    PreferredMaxLines = SubtitleOverlayDefaults.PreferredMaxLines,
                };
                layoutParams.MeasureContent = (size, textWidth) => MeasurePanelAt(size, textWidth, layoutParams);
                SubtitleBackground.MinWidth = SubtitleBackground.MinHeight = 0;
                SubtitleBackground.LeaveTheGamesLine();

                bool held = StillOnGameLine(layoutParams);
                bool allowed = OverlapIntended;
                var stage = held && allowed ? FitToGameLine(System.Windows.Rect.Empty, layoutParams) : null;
                if (stage == null)
                {
                    _fitPlace = null;
                    var layout = _layoutEngine.CalculateLayout(layoutParams);
                    SubtitleBackground.SetTextSize(layout.EffectiveFontSize);
                    if (layout.EffectiveMaxTextWidth > 0) SubtitleText.MaxTextWidth = HeaderText.MaxTextWidth = layout.EffectiveMaxTextWidth;
                    double contentHeight = SubtitleBackground.MeasureNow(this.ActualWidth > 0 ? this.ActualWidth : this.Width).Height;
                    if (contentHeight <= 0) contentHeight = fontSize + 30;
                    double desiredHeight = contentHeight + 10;
                    if (layout.Height > 0) desiredHeight = Math.Min(desiredHeight, layout.Height);
                    SubtitleBackground.GrowsUpward = OverlayPlacement.GrowsUpward(pad, _referenceWindowHeight);
                    double newTop = OverlayPlacement.WindowTop(regionTop, pad, _referenceWindowHeight, desiredHeight);
                    newTop = Math.Min(Math.Max(newTop, layoutParams.ScreenBounds.Top), layoutParams.ScreenBounds.Bottom - desiredHeight);

                    double panelWidth = SubtitleBackground.DesiredSize.Width;
                    double ownLeft = PanelScreen() is var (_, scale, centre) ? OverlayPlacement.WindowLeft(centre, Width, ReachablePad(scale, centre)) : Left;
                    var panel = new System.Windows.Rect((ownLeft + (Width - panelWidth) / 2) * screenScale, newTop * screenScale,
                        panelWidth * screenScale, desiredHeight * screenScale);
                    bool onText = GI_Subtitles.Services.Validation.OverlayRegionValidator.Check(
                        panel, notify.Region, notify.Region2, overlayIsProjected: false).HasOverlap;
                    if (!held && onText && allowed) stage = FitToGameLine(panel, layoutParams);
                    if (stage == null)
                    {
                        if (layout.TextClipped) Services.Diagnostics.RunStats.Default.LineClipped(SubtitleText.Text);
                        SubtitleBackground.CoversGameText = allowed && onText;
                        _shadeRoom = SubtitleBackground.CoversGameText ? SubtitleCard.ShadeY - OverlayStyle.WindowMargin : 0;
                        (Left, Top, Height) = (ownLeft, newTop - _shadeRoom, desiredHeight + 2 * _shadeRoom);
                    }
                }
                if (stage is { } place)
                {
                    SubtitleBackground.CoversGameText = true;
                    _shadeRoom = 0;
                    (Left, Top, Height) = (place.Left, place.Top, place.Height);
                }
                if (SubtitleBackground.CoversGameText) _cursorTimer.Start();

                // Recheck after each layout so resizing can both trigger
                // and clear the overlap warning.
                CheckRuntimeOverlapAndApply();
                SampleBackdropSoon(force: true);
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"Error updating window height/top: {ex}");
            }
        }

        private SubtitleContentMeasure MeasurePanelAt(double size, double textWidth, SubtitleLayoutParams p)
        {
            var style = _overlayStyle;
            double face = OverlayFonts.FaceScale(style.FontFamily);
            var family = OverlayFonts.Resolve(style.FontFamily);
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

        // Sample brightness off the UI thread so automatic dimming never delays capture.
        private void SampleBackdropSoon(bool force = false)
        {
            if (!_overlayStyle.AutoDarken || SubtitleBackground.CoversGameText || !_subtitleVisible || SubtitleBackground.Visibility != Visibility.Visible) return;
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
                        Dispatcher.BeginInvoke(new Action(() => SubtitleBackground.SettleOnBackdrop(value)));
                });
            }
            catch (Exception)
            {
                Interlocked.Exchange(ref _backdropSampleBusy, 0);
            }
        }

        // Check for a black frame only when nothing is lit and the game is in front.
        private void NoteGameFrame(Mat frame, int litPixels)
        {
            // An accepted overlap blacks the overlay's rectangle out of the
            // capture: that black is Kaption's, not the game's.
            bool black = litPixels == 0 && !_overlapOverrideAccepted && Services.Detection.FrameBlackness.IsBlack(frame);
            long now = Environment.TickCount64;
            _sessionEvidence.OnGameFrame(black, now);
            Services.Diagnostics.RunStats.Default.GameFrame(black, now);
        }

        // Another game has other heroes.
        private PrintedNames NamesOnScreen()
        {
            string game = Config.Get("Game", Game);
            // The reader learns the names, the UI thread shows them: both must hold the same ones.
            lock (_printedNamesLock)
            {
                if (_printedNames == null || _printedNamesGame != game) (_printedNames, _printedNamesGame) = (PrintedNames.For(game), game);
                return _printedNames;
            }
        }

        public void UpdateText(object sender, EventArgs e)
        {
            // Pause idle handling too or it will fade out the
            // drag hint during overlap recovery.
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
                    if (_readAwaitingOutcome) DropOwnLine();
                    bool hasOcrText = ocrText.Length > 1;
                    bool gameUi = hasOcrText && GameUiTextFilter.IsLikelyGameUI(ocrText, _detectedNpcName);
                    SubtitleResolution resolution = default;
                    if (hasOcrText && !gameUi)
                    {
                        _subtitleResolver.SetNames(NamesOnScreen().Pairs(Config.Get<string>("PlayerName", ""), Services.Games.GameRegistry.PackNameToken(Config.Get("Game", Game))));
                        resolution = _subtitleResolver.Resolve(
                            ocrText, _detectedNpcName, data.ContextEngine, data.Matcher, data.contentDict, _typingWatch.HeldRead);
                        if (NamesOnScreen().Lacks(resolution.Content, resolution.Key, ocrText)) resolution = default;
                    }

                    NoteLineForAnswers(resolution);
                    // Count each read once by its final outcome. Keep only counters.
                    if (_readAwaitingOutcome && resolution.Source != ResolutionSource.StillTyping)
                    {
                        _readAwaitingOutcome = false;
                        var outcome = Services.Detection.SessionEvidence.Classify(ocrText, _detectedNpcName, resolution, gameUi);
                        _sessionEvidence.OnRead(outcome, ocrText);
                        Services.Diagnostics.RunStats.Default.Outcome(outcome, ocrText,
                            Services.Detection.SessionEvidence.IsUnnamedMiss(ocrText, _detectedNpcName, resolution, gameUi), _readFromGame);
                        if (hasOcrText && notify?.Region2 is { Length: 4 } && _readInFirstArea == !_areaTurn.Second)
                            _areaTurn.ReadText(outcome);
                        NoteAreaRead(outcome);
                        if (outcome == Services.Detection.ReadOutcome.Matched && _playbackWindow is { Handle: 0 } playback)
                        {
                            GetWindowThreadProcessId(_readWindow, out uint pid);
                            playback.LineRead(_readWindow, pid);
                        }
                    }

                    // Exact fixes override the pack, with personal fixes taking priority.
                    // Insert the player's name last.
                    string playerName = Config.Get<string>("PlayerName", "");
                    var nameTokens = Services.Games.GameRegistry.PlayerNameTokens(Config.Get("Game", Game));
                    // An inline speaker sets the column. A prediction has no box for the new name yet.
                    var preview = _spot.NameBeside && SubtitleBackground.CoversGameText ? null : _predictedContent;
                    var shown = SubtitleComposer.Compose(resolution, hasOcrText, preview, layers, playerName, nameTokens);
                    string header = NamesOnScreen().Shown(shown.Header, "", "");
                    string content = NamesOnScreen().Shown(shown.Content, shown.Key, ocrText);
                    bool displayingPrediction = shown.IsPrediction && !string.IsNullOrEmpty(content);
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
                        if (ShowText && OCRTimer.IsEnabled) _linesSinceStart++;
                        Services.Diagnostics.RunStats.Default.LineShown(_lineClock.Shown(DateTime.UtcNow));
                        NoteHintLineShown();
                    }

                    // For "Lesson from your last game": the pack's texts,
                    // without fixes or the player's name.
                    if (ShowText) data?.Study.Shown(shown, resolution.IsPartial, data.ContextEngine, data.contentDict);

                    // Only the painted text changes. A fix still edits the complete pack line.
                    var words = data?.ActiveLearnWords;
                    LearnMode mode = words?.Mode ?? LearnMode.Full;
                    string pair = words?.Pair(shown, resolution.IsPartial) ?? "";
                    bool tagOnly = false; // In words-only mode the tag confirms a read even when no words can be shown yet.
                    if (mode == LearnMode.Words)
                    {
                        (content, pair) = (WordOfTheLine(shown, resolution.IsPartial, pair), "");
                        tagOnly = shown.Records && content.Length == 0;
                        header = tagOnly ? WordsTag() : "";
                        displayingPrediction = false;
                    }
                    bool readGaveTheLine = hasOcrText && !displayingPrediction && !string.IsNullOrEmpty(content);
                    bool modeChanged = SetLearnMode(mode);
                    bool uncertainLocal = data?.Matcher?.LocalExactOnly == true && (_rejectedLocalDialogue || hasOcrText && content.Length == 0);
                    if (!_placeholderActive && (modeChanged && content.Length == 0 && !tagOnly || uncertainLocal))
                    {
                        _idleHideTimer.Stop();
                        // Switching modes on an empty frame must still let the idle timer
                        // reset the old dialogue context, even after hiding the overlay.
                        _quietLearnLine |= _subtitleVisible;
                        if (_subtitleVisible) HidePanelNow();
                    }
                    // Brief empty reads should not make the subtitle blink.
                    // Keep it until the idle timeout.
                    else if (string.IsNullOrEmpty(content) && !tagOnly && !(string.IsNullOrEmpty(lastContent) && string.IsNullOrEmpty(lastHeader)))
                    {
                        content = lastContent;
                        header = lastHeader;
                        if (_subtitleVisible && !_idleHideTimer.IsEnabled)
                        {
                            _lastContentChangeTime = DateTime.UtcNow;
                            _idleHideTimer.Start();
                        }
                    }
                    else if (tagOnly || !string.IsNullOrEmpty(content))
                    {
                        _idleHideTimer.Stop();
                        _lastContentChangeTime = DateTime.UtcNow;
                    }

                    // Treat null and empty reads alike so the ready box stays visible.
                    bool contentChanged = (content ?? "") != (lastContent ?? "");
                    bool headerChanged = (header ?? "") != (lastHeader ?? "");
                    contentChanged |= tagOnly && !string.IsNullOrEmpty(SubtitleText.Text);
                    // The same line keeps its pair through an empty read
                    // or one that looks half typed again.
                    if (pair.Length == 0 && !contentChanged && !modeChanged) pair = _linePair;
                    _selfRead.LineDecided(ocrText, readGaveTheLine, contentChanged);
                    bool newLine = readGaveTheLine && !string.IsNullOrEmpty(shown.Key) && _shownEnglish != shown.Key;
                    if (newLine) _shownEnglish = shown.Key;

                    // Different English lines can have the same translation.
                    bool needsLayoutUpdate = newLine && (TakesGameLine || SubtitleBackground.CoversGameText);

                    if (contentChanged || headerChanged)
                    {
                        if (headerChanged)
                        {
                            lastHeader = header;
                            if (!string.IsNullOrEmpty(header))
                            {
                                HeaderText.Text = header;
                                HeaderText.Visibility = Visibility.Visible;
                                // The tag takes the speaker's element colour only
                                // when the character data already knows them.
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

                            // Skip the fade when a brief empty read brings back the same line.
                            bool isRecentRestore = !string.IsNullOrEmpty(content) &&
                                content == _recentContent &&
                                (DateTime.UtcNow - _recentContentTime).TotalSeconds < SubtitleOverlayDefaults.RecentRestoreSeconds;

                            // Fading from a prediction into its correction
                            // would animate the line twice.
                            bool isPredictionRefinement = _lastDisplayedWasPredicted && ocrText.Length > 1
                                && !displayingPrediction;

                            if (mode == LearnMode.Words && content.Length > 0) WordsWereSeen();

                            // On the game's line the text changes at once, as the game's own does.
                            if (!isRecentRestore && !isPredictionRefinement && !SubtitleBackground.CoversGameText)
                            {
                                SubtitleText.Opacity = 0;
                                SubtitleText.Text = content;
                                var textFadeIn = new System.Windows.Media.Animation.DoubleAnimation(0, 1, SubtitleCard.Fade(SubtitleOverlayDefaults.TextFadeInMs));
                                SubtitleText.BeginAnimation(OpacityProperty, textFadeIn);
                            }
                            else
                            {
                                SubtitleText.Text = content;
                                SubtitleText.BeginAnimation(OpacityProperty, null);
                                SubtitleText.Opacity = 1;
                            }
                            // Clear the placeholder flag
                            // so stopping OCR cannot blank a real translation.
                            if (_placeholderActive) ForgetReadyBox();

                            _lastDisplayedWasPredicted = displayingPrediction;

                            if (!string.IsNullOrEmpty(content))
                            {
                                _recentContent = content;
                                _recentContentTime = DateTime.UtcNow;
                            }
                            SubtitleBackground.SetTextSize(_cachedFontSize);

                            if (_isFallbackText)
                            {
                                SubtitleText.FontStyle = FontStyles.Italic;
                                SubtitleText.Foreground = OverlayTokens.Brush(OverlayTokens.Text, 180);
                            }
                            else
                            {
                                SubtitleText.FontStyle = FontStyles.Normal;
                                SubtitleText.Foreground = OverlayTokens.Brush(OverlayTokens.Text);

                                // Log only confirmed matches, never predictions.
                                if (!displayingPrediction && mode != LearnMode.Words)
                                    Services.DialogueLog.Log(header, content);
                            }
                        }

                        bool hasContent2 = !string.IsNullOrEmpty(content) || !string.IsNullOrEmpty(header);
                        if (hasContent2) needsLayoutUpdate = true;
                    }

                    needsLayoutUpdate |= PaintPair(pair, contentChanged, headerChanged);

                    if (needsLayoutUpdate) UpdateWindowHeightAndTopNow();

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
                            var fadeIn = new System.Windows.Media.Animation.DoubleAnimation(0, 1, SubtitleCard.Fade(tagOnly || SubtitleBackground.CoversGameText ? 0 : SubtitleOverlayDefaults.ContainerFadeInMs));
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
                        if ((_subtitleVisible || _quietLearnLine) && !_idleHideTimer.IsEnabled)
                        {
                            _idleHideTimer.Start();
                        }
                    }
                    // Switched while nobody talks: the sample shows
                    // what the new choice looks like.
                    if (modeChanged && !hasContent && OCRTimer.IsEnabled)
                    {
                        if (!_placeholderActive) SubtitleText.Text = string.Empty; // Hidden panels can retain the previous line.
                        ShowReadyPlaceholderIfEmpty();
                    }
                    // Camera movement can change the background brightness
                    // even when the line stays the same.
                    if (hasContent && _subtitleVisible) SampleBackdropSoon();
                }
                catch (Exception ex)
                {
                    Logger.Log.Error(ex);
                }
                Interlocked.Exchange(ref UI_TIMER, 0);
            }
        }

        // Mask current and previous panel positions, including fades.
        // Capture can lag layout by one frame.
        private void MaskOverlayAreas(Bitmap bitmap, int captureX, int captureY, int captureW, int captureH)
        {
            try
            {
                // A successful read check excludes only the subtitle panel
                // and only for this backend.
                var now = OwnAreasInFrame();
                var before = _overlayAreaHistory.Observe(now, Environment.TickCount64, withoutPanel: PanelProvenOutOfReads);
                OverlayMask.Apply(bitmap, new System.Drawing.Rectangle(captureX, captureY, captureW, captureH), now, before);
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"MaskOverlayAreas error: {ex}");
            }
        }

        // UI thread only. Mask visible panels in screen pixels so mixed DPI works and game text beside them stays readable.
        // The transparent margins of the window can cover the game's UID.
        internal IReadOnlyList<System.Drawing.Rectangle> OverlayScreenAreas(bool throughCaptureBackend = false, bool withoutPanel = false)
        {
            List<System.Drawing.Rectangle> areas = SubtitleAndPopupAreas(withoutPanel || (throughCaptureBackend && PanelProvenOutOfReads), throughCaptureBackend);
            areas.AddRange(HintAreasInFrame(throughCaptureBackend));
            // A one-off screen copy has no guarantee that
            // Windows hid the conversation or draft.
            AddChatAreas(areas, throughCaptureBackend);
            return areas;
        }

        // Hint placement always needs the panel bounds, even if capture excludes it.
        private List<System.Drawing.Rectangle> SubtitleAndPopupAreas(bool withoutPanel = false, bool trackPanel = false)
        {
            var areas = new List<System.Drawing.Rectangle>(2);
            try
            {
                var panel = SubtitleBackground;
                if (!withoutPanel && IsVisible && Opacity > 0 && panel != null && panel.IsVisible && panel.Opacity > 0
                    && PresentationSource.FromVisual(this) != null)
                {
                    var area = PanelScreenArea(this, panel);
                    if (_fitPlace != null) area = panel.SceneArea(area, PanelScale);
                    if (area.Width > 0 && area.Height > 0)
                    {
                        if (trackPanel) _overlayAreaHistory.ObservePanel(area, Environment.TickCount64);
                        else areas.Add(area);
                    }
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

        // One-off reads on the UI thread also need recent positions
        // because composition can lag by a frame.
        internal IReadOnlyList<System.Drawing.Rectangle> OverlayAreasForOneOffRead() =>
            _overlayAreaHistory.WithRecent(OverlayScreenAreas(), Environment.TickCount64);

        // PointToScreen needs both visuals on screen.
        // Include the drawn size during resize and the antialiased edge.
        internal static System.Drawing.Rectangle PanelScreenArea(FrameworkElement window, SubtitleCard card)
        {
            if (!card.IsArrangeValid && window is MainWindow { _fitPlace: { } panel })
            {
                panel.Inflate(4, 4);
                return ScreenBox(window, panel);
            }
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

        // Convert local coordinates to physical screen pixels.
        private static System.Drawing.Rectangle ScreenBox(System.Windows.Media.Visual visual, System.Windows.Rect rect)
        {
            var a = visual.PointToScreen(rect.TopLeft);
            var b = visual.PointToScreen(rect.BottomRight);
            return System.Drawing.Rectangle.FromLTRB(
                (int)Math.Floor(Math.Min(a.X, b.X)), (int)Math.Floor(Math.Min(a.Y, b.Y)),
                (int)Math.Ceiling(Math.Max(a.X, b.X)), (int)Math.Ceiling(Math.Max(a.Y, b.Y)));
        }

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

        // Return the pooled bitmap with ReleaseCapturedBitmap so the next capture can reuse it.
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

            TryRestoreDxgiCapture();

            // Return the rented bitmap before switching backends or propagating the error.
            Bitmap rented = BitmapPool.Default.Rent(width, height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            bool otherMonitor = _magnifier == null && region == notify?.Region2 && _captureBackend is DxgiScreenCapture fast && !Covers(fast.OutputBounds, region);
            try
            {
                if (_magnifier is { } filtered)
                {
                    var requested = new Rectangle(x, y, width, height);
                    if (PanelProvenOutOfReads && (requested == _checkedAreas.Main || requested == _checkedAreas.Other)
                        && filtered.CaptureRegionInto(x, y, width, height, rented) != null)
                        return rented;
                    BitmapPool.Default.ReturnCapture(ref rented);
                    if (filtered.Failure != null) PanelReaderFailed(filtered.Failure);
                    return null;
                }
                // A glance on another monitor must not retire the primary reader or rely on its exclusion check.
                if (otherMonitor)
                {
                    using var copy = new GdiScreenCapture();
                    copy.CaptureRegionInto(x, y, width, height, rented);
                    OverlayMask.Apply(rented, new Rectangle(x, y, width, height), OverlayAreasForOneOffRead());
                    return rented;
                }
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
                if (otherMonitor)
                {
                    if (_captureFailureLog.ShouldLog(ex.Message, out int skipped))
                        Logger.Log.Warn($"The second dialogue frame, on another monitor, could not be read: {ex.Message}" + _captureFailureLog.SuppressionSuffix(skipped));
                    return null;
                }

                if (_captureBackend is DxgiScreenCapture dxgi)
                {
                    // A different monitor stays unsupported until the region changes.
                    // A timed retry would switch backends every 30 s.
                    _dxgiScreenLeft = ex is DxgiRegionOutsideOutputException ? dxgi.OutputBounds : null;
                    return SwitchCaptureToGdiAndRetry(
                        x, y, width, height, ex.Message,
                        allowDxgiRetry: !(ex is DxgiRegionOutsideOutputException));
                }
                // A secure desktop can cause five identical failures per second
                // until the prompt closes.
                if (_captureFailureLog.ShouldLog(ex.Message, out int suppressed))
                {
                    Logger.Log.Error(
                        $"Capture failed: x={x}, y={y}, w={width}, h={height}: {ex.Message}" +
                        _captureFailureLog.SuppressionSuffix(suppressed));
                }
                throw;
            }
        }

        // Retry transient DXGI failures on the UI thread, where all backend changes happen.
        private void TryRestoreDxgiCapture()
        {
            if (_dxgiRetryAfterUtc == DateTime.MinValue) return;
            if (!(_captureBackend is GdiScreenCapture)) return;
            if (DateTime.UtcNow < _dxgiRetryAfterUtc) return;

            // Re-arm before probing so a throwing constructor can't turn this
            // into a per-tick retry.
            _dxgiRetryAfterUtc = _dxgiOneMoreTry ? DateTime.MinValue : DateTime.UtcNow + DxgiReinitRetryInterval;
            _dxgiOneMoreTry = false;

            DxgiScreenCapture candidate = null;
            try
            {
                candidate = DxgiScreenCapture.ForScreen(Screen.PrimaryScreen.Bounds);
                if (!candidate.IsAvailable)
                {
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

        // A display that was turned, asleep or smaller may offer the fast path now.
        // One try where it never worked: this PC may have none. Windows can announce one change several times.
        private void RetryFastCapture()
        {
            if (_captureBackend is not GdiScreenCapture) return;
            _dxgiOneMoreTry |= _dxgiRetryAfterUtc == DateTime.MinValue && _dxgiScreenLeft == null;
            _dxgiScreenLeft = null;
            _dxgiRetryAfterUtc = DateTime.UtcNow;
        }

        private void RestoreFastCaptureFor(string[] area)
        {
            if (_dxgiScreenLeft is not { } screen || !Covers(screen, area)) return;
            _dxgiScreenLeft = null;
            _dxgiRetryAfterUtc = DateTime.UtcNow;
        }

        private static bool Covers(Rectangle screen, string[] area) =>
            GI_Subtitles.Services.Detection.CaptureRegionValidator.TryParse(area, out int x, out int y, out int width, out int height) &&
            screen.Contains(new Rectangle(x, y, width, height));

        private Bitmap SwitchCaptureToGdiAndRetry(
            int x, int y, int width, int height, string reason, bool allowDxgiRetry = true)
        {
            Logger.Log.Warn($"DXGI capture unavailable, falling back to GDI: {reason}");
            _captureBackend?.Dispose();
            _captureBackend = new GdiScreenCapture();
            _captureFallbacks++;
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

        // Use ReleaseCapturedBitmap for this GDI capture too.
        // Disposing it directly prevents reuse.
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

        public static void ReleaseCapturedBitmap(Bitmap bitmap)
        {
            BitmapPool.Default.Return(bitmap);
        }

        // A successful check also consumes the current OCR interval.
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

        // Call under _ocrPipelineStateLock.
        // Invalidate in-flight reads before dropping their comparison history.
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

        // Advance the generation so an old task cannot restore its baseline
        // or hashes after a reset.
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
                ForgetGameLine();
                _typingWatch.Reset();
                _lineClock.Reset();
                ocrText = string.Empty;
                _rejectedLocalDialogue = false;
                _predictedContent = null;
                _subtitleResolver.ClearCache();
                _areaTurn.Reset();
                Interlocked.Exchange(ref _consecutiveEmptyOcrFrames, 0);
                _emptyOcrRetryAttempts = 0;

                if (clearImageCaches)
                {
                    BitmapDict.Clear();
                    ReadLayouts.Clear();
                }
            }
        }

        private void AccumulateActiveOcrTick()
        {
            var now = DateTime.UtcNow;
            var prev = _ocrTickWindowStartUtc;
            _ocrTickWindowStartUtc = now;

            if (prev == DateTime.MinValue) return;   // first tick of a run
            var delta = now - prev;
            if (delta <= TimeSpan.Zero) return;
            // Cap credit at about three OCR intervals so sleep
            // and dispatcher stalls cannot inflate usage.
            int maxDeltaMs = Math.Max(1000, GI_Subtitles.Services.Detection.GameOcrTuning.OcrIntervalMs() * 3);
            long ms = (long)delta.TotalMilliseconds;
            if (ms > maxDeltaMs) ms = maxDeltaMs;
            Interlocked.Add(ref _ocrActiveMillisAccumulator, ms);
        }

        // Snapshot on the heartbeat thread. Zero seconds means the field is omitted.
        private int SnapshotActiveSeconds()
        {
            long ms = Interlocked.Read(ref _ocrActiveMillisAccumulator);
            if (ms <= 0) return 0;
            long seconds = ms / 1000;
            if (seconds > 3600) seconds = 3600; // server caps at this anyway
            return (int)seconds;
        }

        private void ResetActiveSeconds()
        {
            // Reset only after success. This drops up to one round trip of OCR ticks.
            Interlocked.Exchange(ref _ocrActiveMillisAccumulator, 0);
        }

        // Reset the anchor so restarting OCR never credits the pause.
        private void ResetActiveOcrWindow()
        {
            _ocrTickWindowStartUtc = DateTime.MinValue;
        }

        // A server sign-out can arrive on any thread. Stop the timers on the dispatcher.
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
                try { SwitchIcon("kaption.ico"); } catch { }
                try { data?.UpdateDashboardStatus(); } catch { }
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

        // A pending switch leaves the old game's subtitles in memory.
        // Ctrl+Q can still use them with a live session.
        private bool TryGateOcrStart(Action onceRenewed = null)
        {
            if (!GameSwitchPending()) return TryGateSession(onceRenewed);
            OfferGameSwitchRestart();
            return false;
        }

        // Only starts require a live session. Recheck expiry or clock rollback with the server and resume on renewal.
        // An early heartbeat catches revocation within about 30 minutes of activity.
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
                // App.OnActivationStateChanged handles a 401 from this background check.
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

        // New installs need the first pack before starting.
        // Installed subtitles work while newer packs download.
        private bool FirstSubtitlesOnTheWay =>
            App.StartupStatus == App.InitialStartupStatus.DownloadingTranslations && data?.IsMatcherReady != true;

        private bool TryGateInitialDictionarySync()
        {
            if (!FirstSubtitlesOnTheWay) return true;

            Logger.Log.Info("OCR start blocked: startup language update still in flight.");
            GI_Subtitles.Views.ModernDialog.Info(
                owner: this,
                title: LocalizedString("Dialog_StillDownloading_Title", "Subtitles are still downloading"),
                body: LocalizedString("Dialog_StillDownloading_Body", "Kaption is checking for new subtitles and downloading them. Try again when it's done."));
            return false;
        }

        // A failed rebuild can leave the old reader alive.
        // Only a successful read clears that failure.
        private bool ReaderUsable =>
            _engineReady && data?.Engine is SettingsWindow.EngineStatus.Ready or SettingsWindow.EngineStatus.Failed;

        // A timer started during cold initialization would silently skip every tick.
        // Keep retry actions on the dashboard.
        private bool TryGateEngineReady()
        {
            if (ReaderUsable)
                return true;
            var state = data?.Engine ?? SettingsWindow.EngineStatus.Loading;

            if (state == SettingsWindow.EngineStatus.Failed)
            {
                Logger.Log.Info("OCR start blocked: engine init failed.");
                try { if (data != null && !data.IsVisible) data.Show(); }
                catch { }
                var err = data?.LastEngineError;
                // A failed ONNX Runtime load is cached for the process,
                // so Retry cannot help here.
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
                    body: LocalizedString("LocalMap_Unavailable", "Open Subtitles and import the files again or return to a Kaption pack."));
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
                catch { }
                string game = Config.Get("Game", Game);
                if (GI_Subtitles.Services.Translation.PackAvailability.IsComing(game, Config.Get("Output", "PL")))
                {
                    // A beta game whose first pack is not out: nothing to download,
                    // so no "download it" advice.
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

        // GetOCR indexes the region on every tick, including forced reads.
        private bool TryGateRegionConfigured()
        {
            NoticeDesktopChange();
            if (HasConfiguredRegion()) return true;
            if (TryPlaceAreaOnStart(out var why)) return true;

            if (_areaNeedsMark && !AreaPlacedOnSight())
            {
                bool mark = ModernDialog.Confirm(this,
                    LocalizedString("Dialog_RegionMissing_Title", "No dialogue frame yet"),
                    LocalizedString("Dialog_AreaLost_Body", "The saved frame is too small or off the screen. Mark where the dialogue appears."),
                    primaryText: LocalizedString("Dialog_AreaStartGame_Mark", "Mark it myself"),
                    secondaryText: LocalizedString("Common_Cancel", "Cancel"));
                if (mark) data?.OnSelectRegion?.Invoke();
                return HasConfiguredRegion();
            }

            if (_areaMode == GI_Subtitles.Services.Detection.DialogueAreaMode.Auto
                && GI_Subtitles.Services.Detection.DialogueArea.MayPlace(AreaContext(busy: false)))
            {
                Logger.Log.Info($"OCR start blocked: no dialogue frame yet and none could be placed ({why}).");
                // Distinguish an absent game from an unusable window.
                // Cloud players can mark the area manually.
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
                        ? body + "\n\n" + LocalizedString("Dialog_AreaStartGame_Cloud", "Playing in the cloud or watching a video? Mark the dialogue frame by hand.")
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
                details: LocalizedString("Dialog_RegionMissing_Details", "Open Subtitles and choose “Set automatically”, or “Adjust the frame” to mark it by hand. Then try again."));
            return false;
        }

        private bool TryGateGameRunning()
        {
            if (OCRTimer.IsEnabled && _playbackWindow != null) return true;
            _playbackWindow = null;
            try
            {
                // Recorded gameplay has no local process.
                // Keep this bypass out of Settings so players still get a warning.
                if (Config.Get("DevSkipGameGate", false))
                {
                    Logger.Log.Debug("TryGateGameRunning: bypassed by DevSkipGameGate=true (Config.json).");
                    return true;
                }

                string gameKey = Config.Get<string>("Game", "Genshin");
                var profile = GI_Subtitles.Services.Detection.GameRegionProfile.Get(gameKey);
                if (profile?.ProcessNames == null || profile.ProcessNames.Length == 0)
                    return true; // Unknown game — we can't verify, so don't block.

                // Auto-start's own start: the watcher has just seen the
                // game (off the UI thread), so no listing here.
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

                        // A generic executable (WuWa's Unreal shell) is the
                        // game only with one of the game's titles.
                        if (profile.RequiresWindowTitle && _knownGameProcessIds.Count > 0)
                            _knownGameProcessIds.IntersectWith(GI_Subtitles.Services.Detection.GameProcessMatch.GameProcesses(profile, _knownGameProcessIds));

                        if (_knownGameProcessIds.Count > 0)
                            return true;
                    }
                    catch (Exception ex)
                    {
                        // Allow translation if system policy blocks process enumeration.
                        Logger.Log.Warn($"TryGateGameRunning: GetProcessesByName({procName}) threw: {ex.Message}");
                        return true;
                    }
                }

                var today = DateOnly.FromDateTime(DateTime.Today);
                if (Services.Detection.PlaybackWindow.Accepted(profile.GameId, today))
                {
                    _playbackWindow = new();
                    return true;
                }

                string titled = profile.RequiresWindowTitle ? $" with a window titled {string.Join(" / ", profile.WindowTitles ?? Array.Empty<string>())}" : "";
                Logger.Log.Info($"OCR start blocked: no process match for '{gameKey}' ({string.Join(", ", profile.ProcessNames)}){titled}.");
                bool bypass = GI_Subtitles.Views.ModernDialog.Confirm(
                    owner: this,
                    title: LocalizedString("Dialog_GameNotFound_Title", "Game isn't running"),
                    body: LocalizedString("Dialog_GameNotFound_Body", "Kaption can't find the game window. Start the game, wait for the main menu, then click Start translating."),
                    details: LocalizedString("Dialog_GameNotFound_Details", "Playing in the cloud or watching a video? Choose Continue anyway, then switch to it. Kaption stays with the window where it recognizes the first line. It won’t ask again about this game today."),
                    primaryText: LocalizedString("Dialog_GameNotFound_Primary", "Continue anyway"),
                    secondaryText: LocalizedString("Dialog_GameNotFound_Secondary", "Cancel"),
                    severity: GI_Subtitles.Views.DialogSeverity.Warn,
                    dangerousPrimary: true);

                if (bypass)
                {
                    _playbackWindow = new();
                    Services.Detection.PlaybackWindow.Remember(profile.GameId, today);
                    Logger.Log.Info($"TryGateGameRunning: user granted bypass for '{gameKey}' (cloud gaming / advanced setup).");
                    return true;
                }
                return false;
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"TryGateGameRunning threw: {ex.Message}");
                return true;
            }
        }

        // Windows fullscreen optimizations make exclusive mode hard to detect.
        // Show the tip until acknowledged.
        private bool TryGateFullscreenTip()
        {
            try
            {
                // Only games whose manifest matches the menu instructions get this tip.
                if (!Services.Games.GameRegistry.ShowsDisplayModeTip(Config.Get("Game", Game ?? "Genshin")))
                    return true;

                if (Config.Get("FullscreenTipAcknowledged", false))
                    return true;

                // Setup can already have acknowledged the tip. Otherwise show it on Start.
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

        // Log pacing once at every start. A pinned setting can override every game's profile.
        private void StartOcrTimers()
        {
            Logger.Log.Info(Services.Detection.GameOcrTuning.Describe());
            WarmDialogueContextIfNew();
            _sessionEvidence.Reset();
            StartAreaRun();
            _readAwaitingOutcome = false;
            data?.ResetSessionCheck();
            OnTranslationStarting();
            Services.Diagnostics.PcCheck.Default.SessionStarted();
            OCRTimer.Start();
            UITimer.Start();
            Count(UsageItems.StartOk);
            OnHintRunStarted();
        }

        private void EndReadingSession(string why)
        {
            ReleaseMagnifier();
            try { Services.Diagnostics.PcCheck.Default.EndSession(why); }
            catch (Exception ex) { Logger.Log.Warn($"Reading summary skipped: {ex.Message}"); }
            LearnRowWidths();
            Services.Diagnostics.PlayerReportSender.Default.SubtitlesStopped();
            EndSessionForAfterPlay();
            _playbackWindow = null;
        }

        // Loading the Genshin graph takes 1.9–2.5 s. Warm it off the UI thread only during translation.
        // Ticks can pick up a replacement engine without retaining the old graph.
        private void WarmDialogueContextIfNew()
        {
            _ = data?.ContextEngine?.WarmUpAsync();
        }

        // In automatic mode the game determines the area, so advise moving the subtitles.
        private string OverlapBody() => WhyNotOnTextLine() is { } why ? OverlapAdvice() + "\n" + why : OverlapAdvice();

        private string OverlapAdvice() => _areaMode == GI_Subtitles.Services.Detection.DialogueAreaMode.Auto
            ? LocalizedString("Dialog_OverlayInRegion_Body_Auto", "The subtitles sit on the game's dialogue, so Kaption would read its own translation. Drag them higher or lower and translation picks up again.")
            : LocalizedString("Dialog_OverlayInRegion_Body", "The subtitle box is sitting on top of the game's dialogue, so Kaption would start reading its own translation and loop forever. Drag the subtitle box out of the way, change its position under Subtitles › Look, or press Ctrl+Shift+R to mark the dialogue frame again. Translation resumes as soon as the box is clear.");

        private string OverlapDetails() => _areaMode == GI_Subtitles.Services.Detection.DialogueAreaMode.Auto
            ? LocalizedString("Dialog_OverlayInRegion_Details_Auto", "Still overlapping? Under Subtitles › Look, move the subtitles with the Up and down slider.")
            : LocalizedString("Dialog_OverlayInRegion_Details", "Still overlapping after moving it? Under Subtitles › Look, move the subtitles higher with Up and down, or lower Max height under Advanced. Guide with pictures: kaption.one/how-to/region#overlap");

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

                if (_areaMode == GI_Subtitles.Services.Detection.DialogueAreaMode.Auto) return false;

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

        /// <summary>A panel on the game's text counts only where it cannot stay.</summary>
        internal GI_Subtitles.Services.Validation.OverlapCheckResult EvaluateOverlayRegionOverlap()
        {
            var check = PanelOverReadAreas();
            return OverlapIntended ? GI_Subtitles.Services.Validation.OverlapCheckResult.Safe(check.OverlayRect, check.OverlayWasProjected) : check;
        }

        // A guess made before the first layout says nothing about where the player put the panel.
        private bool PanelTouchesReadArea() => PanelOverReadAreas() is { HasOverlap: true, OverlayWasProjected: false };

        private GI_Subtitles.Services.Validation.OverlapCheckResult PanelOverReadAreas()
        {
            // Project bounds only before the overlay has been given a place.
            System.Windows.Rect overlayRect;
            bool projected;

            if (_panelPlaced || (this.IsLoaded && this.ActualWidth > 0 && this.ActualHeight > 0))
            {
                // Layout is pending. Combining the new Top with the previous
                // height can falsely flag a shorter line.
                double width = !double.IsNaN(this.Width) && this.Width > 0 ? this.Width : this.ActualWidth;
                double height = (!double.IsNaN(this.Height) && this.Height > 0 ? this.Height : this.ActualHeight) - 2 * _shadeRoom;
                double panelScale = PanelScale;
                overlayRect = new System.Windows.Rect(
                    (Left + (_fitPlace?.X ?? 0)) * panelScale,
                    (Top + (_fitPlace?.Y ?? _shadeRoom)) * panelScale,
                    (_fitPlace?.Width ?? width) * panelScale,
                    (_fitPlace?.Height ?? height) * panelScale);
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
                projected);
        }

        // A new region invalidates the player's previous overlap override.
        internal void NotifyRegionChanged()
        {
            _overlapOverrideAccepted = false;
            PanelPutDown();
        }

        // Warn after an edit so the player can fix overlap before the next start.
        internal void OnCaptureRegionUserChange(System.Windows.Window dialogOwner)
        {
            ResetOcrPipelineState(clearImageCaches: true);
            _sessionEvidence.Reset();
            data?.ResetSessionCheck();
            // The tick also catches area changes from setup and automatic placement.
            if (_engineReady) FitDetectorToArea();
            ShowOverlapWarnIfNeeded(dialogOwner, clearOverride: true);
        }

        // Only the UI thread tracks which engine and area have settled.
        private PaddleOCREngine _detectorFitEngine;
        private string[] _detectorFitArea;
        private int _detectorFitInFlight;

        // DirectML optimizes the first detector shape.
        // Changing the area without rebuilding made reads about 4× slower.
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
                // Serialize detector rebuilds.
                // A later tick picks up any intervening area change.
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
                        // A concurrent area change was checked against the old shape
                        // and needs another pass.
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

        // Resizing or moving the overlay can change an accepted overlap.
        // Recheck it just like a region edit.
        internal void OnOverlaySizeUserChange(System.Windows.Window dialogOwner)
            => ShowOverlapWarnIfNeeded(dialogOwner, clearOverride: true);

        // Give players a drag target even before the first line arrives.
        private void ShowReadyPlaceholderIfEmpty()
        {
            try
            {
                if (_inRuntimeOverlapDragMode) return; // drag-fix owns the text
                if (!ShowText) return;
                if (SubtitleText == null) return;
                if (!string.IsNullOrWhiteSpace(SubtitleText.Text) && SubtitleText.Text != _readyPlaceholderText)
                    return;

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
            catch { }
        }

        private bool _placeholderActive;
        private string _readyPlaceholderText;

        // Only a deliberate drop, or a line with no clear place on the screen, can pause translation and show the drag warning.
        private void CheckRuntimeOverlapAndApply(bool byPlayer = false)
        {
            try
            {
                if (byPlayer) PanelPutDown();
                NotePanelPlace(PanelTouchesReadArea());
                if (_overlapOverrideAccepted)
                {
                    // Respect the player's explicit overlap override.
                    if (_overlapAlertOverlay != null && _overlapAlertOverlay.IsShown)
                        _overlapAlertOverlay.Hide();
                    if (_inRuntimeOverlapDragMode) ExitRuntimeOverlapState();
                    return;
                }

                var check = EvaluateOverlayRegionOverlap();
                if (check.HasOverlap)
                {
                    if (_manualDrop || _inRuntimeOverlapDragMode || OCRTimer.IsEnabled && !MoveClearOfDialogue(check.OverlayRect))
                        EnterRuntimeOverlapState(check);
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
            // Keep the panel draggable and pause OCR
            // so the hint cannot feed back into translation.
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

                        SubtitleBackground.Background = new System.Windows.Media.SolidColorBrush(
                            System.Windows.Media.Color.FromArgb(0xE0, 0xB0, 0x1F, 0x1F));
                        SubtitleBackground.BorderBrush = System.Windows.Media.Brushes.Red;
                        SubtitleBackground.BorderThickness = new System.Windows.Thickness(3);
                        SubtitleBackground.Cursor = System.Windows.Input.Cursors.SizeAll;
                        // An empty panel shrinks to about 38×26 px of padding,
                        // too small to grab.
                        SubtitleBackground.MinWidth = 480;
                        SubtitleBackground.MinHeight = 90;
                    }

                    // A collapsed ancestor hides the drag target.
                    // Save the original content and visibility before showing the hint.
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
                    if (SubtitleBackground != null)
                    {
                        _subtitleBgVisibilityBeforeOverlap = SubtitleBackground.Visibility;
                        // Preserve zero opacity between lines
                        // so clearing the warning leaves no empty panel.
                        _subtitleBgOpacityBeforeOverlap = SubtitleBackground.Opacity;
                        SubtitleBackground.Visibility = System.Windows.Visibility.Visible;
                    }
                    _opacityBeforeOverlap = this.Opacity;
                    if (this.Opacity < 1.0) this.Opacity = 1.0;
                    if (this.Visibility != System.Windows.Visibility.Visible)
                        this.Visibility = System.Windows.Visibility.Visible;
                    // Clear the focus flag or the next tick hides the drag target.
                    _hiddenForFocusLoss = false;
                    if (this.ActualWidth < 480) this.Width = 520;
                    if (this.ActualHeight < 90) this.Height = 110;

                    // Temporarily disable click-through or the game receives the drag.
                    SetClickThrough(false);
                }
                catch (Exception ex) { Logger.Log.Warn($"EnterRuntimeOverlapState visual: {ex.Message}"); }
            }

            // Reapply on every check because an earlier fade
            // or layout callback may still be queued.
            EnsureRuntimeOverlapHandleVisible();
            if (_overlapAway) return;

            if (_overlapAlertOverlay == null)
                _overlapAlertOverlay = new OverlapAlertOverlay();

            string title = LocalizedString("Dialog_OverlayInRegion_Title",
                "⚠ Subtitles cover the game's dialogue");
            string body = OverlapBody();

            _overlapAlertOverlay.Show(
                regionScreenPx: check.RegionRect,
                intersectionScreenPx: check.IntersectionRect,
                titleText: title,
                bodyText: body);
        }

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

                    // Keep the previous translation
                    // until the next OCR tick measures the new line.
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
                        SubtitleBackground.BeginAnimation(OpacityProperty, null);
                        SubtitleBackground.Opacity = _subtitleBgOpacityBeforeOverlap;
                        _subtitleVisible = _subtitleBgVisibilityBeforeOverlap == System.Windows.Visibility.Visible && _subtitleBgOpacityBeforeOverlap > 0;
                    }

                    if (_opacityBeforeOverlap > 0)
                        this.Opacity = _opacityBeforeOverlap;

                    SetClickThrough(false);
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

                // Recheck before warning so a successful edit immediately
                // clears the red outline and resumes OCR.
                CheckRuntimeOverlapAndApply(byPlayer: true);

                var check = EvaluateOverlayRegionOverlap();
                if (!check.HasOverlap) return;

                Logger.Log.Info($"User-edit overlap warning: overlay overlaps {check.Kind} region "
                                + $"(overlay={check.OverlayRect}, region={check.RegionRect}, projected={check.OverlayWasProjected}).");

                // The edit already happened. Only the start gate needs confirmation.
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

        // Project in the main window's DPI context.
        // Missing region or monitor yields Rect.Empty.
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
                    .ProjectOverlayRectUsingConfig(region, screenBounds, GetScaleForScreen(targetScreen));
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"ProjectOverlayFromDialogueRegion failed: {ex.Message}");
                return System.Windows.Rect.Empty;
            }
        }

        private Views.OnboardingWindow _setupWindow;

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
            catch { }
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

        private void ForceOcrTranslate()
        {
            if (_isOcrRunning) return;
            if (LoadFirst(ForceOcrTranslate)) return;

            // Forced reads bypass timing checks but still need the start gates
            // to protect CaptureAndMask.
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
                // The key also works from Kaption's own windows,
                // and the area then shows whatever is on the screen there.
                bool gameInFront = ClassifyForegroundWindow(GetForegroundWindow()) == GI_Subtitles.Services.Detection.ForegroundTarget.Game;
                target = CaptureAndMask(notify.Region);
                if (target == null) return;

                frameMat = target.ToMat();
                if (frameMat == null || frameMat.Empty())
                {
                    return;
                }

                _lastOcrTime = DateTime.UtcNow;
                SetWindowPos(new WindowInteropHelper(this).Handle, -1, 0, 0, 0, 0, TopmostNoActivate);
                Services.Diagnostics.RunStats.Default.ReadStarted(Services.Diagnostics.ReadStart.ByPlayer);
                TriggerOcrAsync(frameMat, target, null, gameInFront);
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

        // Both shortcuts freeze the picture before the picker can run a nested message loop.
        private Bitmap QuickSnapshot(Rectangle area)
        {
            if (PanelProvenOutOfReads && DialogueReader is { } reader &&
                (reader is DxgiScreenCapture { IsAvailable: true } dxgi && dxgi.OutputBounds.Contains(area) ||
                 reader is MagnifierScreenCapture && (area == _checkedAreas.Main || area == _checkedAreas.Other)))
            {
                var shot = reader.CaptureRegion(area.X, area.Y, area.Width, area.Height);
                if (shot != null && PanelProvenOutOfReads) return shot;
                shot?.Dispose();
            }

            // ReadCheck explicitly requires the plain screen copy to see the panel.
            // Hide just this HWND without activation or changing the player's z-order.
            const int keep = TopmostNoActivate | 0x0004, hide = 0x0080, show = 0x0040;
            var handle = _mainWindowHandle;
            bool visible = IsVisible && Opacity > 0 && handle != IntPtr.Zero;
            if (visible && SetWindowPos(handle, 0, 0, 0, 0, 0, keep | hide) == 0) return null;
            try
            {
                // The first frame may have been composed before the window went.
                if (visible && (DwmFlush() < 0 || DwmFlush() < 0)) return null;
                return CaptureRegion(area.X, area.Y, area.Width, area.Height);
            }
            finally
            {
                if (visible) SetWindowPos(handle, 0, 0, 0, 0, 0, keep | show);
            }
        }

        /// <summary>Capture the tooltip as the player saw it before moving the mouse to draw the selection.</summary>
        private Bitmap PickQuickTranslateFrame(IntPtr foreground, out System.Drawing.Rectangle selection)
        {
            try
            {
                var rect = Screenshot.Screenshot.PickSnapshot(out var pixels, out var origin, QuickSnapshot);
                return QuickTranslateArea.TryFromPicker(rect, out selection)
                    ? QuickTranslateArea.Crop(pixels, origin, selection) : null;
            }
            finally { RestoreForeground(foreground); }
        }

        private async Task QuickTranslateRegion(bool repeat = false)
        {
            if (_quickTranslateBusy || (DateTime.UtcNow - _lastQuickTranslateUtc).TotalMilliseconds < 300) return;
            if (LoadFirst(() => _ = QuickTranslateRegion(repeat))) return;
            if (!TryGateEngineReady()) return;
            _lastQuickTranslateUtc = DateTime.UtcNow;
            _quickTranslateBusy = true;

            Bitmap target = null;
            OpenCvSharp.Mat frameMat = null;
            try
            {
                // A click in the last popup gave it focus.
                // Closing it returns focus to the game.
                CloseQuickTranslatePopup();
                IntPtr foreground = GetForegroundWindow();
                var glossary = ForegroundItemGlossary(foreground);
                // Item lookups have their own exact phrases
                // and never use another game's pack or cards.
                // While a game switch waits for a restart, the loaded game still has its subtitles.
                if (glossary == null && data?.LoadedMatcherReady != true && !TryGateMatcherReady()) return;
                var masks = _overlayAreaHistory.WithRecent(OverlayScreenAreas(withoutPanel: true),
                    Environment.TickCount64, withoutPanel: true);
                System.Drawing.Rectangle selection;
                QuickTranslateArea.PendingPick pendingPick = null;
                if (repeat && QuickTranslateArea.TryLoad(out selection, glossary?.GameId))
                {
                    target = QuickSnapshot(selection);
                    if (target == null) return;
                }
                else
                {
                    target = PickQuickTranslateFrame(foreground, out selection);
                    if (target == null) return;
                    pendingPick = new(selection, glossary?.GameId);
                }

                // Mask the panels visible at the time of capture,
                // even if they closed during the drag.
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

                pendingPick?.RememberIfRead(lines.Count);
                ShowQuickTranslatePopup(segments, selection, glossary?.Name);
                if (glossary == null) CountQuickTranslation(repeat);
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
                // Removing just one uncertain block could turn
                // a negation into a positive match.
                if (glossary == null && matcher?.LocalExactOnly == true &&
                    ocr?.TextBlocks?.Any(block => !LocalSourceText.IsConfident(block.Score)) == true)
                {
                    Services.Diagnostics.RunStats.Default.QuickTranslated(ocr.TextBlocks.Count, 0, 0);
                    return none;
                }
                var lines = QuickTranslateSegmenter.OrderLines(
                    (ocr?.TextBlocks ?? new List<PaddleOCRSharp.TextBlock>()).Select(ToQuickTranslateLine));
                if (lines.Count == 0)
                {
                    // Keep empty reads visible in support bundles at Info level.
                    Logger.Log.Info($"QuickTranslate: 0 lines read in {frame.Width}x{frame.Height} ({engine.ExecutionProvider}).");
                    Services.Diagnostics.RunStats.Default.QuickTranslated(0, 0, 0);
                    return none;
                }
                var clock = Stopwatch.StartNew();
                IReadOnlyList<QuickTranslateSegment> segments;
                if (glossary != null) segments = glossary.Translate(lines);
                else if (matcher == null) segments = new[] { QuickTranslateSegment.Unmatched(string.Join("\n", lines)) };
                else
                {
                    var probe = QuickTranslateSegmenter.ProbeWith(matcher);
                    segments = QuickTranslateSegmenter.Segment(lines, layers?.Over(probe) ?? probe);
                }
                Logger.Log.Info($"QuickTranslate: {lines.Count} lines → {segments.Count} segments " +
                                $"({segments.Count(s => s.IsMatched)} matched) in {clock.ElapsedMilliseconds} ms");
                Services.Diagnostics.RunStats.Default.QuickTranslated(lines.Count, segments.Count, segments.Count(s => s.IsMatched));
                return (segments, lines);
            }
            catch (Exception ex)
            {
                Services.Diagnostics.RunStats.Default.QuickTranslateFailed();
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

        // Load the overview after showing the translation
        // and discard it if another popup takes over.
        private async Task AttachCharacterOverviewAsync(QuickTranslatePopup popup, IReadOnlyList<string> lines)
        {
            if (popup == null) return;
            try
            {
                string game = GameSwitchPending() ? Game : Config.Get("Game", Game) ?? Game;
                var lookup = _characterLookup;
                var icons = CharacterImageCache.ForGame(game);
                // Disk checks and image decoding stay off the UI thread,
                // which also paces the overlay.
                var found = await Task.Run(async () =>
                {
                    var catalog = await CharacterCatalogService.GetAsync(game).ConfigureAwait(false);
                    if (catalog.IsEmpty) return default;
                    var (record, automatic, skill) = DetectorFor(catalog).ForPopup(lines);
                    if (record == null) return default;
                    var m = CharacterOverviewBuilder.Build(record, catalog, lookup, skill?.Variant);
                    CharacterOverviewBuilder.AddGuide(m, BuildGuides.Cached(m), record, catalog);
                    CharacterIcons.ApplyCached(m, icons);
                    CharacterOverviewViewModel.PrepareVisuals(m);
                    return (model: m, record, automatic, skill, catalog);
                });

                var model = found.model;
                if (model == null || !ReferenceEquals(popup, _quickTranslatePopup) || !popup.IsVisible) return;
                Func<string> plain = () => model.ToPlainText(key => TryFindResource(key) as string);
                QuickTranslateContext Context() => new(model, found.record, lines, found.skill, tentative: !found.automatic);
                // The long build guide is asked for once the player looks at the character, not for every line they translate.
                bool asked = false;
                popup.GuideOpened += () =>
                {
                    if (asked) return;
                    asked = true;
                    _ = AddBuildGuideAsync();
                };
                popup.SetCharacter(new CharacterOverviewView(model), Context(), plain, found.automatic);

                await SwapInAsync(CharacterOverviewViewModel.FetchVisualsAsync(model, icons));

                async Task SwapInAsync(Task<bool> news)
                {
                    if (!await news) return;
                    await Task.Run(() => CharacterOverviewViewModel.PrepareVisuals(model));
                    if (ReferenceEquals(popup, _quickTranslatePopup) && popup.IsVisible)
                        popup.SetCharacter(new CharacterOverviewView(model), Context(), plain);
                }

                async Task AddBuildGuideAsync()
                {
                    try
                    {
                        var guide = BuildGuides.UpdateAsync(model, found.record, found.catalog, icons);
                        await SwapInAsync(guide);
                        if (await guide && ReferenceEquals(popup, _quickTranslatePopup) && popup.IsVisible) await SwapInAsync(CharacterIcons.FetchMissingPicksAsync(model, icons));
                    }
                    catch (Exception ex) { Logger.Log.Warn($"Build guide not shown: {ex.Message}"); }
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

        // A closing popup may still appear in the next captured frame.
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

        // The picker activates itself, so return focus to the game afterwards.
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

        // The worker owns the frame and pooled capture.
        // Record foreground status at capture time.
        private async void TriggerOcrAsync(
            Mat frameToProcess, Bitmap target, Mat binaryBaseline, bool gameInFront)
        {
            IntPtr readWindow = gameInFront ? _foregroundWindow : IntPtr.Zero;
            _isOcrRunning = true;
            _lineClock.ReadStarted(known: binaryBaseline != null);
            int pipelineGeneration = Volatile.Read(ref _ocrPipelineGeneration);
            bool commitBaseline = false;
            bool retryFrame = false;
            string processedFrameHash = string.Empty;
            string detectedText = string.Empty;
            bool rejectedLocalDialogue = false;
            string detectedNpcName = string.Empty;
            DetectedTextResult detectedTextLayout = null;
            bool nothingRead = false;
            bool wasCacheHit = false;
            bool fadedRead = false;
            bool inferenceAttempted = false;
            long readTicks = 0;
            bool readerBusy = false;
            Exception inferenceError = null;
            PaddleOCREngine readEngine = null;
            var cts = new CancellationTokenSource(
                TimeSpan.FromSeconds(OcrInferenceTimeoutSeconds));
            Task read = null;
            try
            {
                read = Task.Run(() =>
                {
                    cts.Token.ThrowIfCancellationRequested();
                    try
                    {
                        if (frameToProcess == null || frameToProcess.Empty())
                        {
                            return;
                        }

                        string bitStr = binaryBaseline != null
                            ? ImageProcessor.HashOfBinary(binaryBaseline)
                            : ImageProcessor.ComputeRobustHash(frameToProcess);
                        processedFrameHash = bitStr;

                        if (BitmapDict.TryGetValue(bitStr, out string cachedOcrText))
                        {
                            wasCacheHit = true;
                            detectedText = cachedOcrText;
                            if (ReadLayouts.TryGetValue(bitStr, out detectedTextLayout)) detectedNpcName = detectedTextLayout.NpcName;
                        }
                        else
                        {
                            // Similar frames can contain different lines.
                            // A fuzzy hit would keep stale cache entries alive.
                            inferenceAttempted = true;
                            readEngine = data.engine;
                            long readStart = Stopwatch.GetTimestamp();
                            long waitStart = readStart;
                            OCRResult ocrResult;
                            while (!readEngine.TryDetectTextFromMat(frameToProcess, out ocrResult, cts.Token))
                            {
                                // Live OCR can skip a busy reader.
                                // Ctrl+1 has only this frame, so it waits.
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

                            // Genshin and Star Rail use accent colours for names.
                            // Zenless uses white for both, so it needs geometry.
                            if (ocrResult.TextBlocks != null && ocrResult.TextBlocks.Count > 0)
                            {
                                var classifier = Services.OCR.Classification.TextBlockClassifierFactory
                                    .Create(Config.Get<string>("Game", "Genshin"));
                                var detectedResult = classifier.Classify(
                                    frameToProcess, ocrResult.TextBlocks).WithoutStrayWords(frameToProcess.Width);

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

                                // A fading line already looks black in the binary frame.
                                // Saving it would hide the transition.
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

                        nothingRead = detectedText.Length <= 1;
                    }
                    catch (Exception ex)
                    {
                        inferenceError = ex;
                    }
                }, cts.Token);
                // A graphics driver can hang without answering the cancellation. Waiting for it would end reading for good.
                await read.WaitAsync(TimeSpan.FromSeconds(OcrInferenceTimeoutSeconds * 2));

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
                                if (readEngine.BusyFor < ReaderBusyLimit)
                                {
                                    _lineClock.ReadFailed();
                                    return;
                                }
                                inferenceError = new TimeoutException("Another read has not let go of the reader.");
                            }

                            bool readFailed = inferenceError != null;
                            if (readFailed)
                            {
                                // Errors after inference must not count against the reader.
                                if (AfterFailedRead(inferenceError, cts.IsCancellationRequested, readTicks == 0 ? readEngine : null))
                                {
                                    _lineClock.ReadFailed();
                                    return;
                                }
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
                                double readMs = Stopwatch.GetElapsedTime(0, readTicks).TotalMilliseconds;
                                Services.Diagnostics.RunStats.Default.Read(readMs);
                                NotePcCheck(Services.Diagnostics.PcCheck.Default.RecordRead(readMs, detectedText.Length > 1));
                            }

                            // Not over and over: a bright scene moving behind one line looks the same.
                            if (!readFailed && binaryBaseline != null && _lateReads < 2 &&
                                (readWindow != IntPtr.Zero && GetForegroundWindow() != readWindow ||
                                 detectedText.Length > 1 && OcrReadEvidence.Replaced(binaryBaseline, _lastBinaryFrame, detectedTextLayout?.DialogueBlocks)))
                            {
                                _lateReads++;
                                _lineClock.ReadFailed();
                                return;
                            }
                            _lateReads = 0;

                            _rejectedLocalDialogue = rejectedLocalDialogue;
                            ocrText = detectedText;
                            if (readFailed) _lineClock.ReadFailed();
                            else
                            {
                                // Until a line of the game shows which window it is, the words may be a private chat's.
                                (_readAwaitingOutcome, _readFromGame, _readWindow) = (true, gameInFront && _playbackWindow is not { Handle: 0 }, readWindow);
                                _lineClock.ReadFinished(detectedText);
                            }
                            _detectedNpcName = NamesOnScreen().Speaker(detectedNpcName, detectedText);
                            _lastDetectedText = detectedTextLayout;
                            _readInFirstArea = binaryBaseline == null || !_areaTurn.Second; // Ctrl+1 always reads the first area
                            // Ctrl+1 has no comparison frame.
                            if (binaryBaseline == null || detectedText.Length < 2) _typingWatch.Reset();
                            else _typingWatch.ReadFinished(binaryBaseline, _lastBinaryFrame, wasCacheHit ? null : detectedTextLayout?.DialogueBlocks);

                            // Check the generation before publishing
                            // so an obsolete task cannot repopulate cleared caches.
                            if (!wasCacheHit && detectedText.Length > 1 &&
                                !string.IsNullOrEmpty(processedFrameHash))
                            {
                                BitmapDict[processedFrameHash] = detectedText;
                                if (detectedTextLayout != null) ReadLayouts[processedFrameHash] = detectedTextLayout;
                            }

                            if (readFailed)
                            {
                                // AfterFailedRead schedules another attempt on the same frame.
                            }
                            else if (detectedText.Length < 2)
                            {
                                int empties = Interlocked.Increment(ref _consecutiveEmptyOcrFrames);
                                _emptyOcrRetryAttempts++;
                                retryFrame = _emptyOcrRetryAttempts <= OcrTriggerGate.EmptyReadRetries;
                                if (retryFrame) _lineClock.ReadFailed(); // the same picture is read again: a line may be in it
                                commitBaseline = !retryFrame;
                                if (binaryBaseline != null) _areaTurn.ReadNothing(settled: commitBaseline);
                                if (commitBaseline) _emptyOcrRetryAttempts = 0;
                                if (empties == EmptyOcrCacheClearThreshold)
                                {
                                    BitmapDict.Clear();
                                    ReadLayouts.Clear();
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

                            if (nothingRead) _predictedContent = null;

                            if (binaryBaseline != null && commitBaseline)
                            {
                                _lastOcrBinaryFrame?.Dispose();
                                _lastOcrBinaryFrame = binaryBaseline;
                                binaryBaseline = null;
                                _baselineRead = (detectedText, detectedNpcName, detectedTextLayout);
                                _ocrGate.NotifyBaselineCommitted();
                                _nextOcrAttemptUtc = DateTime.MinValue;
                            }
                            else if (retryFrame)
                            {
                                // A fading line is read again at the next interval:
                                // the next line may be fading in.
                                _nextOcrAttemptUtc = fadedRead ? DateTime.MinValue : DateTime.UtcNow + OcrTriggerGate.EmptyReadPause;
                                Logger.Log.Debug("OCR returned no usable text; scheduling a same-frame retry.");
                            }
                        }

                        UpdateWindowPosition();

                        // Translating immediately saves up to one UI tick (200 ms).
                        UpdateText(null, null);
                        FollowGameLine();
                        HideForcedLineLater();
                    }
                    catch (Exception ex)
                    {
                        Logger.Log.Error(ex);
                    }
                });
            }
            catch (TimeoutException ex) // the read may finish before this runs: it still took too long
            {
                lock (_ocrPipelineStateLock)
                {
                    if (pipelineGeneration == Volatile.Read(ref _ocrPipelineGeneration))
                    {
                        AfterFailedRead(ex, cancelled: true, readEngine);
                        _lineClock.ReadFailed();
                    }
                }
            }
            catch (OperationCanceledException ex)
            {
                // A thread pool timeout before work starts says nothing about reader health.
                lock (_ocrPipelineStateLock)
                {
                    if (pipelineGeneration == Volatile.Read(ref _ocrPipelineGeneration))
                    {
                        AfterFailedRead(ex, cancelled: true, engine: null);
                        _lineClock.ReadFailed();
                    }
                }
            }
            catch (Exception ex)
            {
                if (!App.TryHandleFileBlock(ex)) Logger.Log.Error($"Unexpected OCR pipeline failure: {ex}");
            }
            finally
            {
                _isOcrRunning = false;
                // A read that hangs still holds its pictures.
                if (read is { IsCompleted: false }) _ = read.ContinueWith(_ => Release(), TaskScheduler.Default);
                else Release();
            }

            void Release()
            {
                frameToProcess?.Dispose();
                binaryBaseline?.Dispose();
                // Return the pooled capture exactly once, including on failure.
                ReleaseCapturedBitmap(target);
                cts.Dispose();
            }
        }

        private void Window_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                return;
            }

            bool wasInDragFixMode = _inRuntimeOverlapDragMode;
            if (wasInDragFixMode && _overlapAlertOverlay?.IsShown == true)
            {
                // Remove the full-screen diagnostic window during the drag.
                // A drop inside the region restores it.
                _overlapAlertOverlay.Hide();
            }

            DragPanel(e);

            if (wasInDragFixMode)
            {
                CheckRuntimeOverlapAndApply();
            }
        }

        // Save offsets on drop only. Saving on LocationChanged
        // would also capture automatic layout changes.
        private void PersistManualPadAfterDrag()
        {
            try
            {
                if (notify?.Region == null || notify.Region.Length < 4) return;
                if (!int.TryParse(notify.Region[0], out _)) return;
                if (!int.TryParse(notify.Region[1], out int regionY)) return;
                if (!int.TryParse(notify.Region[2], out int regionW)) return;

                // Pad and Top are in DIPs.
                // Convert the region's screen pixels before subtracting.
                double scale = PanelScale;
                double top = Top + _shadeRoom, height = (ActualHeight > 0 ? ActualHeight : Height) - 2 * _shadeRoom;
                double left = Left;
                if (_fitPlace is { } card)
                {
                    top = Top + card.Top - OverlayStyle.WindowMargin;
                    height = card.Height + 2 * OverlayStyle.WindowMargin;
                    left += card.Left + (card.Width - Width) / 2;
                }
                int newPadV = OverlayPlacement.PadFor(top, height, regionY / scale, _referenceWindowHeight);

                // Use the same centre as layout (game window in automatic mode,
                // monitor otherwise) to prevent a jump.
                int newPadH = Config.GetPadHorizontal(0);
                if (PanelScreen() is var (_, screenScale, centre))
                    newPadH = OverlayPlacement.HorizontalPadFor(left, centre, regionW / screenScale + 2 * StageSide);

                Config.Set("Pad", new int[] { newPadV, newPadH });
                Logger.Log.Info($"Overlay drag: saved new Pad = [{newPadV},{newPadH}] (top={this.Top}, left={this.Left}).");
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"PersistManualPadAfterDrag: {ex.Message}");
            }
        }

        public void SwitchIcon(string iconName)
        {
            notify?.SetTrayState(iconName != null && iconName.Contains("running", StringComparison.OrdinalIgnoreCase)
                ? Core.UI.TrayState.Translating : Core.UI.TrayState.Idle);
        }

        private const int WM_HOTKEY = 0x0312;
        private const int WM_DISPLAYCHANGE = 0x007E, WM_POWERBROADCAST = 0x0218, PBT_APMRESUMEAUTOMATIC = 0x12;

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_MOUSEACTIVATE)
            {
                handled = true;
                return new IntPtr(MA_NOACTIVATE);
            }
            if (msg == WM_NCHITTEST) LetClicksThrough(new System.Drawing.Point((short)(long)lParam, (short)((long)lParam >> 16)));
            if (msg == WM_DISPLAYCHANGE || (msg == WM_POWERBROADCAST && wParam == PBT_APMRESUMEAUTOMATIC))
            {
                RetryFastCapture();
                ResetPanelReader();
            }
            if (msg == 0x02E0 /* WM_DPICHANGED */ && _magnifierHelper != null) ResetPanelReader();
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
                    // A stop by accident looks like a broken app:
                    // the card says what the key did.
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
                    // Showing the frame must leave click-through unchanged
                    // so players can still drag the panel.
                    notify.ShowRegionOverlay();
                    RequestHint(HintRequest.Sheet);
                    handled = true;
                }
                else if (wParam.ToInt32() == HOTKEY_ID_5)
                {
                    // Forced reads still require a live session.
                    if (TryGateOcrStart(PressAgain(HOTKEY_ID_5)))
                        ForceOcrTranslate();
                    handled = true;
                }
                else if (wParam.ToInt32() == HOTKEY_ID_6)
                {
                    // The one-shot handler guards concurrent requests
                    // and handles its own errors.
                    if (TryGateSession(PressAgain(HOTKEY_ID_6)))
                        _ = QuickTranslateRegion();
                    handled = true;
                }
                else if (wParam.ToInt32() == HOTKEY_ID_7)
                {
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

        public static double GetScaleForScreen(Screen screen)
        {
            System.Drawing.Point screenCenter = new System.Drawing.Point(
                screen.Bounds.Left + screen.Bounds.Width / 2,
                screen.Bounds.Top + screen.Bounds.Height / 2
            );

            IntPtr monitorHandle = NativeMethods.MonitorFromPoint(screenCenter, 2); // MONITOR_DEFAULTTONEAREST

            uint dpiX, dpiY;
            NativeMethods.GetDpiForMonitor(monitorHandle, NativeMethods.MonitorDpiType.EffectiveDpi, out dpiX, out dpiY);

            return dpiX / 96.0;
        }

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
                    // Wait for startup sync to avoid duplicate downloads
                    // and competing manifest writes.
                    var primary = App.InitialSyncTask;
                    if (primary != null)
                    {
                        try { await primary.ConfigureAwait(false); }
                        catch { /* App.KickOffInitialDictionarySync already logged */ }
                    }
                    else
                    {
                        // Sign-in may have completed after startup.
                        // Give layout one second before starting the missing sync.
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

                        _ = GI_Subtitles.Services.Community.CommunitySync.SyncAsync(
                            license.CurrentActivation?.DeviceSessionJwt, Game, OutputLanguage, ct);
                        var result = await sync.SyncAsync(Game, OutputLanguage, ct).ConfigureAwait(false);
                        Logger.Log.Info(
                            $"DictionarySync (fallback): done — downloaded={result.Downloaded} " +
                            $"upToDate={result.UpToDate} skipped={result.Skipped} failed={result.Failed}");
                        foreach (var msg in result.Messages)
                            Logger.Log.Info($"DictionarySync: {msg}");
                    }

                    // A fresh install can lack both a cached pack
                    // and an available download for this tier.
                    await CheckTargetLanguageAvailabilityAsync(ct).ConfigureAwait(false);

                    await CheckUpstreamGameDataAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    // The service handles network errors.
                    // Unexpected failures still need reporting.
                    Logger.Log.Warn($"DictionarySync: unexpected failure: {ex.Message}");
                }
            });
        }

        // Warn once per run after sync,
        // only if this language has neither a local pack nor an eligible download.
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

                // Dictionary lookups and the dialog belong on the dispatcher.
                await Dispatcher.InvokeAsync(() =>
                {
                    // Check and set on the UI thread
                    // because two workers can pass the earlier guard together.
                    if (_missingPackWarned || LocalSubtitlePair.Selected(Game, InputLanguage) != null) return;
                    string message = GI_Subtitles.Services.Translation.DictionaryInventoryService.ExplainMissingPack(
                        scan, Game, OutputLanguage, isSignedIn, scan.RemoteQueryOk);
                    if (string.IsNullOrEmpty(message)) return; // pack present or on the way
                    _missingPackWarned = true;

                    var wpfApp = System.Windows.Application.Current;
                    GI_Subtitles.Views.ModernDialog.Warn(
                        owner: wpfApp?.MainWindow == this ? this : null,
                        title: LocalizedString("Dialog_PackMissing_Title", "Translation pack missing"),
                        body: message,
                        details: LocalizedString("Dialog_PackMissing_Details", "You can change the target language under Subtitles."));
                });
            }
            catch (OperationCanceledException) { /* window closing */ }
            catch (Exception ex)
            {
                Logger.Log.Warn($"CheckTargetLanguageAvailability failed: {ex.Message}");
            }
        }

        private bool _missingPackWarned;

        private Services.Detection.PlaybackWindow _playbackWindow;
        private bool _gameGateBypassedThisSession => _playbackWindow != null && OCRTimer.IsEnabled;
        private readonly HashSet<uint> _knownGameProcessIds = new HashSet<uint>();

        // Consent covers only the current overlap. Changing either rectangle invalidates it.
        private bool _overlapOverrideAccepted;

        private OverlapAlertOverlay _overlapAlertOverlay;

        private bool _inRuntimeOverlapDragMode;

        private System.Windows.Media.Brush _subtitleBgBeforeOverlap;

        private string _subtitleTextBeforeOverlap;
        private string _headerTextBeforeOverlap;
        private System.Windows.Visibility _headerVisibilityBeforeOverlap;
        private System.Windows.Visibility _subtitleTextVisibilityBeforeOverlap;
        private System.Windows.Visibility _subtitleBgVisibilityBeforeOverlap;
        // Zero between lines. Restore it after the drag hint.
        private double _subtitleBgOpacityBeforeOverlap = 1;
        private double _opacityBeforeOverlap = 1.0;
        private double _subtitleMinWidthBeforeOverlap;
        private double _subtitleMinHeightBeforeOverlap;

        // The service throttles upstream checks to once every six hours across launches.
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

                // One refreshed file invalidates the merged cache.
                // Reload while translation continues.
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

        private bool _gameDataUpdateChecked;

        // Six hours catches releases during all-day sessions without frequent feed requests.
        private const double UpdateCheckIntervalHours = 6.0;

        private void StartBackgroundUpdateCheck()
        {
            _updateCheckCts?.Cancel();
            _updateCheckCts = new CancellationTokenSource();
            var ct = _updateCheckCts.Token;

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                    if (!GI_Subtitles.Services.Update.UpdateService.JustFoundCurrent)
                        await RunSingleUpdateProbeAsync(ct).ConfigureAwait(false);

                    var interval = TimeSpan.FromHours(UpdateCheckIntervalHours);
                    while (!ct.IsCancellationRequested)
                    {
                        await Task.Delay(interval, ct).ConfigureAwait(false);
                        await RunSingleUpdateProbeAsync(ct).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    // Network errors are already handled.
                    // Log unexpected failures without interrupting play.
                    Logger.Log.Warn($"Background update check failed: {ex.Message}");
                }
            });
        }

        // Prevent a slow update probe from overlapping the next tick.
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
                    // BeginInvoke lets the worker finish even if OCR
                    // or a dialog is keeping the dispatcher busy.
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

            // Honour the player's 24-hour skip.
            if (!_updateService.ShouldNag(result))
            {
                Logger.Log.Info($"Update {result.Info.Version} is available but user skipped within 24h.");
                return;
            }

            // The Settings banner persists. Avoid repeating the balloon for the same version.
            if (string.Equals(_lastNotifiedUpdateVersion, result.Info?.Version, StringComparison.Ordinal))
            {
                Logger.Log.Info($"Update {result.Info.Version} already surfaced — skipping re-notify.");
                return;
            }
            _lastNotifiedUpdateVersion = result.Info?.Version;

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

            if (data != null)
            {
                data.ShowUpdateBanner(
                    result.Info.Version,
                    result.Info.ReleaseNotesUrl,
                    onInstall: () => { _ = BeginUpdateInstall(result); },
                    onWhatsNew: () => ShowReleaseNotesAsync(result),
                    onRemindLater: () =>
                    {
                        _updateService.RememberSkipped(result);
                        data.HideUpdateBanner();
                    });
            }
        }

        // Reset on “Remind me later” so a long session can notify again after 24 hours.
        private string _lastNotifiedUpdateVersion;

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

            GI_Subtitles.Views.ModernDialog.Info(
                owner: this,
                title: string.Format(
                    LocalizedString("Update_WhatsNew_Title_Format", "Kaption {0} — What's new"),
                    result.Info.Version),
                body: notes);
        }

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

                // Velopack waits for this process to exit
                // before replacing files and relaunching Kaption.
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

        // The recording preference applies only to subtitles.
        // Other overlays still request capture exclusion.
        internal void ApplyCaptureVisibility()
        {
            ResetPanelReader();
            _manualDrop = false;
            ApplyWindowsHiding();
            ApplyDuplicationExclusion();
            SettlePanel();
        }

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
            // Frames already in flight can show the overlay
            // even after Windows accepts exclusion.
            if (answer == WindowsHideAnswer.Hidden && _windowsHideAnswer != WindowsHideAnswer.Hidden)
                _maskWhileHidingSettlesUntil = Environment.TickCount64 + CaptureVisibility.HideSettleMs;
            _showInRecordings = show;
            _windowsHideAnswer = answer;
            Logger.Log.Info($"Subtitles in recordings: {CaptureVisibility.Status(show, answer)} (setting {(show ? "on" : "off")}, Windows: {answer}).");
        }

        // Even when the panel is proven absent, keep masking the other windows.
        private bool OverlayCanBeInFrame =>
            // Over game text, only a successful read check can exempt the panel from masking.
            _readProof.Wanted
            || CaptureVisibility.MasksOverlay(_showInRecordings, _windowsHideAnswer, DialogueReader is DxgiScreenCapture)
            || Environment.TickCount64 < _maskWhileHidingSettlesUntil;

        private bool ChatCanBeInFrame(bool throughCaptureBackend) =>
            _chatPanel?.HasVisibleHost == true &&
            (_playerChat?.CanBeInFrame(throughCaptureBackend && DialogueReader is DxgiScreenCapture) ?? true);

        private void AddChatAreas(List<System.Drawing.Rectangle> areas, bool throughCaptureBackend)
        {
            if (_chatPanel is not { } panel) return;
            if (ChatCanBeInFrame(throughCaptureBackend) && panel.HostBounds is { Width: > 0, Height: > 0 } chat)
            {
                // Classification needs the UI thread.
                // Other readers must mask the host unless the known game still has focus.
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

        // Decide per window. Proof that the reader excludes
        // subtitles says nothing about the hint card.
        private IReadOnlyList<System.Drawing.Rectangle> OwnAreasInFrame()
        {
            if (OverlayCanBeInFrame) return OverlayScreenAreas(throughCaptureBackend: true);
            var hints = HintAreasInFrame();
            if (!ChatNeedsMask) return hints;
            var areas = new List<System.Drawing.Rectangle>(hints);
            AddChatAreas(areas, true);
            return areas;
        }

        internal CaptureStatus CaptureStatus => _showInRecordings && _outOfDuplication
            ? CaptureStatus.HiddenWindowsRefused : CaptureVisibility.Status(_showInRecordings, _windowsHideAnswer);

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
