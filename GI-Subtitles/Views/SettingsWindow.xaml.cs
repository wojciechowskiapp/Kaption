using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.IO;
using System.Threading.Tasks;
using static System.Windows.Forms.VisualStyles.VisualStyleElement.Window;
using System.Net.Http;
using System.Windows.Forms;
using static System.Windows.Forms.VisualStyles.VisualStyleElement.StartPanel;
using System.Collections.ObjectModel;
using PaddleOCRSharp;
using System.Drawing;
using System.Threading;
using System.Windows.Markup;
using System.Collections;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Core.Input;
using GI_Subtitles.Core.UI;
using GI_Subtitles.Models;
using GI_Subtitles.Services.Data;
using GI_Subtitles.Services.Rendering;
using GI_Subtitles.Services.Security;
using GI_Subtitles.Services.Translation;
using GI_Subtitles.Common;
using GI_Subtitles.Core.Logging;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.OCR;
using GI_Subtitles.Services.Startup;
using GI_Subtitles.Services.Usage;
using static GI_Subtitles.Core.Config.Config;
// Explicit alias: PaddleOCRSharp also exports a `Logger`, so a bare `Logger` is ambiguous here.
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    /// <summary>
    /// SettingsWindow.xaml interaction logic
    /// </summary>
    public partial class SettingsWindow : Window
    {
        string Game = Config.Get<string>("Game") ?? "Genshin";
        // Read the OCR source language from config (persisted by the Dashboard's
        // InputLanguageCombo). Default "EN" — the English PaddleOCR model is the
        // one every build ships by default.
        string InputLanguage = Config.Get("Input", "EN") ?? "EN";
        // Read the translation-target language from config (persisted by the
        // Dashboard's OutputLanguageCombo). Default "PL" matches the Polish
        // localisation that's the headline target for v2.0.
        string OutputLanguage = Config.Get("Output", "PL") ?? "PL";
        string OutputLanguage2 = null;
        private const int MaxRetries = 1; // Maximum number of retries
        // Net8 migration: SocketsHttpHandler with PooledConnectionLifetime +
        // HTTP/2 multiplexing + Brotli. Same rationale as KaptionApiClient.
        private static readonly HttpClient client = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate | System.Net.DecompressionMethods.Brotli,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            EnableMultipleHttp2Connections = true,
        }) { Timeout = TimeSpan.FromSeconds(30) };
        public Dictionary<string, string> contentDict = new Dictionary<string, string>();

        // File protection: machine-bound AES-256 encryption for proprietary data.
        // The factory chooses between the legacy embedded-AppSecret service and
        // the server-issued-key service per Config["UseServerFileProtectionKey"]
        // — see FileProtectionFactory for the selection rules.
        private readonly IFileProtectionService _protectionService = FileProtectionFactory.Create();
        private readonly FileProtectionHelper _protectionHelper;

        readonly Dictionary<string, string> OutputLanguages = new Dictionary<string, string>() { { "简体中文", "CHS" }, { "English", "EN" }, { "日本語", "JP" }, { "繁體中文", "CHT" }, { "Deutsch", "DE" }, { "Español", "ES" }, { "Français", "FR" }, { "Bahasa Indonesia", "ID" }, { "한국어", "KR" }, { "Português", "PT" }, { "Русский", "RU" }, { "ไทย", "TH" }, { "Tiếng Việt", "VI" }, { "Polski", "PL" } };
        readonly Dictionary<string, string> InputLanguages = new Dictionary<string, string>()
            {
                { "简体中文", "CHS"},
                { "English", "EN"},
                { "日本語", "JP"}
            };
        // Display name → canonical Config["Game"] tag, derived from
        // GameRegionProfile so it can't drift from the region/pacing registry
        // the way the hardcoded copy did.
        //
        // NOTE: this currently has no callers anywhere in the solution — it
        // survives only because it's cheap and matches the InputLanguages /
        // OutputLanguages fields next to it. If it's still unused the next time
        // someone works in this file, delete it.
        readonly Dictionary<string, string> GameDict =
            Services.Detection.GameRegionProfile.RegisteredProfiles
                .ToDictionary(p => p.DisplayName ?? p.GameId, p => p.GameId);
        readonly Stopwatch sw = new Stopwatch();
        readonly static string dataDir = Services.Data.GameDataPaths.Root;
        readonly string outpath = Path.Combine(dataDir, "out");
        public PaddleOCREngine engine;
        private readonly object _engineLoadLock = new object();
        double Scale = 1;
        INotifyIcon notifyIcon;
        private readonly string _version;
        // Windows API functions for registering and unregistering hotkeys
        [DllImport("user32.dll")]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll")]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        // Hotkey constants
        private const int HOTKEY_ID_1 = 9000;
        private const int HOTKEY_ID_2 = 9001;
        private const int HOTKEY_ID_3 = 9002;
        private const int HOTKEY_ID_4 = 9003;

        private const uint MOD_NONE = 0x0000;
        private const uint MOD_ALT = 0x0001;
        private const uint MOD_CTRL = 0x0002;
        private const uint MOD_SHIFT = 0x0004;
        private const uint MOD_NOREPEAT = 0x4000;

        private IntPtr _windowHandle;
        private HotkeySettings _loadedHotkeys;
        private ObservableCollection<HotkeyViewModel> _hotkeys;
        private bool REAL_CLOSE = false;
        public OptimizedMatcher Matcher;
        internal bool IsMatcherReady => Matcher?.Loaded == true && Matcher.EntryCount > 0 && !LocalReaderMismatch;
        private bool _translationRestartPending;

        private void MarkTranslationRestartPending()
        {
            _translationRestartPending = true;
            if (IsOcrRunning?.Invoke() == true)
                OnToggleOCR?.Invoke();

            if (OutputLangRestartHint != null)
            {
                OutputLangRestartHint.Text = L("Dash_Status_RestartRequired", "Selected — restart required");
                OutputLangRestartHint.Visibility = Visibility.Visible;
            }
            UpdateDashboardStatus();
        }

        public Services.Translation.IGameDialogueContext ContextEngine;
        // Used to suppress initial UILangSelector SelectionChanged events triggered by XAML default selection
        private bool _uiLangInitialized = false;

        // Dashboard action delegates — MainWindow subscribes to these
        public Action OnToggleOCR;
        public Action OnSelectRegion;
        public Action OnShowRegion;
        public Action OnToggleSubtitles;
        public Action OnOpenSetupWizard;
        /// <summary>Invoked after code paths that change the capture region
        /// via Config.Set (auto-detect, wizard completion). MainWindow wires
        /// this to clear the overlap session-override and surface a warning
        /// dialog if the new region overlaps the overlay position. Nullable
        /// because callers in pre-MainWindow startup paths may fire before
        /// the delegate is wired.</summary>
        public Action OnCaptureRegionUserChanged;

        /// <summary>Invoked after the user commits a value that changes the
        /// subtitle overlay's size or vertical position — MaxOverlayHeight,
        /// MaxOverlayWidth, Pad (vertical/horizontal). MainWindow wires this
        /// to the overlap validator so editing the overlay into a region
        /// surfaces the same warning as editing the region itself. Fires on
        /// LostFocus (not on slider-drag ticks) so sliders don't spam the
        /// dialog during drag.</summary>
        public Action OnOverlaySizeUserChanged;
        // Dashboard state queries — MainWindow sets these
        public Func<bool> IsOcrRunning;
        /// <summary>The game watcher's last probe: null before the first one.</summary>
        public Func<bool?> IsGameRunning;
        public Func<bool> IsSubtitleVisible;
        public Func<bool> IsEngineReady;

        /// <summary>Invoked by the Dashboard when the user clicks "Retry" on the
        /// engine-load failure banner. The handler (wired in MainWindow) reruns
        /// the background engine init with the existing Config settings. If
        /// <c>forceCpu</c> is <c>true</c> it first flips <c>UseGpuOcr=false</c>
        /// so a broken DirectML install doesn't re-fail the same way.</summary>
        public Action<bool> OnRetryEngineLoad;

        // ── Engine status (L vs R design) ─────────────────────
        // Engine init happens on a background Task.Run kicked off from
        // MainWindow_Loaded. The Dashboard + overlay both need to know where
        // it's at: amber "Loading" while the ONNX sessions spin up, green
        // "Ready" once inference is live, red "Failed" on a DirectML/model
        // error. The flag is backed by a volatile int (enum-int round-trip
        // is lossless; C# rejects enum-typed volatile) so cross-thread reads
        // see the current value without a lock.
        public enum EngineStatus
        {
            /// <summary>Background init still running. The Start button stays
            /// disabled and the Dashboard shows an amber "Loading…" pill.</summary>
            Loading,
            /// <summary>Engine's InferenceSessions are live and OCR can run.</summary>
            Ready,
            /// <summary>Init threw — DirectML missing, model file corrupt, etc.
            /// Dashboard shows a retry/CPU-fallback banner and Start stays
            /// blocked by <see cref="MainWindow.TryGateEngineReady"/>.</summary>
            Failed,
        }

        private volatile int _engineStatus = (int)EngineStatus.Loading;

        /// <summary>Current engine-init progress state. Safe to read from any
        /// thread.</summary>
        public EngineStatus Engine => (EngineStatus)_engineStatus;

        /// <summary>Last exception thrown by engine init. Populated only when
        /// <see cref="Engine"/> is <see cref="EngineStatus.Failed"/>; read by
        /// the Dashboard banner to surface a short technical-details line.
        /// Volatile via the enclosing property lock isn't needed here — the
        /// event fires AFTER the field is assigned, and subscribers run on
        /// the UI thread (<see cref="SetEngineStatus"/> marshals).</summary>
        public Exception LastEngineError { get; private set; }

        /// <summary>Fires on the UI thread whenever <see cref="Engine"/>
        /// changes. MainWindow subscribes to flip the overlay loading hint;
        /// SettingsWindow handles it internally to refresh the Dashboard.</summary>
        public event EventHandler EngineStatusChanged;

        /// <summary>Transition the engine status and marshal the event to
        /// the UI thread. No-op when the new value matches the current one
        /// so subscribers don't redraw on idempotent writes. The exception
        /// argument is retained for the Failed state and cleared otherwise
        /// — subscribers never see a stale error on a successful retry.</summary>
        public void SetEngineStatus(EngineStatus next, Exception error = null)
        {
            int prev = System.Threading.Interlocked.Exchange(ref _engineStatus, (int)next);
            LastEngineError = next == EngineStatus.Failed ? error : null;
            if (prev == (int)next) return;

            void Fire() { try { EngineStatusChanged?.Invoke(this, EventArgs.Empty); } catch { /* subscriber bug — not ours */ } }
            if (Dispatcher.CheckAccess()) Fire();
            else try { Dispatcher.BeginInvoke(new Action(Fire)); } catch (Exception ex) { Logger.Log.Warn($"EngineStatusChanged marshal failed: {ex.Message}"); }
        }

        /// <summary>
        /// Capture-region size for OCR warm-up, or null when no region is set
        /// yet. DirectML compiles a fast path for only the first input shape a
        /// session runs, so warming the shape this region actually produces is
        /// what decides whether every later frame takes the fast or the slow
        /// path (a DirectML shape bug).
        /// </summary>
        private static OpenCvSharp.Size? GetConfiguredCaptureSize()
        {
            try
            {
                string[] region = Config.Get<string>("Region", "")?.Split(',');
                if (region == null || region.Length < 4) return null;
                if (!int.TryParse(region[2], out int w) || w <= 0) return null;
                if (!int.TryParse(region[3], out int h) || h <= 0) return null;
                return new OpenCvSharp.Size(w, h);
            }
            catch (Exception ex) when (!AppControlBlock.TryMatch(ex, out _))
            {
                Logger.Log.Warn($"Could not read capture region for OCR warm-up: {ex.Message}");
                return null;
            }
        }

        public SettingsWindow(string version, INotifyIcon notify, double scale = 1)
        {
            _protectionHelper = new FileProtectionHelper(_protectionService);
            _reloader = new TranslationReloader(RunReloadAsync);
            _version = version;
            InitializeComponent();
            InitGamePickers();
            RefreshPlayerChatPrivacy();
            Activated += (_, __) => RefreshPlayerChatPrivacy();
            // Keep the Dashboard reactive to the initial dictionary sync kicked
            // off from App.OnStartup. While it's running the Start button shows
            // a "Downloading translations…" status and stays disabled; the moment
            // the task finishes the button flips back to "Start". We also run
            // UpdateDashboardStatus once at Loaded: the initial Idle→Downloading
            // status change was fired by App.OnStartup BEFORE this window existed,
            // so the subscription alone would miss the very first render. The
            // explicit Loaded call closes that gap. Loaded is a non-reentrant
            // routed event on a single Window instance, so no unsubscribe dance
            // is needed.
            App.StartupStatusChanged += OnAppStartupStatusChanged;
            // A restart request raised while a game was in front shows on the Start card, and its dialog opens the
            // first time a Kaption window is in front again.
            AppRestartPrompt.Router.Changed += OnRestartRequestChanged;
            Activated += OnActivatedOwedRestartPrompt;
            // Local engine-status event — SettingsWindow is both publisher
            // and subscriber so the Dashboard pill flips the moment the
            // background Task.Run in MainWindow completes/fails.
            EngineStatusChanged += OnEngineStatusChanged;
            Loaded += (_, __) =>
            {
                try
                {
                    UpdateDashboardStatus();
                    UpdateDashboardRegionInfo();
                    TryReloadAfterStartupUpdate();
                }
                catch (Exception ex) { Logger.Log.Warn($"Initial Dashboard refresh failed: {ex.Message}"); }
            };
            Scale = scale;
            // Load UI language from config (Polish or English)
            // Normalized: a profile that still says zh-CN or ja-JP (ConfigMigrations v5 not yet run) reads as English.
            string uiLang = GI_Subtitles.Views.Shell.UiLanguage.Normalize(Config.Get("UILang", "en-US"));
            ApplyLanguage(uiLang);

            // Sync UI language selector without triggering extra logic
            try
            {
                UILangSelector.SelectionChanged -= UILangSelector_SelectionChanged;
                var uiItem = UILangSelector.Items.Cast<ComboBoxItem>()
                    .FirstOrDefault(i => i.Tag is string tag && tag == uiLang);
                if (uiItem != null)
                {
                    // This may raise SelectionChanged again, but we will suppress it via _uiLangInitialized flag
                    UILangSelector.SelectedItem = uiItem;
                }
                UILangSelector.SelectionChanged += UILangSelector_SelectionChanged;
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"Failed to sync UI language selector: {ex.Message}");
            }

            // Seed the visible Appearance-tab dropdown with the saved culture. Handler
            // still early-outs on !_uiLangInitialized, but setting SelectedItem before
            // the flag flips keeps the UI visibly in-sync from first paint and matches
            // the hidden UILangSelector's initialization path.
            try
            {
                if (UILangCombo != null)
                {
                    UILangCombo.SelectionChanged -= UILangCombo_SelectionChanged;
                    var comboItem = UILangCombo.Items.Cast<ComboBoxItem>()
                        .FirstOrDefault(i => i.Tag is string tag && tag == uiLang);
                    if (comboItem != null)
                    {
                        UILangCombo.SelectedItem = comboItem;
                    }
                    UILangCombo.SelectionChanged += UILangCombo_SelectionChanged;
                }
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"Failed to sync UI language combo: {ex.Message}");
            }
            // From this point on, UILangSelector_SelectionChanged should start updating config
            _uiLangInitialized = true;

            // Initialize window title with current language and version
            UpdateWindowTitle();
            // Refresh prediction stats on Dashboard every 3 seconds
            var statsTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(3)
            };
            statsTimer.Tick += (s, args) =>
            {
                if (DashPredictionStatus != null && ContextEngine?.IsLoaded == true)
                {
                    DashPredictionStatus.Text = ContextEngine.GetStats();
                    DashPredictionStatus.Foreground = new SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(0x05, 0x96, 0x69));
                }
            };
            statsTimer.Start();

            GameSelector.SelectionChanged += OnGameSelectorChanged;
            InputSelector.SelectionChanged += OnInputSelectorChanged;
            // OutputSelector uses multi-select with explicit confirm, handled by OutputSelector_SelectionChanged + OutputConfirmButton_Click
            OutputSelector.SelectionChanged += OutputSelector_SelectionChanged;
            Dictionary<string, string> InputNames = InputLanguages.ToDictionary(x => x.Value, x => x.Key);
            Dictionary<string, string> OutputNames = OutputLanguages.ToDictionary(x => x.Value, x => x.Key);
            var item = GameSelector.Items.Cast<ComboBoxItem>().FirstOrDefault(i => i.Tag?.ToString() == Game);
            if (item != null)
            {
                GameSelector.SelectedItem = item;
            }
            // Seed the visible input/output language combos from saved config.
            // Detach handlers first so the programmatic SelectedItem assignments
            // don't look like user-initiated changes (which would flip the
            // "Restart to apply" hint on first paint).
            try
            {
                if (InputLanguageCombo != null)
                {
                    InputLanguageCombo.SelectionChanged -= InputLanguageCombo_SelectionChanged;
                    var inputItem = InputLanguageCombo.Items.Cast<ComboBoxItem>()
                        .FirstOrDefault(i => string.Equals(i.Tag?.ToString(), InputLanguage, StringComparison.OrdinalIgnoreCase));
                    if (inputItem != null)
                        InputLanguageCombo.SelectedItem = inputItem;
                    InputLanguageCombo.SelectionChanged += InputLanguageCombo_SelectionChanged;
                }
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"Failed to init InputLanguageCombo: {ex.Message}");
            }
            try
            {
                if (OutputLanguageCombo != null)
                {
                    OutputLanguageCombo.SelectionChanged -= OutputLanguageCombo_SelectionChanged;
                    var outputItem = OutputLanguageCombo.Items.Cast<ComboBoxItem>()
                        .FirstOrDefault(i => string.Equals(i.Tag?.ToString(), OutputLanguage, StringComparison.OrdinalIgnoreCase));
                    if (outputItem != null)
                        OutputLanguageCombo.SelectedItem = outputItem;
                    OutputLanguageCombo.SelectionChanged += OutputLanguageCombo_SelectionChanged;
                    UpdateTranslationDirectionText(OutputLanguage);
                }
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"Failed to init OutputLanguageCombo: {ex.Message}");
            }
            item = InputSelector.Items.Cast<ComboBoxItem>().FirstOrDefault(i => i.Content.ToString() == InputNames[InputLanguage]);
            if (item != null)
            {
                InputSelector.SelectedItem = item;
            }
            // Initialize output language selection (support up to 2 outputs)
            var outputItems = OutputSelector.Items.Cast<ListBoxItem>().ToList();
            if (OutputNames.TryGetValue(OutputLanguage, out var primaryName))
            {
                var primaryItem = outputItems.FirstOrDefault(i => i.Content.ToString() == primaryName);
                if (primaryItem != null)
                {
                    primaryItem.IsSelected = true;
                }
            }
            if (!string.IsNullOrEmpty(OutputLanguage2) && OutputNames.TryGetValue(OutputLanguage2, out var secondName))
            {
                var secondItem = outputItems.FirstOrDefault(i => i.Content.ToString() == secondName);
                if (secondItem != null)
                {
                    secondItem.IsSelected = true;
                }
            }
            DisplayLocalFileDates();
            // Net10 (SYSLIB0014): ServicePointManager.SecurityProtocol setting
            // no longer affects HttpClient on net5+. Removed. TLS 1.2+ is the
            // default negotiation on net8/net10 SocketsHttpHandler + Windows
            // Schannel. Keeping the old line was a no-op at best, and net10
            // started flagging it as obsolete.
            //
            // A review fix: previously `ServerCertificateValidationCallback += (...) => true;`
            // which disabled TLS validation process-wide. That MITM'd every subsequent
            // KaptionApiClient/UpdateService/R2 call once SettingsWindow was constructed.
            // Removed. If any legacy feature needs a self-signed mirror, scope the
            // exception to a single HttpClientHandler bound to that hostname.
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/58.0.3029.110 Safari/537.3");
            if (contentDict.Count > 100)
            {
                Status.Content = $"Loaded {contentDict.Count} key-values";
            }
            if (!Directory.Exists(Path.Combine(dataDir, Game)))
            {
                Directory.CreateDirectory(Path.Combine(dataDir, Game));
            }
            notifyIcon = notify;
            DataContext = this;

            // Initialize hotkey list
            InitializeHotkeys();
            Logger.Log.Debug("InitializeHotkeys");

            // Fire-and-forget: fetch admin announcements and render banners
            // at the top of the Dashboard. Non-critical — failures are
            // swallowed silently; the user still has a working Dashboard.
            _ = LoadAnnouncementsAsync();
            // Bind button events. saveButton is kept in the tree (x:Name
            // reference for legacy code paths) but Visibility=Collapsed --
            // auto-save fires inline from HotkeyChip_PreviewKeyDown now, so
            // an explicit Save click is no longer required.
            saveButton.Click += SaveButton_Click;
            resetButton.Click += ResetButton_Click;
            // Pad - set text and slider values
            int pad = Config.GetPad(DefaultPadVertical);
            int padHorizontal = Config.GetPadHorizontal(0);
            _suppressSliderUpdate = true;
            PadTextBox.Text = pad.ToString();
            PadHorizontalTextBox.Text = padHorizontal.ToString();
            PadVerticalSlider.Value = Math.Max(PadVerticalSlider.Minimum, Math.Min(PadVerticalSlider.Maximum, pad));
            PadHorizontalSlider.Value = Math.Max(PadHorizontalSlider.Minimum, Math.Min(PadHorizontalSlider.Maximum, padHorizontal));
            _suppressSliderUpdate = false;

            // OCR Speed
            SeedOcrPacingBoxes();
            UiRefreshTextBox.Text = Config.Get<int>("UiRefreshInterval", 150).ToString();
            InitializeOcrModelSelector();

            ShowFrameBoxes();

            // Display Zone settings
            int maxHeight = Config.Get<int>("MaxOverlayHeight", 0);
            int maxWidth = Config.Get<int>("MaxOverlayWidth", 900);
            _suppressSliderUpdate = true;
            if (maxHeight > 0)
            {
                MaxHeightSlider.Value = Math.Max(MaxHeightSlider.Minimum, Math.Min(MaxHeightSlider.Maximum, maxHeight));
                MaxHeightTextBox.Text = maxHeight.ToString();
            }
            else
            {
                MaxHeightSlider.Value = MaxHeightSlider.Minimum;
                MaxHeightTextBox.Text = "Auto";
            }
            if (maxWidth > 0)
            {
                MaxWidthSlider.Value = Math.Max(MaxWidthSlider.Minimum, Math.Min(MaxWidthSlider.Maximum, maxWidth));
                MaxWidthTextBox.Text = maxWidth.ToString();
            }
            else
            {
                MaxWidthSlider.Value = MaxWidthSlider.Minimum;
                MaxWidthTextBox.Text = "Auto";
            }
            AutoShrinkCheckBox.IsChecked = Config.Get<bool>("AutoShrinkText", true);

            // Font settings
            int fontSize = Config.Get<int>("Size", 22);
            FontSizeSlider.Value = Math.Max(FontSizeSlider.Minimum, Math.Min(FontSizeSlider.Maximum, fontSize));
            FontSizeTextBox.Text = fontSize.ToString();
            // 2.6: the saved face as the overlay reads it ("Segoe UI" from a 2.5 launch means the default face).
            string fontFamily = Services.Rendering.OverlayStyle.FromConfig().FontFamily;
            foreach (ComboBoxItem fontItem in FontFamilyComboBox.Items)
            {
                if ((string)fontItem.Tag == fontFamily) { FontFamilyComboBox.SelectedItem = fontItem; break; }
            }
            _suppressSliderUpdate = false;

            // Boolean flags
            EnableAnswerTranslationCheckBox.IsChecked = Config.Get("EnableAnswerTranslation", false);
            SyncCrashCheckBox();
            PlayerNameTextBox.Text = Config.Get<string>("PlayerName", "");
            InitializeQuickTranslateCard();

            // Initialize logs tab
            InitializeLogTab();

            // Initialize the Translations tab. Scan is deferred to when the
            // tab is first shown so startup stays fast; we only wire up the
            // placeholder summary here.
            InitializeTranslationsTab();

            // Theme, advanced sections, Start cards and status bar (SettingsWindow.Shell.cs).
            InitializeShell();
        }

        private void ResetLocation_Click(object sender, RoutedEventArgs e)
        {
            Config.Set("Pad", new int[] { -175, 0 });
            _suppressSliderUpdate = true;
            PadTextBox.Text = "-175";
            PadHorizontalTextBox.Text = "0";
            PadVerticalSlider.Value = -175;
            PadHorizontalSlider.Value = 0;
            _suppressSliderUpdate = false;
            UpdateMainWindowPosition();
        }

        private void SecondRegion_Click(object sender, RoutedEventArgs e)
        {
            notifyIcon.ChooseRegion2();
        }

        private void UILangSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // Ignore initial SelectionChanged events fired during window construction
            if (!_uiLangInitialized)
            {
                return;
            }

            if (UILangSelector.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            {
                // Delegate to unified language setter so that tray and config stay in sync
                SetUILanguage(tag);
            }
        }

        /// <summary>
        /// Visible UI-language dropdown in the Appearance tab. Mirrors the hidden
        /// <c>UILangSelector</c> combo — both funnel through <see cref="SetUILanguage"/>
        /// so the tray menu, hotkey labels and the window title stay in lockstep.
        /// After the user picks a new culture we offer an immediate restart, because
        /// a handful of cached strings (DynamicResource bindings that resolved during
        /// window construction, plus any RenderTransform/size values baked into the
        /// layout) only refresh cleanly on a fresh process.
        /// </summary>
        private void UILangCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // Suppress the initial selection event that fires while we're still wiring
            // up the window in the constructor — SetUILanguage would clobber the saved
            // Config value with the default-selected combo entry otherwise.
            if (!_uiLangInitialized)
            {
                return;
            }

            if (!(UILangCombo?.SelectedItem is ComboBoxItem item) || !(item.Tag is string tag))
            {
                return;
            }

            string currentLang = Config.Get("UILang", "en-US");
            if (string.Equals(tag, currentLang, StringComparison.OrdinalIgnoreCase))
            {
                // No-op — user reselected the culture already in effect.
                return;
            }

            // Apply live (best-effort: resource dictionaries swap immediately, so most
            // DynamicResource bindings repaint without a restart).
            try
            {
                SetUILanguage(tag);
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"UILangCombo: failed to apply '{tag}': {ex.Message}");
            }

            // Offer a restart so any strings that were resolved once at window-build
            // time (tab headers read as StaticResource in some styles, cached tooltips,
            // etc.) get refreshed. If the user says no, the change persists across
            // restarts anyway because SetUILanguage already wrote UILang to Config.
            // Queued, not inline: the selection (and its dropdown) completes first, and a UI Automation
            // Select call returns instead of blocking until the modal prompt is answered.
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    GI_Subtitles.Views.AppRestartPrompt.PromptAndRestart(
                        owner: this,
                        title: L("Dialog_LangRestart_Title", "Restart to apply"),
                        body: L("Dialog_LangRestart_Body", "Kaption needs to restart to apply the new language. Restart now?"),
                        restartButtonText: L("Dialog_LangRestart_Restart", "Restart"),
                        laterButtonText: L("Dialog_LangRestart_Later", "Later"),
                        severity: GI_Subtitles.Views.DialogSeverity.Question);
                }
                catch (Exception ex)
                {
                    Logger.Log.Error($"UILangCombo: restart-prompt failed: {ex.Message}");
                }
            }));
        }

        /// <summary>
        /// Set UI language from any caller (tray menu or settings window).
        /// Keeps Config, resources, tray text, hotkeys and selector in sync.
        /// </summary>
        /// <param name="cultureTag">pl-PL or en-US; anything else is treated as en-US.</param>
        public void SetUILanguage(string cultureTag)
        {
            cultureTag = Shell.UiLanguage.Normalize(cultureTag);
            try
            {
                // Temporarily suppress SelectionChanged side effects
                _uiLangInitialized = false;

                // Apply language resources and persist configuration
                ApplyLanguage(cultureTag);
                Config.Set("UILang", cultureTag);

                // Sync combo box selection if it exists (even if hidden)
                if (UILangSelector != null)
                {
                    UILangSelector.SelectionChanged -= UILangSelector_SelectionChanged;
                    var uiItem = UILangSelector.Items.Cast<ComboBoxItem>()
                        .FirstOrDefault(i => i.Tag is string tag && tag == cultureTag);
                    if (uiItem != null)
                    {
                        UILangSelector.SelectedItem = uiItem;
                    }
                    UILangSelector.SelectionChanged += UILangSelector_SelectionChanged;
                }

                // Sync the visible Appearance-tab dropdown (introduced with pl-PL).
                // Unsubscribe/resubscribe mirrors the hidden selector so the programmatic
                // update doesn't round-trip back through the restart-prompt handler.
                if (UILangCombo != null)
                {
                    UILangCombo.SelectionChanged -= UILangCombo_SelectionChanged;
                    var comboItem = UILangCombo.Items.Cast<ComboBoxItem>()
                        .FirstOrDefault(i => i.Tag is string tag && tag == cultureTag);
                    if (comboItem != null)
                    {
                        UILangCombo.SelectedItem = comboItem;
                    }
                    UILangCombo.SelectionChanged += UILangCombo_SelectionChanged;
                }

                // Refresh tray menu texts
                if (notifyIcon != null)
                {
                    notifyIcon.RefreshMenuTexts();
                }

                // Re-initialize hotkeys to update descriptions with new language
                InitializeHotkeys();

                // Update window title so that it reflects the new language
                UpdateWindowTitle();
            }
            finally
            {
                // Re-enable SelectionChanged handling
                _uiLangInitialized = true;
            }
        }

        /// <summary>
        /// Update the Settings window title based on current language resources and version.
        /// </summary>
        private void UpdateWindowTitle()
        {
            string page = L("App_Settings", "Settings");
            Title = string.IsNullOrWhiteSpace(page) ? "Kaption" : $"Kaption \u00B7 {page}";
            ApplyVersionToShell();
        }

        private void ApplyLanguage(string cultureTag)
        {
            // Optional: set the thread culture (if you need it elsewhere)
            try
            {
                var culture = new CultureInfo(cultureTag);
                CultureInfo.DefaultThreadCurrentCulture = culture;
                CultureInfo.DefaultThreadCurrentUICulture = culture;
            }
            catch (Exception ex) { Logger.Log.Error($"Invalid culture '{cultureTag}': {ex.Message}"); }

            // The strings live in the app's resources. A test that builds this window has no app: nothing to merge into.
            var appResources = System.Windows.Application.Current?.Resources;
            if (appResources == null) return;

            // First remove the old language resources
            var oldLangs = appResources.MergedDictionaries
                .Where(d => d.Source != null && d.Source.OriginalString.Contains("Resources/Strings"))
                .ToList();
            foreach (var d in oldLangs)
                appResources.MergedDictionaries.Remove(d);

            // Merge the new language resources. Load en-US first as the BASE dictionary so
            // that any keys missing from the selected locale fall back to English instead
            // of rendering raw resource keys (WPF merged-dict lookup walks in reverse order,
            // so the overlay culture wins when present and en-US fills every gap).
            var enBase = new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/Resources/Strings.en-US.xaml", UriKind.Absolute)
            };
            appResources.MergedDictionaries.Add(enBase);

            // Only layer a second dictionary on top when the requested culture is something
            // other than en-US — loading en-US twice would be wasteful.
            if (!string.Equals(cultureTag, "en-US", StringComparison.OrdinalIgnoreCase))
            {
                var rd = new ResourceDictionary();
                switch (cultureTag)
                {
                    case "pl-PL":
                        rd.Source = new Uri("pack://application:,,,/Resources/Strings.pl-PL.xaml", UriKind.Absolute);
                        break;
                    default:
                        // Unknown culture — en-US base is already loaded, nothing to overlay.
                        rd = null;
                        break;
                }
                if (rd != null)
                {
                    appResources.MergedDictionaries.Add(rd);
                }
            }

            // Force refresh the bindings on the window
            this.InvalidateVisual();
        }

        public async Task Load()
        {
            // App startup owns the update probe. Wait for it before bootstrap
            // or matcher construction so no reader races an atomic TextMap swap.
            var over = _firstLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var initialSync = App.InitialSyncTask;
            _loadAwaitedSync = initialSync;
            if (initialSync != null)
            {
                try { await initialSync.ConfigureAwait(false); }
                catch (Exception ex) { Logger.Log.Warn($"Initial language update failed (non-fatal): {ex.Message}"); }
            }

            // v2.0.0+: run the bootstrap orchestrator first so missing files
            // (TextMap{Input}.json from GitHub, TextMap{Output}.gisub from R2)
            // are fetched BEFORE CheckDataAsync tries to build a matcher.
            // The previous flow bailed out silently on fresh installs
            // (FileExists()==false → no matcher → infinite "Matcher not
            // loaded yet" warnings).
            try
            {
                await (FetchGameData ?? EnsureGameDataReadyAsync)();
                await CheckDataAsync();
            }
            finally
            {
                over.TrySetResult();
                ShowPackUseSoon(); // The last index update can reach setup before the first load settles.
            }
        }

        /// <summary>
        /// First-run bootstrap hook. Idempotent: a cached install sees this
        /// resolve instantly (everything already on disk). Never throws —
        /// surfaces failures via the status bar + log. Runs before the
        /// matcher build path in <see cref="CheckDataAsync"/>.
        /// </summary>
        private async Task EnsureGameDataReadyAsync()
        {
            if (LocalSubtitlePair.Selected(Game, InputLanguage) != null) return;
            try
            {
                var license = App.LicenseService;
                if (license == null)
                {
                    // Pre-activation — activation gate hasn't run yet. The
                    // License service is initialised in App.OnStartup before
                    // MainWindow loads, so this should be impossible; guard
                    // defensively for safety.
                    Logger.Log.Warn("EnsureGameDataReady: LicenseService not initialised yet — skipping bootstrap.");
                    return;
                }

                var progress = new Progress<(int percent, string message)>(p =>
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (Status != null) Status.Content = p.message;
                        if (DownloadProgressBar != null)
                        {
                            DownloadProgressBar.Visibility = Visibility.Visible;
                            DownloadProgressBar.Value = p.percent;
                        }
                    }));
                });

                var bootstrap = new GI_Subtitles.Services.Data.GameDataBootstrapService(
                    license,
                    GI_Subtitles.Services.Security.FileProtectionFactory.Create());

                // The game can change while Load waits for the initial sync. Show the pair this bootstrap actually
                // requests until Load settles, so clearing download progress doesn't trigger an early file check.
                var (game, input, output) = (Game, InputLanguage, OutputLanguage);
                if (_firstLoad is { Task.IsCompleted: false } && !Dispatcher.HasShutdownStarted)
                    _ = Dispatcher.BeginInvoke(new Action(() =>
                    {
                        _firstLoadPack = (game, output);
                        SetupStateChanged?.Invoke();
                    }));

                // No total time cap: the pack download has its own 30-second stall watchdog and the mirror steps their
                // own budget inside the bootstrap. A 10-minute cap here cut slow downloads off (KAPTION-DESKTOP-6).
                var result = await bootstrap.EnsureReadyAsync(
                    game, input, output, progress, CancellationToken.None).ConfigureAwait(false);

                if (!result.Ready)
                {
                    Logger.Log.Warn($"Bootstrap: not ready — {result.FailureReason ?? "(no reason given)"}");
                    await Dispatcher.InvokeAsync(() =>
                    {
                        // Where the player looks: the Start card's "no subtitles" state and the banner on Gra i napisy.
                        _bootstrapPackStatus = result.PackStatus;
                        _missingBytes = result.MissingBytes;
                        _pendingSyncStatus ??= result.PackStatus;
                        string line = result.PackStatus is { } s && Services.Translation.DictionarySyncNotice.For(s, hasPack: false) is { } n
                            ? Services.Translation.DictionarySyncNotice.Fill(L(n.Key, n.Fallback), _missingBytes)
                            : result.FailureReason ?? "Language data not ready.";
                        if (Status != null) Status.Content = line;
                        if (DownloadProgressBar != null) DownloadProgressBar.Visibility = Visibility.Collapsed;
                    });
                }
                else
                {
                    Logger.Log.Info(
                        $"Bootstrap: ready — inputDownloaded={result.InputDownloaded} outputDownloaded={result.OutputDownloaded}");
                }
            }
            catch (Exception ex) when (DispatcherShutdown.IsShutdownCancellation(ex, Dispatcher.HasShutdownStarted))
            {
                Logger.Log.Info("EnsureGameDataReady abandoned — app is closing.");
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"EnsureGameDataReady failed: {ex}");
            }
        }

        public void RefreshUrl()
        {
            InputLangDownloadUrl.Text = $"https://gitlab.com/Dimbreath/animegamedata2/-/raw/main/TextMap/TextMap{InputLanguage}.json";
            OutputLangDownloadUrl.Text = $"https://gitlab.com/Dimbreath/animegamedata2/-/raw/main/TextMap/TextMap{OutputLanguage}.json";
            // Second output language download url (if configured)
            if (!string.IsNullOrEmpty(OutputLanguage2))
            {
                OutputLangDownloadUrl2.Text = $"https://gitlab.com/Dimbreath/animegamedata2/-/raw/main/TextMap/TextMap{OutputLanguage2}.json";
            }
            else
            {
                OutputLangDownloadUrl2.Text = string.Empty;
            }
            if (Game == "StarRail")
            {
                InputLangDownloadUrl.Text = $"https://gitlab.com/Dimbreath/turnbasedgamedata/-/raw/main/TextMap/TextMap{InputLanguage}.json?inline=false";
                OutputLangDownloadUrl.Text = $"https://gitlab.com/Dimbreath/turnbasedgamedata/-/raw/main/TextMap/TextMap{OutputLanguage}.json?inline=false";
                if (!string.IsNullOrEmpty(OutputLanguage2))
                {
                    OutputLangDownloadUrl2.Text = $"https://gitlab.com/Dimbreath/turnbasedgamedata/-/raw/main/TextMap/TextMap{OutputLanguage2}.json?inline=false";
                }
                else
                {
                    OutputLangDownloadUrl2.Text = string.Empty;
                }
            }
            else if (Game == "ZZZ")
            {
                // Deliberately blank. ZZZ's on-disk TextMaps are keyed by ids
                // that the gamedata builder mints; they arrive in the
                // gamedata bundle's `textmap_en` section, not from any mirror.
                // The upstream ZenlessData TextMap is string-keyed, so pasting
                // it into %APPDATA%\Kaption\ZZZ\ (which is exactly what the
                // DownloadButton1/2 handlers below do with these URLs) yields a
                // dialogue engine that loads cleanly and resolves nothing.
                // GameDataUpdateService.IsUpstreamMirrored says the same thing
                // for the automatic path; this is the manual one.
                InputLangDownloadUrl.Text = string.Empty;
                OutputLangDownloadUrl.Text = string.Empty;
                OutputLangDownloadUrl2.Text = string.Empty;
            }
            else if (Services.Games.GameRegistry.Current.Find(Game)?.Desktop?.UpstreamTextMap == Services.Games.GameDesktop.MirrorNone)
            {
                // Any other minted-key game (WuWa): as for ZZZ, TextMapEN.json comes only from the gamedata bundle.
                // Left alone, these URLs stay Genshin's and the Download buttons would write Genshin data into its folder.
                InputLangDownloadUrl.Text = string.Empty;
                OutputLangDownloadUrl.Text = string.Empty;
                OutputLangDownloadUrl2.Text = string.Empty;
            }
        }

        private async void OnGameSelectorChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!(sender is System.Windows.Controls.ComboBox comboBox))
            {
                return;
            }

            if (comboBox.SelectedItem is ComboBoxItem selectedItem && selectedItem.Tag is string tag)
            {
                string newValue = tag;
                if (Game != newValue)
                {
                    string previousGame = Game;
                    Game = newValue;
                    if (!Directory.Exists(Path.Combine(dataDir, Game)))
                    {
                        Directory.CreateDirectory(Path.Combine(dataDir, Game));
                    }
                    DisplayLocalFileDates();
                    _pendingPackChoice = null;
                    Config.Set("Game", newValue);

                    // Pacing is per-game, and these boxes are seeded with the
                    // RESOLVED value. Leaving the old game's number on screen
                    // would let the next focus visit pin it globally.
                    SeedOcrPacingBoxes();

                    // Prompt before the heavy CheckDataAsync rebuild — if the
                    // user picks Restart we skip the work that a fresh launch
                    // will redo anyway.
                    PromptRestartForGameChange(previousGame, newValue);

                    await CheckDataAsync(true);

                    // Retarget the Translations tab at the newly-selected
                    // game. Two steps: refresh the existing filtered view
                    // immediately (so Genshin rows vanish the instant the
                    // user picks Star Rail) and kick off a fresh scan so
                    // the remote catalog / pack list is actually current
                    // for this game.
                    _translationsView?.Refresh();
                    _ = RefreshTranslationsAsync();
                }
            }
        }

        private async void OnInputSelectorChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!(sender is System.Windows.Controls.ComboBox comboBox))
            {
                return;
            }

            if (comboBox.SelectedItem is ComboBoxItem selectedItem)
            {
                string newValue = InputLanguages[selectedItem.Content.ToString()];
                if (InputLanguage != newValue)
                {
                    InputLanguage = newValue;
                    DisplayLocalFileDates();
                    Config.Set("Input", InputLanguage);
                    await CheckDataAsync(true);
                }
            }
        }

        /// <summary>
        /// OCR source language selector. Persists the chosen Tag to
        /// <c>Config["Input"]</c>. MainWindow reads <c>InputLanguage</c> once
        /// at construction and the PaddleOCR recognizer model is loaded for
        /// it, so a live swap needs a restart — we surface a shared hint.
        /// </summary>
        private void InputLanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!(InputLanguageCombo?.SelectedItem is ComboBoxItem selected)) return;
            string tag = selected.Tag?.ToString();
            if (string.IsNullOrEmpty(tag)) return;

            string previous = Config.Get("Input", "EN") ?? "EN";
            // Keep direction badge in sync regardless of whether the value
            // actually changed — covers edge cases like programmatic reseeds.
            UpdateTranslationDirectionText(OutputLanguage);

            if (string.Equals(previous, tag, StringComparison.OrdinalIgnoreCase))
                return;

            Config.Set("Input", tag);
            Logger.Log.Info($"Input language changed: {previous} -> {tag}.");

            if (OutputLangRestartHint != null)
                OutputLangRestartHint.Visibility = Visibility.Visible;
        }

        /// <summary>
        /// Translation-target selector. Persists the chosen Tag to
        /// <c>Config["Output"]</c>. Because MainWindow reads
        /// <c>OutputLanguage</c> once at construction and the matcher/dict
        /// caches are rebuilt around it, a live swap requires an app restart
        /// — we surface a shared "Restart to apply" hint rather than silently
        /// lying about the current state.
        /// </summary>
        private void OutputLanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!(OutputLanguageCombo?.SelectedItem is ComboBoxItem selected)) return;
            string tag = selected.Tag?.ToString();
            if (string.IsNullOrEmpty(tag)) return;

            string previous = Config.Get("Output", "PL") ?? "PL";
            UpdateTranslationDirectionText(tag);

            if (string.Equals(previous, tag, StringComparison.OrdinalIgnoreCase))
                return;

            _pendingPackChoice = null;
            Config.Set("Output", tag);
            Logger.Log.Info($"Output language changed: {previous} -> {tag}.");
            RebindMyFixes();

            if (OutputLangRestartHint != null)
                OutputLangRestartHint.Visibility = Visibility.Visible;
        }

        /// <summary>Refresh the hidden compatibility direction badge. Kept
        /// for any external code that still reads it; the visible UX is the
        /// two combos themselves with an arrow between them.</summary>
        private void UpdateTranslationDirectionText(string outputTag)
        {
            if (TranslationDirectionText == null) return;
            string safeOut = string.IsNullOrEmpty(outputTag) ? "PL" : outputTag;
            TranslationDirectionText.Text = $"{InputLanguage} \u2192 {safeOut}";
        }

        private void OutputSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // Enable confirm button when selection changes
            if (OutputConfirmButton != null)
            {
                OutputConfirmButton.IsEnabled = true;
            }

            // Enforce max 2 selected languages
            var listBox = sender as System.Windows.Controls.ListBox;
            if (listBox == null)
            {
                return;
            }

            if (listBox.SelectedItems.Count > 2)
            {
                // Deselect the last added item to keep max 2
                if (e.AddedItems != null && e.AddedItems.Count > 0)
                {
                    foreach (var added in e.AddedItems)
                    {
                        listBox.SelectedItems.Remove(added);
                        break;
                    }
                }
            }
        }
        public bool FileExists() =>
            TranslationStackBuilder.FilesPresent(CreateStackRequest(false, false, null, null));

        /// <summary>
        /// Counts every writer of the translation stack (this method, the live reload): each takes a number when it
        /// starts. A result is applied unless a writer that started later has already applied its own
        /// (<see cref="_appliedGeneration"/>), so a late finisher never overwrites a newer stack, and a newer writer
        /// that fails never takes an older one's result away.
        /// </summary>
        private int _stackGeneration;
        /// <summary>The newest generation that applied a stack; only touched on the UI thread.</summary>
        private int _appliedGeneration;
        /// <summary>The writers at work now, by generation. A repair waits here for the newer ones.</summary>
        private readonly System.Collections.Concurrent.ConcurrentDictionary<int, TaskCompletionSource> _runningLoads = new();

        /// <summary>One writer's number, and its place in <see cref="_runningLoads"/> until it is disposed.</summary>
        internal readonly struct RunningLoad(SettingsWindow window, int generation) : IDisposable
        {
            public int Generation => generation;
            public void Dispose()
            {
                if (window._runningLoads.TryRemove(generation, out var over)) over.TrySetResult();
                window.ShowPackUseSoon();
            }
        }

        internal RunningLoad BeginLoad()
        {
            int generation = Interlocked.Increment(ref _stackGeneration);
            _runningLoads[generation] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ShowPackUseSoon();
            return new RunningLoad(this, generation);
        }

        /// <summary>Until no writer that started after <paramref name="generation"/> is at work. Only an older one ever waits for a newer.</summary>
        private async Task NewerLoadsOverAsync(int generation)
        {
            while (_runningLoads.FirstOrDefault(l => l.Key > generation).Value is { } newer) await newer.Task;
        }

        public async Task CheckDataAsync(bool renew = false, RepairStage repair = RepairStage.Allowed)
        {
            using var load = BeginLoad();
            int generation = load.Generation;
            bool IsCurrent() => generation == Volatile.Read(ref _stackGeneration);

            // Create progress handler that updates UI.
            // Must use Dispatcher explicitly because CheckDataAsync may be called from a background
            // thread (e.g. Task.Run(() => Load())), so Progress<T> would capture a ThreadPool
            // SynchronizationContext and fire callbacks off the UI thread.
            var progress = new Progress<(int percent, string message)>(p =>
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    Status.Content = p.message;
                    if (DownloadProgressBar != null)
                    {
                        DownloadProgressBar.Visibility = Visibility.Visible;
                        DownloadProgressBar.Value = p.percent;
                    }
                }));
            });

            // Matcher build or load: 50-98%. Same Dispatcher marshaling, CheckDataAsync may run off the UI thread.
            var matcherProgress = new Progress<(int percent, string message)>(p =>
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    Status.Content = p.message;
                    DownloadProgressBar.Value = p.percent;
                }));
            });

            await Dispatcher.InvokeAsync(() =>
            {
                Status.Content = "Data loading...";
                Logger.Log.Debug(Status.Content);
                DownloadProgressBar.Visibility = Visibility.Visible;
                DownloadProgressBar.Value = 0;
            });

            var request = CreateStackRequest(renew, live: false, progress, matcherProgress);

            // The dictionary the running reader uses stays in place until the new one replaces it below.
            var dictionary = new TranslationDictionary();
            if (request.LocalPair != null || TranslationStackBuilder.FilesPresent(request))
            {
                try
                {
                    dictionary = await Task.Run(() => TranslationStackBuilder.BuildDictionary(request));
                }
                catch (LocalMapException error)
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (generation != Volatile.Read(ref _stackGeneration)) return;
                        DownloadProgressBar.Visibility = Visibility.Collapsed;
                        _indexBuildStartedUtc = null;
                        ShowLocalFailure(error.Reason, request.LocalPair);
                    });
                    return;
                }
                catch (TranslationDictionaryException failure)
                {
                    var ex = failure.InnerException ?? failure;
                    // A pack sealed under another device key (new hardware, a copied or restored profile) or broken on disk
                    // (a power cut) fails like this on every start, so it is downloaded again, once. A file another
                    // program holds is neither: nothing is known about its content.
                    bool held = SafeFile.IsHeld(ex);
                    IReadOnlyList<UnreadablePack> packs = null;
                    if (repair == RepairStage.Allowed && !held && (CryptoFailure.IsCryptographic(ex) || CryptoFailure.IsDamaged(ex)))
                        packs = await Task.Run(() => TranslationStackBuilder.PacksToRepair(request));

                    // Error, so Sentry, only when nothing here is going to mend it.
                    if (packs != null || held || repair == RepairStage.Failed) Logger.Log.Warn($"Failed to load dictionary: {ex.Message}", ex);
                    else Logger.Log.Error($"Failed to load dictionary: {ex.Message}", ex);

                    if (packs != null)
                    {
                        // A newer writer started meanwhile (a download may have replaced the very file that failed): it
                        // reads what is on disk now.
                        if (!IsCurrent())
                        {
                            Logger.Log.Info("Dictionary read failed for a build that a newer load superseded: no recovery from it.");
                            return;
                        }
                        await RepairPacksAsync(request, renew, packs, generation);
                        return;
                    }

                    await ShowLoadFailedAsync(request, IsCurrent);
                    return;
                }
                catch (Exception ex) when (request.LocalPair == null)
                {
                    Logger.Log.Error($"Failed to load dictionary: {ex.Message}", ex);
                    await ShowLoadFailedAsync(request, IsCurrent);
                    return;
                }
                // Files that are there and give nothing: a cut-off one reads as empty.
                if (dictionary.Entries.Count == 0 && request.LocalPair == null && await ShowLoadFailedAsync(request, IsCurrent, onlyDamaged: true)) return;
            }

            var newDictionary = dictionary.Entries;
            await Dispatcher.InvokeAsync(() =>
            {
                if (request.LocalPair != null || string.IsNullOrEmpty(OutputLanguage2))
                {
                    Status.Content = $"Loaded {newDictionary.Count} key-values, {request.Source} -> {request.Target}";
                }
                else
                {
                    Status.Content = $"Loaded {newDictionary.Count} key-values, {InputLanguage} -> {OutputLanguage}+{OutputLanguage2}";
                }
                Logger.Log.Debug(Status.Content);
            });

            // One-shot sanity log — helps diagnose "did I upload the wrong
            // translation pack?" mix-ups. Dumps three sample keys so the
            // user can eyeball whether the values look like their game's
            // content. If the user swapped Honkai ↔ Genshin files, the
            // samples here will be obviously wrong.
            try
            {
                if (newDictionary.Count > 0 && request.LocalPair == null)
                {
                    var samples = new List<string>(3);
                    foreach (var kv in newDictionary)
                    {
                        if (samples.Count >= 3) break;
                        // Skip trivial entries so samples are informative.
                        if (string.IsNullOrWhiteSpace(kv.Key) || kv.Key.Length < 8) continue;
                        if (string.IsNullOrWhiteSpace(kv.Value) || kv.Value.Length < 4) continue;
                        string k = kv.Key.Length > 60 ? kv.Key.Substring(0, 60) + "…" : kv.Key;
                        string v = kv.Value.Length > 60 ? kv.Value.Substring(0, 60) + "…" : kv.Value;
                        samples.Add($"\"{k}\" → \"{v}\"");
                    }
                    Logger.Log.Info($"Matcher corpus: {newDictionary.Count:N0} entries for {request.Game}/{request.InputLanguage}→{request.OutputLanguage}.");
                    GI_Subtitles.Core.Runtime.RamDiag.LogCheckpoint("after TextMap parse");
                    for (int i = 0; i < samples.Count; i++)
                        Logger.Log.Info(Logger.Dialogue($"sample[{i}]: {samples[i]}"));
                }
            }
            catch (Exception ex)
            {
                if (Logger.IsDebugEnabled)
                {
                    Logger.Log.Debug($"Corpus sample log failed: {ex.Message}");
                }
            }

            _ = Dispatcher.BeginInvoke(new Action(MarkIndexBuildStarted));

            // The matcher from the cached index when there is one (much faster than rebuilding), else built and saved.
            OptimizedMatcher newMatcher;
            try { newMatcher = await Task.Run(() => TranslationStackBuilder.BuildMatcher(request, newDictionary)); }
            catch (Exception ex) when (request.LocalPair == null)
            {
                Logger.Log.Error($"Failed to build the matcher: {ex.Message}", ex);
                await ShowLoadFailedAsync(request, IsCurrent);
                return;
            }

            bool applied = false;
            bool statusShown = await TryInvokeAsyncUnlessClosing(() =>
            {
                applied = ApplyStack(new BuiltStack { Dictionary = newDictionary, Matcher = newMatcher }, generation, request);
                if (!applied) return;
                Logger.Log.Debug("Loaded OptimizedMatcher...");
                Status.Content = $"Ready - {contentDict.Count:N0} entries loaded";
                UpdateDashboardStatus();
                UpdateDashboardRegionInfo();
            });
            if (!statusShown || !applied)
                return; // app is closing, or a newer load took over

            // Load DialogueContextEngine on background thread (non-blocking)
            // This downloads/builds the dialogue graph on first run, then loads it.
            // Always use TextMapEN — dialog graph hashes reference EN text regardless of InputLanguage.
            // The previous engine was dropped with the swap (games and languages differ).
            string gameDataDir = request.GameDirectory;
            string textMapEnPath = $"{gameDataDir}\\TextMapEN.json";
            if (request.LocalPair != null && (request.LocalPair.ExactOnly || !HasLocalDialogueFiles(gameDataDir)))
            {
                TryInvokeUnlessClosing(() => DownloadProgressBar.Visibility = Visibility.Collapsed);
                return; // A standalone index works without a downloaded dialogue graph.
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    var engineProgress = new Progress<(int percent, string message)>(p =>
                    {
                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            Status.Content = p.message;
                            if (DownloadProgressBar != null && DownloadProgressBar.Visibility == Visibility.Collapsed)
                            {
                                DownloadProgressBar.Visibility = Visibility.Visible;
                            }
                            if (DownloadProgressBar != null)
                                DownloadProgressBar.Value = p.percent;
                        }));
                    });

                    string engineGame = request.Game;
                    var engine = await PrepareContextAsync(engineGame, gameDataDir, textMapEnPath, engineProgress,
                        allowDownload: request.LocalPair == null);
                    if (engine == null)
                        return;

                    if (Dispatcher.HasShutdownStarted)
                        return;
                    await Dispatcher.InvokeAsync(() =>
                    {
                        // A newer load (another game or language) took over while this engine was being prepared.
                        if (generation < _appliedGeneration)
                        {
                            DownloadProgressBar.Visibility = Visibility.Collapsed;
                            return;
                        }
                        ContextEngine = engine;
                        DownloadProgressBar.Visibility = Visibility.Collapsed;
                        if (engine.IsLoaded)
                        {
                            Status.Content = $"Ready - {contentDict.Count:N0} entries, prediction enabled";
                            // Post-lazy-init refactor: "IsLoaded == true" at
                            // this point means the engine is primed for
                            // on-demand materialisation — the ~200k node
                            // graph doesn't hit RAM until the first OCR
                            // match against dialogue. See
                            // DialogueContextBase.EnsureLoadedCore.
                            Logger.Log.Info("DialogueContextEngine prepared — HOT CACHE will materialise on first OCR match (deferred load).");
                        }
                        else
                        {
                            Status.Content = $"Ready - {contentDict.Count:N0} entries (prediction offline)";
                            Logger.Log.Warn("DialogueContextEngine failed to prepare — HOT CACHE / prefix-suppression disabled. Check earlier log lines for bundle-meta / parse errors.");
                        }
                        UpdateDashboardStatus();
                    });
                    // Only a log line: the load and the build of the index have cleaned up on their own thread.
                    GI_Subtitles.Core.Runtime.RamDiag.LogCheckpoint("startup complete");
                }
                catch (Exception ex) when (DispatcherShutdown.IsShutdownCancellation(ex, Dispatcher.HasShutdownStarted))
                {
                    Logger.Log.Info("DialogueContextEngine prepare abandoned — app is closing.");
                }
                catch (Exception ex)
                {
                    Logger.Log.Error($"DialogueContextEngine load failed: {ex.Message}");
                    _ = Dispatcher.BeginInvoke(new Action(() =>
                    {
                        DownloadProgressBar.Visibility = Visibility.Collapsed;
                    }));
                }
            });

            // Must run on UI thread since it accesses WPF controls
            TryInvokeUnlessClosing(DisplayLocalFileDates);
        }

        private string PackPlayerName => OutputLanguage == "CHS" ? "旅行者" : "Traveler";

        private bool MatchesStackSelection(TranslationStackRequest built) =>
            built != null && built.LocalPair == LocalSubtitlePair.Selected(Game, InputLanguage)
            && (built.LocalPair?.ExactOnly != true || built.LocalPlayerName == Config.Get("PlayerName", ""))
            && string.Equals(Game, built.Game, StringComparison.OrdinalIgnoreCase)
            && string.Equals(InputLanguage, built.InputLanguage, StringComparison.OrdinalIgnoreCase)
            && string.Equals(OutputLanguage, built.OutputLanguage, StringComparison.OrdinalIgnoreCase)
            && string.Equals(OutputLanguage2 ?? "", built.OutputLanguage2 ?? "", StringComparison.OrdinalIgnoreCase);

        /// <summary>What a build reads right now: the selected game and languages and the services that open the files.</summary>
        private TranslationStackRequest CreateStackRequest(bool renew, bool live,
            IProgress<(int percent, string message)> dictionaryProgress, IProgress<(int percent, string message)> matcherProgress) =>
            new()
            {
                Game = Game,
                InputLanguage = InputLanguage,
                OutputLanguage = OutputLanguage,
                OutputLanguage2 = OutputLanguage2,
                LocalPair = LocalSubtitlePair.Selected(Game, InputLanguage),
                LocalPlayerName = Config.Get("PlayerName", ""),
                UserName = PackPlayerName,
                Renew = renew,
                UseMatcherBlob = Config.Get<bool>("UseMatcherBlob", false),
                Live = live,
                ProtectionHelper = _protectionHelper,
                ProtectionService = _protectionService,
                GameDirectory = Path.Combine(dataDir, Game),
                DictionaryProgress = dictionaryProgress,
                MatcherProgress = matcherProgress,
            };

        /// <summary>
        /// Makes a built stack the running one: the dictionary and the matcher change together, on the UI thread, so the
        /// resolver (which clears its memo when either object changes) never sees one without the other. False, and the
        /// new matcher is let go, when a newer writer started meanwhile or the selection changed under the build.
        /// </summary>
        private bool ApplyStack(BuiltStack stack, int generation, TranslationStackRequest built,
            IGameDialogueContext newContext = null, bool live = false)
        {
            bool stale = generation < _appliedGeneration || !MatchesStackSelection(built);
            if (stale)
            {
                Logger.Log.Info("Translation stack discarded: a newer load or another selection took over while it was built.");
                // Nobody else is still building: the Start card must not wait for it.
                if (Math.Max(generation, _appliedGeneration) == Volatile.Read(ref _stackGeneration)) _indexBuildStartedUtc = null;
                try { stack.Matcher?.Dispose(); } catch { /* best-effort */ }
                return false;
            }

            // At the start nothing is translating and the context is loaded afterwards; a reload swaps all of it at once.
            var previous = TranslationStackSwap.Swap(ref contentDict, ref Matcher, ref ContextEngine, stack, newContext, resetStayingContext: live);
            ActiveLocalPair = built.LocalPair;
            _appliedLocalName = built.LocalPlayerName;
            _appliedPack = built.LocalPair == null ? (built.Game, built.InputLanguage, built.OutputLanguage) : default;
            ActiveLocalPair?.RetireAfterLoad();
            LocalIndexUnavailable = false;
            _unreadableFiles = null;
            _indexBuildStartedUtc = null;   // an empty stack ends the build too: a start without a pack applies one
            RefreshLocalFiles();
            ApplyLearnLanguage(built);
            // A start loads the game's context after this; the previous game's must not be read meanwhile.
            if (!live || built.LocalPair?.ExactOnly == true) ContextEngine = null;
            _appliedGeneration = generation;
            RetireMatcher(previous);
            return true;
        }

        /// <summary>
        /// How long a memory-mapped matcher (UseMatcherBlob) that was swapped out is kept before it is disposed: quick
        /// translate holds the matcher it started with on a pool thread, and the mapping must not go under it. Heap
        /// matchers are not kept at all: their memory goes when the last reference does.
        /// </summary>
        private static readonly TimeSpan RetiredMatcherGrace = TimeSpan.FromSeconds(30);

        private static void RetireMatcher(OptimizedMatcher previous)
        {
            // A heap matcher has nothing to release: dropping the last reference frees it now, not in 30 seconds.
            if (previous == null || !previous.IsMmapBacked) return;
            _ = Task.Delay(RetiredMatcherGrace).ContinueWith(_ =>
            {
                try { previous.Dispose(); } catch { /* best-effort */ }
            }, TaskScheduler.Default);
        }

        // Load itself downloads a missing graph. Local imports may only reuse a cached bundle.
        private bool HasLocalDialogueFiles(string directory) =>
            File.Exists(Path.Combine(directory, "TextMapEN.json")) &&
            DialogGraphDownloader.GraphExists(directory, _protectionHelper);

        /// <summary>
        /// The dialogue context for <paramref name="game"/>: created, loaded from the bundle on disk and, when that bundle
        /// fails its machine-key check, re-fetched once. Null when the app is closing or the game changed meanwhile.
        /// </summary>
        private async Task<IGameDialogueContext> PrepareContextAsync(
            string game, string gameDataDir, string textMapEnPath,
            IProgress<(int percent, string message)> engineProgress, bool allowDownload = true)
        {
            var engine = GameDialogueContextFactory.Create(game);
            // GamedataSyncService downloads the shared bundle and stores its graph files here as machine-bound `.gisub`.
            // The real protection helper lets the engine resolve both those and legacy plaintext `.json` files; without
            // it `GraphExists` only saw `.json`, missed GamedataSync's output and fell through to DialogGraphDownloader's
            // GitHub fallback on every launch (127 MB of bandwidth, and it overwrote the R2 bundle with plaintext).
            engine.Load(gameDataDir, textMapEnPath, engineProgress, _protectionHelper);

            // The sync only checks that bundle files exist, so a bundle encrypted under
            // another device key would stay unreadable on every launch. Re-fetch it once.
            var failure = engine.LastPrepareFailure;
            if (allowDownload && failure == DialoguePrepareFailure.DamagedFile && !GamedataSyncService.MayRepairDamage(game))
                Logger.Log.Error($"Gamedata bundle for {game} is damaged again after it was downloaded a second time — prediction stays offline.");
            else if (allowDownload && _gamedataRecoveryGate.TryBegin(game, failure))
                engine = await RecoverGamedataBundleAsync(engine, game, gameDataDir, textMapEnPath, engineProgress);
            return engine;
        }

        // Static: "once per game" has to hold for the whole process.
        private static readonly GamedataRecoveryGate _gamedataRecoveryGate = new GamedataRecoveryGate();

        /// <summary>
        /// Self-heal for a gamedata bundle that cannot be read here: downloads it again over the old files, without a
        /// time limit, and prepares the engine once more. Returns the new engine, <paramref name="failed"/> when nothing
        /// came, or null when the app is closing or the game was switched meanwhile.
        /// </summary>
        private async Task<IGameDialogueContext> RecoverGamedataBundleAsync(
            IGameDialogueContext failed, string game, string gameDataDir, string textMapEnPath,
            IProgress<(int percent, string message)> engineProgress)
        {
            if (Dispatcher.HasShutdownStarted)
                return null;

            bool damaged = failed.LastPrepareFailure == DialoguePrepareFailure.DamagedFile;
            Logger.Log.Warn($"Gamedata bundle for {game} cannot be read ({failed.LastPrepareFailure}): downloading it again.");
            await Dispatcher.InvokeAsync(() =>
            {
                Status.Content = damaged
                    ? L("Status_SubtitlesAgain", "The subtitle file on this PC can't be read. Downloading it again…")
                    : L("Status_DialogueDataFromAnotherDevice", "Dialogue data was from another device — re-downloading…");
            });
            if (App.LicenseService is not { } license) return failed;
            var result = await new GamedataSyncService(new Services.Network.KaptionApiClient(), license, FileProtectionFactory.Create()).SyncAsync(
                game, CancellationToken.None, DictionarySyncService.GetInstalledFileVersionId(game, OutputLanguage),
                repair: damaged ? FileRepair.Damaged : FileRepair.OtherKey);
            if (!result.Downloaded)
            {
                Logger.Log.Warn($"Gamedata bundle for {game} was not replaced ({result.Status}): the old files stay and the next sync tries again.");
                return failed;
            }

            if (Dispatcher.HasShutdownStarted || !string.Equals(Game, game, StringComparison.OrdinalIgnoreCase))
            {
                Logger.Log.Info($"Gamedata self-heal for {game} stopped before re-preparing — app closing or game switched.");
                return null;
            }

            var engine = GameDialogueContextFactory.Create(game);
            engine.Load(gameDataDir, textMapEnPath, engineProgress, _protectionHelper);
            if (engine.LastPrepareFailure is DialoguePrepareFailure.StaleMachineBoundFile or DialoguePrepareFailure.DamagedFile)
            {
                Logger.Log.Error(
                    $"Gamedata bundle for {game} still cannot be read ({engine.LastPrepareFailure}) after a new download — "
                    + "prediction stays offline this session.");
            }
            return engine;
        }

        /// <summary>
        /// Dispatcher.Invoke that stands down once WPF has begun shutting down, instead of
        /// surfacing the aborted operation as "A task was canceled.". False when skipped.
        /// </summary>
        private bool TryInvokeUnlessClosing(Action action)
        {
            if (Dispatcher.HasShutdownStarted)
                return false;
            try
            {
                Dispatcher.Invoke(action);
                return true;
            }
            catch (Exception ex) when (DispatcherShutdown.IsShutdownCancellation(ex, Dispatcher.HasShutdownStarted))
            {
                return false;
            }
        }

        /// <summary>Awaitable form of <see cref="TryInvokeUnlessClosing"/>.</summary>
        private async Task<bool> TryInvokeAsyncUnlessClosing(Action action)
        {
            if (Dispatcher.HasShutdownStarted)
                return false;
            try
            {
                await Dispatcher.InvokeAsync(action);
                return true;
            }
            catch (Exception ex) when (DispatcherShutdown.IsShutdownCancellation(ex, Dispatcher.HasShutdownStarted))
            {
                return false;
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"TryDeleteFile failed for '{path}': {ex.Message}");
            }
        }

        private void DisplayLocalFileDates()
        {
            RefreshUrl();
            string inputFilePath = $"{Path.Combine(dataDir, Game)}\\TextMap{InputLanguage}.json";
            string outputFilePath = $"{Path.Combine(dataDir, Game)}\\TextMap{OutputLanguage}.json";

            // Resolve actual file path (may be .gisub for encrypted files)
            string resolvedInput = ResolveDisplayPath(inputFilePath);
            string resolvedOutput = ResolveDisplayPath(outputFilePath);

            if (resolvedInput != null)
            {
                DateTime modDate1 = File.GetLastWriteTime(resolvedInput);
                string encTag = resolvedInput.EndsWith(".gisub") ? " [encrypted]" : "";
                inputFilePathDate.Text = $"{inputFilePath} file date {modDate1}{encTag}";
            }
            else
            {
                inputFilePathDate.Text = $"{inputFilePath} not found";
            }

            if (resolvedOutput != null)
            {
                DateTime modDate2 = File.GetLastWriteTime(resolvedOutput);
                string encTag = resolvedOutput.EndsWith(".gisub") ? " [encrypted]" : "";
                outputFilePathDate.Text = $"{outputFilePath} file date {modDate2}{encTag}";
            }
            else
            {
                outputFilePathDate.Text = $"{outputFilePath} not found";
            }

            // Second output language (if configured)
            if (!string.IsNullOrEmpty(OutputLanguage2))
            {
                string outputFilePath2 = $"{Path.Combine(dataDir, Game)}\\TextMap{OutputLanguage2}.json";
                string resolved2 = ResolveDisplayPath(outputFilePath2);
                if (resolved2 != null)
                {
                    DateTime modDate3 = File.GetLastWriteTime(resolved2);
                    string encTag = resolved2.EndsWith(".gisub") ? " [encrypted]" : "";
                    outputFilePathDate2.Text = $"{outputFilePath2} file date {modDate3}{encTag}";
                }
                else
                {
                    outputFilePathDate2.Text = $"{outputFilePath2} not found";
                }
            }
            else
            {
                outputFilePathDate2.Text = "Second output language not selected";
            }
        }

        public DateTime GetLocalFileDates(string input, string output, string game)
        {
            string inputFilePath = $"{Path.Combine(dataDir, Game)}\\TextMap{input}.json";
            string outputFilePath = $"{Path.Combine(dataDir, Game)}\\TextMap{output}.json";
            if (File.Exists(inputFilePath))
            {
                return File.GetLastWriteTime(inputFilePath);
            }
            else if (File.Exists(outputFilePath))
            {
                return File.GetLastWriteTime(outputFilePath);
            }
            else
            {
                return DateTime.Now.AddYears(-1);
            }
        }


        private async void DownloadAllButton_Click(object sender, RoutedEventArgs e)
        {
            DownloadAllButton.IsEnabled = false;
            DownloadProgressBar.Visibility = Visibility.Visible;
            try
            {
                // v2.0.0+: delegate to the bootstrap orchestrator. It handles
                // the right source for each file:
                //   input lang (always mirrored)  → GitHub
                //   output lang (mirrored)        → GitHub
                //   output lang (PL / exclusive)  → R2 via DictionarySync
                // Previously this button hard-coded a GitHub fetch for the
                // output language, which 404'd for PL (not on the mirror).
                await EnsureGameDataReadyAsync();

                // Then rebuild the matcher — renew=true invalidates the
                // merged cache so the refresh actually takes effect.
                await CheckDataAsync(true);
            }
            catch (Exception ex)
            {
                Logger.Log.Error("Download failed: " + ex.Message, ex);
            }
            finally
            {
                DownloadAllButton.IsEnabled = true;
                DownloadProgressBar.Visibility = Visibility.Collapsed;
                DownloadProgressBar.Value = 0;
                DownloadSpeedText.Text = "";
            }
        }

        private async void DownloadButton1_Click(object sender, RoutedEventArgs e)
        {
            string inputFilePath = $"{Path.Combine(dataDir, Game)}\\TextMap{InputLanguage}.json";
            await DownloadFileAsync(InputLangDownloadUrl.Text, inputFilePath);
        }

        private async void DownloadButton2_Click(object sender, RoutedEventArgs e)
        {
            string outputFilePath = $"{Path.Combine(dataDir, Game)}\\TextMap{OutputLanguage}.json";
            await DownloadFileAsync(OutputLangDownloadUrl.Text, outputFilePath);
            await CheckDataAsync(true);
        }

        private async void OutputConfirmButton_Click(object sender, RoutedEventArgs e)
        {
            // Commit selected output languages (max 2) and reload data
            var selectedItems = OutputSelector.SelectedItems.Cast<ListBoxItem>().ToList();
            if (selectedItems.Count == 0)
            {
                System.Windows.MessageBox.Show("Please select at least one output language.");
                return;
            }

            // Map UI text back to language codes
            var uiToCode = OutputLanguages;

            // Primary output
            string primaryName = selectedItems[0].Content.ToString();
            if (!uiToCode.TryGetValue(primaryName, out var primaryCode))
            {
                System.Windows.MessageBox.Show("Invalid primary output language.");
                return;
            }

            string secondCode = null;
            if (selectedItems.Count > 1)
            {
                string secondName = selectedItems[1].Content.ToString();
                if (!uiToCode.TryGetValue(secondName, out secondCode))
                {
                    System.Windows.MessageBox.Show("Invalid secondary output language.");
                    return;
                }
            }

            OutputLanguage = primaryCode;
            OutputLanguage2 = secondCode;

            // Persist config
            Config.Set("Output", OutputLanguage);
            Config.Set("Output2", OutputLanguage2 ?? "");

            DisplayLocalFileDates();

            // Reload data with new output configuration
            await CheckDataAsync(true);

            // Disable button until next selection change
            OutputConfirmButton.IsEnabled = false;
        }

        private async Task DownloadFileAsync(string url, string fileName)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri))
            {
                System.Windows.MessageBox.Show($"Invalid URL: {url}");
                return;
            }
            fileName = Path.Combine(dataDir, fileName);
            int attempt = 0;
            bool success = false;
            long existingLength = 0;
            string tmpFileName = fileName.Replace("json", "jsontmp");


            while (attempt < MaxRetries && !success)
            {
                try
                {
                    using (HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, uri))
                    {

                        sw.Start();
                        using (HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead))
                        {
                            response.EnsureSuccessStatusCode();

                            // Get the total size
                            long totalBytes = response.Content.Headers.ContentLength.Value;

                            using (Stream contentStream = await response.Content.ReadAsStreamAsync(),
                                          fileStream = new FileStream(tmpFileName, FileMode.Create, FileAccess.Write, FileShare.None, 8192, true))
                            {
                                byte[] buffer = new byte[8192];
                                int bytesRead;
                                while ((bytesRead = await contentStream.ReadAsync(buffer, 0, buffer.Length)) > 0)
                                {
                                    await fileStream.WriteAsync(buffer, 0, bytesRead);
                                    existingLength += bytesRead;

                                    // Update the progress
                                    double progressPercentage = (double)existingLength / totalBytes * 100;
                                    DownloadProgressBar.Value = progressPercentage;

                                    // Calculate the download speed
                                    double speed = existingLength / 1024d / sw.Elapsed.TotalSeconds;
                                    DownloadSpeedText.Text = $"{speed:0.00} KB/s";
                                }
                            }
                        }
                    }

                    sw.Reset();
                    if (File.Exists(tmpFileName))
                    {
                        if (File.Exists(fileName))
                        {
                            File.Delete(fileName);
                        }
                        File.Move(tmpFileName, fileName);
                        string directoryPath = Path.GetDirectoryName(fileName);

                        // Delete old derived caches (both .json and .gisub)
                        string baseFileName = Path.GetFileNameWithoutExtension(fileName);
                        string[] matchingFiles = Directory.GetFiles(directoryPath);
                        foreach (string file in matchingFiles)
                        {
                            try
                            {
                                string baseName = Path.GetFileNameWithoutExtension(file);
                                if (baseName.Contains(baseFileName) && baseName.Contains("_"))
                                {
                                    File.Delete(file);
                                    Logger.Log.Info($"Deleted: {file}");
                                }
                            }
                            catch (Exception ex)
                            {
                                Logger.Log.Error($"Failed to delete {file}: {ex.Message}");
                            }
                        }

                        // If this is a custom language file, encrypt it immediately
                        if (LanguageClassification.ShouldProtectFile(Path.GetFileName(fileName), OutputLanguage))
                        {
                            try
                            {
                                string gisubPath = _protectionService.GetProtectedPath(fileName);
                                _protectionService.EncryptFile(fileName, gisubPath);
                                File.Delete(fileName); // Remove plaintext
                                Logger.Log.Info($"Encrypted downloaded file: {Path.GetFileName(gisubPath)}");
                            }
                            catch (Exception ex)
                            {
                                Logger.Log.Error($"Failed to encrypt download: {ex.Message}");
                                // File remains as plaintext — will be migrated on next load
                            }
                        }
                    }

                    DisplayLocalFileDates(); // Update the local file date
                    success = true;
                }
                catch (Exception ex)
                {
                    sw.Reset();
                    attempt++;
                    if (attempt >= MaxRetries)
                    {
                        System.Windows.MessageBox.Show($"Error: {ex.Message}");
                    }
                    else
                    {
                        await Task.Delay(2000);
                    }
                }
                finally
                {
                    DownloadProgressBar.Value = 0;
                    DownloadSpeedText.Text = "";
                }
            }
        }

        private string ResolveDisplayPath(string jsonPath)
        {
            string gisubPath = _protectionService.GetProtectedPath(jsonPath);
            if (File.Exists(gisubPath)) return gisubPath;
            if (File.Exists(jsonPath)) return jsonPath;
            return null;
        }

        private void RestartButton_Click(object sender, RoutedEventArgs e)
        {
            string executablePath = Environment.ProcessPath;
            Process.Start(executablePath, "Restart");
            Environment.Exit(0);
        }

        /// <param name="releaseCurrentFirst">Dispose the current engine before building: after a lost GPU device,
        /// Windows refuses a new D3D12 device on that adapter while the removed one is still held.</param>
        public void LoadEngine(bool? useGpuOverride = null, string profileOverride = null, bool releaseCurrentFirst = false)
        {
            // Build and swap as one serial operation. Retry, startup and the
            // Settings test buttons can otherwise dispose a session while a
            // second initialization is still publishing it.
            lock (_engineLoadLock)
            {
                // The field keeps pointing at the disposed engine until the swap: its calls refuse, none dereference null.
                if (releaseCurrentFirst) engine?.Dispose();
                string readerSource = LocalSubtitlePair.Selected(Game, InputLanguage)?.Source ?? InputLanguage;
                PaddleOCREngine replacement = LoadEngine(
                    readerSource, useGpuOverride, profileOverride);
                PaddleOCREngine previous = engine;
                engine = replacement;
                previous?.Dispose(); // a no-op when already released above
            }
        }

        /// <summary>
        /// Most a detector rebuild may take; reads wait for it, so it stays well under the 15 s live-read watchdog.
        /// One normally takes about a second.
        /// </summary>
        private static readonly TimeSpan DetectorRebuildBudget = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Gives the current engine's detector the fast path for the dialogue area <paramref name="currentArea"/>
        /// returns, when DirectML has it on the slow one (audit B1). Serialised with <see cref="LoadEngine(bool?, string, bool)"/>
        /// so an engine swap never disposes a detector mid-build; the area is read again inside the lock. Blocks the
        /// calling thread; call it off the UI thread.
        /// </summary>
        public void FitDetectorToArea(Func<OpenCvSharp.Size?> currentArea)
        {
            lock (_engineLoadLock)
            {
                PaddleOCREngine current = engine;
                if (current == null || currentArea() is not { } area) return;
                current.PrepareDetectorFor(area, DetectorRebuildBudget);
            }
        }

        // OcrGpuFitness.WarmUpBudget (3 s) was re-derived when warm-up dropped from 9 shape
        // compiles to 2: ~1.1 s per compile plus first-call DirectML device init.

        public static PaddleOCREngine LoadEngine(
            string input,
            bool? useGpuOverride = null,
            string profileOverride = null)
            => LoadEngine(input, useGpuOverride, profileOverride, readCheck: null);

        /// <summary>Budget for one startup read check; it reuses compiled shapes, so this only catches a hang.</summary>
        private static readonly TimeSpan OcrReadCheckTimeout = TimeSpan.FromSeconds(10);

        /// <param name="readCheck">Replaces <see cref="OcrReadProbe.TryRead"/> in tests; null runs the real check.</param>
        internal static PaddleOCREngine LoadEngine(
            string input,
            bool? useGpuOverride,
            string profileOverride,
            Func<PaddleOCREngine, OpenCvSharp.Size, bool?> readCheck)
        {
            readCheck ??= (candidate, canvas) => OcrReadProbe.TryRead(candidate, canvas, OcrReadCheckTimeout);
            bool useGpu = useGpuOverride ?? Config.Get("UseGpuOcr", true);
            // A quarantine recorded by an earlier session (or by this one's
            // runtime recovery) outranks the preference until the next release.
            // The user's UseGpuOcr value is left untouched — see OcrGpuQuarantine.
            if (useGpu && OcrGpuQuarantine.IsActiveForCurrentVersion())
            {
                useGpu = false;
                Logger.Log.Warn(
                    $"GPU OCR quarantined since {OcrGpuQuarantine.EngagedUtc ?? "an earlier session"} " +
                    $"({OcrGpuQuarantine.Reason ?? "no reason recorded"}); using CPU. " +
                    "Re-tick \"Use GPU acceleration\" in Settings → General to retry the GPU.");
            }
            string requestedId = string.IsNullOrWhiteSpace(profileOverride)
                ? Config.Get("OcrModelProfile", OcrModelProfiles.RecommendedId)
                : profileOverride;
            string inferenceRoot = System.IO.Path.Combine(AppContext.BaseDirectory, "inference");
            return BuildReaderForInput(input, requestedId, useGpu, BuildProfile);

            PaddleOCREngine BuildProfile(OcrModelProfile profile, bool tryGpu)
            {
                OCRModelConfig config = profile.CreateModelConfig(inferenceRoot);
                OpenCvSharp.Size? captureSize = GetConfiguredCaptureSize();
                // A fresh object per engine: PaddleOCREngine keeps the reference, and the read check holds two engines.
                OCRParameter NewParameters(bool gpu, int gpuId) => new OCRParameter
                {
                    cpu_math_library_num_threads = 3,
                    enable_mkldnn = true,
                    use_angle_cls = false,
                    det_db_score_mode = false,
                    max_side_len = 960,
                    det_db_thresh = profile.DetectionThreshold,
                    det_db_box_thresh = profile.DetectionBoxThreshold,
                    det_db_unclip_ratio = profile.DetectionUnclipRatio,
                    rec_img_h = profile.RecognitionImageHeight,
                    // Product policy: suppress low-confidence texture/UI
                    // hallucinations even when the detector has high recall.
                    rec_score_thresh = 0.5f,
                    use_gpu = gpu,
                    gpu_id = gpuId
                };

                OCRParameter described = NewParameters(tryGpu, 0);
                Logger.Log.Info(
                    $"Loading OCR profile '{profile.Id}' ({profile.ModelName}); " +
                    $"GPU acceleration: {(tryGpu ? "requested" : "disabled")}, " +
                    $"detThreshold={described.det_db_thresh:F2}, " +
                    $"detBoxThreshold={described.det_db_box_thresh:F2}, " +
                    $"detUnclip={described.det_db_unclip_ratio:F2}, " +
                    $"recScoreThreshold={described.rec_score_thresh:F2}");

                // Every engine built here is returned or disposed, also when a constructor or warm-up throws.
                var held = new List<PaddleOCREngine>();
                PaddleOCREngine Build(OCRParameter parameters)
                {
                    if (parameters.use_gpu) parameters.may_add_rec_session = OcrSessionMemory.RuleFor(parameters.gpu_id);
                    var built = new PaddleOCREngine(config, parameters);
                    held.Add(built);
                    return built;
                }
                void Drop(PaddleOCREngine dropped)
                {
                    held.Remove(dropped);
                    dropped.Dispose();
                }
                PaddleOCREngine Loaded(PaddleOCREngine kept)
                {
                    held.Remove(kept);
                    foreach (PaddleOCREngine other in held) other.Dispose();
                    held.Clear();
                    Logger.Log.Info(
                        $"OCR engine loaded successfully — model: {kept.ModelName}, " +
                        $"provider: {kept.ExecutionProvider}, GPU active: {kept.IsUsingGpu}");
                    return kept;
                }

                try
                {
                    PaddleOCREngine processor = null; // warm, from a read check that the processor passed
                    string unfitReason = null;
                    var unreadable = new List<string>();
                    if (tryGpu)
                    {
                        OcrAdapterChoice choice = OcrAdapterSelector.ChooseForThisProcess();
                        OcrAdapterSelector.RecordInUse(choice.Index);
                        // The chosen GPU first, then adapter 0, which is what ran before there was a choice.
                        int[] candidates = choice.Index == 0 ? new[] { 0 } : new[] { choice.Index, 0 };
                        foreach (int gpuId in candidates)
                        {
                            string label = DescribeOcrAdapter(gpuId);
                            Logger.Log.Info($"DirectML target adapter {gpuId}: {label} " +
                                            $"({(gpuId == choice.Index ? choice.Reason : "adapter 0, as before the GPU choice")}).");

                            PaddleOCREngine gpu = Build(NewParameters(true, gpuId));
                            if (!gpu.IsUsingGpu)
                            {
                                // The constructor fell back to CPU sessions (driver, eGPU unplugged); try the next GPU.
                                Logger.Log.Warn($"DirectML did not start on adapter {gpuId}.");
                                Drop(gpu);
                                continue;
                            }

                            string unfit = MeasureOcrGpuFitness(gpu, captureSize);
                            if (unfit != null)
                            {
                                Logger.Log.Warn($"{unfit} on adapter {gpuId}.");
                                unfitReason = unfit;
                                Drop(gpu);
                                continue;
                            }

                            // Fast is not enough: the GPU must also read.
                            OcrReadProbeVerdict verdict = RunOcrReadCheck(
                                gpu, config, NewParameters(false, 0), captureSize, readCheck, out PaddleOCREngine readCpu);
                            if (readCpu != null)
                            {
                                held.Add(readCpu);
                                if (processor == null) processor = readCpu;
                                else Drop(readCpu);
                            }
                            if (verdict != OcrReadProbeVerdict.GpuUnreadableCpuReads)
                            {
                                OcrGpuQuarantine.ClearStrikes();
                                OcrAdapterSelector.RecordInUse(gpuId);
                                return Loaded(gpu);
                            }
                            Logger.Log.Warn($"DirectML on adapter {gpuId} did not read the startup test word; the processor did.");
                            unreadable.Add(label);
                            Drop(gpu);
                        }
                    }

                    if (unreadable.Count > 0 || unfitReason != null)
                    {
                        string reason = unreadable.Count > 0
                            ? $"DirectML on {string.Join(" and ", unreadable)} did not read the startup test word; the processor did"
                            : unfitReason;
                        // CPU for this session; only the second such launch in a row for this version persists it.
                        if (OcrGpuFitness.QuarantineAfterStrike(OcrGpuQuarantine.RecordStrike()))
                        {
                            Logger.Log.Warn($"{reason}. Second launch in a row; {profile.ModelName} runs on the CPU.");
                            OcrGpuQuarantine.Engage(reason);
                        }
                        else
                        {
                            Logger.Log.Warn($"{reason}. Using the CPU for this session; DirectML is retried at the next launch.");
                        }
                    }

                    if (processor == null)
                    {
                        processor = Build(NewParameters(false, 0));
                        processor.WarmUp(TimeSpan.FromSeconds(45), captureSize);
                    }
                    return Loaded(processor);
                }
                catch
                {
                    foreach (PaddleOCREngine built in held) built.Dispose();
                    held.Clear();
                    throw;
                }
            }
        }

        // Exhaust the processor's profiles before combining its error with a DirectML refusal.
        internal static T BuildReaderForInput<T>(
            string input, string requestedId, bool useGpu, Func<OcrModelProfile, bool, T> build)
            => BuildReader(useGpu, gpu => BuildWithCompatibility(input, requestedId, profile => build(profile, gpu)));

        private static T BuildWithCompatibility<T>(string input, string requestedId, Func<OcrModelProfile, T> createEngine)
        {
            var requested = OcrModelProfiles.Resolve(requestedId, input);
            try
            {
                return createEngine(requested);
            }
            catch (Exception ex) when (!AppControlBlock.TryMatch(ex, out _))
            {
                // A failed native load is cached for the process, so the
                // compatibility profile would fail the same way. Warn, not Error:
                // MainWindow sends this failure to Sentry exactly once.
                if (OcrRuntimeDiagnostics.IsRuntimeUnavailable(ex, out string runtimeError))
                {
                    string diagnostics = OcrRuntimeDiagnostics.Probe();
                    Logger.Log.Warn(
                        $"ONNX Runtime failed to load ({runtimeError}); skipping the compatibility " +
                        "profile, which needs the same runtime. Only a restart can retry the load." +
                        Environment.NewLine + diagnostics);
                    throw new OcrRuntimeUnavailableException(runtimeError, diagnostics, ex);
                }

                if (!requested.FallsBackToCompatibilityProfile)
                {
                    // Warn, not Error: KickOffEngineInit sends the one Sentry event for this failure.
                    Logger.Log.Warn($"Error loading OCR profile '{requested.Id}': {ex}");
                    throw new Exception($"Failed to load OCR model {requested.ModelName}.", ex);
                }

                OcrModelProfile fallback = OcrModelProfiles.Resolve(
                    OcrModelProfiles.CompatibilityId, input);
                Logger.Log.Warn(
                    $"Recommended OCR profile '{requested.Id}' could not load " +
                    $"({ex.GetType().Name}: {ex.Message}). Falling back to '{fallback.Id}'.");
                try
                {
                    return createEngine(fallback);
                }
                catch (Exception fallbackEx) when (!AppControlBlock.TryMatch(fallbackEx, out _))
                {
                    Logger.Log.Warn($"OCR compatibility fallback failed: {fallbackEx}");
                    throw new Exception(
                        $"Failed to load both {requested.ModelName} and the compatibility OCR model.",
                        fallbackEx);
                }
            }
        }

        // BuildProfile disposes its failed engines before we retry. Only DirectML is GPU-specific.
        internal static T BuildReader<T>(bool useGpu, Func<bool, T> build)
        {
            try { return build(useGpu); }
            catch (Exception gpu) when (useGpu && AppControlBlock.Find(gpu) is { IsDirectML: true })
            {
                Logger.Log.Warn("Windows blocked DirectML. Trying the processor for this session.");
                try { return build(false); }
                catch (Exception cpu) when (cpu is not OcrRuntimeUnavailableException && !OcrMemoryBackoff.IsAllocationFailure(cpu))
                {
                    throw new AggregateException("The processor reader also failed.", cpu, gpu);
                }
            }
        }

        /// <summary>
        /// Checks that a GPU engine that passed the speed gates also reads (see <see cref="OcrReadProbe"/>). Only when
        /// the GPU misses the test word and a processor engine reads it is the verdict
        /// <see cref="OcrReadProbeVerdict.GpuUnreadableCpuReads"/>, with that warm engine in <paramref name="cpuEngine"/>.
        /// A Windows refusal stops the start. Other failed checks keep the GPU.
        /// </summary>
        private static OcrReadProbeVerdict RunOcrReadCheck(
            PaddleOCREngine gpuEngine,
            OCRModelConfig config,
            OCRParameter cpuParameters,
            OpenCvSharp.Size? captureSize,
            Func<PaddleOCREngine, OpenCvSharp.Size, bool?> readCheck,
            out PaddleOCREngine cpuEngine)
        {
            cpuEngine = null;
            PaddleOCREngine built = null;
            try
            {
                OpenCvSharp.Size canvas = OcrReadProbe.CanvasFor(captureSize);
                bool? gpuReads = readCheck(gpuEngine, canvas);
                if (gpuReads != false) return OcrReadProbe.Decide(gpuReads, null);

                built = new PaddleOCREngine(config, cpuParameters);
                built.WarmUp(TimeSpan.FromSeconds(45), captureSize);
                bool? cpuReads = readCheck(built, canvas);
                OcrReadProbeVerdict verdict = OcrReadProbe.Decide(gpuReads, cpuReads);
                if (verdict == OcrReadProbeVerdict.GpuUnreadableCpuReads)
                {
                    cpuEngine = built;
                    built = null;
                }
                else
                {
                    Logger.Log.Warn(cpuReads == null
                        ? "OCR read check inconclusive: the processor check could not run; keeping the GPU."
                        : "OCR read check inconclusive: the processor did not read the test word either; keeping the GPU.");
                }
                return verdict;
            }
            catch (Exception ex) when (!AppControlBlock.TryMatch(ex, out _))
            {
                Logger.Log.Warn($"OCR read check failed ({ex.GetType().Name}: {ex.Message}); keeping the GPU.");
                return OcrReadProbeVerdict.Inconclusive;
            }
            finally
            {
                built?.Dispose();
            }
        }

        /// <summary>
        /// Null when a GPU engine is fast enough to keep, else why not. Unchanged rules: a failed warm-up, or a slow one
        /// whose compiled pass is slow too (OcrGpuFitness). One contended launch must not move a whole release to CPU.
        /// </summary>
        private static string MeasureOcrGpuFitness(PaddleOCREngine engine, OpenCvSharp.Size? captureSize)
        {
            try
            {
                TimeSpan warmUpDuration = engine.WarmUp(TimeSpan.FromSeconds(30), captureSize);
                if (!OcrGpuFitness.NeedsSteadyStateProbe(engine.IsUsingGpu, warmUpDuration)) return null;

                TimeSpan steady = engine.ProbeSteadyState(TimeSpan.FromSeconds(10), captureSize);
                if (OcrGpuFitness.IsUnfit(warmUpDuration, steady))
                {
                    return $"DirectML OCR warm-up took {warmUpDuration.TotalSeconds:F1}s " +
                           $"(budget {OcrGpuFitness.WarmUpBudget.TotalSeconds:F0}s) and a compiled pass still took " +
                           $"{steady.TotalMilliseconds:F0}ms (budget {OcrGpuFitness.SteadyStateBudget.TotalMilliseconds:F0}ms)";
                }
                Logger.Log.Warn(
                    $"DirectML OCR warm-up took {warmUpDuration.TotalSeconds:F1}s, but a compiled pass took " +
                    $"{steady.TotalMilliseconds:F0}ms: slow kernel compilation, not a slow GPU. Keeping the GPU.");
                return null;
            }
            catch (Exception warmupEx) when (!AppControlBlock.TryMatch(warmupEx, out _))
            {
                return $"DirectML OCR warm-up failed ({warmupEx.GetType().Name}: {warmupEx.Message})";
            }
        }

        private static string DescribeOcrAdapter(int gpuId) =>
            GI_Subtitles.Services.Capture.DxgiScreenCapture.TryGetAdapterName(gpuId, out string name)
                ? name
                : $"adapter {gpuId} (name unavailable)";

        private void RegionButton_Click(object sender, RoutedEventArgs e)
        {
            LoadEngine();

            int idx = 0;
            string configRegion = Config.Get<string>("Region");
            if (Logger.IsDebugEnabled)
            {
                Logger.Log.Debug($"Config Region: {configRegion}");
            }
            foreach (var screen in Screen.AllScreens)
            {
                if (Logger.IsDebugEnabled)
                {
                    Logger.Log.Debug($"Capturing screen {idx}: {screen.DeviceName}");
                }
                if (Logger.IsDebugEnabled)
                {
                    Logger.Log.Debug($"Bounds: {screen.Bounds.Width}x{screen.Bounds.Height} at {screen.Bounds.Location}");
                }

                // Use 'using' to ensure resources are properly disposed
                using (Bitmap bitmap = new Bitmap(screen.Bounds.Width, screen.Bounds.Height))
                {
                    // Create a Graphics object from the bitmap
                    using (Graphics g = Graphics.FromImage(bitmap))
                    {
                        // Copy the screen contents to the bitmap
                        g.CopyFromScreen(screen.Bounds.Location, System.Drawing.Point.Empty, screen.Bounds.Size);
                    }

                    // Now save the bitmap, which contains the screenshot
                    bitmap.Save($"{idx}.png", System.Drawing.Imaging.ImageFormat.Png);
                    if (bitmap == null)
                    {
                        continue;
                    }
                    var res = engine.DetectText(bitmap);
                    foreach (var i in res.TextBlocks)
                    {
                        Logger.Log.Debug(i);
                        if (Logger.IsDebugEnabled)
                        {
                            Logger.Log.Debug($"Region:\"{i.BoxPoints[0].X - 400},{i.BoxPoints[0].Y - 20},{i.BoxPoints[1].X - i.BoxPoints[0].X + 800},{i.BoxPoints[2].Y - i.BoxPoints[0].Y + 40}\"");
                        }
                    }
                }
                idx++;
            }
            System.Windows.MessageBox.Show("Finished");
        }

        private void OpenAppDataFolder_Click(object sender, RoutedEventArgs e)
        {
            string dir = Services.Data.GameDataPaths.Root;

            if (!Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            // Directly open the explorer and locate to the directory
            Process.Start("explorer.exe", dir);
        }

        /// <summary>
        /// Skróty's "rarely" group (2026-11-20): marking the frame by hand, translate now and the quick-translate repeat.
        /// The keys the hint card teaches (hide, fix this line) are on the everyday list.
        /// </summary>
        internal static bool IsRarelyUsedHotkey(int id) => id is 9001 or 9004 or 9006;

        // Modify the InitializeHotkeys method
        public void InitializeHotkeys()
        {
            // Load the hotkeys from the settings
            _loadedHotkeys = HotkeySettingsManager.LoadSettings();

            // Create the available key list (A-Z + 0-9 + special keys).
            // Digits are required: Force-OCR (id 9004) defaults to Ctrl+1, and
            // without digits in the pool its dropdown renders empty and any
            // save overwrites the stored SelectedKey with \0.
            var availableKeys = HotkeySettingsManager.AvailableKeys();

            // Initialize the hotkey collection, prefer localized descriptions by Id
            _hotkeys = new ObservableCollection<HotkeyViewModel>(
                _loadedHotkeys.EditableHotkeys().Select(h =>
                {
                    string localizedDescription = null;
                    string info = null;
                    try
                    {
                        var app = System.Windows.Application.Current;
                        localizedDescription = app?.TryFindResource($"Hotkey_{h.Id}_Description") as string;
                        info = app?.TryFindResource($"Hotkey_{h.Id}_Info") as string;
                    }
                    catch
                    {
                        // ignore and fallback
                    }

                    return new HotkeyViewModel
                    {
                        Id = h.Id,
                        Description = string.IsNullOrEmpty(localizedDescription) ? h.Description : localizedDescription,
                        InfoText = info,
                        IsAdvanced = IsRarelyUsedHotkey(h.Id),
                        IsCtrl = h.IsCtrl,
                        IsShift = h.IsShift,
                        IsAlt = h.IsAlt,
                        SelectedKey = h.SelectedKey,
                        AvailableKeys = availableKeys
                    };
                })
            );

            FollowShortcutRecording(_hotkeys);

            // In some design-time or early-initialization scenarios, the ListView
            // may not yet be created; guard against null to avoid crashes.
            // Two ListViews share _hotkeys through filtered collection views —
            // IsAdvanced drives which surface a row lands on. Both views are
            // live, so a future config reload doesn't need to refresh both.
            if (hotkeyListView != null)
            {
                var primary = new System.Windows.Data.CollectionViewSource { Source = _hotkeys };
                primary.Filter += (s, ev) => ev.Accepted = !((HotkeyViewModel)ev.Item).IsAdvanced;
                hotkeyListView.ItemsSource = primary.View;
            }
            if (hotkeyListViewAdvanced != null)
            {
                var advanced = new System.Windows.Data.CollectionViewSource { Source = _hotkeys };
                advanced.Filter += (s, ev) => ev.Accepted = ((HotkeyViewModel)ev.Item).IsAdvanced;
                hotkeyListViewAdvanced.ItemsSource = advanced.View;
            }
        }

        // Modify the SaveButton_Click method, add the function to save to the file
        private void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            // Verify each hotkey. Bare keys (no modifier)
            // are permitted -- some users want a single-key global shortcut
            // while gaming. Only the key itself has to be A-Z / 0-9 / `.
            foreach (var hotkey in _hotkeys)
            {
                bool isSpecialKey = hotkey.SelectedKey == '`';
                if (!char.IsLetterOrDigit(hotkey.SelectedKey) && !isSpecialKey)
                {
                    GI_Subtitles.Views.ModernDialog.Warn(
                        owner: this,
                        title: "Invalid key",
                        body: $"\"{hotkey.Description}\" must be bound to a letter, digit, or a supported special key.");
                    return;
                }
            }

            // Check for duplicates
            var hotkeyTexts = _hotkeys.Select(h => h.GetHotkeyText()).ToList();
            if (hotkeyTexts.GroupBy(t => t, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
            {
                GI_Subtitles.Views.ModernDialog.Warn(
                    owner: this,
                    title: "Duplicate hotkeys",
                    body: "Two or more hotkeys share the same combination. Please change one of them and save again.");
                return;
            }

            PersistAndReRegisterHotkeys();

            System.Windows.MessageBox.Show("Hotkey settings saved.", "Save successful",
                            MessageBoxButton.OK, MessageBoxImage.Information);

            foreach (var hotkey in _hotkeys)
            {
                hotkey.IsEditing = false;
            }
        }
        public void InitializeKey(IntPtr handle)
        {
            Logger.Log.Debug("OnSourceInitialized");
            _windowHandle = handle;
            RegisterAllHotkeys();
        }


        private void HandleHotkeyPress(int hotkeyId)
        {
            var hotkey = _hotkeys.FirstOrDefault(h => h.Id == hotkeyId);
            if (hotkey != null)
            {
                System.Windows.MessageBox.Show($"Triggered hotkey: {hotkey.Description}\nCombination key: {hotkey.GetHotkeyText()}",
                                "Hotkey triggered", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        // Which shortcuts Windows holds for us now, which it refused, and whether the game or Kaption is in front
        // (HotkeyScope). MainWindow tells the scope; nothing here watches windows.
        private readonly HashSet<int> _hotkeysHeld = new();
        private HashSet<int> _hotkeysRefused = new();
        private bool _hotkeyScopeActive;

        private void RegisterAllHotkeys()
        {
            // A test run must not take the player's global shortcuts while it is up (startup and a hotkey save alike).
            if (GI_Subtitles.Common.E2EMode.IsActive) return;

            // First unregister all hotkeys
            UnregisterAllHotkeys();
            // A key not tried in this round (out of scope) is not known to be taken: the sheet and the setup name it.
            foreach (var hotkey in _hotkeys)
                if (!_hotkeyScopeActive && !HotkeyScope.IsAlwaysOn(hotkey.Id)) HotkeySettingsManager.ReportRegistration(hotkey.Id, true);
            ApplyHotkeyPlan(new HashSet<int>(), forceNotify: true);
        }

        /// <summary>
        /// The selected game or one of Kaption's windows came to the front (true) or went (false): the game-only
        /// shortcuts are registered or let go, so other programs keep Ctrl+1, Ctrl+Shift+S and the rest.
        /// </summary>
        public void SetHotkeyScope(bool inScope)
        {
            if (GI_Subtitles.Common.E2EMode.IsActive || _windowHandle == IntPtr.Zero || _hotkeys == null) return;
            if (inScope == _hotkeyScopeActive) return;
            _hotkeyScopeActive = inScope;
            ApplyHotkeyPlan(_hotkeysRefused, forceNotify: false);
        }

        /// <summary>The chat switch changed: Ctrl+K is held only while chat is on.</summary>
        public void RefreshChatShortcut()
        {
            if (GI_Subtitles.Common.E2EMode.IsActive || _windowHandle == IntPtr.Zero || _hotkeys == null) return;
            ApplyHotkeyPlan(_hotkeysRefused, forceNotify: false);
        }

        private void ApplyHotkeyPlan(HashSet<int> refusedBefore, bool forceNotify)
        {
            bool chatOn = GI_Subtitles.Services.Chat.PlayerChatClient.SwitchedOn;
            var (register, unregister) = HotkeyScope.Plan(_hotkeys.Select(h => h.Id), _hotkeysHeld, _hotkeyScopeActive, chatOn, _recordingShortcut);
            foreach (int id in unregister)
            {
                UnregisterHotKey(_windowHandle, id);
                _hotkeysHeld.Remove(id);
            }
            var attempts = new Dictionary<int, bool>();
            foreach (int id in register)
            {
                var hotkey = _hotkeys.FirstOrDefault(h => h.Id == id);
                if (hotkey == null) continue;
                bool ok = RegisterHotkey(hotkey);
                attempts[id] = ok;
                HotkeySettingsManager.ReportRegistration(id, ok);
                if (ok) _hotkeysHeld.Add(id);
            }
            var refused = HotkeyScope.Refused(refusedBefore, attempts);
            // A key Kaption no longer wants (chat switched off) is no conflict to show, here or in the shortcut sheet.
            foreach (int id in refused.Where(id => !HotkeyScope.IsWanted(id, chatOn)).ToList())
            {
                refused.Remove(id);
                HotkeySettingsManager.ReportRegistration(id, true);
            }
            bool changed = !refused.SetEquals(_hotkeysRefused);
            _hotkeysRefused = refused;
            if (CharactersPage?.IsVisible == true)
                CharactersPage.ShowShortcut(((ICharacterPageHost)this).QuickTranslateShortcut);
            // Alt+Tab passes through other windows: only a change in what is refused is news for the page and the card.
            if (!forceNotify && !changed) return;
            SetHotkeyConflicts(_hotkeys.Where(h => refused.Contains(h.Id)).Select(h => h.DisplayText).ToList());
            OnHotkeysRegistered?.Invoke();
        }

        // Add this helper method to your class
        private uint GetVirtualKeyFromChar(char c)
        {
            // For letter/digit characters, the ASCII code maps directly to the
            // Win32 virtual-key code (VK_A..VK_Z = 0x41..0x5A, VK_0..VK_9 = 0x30..0x39).
            if (char.IsLetterOrDigit(c))
            {
                return (uint)char.ToUpper(c);
            }
            // Special keys
            if (c == '`') return 0xC0; // VK_OEM_3

            return 0;
        }

        private bool RegisterHotkey(HotkeyViewModel hotkey)
        {
            // Holding a quick-translate key must never start another screen read.
            uint modifiers = HotkeyScope.IsAlwaysOn(hotkey.Id) ? MOD_NOREPEAT : MOD_NONE;
            if (hotkey.IsCtrl) modifiers |= MOD_CTRL;
            if (hotkey.IsShift) modifiers |= MOD_SHIFT;
            if (hotkey.IsAlt) modifiers |= MOD_ALT;

            // Use this custom conversion method
            uint virtualKey = GetVirtualKeyFromChar(hotkey.SelectedKey);



            if (RegisterHotKey(_windowHandle, hotkey.Id, modifiers, virtualKey)) return true;
            // Usually another app owns the combination; SetHotkeyConflicts tells the user where.
            Logger.Log.Warn($"Hotkey {hotkey.GetHotkeyText()} (id {hotkey.Id}) could not be registered; another application may own it.");
            return false;
        }

        public void UnregisterAllHotkeys()
        {
            foreach (var hotkey in _hotkeys)
            {
                UnregisterHotKey(_windowHandle, hotkey.Id);
            }
            _hotkeysHeld.Clear();
        }


        private void ResetButton_Click(object sender, RoutedEventArgs e)
        {
            if (ModernDialog.Confirm(
                    owner: this,
                    title: L("Hotkey_Reset_Title", "Restore the default shortcuts?"),
                    body: L("Hotkey_Reset_Body", "Your own shortcuts go back to the defaults."),
                    primaryText: L("Hotkey_Reset_Confirm", "Restore"),
                    secondaryText: L("Common_Cancel", "Cancel"),
                    severity: DialogSeverity.Question))
            {
                // InitializeHotkeys reads the saved file: the defaults are written first, or nothing would reset.
                HotkeySettingsManager.ResetToDefaults();
                InitializeHotkeys();
                RegisterAllHotkeys();
                RefreshHotkeysCard();
            }
        }

        // ═══════════════════════════════════════════════════════════════════
        //  HOTKEY CAPTURE UX (click-to-record chip replacing checkbox+dropdown)
        // ═══════════════════════════════════════════════════════════════════

        /// <summary>
        /// Click handler for the hotkey chip button in the Settings > Hotkeys
        /// list. Toggles the row into "recording" mode — the chip's label
        /// flips to "Press a shortcut…" and the next KeyDown with a valid
        /// modifier+key combo commits the binding. Clicking again or pressing
        /// Escape cancels.
        /// </summary>
        private void HotkeyChip_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is System.Windows.Controls.Button btn) ||
                !(btn.DataContext is HotkeyViewModel vm)) return;

            // Cancel any other row that's already recording — only one chip
            // can capture at a time, otherwise keypresses race.
            if (_hotkeys != null)
            {
                foreach (var other in _hotkeys)
                {
                    if (!ReferenceEquals(other, vm)) other.IsEditing = false;
                }
            }

            if (vm.IsEditing)
            {
                // Second click cancels recording without changing anything.
                vm.IsEditing = false;
            }
            else
            {
                vm.IsEditing = true;
                // Force keyboard focus to THIS chip so PreviewKeyDown fires
                // on it — the Click may have been a mouse click from anywhere.
                System.Windows.Input.Keyboard.Focus(btn);
            }
        }

        /// <summary>
        /// Captures a keypress while a hotkey chip is in recording mode.
        /// Accepts A-Z, 0-9, and backtick, optionally combined with Ctrl,
        /// Shift, and/or Alt. Bare keys (no modifier) ARE allowed -- some
        /// users prefer a single-key global shortcut while gaming. The
        /// resulting combination is auto-saved immediately; no Save button.
        /// Rejects combinations that clash with another row (inline warning
        /// via ModernDialog) rather than silently overwriting.
        /// </summary>
        private void HotkeyChip_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (!(sender is System.Windows.Controls.Button btn) ||
                !(btn.DataContext is HotkeyViewModel vm)) return;
            if (!vm.IsEditing) return;

            // Escape aborts recording without side effects.
            if (e.Key == System.Windows.Input.Key.Escape)
            {
                vm.IsEditing = false;
                e.Handled = true;
                return;
            }

            // Some keys arrive wrapped as Key.System when Alt is held. Unwrap.
            var key = e.Key == System.Windows.Input.Key.System ? e.SystemKey : e.Key;

            // Ignore pure-modifier presses -- we need a real key before we commit.
            if (IsModifierKey(key))
            {
                e.Handled = true;
                return;
            }

            char? ch = TryKeyToChar(key);
            if (ch == null)
            {
                // Unsupported key -- swallow but keep recording.
                e.Handled = true;
                return;
            }

            var mods = System.Windows.Input.Keyboard.Modifiers;
            bool ctrl = (mods & System.Windows.Input.ModifierKeys.Control) != 0;
            bool shift = (mods & System.Windows.Input.ModifierKeys.Shift) != 0;
            bool alt = (mods & System.Windows.Input.ModifierKeys.Alt) != 0;

            // Duplicate check -- if another row already owns this combo, tell
            // the user and bail without overwriting. Compare against the
            // candidate, not the committed state, so two rows can't race.
            if (_hotkeys != null)
            {
                foreach (var other in _hotkeys)
                {
                    if (ReferenceEquals(other, vm)) continue;
                    if (other.IsCtrl == ctrl && other.IsShift == shift &&
                        other.IsAlt == alt && char.ToUpperInvariant(other.SelectedKey) == ch.Value)
                    {
                        GI_Subtitles.Views.ModernDialog.Warn(
                            owner: this,
                            title: L("Hotkey_Duplicate_Title", "Shortcut already in use"),
                            body: string.Format(
                                L("Hotkey_Duplicate_Body",
                                  "\"{0}\" already uses this shortcut. Pick a different key."),
                                other.Description));
                        vm.IsEditing = false;
                        e.Handled = true;
                        return;
                    }
                }
            }

            vm.IsCtrl = ctrl;
            vm.IsShift = shift;
            vm.IsAlt = alt;
            vm.SelectedKey = ch.Value;
            vm.IsEditing = false;
            e.Handled = true;

            // Auto-save: persist + re-register with the OS immediately so the
            // new binding is live before the user even looks up. No Save
            // button means no "did it save?" ambiguity.
            PersistAndReRegisterHotkeys();
        }

        /// <summary>
        /// Persists the current in-memory hotkey list to AppData XML and
        /// re-registers every binding with the Win32 RegisterHotKey API.
        /// Called from auto-save after capture and from the Save handler.
        /// </summary>
        private void PersistAndReRegisterHotkeys()
        {
            if (_hotkeys == null) return;
            try
            {
                HotkeySettingsManager.SaveSettings(_loadedHotkeys.WithEdits(_hotkeys));
                RegisterAllHotkeys();
                RefreshHotkeysCard();
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"Auto-save hotkeys failed: {ex}");
            }
        }

        /// <summary>
        /// Cancel recording if the chip loses focus — prevents ghost capture
        /// from bleeding into other controls when the user tabs away.
        /// </summary>
        private void HotkeyChip_LostKeyboardFocus(object sender,
            System.Windows.Input.KeyboardFocusChangedEventArgs e)
        {
            if (sender is System.Windows.Controls.Button btn &&
                btn.DataContext is HotkeyViewModel vm && vm.IsEditing)
            {
                vm.IsEditing = false;
            }
        }

        private static bool IsModifierKey(System.Windows.Input.Key k)
        {
            return k == System.Windows.Input.Key.LeftCtrl || k == System.Windows.Input.Key.RightCtrl
                || k == System.Windows.Input.Key.LeftShift || k == System.Windows.Input.Key.RightShift
                || k == System.Windows.Input.Key.LeftAlt || k == System.Windows.Input.Key.RightAlt
                || k == System.Windows.Input.Key.LWin || k == System.Windows.Input.Key.RWin;
        }

        private static char? TryKeyToChar(System.Windows.Input.Key k)
        {
            if (k >= System.Windows.Input.Key.A && k <= System.Windows.Input.Key.Z)
                return (char)('A' + (k - System.Windows.Input.Key.A));
            if (k >= System.Windows.Input.Key.D0 && k <= System.Windows.Input.Key.D9)
                return (char)('0' + (k - System.Windows.Input.Key.D0));
            if (k >= System.Windows.Input.Key.NumPad0 && k <= System.Windows.Input.Key.NumPad9)
                return (char)('0' + (k - System.Windows.Input.Key.NumPad0));
            if (k == System.Windows.Input.Key.OemTilde) return '`';
            return null;
        }

        protected override void OnClosed(EventArgs e)
        {
            try { App.StartupStatusChanged -= OnAppStartupStatusChanged; }
            catch { /* subscriber cleanup is best-effort */ }
            try { AppRestartPrompt.Router.Changed -= OnRestartRequestChanged; }
            catch { /* subscriber cleanup is best-effort */ }
            try { EngineStatusChanged -= OnEngineStatusChanged; }
            catch { /* subscriber cleanup is best-effort */ }
            base.OnClosed(e);
        }

        /// <summary>Handler for the local <see cref="EngineStatusChanged"/>
        /// event. Refreshes the Dashboard pill + failure banner. Fires on
        /// the UI thread (SetEngineStatus marshals), so we can touch
        /// controls directly.</summary>
        private void OnEngineStatusChanged(object sender, EventArgs e)
        {
            // A compatibility fallback may have completed after the source changed.
            if (Engine == EngineStatus.Ready)
            {
                if (LocalReaderMismatch && LocalSourceText.RequiresV6(ActiveLocalPair?.Source))
                {
                    if (IsOcrRunning?.Invoke() == true) OnToggleOCR?.Invoke();
                }
                else if (LocalReaderMismatch && !_translationRestartPending)
                    PromptRestartForTranslationChange(TranslationRestartTag);
                RefreshLocalFiles();
            }
            try { UpdateDashboardStatus(); }
            catch (Exception ex) { Logger.Log.Warn($"OnEngineStatusChanged: UpdateDashboardStatus threw: {ex.Message}"); }
            // Every engine rebuild is a chance for the GPU quarantine to have
            // engaged (warm-up over budget, or runtime recovery), so re-read it
            // here rather than only at window construction.
            try { RefreshGpuOcrControls(); }
            catch (Exception ex) { Logger.Log.Warn($"OnEngineStatusChanged: RefreshGpuOcrControls threw: {ex.Message}"); }
        }

        private void OnAppStartupStatusChanged(object sender, EventArgs e)
        {
            // SetStartupStatus marshals to the UI thread before firing, so we
            // don't need another Dispatcher hop here — but UpdateDashboardStatus
            // self-marshals anyway if called cross-thread, so this is safe even
            // if the invariant ever slips.

            var status = App.StartupStatus;
            TrackSetupSync(status, App.InitialSyncTask);

            // Ready transition means the initial paid-pack sync just completed
            // (success or failure). Re-run RefreshTranslationsAsync so the
            // Translations tab flips from "Available / Download" to
            // "Installed" without the user needing to click Refresh. The
            // initial RefreshTranslationsAsync call from SettingsWindow.Load
            // runs BEFORE the download is on disk on a fresh install, so
            // without this we leave stale inventory on screen indefinitely.
            if (status == App.InitialStartupStatus.Ready)
            {
                try { _ = RefreshTranslationsAsync(); }
                catch (Exception ex) { Logger.Log.Warn($"Post-sync RefreshTranslationsAsync failed: {ex.Message}"); }
                TryReloadAfterStartupUpdate();
            }

            try { UpdateDashboardStatus(); }
            catch (Exception ex) { Logger.Log.Warn($"OnAppStartupStatusChanged: UpdateDashboardStatus threw: {ex.Message}"); }
        }

        private void TextBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                var textBox = sender as System.Windows.Controls.TextBox;
                if (textBox != null)
                {
                    textBox.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
                }
            }
        }

        private void PreviewRegion_Click(object sender, RoutedEventArgs e)
        {
            notifyIcon.ShowRegionOverlay();
        }

        // ─── Dashboard event handlers ────────────────────────────────

        private void DashToggleOcr_Click(object sender, RoutedEventArgs e)
        {
            // Start/Stop, retry, account or packs: whatever the state card offers (SettingsWindow.Shell.cs).
            OnStateCardPrimary();
        }

        private void DashSelectRegion_Click(object sender, RoutedEventArgs e)
        {
            OnSelectRegion?.Invoke();
            // UpdateDashboardRegionInfo is called inside the delegate
        }

        private void DashShowRegion_Click(object sender, RoutedEventArgs e)
        {
            OnShowRegion?.Invoke();
        }

        // CS0162 wraps the whole body: when the feature flag is a compile-time const
        // false, every statement after the early-return is provably unreachable.
#pragma warning disable CS0162
        private void DashSelectAnswerRegion_Click(object sender, RoutedEventArgs e)
        {
            // Defense-in-depth: the UI button is hidden while the answer-translation
            // feature is disabled, but if it's somehow invoked (e.g. via automation,
            // accessibility tools, or a style override) we should no-op instead of
            // popping the region picker. The underlying ChooseAnswerRegion() API stays
            // intact — a future release will re-enable both the button and this path.
            if (!MainWindow.FeatureAnswerTranslationEnabled)
            {
                Logger.Log.Info("DashSelectAnswerRegion ignored — answer translation is temporarily disabled");
                return;
            }

            try
            {
                var notify = (System.Windows.Application.Current.MainWindow as MainWindow)?.notify as Core.UI.INotifyIcon;
                notify?.ChooseAnswerRegion();

                var region = notify?.AnswerRegion;
                if (region != null && region.Length == 4)
                {
                    Logger.Log.Info($"Answer region set: {string.Join(",", region)}");
                    Status.Content = $"Answer region: {region[0]},{region[1]} {region[2]}x{region[3]}";
                }

                UpdateDashboardRegionInfo();
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"Select answer region failed: {ex.Message}");
            }
        }
#pragma warning restore CS0162

        /// <summary>"Set automatically": the game's frame goes back to Kaption, placed on the game's window now.</summary>
        private async void DashAutoDetect_Click(object sender, RoutedEventArgs e)
        {
            DashAutoDetectButton.IsEnabled = false;
            DashAutoDetectStatus.Text = "";
            DashAutoDetectStatus.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
            try
            {
                (bool ok, string text) = await PlaceGameFrameAsync();
                if (text == null) return;
                DashAutoDetectStatus.Text = text;
                DashAutoDetectStatus.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, ok ? "SuccessBrush" : "ErrorBrush");
            }
            catch (Exception ex)
            {
                DashAutoDetectStatus.Text = L("shell_Region_DetectFailed", "\u2717 Couldn't set the frame. Try again in a moment.");
                DashAutoDetectStatus.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "ErrorBrush");
                Logger.Log.Warn($"Setting the frame automatically failed: {ex}");
            }
            finally
            {
                DashAutoDetectButton.IsEnabled = true;
            }
        }

        /// <summary>
        /// Places the game's measured dialogue block on its window (<see cref="AutoRegionService.Detect"/>, off the UI
        /// thread), then applies it as automatic. Text is what to tell the player (null: say nothing, a newer change
        /// of the frame or the game overtook the lookup).
        /// </summary>
        private async Task<(bool Placed, string Text)> PlaceGameFrameAsync()
        {
            // A drawing, typed pixels or another game picked while the lookup runs are newer than its answer: keep them.
            AreaSnapshot before = AreaSnapshot.Take();
            var result = await Task.Run(() => AutoRegionService.Detect(before.Game));
            if (!before.IsCurrent) return (false, null);

            if (!result.Success)
                return (false, result.GameMinimised ? L("shell_Region_DetectMinimised", "\u2717 The game is minimised. Bring it back and try again.")
                    : result.WindowTooSmall ? L("shell_Region_DetectTooSmall", "\u2717 The game's window is too small. Make it bigger and try again.")
                    : result.OffScreen ? L("shell_Region_DetectOffScreen", "\u2717 The game's window is partly off the screen. Move it back and try again.")
                    : result.NoGameWindow ? L("shell_Region_DetectNoGame", "\u2717 Start the game and try again.")
                    : L("shell_Region_DetectFailed", "\u2717 Couldn't set the frame. Try again in a moment."));

            // Automatic from here on: the frame follows the game's window (DialogueAreaStore).
            DialogueAreaStore.Commit(result.DialogueRegion, DialogueAreaMode.Auto, AreaOrigin.Placed, quiet: false, result.Client);

            #pragma warning disable CS0162 // feature flag is a const today
            // Only persist the answer region while the feature that reads it exists.
            // FeatureAnswerTranslationEnabled is false, so nothing consumes this value —
            // but writing it anyway had two visible effects: INotifyIcon.ShowRegionOverlay
            // drew a stray "Answer Region" rectangle unrelated to anything on screen, and
            // OverlayRegionValidator.Check probes it, so TryGateOverlayNotInRegion could
            // block starting OCR over a region no code reads. The ratio fallback emits a
            // region on every run, including when the game is not on a dialogue screen,
            // so this fired routinely rather than rarely.
            if (MainWindow.FeatureAnswerTranslationEnabled && !string.IsNullOrEmpty(result.AnswerRegion))
            {
                Config.Set("AnswerRegion", result.AnswerRegion);
                notifyIcon.AnswerRegion = result.AnswerRegion.Split(',');
            }
            #pragma warning restore CS0162

            // Show the frame on screen for 5 seconds
            notifyIcon.ShowRegionOverlay(TimeSpan.FromSeconds(5));
            UpdateDashboardRegionInfo();

            // Post-change validation: fires on the UI thread after the Region has been persisted so MainWindow can
            // compare its overlay bounds against the new capture rectangle.
            OnCaptureRegionUserChanged?.Invoke();
            return (true, string.Format(System.Globalization.CultureInfo.CurrentUICulture,
                L("shell_Region_DetectPlaced", "\u2713 Frame set to the game's dialogue ({0})"), result.Resolution));
        }

        private void DashSetupGuide_Click(object sender, RoutedEventArgs e)
        {
            OnOpenSetupWizard?.Invoke();
        }

        /// <summary>
        /// User clicked "Retry" on the engine-failure banner. Hand off to
        /// MainWindow via the <see cref="OnRetryEngineLoad"/> delegate — the
        /// handler flips status back to Loading and reruns the background
        /// Task.Run. The banner auto-hides as soon as status changes.
        /// </summary>
        private void DashEngineFailedRetry_Click(object sender, RoutedEventArgs e)
        {
            OnRetryEngineLoad?.Invoke(false);
        }

        /// <summary>
        /// User clicked "Fallback to CPU" — same retry but with
        /// <c>UseGpuOcr</c> forced off, so the DirectML path doesn't re-fail
        /// the same way. Useful when the GPU path is broken (missing
        /// DirectML.dll, RTX driver bug, etc.) but the CPU path would work.
        /// </summary>
        private void DashEngineFailedCpu_Click(object sender, RoutedEventArgs e)
        {
            OnRetryEngineLoad?.Invoke(true);
        }

        /// <summary>
        private void DashToggleSubtitle_Click(object sender, RoutedEventArgs e)
        {
            OnToggleSubtitles?.Invoke();
            // UpdateDashboardStatus is called inside the delegate
        }

        /// <summary>
        /// "Change" button on the Dashboard's Active-translation card.
        /// Jumps to the Translations tab — which is now the sole editor
        /// for Game / Input / Output since the redesign.
        /// </summary>
        private void DashChangeTranslation_Click(object sender, RoutedEventArgs e)
        {
            // Jump to the Translations tab. Match by Tag (culture-invariant),
            // not Header — the Header is a DynamicResource and resolves to the
            // user's current UI language ("Tłumaczenia" in PL, etc.).
            if (_cardState?.Kind == Shell.StartCardKind.ReaderFailed)
            {
                // "Run on the processor", or "Try again" where the first button starts translation.
                OnRetryEngineLoad?.Invoke(_cardState.Action == Shell.StartCardAction.RetryReader);
                return;
            }
            if (_cardState != null && Shell.StartCardModel.OffersAreaAsSecondFix(_cardState.Kind, _cardState.AreaAutomatic))
            {
                OpenDialogueAreaFromCheck();
                return;
            }
            if (_cardState?.OffersStartAnyway == true)
            {
                OnToggleOCR?.Invoke();
                return;
            }
            SelectTabByTag(Shell.SettingsNavigation.Game);
        }

        /// <summary>
        /// Opens <see cref="SendFeedbackWindow"/> as a modal owned by the
        /// Settings window. Second entry point to the feedback flow after
        /// the link on Setup Wizard Step 4 — Settings Dashboard is where
        /// users land most often during normal use.
        /// </summary>
        private void DashSendFeedback_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var dlg = new SendFeedbackWindow { Owner = this };
                dlg.ShowDialog();
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"DashSendFeedback: opening feedback dialog failed: {ex}");
            }
        }

        /// <summary>
        /// Opens <see cref="ReferralsWindow"/> as a modal. The dialog loads
        /// the user's code + stats on open, so failure modes (network,
        /// unauthorized) stay inside the dialog rather than leaking here.
        /// </summary>
        private void DashReferrals_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var dlg = new ReferralsWindow { Owner = this };
                dlg.ShowDialog();
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"DashReferrals: opening referrals dialog failed: {ex}");
            }
        }

        /// <summary>
        /// Resource-lookup helper with a guaranteed English fallback so a
        /// missing key never surfaces as a WPF error glyph in the UI.
        /// Mirrors the same helper in SendFeedbackWindow / ReferralsWindow.
        /// </summary>
        // Status colours come from the design tokens (AA contrast on white).
        private System.Windows.Media.Brush StatusBrush(string key) =>
            TryFindResource(key) as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.Gray;

        private static string L(string key, string fallback)
            => System.Windows.Application.Current?.TryFindResource(key) as string ?? fallback;

        /// <summary>L() with {0}, {1}… filled in; a translation whose placeholders don't parse falls back to the English.</summary>
        private static string FormatL(string key, string fallback, params object[] args)
        {
            try { return string.Format(CultureInfo.CurrentCulture, L(key, fallback), args); }
            catch (FormatException) { return string.Format(CultureInfo.CurrentCulture, fallback, args); }
        }

        private void ShowSignInRequired() => GI_Subtitles.Views.ModernDialog.Warn(
            owner: this,
            title: L("Dialog_SignInRequired_Title", "Sign in required"),
            body: L("Dialog_SignInRequired_Body", "Sign in to your Kaption account to download translation packs."));

        /// <summary>
        /// Prompt the user to restart after a game switch, localized and
        /// guarded against every exception path. Call after writing the new
        /// value to Config["Game"] — if the user declines, the change still
        /// applies on next launch, so we never "lose" their click.
        ///
        /// Why a restart at all: MainWindow caches the Game key at
        /// construction (MainWindow.xaml.cs line 218), per-game bootstrap
        /// (EnsureGameDataReadyAsync) only runs from SettingsWindow.Load,
        /// and the dialogue-engine/per-game strategy is selected once at
        /// startup. A clean process is the only reliable path until we
        /// refactor those to re-read live.
        /// </summary>
        /// <param name="oldGame">Previous Config["Game"] tag (e.g. "Genshin").</param>
        /// <param name="newGame">Newly selected Config["Game"] tag (e.g. "StarRail").</param>
        private void PromptRestartForGameChange(string oldGame, string newGame)
        {
            try
            {
                string title = L("Dialog_RestartGame_Title", "Restart to switch games");
                string bodyFmt = L("Dialog_RestartGame_Body",
                    "Switching from {0} to {1}. Kaption needs a restart to finish loading the new game's data — some features won't work correctly until it does. Restart now?");
                string primary = L("Dialog_RestartGame_Restart", "Restart now");
                string secondary = L("Dialog_RestartGame_Later", "Later");

                // Prefer the localized friendly name (Game_Genshin → "Genshin Impact")
                // with a clean fallback to the raw tag so an unrecognized Config
                // value still renders something readable.
                string oldLabel = L("Game_" + (oldGame ?? ""), oldGame ?? "");
                string newLabel = L("Game_" + (newGame ?? ""), newGame ?? "");
                string body = string.Format(bodyFmt, oldLabel, newLabel);

                GI_Subtitles.Views.AppRestartPrompt.PromptAndRestart(
                    owner: this,
                    title: title,
                    body: body,
                    restartButtonText: primary,
                    laterButtonText: secondary,
                    severity: GI_Subtitles.Views.DialogSeverity.Question,
                    onDeferred: MarkTranslationRestartPending);
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"PromptRestartForGameChange: {ex.Message}");
            }
        }

        private static string HumanLang(string code)
        {
            if (string.IsNullOrEmpty(code)) return "?";
            switch (code.ToUpperInvariant())
            {
                case "PL":  return "Polski";
                case "EN":  return "English";
                case "DE":  return "Deutsch";
                case "ES":  return "Español";
                case "FR":  return "Français";
                case "ID":  return "Bahasa Indonesia";
                case "IT":  return "Italiano";
                case "JP":  return "日本語";
                case "KR":  return "한국어";
                case "PT":  return "Português";
                case "RU":  return "Русский";
                case "TH":  return "ไทย";
                case "TR":  return "Türkçe";
                case "VI":  return "Tiếng Việt";
                case "CHS": return "简体中文";
                case "CHT": return "繁體中文";
                default:    return code;
            }
        }

        /// <summary>
        /// Updates the region info display on the Dashboard tab.
        /// </summary>
        public void UpdateDashboardRegionInfo()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(UpdateDashboardRegionInfo));
                return;
            }

            try
            {
                if (DashRegionInfo == null) return;

                string regionStr = Config.Get<string>("Region", "");
                if (!CaptureRegionValidator.TryParse(regionStr, out int x, out int y, out int width, out int height))
                {
                    // Automatic mode with nothing saved: Kaption places the frame when the game shows up.
                    DashRegionInfo.Text = DialogueAreaStore.Mode == DialogueAreaMode.Auto
                        ? L("Dash_Region_AutoPending", "Kaption sets the frame by itself once the game is running.")
                        : TryFindResource("Dash_Region_NotSet") as string ?? "Not set";
                }
                else
                {
                    DashRegionInfo.Text = string.Format(CultureInfo.CurrentUICulture,
                        L("shell_Region_Set_Format", "{0} × {1} px at {2}, {3}"), width, height, x, y);
                    _ = UpdateRegionPreviewAsync();
                }

                // Show answer region info if configured
                string answerStr = Config.Get<string>("AnswerRegion", "");
                if (MainWindow.FeatureAnswerTranslationEnabled &&
                    CaptureRegionValidator.TryParse(answerStr, out int ax, out int ay, out int aw, out int ah))
                {
                    DashRegionInfo.Text += $"\nAnswer: X: {ax}   Y: {ay}   W: {aw}   H: {ah}";
                }

                ShowFrameBoxes();
                SyncExactFrameCheck();
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"UpdateDashboardRegionInfo error: {ex}");
            }
        }

        private bool _suppressSliderUpdate = false;

        /// <summary>
        /// Per-game default for the vertical overlay pad, in WPF logical pixels.
        ///
        /// <para>This has to be the same value MainWindow lays the overlay out
        /// with. It used to be the literal <c>-140</c> at three sites here while
        /// MainWindow resolved it per game, so on ZZZ (default −180) the slider
        /// would have shown a position the overlay never actually used — and
        /// worse, the first nudge of the slider would have written the wrong
        /// number into Config and moved the overlay for real.</para>
        /// </summary>
        private static int DefaultPadVertical =>
            Services.Detection.GameRegionProfile.ForCurrentGame().SubtitlePadVertical;

        private void PadVerticalSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressSliderUpdate || PadTextBox == null) return;
            int pad = (int)e.NewValue;
            PadTextBox.Text = pad.ToString();
            int padHorizontal = Config.GetPadHorizontal(0);
            Config.Set("Pad", new int[] { pad, padHorizontal });
            UpdateMainWindowPosition();
        }

        private void PadHorizontalSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressSliderUpdate || PadHorizontalTextBox == null) return;
            int padHorizontal = (int)e.NewValue;
            PadHorizontalTextBox.Text = padHorizontal.ToString();
            int pad = Config.GetPad(DefaultPadVertical);
            Config.Set("Pad", new int[] { pad, padHorizontal });
            UpdateMainWindowPosition();
        }

        private void PadTextBox_LostFocus(object sender, RoutedEventArgs e)
        {
            if (int.TryParse(PadTextBox.Text, out int pad))
            {
                _suppressSliderUpdate = true;
                PadVerticalSlider.Value = Math.Max(PadVerticalSlider.Minimum, Math.Min(PadVerticalSlider.Maximum, pad));
                _suppressSliderUpdate = false;
                int padHorizontal = Config.GetPadHorizontal(0);
                Config.Set("Pad", new int[] { pad, padHorizontal });
                UpdateMainWindowPosition();
                OnOverlaySizeUserChanged?.Invoke();
            }
        }

        private void PadHorizontalTextBox_LostFocus(object sender, RoutedEventArgs e)
        {
            if (int.TryParse(PadHorizontalTextBox.Text, out int padHorizontal))
            {
                _suppressSliderUpdate = true;
                PadHorizontalSlider.Value = Math.Max(PadHorizontalSlider.Minimum, Math.Min(PadHorizontalSlider.Maximum, padHorizontal));
                _suppressSliderUpdate = false;
                int pad = Config.GetPad(DefaultPadVertical);
                Config.Set("Pad", new int[] { pad, padHorizontal });
                UpdateMainWindowPosition();
                OnOverlaySizeUserChanged?.Invoke();
            }
        }

        // Legacy +/- handlers (hidden buttons, kept for compatibility)
        private void PadVerticalIncrease_Click(object sender, RoutedEventArgs e) { }
        private void PadVerticalDecrease_Click(object sender, RoutedEventArgs e) { }
        private void PadHorizontalIncrease_Click(object sender, RoutedEventArgs e) { }
        private void PadHorizontalDecrease_Click(object sender, RoutedEventArgs e) { }

        // --- Display Zone handlers ---

        private void MaxHeightSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressSliderUpdate || MaxHeightTextBox == null) return;
            int val = (int)e.NewValue;
            if (val <= (int)MaxHeightSlider.Minimum)
            {
                MaxHeightTextBox.Text = "Auto";
                Config.Set("MaxOverlayHeight", 0);
            }
            else
            {
                MaxHeightTextBox.Text = val.ToString();
                Config.Set("MaxOverlayHeight", val);
            }
            UpdateMainWindowLayout();
        }

        private void MaxHeightTextBox_LostFocus(object sender, RoutedEventArgs e)
        {
            if (MaxHeightTextBox.Text.Trim().Equals("Auto", StringComparison.OrdinalIgnoreCase) || MaxHeightTextBox.Text.Trim() == "0")
            {
                _suppressSliderUpdate = true;
                MaxHeightSlider.Value = MaxHeightSlider.Minimum;
                _suppressSliderUpdate = false;
                MaxHeightTextBox.Text = "Auto";
                Config.Set("MaxOverlayHeight", 0);
            }
            else if (int.TryParse(MaxHeightTextBox.Text, out int val) && val > 0)
            {
                _suppressSliderUpdate = true;
                MaxHeightSlider.Value = Math.Max(MaxHeightSlider.Minimum, Math.Min(MaxHeightSlider.Maximum, val));
                _suppressSliderUpdate = false;
                Config.Set("MaxOverlayHeight", val);
            }
            OnOverlaySizeUserChanged?.Invoke();
        }

        private void MaxWidthSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressSliderUpdate || MaxWidthTextBox == null) return;
            int val = (int)e.NewValue;
            if (val <= (int)MaxWidthSlider.Minimum)
            {
                MaxWidthTextBox.Text = "Auto";
                Config.Set("MaxOverlayWidth", 0);
            }
            else
            {
                MaxWidthTextBox.Text = val.ToString();
                Config.Set("MaxOverlayWidth", val);
            }
            UpdateMainWindowLayout();
        }

        private void MaxWidthTextBox_LostFocus(object sender, RoutedEventArgs e)
        {
            if (MaxWidthTextBox.Text.Trim().Equals("Auto", StringComparison.OrdinalIgnoreCase) || MaxWidthTextBox.Text.Trim() == "0")
            {
                _suppressSliderUpdate = true;
                MaxWidthSlider.Value = MaxWidthSlider.Minimum;
                _suppressSliderUpdate = false;
                MaxWidthTextBox.Text = "Auto";
                Config.Set("MaxOverlayWidth", 0);
            }
            else if (int.TryParse(MaxWidthTextBox.Text, out int val) && val > 0)
            {
                _suppressSliderUpdate = true;
                MaxWidthSlider.Value = Math.Max(MaxWidthSlider.Minimum, Math.Min(MaxWidthSlider.Maximum, val));
                _suppressSliderUpdate = false;
                Config.Set("MaxOverlayWidth", val);
            }
            OnOverlaySizeUserChanged?.Invoke();
        }

        private void AutoShrinkCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            // XAML's IsChecked="True" fires this inside InitializeComponent, before the saved value is shown: writing
            // then would turn a saved "off" back on at every launch.
            if (!IsInitialized) return;
            Config.Set("AutoShrinkText", AutoShrinkCheckBox.IsChecked == true);
            UpdateMainWindowLayout();
        }

        // --- Font handlers ---

        private void FontSizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressSliderUpdate || FontSizeTextBox == null) return;
            int val = (int)e.NewValue;
            FontSizeTextBox.Text = val.ToString();
            Config.Set("Size", val);
            UpdateMainWindowLayout();
        }

        private void FontSizeTextBox_LostFocus(object sender, RoutedEventArgs e)
        {
            if (int.TryParse(FontSizeTextBox.Text, out int val) && val >= 10 && val <= 36)
            {
                _suppressSliderUpdate = true;
                FontSizeSlider.Value = val;
                _suppressSliderUpdate = false;
                Config.Set("Size", val);
                UpdateMainWindowLayout();
            }
        }

        private void FontFamilyComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // The XAML's selected item fires this inside InitializeComponent, and the constructor shows the saved face
            // under _suppressSliderUpdate: only a user's pick writes.
            if (!IsInitialized || _suppressSliderUpdate || _syncingLook) return;
            if (FontFamilyComboBox.SelectedItem is ComboBoxItem item && item.Tag is string fontName)
            {
                Config.Set(Services.Rendering.OverlayStyle.FontKey, fontName);
                OverlayLookChanged(syncControls: false);
            }
        }

        private void UpdateMainWindowPosition() => OverlayLookChanged(syncControls: false);

        /// <summary>
        /// Trigger layout recalculation on the main window (for display zone changes).
        /// </summary>
        private void UpdateMainWindowLayout() => OverlayLookChanged(syncControls: false);

        /// <summary>
        /// The four boxes show the saved frame, and stay empty until there is one: made-up numbers there looked like a
        /// frame, and tabbing through them saved them as the player's own. Numbers being typed are left alone.
        /// </summary>
        private void ShowFrameBoxes()
        {
            var boxes = new[] { RegionX, RegionY, RegionWidth, RegionHeight };
            if (boxes.Any(b => b == null) || (boxes.Any(b => b.IsKeyboardFocused) && FrameInBoxes() != _shownFrame)) return;
            string region = Config.Get<string>("Region", "");
            string[] numbers = CaptureRegionValidator.TryParse(region, out _, out _, out _, out _) ? region.Split(',') : new[] { "", "", "", "" };
            for (int i = 0; i < boxes.Length; i++) boxes[i].Text = numbers[i].Trim();
            _shownFrame = FrameInBoxes();
        }

        // What Kaption itself last put in the four boxes: anything else in them was typed.
        private string _shownFrame = ",,,";

        private string FrameInBoxes() => $"{RegionX.Text.Trim()},{RegionY.Text.Trim()},{RegionWidth.Text.Trim()},{RegionHeight.Text.Trim()}";

        private void RegionField_LostFocus(object sender, RoutedEventArgs e)
        {
            string region = FrameInBoxes();
            // Boxes that lose focus unchanged are not a choice: only a real edit makes the area "exactly as typed". Kaption
            // may have moved its own frame while the player stood in a box, so the old numbers go, never into the settings.
            if (region == _shownFrame)
            {
                ShowFrameBoxes();
                return;
            }
            if (!CaptureRegionValidator.TryParse(region, out _, out _, out _, out _)) return;
            _shownFrame = region;
            if (region == Config.Get<string>("Region", "")) return;
            DialogueAreaStore.Commit(region, DialogueAreaMode.Exact, AreaOrigin.Typed, quiet: false);
            OnCaptureRegionUserChanged?.Invoke();
        }

        private bool _syncingExactFrame;

        /// <summary>One of the two buttons under a note about the player's frame; the button's tag says which answer it is.</summary>
        private async void StateCardNote_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is not Shell.RegionNoteAction action) return;
            try
            {
                switch (action)
                {
                    case Shell.RegionNoteAction.KeepWidened:
                        DialogueAreaStore.KeepWidened();
                        break;
                    case Shell.RegionNoteAction.KeepExact:
                        ApplyKeepExact(true);
                        return;
                    case Shell.RegionNoteAction.KeepMine:
                        DialogueAreaStore.KeepMine();
                        break;
                    case Shell.RegionNoteAction.UseGameFrame:
                        (bool placed, string text) = await PlaceGameFrameAsync();
                        if (!placed && text != null)
                            GI_Subtitles.Views.ModernDialog.Warn(this, L("shell_Region_Title", "Dialogue frame"), text.TrimStart('\u2717', ' '));
                        break;
                }
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Frame note answer {action} failed: {ex.Message}");
            }
            UpdateDashboardRegionInfo();
            UpdateDashboardStatus();
        }

        private void RegionExactCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_syncingExactFrame) return;
            ApplyKeepExact(RegionExactCheck.IsChecked == true);
        }

        // The frame may change (the drawing a widen replaced), also mid-translation: the same follow-up as typed pixels.
        private void ApplyKeepExact(bool on)
        {
            try
            {
                if (DialogueAreaStore.KeepExact(on)) OnCaptureRegionUserChanged?.Invoke();
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Keep exactly my frame ({on}) failed: {ex.Message}");
            }
            UpdateDashboardRegionInfo();
            UpdateDashboardStatus();
        }

        /// <summary>
        /// The frame card says who keeps the frame (Kaption, or the player: a drawing Kaption may widen, or one it leaves
        /// alone), the checkbox shows the store's mode, and only a frame the player drew or typed offers it. Beside a
        /// widened frame the checkbox says it brings the smaller drawing back.
        /// </summary>
        private void SyncExactFrameCheck()
        {
            if (RegionExactCheck == null || RegionExactPanel == null) return;
            _syncingExactFrame = true;
            try
            {
                ApplyFrameModeTo(FindName, DialogueAreaStore.Mode, DialogueArea.Parse(DialogueAreaStore.Region) != null,
                    DialogueAreaStore.IsWidened, L);
            }
            finally
            {
                _syncingExactFrame = false;
            }
        }

        /// <summary>
        /// Fills the frame card's named elements for how the frame is kept. Static so the render tests run the same code on
        /// the window's XAML that the app runs. The caller holds <see cref="_syncingExactFrame"/> while it sets the checkbox.
        /// </summary>
        internal static void ApplyFrameModeTo(Func<string, object> find, DialogueAreaMode mode, bool saved, bool widened, Func<string, string, string> L)
        {
            if (find("RegionExactCheck") is System.Windows.Controls.CheckBox check) check.IsChecked = mode == DialogueAreaMode.Exact;
            if (find("RegionExactPanel") is UIElement panel)
                panel.Visibility = mode != DialogueAreaMode.Auto && saved ? Visibility.Visible : Visibility.Collapsed;
            if (find("RegionExactHint") is System.Windows.Controls.TextBlock hint)
                hint.Text = widened
                    ? L("shell_Region_KeepExact_Hint_Widened", "Brings back the smaller frame you drew before Kaption widened it. Kaption won't widen it again, even if longer lines don't fit in it.")
                    : L("shell_Region_KeepExact_Hint", "Kaption won't widen your frame, even if longer lines don't fit in it.");
            if (find("RegionModeText") is System.Windows.Controls.TextBlock line)
                line.Text = mode switch
                {
                    DialogueAreaMode.Exact => L("shell_Region_Mode_Exact", "By hand. This is your frame; Kaption leaves it alone."),
                    DialogueAreaMode.Hand => L("shell_Region_Mode_Hand", "By hand. This is your frame, but Kaption widens it if it cuts off longer lines."),
                    _ => L("shell_Region_Mode_Auto", "Automatic. Kaption keeps the frame on the game's window."),
                };
            // Back to automatic is the main button only while the frame is the player's.
            if (find("DashAutoDetectButton") is FrameworkElement button)
                button.SetResourceReference(FrameworkElement.StyleProperty, mode == DialogueAreaMode.Auto && saved ? "SecondaryButton" : "ModernButton");
        }

        private void OcrIntervalTextBox_LostFocus(object sender, RoutedEventArgs e)
        {
            // 50 ms is the floor: at 20 FPS the OCR thread can just about keep
            // up on a GPU-accelerated setup; anything lower starts dropping
            // frames and wastes battery. Ceiling stays 1000 ms — beyond that the
            // typewriter lag is user-visible. Bounds come from GameOcrTuning so
            // the box cannot accept a value the resolver would silently rewrite.
            CommitOcrPacingBox(
                OcrIntervalTextBox, "OcrInterval",
                Services.Detection.GameOcrTuning.MinOcrIntervalMs,
                Services.Detection.GameOcrTuning.MaxOcrIntervalMs,
                ref _seededOcrInterval);
        }

        private void UiRefreshTextBox_LostFocus(object sender, RoutedEventArgs e)
        {
            if (int.TryParse(UiRefreshTextBox.Text, out int val))
            {
                val = Math.Max(100, Math.Min(1000, val));
                UiRefreshTextBox.Text = val.ToString();
                Config.Set("UiRefreshInterval", val);
                // Apply live — update the UI timer interval without restart
                var main = System.Windows.Application.Current.MainWindow as MainWindow;
                if (main != null)
                    main.UITimer.Interval = new TimeSpan(0, 0, 0, 0, val);
            }
        }

        private void StabilityWindowTextBox_LostFocus(object sender, RoutedEventArgs e)
        {
            CommitOcrPacingBox(
                StabilityWindowTextBox, "StabilityWindow",
                Services.Detection.GameOcrTuning.MinStabilityWindow,
                Services.Detection.GameOcrTuning.MaxStabilityWindow,
                ref _seededStabilityWindow);
        }

        // ── OCR pacing boxes ──────────────────────────────────────────────
        //
        // These two write Config keys that OUTRANK the per-game profile, for
        // every game at once — GameOcrTuning consults Config.Has before it ever
        // looks at GameRegionProfile, and Config is a single flat namespace with
        // no game dimension. So a pinned OcrInterval tuned for Genshin also
        // governs Star Rail and ZZZ.
        //
        // The boxes are seeded with the RESOLVED value, which means they show
        // the profile default and cannot visually distinguish it from a pin.
        // Combined with a LostFocus handler that wrote unconditionally, opening
        // Settings, expanding Advanced, clicking into a box and clicking away
        // WITHOUT TYPING was enough to freeze that game's default as a permanent
        // global pin. Nothing surfaced it afterwards; the box looked identical.
        //
        // Hence: remember what was seeded, and persist only a real edit. A value
        // the user restores to the resolved default removes the key instead of
        // re-pinning it, so the profile takes over again — the same "defer to
        // the game profile" position ConfigMigrations v1 and v2 encode.

        private string _seededOcrInterval;
        private string _seededStabilityWindow;

        /// <summary>
        /// Shows the currently resolved pacing and records it as the baseline
        /// for edit detection. Called at construction and again on every game
        /// switch, because the resolved value is per-game and a stale box is
        /// what turns into a cross-game pin.
        /// </summary>
        private void SeedOcrPacingBoxes()
        {
            if (OcrIntervalTextBox != null)
            {
                _seededOcrInterval = Services.Detection.GameOcrTuning.OcrIntervalMs()
                    .ToString(System.Globalization.CultureInfo.InvariantCulture);
                OcrIntervalTextBox.Text = _seededOcrInterval;
            }

            if (StabilityWindowTextBox != null)
            {
                _seededStabilityWindow = Services.Detection.GameOcrTuning.StabilityWindow()
                    .ToString(System.Globalization.CultureInfo.InvariantCulture);
                StabilityWindowTextBox.Text = _seededStabilityWindow;
            }
        }

        private static void CommitOcrPacingBox(
            System.Windows.Controls.TextBox box, string configKey, int min, int max, ref string seeded)
        {
            if (box == null) return;

            if (!int.TryParse(box.Text, System.Globalization.NumberStyles.Integer,
                              System.Globalization.CultureInfo.InvariantCulture, out int val))
            {
                box.Text = seeded;   // unparseable: restore, never persist
                return;
            }

            val = Math.Max(min, Math.Min(max, val));
            string text = val.ToString(System.Globalization.CultureInfo.InvariantCulture);
            box.Text = text;

            if (text == seeded) return;   // focus visit with no edit — leave Config alone

            int resolvedWithoutPin = ResolvedPacingWithoutPin(configKey);
            if (val == resolvedWithoutPin)
            {
                // Back to what the profile recommends: drop the pin so future
                // profile changes reach this user, rather than freezing today's
                // number forever.
                Config.Remove(configKey);
                Logger.Log.Info($"OCR pacing: {configKey} set back to the per-game default ({val}); pin removed.");
            }
            else
            {
                Config.Set(configKey, val);
                Logger.Log.Info($"OCR pacing: {configKey} pinned to {val} (overrides the per-game default for ALL games).");
            }

            seeded = text;
        }

        /// <summary>What the resolver would return for this knob if the user
        /// had never pinned it — i.e. the per-game profile value.</summary>
        private static int ResolvedPacingWithoutPin(string configKey)
        {
            var profile = Services.Detection.GameRegionProfile.Get(Config.Get<string>("Game", "Genshin"));
            switch (configKey)
            {
                case "OcrInterval":
                    return profile.OcrIntervalMs ?? Services.Detection.GameOcrTuning.DefaultOcrIntervalMs;
                case "StabilityWindow":
                    return profile.StabilityWindowFrames ?? Services.Detection.GameOcrTuning.DefaultStabilityWindow;
                default:
                    return int.MinValue;   // never equal to a clamped value
            }
        }

        /// <param name="tag">Set when a reload could have applied the change: a later successful reload settles the request.</param>
        private void PromptRestartForTranslationChange(string tag = null)
        {
            try
            {
                GI_Subtitles.Views.AppRestartPrompt.PromptAndRestart(
                    owner: this,
                    title: L("Dialog_RestartTranslation_Title", "Restart to apply translation"),
                    body: L("Dialog_RestartTranslation_Body",
                        "Kaption needs a restart to load the selected OCR language and translation index. Until then, the running translator still uses the previous selection."),
                    restartButtonText: L("Dialog_RestartGame_Restart", "Restart now"),
                    laterButtonText: L("Dialog_RestartGame_Later", "Later"),
                    severity: GI_Subtitles.Views.DialogSeverity.Question,
                    onDeferred: MarkTranslationRestartPending,
                    tag: tag);
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"PromptRestartForTranslationChange: {ex.Message}");
            }
        }

        private void InitializeOcrModelSelector()
        {
            if (OcrModelComboBox == null) return;

            string configured = OcrModelProfiles.NormalizeId(
                Config.Get("OcrModelProfile", OcrModelProfiles.RecommendedId));

            try
            {
                OcrModelComboBox.SelectionChanged -= OcrModelComboBox_SelectionChanged;
                var item = OcrModelComboBox.Items.Cast<ComboBoxItem>()
                    .FirstOrDefault(i => string.Equals(
                        i.Tag?.ToString(), configured, StringComparison.OrdinalIgnoreCase));
                if (item != null)
                    OcrModelComboBox.SelectedItem = item;
            }
            finally
            {
                OcrModelComboBox.SelectionChanged += OcrModelComboBox_SelectionChanged;
            }

            UpdateOcrModelDescription(configured);
            RefreshGpuOcrControls();
        }

        private void OcrModelComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!(OcrModelComboBox?.SelectedItem is ComboBoxItem selected)) return;

            string selectedId = OcrModelProfiles.NormalizeId(selected.Tag?.ToString());
            UpdateOcrModelDescription(selectedId);

            string previousId = OcrModelProfiles.NormalizeId(
                Config.Get("OcrModelProfile", OcrModelProfiles.RecommendedId));
            if (string.Equals(previousId, selectedId, StringComparison.OrdinalIgnoreCase))
                return;

            Config.Set("OcrModelProfile", selectedId);
            Logger.Log.Info($"OCR model profile changed: {previousId} -> {selectedId}; restart required.");
            if (OcrModelRestartHint != null)
                OcrModelRestartHint.Visibility = Visibility.Visible;
        }

        /// <summary>
        /// Reflects <c>UseGpuOcr</c> and the current quarantine state into the
        /// OCR-model card. Called during window setup and again on every
        /// engine-status transition, so a quarantine engaged mid-session shows
        /// up without a restart.
        /// </summary>
        private void RefreshGpuOcrControls()
        {
            if (UseGpuOcrCheckBox == null) return;

            bool quarantined = OcrGpuQuarantine.IsActiveForCurrentVersion();
            try
            {
                UseGpuOcrCheckBox.Checked -= UseGpuOcrCheckBox_Changed;
                UseGpuOcrCheckBox.Unchecked -= UseGpuOcrCheckBox_Changed;
                UseGpuOcrCheckBox.IsChecked = Config.Get("UseGpuOcr", true);
            }
            finally
            {
                UseGpuOcrCheckBox.Checked += UseGpuOcrCheckBox_Changed;
                UseGpuOcrCheckBox.Unchecked += UseGpuOcrCheckBox_Changed;
            }

            if (OcrGpuQuarantineHint != null)
            {
                OcrGpuQuarantineHint.Visibility = quarantined
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
            UpdateEngineCard();
        }

        /// <summary>
        /// The GPU toggle. Ticking it is an explicit "try DirectML again", so
        /// it also lifts the persistent quarantine — otherwise a machine that
        /// once measured as unfit would stay on the CPU until the next release
        /// no matter what the user does.
        /// </summary>
        private void UseGpuOcrCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            bool enabled = UseGpuOcrCheckBox?.IsChecked == true;
            Config.Set("UseGpuOcr", enabled);
            if (enabled)
                OcrGpuQuarantine.Clear("user re-enabled GPU acceleration in Settings");

            Logger.Log.Info($"UseGpuOcr changed to {enabled}; restart required to rebuild the OCR engine.");
            if (OcrGpuQuarantineHint != null)
                OcrGpuQuarantineHint.Visibility = Visibility.Collapsed;
            UpdateEngineCard();
            RefreshPcCheckLine();
            if (OcrModelRestartHint != null)
                OcrModelRestartHint.Visibility = Visibility.Visible;
        }

        private void UpdateOcrModelDescription(string profileId)
        {
            if (OcrModelDescription == null) return;

            string resourceKey = OcrModelProfiles.NormalizeId(profileId) == OcrModelProfiles.CompatibilityId
                ? "Settings_OcrModel_V4_Description"
                : "Settings_OcrModel_V6_Description";
            OcrModelDescription.SetResourceReference(
                System.Windows.Controls.TextBlock.TextProperty, resourceKey);
        }

        private void AutoStartCheckBox_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsUserChange) return;
            bool on = AutoStartCheckBox.IsChecked == true;
            // The one door the tray, the news card and setup use too: stored and applied at once, the other places follow.
            Services.Startup.StartWithWindowsSwitch.Default.Set(on, "Gra i napisy");
        }

        private void EnableAnswerTranslationCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            Config.Set("EnableAnswerTranslation", EnableAnswerTranslationCheckBox.IsChecked == true);
        }

        // ───────────────────────────────────────────────────────────────────
        //  Crash reporting opt-in
        // ───────────────────────────────────────────────────────────────────

        private bool _syncingCrashCheckBox;

        /// <summary>Shows the stored answer without answering anything (the privacy question may have changed it).</summary>
        internal void SyncCrashCheckBox()
        {
            if (CrashReportingCheckBox == null) return;
            _syncingCrashCheckBox = true;
            try { CrashReportingCheckBox.IsChecked = GI_Subtitles.Services.Observability.CrashConsent.Default.Enabled; }
            finally { _syncingCrashCheckBox = false; }
        }

        private void CrashReportingCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            if (_syncingCrashCheckBox) return;
            bool enabled = CrashReportingCheckBox.IsChecked == true;
            // The box sits next to the current text: either answer is an answer to it, and takes effect at once.
            try { GI_Subtitles.Services.Observability.CrashConsent.Default.Answer(enabled, "Help › Privacy"); }
            catch (Exception ex) { Logger.Log.Warn($"CrashReporting refresh failed: {ex.Message}"); }
        }

        // ───────────────────────────────────────────────────────────────────
        //  Auto-update banner — called from MainWindow.HandleUpdateCheckResult.
        //  All UI lives here; MainWindow owns the UpdateService logic.
        // ───────────────────────────────────────────────────────────────────

        private Action _onUpdateBannerInstall;
        private Func<System.Threading.Tasks.Task> _onUpdateBannerWhatsNew;
        private Action _onUpdateBannerRemind;
        private System.Windows.Threading.DispatcherTimer _updateBannerAutoDismissTimer;

        /// <summary>
        /// Fetch admin broadcast announcements and render them above the
        /// Dashboard. Non-blocking — any network / API failure is logged
        /// and the section stays hidden; the user doesn't see a scary
        /// error banner for a feature that may simply not have any
        /// announcements live.
        ///
        /// Currently one-shot on window open. A periodic refresh (30 min?)
        /// can be added later if admins start publishing time-sensitive
        /// announcements mid-session.
        /// </summary>
        private async Task LoadAnnouncementsAsync()
        {
            try
            {
                var api = new Services.Network.KaptionApiClient();
                var items = await api.GetAnnouncementsAsync(CancellationToken.None).ConfigureAwait(true);
                if (items == null || items.Count == 0) return;

                // Back to UI thread — ConfigureAwait(true) above preserves it,
                // but be defensive: Dispatcher.CheckAccess() covers us if the
                // API call returned synchronously from a worker pool thread.
                if (!Dispatcher.CheckAccess())
                {
                    await Dispatcher.InvokeAsync(() => RenderAnnouncementBanners(items));
                }
                else
                {
                    RenderAnnouncementBanners(items);
                }
            }
            catch (Exception ex)
            {
                // Expected failures: offline, backend down, CORS / DNS issues.
                // None are user-actionable — log at Info so we don't raise
                // false alarm in crash telemetry.
                Logger.Log.Info($"Announcements: fetch skipped ({ex.GetType().Name}: {ex.Message}).");
            }
        }

        private void RenderAnnouncementBanners(IReadOnlyList<Services.Network.AnnouncementPublic> items)
        {
            if (AnnouncementsStack == null) return;
            AnnouncementsStack.Children.Clear();
            // A banner the player closed stays closed (Ui.DismissedAnnouncements).
            var visible = GI_Subtitles.Views.Shell.AnnouncementDismissals.Visible(items, a => a.Id, GI_Subtitles.Views.Shell.AnnouncementDismissals.Load());
            foreach (var item in visible)
            {
                AnnouncementsStack.Children.Add(BuildAnnouncementBorder(item));
            }
            AnnouncementsStack.Visibility = visible.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>
        /// Split announcement text on the <c>&lt;br&gt;</c>, <c>&lt;br/&gt;</c>,
        /// <c>&lt;br /&gt;</c> markers admins type in the editor, inserting a
        /// WPF <see cref="System.Windows.Documents.LineBreak"/> between the
        /// resulting segments. Deliberately narrow: we do NOT parse general
        /// HTML — any other tag renders verbatim so admins can't accidentally
        /// (or intentionally) inject styling. This matches what most admins
        /// expect when they type "line 1&lt;br&gt;line 2" into a freeform
        /// body field.
        /// </summary>
        private static void AppendInlinesWithLineBreaks(System.Windows.Controls.TextBlock block, string text)
        {
            block.Inlines.Clear();
            if (string.IsNullOrEmpty(text)) return;

            // Pattern covers <br>, <br/>, <br /> with any spacing / casing.
            var parts = System.Text.RegularExpressions.Regex.Split(
                text, @"<br\s*/?>", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            for (int i = 0; i < parts.Length; i++)
            {
                if (i > 0) block.Inlines.Add(new System.Windows.Documents.LineBreak());
                if (!string.IsNullOrEmpty(parts[i])) block.Inlines.Add(new Run(parts[i]));
            }
        }

        private Border BuildAnnouncementBorder(Services.Network.AnnouncementPublic a)
        {
            // Severity → palette. Unknown severity renders as info so future
            // migrations (e.g. a new "celebration" severity) don't break
            // layout with a dead banner.
            System.Windows.Media.Color bg, border, title;
            switch ((a?.Severity ?? "info").ToLowerInvariant())
            {
                case "critical":
                    bg = System.Windows.Media.Color.FromRgb(0x4A, 0x1E, 0x1E);
                    border = System.Windows.Media.Color.FromRgb(0xDB, 0x3B, 0x3B);
                    title = System.Windows.Media.Color.FromRgb(0xFF, 0xDD, 0xDD);
                    break;
                case "warn":
                    bg = System.Windows.Media.Color.FromRgb(0x4A, 0x3A, 0x1E);
                    border = System.Windows.Media.Color.FromRgb(0xDB, 0xA0, 0x3B);
                    title = System.Windows.Media.Color.FromRgb(0xFF, 0xEB, 0xB5);
                    break;
                default: // info
                    bg = System.Windows.Media.Color.FromRgb(0x1E, 0x2A, 0x4A);
                    border = System.Windows.Media.Color.FromRgb(0x3B, 0x5B, 0xDB);
                    title = System.Windows.Media.Color.FromRgb(0xDD, 0xE4, 0xFF);
                    break;
            }
            var body = System.Windows.Media.Color.FromRgb(0xA9, 0xB4, 0xD8);

            // NOTE: fully-qualified TextBlock because this file also has
            // `using PaddleOCRSharp;` at the top, which defines its own
            // PaddleOCRSharp.TextBlock (OCR-result record). CS0104 otherwise.
            var panel = new StackPanel();
            var titleBlock = new System.Windows.Controls.TextBlock
            {
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(title),
                TextWrapping = TextWrapping.Wrap,
            };
            AppendInlinesWithLineBreaks(titleBlock, a?.Title ?? string.Empty);
            panel.Children.Add(titleBlock);
            if (!string.IsNullOrEmpty(a?.Body))
            {
                var bodyBlock = new System.Windows.Controls.TextBlock
                {
                    FontSize = 11,
                    Foreground = new SolidColorBrush(body),
                    Margin = new Thickness(0, 2, 0, 0),
                    TextWrapping = TextWrapping.Wrap,
                };
                AppendInlinesWithLineBreaks(bodyBlock, a.Body);
                panel.Children.Add(bodyBlock);
            }
            if (!string.IsNullOrEmpty(a?.LinkUrl) && !string.IsNullOrEmpty(a?.LinkLabel))
            {
                var link = new System.Windows.Documents.Hyperlink(new Run(a.LinkLabel))
                {
                    NavigateUri = new Uri(a.LinkUrl, UriKind.Absolute),
                    Foreground = new SolidColorBrush(title),
                };
                link.RequestNavigate += (s, args) =>
                {
                    try { Shell.SiteUrl.Open(args.Uri.AbsoluteUri); }
                    catch (Exception ex) { Logger.Log.Warn($"Announcement link open failed: {ex.GetType().Name}"); }
                    args.Handled = true;
                };
                panel.Children.Add(new System.Windows.Controls.TextBlock(link)
                {
                    FontSize = 11,
                    Margin = new Thickness(0, 6, 0, 0),
                });
            }

            var layout = new System.Windows.Controls.Grid();
            layout.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new System.Windows.GridLength(1, System.Windows.GridUnitType.Star) });
            layout.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = System.Windows.GridLength.Auto });
            layout.Children.Add(panel);
            var banner = new Border
            {
                Background = new SolidColorBrush(bg),
                BorderBrush = new SolidColorBrush(border),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14, 10, 8, 10),
                Margin = new Thickness(0, 0, 0, 10),
                Child = layout,
            };
            if (!string.IsNullOrEmpty(a?.Id))
            {
                var close = new System.Windows.Controls.Button
                {
                    VerticalAlignment = System.Windows.VerticalAlignment.Top,
                    Margin = new Thickness(8, -2, 0, 0),
                    Content = new System.Windows.Shapes.Path
                    {
                        Data = TryFindResource("IconClose") as System.Windows.Media.Geometry,
                        Width = 16, Height = 16, Stretch = System.Windows.Media.Stretch.None, StrokeThickness = 1.6,
                        Stroke = new SolidColorBrush(title),
                        StrokeStartLineCap = System.Windows.Media.PenLineCap.Round, StrokeEndLineCap = System.Windows.Media.PenLineCap.Round,
                    },
                };
                close.SetResourceReference(FrameworkElement.StyleProperty, "IconButton");
                close.SetResourceReference(FrameworkElement.ToolTipProperty, "shell_Action_Dismiss");
                System.Windows.Automation.AutomationProperties.SetName(close, L("shell_Action_Dismiss", "Hide"));
                System.Windows.Controls.Grid.SetColumn(close, 1);
                string id = a.Id;
                close.Click += (_, __) =>
                {
                    GI_Subtitles.Views.Shell.AnnouncementDismissals.Dismiss(id);
                    AnnouncementsStack.Children.Remove(banner);
                    if (AnnouncementsStack.Children.Count == 0) AnnouncementsStack.Visibility = Visibility.Collapsed;
                    Logger.Log.Info($"Announcement {id} closed on Start.");
                };
                layout.Children.Add(close);
            }
            return banner;
        }

        /// <summary>
        /// Show the update-available banner on the Dashboard tab. Callbacks
        /// route clicks back to MainWindow. Auto-dismisses after 10 s unless
        /// the user interacts first.
        /// </summary>
        public void ShowUpdateBanner(
            string version,
            string releaseNotesUrl,
            Action onInstall,
            Func<System.Threading.Tasks.Task> onWhatsNew,
            Action onRemindLater)
        {
            try
            {
                _onUpdateBannerInstall = onInstall;
                _onUpdateBannerWhatsNew = onWhatsNew;
                _onUpdateBannerRemind = onRemindLater;

                UpdateBannerTitle.Text = string.IsNullOrEmpty(version)
                    ? L("Update_Available_Title", "Update available")
                    : FormatL("Update_Banner_Title_Format", "Kaption {0} is available", version);
                UpdateBannerBody.Text = string.IsNullOrEmpty(releaseNotesUrl)
                    ? L("Update_Banner_Body_NoNotes", "A newer version is ready to install. This will close Kaption briefly.")
                    : L("Update_Banner_Body_WithNotes", "A newer version is ready to install. See what's new before installing.");
                UpdateBanner.Visibility = Visibility.Visible;
                UsageCounters.Default.AddDaily(UsageItems.UpdateOffered); // every check brings the banner back

                // No auto-dismiss. Update-available is an actionable
                // notification — it should persist on the Dashboard until
                // the user explicitly installs, views the release notes,
                // or chooses "Remind me later". Previous 10-second auto-
                // dismiss was surprising ("I opened the app, saw a banner,
                // blinked, and it was gone") and gave no way to recover it
                // without waiting for the next periodic update check.
                _updateBannerAutoDismissTimer?.Stop();
                _updateBannerAutoDismissTimer = null;
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"ShowUpdateBanner failed: {ex.Message}");
            }
        }

        public void HideUpdateBanner()
        {
            try
            {
                _updateBannerAutoDismissTimer?.Stop();
                _updateBannerAutoDismissTimer = null;
                if (UpdateBanner != null)
                    UpdateBanner.Visibility = Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"HideUpdateBanner failed: {ex.Message}");
            }
        }

        private void UpdateBannerInstall_Click(object sender, RoutedEventArgs e)
        {
            _updateBannerAutoDismissTimer?.Stop();
            HideUpdateBanner();
            try { _onUpdateBannerInstall?.Invoke(); }
            catch (Exception ex) { Logger.Log.Error($"UpdateBannerInstall click: {ex}"); }
        }

        private async void UpdateBannerWhatsNew_Click(object sender, RoutedEventArgs e)
        {
            _updateBannerAutoDismissTimer?.Stop();
            try
            {
                if (_onUpdateBannerWhatsNew != null)
                    await _onUpdateBannerWhatsNew.Invoke();
            }
            catch (Exception ex) { Logger.Log.Error($"UpdateBannerWhatsNew click: {ex}"); }
        }

        private void UpdateBannerRemind_Click(object sender, RoutedEventArgs e)
        {
            _updateBannerAutoDismissTimer?.Stop();
            HideUpdateBanner();
            try { _onUpdateBannerRemind?.Invoke(); }
            catch (Exception ex) { Logger.Log.Error($"UpdateBannerRemind click: {ex}"); }
        }

        private string _appliedLocalName;
        private int _nameEdit;

        private async void PlayerNameTextBox_LostFocus(object sender, RoutedEventArgs e) => await ApplyPlayerNameAsync();

        internal async Task ApplyPlayerNameAsync()
        {
            string name = PlayerNameTextBox.Text.Trim();
            string previous = Config.Get("PlayerName", "");
            if (name == previous) return;
            int edit = ++_nameEdit;
            Config.Set("PlayerName", name);
            var pair = LocalSubtitlePair.Selected(Game, InputLanguage);
            if (pair?.ExactOnly != true) return;
            await ReloadTranslationAsync(TranslationReloadScope.Pack, "local player name changed");
            if (edit != _nameEdit || Dispatcher.HasShutdownStarted || LocalSubtitlePair.Selected(Game, InputLanguage) != pair ||
                Config.Get("PlayerName", "") != name || (ActiveLocalPair == pair && _appliedLocalName == name)) return;

            // Roll back to what actually loaded, even if several edits were queued.
            string restore = ActiveLocalPair == pair ? _appliedLocalName ?? previous : previous;
            Config.Set("PlayerName", restore);
            if (PlayerNameTextBox.Text.Trim() == name) PlayerNameTextBox.Text = restore;
            if (ActiveLocalPair == pair)
            {
                LocalIndexUnavailable = false;
                RefreshLocalFiles();
                UpdateDashboardStatus();
            }
        }


        private void ShowSecondLangCheckBox_Checked(object sender, RoutedEventArgs e)
        {
            Config.Set("ShowSecondLang", ShowSecondLangCheckBox.IsChecked == true);
        }

        private void Hyperlink_RequestNavigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
        {
            try
            {
                Shell.SiteUrl.Open(e.Uri.AbsoluteUri);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Could not open link ({ex.GetType().Name})");
            }
            e.Handled = true;
        }

        #region Logs Tab

        private string _logLevelFilter = "ALL";

        private bool _suppressDetailedLoggingEvent;

        public void InitializeLogTab()
        {
            LogListView.ItemsSource = LogBuffer.Entries;
            LogBuffer.EntryAdded += OnLogEntryAdded;

            if (DetailedLoggingCheckBox != null)
            {
                _suppressDetailedLoggingEvent = true;
                // Fully qualified: inside the Views namespace a bare `Logger`
                // binds to the Views.Logger stub, which only exposes .Log.
                DetailedLoggingCheckBox.IsChecked = GI_Subtitles.Common.Logger.IsDetailedLoggingEnabled();
                _suppressDetailedLoggingEvent = false;
            }
        }

        private void OnLogEntryAdded()
        {
            if (LogListView.Items.Count > 0)
            {
                LogListView.ScrollIntoView(LogListView.Items[LogListView.Items.Count - 1]);
            }
        }

        private void ClearLogsButton_Click(object sender, RoutedEventArgs e)
        {
            LogBuffer.Clear();
        }

        private void OpenLogFileButton_Click(object sender, RoutedEventArgs e)
        {
            string logPath = Path.Combine(Services.Data.GameDataPaths.Root, "app.log");
            if (File.Exists(logPath))
            {
                Process.Start(new ProcessStartInfo { FileName = logPath, UseShellExecute = true });
            }
        }

        /// <summary>
        /// "Detailed logging" toggle. Takes effect immediately — log4net reads
        /// the level on every call — so this never blocks on a restart.
        ///
        /// A restart is still offered when switching it on, because the level
        /// override is not applied until well into App.OnStartup: engine init,
        /// dictionary load and licence checks have already been written at the
        /// normal level by then. That early window is exactly where "it starts
        /// but nothing happens" reports come from, so for those the restart is
        /// the difference between a useful bundle and a useless one.
        /// </summary>
        private void DetailedLogging_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressDetailedLoggingEvent) return;

            bool enabled = DetailedLoggingCheckBox?.IsChecked == true;
            try
            {
                GI_Subtitles.Common.Logger.SetDetailedLogging(enabled);
            }
            catch (Exception ex)
            {
                Logger.Log.Error("Diagnostics: could not change the log level.", ex);
                ModernDialog.Error(this,
                    L("Logs_DetailedLogging_FailedTitle", "Couldn't change logging"),
                    L("Logs_DetailedLogging_FailedBody", "The logging level could not be changed."),
                    ex.ToString());
                return;
            }

            if (!enabled) return;

            AppRestartPrompt.PromptAndRestart(
                owner: this,
                title: L("Logs_DetailedLogging_RestartTitle", "Detailed logging is on"),
                body: L("Logs_DetailedLogging_RestartBody",
                    "Restart Kaption to also record what happens while it starts up. " +
                    "That part matters if your problem shows up as soon as Kaption opens."),
                restartButtonText: L("Logs_DetailedLogging_RestartNow", "Restart now"),
                laterButtonText: L("Logs_DetailedLogging_RestartLater", "Not now"));
        }

        /// <summary>
        /// Builds a diagnostic bundle and shows the user where it landed, with
        /// the support ID they should quote. Saving to disk rather than
        /// uploading is deliberate: the moment someone needs this is often the
        /// moment their network, licence or session is the broken thing.
        /// </summary>
        private async void ReportProblem_Click(object sender, RoutedEventArgs e)
        {
            if (ReportProblemButton == null) return;

            // Frustrated users click twice. Building twice would just produce
            // two bundles with different IDs and confuse the support thread.
            ReportProblemButton.IsEnabled = false;
            string originalLabel = ReportProblemButton.Content as string;
            ReportProblemButton.Content = L("Logs_ReportProblem_Working", "Collecting…");
            bool withDialogue = ReportProblemAddDialogue.IsChecked == true;
            ReportProblemAddDialogue.IsEnabled = false;

            try
            {
                var result = await Services.Diagnostics.DiagnosticBundle.CreateAsync(null, withDialogue);

                string body = string.Format(
                    L("Logs_ReportProblem_DoneBody",
                        "Your diagnostic file is ready.\n\nSupport ID: {0}\n\n" +
                        "Send the file to us on Discord or at contact@kaption.one, and quote the support ID."),
                    result.SupportId) + " " + (withDialogue
                        ? L("Logs_ReportProblem_WithDialogue", "It also holds the recent game dialogue, as you chose.")
                        : L("Logs_ReportProblem_NoDialogue", "There is no game dialogue in it."));

                string details = result.FilePath
                    + (result.Notes.Count > 0
                        ? Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, result.Notes)
                        : string.Empty);

                ModernDialog.Success(this,
                    L("Logs_ReportProblem_DoneTitle", "Diagnostic file created"),
                    body,
                    details);

                RevealInExplorer(result.FilePath);
            }
            catch (Exception ex)
            {
                Logger.Log.Error("Diagnostics: bundle creation failed.", ex);
                ModernDialog.Error(this,
                    L("Logs_ReportProblem_FailedTitle", "Couldn't create the diagnostic file"),
                    L("Logs_ReportProblem_FailedBody",
                        "Something went wrong while collecting the files. You can still send us your log file directly — use \"Open app log\" next to this button."),
                    ex.ToString());
            }
            finally
            {
                ReportProblemAddDialogue.IsChecked = false; // the choice was for that one file
                ReportProblemAddDialogue.IsEnabled = true;
                ReportProblemButton.Content = originalLabel;
                ReportProblemButton.IsEnabled = true;
            }
        }

        /// <summary>Opens Explorer with the file selected.</summary>
        private static void RevealInExplorer(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = "/select,\"" + path + "\"",
                    UseShellExecute = true,
                });
            }
            catch (Exception ex)
            {
                // Not worth surfacing — the dialog already showed the full path.
                Logger.Log.Warn($"Diagnostics: could not open Explorer at {path}: {ex.Message}");
            }
        }

        private void LogLevelFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (LogLevelFilter?.SelectedItem is ComboBoxItem selected)
            {
                _logLevelFilter = selected.Tag?.ToString() ?? "ALL";
                ApplyLogFilter();
            }
        }

        private void ApplyLogFilter()
        {
            if (LogListView == null) return;

            if (_logLevelFilter == "ALL")
            {
                LogListView.ItemsSource = LogBuffer.Entries;
            }
            else
            {
                var view = new System.Windows.Data.ListCollectionView(LogBuffer.Entries);
                view.Filter = obj =>
                {
                    if (obj is LogEntry entry)
                    {
                        return string.Equals(entry.Level, _logLevelFilter, StringComparison.OrdinalIgnoreCase);
                    }
                    return false;
                };
                LogListView.ItemsSource = view;
            }
        }

        #endregion

        // ════════════════════════════════════════════════════════════════════
        //  Translations Tab
        //  Merged view of "what's actually on disk" + "what the backend
        //  offers for my tier". The point of this tab is to kill the old
        //  confusion where users saw Polish files in %APPDATA%\Kaption\Genshin\
        //  and concluded that DictionarySync had downloaded something — when
        //  in fact those are local builds from the bundled seed JSONs.
        // ════════════════════════════════════════════════════════════════════
        #region Translations Tab

        /// <summary>Bound to <c>TranslationsList.ItemsSource</c>. Regrouped by Game name on each refresh.</summary>
        private readonly ObservableCollection<Models.TranslationPackInfo> _translationPacks
            = new ObservableCollection<Models.TranslationPackInfo>();

        private CancellationTokenSource _translationsScanCts;
        private bool _translationsInitialized;

        /// <summary>
        /// In-flight (game, lang) pairs currently being downloaded via
        /// <see cref="DownloadPackCoreAsync"/>. Used to no-op re-entrant
        /// calls when the user rapid-clicks a row while a download for
        /// the same pack is already running. Keys are
        /// <c>"{game}/{lang}"</c> lower-cased so casing drift between
        /// row-click paths (which use lowercase from the backend row)
        /// and button-click paths (which bind the whole pack object)
        /// can't bypass the guard.
        /// </summary>
        private readonly HashSet<string> _activeDownloads
            = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The last pack sync installed new content (false after a relabel: same pack, new version).</summary>
        private bool _lastPackSyncChangedContent;
        // Set by a download that installed nothing; the next completed inventory refresh shows and clears it.
        private Services.Translation.DictionarySyncStatus? _pendingSyncStatus;
        /// <summary>Why the start's pack bootstrap left nothing; the Start card says it with "no subtitles".</summary>
        private Services.Translation.DictionarySyncStatus? _bootstrapPackStatus;
        /// <summary>With a DiskFull in either of the two above: how much more free space the last download takes.</summary>
        private long _missingBytes;

        /// <summary>
        /// Wire up the list + kick off an initial background scan. Runs once
        /// from the constructor; subsequent refreshes go through
        /// <see cref="RefreshTranslationsAsync"/>.
        /// </summary>
        private System.Windows.Data.ListCollectionView _translationsView;

        private void InitializeTranslationsTab()
        {
            if (_translationsInitialized) return;
            _translationsInitialized = true;

            // Group packs by GameDisplayName so Genshin and Star Rail render
            // under separate headers inside the ListView. The grouping stays
            // even with the single-game filter below because users can
            // temporarily clear the filter in the future (toggle TBD) and the
            // grouping cost is near-zero when only one game is visible.
            _translationsView = new System.Windows.Data.ListCollectionView(_translationPacks);
            _translationsView.GroupDescriptions.Add(new System.Windows.Data.PropertyGroupDescription(nameof(Models.TranslationPackInfo.GameDisplayName)));
            _translationsView.Filter = TranslationsFilterByCurrentGame;
            TranslationsList.ItemsSource = _translationsView;

            // Fire-and-forget initial scan. Running off the UI thread keeps
            // window construction snappy even if the API call takes a second.
            _ = RefreshTranslationsAsync();
        }

        /// <summary>
        /// Filter predicate: only show packs matching the currently-selected
        /// <see cref="Game"/>. Users reported "I switched to Star Rail but
        /// still see Genshin files" — root cause was that the scan produced
        /// both games' packs (grouped under headers) but OnGameSelectorChanged
        /// never toggled what's visible. The filter + Refresh() in
        /// OnGameSelectorChanged fixes it without refetching.
        /// </summary>
        private bool TranslationsFilterByCurrentGame(object item)
        {
            if (!(item is Models.TranslationPackInfo pack)) return false;
            if (string.IsNullOrEmpty(Game)) return true; // defensive — no filter until Game is set
            return string.Equals(pack.Game, Game, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Re-run the inventory scan. Cancels any in-flight scan first so
        /// repeated clicks on Refresh don't stack.
        /// </summary>
        private async Task RefreshTranslationsAsync()
        {
            RefreshLocalFiles();
            _translationsScanCts?.Cancel();
            _translationsScanCts = new CancellationTokenSource();
            var ct = _translationsScanCts.Token;

            SetTranslationsSummary("Scanning local folder and checking for updates…");
            SetTranslationsControlsEnabled(false);
            if (_translationPacks.Count == 0) SetTranslationsLoading(true);

            try
            {
                // The inventory service handles its own error paths and
                // falls back to local-only when the server is unreachable.
                var inventory = new Services.Translation.DictionaryInventoryService(
                    new Services.Network.KaptionApiClient(),
                    App.LicenseService);

                var scan = await Task.Run(() => inventory.ScanAsync(ct), ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) return;

                // Marshal back to the UI thread before touching ObservableCollection.
                await Dispatcher.InvokeAsync(() =>
                {
                    // Compute the source-language display once per scan.
                    // InputLanguages is {"English":"EN", ...} so we invert
                    // for the lookup. Falls back to the raw code when
                    // Config["Input"] is an unexpected value — users on
                    // pre-shipped tags ("CHS" etc.) still see something
                    // sensible ("CHS → Polski") rather than a blank.
                    string inputCode = Config.Get("Input", "EN") ?? "EN";
                    string inputDisplay = InputLanguages.FirstOrDefault(kv =>
                        string.Equals(kv.Value, inputCode, StringComparison.OrdinalIgnoreCase)).Key ?? inputCode;

                    _translationPacks.Clear();
                    foreach (var pack in scan.Packs)
                    {
                        pack.DirectionLabel = $"{inputDisplay} → {pack.LanguageDisplayName}";
                        _translationPacks.Add(pack);
                    }

                    // Summary line mirrors the one logged to app.log so users
                    // can correlate what they see in the tab with the logs.
                    string summary;
                    int installed = scan.InstalledLocalCache + scan.InstalledPaidCached;
                    if (scan.Packs.Count == 0)
                    {
                        summary = "No translation packs detected yet.";
                    }
                    else if (scan.RemoteQueryOk)
                    {
                        summary =
                            $"{installed} installed · {scan.RemoteAvailable} available to download · {scan.RemoteLocked} locked.";
                    }
                    else
                    {
                        summary = $"{installed} installed locally. Remote catalog unavailable.";
                    }
                    SetTranslationsSummary(summary);

                    // RemoteQueryError stays English for the log; a download that just failed keeps its line over the scan's.
                    var notice = Services.Translation.DictionarySyncNotice.ForBanner(_pendingSyncStatus, scan.RemoteStatus,
                        hasPack: GameDataPaths.HasAnyTextMap(Game, OutputLanguage));
                    _pendingSyncStatus = null;
                    if (notice is { } n)
                    {
                        TranslationsNoticeText.Text = Services.Translation.DictionarySyncNotice.Fill(L(n.Key, n.Fallback), _missingBytes);
                        TranslationsNoticeBanner.Visibility = Visibility.Visible;
                    }
                    else
                    {
                        TranslationsNoticeBanner.Visibility = Visibility.Collapsed;
                    }

                    // Empty-state overlay: show the branded "nothing installed
                    // yet, here's what to try" panel when the scan found zero
                    // packs. WPF ListView.Items.IsEmpty is driven off the
                    // ObservableCollection, but we key off the explicit count
                    // to keep the toggle in sync with the same frame that
                    // clears/repopulates the collection above.
                    SetTranslationsLoading(false);
                    if (TranslationsEmptyState != null)
                    {
                        TranslationsEmptyState.Visibility = _translationPacks.Count == 0
                            ? Visibility.Visible
                            : Visibility.Collapsed;
                    }
                    _ = RefreshPacksCardAsync();

                    // Pill highlight + IsActiveTarget reconciliation. Done last
                    // so it reads from the fully-populated _translationPacks.
                    SyncTranslationPickerState();
                });
            }
            catch (OperationCanceledException) { /* next scan took over */ }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Translations: scan failed: {ex.Message}");
                await Dispatcher.InvokeAsync(() =>
                {
                    SetTranslationsSummary(L("state_ScanFailed", "Could not check the packs. The log has the details."));
                    SetTranslationsLoading(false);
                    if (TranslationsEmptyState != null && _translationPacks.Count == 0) TranslationsEmptyState.Visibility = Visibility.Visible;
                });
            }
            finally
            {
                await Dispatcher.InvokeAsync(() => SetTranslationsControlsEnabled(true));
            }
        }

        /// <summary>
        /// Sink for tab-wide status text. A redesign dissolved the header
        /// summary card, so the TextBlock the old x:Name pointed at is gone;
        /// we keep the method so existing callers inside the scan / sync /
        /// download pipeline still compile and log useful breadcrumbs.
        /// The list itself now communicates state (per-row pills).
        /// </summary>
        private void SetTranslationsSummary(string text)
        {
            Logger.Log.Info($"[Translations] {text}");
        }

        private void SetTranslationsControlsEnabled(bool enabled)
        {
            if (TranslationsList != null) TranslationsList.IsEnabled = enabled;
        }

        /// <summary>
        /// "Refresh" toolbar button — re-runs the local + remote inventory scan.
        /// </summary>
        private void TranslationsRefresh_Click(object sender, RoutedEventArgs e)
        {
            _ = RefreshTranslationsAsync();
        }

        /// <summary>
        /// "Vote for what's next →" button on the Next-Up banner. Opens the
        /// public voting grid on kaption.one in the user's default browser.
        /// The anchor (#vote / #next-language) puts the user directly on the
        /// section that the landing's LanguageVote.astro renders.
        /// </summary>
        private void NextLanguageVote_Click(object sender, RoutedEventArgs e)
        {
            OpenUrlInBrowser("https://kaption.one/#next-language");
        }

        /// <summary>"Join Discord" button on the Community tab.</summary>
        private void CommunityDiscord_Click(object sender, RoutedEventArgs e)
        {
            OpenUrlInBrowser("https://kaption.one/discord");
        }

        /// <summary>"Follow on X" button on the Community tab.</summary>
        private void CommunityX_Click(object sender, RoutedEventArgs e)
        {
            OpenUrlInBrowser("https://x.com/KaptionOne");
        }

        /// <summary>"Open web" button on the Community tab.</summary>
        private void CommunityWebsite_Click(object sender, RoutedEventArgs e)
        {
            OpenUrlInBrowser("https://kaption.one/");
        }

        /// <summary>
        /// Shared ShellExecute helper — keeps the Process.Start ceremony in
        /// one spot, and silences the exception on failure (we don't want to
        /// crash the settings window if the user has no default browser).
        /// </summary>
        private static void OpenUrlInBrowser(string url)
        {
            try
            {
                Shell.SiteUrl.Open(url);
            }
            catch (Exception ex)
            {
                // Logged without the query: the build card's carries the player's UID.
                Logger.Log.Warn($"OpenUrlInBrowser failed: {ex.GetType().Name}");
            }
        }

        /// <summary>
        /// Per-row "Update" button — appears when <see cref="Models.TranslationPackInfo.CanUpdate"/>
        /// is true (installed pack whose LocalVersion differs from the latest
        /// RemoteVersion for our tier). Delegates to the same download path as
        /// "Download": <see cref="DictionarySyncService"/> writes the new
        /// version to the same per-game folder, so the existing pack is
        /// superseded atomically. We call into the shared Download handler so
        /// there is ONE sync/encrypt/rescan pipeline.
        /// </summary>
        private void TranslationsSyncPack_Click(object sender, RoutedEventArgs e)
        {
            TranslationsDownloadPack_Click(sender, e);
        }

        // ────────────────────────────────────────────────────────────────
        //  Segmented-pill pickers (Game + Input) + row-click selection.
        //  This tab is the sole editor for Config["Game"] / ["Input"] /
        //  ["Output"] — Dashboard still reads these but
        //  no longer writes them. Handlers below translate a pill click
        //  into a Config write + inventory refresh + (for output target
        //  switches) an automatic DictionarySync if the chosen pack
        //  isn't cached yet. Idempotency: DictionarySync.SyncOneAsync
        //  already no-ops when the cached version matches the catalog.
        // ────────────────────────────────────────────────────────────────

        /// <summary>Apply "selected" styling to whichever pill in <paramref name="group"/> has the matching tag.</summary>
        private void ApplyPillSelection(IEnumerable<System.Windows.Controls.Button> group, string selectedTag)
        {
            foreach (var btn in group)
            {
                bool isSelected = string.Equals(btn.Tag?.ToString(), selectedTag, StringComparison.OrdinalIgnoreCase);
                // Fully-qualify Style — SettingsWindow.xaml.cs imports
                // System.Web.UI.WebControls which has its own Style type,
                // making a bare `Style` ambiguous in this file.
                btn.Style = isSelected
                    ? (System.Windows.Style)FindResource("ModernButton")     // filled accent = selected
                    : (System.Windows.Style)FindResource("SecondaryButton"); // outlined      = unselected
            }
        }

        // The game and languages of the pack that runs now, from ApplyStack; none with the player's own files.
        private (string Game, string Input, string Language) _appliedPack;

        /// <summary>A load started or ended, maybe on another thread: the selected row follows.</summary>
        private void ShowPackUseSoon()
        {
            if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(ShowPackUse));
        }

        private void ShowPackUse()
        {
            RefreshSubtitleReadiness(); // includes the end of a failed or superseded load
            foreach (var pack in _translationPacks)
            {
                if (!pack.IsActiveTarget) continue;
                bool loaded = IsMatcherReady && string.Equals(_appliedPack.Game, pack.Game, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(_appliedPack.Language, pack.Language, StringComparison.OrdinalIgnoreCase);
                pack.Use = loaded ? Models.PackUse.InUse
                    : !_runningLoads.IsEmpty ? Models.PackUse.Loading
                    : _translationRestartPending || GameSwitchAwaitsRestart?.Invoke() == true ? Models.PackUse.AfterRestart
                    : Models.PackUse.SelectedOnly;
            }
        }

        /// <summary>
        /// Paint the three rows of pill controls (Game + Input + active-
        /// target in the output list) to reflect current Config. Called
        /// after every Refresh so a Config write from any source (this
        /// tab, Dashboard legacy path, external edit of Config.json)
        /// converges the UI on the next scan.
        /// </summary>
        private void SyncTranslationPickerState()
        {
            try
            {
                string currentGame = Config.Get("Game", "Genshin") ?? "Genshin";
                string currentInput = Config.Get("Input", "EN") ?? "EN";
                string currentOutput = Config.Get("Output", "PL") ?? "PL";
                bool local = LocalSubtitlePair.Selected(currentGame, currentInput) != null;
                RefreshLocalFiles();

                if (_gamePills.Count > 0)
                    ApplyPillSelection(_gamePills, currentGame);

                if (InputPillEN != null && InputPillJP != null && InputPillCHS != null)
                    ApplyPillSelection(new[] { InputPillEN, InputPillJP, InputPillCHS }, currentInput);

                // Flip IsActiveTarget on every pack — binding PropertyChanged
                // handles the visual update for the list rows.
                foreach (var pack in _translationPacks)
                {
                    pack.IsActiveTarget = !local &&
                        pack.Game.Equals(currentGame, StringComparison.OrdinalIgnoreCase) &&
                        pack.Language.Equals(currentOutput, StringComparison.OrdinalIgnoreCase);
                }
                ShowPackUse();

                // Dashboard's "Active translation" strip reads Config["Game"],
                // Config["Input"], Config["Output"] — but it's only refreshed
                // via UpdateDashboardStatus, which the game/input/output pill
                // handlers didn't invoke. Every path that mutates the triple
                // converges here, so do the dashboard repaint in one place.
                UpdateDashboardActiveTranslation();
                RebindMyFixes();
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"SyncTranslationPickerState failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Game-pill click: write Config, repaint, refresh inventory, and
        /// kick an upstream check for the new game's public TextMaps so
        /// switching from Genshin to HSR (or vice versa) doesn't leave
        /// the user with no source dictionaries for the game they just
        /// selected.
        /// </summary>
        private async void TranslationsGamePill_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is System.Windows.Controls.Button btn)) return;
            string tag = btn.Tag?.ToString();
            if (string.IsNullOrEmpty(tag)) return;

            string current = Config.Get("Game", "Genshin");
            if (string.Equals(tag, current, StringComparison.OrdinalIgnoreCase)) return;

            _pendingPackChoice = null;
            Config.Set("Game", tag);
            Game = tag; // keep the SettingsWindow's cached copy in sync for other handlers
            SeedOcrPacingBoxes();   // per-game pacing — see the note on SeedOcrPacingBoxes
            RebindMyFixes();        // My fixes follows the picked game; "Later" on the prompt keeps this page up
            RefreshCodesCard();     // Start's codes card follows the picked game too
            RefreshStaminaCard();   // and so does the stamina timer
            RefreshTodayBlock();    // and today's resets and periods
            RefreshAssistCard();    // and the in-game helper lists that game's readers
            Logger.Log.Info($"Translations: game switched to {tag}.");

            // Prompt immediately — if the user picks Restart, we skip the
            // upstream-check Task.Run below that a fresh launch would redo.
            PromptRestartForGameChange(current, tag);

            // Fire the upstream check for the new game's input TextMap.
            // Output is only auto-fetched via this path when it's a
            // mirror-covered language (handled inside the service).
            _ = Task.Run(async () =>
            {
                try
                {
                    if (LocalSubtitlePair.Selected(tag, Config.Get("Input", "EN")) != null) return;
                    var updater = new Services.Translation.GameDataUpdateService();
                    using (var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5)))
                    {
                        await updater.CheckAndUpdateAsync(
                            tag,
                            Config.Get("Input", "EN"),
                            Config.Get("Output", "PL"),
                            cts.Token).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    Logger.Log.Warn($"Game-pill upstream check failed: {ex.Message}");
                }
            });

            await RefreshTranslationsAsync();
        }

        /// <summary>
        /// Input-pill click: write Config, repaint, refresh inventory, and
        /// also check/download the public TextMap for the new reading
        /// language if it isn't already on disk. Without this kick, a
        /// user switching from English → Japanese input gets the inventory
        /// refreshed but no TextMapJP.json ever lands — the next matcher
        /// rebuild on restart then has no Japanese source to hash against.
        /// </summary>
        private async void TranslationsInputPill_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is System.Windows.Controls.Button btn)) return;
            string tag = btn.Tag?.ToString();
            if (string.IsNullOrEmpty(tag)) return;

            string current = Config.Get("Input", "EN");
            if (string.Equals(tag, current, StringComparison.OrdinalIgnoreCase)) return;

            _pendingPackChoice = null;
            Config.Set("Input", tag);
            InputLanguage = tag;
            Logger.Log.Info($"Translations: input language switched to {tag}.");

            // Fire-and-forget upstream check for the new input's TextMap.
            // GameDataUpdateService is throttled + conditional-GET so a
            // rapid back-and-forth between pills won't hammer upstream.
            _ = Task.Run(async () =>
            {
                try
                {
                    if (LocalSubtitlePair.Selected(Config.Get("Game", "Genshin"), tag) != null) return;
                    var updater = new Services.Translation.GameDataUpdateService();
                    using (var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5)))
                    {
                        await updater.CheckAndUpdateAsync(
                            Config.Get("Game", "Genshin"),
                            tag,
                            outputLang: null, // output untouched; only refresh input
                            ct: cts.Token).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    Logger.Log.Warn($"Input-pill upstream check failed: {ex.Message}");
                }
            });

            await RefreshTranslationsAsync();
            PromptRestartForTranslationChange();
        }

        /// <summary>
        /// Row click: set the pack's language as the active target. If the
        /// pack is already cached (LocalCache / PaidCached), this is just
        /// a Config write. If it's RemoteAvailable, we ALSO kick off a
        /// DictionarySync so the cache is populated before the user restarts.
        /// Reuses the same download-path code as the "Download" button.
        /// </summary>
        private async void TranslationsPackRow_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (!(sender is FrameworkElement fe) || !(fe.DataContext is Models.TranslationPackInfo pack)) return;
            if (pack == null || string.IsNullOrWhiteSpace(pack.Game) || string.IsNullOrWhiteSpace(pack.Language)) return;

            // If the user clicked the Download/Open-folder button inside the
            // row, let that handler do its thing — don't double-fire.
            //
            // Tricky bit: e.OriginalSource can be an inline Run (from the
            // path TextBlock <Run Text="…"/>), which is a DependencyObject
            // but NOT a Visual — VisualTreeHelper.GetParent throws
            // "System.Windows.Documents.Run is not a Visual" on it. So we
            // climb the LOGICAL tree first from anything that isn't a
            // Visual/Visual3D, land on the enclosing TextBlock (or other
            // Visual), and then switch to the visual tree for the usual
            // Button-ancestor walk.
            if (e.OriginalSource is DependencyObject dep)
            {
                while (dep != null && !(dep is System.Windows.Media.Visual) && !(dep is System.Windows.Media.Media3D.Visual3D))
                {
                    dep = System.Windows.LogicalTreeHelper.GetParent(dep);
                }

                var btn = dep as FrameworkElement;
                while (btn != null)
                {
                    if (btn is System.Windows.Controls.Button) return;
                    btn = System.Windows.Media.VisualTreeHelper.GetParent(btn) as FrameworkElement;
                }
            }

            await SelectPackAsync(pack, DownloadPackCoreAsync);
        }

        // All selections run on the UI thread. Track the requested pair, not a row instance:
        // the inventory refresh replaces rows and a second click shares the in-flight download.
        private string _pendingPackChoice;

        internal async Task SelectPackAsync(Models.TranslationPackInfo pack, Func<Models.TranslationPackInfo, Task<bool>> download)
        {
            _pendingPackChoice = null;
            // Download first, then commit Config. A failed sign-in/network
            // request must not leave the Dashboard claiming that a missing
            // remote pack is active.
            bool gameChanged = !string.Equals(pack.Game, Game, StringComparison.OrdinalIgnoreCase);
            string previousGame = Game;
            bool outputChanged = !string.Equals(pack.Language, OutputLanguage, StringComparison.OrdinalIgnoreCase);
            bool installedNow = false;

            if (!pack.IsInstalled && pack.Source == Models.TranslationPackSource.RemoteAvailable)
            {
                string choice = $"{pack.Game}/{pack.Language}";
                _pendingPackChoice = choice;
                if (!await download(pack) || !string.Equals(choice, _pendingPackChoice, StringComparison.OrdinalIgnoreCase))
                    return;
                _pendingPackChoice = null;
                installedNow = true;
            }

            if (LocalSubtitlePair.Selected(pack.Game, InputLanguage) != null)
            {
                LocalSubtitlePair.Disable(pack.Game, InputLanguage);
                LocalIndexUnavailable = false;
                _localFeedback = null;
                outputChanged = true;
            }

            if (gameChanged)
            {
                Config.Set("Game", pack.Game);
                Game = pack.Game;
                SeedOcrPacingBoxes();   // per-game pacing — see SeedOcrPacingBoxes
                Logger.Log.Info($"Translations: game switched to {pack.Game} via row click.");
            }

            if (outputChanged)
            {
                Config.Set("Output", pack.Language);
                OutputLanguage = pack.Language;
                Logger.Log.Info($"Translations: output switched to {pack.Language} via row click.");
            }

            // The pack is now present and Config has been committed; make the
            // runtime-vs-selected distinction explicit with a restart prompt.
            if (gameChanged)
            {
                PromptRestartForGameChange(previousGame, pack.Game);
            }
            else if (outputChanged)
            {
                _ = ReloadTranslationAsync(TranslationReloadScope.Pack, $"output language changed to {pack.Language}");
            }
            else if (installedNow)
            {
                // Config already selected this missing pack: load it now.
                _ = ReloadTranslationAsync(TranslationReloadScope.Pack, $"{pack.Language} pack installed");
            }

            // Repaint so the newly-active row gets its accent stripe. The
            // download path has already refreshed inventory if one was needed.
            SyncTranslationPickerState();
        }

        /// <summary>
        /// Shared download path used by both the per-row Download button
        /// and the row-click-triggered auto-download. Returns after the
        /// sync has settled + the inventory has been re-scanned.
        /// </summary>
        private async Task<bool> DownloadPackCoreAsync(Models.TranslationPackInfo pack)
        {
            var license = App.LicenseService;
            if (license?.CurrentActivation == null)
            {
                ShowSignInRequired();
                return false;
            }

            // Debounce: if a download for this exact (game, lang) pair is
            // already running, no-op. Prevents the "rapid-click rows"
            // pathology where each click fires another SyncAsync — the
            // log once showed 8 concurrent calls within 2s.
            // Key is lowercased so "Genshin"+"PL" (from row click) and
            // "genshin"+"pl" (from already-stored backend row) collapse.
            string dedupeKey = $"{(pack.Game ?? "").ToLowerInvariant()}/{(pack.Language ?? "").ToLowerInvariant()}";
            lock (_activeDownloads)
            {
                if (_activeDownloads.Contains(dedupeKey))
                {
                    if (Logger.IsDebugEnabled)
                    {
                        Logger.Log.Debug($"DownloadPackCore: {dedupeKey} already in flight, ignoring re-entry.");
                    }
                    return false;
                }
                _activeDownloads.Add(dedupeKey);
            }

            SetTranslationsSummary($"Downloading {pack.LanguageDisplayName} for {pack.GameDisplayName}\u2026");

            bool success = false;
            _lastPackSyncChangedContent = false;
            try
            {
                var sync = new Services.Translation.DictionarySyncService(
                    new Services.Network.KaptionApiClient(),
                    license,
                    Services.Security.FileProtectionFactory.Create());
                // No total time cap: the download's 30-second stall watchdog ends a dead connection, and a 5-minute cap
                // ended every pack download on a slow one with "Download failed" (KAPTION-DESKTOP-6).
                {
                    // Normalise game/lang casing on the wire so the backend's
                    // case-insensitive D1 lookup matches regardless of which
                    // casing flows through the desktop. Without this, a
                    // "Genshin/PL" (from the pill) + "genshin/pl" (from a
                    // pack row's stored value) drift produced zero-match.
                    string wireGame = (pack.Game ?? "").ToLowerInvariant();
                    string wireLang = (pack.Language ?? "").ToLowerInvariant();
                    var result = await Task.Run(() => sync.SyncAsync(wireGame, wireLang, CancellationToken.None));
                    success = result.Ok &&
                        GameDataPaths.HasAnyTextMap(pack.Game, pack.Language);
                    // A relabelled pack (same content, new version) needs no restart: the loaded matcher is already it.
                    _lastPackSyncChangedContent = result.Downloaded > 0;
                    // Shown by the refresh below. Only a click that installed nothing needs a line; a clean status
                    // without a map still left the player with nothing, so it reads as a failed download.
                    // The start's reason belongs to the selected game's subtitle pack: only that pack landing makes it old news.
                    if (success && string.Equals(pack.Game, GameRegionProfile.Get(Config.Get("Game", "Genshin")).GameId, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(pack.Language, Config.Get("Output", "PL"), StringComparison.OrdinalIgnoreCase))
                        _bootstrapPackStatus = null;
                    if (result.MissingBytes > 0) _missingBytes = result.MissingBytes;
                    _pendingSyncStatus = success ? null
                        : result.Status == Services.Translation.DictionarySyncStatus.Ok
                            ? Services.Translation.DictionarySyncStatus.Failed
                            : result.Status;
                    if (!success)
                    {
                        Logger.Log.Warn(
                            $"DownloadPackCore: sync completed without an installed map for {pack.Game}/{pack.Language} " +
                            $"(downloaded={result.Downloaded}, skipped={result.Skipped}, failed={result.Failed}).");
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"DownloadPackCore: {pack.Game}/{pack.Language} failed: {ex.Message}");
                GI_Subtitles.Views.ModernDialog.Error(
                    owner: this,
                    title: L("Dialog_DownloadFailed_Title", "Download failed"),
                    body: FormatL("Dialog_DownloadFailed_Body",
                        "Couldn't download {0} for {1}. Check your connection and try again.",
                        pack.LanguageDisplayName, pack.GameDisplayName),
                    technicalDetails: ex.ToString());
            }
            finally
            {
                lock (_activeDownloads) { _activeDownloads.Remove(dedupeKey); }
            }

            await RefreshTranslationsAsync();
            return success;
        }

        /// <summary>
        /// Per-row "Download" button. Fires when the user clicks Download
        /// on an Available pack; triggers <see cref="DictionarySyncService"/>
        /// scoped to that single (game, language) pair rather than the
        /// app-wide configured pair. Button is disabled during the
        /// download and the inventory is re-scanned on completion so the
        /// row flips from Available → Installed (Kaption pack).
        ///
        /// The `Tag` binding from the XAML carries the full
        /// <see cref="Models.TranslationPackInfo"/> so we don't have to
        /// re-look it up; the binding stays live across ObservableCollection
        /// mutations as long as the instance itself isn't replaced.
        /// </summary>
        private async void TranslationsDownloadPack_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is System.Windows.Controls.Button btn)) return;
            if (!(btn.Tag is Models.TranslationPackInfo pack)) return;
            if (pack == null || string.IsNullOrWhiteSpace(pack.Game) || string.IsNullOrWhiteSpace(pack.Language))
                return;

            var license = App.LicenseService;
            if (license?.CurrentActivation == null)
            {
                ShowSignInRequired();
                return;
            }

            // Optimistic UI: lock the button + show spinner-ish text so
            // a repeat click can't queue parallel downloads of the same
            // pack. The refresh at the end rebuilds the row, so we don't
            // need to restore the button state ourselves.
            string originalContent = btn.Content as string ?? "Download";
            btn.IsEnabled = false;
            btn.Content = L("Translations_Row_Downloading", "Downloading\u2026");

            SetTranslationsSummary($"Downloading {pack.LanguageDisplayName} for {pack.GameDisplayName}\u2026");

            try
            {
                bool installed = await DownloadPackCoreAsync(pack);
                if (installed && _lastPackSyncChangedContent &&
                    string.Equals(pack.Game, Config.Get("Game", "Genshin"), StringComparison.OrdinalIgnoreCase) &&
                    (string.Equals(pack.Language, Config.Get("Output", "PL"), StringComparison.OrdinalIgnoreCase)
                        || string.Equals(pack.Language, OutputLanguage2, StringComparison.OrdinalIgnoreCase)))
                {
                    _ = ReloadTranslationAsync(TranslationReloadScope.Pack, $"{pack.Language} pack downloaded");
                }
            }
            finally
            {
                // Best-effort restore — if the ObservableCollection has
                // already swapped the row out from under us (as Refresh
                // does), these writes land on a detached button instance
                // and don't matter.
                btn.Content = originalContent;
                btn.IsEnabled = true;
            }

            // DownloadPackCoreAsync already re-scans the inventory.
        }

        /// <summary>
        /// Per-row "Open folder" button. Uses the pack's LocalPath to jump
        /// straight to the parent folder in Explorer.
        /// </summary>
        private void TranslationsOpenFolder_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is System.Windows.Controls.Button btn) || !(btn.Tag is string localPath))
                return;
            if (string.IsNullOrEmpty(localPath)) return;

            try
            {
                string dir = System.IO.Path.GetDirectoryName(localPath);
                if (string.IsNullOrEmpty(dir) || !System.IO.Directory.Exists(dir)) return;
                // /select, highlights the file within the opened folder so the
                // user can immediately see which pack was referenced.
                System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{localPath}\"");
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Translations: open folder failed: {ex.Message}");
            }
        }

        #endregion

        // X button hides the Settings window — the app itself lives in the
        // tray and the subtitle overlay. Only the tray "Exit" menu actually
        // shuts the app down, which now goes through RealClose() → REAL_CLOSE
        // flag. Earlier this handler called Application.Shutdown()
        // on X, which made sense when ShowDialog was the only entry point but
        // crashed the user's flow once the update-balloon click started
        // opening Settings non-modally: close with X → whole app exits.
        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            if (!REAL_CLOSE)
            {
                e.Cancel = true;
                Hide();
                notifyIcon?.ShowCloseToTrayToastOnce();
                return;
            }
            base.OnClosing(e);
        }

        // Provide a method to manually close the window (e.g. when the program exits)
        public void RealClose()
        {
            REAL_CLOSE = true;
            _subtitleWatchStop.Cancel();
            try
            {
                engine.Dispose();
            }
            catch
            {

            }
            this.Close();
        }

        private void OpenDialogueLogFolder_Click(object sender, RoutedEventArgs e)
        {
            string logPath = Services.DialogueLog.GetCurrentLogPath();
            string dir = System.IO.Path.GetDirectoryName(logPath);
            System.IO.Directory.CreateDirectory(dir); // no line has been written yet
            System.Diagnostics.Process.Start("explorer.exe", dir);
        }
    }
}
