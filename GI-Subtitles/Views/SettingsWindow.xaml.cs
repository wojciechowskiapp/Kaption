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
using System.Net.Http;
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
using GI_Subtitles.Core.Monitors;
using GI_Subtitles.Services.Validation;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.OCR;
using GI_Subtitles.Services.Startup;
using GI_Subtitles.Services.Usage;
using static GI_Subtitles.Core.Config.Config;
// PaddleOCRSharp also defines Logger.
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    public partial class SettingsWindow : Window
    {
        string Game = Config.Get<string>("Game") ?? "Genshin";
        // Every build ships the English OCR model.
        string InputLanguage = Config.Get("Input", "EN") ?? "EN";
        string OutputLanguage = Config.Get("Output", "PL") ?? "PL";
        public Dictionary<string, string> contentDict = new Dictionary<string, string>();

        // FileProtectionFactory selects the key source for machine-bound AES-256 files.
        private readonly IFileProtectionService _protectionService = FileProtectionFactory.Create();
        private readonly FileProtectionHelper _protectionHelper;

        readonly Dictionary<string, string> InputLanguages = new Dictionary<string, string>()
            {
                { "简体中文", "CHS"},
                { "English", "EN"},
                { "日本語", "JP"}
            };
        readonly Stopwatch sw = new Stopwatch();
        readonly static string dataDir = Services.Data.GameDataPaths.Root;
        public PaddleOCREngine engine;
        private readonly object _engineLoadLock = new object();
        double Scale = 1;
        INotifyIcon notifyIcon;
        private readonly string _version;
        [DllImport("user32.dll")]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll")]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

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
        private readonly string _startedGame;
        private bool MatchesLoadedGame(string game) =>
            !Shell.GameSwitchHold.AwaitsRestart(LoadedGame?.Invoke() ?? _startedGame, game);

        /// <summary>The subtitles of the game Kaption was started for, also while another game waits for a restart.</summary>
        internal bool LoadedMatcherReady => Matcher?.Loaded == true && Matcher.EntryCount > 0 && !LocalReaderMismatch
            && MatchesLoadedGame(_appliedSelection.Game);

        internal bool IsMatcherReady => LoadedMatcherReady && MatchesLoadedGame(Game);
        private const string InputRestartTag = "reading-language";
        private bool InputChangePending => !string.Equals(InputLanguage, _startedInput, StringComparison.OrdinalIgnoreCase);
        private bool _translationRestartPending;
        private bool SelectionPending => _translationRestartPending || InputChangePending || GameSwitchAwaitsRestart?.Invoke() == true;

        internal Action OnStopReadingForChange { get; set; }

        private void MarkTranslationRestartPending()
        {
            _translationRestartPending = true;
            if (IsOcrRunning?.Invoke() == true) OnStopReadingForChange?.Invoke();

            if (OutputLangRestartHint != null)
            {
                OutputLangRestartHint.Text = L("Dash_Status_RestartRequired", "Selected — restart required");
                OutputLangRestartHint.Visibility = Visibility.Visible;
            }
            UpdateDashboardStatus();
        }

        public Services.Translation.IGameDialogueContext ContextEngine;
        // Used to suppress initial UILangSelector SelectionChanged
        // events triggered by XAML default selection
        private bool _uiLangInitialized = false;

        public Action OnToggleOCR;
        public Action OnSelectRegion;
        public Action OnShowRegion;
        public Action OnToggleSubtitles;
        public Action OnOpenSetupWizard;
        // A new region invalidates the overlap override.
        // Startup can run before MainWindow subscribes.
        public Action OnCaptureRegionUserChanged;

        // Recheck overlap on focus loss so dragging a slider cannot open repeated dialogs.
        public Action OnOverlaySizeUserChanged;
        public Func<bool> IsOcrRunning;
        /// <summary>The game watcher's last probe: null before the first one.</summary>
        public Func<bool?> IsGameRunning;
        public Func<bool> IsSubtitleVisible;
        public Func<bool> IsEngineReady;

        // A CPU retry disables GPU OCR first to avoid repeating the same DirectML failure.
        public Action<bool> OnRetryEngineLoad;

        // Background initialization publishes status to the dashboard
        // and overlay through a volatile field.
        public enum EngineStatus
        {
            Loading,
            Ready,
            Failed,
        }

        private volatile int _engineStatus = (int)EngineStatus.Loading;

        public EngineStatus Engine => (EngineStatus)_engineStatus;

        // Assign the error before notifying UI subscribers and clear it on a successful retry.
        public Exception LastEngineError { get; private set; }

        // Subscribers run on the UI thread.
        public event EventHandler EngineStatusChanged;

        public void SetEngineStatus(EngineStatus next, Exception error = null)
        {
            int prev = System.Threading.Interlocked.Exchange(ref _engineStatus, (int)next);
            LastEngineError = next == EngineStatus.Failed ? error : null;
            if (prev == (int)next) return;

            void Fire() { try { EngineStatusChanged?.Invoke(this, EventArgs.Empty); } catch { } }
            if (Dispatcher.CheckAccess()) Fire();
            else try { Dispatcher.BeginInvoke(new Action(Fire)); } catch (Exception ex) { Logger.Log.Warn($"EngineStatusChanged marshal failed: {ex.Message}"); }
        }

        // DirectML optimizes only the first input shape.
        // Warm up with the actual capture dimensions.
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
            _startedGame = Game;
            _protectionHelper = new FileProtectionHelper(_protectionService);
            _reloader = new TranslationReloader(RunReloadAsync);
            _version = version;
            InitializeComponent();
            InitGamePickers();
            StartOnceCards.Changed += () => { CountSpotlight(); CountPcHint(); };
            RefreshPlayerChatPrivacy();
            Activated += (_, __) => RefreshPlayerChatPrivacy();
            EventHandler sayUnreadAgain = (_, _) => ShowTavernUnread(_tavernUnread); // its words are read out in the app's language
            GI_Subtitles.Views.Shell.UiLanguage.Changed += sayUnreadAgain;
            Closed += (_, _) => GI_Subtitles.Views.Shell.UiLanguage.Changed -= sayUnreadAgain;
            // Startup sync can publish its first status before this window exists.
            // Refresh again on Loaded.
            App.StartupStatusChanged += OnAppStartupStatusChanged;
            // Defer restart dialogs until Kaption regains focus
            // so they cannot interrupt the game.
            AppRestartPrompt.Router.Changed += OnRestartRequestChanged;
            Activated += OnActivatedOwedRestartPrompt;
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
            // Profiles still set to zh-CN or ja-JP use English.
            string uiLang = GI_Subtitles.Views.Shell.UiLanguage.Normalize(Config.Get("UILang", "en-US"));
            ApplyLanguage(uiLang);

            try
            {
                UILangSelector.SelectionChanged -= UILangSelector_SelectionChanged;
                var uiItem = UILangSelector.Items.Cast<ComboBoxItem>()
                    .FirstOrDefault(i => i.Tag is string tag && tag == uiLang);
                if (uiItem != null)
                {
                    UILangSelector.SelectedItem = uiItem;
                }
                UILangSelector.SelectionChanged += UILangSelector_SelectionChanged;
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"Failed to sync UI language selector: {ex.Message}");
            }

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
            _uiLangInitialized = true;

            UpdateWindowTitle();
            GameSelector.SelectionChanged += OnGameSelectorChanged;
            var item = GameSelector.Items.Cast<ComboBoxItem>().FirstOrDefault(i => i.Tag?.ToString() == Game);
            if (item != null)
            {
                GameSelector.SelectedItem = item;
            }
            // Ignore programmatic selections so first paint cannot trigger a restart prompt.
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
                }
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"Failed to init OutputLanguageCombo: {ex.Message}");
            }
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

            InitializeHotkeys();
            Logger.Log.Debug("InitializeHotkeys");

            _ = LoadAnnouncementsAsync();
            resetButton.Click += ResetButton_Click;
            int pad = Config.GetPad(DefaultPadVertical);
            int padHorizontal = Config.GetPadHorizontal(0);
            _suppressSliderUpdate = true;
            PadTextBox.Text = pad.ToString();
            PadHorizontalTextBox.Text = padHorizontal.ToString();
            PadVerticalSlider.Value = Math.Max(PadVerticalSlider.Minimum, Math.Min(PadVerticalSlider.Maximum, pad));
            PadHorizontalSlider.Value = Math.Max(PadHorizontalSlider.Minimum, Math.Min(PadHorizontalSlider.Maximum, padHorizontal));
            _suppressSliderUpdate = false;

            SeedOcrPacingBoxes();
            UiRefreshTextBox.Text = Config.Get<int>("UiRefreshInterval", 150).ToString();
            InitializeOcrModelSelector();

            ShowFrameBoxes();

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

            int fontSize = Config.Get<int>("Size", 22);
            FontSizeSlider.Value = Math.Max(FontSizeSlider.Minimum, Math.Min(FontSizeSlider.Maximum, fontSize));
            FontSizeTextBox.Text = fontSize.ToString();
            // A stored Segoe UI value can mean the default overlay face.
            string fontFamily = Services.Rendering.OverlayStyle.FromConfig().FontFamily;
            foreach (ComboBoxItem fontItem in FontFamilyComboBox.Items)
            {
                if ((string)fontItem.Tag == fontFamily) { FontFamilyComboBox.SelectedItem = fontItem; break; }
            }
            _suppressSliderUpdate = false;

            SyncCrashCheckBox();
            PlayerNameTextBox.Text = Config.Get<string>("PlayerName", "");
            InitializeQuickTranslateCard();

            InitializeLogTab();

            // Defer the inventory scan until the tab opens to keep startup quick.
            InitializeTranslationsTab();

            InitializeShell();
        }

        private void UILangSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_uiLangInitialized)
            {
                return;
            }

            if (UILangSelector.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            {
                SetUILanguage(tag);
            }
        }

        private void UILangCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // XAML raises SelectionChanged during construction.
            // Do not overwrite the saved language with the default.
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
                return;
            }

            try
            {
                SetUILanguage(tag);
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"UILangCombo: failed to apply '{tag}': {ex.Message}");
            }

            // Some strings are cached at construction.
            // Queue the restart offer so the dropdown and UI Automation can finish.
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

        // Unsupported cultures fall back to en-US.
        public void SetUILanguage(string cultureTag)
        {
            cultureTag = Shell.UiLanguage.Normalize(cultureTag);
            try
            {
                _uiLangInitialized = false;

                ApplyLanguage(cultureTag);
                Config.Set("UILang", cultureTag);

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

                // A programmatic change must not prompt for a second restart.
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

                if (notifyIcon != null)
                {
                    notifyIcon.RefreshMenuTexts();
                }

                InitializeHotkeys();

                UpdateWindowTitle();
            }
            finally
            {
                _uiLangInitialized = true;
            }
        }

        private void UpdateWindowTitle()
        {
            string page = L("App_Settings", "Settings");
            Title = string.IsNullOrWhiteSpace(page) ? "Kaption" : $"Kaption \u00B7 {page}";
            ApplyVersionToShell();
        }

        private void ApplyLanguage(string cultureTag)
        {
            try
            {
                var culture = new CultureInfo(cultureTag);
                CultureInfo.DefaultThreadCurrentCulture = culture;
                CultureInfo.DefaultThreadCurrentUICulture = culture;
            }
            catch (Exception ex) { Logger.Log.Error($"Invalid culture '{cultureTag}': {ex.Message}"); }

            // The strings live in the app's resources.
            // A test that builds this window has no app: nothing to merge into.
            var appResources = System.Windows.Application.Current?.Resources;
            if (appResources == null) return;

            var oldLangs = appResources.MergedDictionaries
                .Where(d => d.Source != null && d.Source.OriginalString.Contains("Resources/Strings"))
                .ToList();
            foreach (var d in oldLangs)
                appResources.MergedDictionaries.Remove(d);

            // WPF searches merged dictionaries in reverse.
            // Load English first to fill gaps in the selected locale.
            var enBase = new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/Resources/Strings.en-US.xaml", UriKind.Absolute)
            };
            appResources.MergedDictionaries.Add(enBase);

            if (!string.Equals(cultureTag, "en-US", StringComparison.OrdinalIgnoreCase))
            {
                var rd = new ResourceDictionary();
                switch (cultureTag)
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
                    appResources.MergedDictionaries.Add(rd);
                }
            }

            this.InvalidateVisual();
        }

        public async Task Load()
        {
            var over = _firstLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var initialSync = _loadAwaitedSync = App.InitialSyncTask;
            TranslationStackRequest installed = null;
            (string Pack, string Dialogue) before = default;
            try
            {
                try
                {
                    var request = CreateStackRequest(renew: false, live: false, null, null);
                    // Plain files of an old version are sealed by the load: beside a running sync that could undo its new pack.
                    if (request.LocalPair == null && TranslationStackBuilder.FilesPresent(request) && HasLocalDialogueFiles(request.GameDirectory)
                        && request.ProtectionHelper.FilesToMigrate(request.GameDirectory, request.OutputLanguage).Count == 0)
                    {
                        before = TranslationStackBuilder.FileStamps(request);
                        installed = request;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Logger.Log.Warn($"The installed subtitles could not be checked, loading them after the sync: {ex.Message}");
                }

                // Installed subtitles start at once, whatever the network does.
                // A newer pack takes their place while they run.
                if (installed != null) await CheckDataAsync();
                else
                {
                    await InitialSyncOverAsync(initialSync);
                    await (FetchGameData ?? EnsureGameDataReadyAsync)();
                    await CheckDataAsync();
                }
            }
            finally
            {
                over.TrySetResult();
                if (!Dispatcher.HasShutdownStarted) _ = Dispatcher.BeginInvoke(new Action(TryReloadAfterStartupUpdate));
                ShowPackUseSoon(); // The last index update can reach setup before the first load settles.
            }
            if (installed == null) return;
            await InitialSyncOverAsync(initialSync);
            await (FetchGameData ?? EnsureGameDataReadyAsync)();
            if (!MatchesStackSelection(installed) || TranslationStackBuilder.FileStamps(installed) is var now && now == before) return;
            await ReloadTranslationAsync(now.Dialogue == before.Dialogue ? TranslationReloadScope.Pack : TranslationReloadScope.PackAndDialogue,
                "the start's check brought newer files");
        }

        private static async Task InitialSyncOverAsync(Task sync)
        {
            if (sync == null) return;
            try { await sync.ConfigureAwait(false); }
            catch (Exception ex) { Logger.Log.Warn($"Initial language update failed (non-fatal): {ex.Message}"); }
        }

        // Bootstrap missing files before building the matcher.
        private async Task EnsureGameDataReadyAsync()
        {
            if (LocalSubtitlePair.Selected(Game, InputLanguage) != null) return;
            try
            {
                var license = App.LicenseService;
                if (license == null)
                {
                    Logger.Log.Warn("EnsureGameDataReady: LicenseService not initialised yet — skipping bootstrap.");
                    return;
                }

                var progress = _firstLoad is { Task.IsCompleted: true } ? null : new Progress<(int percent, string message)>(p =>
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

                // Show the requested language pair until loading settles.
                // A game switch during sync can trigger a premature file check.
                var (game, input, output) = (Game, InputLanguage, OutputLanguage);
                if (_firstLoad is { Task.IsCompleted: false } && !Dispatcher.HasShutdownStarted)
                    _ = Dispatcher.BeginInvoke(new Action(() =>
                    {
                        _firstLoadPack = (game, output);
                        SetupStateChanged?.Invoke();
                    }));

                // The 30-second stall watchdog and mirror budgets allow slow downloads
                // that a total timeout cut off (KAPTION-DESKTOP-6).
                var result = await bootstrap.EnsureReadyAsync(
                    game, input, output, progress, CancellationToken.None).ConfigureAwait(false);

                if (!result.Ready)
                {
                    Logger.Log.Warn($"Bootstrap: not ready — {result.FailureReason ?? "(no reason given)"}");
                    await Dispatcher.InvokeAsync(() =>
                    {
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
                    if (!MatchesLoadedGame(newValue)) OnStopReadingForChange?.Invoke();
                    Game = newValue;
                    if (!Directory.Exists(Path.Combine(dataDir, Game)))
                    {
                        Directory.CreateDirectory(Path.Combine(dataDir, Game));
                    }
                    _pendingPackChoice = null;
                    Config.Set("Game", newValue);

                    // Reseed after a switch or the old game's pacing
                    // could become a global override.
                    SeedOcrPacingBoxes();

                    // A restart would repeat the expensive rebuild.
                    PromptRestartForGameChange(previousGame, newValue);

                    if (MatchesLoadedGame(Game)) await CheckDataAsync(true);

                    // Filter immediately so the old game's rows disappear
                    // while the new inventory loads.
                    _translationsView?.Refresh();
                    _ = RefreshTranslationsAsync();
                }
            }
        }

        // The recognizer loads its input model at startup.
        private void InputLanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!(InputLanguageCombo?.SelectedItem is ComboBoxItem selected)) return;
            string tag = selected.Tag?.ToString();
            if (string.IsNullOrEmpty(tag)) return;

            string previous = Config.Get("Input", "EN") ?? "EN";
            if (string.Equals(previous, tag, StringComparison.OrdinalIgnoreCase))
                return;

            _ = SelectReadingLanguage(tag);
        }

        internal Task SelectReadingLanguage(string tag)
        {
            _pendingPackChoice = null;
            Config.Set("Input", tag);
            InputLanguage = tag;
            Logger.Log.Info($"Reading language selected: {tag}.");
            if (InputChangePending)
                PromptRestartForTranslationChange(InputRestartTag, keepReading: true);
            else
                AppRestartPrompt.Router.Settle(InputRestartTag);
            UpdateDashboardStatus();
            return _owedReload is { } owed ? ReloadTranslationAsync(owed, "the running reading language is selected again") : Task.CompletedTask;
        }

        // The matcher and dictionary caches depend on the target language.
        private void OutputLanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!(OutputLanguageCombo?.SelectedItem is ComboBoxItem selected)) return;
            string tag = selected.Tag?.ToString();
            if (string.IsNullOrEmpty(tag)) return;

            string previous = Config.Get("Output", "PL") ?? "PL";
            if (string.Equals(previous, tag, StringComparison.OrdinalIgnoreCase))
                return;

            _pendingPackChoice = null;
            Config.Set("Output", tag);
            Logger.Log.Info($"Output language changed: {previous} -> {tag}.");
            RebindMyFixes();

            if (OutputLangRestartHint != null)
                OutputLangRestartHint.Visibility = Visibility.Visible;
        }

        public bool FileExists() =>
            TranslationStackBuilder.FilesPresent(CreateStackRequest(false, false, null, null));

        // Only a newer successful load supersedes this one.
        // A failed reload must leave a usable result in place.
        private int _stackGeneration;
        // Only the UI thread updates the latest applied generation.
        private int _appliedGeneration;
        // A repair waits for newer loads that are still running.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<int, TaskCompletionSource> _runningLoads = new();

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

        // Only older writers may wait for newer ones.
        private async Task NewerLoadsOverAsync(int generation)
        {
            while (_runningLoads.FirstOrDefault(l => l.Key > generation).Value is { } newer) await newer.Task;
        }

        public async Task CheckDataAsync(bool renew = false, RepairStage repair = RepairStage.Allowed)
        {
            if (InputChangePending && LoadedMatcherReady)
            {
                await ReloadTranslationAsync(TranslationReloadScope.PackAndDialogue, "data check");
                return;
            }
            using var load = BeginLoad();
            int generation = load.Generation;
            bool IsCurrent() => generation == Volatile.Read(ref _stackGeneration);

            // Load can start on a worker, where Progress<T> would miss the UI context.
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

            // Matcher progress covers 50–98% and can arrive off the UI thread.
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

            // The dictionary the running reader uses stays in place
            // until the new one replaces it below.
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
                    // Retry once for a damaged file or a changed device key.
                    // A locked file tells us nothing about its contents.
                    bool held = SafeFile.IsHeld(ex);
                    IReadOnlyList<UnreadablePack> packs = null;
                    if (repair == RepairStage.Allowed && !held && (CryptoFailure.IsCryptographic(ex) || CryptoFailure.IsDamaged(ex)))
                        packs = await Task.Run(() => TranslationStackBuilder.PacksToRepair(request));

                    // Report to Sentry only after recovery options run out.
                    if (packs != null || held || repair == RepairStage.Failed) Logger.Log.Warn($"Failed to load dictionary: {ex.Message}", ex);
                    else Logger.Log.Error($"Failed to load dictionary: {ex.Message}", ex);

                    if (packs != null)
                    {
                        // A newer load may already be reading a
                        // replacement for the failed file.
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
                // A truncated file can appear empty.
                if (dictionary.Entries.Count == 0 && request.LocalPair == null && await ShowLoadFailedAsync(request, IsCurrent, onlyDamaged: true)) return;
            }

            var newDictionary = dictionary.Entries;
            await Dispatcher.InvokeAsync(() =>
            {
                Status.Content = $"Loaded {newDictionary.Count} key-values, {request.Source} -> {request.Target}";
                Logger.Log.Debug(Status.Content);
            });

            // A few nontrivial samples help identify a pack from the wrong game.
            try
            {
                if (newDictionary.Count > 0 && request.LocalPair == null)
                {
                    var samples = new List<string>(3);
                    foreach (var kv in newDictionary)
                    {
                        if (samples.Count >= 3) break;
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

            GI_Subtitles.Core.Runtime.RamDiag.SweepAfterLoading();
            _ = Task.Run(() => Leftovers.Remove(GameDataPaths.Root, DateTime.Now));

            // Dialogue graph hashes always reference English, regardless of OCR language.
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
                    var engine = await PrepareContextAsync(engineGame, gameDataDir, textMapEnPath, newDictionary, engineProgress,
                        allowDownload: request.LocalPair == null);
                    if (engine == null)
                        return;

                    if (Dispatcher.HasShutdownStarted)
                        return;
                    await Dispatcher.InvokeAsync(() =>
                    {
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
                            // IsLoaded means ready for lazy loading.
                            // The roughly 200,000 nodes can still be on disk.
                            Logger.Log.Info("DialogueContextEngine prepared — HOT CACHE will materialise on first OCR match (deferred load).");
                        }
                        else
                        {
                            Status.Content = $"Ready - {contentDict.Count:N0} entries (prediction offline)";
                            Logger.Log.Warn("DialogueContextEngine failed to prepare — HOT CACHE / prefix-suppression disabled. Check earlier log lines for bundle-meta / parse errors.");
                        }
                        UpdateDashboardStatus();
                    });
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
        }

        private string PackPlayerName => OutputLanguage == "CHS" ? "旅行者" : "Traveler";

        private bool MatchesStackSelection(TranslationStackRequest built) =>
            built != null && MatchesLoadedGame(built.Game) && built.LocalPair == LocalSubtitlePair.Selected(Game, _startedInput)
            && (built.LocalPair?.ExactOnly != true || built.LocalPlayerName == Config.Get("PlayerName", ""))
            && string.Equals(Game, built.Game, StringComparison.OrdinalIgnoreCase)
            && string.Equals(_startedInput, built.InputLanguage, StringComparison.OrdinalIgnoreCase)
            && string.Equals(OutputLanguage, built.OutputLanguage, StringComparison.OrdinalIgnoreCase);

        private TranslationStackRequest CreateStackRequest(bool renew, bool live,
            IProgress<(int percent, string message)> dictionaryProgress, IProgress<(int percent, string message)> matcherProgress) =>
            new()
            {
                Game = Game,
                InputLanguage = _startedInput,
                OutputLanguage = OutputLanguage,
                LocalPair = LocalSubtitlePair.Selected(Game, _startedInput),
                LocalPlayerName = Config.Get("PlayerName", ""),
                UserName = PackPlayerName,
                Renew = renew,
                Live = live,
                ProtectionHelper = _protectionHelper,
                ProtectionService = _protectionService,
                GameDirectory = Path.Combine(dataDir, Game),
                DictionaryProgress = dictionaryProgress,
                MatcherProgress = matcherProgress,
            };

        // Swap dictionary and matcher together on the UI thread
        // so the resolver never sees a mismatched pair.
        private bool ApplyStack(BuiltStack stack, int generation, TranslationStackRequest built,
            IGameDialogueContext newContext = null, bool live = false)
        {
            bool stale = generation < _appliedGeneration || !MatchesStackSelection(built);
            if (stale)
            {
                Logger.Log.Info("Translation stack discarded: a newer load or another selection took over while it was built.");
                // Nobody else is still building: the Start card must not wait for it.
                if (Math.Max(generation, _appliedGeneration) == Volatile.Read(ref _stackGeneration)) _indexBuildStartedUtc = null;
                return false;
            }

            // Startup loads context later. A live reload swaps it with the rest of the stack.
            var previous = TranslationStackSwap.Swap(ref contentDict, ref Matcher, ref ContextEngine, stack, newContext, resetStayingContext: live);
            ActiveLocalPair = built.LocalPair;
            _appliedSelection = (built.Game, built.InputLanguage, built.OutputLanguage, built.LocalPair);
            _appliedLocalName = built.LocalPlayerName;
            _appliedPack = built.LocalPair == null ? (built.Game, built.InputLanguage, built.OutputLanguage) : default;
            ActiveLocalPair?.RetireAfterLoad();
            LocalIndexUnavailable = false;
            _unreadableFiles = null;
            _indexBuildStartedUtc = null;   // an empty stack ends the build too: a start without a pack applies one
            RefreshLocalFiles();
            ApplyLearnLanguage(built);
            // Never reuse the previous game's context while the new one loads.
            if (!live || built.LocalPair?.ExactOnly == true) ContextEngine = null;
            _appliedGeneration = generation;
            return true;
        }

        // Load itself downloads a missing graph. Local imports may only reuse a cached bundle.
        private bool HasLocalDialogueFiles(string directory) =>
            File.Exists(Path.Combine(directory, "TextMapEN.json")) &&
            DialogGraphDownloader.GraphExists(directory, _protectionHelper);

        private async Task<IGameDialogueContext> PrepareContextAsync(
            string game, string gameDataDir, string textMapEnPath, Dictionary<string, string> pack,
            IProgress<(int percent, string message)> engineProgress, bool allowDownload = true)
        {
            var engine = GameDialogueContextFactory.Create(game);
            // Without file protection the graph lookup misses encrypted .gisub files
            // and can download 127 MB of plaintext over them.
            engine.Load(gameDataDir, textMapEnPath, engineProgress, _protectionHelper, pack);

            // Sync checks existence only. A changed device key requires a fresh download.
            var failure = engine.LastPrepareFailure;
            if (allowDownload && failure == DialoguePrepareFailure.DamagedFile && !GamedataSyncService.MayRepairDamage(game))
                Logger.Log.Error($"Gamedata bundle for {game} is damaged again after it was downloaded a second time — prediction stays offline.");
            else if (allowDownload && _gamedataRecoveryGate.TryBegin(game, failure))
                engine = await RecoverGamedataBundleAsync(engine, game, gameDataDir, textMapEnPath, pack, engineProgress);
            return engine;
        }

        // Static: "once per game" has to hold for the whole process.
        private static readonly GamedataRecoveryGate _gamedataRecoveryGate = new GamedataRecoveryGate();

        // Download over the old files so a failed repair can keep the existing engine.
        private async Task<IGameDialogueContext> RecoverGamedataBundleAsync(
            IGameDialogueContext failed, string game, string gameDataDir, string textMapEnPath, Dictionary<string, string> pack,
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
            engine.Load(gameDataDir, textMapEnPath, engineProgress, _protectionHelper, pack);
            if (engine.LastPrepareFailure is DialoguePrepareFailure.StaleMachineBoundFile or DialoguePrepareFailure.DamagedFile)
            {
                Logger.Log.Error(
                    $"Gamedata bundle for {game} still cannot be read ({engine.LastPrepareFailure}) after a new download — "
                    + "prediction stays offline this session.");
            }
            return engine;
        }

        // WPF cancels queued dispatcher calls during shutdown.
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

        // After device loss, D3D12 refuses a new device on the same adapter
        // until the old one is released.
        public void LoadEngine(bool? useGpuOverride = null, string profileOverride = null, bool releaseCurrentFirst = false)
        {
            // Serialize construction and publication
            // so another initializer cannot dispose a session mid-swap.
            lock (_engineLoadLock)
            {
                // The field keeps pointing at the disposed engine
                // until the swap: its calls refuse, none dereference null.
                if (releaseCurrentFirst) engine?.Dispose();
                string readerSource = LocalSubtitlePair.Selected(Game, _startedInput)?.Source ?? _startedInput;
                PaddleOCREngine replacement = LoadEngine(
                    readerSource, useGpuOverride, profileOverride);
                PaddleOCREngine previous = engine;
                engine = replacement;
                previous?.Dispose(); // a no-op when already released above
            }
        }

        // Rebuilds usually take a second. Waiting reads must stay below the 15 s watchdog.
        private static readonly TimeSpan DetectorRebuildBudget = TimeSpan.FromSeconds(10);

        // Call off the UI thread. Lock with LoadEngine and reread the area
        // so a swap cannot dispose the detector mid-build.
        public void FitDetectorToArea(Func<OpenCvSharp.Size?> currentArea)
        {
            lock (_engineLoadLock)
            {
                PaddleOCREngine current = engine;
                if (current == null || currentArea() is not { } area) return;
                current.PrepareDetectorFor(area, DetectorRebuildBudget);
            }
        }

        // The 3 s warm-up budget covers two DirectML shape compilations
        // at about 1.1 s each plus device initialization.

        public static PaddleOCREngine LoadEngine(
            string input,
            bool? useGpuOverride = null,
            string profileOverride = null)
            => LoadEngine(input, useGpuOverride, profileOverride, readCheck: null);

        // The probe reuses compiled shapes, so this budget detects hangs.
        private static readonly TimeSpan OcrReadCheckTimeout = TimeSpan.FromSeconds(10);

        internal static PaddleOCREngine LoadEngine(
            string input,
            bool? useGpuOverride,
            string profileOverride,
            Func<PaddleOCREngine, OpenCvSharp.Size, bool?> readCheck)
        {
            readCheck ??= (candidate, canvas) => OcrReadProbe.TryRead(candidate, canvas, OcrReadCheckTimeout);
            bool useGpu = useGpuOverride ?? Config.Get("UseGpuOcr", true);
            // Quarantine overrides the GPU preference for this release
            // without changing the saved setting.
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
                // A fresh object per engine: PaddleOCREngine keeps the reference,
                // and the read check holds two engines.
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
                    // Low-confidence detections can be textures or game UI.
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

                // Every engine built here is returned or disposed,
                // also when a constructor or warm-up throws.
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
                        int[] candidates = choice.Index == 0 ? new[] { 0 } : new[] { choice.Index, 0 };
                        foreach (int gpuId in candidates)
                        {
                            string label = DescribeOcrAdapter(gpuId);
                            Logger.Log.Info($"DirectML target adapter {gpuId}: {label} " +
                                            $"({(gpuId == choice.Index ? choice.Reason : "adapter 0, as before the GPU choice")}).");

                            PaddleOCREngine gpu = Build(NewParameters(true, gpuId));
                            if (!gpu.IsUsingGpu)
                            {
                                // A driver failure or disconnected eGPU can silently
                                // leave CPU sessions. Try the next GPU.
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
                        // Persist CPU fallback only
                        // after two consecutive affected launches of this version.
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
                // .NET caches native load failures, so switching profiles cannot help.
                // MainWindow reports the failure once.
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
                    // Error would duplicate the Sentry event sent by KickOffEngineInit.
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

        // BuildProfile disposes its failed engines before we retry.
        // Only DirectML is GPU-specific.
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

        // Reject a fast GPU only if CPU reads the word it missed. Keep that warm CPU engine.
        // A Windows refusal blocks startup. Other inconclusive checks leave the GPU enabled.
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

        // Recheck a slow warm-up with compiled shapes
        // so temporary contention cannot disable GPU OCR for a release.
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

        // Keep shortcuts taught by the hint card on the everyday list.
        internal static bool IsRarelyUsedHotkey(int id) => id is 9001 or 9004 or 9006;

        public void InitializeHotkeys()
        {
            _loadedHotkeys = HotkeySettingsManager.LoadSettings();

            // Without digits, Ctrl+1 appears blank
            // and saving replaces the key with a null character.
            var availableKeys = HotkeySettingsManager.AvailableKeys();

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

            // XAML can raise events before either list exists.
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

        public void InitializeKey(IntPtr handle)
        {
            Logger.Log.Debug("OnSourceInitialized");
            _windowHandle = handle;
            RegisterAllHotkeys();
        }

        private readonly HashSet<int> _hotkeysHeld = new();
        private HashSet<int> _hotkeysRefused = new();
        private bool _hotkeyScopeActive;

        private void RegisterAllHotkeys()
        {
            // A test run must not take the player's global shortcuts
            // while it is up (startup and a hotkey save alike).
            if (GI_Subtitles.Common.E2EMode.IsActive) return;

            UnregisterAllHotkeys();
            // A shortcut outside the current scope has not been tested for conflicts.
            foreach (var hotkey in _hotkeys)
                if (!_hotkeyScopeActive && !HotkeyScope.IsAlwaysOn(hotkey.Id)) HotkeySettingsManager.ReportRegistration(hotkey.Id, true);
            ApplyHotkeyPlan(new HashSet<int>(), forceNotify: true);
        }

        // Release game shortcuts when focus leaves the game
        // and Kaption so other applications can use them.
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
            var (register, unregister) = HotkeyScope.Plan(_hotkeys.Where(h => h.SelectedKey != '\0').Select(h => h.Id), _hotkeysHeld, _hotkeyScopeActive, chatOn, _recordingShortcut);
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
            // A disabled chat binding must not appear as a conflict.
            foreach (int id in refused.Where(id => !HotkeyScope.IsWanted(id, chatOn)).ToList())
            {
                refused.Remove(id);
                HotkeySettingsManager.ReportRegistration(id, true);
            }
            bool changed = !refused.SetEquals(_hotkeysRefused);
            _hotkeysRefused = refused;
            if (CharactersPage?.IsVisible == true)
                CharactersPage.ShowShortcut(((ICharacterPageHost)this).QuickTranslateShortcut);
            // Alt+Tab can pass through several windows.
            // Refresh only when the conflict list changes.
            if (!forceNotify && !changed) return;
            SetHotkeyConflicts(_hotkeys.Where(h => refused.Contains(h.Id)).Select(h => h.DisplayText).ToList());
            OnHotkeysRegistered?.Invoke();
        }

        private uint GetVirtualKeyFromChar(char c)
        {
            if (HotkeyScope.IsFunctionKey(c)) return (uint)(0x70 + c - HotkeyScope.FirstFunctionKey);
            // ASCII digits and uppercase letters have matching Win32 virtual key codes.
            if (char.IsLetterOrDigit(c))
            {
                return (uint)char.ToUpper(c);
            }
            if (c == '`') return 0xC0;

            return 0;
        }

        private bool RegisterHotkey(HotkeyViewModel hotkey)
        {
            // Holding a quick-translate key must never start another screen read.
            uint modifiers = HotkeyScope.IsAlwaysOn(hotkey.Id) ? MOD_NOREPEAT : MOD_NONE;
            if (hotkey.IsCtrl) modifiers |= MOD_CTRL;
            if (hotkey.IsShift) modifiers |= MOD_SHIFT;
            if (hotkey.IsAlt) modifiers |= MOD_ALT;

            uint virtualKey = GetVirtualKeyFromChar(hotkey.SelectedKey);



            if (RegisterHotKey(_windowHandle, hotkey.Id, modifiers, virtualKey)) return true;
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
                // InitializeHotkeys reads the saved file: the defaults are written first,
                // or nothing would reset.
                HotkeySettingsManager.ResetToDefaults();
                InitializeHotkeys();
                RegisterAllHotkeys();
                RefreshHotkeysCard();
            }
        }

        private void HotkeyChip_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is System.Windows.Controls.Button btn) ||
                !(btn.DataContext is HotkeyViewModel vm)) return;

            // Only one row can listen for a key at a time.
            if (_hotkeys != null)
            {
                foreach (var other in _hotkeys)
                {
                    if (!ReferenceEquals(other, vm)) other.IsEditing = false;
                }
            }

            if (vm.IsEditing)
            {
                vm.IsEditing = false;
            }
            else
            {
                vm.IsEditing = true;
                // PreviewKeyDown needs keyboard focus even when recording began with the mouse.
                System.Windows.Input.Keyboard.Focus(btn);
            }
        }

        // Save immediately unless another row owns the shortcut.
        private void HotkeyChip_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (!(sender is System.Windows.Controls.Button btn) ||
                !(btn.DataContext is HotkeyViewModel vm)) return;
            if (!vm.IsEditing) return;

            if (e.Key == System.Windows.Input.Key.Escape)
            {
                vm.IsEditing = false;
                e.Handled = true;
                return;
            }

            // WPF can wrap Alt combinations in Key.System.
            var key = e.Key == System.Windows.Input.Key.System ? e.SystemKey : e.Key;

            if (IsModifierKey(key))
            {
                e.Handled = true;
                return;
            }

            char? ch = TryKeyToChar(key);
            // A shortcut cannot hold the Windows key, and Keyboard.Modifiers never reports it.
            if (ch == null || Keyboard.IsKeyDown(Key.LWin) || Keyboard.IsKeyDown(Key.RWin))
            {
                e.Handled = true;
                return;
            }

            var mods = System.Windows.Input.Keyboard.Modifiers;
            bool ctrl = (mods & System.Windows.Input.ModifierKeys.Control) != 0;
            bool shift = (mods & System.Windows.Input.ModifierKeys.Shift) != 0;
            bool alt = (mods & System.Windows.Input.ModifierKeys.Alt) != 0;
            if (!HotkeyScope.Allowed(vm.Id, ch.Value, ctrl, shift, alt))
            {
                vm.IsEditing = false;
                e.Handled = true;
                ModernDialog.Warn(this, vm.Description, L("Hotkey_Modifier_Body", "Hold Ctrl, Alt or Shift, or use a function key."));
                return;
            }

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

            PersistAndReRegisterHotkeys();
        }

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

        // Cancel on focus loss so typing in another control cannot change a shortcut.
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
            if (k is >= Key.F1 and <= Key.F24) return (char)(HotkeyScope.FirstFunctionKey + (k - Key.F1));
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
            catch { }
            try { AppRestartPrompt.Router.Changed -= OnRestartRequestChanged; }
            catch { }
            try { EngineStatusChanged -= OnEngineStatusChanged; }
            catch { }
            base.OnClosed(e);
        }

        // SetEngineStatus dispatches this event to the UI thread.
        private void OnEngineStatusChanged(object sender, EventArgs e)
        {
            // A compatibility fallback may have completed after the source changed.
            if (Engine == EngineStatus.Ready)
            {
                if (LocalReaderMismatch && LocalSourceText.RequiresV6(ActiveLocalPair?.Source))
                {
                    if (IsOcrRunning?.Invoke() == true) OnStopReadingForChange?.Invoke();
                }
                else if (LocalReaderMismatch && !_translationRestartPending)
                    PromptRestartForTranslationChange(TranslationRestartTag);
                RefreshLocalFiles();
            }
            try { UpdateDashboardStatus(); }
            catch (Exception ex) { Logger.Log.Warn($"OnEngineStatusChanged: UpdateDashboardStatus threw: {ex.Message}"); }
            // A rebuild can quarantine the GPU mid-session.
            try { RefreshGpuOcrControls(); }
            catch (Exception ex) { Logger.Log.Warn($"OnEngineStatusChanged: RefreshGpuOcrControls threw: {ex.Message}"); }
        }

        private void OnAppStartupStatusChanged(object sender, EventArgs e)
        {
            // Startup status changes already arrive on the UI thread.

            var status = App.StartupStatus;
            TrackSetupSync(status, App.InitialSyncTask);

            // The first inventory scan can precede the download.
            // Refresh when startup sync settles, even on failure.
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

        private void DashToggleOcr_Click(object sender, RoutedEventArgs e)
        {
            OnStateCardPrimary();
        }

        private void DashSelectRegion_Click(object sender, RoutedEventArgs e)
        {
            OnSelectRegion?.Invoke();
        }

        private void DashShowRegion_Click(object sender, RoutedEventArgs e)
        {
            OnShowRegion?.Invoke();
        }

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

        // Detect off the UI thread. A null message means a later edit superseded the lookup.
        private async Task<(bool Placed, string Text)> PlaceGameFrameAsync()
        {
            // A drawing, typed pixels or another game picked
            // while the lookup runs are newer than its answer: keep them.
            AreaSnapshot before = AreaSnapshot.Take();
            var result = await Task.Run(() => AutoRegionService.Detect(before.Game));
            if (!before.IsCurrent) return (false, null);

            if (!result.Success)
                return (false, result.GameMinimised ? L("shell_Region_DetectMinimised", "\u2717 The game is minimised. Bring it back and try again.")
                    : result.WindowTooSmall ? L("shell_Region_DetectTooSmall", "\u2717 The game's window is too small. Make it bigger and try again.")
                    : result.OffScreen ? L("shell_Region_DetectOffScreen", "\u2717 The game's window is partly off the screen. Move it back and try again.")
                    : result.NoGameWindow ? L("shell_Region_DetectNoGame", "\u2717 Start the game and try again.")
                    : L("shell_Region_DetectFailed", "\u2717 Couldn't set the frame. Try again in a moment."));

            DialogueAreaStore.Commit(result.DialogueRegion, DialogueAreaMode.Auto, AreaOrigin.Placed, quiet: false, result.Client);

            notifyIcon.ShowRegionOverlay(TimeSpan.FromSeconds(5));
            UpdateDashboardRegionInfo();

            // Validate overlap on the UI thread after saving the region.
            OnCaptureRegionUserChanged?.Invoke();
            return (true, string.Format(System.Globalization.CultureInfo.CurrentUICulture,
                L("shell_Region_DetectPlaced", "\u2713 Frame set to the game's dialogue ({0})"), result.Resolution));
        }

        private void DashSetupGuide_Click(object sender, RoutedEventArgs e)
        {
            OnOpenSetupWizard?.Invoke();
        }

        private void DashChangeTranslation_Click(object sender, RoutedEventArgs e)
        {
            if (_cardState?.Kind == Shell.StartCardKind.ReaderFailed)
            {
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
            ShowGamePicker(StartGamePicker.Visibility != Visibility.Visible);
        }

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

        // Theme status colours meet AA contrast on white.
        private System.Windows.Media.Brush StatusBrush(string key) =>
            TryFindResource(key) as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.Gray;

        private static string L(string key, string fallback)
            => System.Windows.Application.Current?.TryFindResource(key) as string ?? fallback;

        // Malformed translation placeholders fall back to English.
        private static string FormatL(string key, string fallback, params object[] args)
        {
            try { return string.Format(CultureInfo.CurrentCulture, L(key, fallback), args); }
            catch (FormatException) { return string.Format(CultureInfo.CurrentCulture, fallback, args); }
        }

        private void ShowSignInRequired() => GI_Subtitles.Views.ModernDialog.Warn(
            owner: this,
            title: L("Dialog_SignInRequired_Title", "Sign in required"),
            body: L("Dialog_SignInRequired_Body", "Sign in to your Kaption account to download translation packs."));

        // Save the game before asking. Declining a restart still changes the next launch,
        // when game data is initialized.
        private void PromptRestartForGameChange(string oldGame, string newGame)
        {
            const string tag = "game";
            if (MatchesLoadedGame(newGame))
            {
                AppRestartPrompt.Router.Settle(tag);
                return;
            }
            try
            {
                string title = L("Dialog_RestartGame_Title", "Restart to switch games");
                string bodyFmt = L("Dialog_RestartGame_Body",
                    "Switching from {0} to {1}. Restart Kaption to load the new game’s subtitles?");
                string primary = L("Dialog_RestartGame_Restart", "Restart now");
                string secondary = L("Dialog_RestartGame_Later", "Later");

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
                    tag: tag);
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
                    // Automatic mode with nothing saved: Kaption places the frame
                    // when the game shows up.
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

                bool frameSet = CaptureRegionValidator.TryParse(regionStr, out _, out _, out _, out _);
                DashRegionInfo.Visibility = !frameSet || IsAdvancedMode ? Visibility.Visible : Visibility.Collapsed;

                ShowFrameBoxes();
                SyncExactFrameCheck();
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"UpdateDashboardRegionInfo error: {ex}");
            }
        }

        private bool _suppressSliderUpdate = false;

        // Match the overlay's per-game offset in DIPs
        // or the first slider edit moves the panel (ZZZ defaults to -180).
        private static int DefaultPadVertical =>
            Services.Detection.GameRegionProfile.ForCurrentGame().SubtitlePadVertical;

        private void PadVerticalSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressSliderUpdate || PadTextBox == null) return;
            int pad = (int)e.NewValue;
            PadTextBox.Text = pad.ToString();
            int padHorizontal = Config.GetPadHorizontal(0);
            Config.SetDeferred("Pad", new int[] { pad, padHorizontal });
            UpdateMainWindowLayout();
        }

        private void PadHorizontalSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressSliderUpdate || PadHorizontalTextBox == null) return;
            int padHorizontal = (int)e.NewValue;
            PadHorizontalTextBox.Text = padHorizontal.ToString();
            int pad = Config.GetPad(DefaultPadVertical);
            Config.SetDeferred("Pad", new int[] { pad, padHorizontal });
            UpdateMainWindowLayout();
        }

        private void PadTextBox_LostFocus(object sender, RoutedEventArgs e)
        {
            int current = Config.GetPad(DefaultPadVertical);
            if (!int.TryParse(PadTextBox.Text, out int pad)) pad = current;
            PadTextBox.Text = pad.ToString();
            if (pad != current)
            {
                _suppressSliderUpdate = true;
                PadVerticalSlider.Value = Math.Max(PadVerticalSlider.Minimum, Math.Min(PadVerticalSlider.Maximum, pad));
                _suppressSliderUpdate = false;
                int padHorizontal = Config.GetPadHorizontal(0);
                Config.Set("Pad", new int[] { pad, padHorizontal });
                UpdateMainWindowLayout();
                OnOverlaySizeUserChanged?.Invoke();
            }
        }

        private void PadHorizontalTextBox_LostFocus(object sender, RoutedEventArgs e)
        {
            int current = Config.GetPadHorizontal(0);
            if (!int.TryParse(PadHorizontalTextBox.Text, out int padHorizontal)) padHorizontal = current;
            PadHorizontalTextBox.Text = padHorizontal.ToString();
            if (padHorizontal != current)
            {
                _suppressSliderUpdate = true;
                PadHorizontalSlider.Value = Math.Max(PadHorizontalSlider.Minimum, Math.Min(PadHorizontalSlider.Maximum, padHorizontal));
                _suppressSliderUpdate = false;
                int pad = Config.GetPad(DefaultPadVertical);
                Config.Set("Pad", new int[] { pad, padHorizontal });
                UpdateMainWindowLayout();
                OnOverlaySizeUserChanged?.Invoke();
            }
        }

        private void MaxHeightSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressSliderUpdate || MaxHeightTextBox == null) return;
            int val = (int)e.NewValue;
            if (val <= (int)MaxHeightSlider.Minimum)
            {
                MaxHeightTextBox.Text = "Auto";
                Config.SetDeferred("MaxOverlayHeight", 0);
            }
            else
            {
                MaxHeightTextBox.Text = val.ToString();
                Config.SetDeferred("MaxOverlayHeight", val);
            }
            UpdateMainWindowLayout();
        }

        private void MaxHeightTextBox_LostFocus(object sender, RoutedEventArgs e)
            => CommitLimit(MaxHeightTextBox, MaxHeightSlider, "MaxOverlayHeight", SubtitleOverlayDefaults.MaxOverlayHeight);

        private void CommitLimit(TextBox box, Slider slider, string key, int fallback)
        {
            int current = Config.Get(key, fallback);
            string text = box.Text.Trim();
            int value;
            if (text.Equals("Auto", StringComparison.OrdinalIgnoreCase)) value = 0;
            else if (!int.TryParse(text, out value) || value < 0) value = current;
            box.Text = value > 0 ? value.ToString() : "Auto";
            if (value == current) return;

            _suppressSliderUpdate = true;
            slider.Value = Math.Clamp(value, slider.Minimum, slider.Maximum);
            _suppressSliderUpdate = false;
            Config.Set(key, value);
            UpdateMainWindowLayout();
            OnOverlaySizeUserChanged?.Invoke();
        }

        private void MaxWidthSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressSliderUpdate || MaxWidthTextBox == null) return;
            int val = (int)e.NewValue;
            if (val <= (int)MaxWidthSlider.Minimum)
            {
                MaxWidthTextBox.Text = "Auto";
                Config.SetDeferred("MaxOverlayWidth", 0);
            }
            else
            {
                MaxWidthTextBox.Text = val.ToString();
                Config.SetDeferred("MaxOverlayWidth", val);
            }
            UpdateMainWindowLayout();
        }

        private void MaxWidthTextBox_LostFocus(object sender, RoutedEventArgs e)
            => CommitLimit(MaxWidthTextBox, MaxWidthSlider, "MaxOverlayWidth", SubtitleOverlayDefaults.MaxOverlayWidth);

        private void AutoShrinkCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            // XAML raises this before saved settings load.
            // Writing now would reset a saved off value.
            if (!IsInitialized) return;
            Config.Set("AutoShrinkText", AutoShrinkCheckBox.IsChecked == true);
            UpdateMainWindowLayout();
        }

        private void FontSizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressSliderUpdate || FontSizeTextBox == null) return;
            int val = (int)e.NewValue;
            FontSizeTextBox.Text = val.ToString();
            Config.SetDeferred("Size", val);
            UpdateMainWindowLayout();
        }

        private void FontSizeTextBox_LostFocus(object sender, RoutedEventArgs e)
        {
            if (!int.TryParse(FontSizeTextBox.Text, out int val) || val < FontSizeSlider.Minimum || val > FontSizeSlider.Maximum)
                val = (int)FontSizeSlider.Value;
            FontSizeTextBox.Text = val.ToString();
            if (val != FontSizeSlider.Value)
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
            // Ignore both the XAML default and the saved face.
            // Only player edits should write the font.
            if (!IsInitialized || _suppressSliderUpdate || _syncingLook) return;
            if (FontFamilyComboBox.SelectedItem is ComboBoxItem item && item.Tag is string fontName)
            {
                Config.Set(Services.Rendering.OverlayStyle.FontKey, fontName);
                OverlayLookChanged(syncControls: false);
            }
        }

        private void UpdateMainWindowLayout() => OverlayLookChanged(syncControls: false);

        // Leave an unset frame blank so tabbing through cannot save invented coordinates.
        private void ShowFrameBoxes(bool restore = false)
        {
            var boxes = new[] { RegionX, RegionY, RegionWidth, RegionHeight };
            if (boxes.Any(b => b == null) || (!restore && boxes.Any(b => b.IsKeyboardFocused) && FrameInBoxes() != _shownFrame)) return;
            string region = Config.Get<string>("Region", "");
            string[] numbers = CaptureRegionValidator.TryParse(region, out _, out _, out _, out _) ? region.Split(',') : new[] { "", "", "", "" };
            for (int i = 0; i < boxes.Length; i++) boxes[i].Text = numbers[i].Trim();
            _shownFrame = FrameInBoxes();
        }

        private string _shownFrame = ",,,";

        private string FrameInBoxes() => $"{RegionX.Text.Trim()},{RegionY.Text.Trim()},{RegionWidth.Text.Trim()},{RegionHeight.Text.Trim()}";

        private void RegionField_LostFocus(object sender, RoutedEventArgs e)
        {
            string region = FrameInBoxes();
            // Only typing fixes the frame in place.
            // On focus loss discard unedited coordinates that automatic placement may have moved.
            if (region == _shownFrame)
            {
                ShowFrameBoxes();
                return;
            }
            if (!CaptureRegionValidator.TryParse(region, out int x, out int y, out int w, out int h))
            {
                if (_shownFrame != ",,,") ShowFrameBoxes(restore: true);
                return;
            }
            if (!CaptureRegionBounds.TryFitTypedFrame(x, y, w, h, Screen.AllScreens.Select(s => s.Bounds), out var frame))
            {
                ShowFrameBoxes(restore: true);
                ModernDialog.Warn(this, L("shell_Region_Title", "Dialogue frame"),
                    L("Dialog_FrameOutside_Body", "Keep the dialogue area on screen and check its size. Your previous area is unchanged."));
                return;
            }
            region = $"{frame.X},{frame.Y},{frame.Width},{frame.Height}";
            if (region != Config.Get<string>("Region", ""))
            {
                DialogueAreaStore.Commit(region, DialogueAreaMode.Exact, AreaOrigin.Typed, quiet: false);
                OnCaptureRegionUserChanged?.Invoke();
            }
            ShowFrameBoxes(restore: true); // the numbers that are used, also when a side was off the screen
        }

        private bool _syncingExactFrame;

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

        // Restoring a drawing can change the active area even during translation.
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

        // Only player-defined frames offer exact placement.
        // After widening, the checkbox restores the original drawing.
        private void SyncExactFrameCheck()
        {
            if (RegionExactCheck == null || RegionExactPanel == null) return;
            _syncingExactFrame = true;
            try
            {
                ApplyFrameModeTo(FindName, DialogueAreaStore.Mode, DialogueArea.Parse(DialogueAreaStore.Region) != null,
                    DialogueAreaStore.IsWidened, L);
                if (notifyIcon?.Region2 is { Length: 4 })
                    RegionModeText.Text += " " + L("shell_Region_Second", "Kaption also checks a second saved frame. Select “Show the frame” to see its dashed outline.");
            }
            finally
            {
                _syncingExactFrame = false;
            }
        }

        // Hold _syncingExactFrame while updating the checkbox
        // to avoid treating it as a player edit.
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
            // Below 50 ms GPU OCR drops frames and wastes battery. Above 1000 ms typewriter lag is visible.
            // Use the resolver's limits so saved values are never silently clamped.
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

        // Pacing overrides apply to every game.
        // Compare against the displayed value so tabbing through cannot pin a default.

        private string _seededOcrInterval;
        private string _seededStabilityWindow;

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
                // Remove the override at the profile value
                // so future tuning still reaches this player.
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
        /// <param name="keepReading">The running reader and index can stay together until restart.</param>
        private void PromptRestartForTranslationChange(string tag, bool keepReading = false)
        {
            try
            {
                GI_Subtitles.Views.AppRestartPrompt.PromptAndRestart(
                    owner: this,
                    title: L("Dialog_RestartTranslation_Title", "Restart to apply translation"),
                    body: keepReading
                        ? L("Dialog_RestartTranslation_Body", "Kaption will keep using your current subtitles until you restart.")
                        : L("Dialog_RestartTranslation_Pause", "Restart Kaption to load the new subtitles. If you choose Later, subtitles will stop."),
                    restartButtonText: L("Dialog_RestartGame_Restart", "Restart now"),
                    laterButtonText: L("Dialog_RestartGame_Later", "Later"),
                    severity: GI_Subtitles.Views.DialogSeverity.Question,
                    onDeferred: keepReading ? null : MarkTranslationRestartPending,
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

        // Enabling GPU OCR explicitly retries DirectML, even during quarantine.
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
            // Setup, the tray and the news card share this switch
            // so the registry and controls stay in sync.
            Services.Startup.StartWithWindowsSwitch.Default.Set(on, "More");
        }

        private bool _syncingCrashCheckBox;

        // Displaying the saved answer must never record fresh consent.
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
            // Either choice applies immediately to the current consent text.
            try { GI_Subtitles.Services.Observability.CrashConsent.Default.Answer(enabled, "Help › Privacy"); }
            catch (Exception ex) { Logger.Log.Warn($"CrashReporting refresh failed: {ex.Message}"); }
        }

        private Action _onUpdateBannerInstall;
        private Func<System.Threading.Tasks.Task> _onUpdateBannerWhatsNew;
        private Action _onUpdateBannerRemind;
        private System.Windows.Threading.DispatcherTimer _updateBannerAutoDismissTimer;

        // Keep optional announcements hidden when offline.
        // Network failures need no player action or crash report.
        private async Task LoadAnnouncementsAsync()
        {
            try
            {
                var api = new Services.Network.KaptionApiClient();
                var items = await api.GetAnnouncementsAsync(CancellationToken.None).ConfigureAwait(true);
                if (items == null || items.Count == 0) return;

                // A worker can complete the API call synchronously.
                // Check dispatcher access before touching controls.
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

        // Accept only line breaks from the announcement editor.
        // Render all other tags literally to prevent injected styling.
        private static void AppendInlinesWithLineBreaks(System.Windows.Controls.TextBlock block, string text)
        {
            block.Inlines.Clear();
            if (string.IsNullOrEmpty(text)) return;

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
            // Unknown severities use the informational palette.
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
                default:
                    bg = System.Windows.Media.Color.FromRgb(0x1E, 0x2A, 0x4A);
                    border = System.Windows.Media.Color.FromRgb(0x3B, 0x5B, 0xDB);
                    title = System.Windows.Media.Color.FromRgb(0xDD, 0xE4, 0xFF);
                    break;
            }
            var body = System.Windows.Media.Color.FromRgb(0xA9, 0xB4, 0xD8);

            // PaddleOCRSharp also defines TextBlock.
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
                UsageCounters.Default.AddDaily(UsageItems.UpdateOffered);

                // Keep the update available until the player acts,
                // even if they missed the tray notification.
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

        // log4net changes level immediately.
        // Offer a restart to capture early startup diagnostics too.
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

        // Save locally so players can collect diagnostics
        // even when the network or sign-in fails.
        private async void ReportProblem_Click(object sender, RoutedEventArgs e)
        {
            if (ReportProblemButton == null) return;

            // A double click must not produce two support IDs.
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
                        "Kaption couldn’t prepare the file. To send just the log, go to More › Help › Advanced and choose “Open app log”."),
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

        // Local files may come from bundled data.
        // Distinguish those builds from downloaded packs.
        #region Translations Tab

        private readonly ObservableCollection<Models.TranslationPackInfo> _translationPacks
            = new ObservableCollection<Models.TranslationPackInfo>();

        private CancellationTokenSource _translationsScanCts;
        private bool _translationsInitialized;

        internal bool IsDownloadingPack
        {
            get { lock (_activeDownloads) return _activeDownloads.Count > 0; }
        }

        private readonly HashSet<string> _activeDownloads
            = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // A version change alone can be a relabel with identical content.
        private bool _lastPackSyncChangedContent;
        // Keep failed download status until the next completed inventory refresh.
        private Services.Translation.DictionarySyncStatus? _pendingSyncStatus;
        private Services.Translation.DictionarySyncStatus? _bootstrapPackStatus;
        private long _missingBytes;

        private System.Windows.Data.ListCollectionView _translationsView;

        private void InitializeTranslationsTab()
        {
            if (_translationsInitialized) return;
            _translationsInitialized = true;

            _translationsView = new System.Windows.Data.ListCollectionView(_translationPacks);
            _translationsView.GroupDescriptions.Add(new System.Windows.Data.PropertyGroupDescription(nameof(Models.TranslationPackInfo.GameDisplayName)));
            _translationsView.Filter = TranslationsFilterByCurrentGame;
            TranslationsList.ItemsSource = _translationsView;

            _ = RefreshTranslationsAsync();
        }

        // Filter cached rows immediately on a game switch, before fetching the new inventory.
        private bool TranslationsFilterByCurrentGame(object item)
        {
            if (!(item is Models.TranslationPackInfo pack)) return false;
            if (string.IsNullOrEmpty(Game)) return true;
            return string.Equals(pack.Game, Game, StringComparison.OrdinalIgnoreCase);
        }

        // Cancel the previous scan so rapid refreshes cannot stack.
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
                    // Preserve unknown language codes so the source never appears blank.
                    string inputCode = Config.Get("Input", "EN") ?? "EN";
                    string inputDisplay = InputLanguages.FirstOrDefault(kv =>
                        string.Equals(kv.Value, inputCode, StringComparison.OrdinalIgnoreCase)).Key ?? inputCode;

                    _translationPacks.Clear();
                    foreach (var pack in scan.Packs)
                    {
                        pack.DirectionLabel = $"{inputDisplay} → {pack.LanguageDisplayName}";
                        _translationPacks.Add(pack);
                    }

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

                    // Keep server errors in English for logs.
                    // A recent download failure takes priority on screen.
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

                    // Use the scan count so the empty state changes
                    // in the same frame as the list.
                    SetTranslationsLoading(false);
                    if (TranslationsEmptyState != null)
                    {
                        TranslationsEmptyState.Visibility = _translationPacks.Count == 0
                            ? Visibility.Visible
                            : Visibility.Collapsed;
                    }

                    // Reconcile the active target only after all rows are available.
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

        private void SetTranslationsSummary(string text)
        {
            Logger.Log.Info($"[Translations] {text}");
        }

        private void SetTranslationsControlsEnabled(bool enabled)
        {
            if (TranslationsList != null) TranslationsList.IsEnabled = enabled;
        }

        private void TranslationsRefresh_Click(object sender, RoutedEventArgs e)
        {
            DictionaryInventoryService.ForgetCatalog();
            _ = RefreshTranslationsAsync();
        }

        private void NextLanguageVote_Click(object sender, RoutedEventArgs e)
        {
            OpenUrlInBrowser("https://kaption.one/#next-language");
        }

        private void CommunityDiscord_Click(object sender, RoutedEventArgs e)
        {
            OpenUrlInBrowser("https://kaption.one/discord");
        }

        private void CommunityX_Click(object sender, RoutedEventArgs e)
        {
            OpenUrlInBrowser("https://x.com/KaptionOne");
        }

        private void CommunityWebsite_Click(object sender, RoutedEventArgs e)
        {
            OpenUrlInBrowser("https://kaption.one/");
        }

        // A missing default browser must not close Settings.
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

        // Updates use the same sync path so replacement stays atomic.
        private void TranslationsSyncPack_Click(object sender, RoutedEventArgs e)
        {
            TranslationsDownloadPack_Click(sender, e);
        }

        private void ApplyPillSelection(IEnumerable<System.Windows.Controls.Button> group, string selectedTag)
        {
            foreach (var btn in group)
            {
                bool isSelected = string.Equals(btn.Tag?.ToString(), selectedTag, StringComparison.OrdinalIgnoreCase);
                btn.Style = isSelected
                    ? (System.Windows.Style)FindResource("ModernButton")
                    : (System.Windows.Style)FindResource("SecondaryButton");
            }
        }

        // Local imports have no active pack identity.
        private (string Game, string Input, string Language) _appliedPack;

        // Loads can start or finish on a worker thread.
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
                bool loaded = !InputChangePending && IsMatcherReady && string.Equals(_appliedPack.Game, pack.Game, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(_appliedPack.Language, pack.Language, StringComparison.OrdinalIgnoreCase);
                pack.Use = loaded ? Models.PackUse.InUse
                    : !_runningLoads.IsEmpty ? Models.PackUse.Loading
                    : SelectionPending ? Models.PackUse.AfterRestart
                    : Models.PackUse.SelectedOnly;
            }
        }

        internal void SyncTranslationPickerState()
        {
            try
            {
                string currentGame = Config.Get("Game", "Genshin") ?? "Genshin";
                string currentInput = Config.Get("Input", "EN") ?? "EN";
                string currentOutput = Config.Get("Output", "PL") ?? "PL";
                bool local = LocalSubtitlePair.Selected(currentGame, currentInput) != null;
                RefreshLocalFiles();

                GameTiles.Choose(_gameTiles, GameRegionProfile.Get(currentGame).GameId); // a saved "Zenless" is the ZZZ tile

                if (InputPillEN != null && InputPillJP != null && InputPillCHS != null)
                    ApplyPillSelection(new[] { InputPillEN, InputPillJP, InputPillCHS }, currentInput);

                foreach (var pack in _translationPacks)
                {
                    pack.IsActiveTarget = !local &&
                        pack.Game.Equals(currentGame, StringComparison.OrdinalIgnoreCase) &&
                        pack.Language.Equals(currentOutput, StringComparison.OrdinalIgnoreCase);
                }
                ShowPackUse();

                // Refresh the dashboard here so changes to any of the three selectors reach it.
                UpdateDashboardActiveTranslation();
                RebindMyFixes();
                ShowPackUpdate(null);
                _ = RefreshPacksCardAsync();
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"SyncTranslationPickerState failed: {ex.Message}");
            }
        }

        private async void PickGame(string tag)
        {
            string current = GameRegionProfile.Get(Config.Get("Game", "Genshin")).GameId;
            if (string.Equals(tag, current, StringComparison.OrdinalIgnoreCase)) return;

            _pendingPackChoice = null;
            ShowPackUpdate(null); // it was the last game's
            if (!MatchesLoadedGame(tag)) OnStopReadingForChange?.Invoke();
            Config.Set("Game", tag);
            Game = tag;
            SeedOcrPacingBoxes();
            RebindMyFixes();        // Deferring restart keeps this page open for the new game.
            RefreshStartCharacters();
            RefreshCodesCard();
            RefreshStaminaCard();
            RefreshTodayBlock();
            RefreshAssistCard();
            Logger.Log.Info($"Translations: game switched to {tag}.");

            // Restarting repeats the upstream check, so ask before scheduling it.
            PromptRestartForGameChange(current, tag);

            // Only mirrored languages automatically fetch an output TextMap.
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
                    Logger.Log.Warn($"Picked game's upstream check failed: {ex.Message}");
                }
            });

            await RefreshTranslationsAsync();
        }

        // The next matcher build needs the new input's TextMap
        // even if inventory is already current.
        private async void TranslationsInputPill_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is System.Windows.Controls.Button btn)) return;
            string tag = btn.Tag?.ToString();
            if (string.IsNullOrEmpty(tag)) return;

            string current = Config.Get("Input", "EN");
            if (string.Equals(tag, current, StringComparison.OrdinalIgnoreCase)) return;

            _ = SelectReadingLanguage(tag);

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
                            outputLang: null,
                            ct: cts.Token).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    Logger.Log.Warn($"Input-pill upstream check failed: {ex.Message}");
                }
            });

            await RefreshTranslationsAsync();
        }

        private async void TranslationsPackRow_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (!(sender is FrameworkElement fe) || !(fe.DataContext is Models.TranslationPackInfo pack)) return;
            if (pack == null || string.IsNullOrWhiteSpace(pack.Game) || string.IsNullOrWhiteSpace(pack.Language)) return;

            // Ignore clicks inside row buttons.
            // A Run is not a Visual, so follow logical parents until the visual tree is safe.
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

        /// <summary>Enter on a row is its click. On one of its buttons it stays the button's.</summary>
        private async void TranslationsList_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key != System.Windows.Input.Key.Enter || e.IsRepeat || e.OriginalSource is not System.Windows.Controls.ListViewItem { DataContext: Models.TranslationPackInfo pack }) return;
            if (string.IsNullOrWhiteSpace(pack.Game) || string.IsNullOrWhiteSpace(pack.Language)) return;
            e.Handled = true;
            await SelectPackAsync(pack, DownloadPackCoreAsync);
        }

        // Track the requested pair on the UI thread.
        // Refresh replaces rows and repeat clicks share the download.
        private string _pendingPackChoice;

        internal async Task SelectPackAsync(Models.TranslationPackInfo pack, Func<Models.TranslationPackInfo, Task<bool>> download)
        {
            _pendingPackChoice = null;
            // Commit only after download succeeds
            // so the dashboard cannot claim a missing pack is active.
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
                if (!MatchesLoadedGame(pack.Game)) OnStopReadingForChange?.Invoke();
                Config.Set("Game", pack.Game);
                Game = pack.Game;
                SeedOcrPacingBoxes();
                Logger.Log.Info($"Translations: game switched to {pack.Game} via row click.");
            }

            if (outputChanged)
            {
                Config.Set("Output", pack.Language);
                OutputLanguage = pack.Language;
                Logger.Log.Info($"Translations: output switched to {pack.Language} via row click.");
            }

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

            SyncTranslationPickerState();
        }

        private async Task<bool> DownloadPackCoreAsync(Models.TranslationPackInfo pack)
        {
            var license = App.LicenseService;
            if (license?.CurrentActivation == null)
            {
                ShowSignInRequired();
                return false;
            }

            // Row and button clicks can supply different casing.
            // Normalize before locking to share one download.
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
                // Use the 30-second stall watchdog.
                // A five-minute total limit cuts off slow connections (KAPTION-DESKTOP-6).
                {
                    // Normalize game and language for the server lookup
                    // regardless of which control supplied them.
                    string wireGame = (pack.Game ?? "").ToLowerInvariant();
                    string wireLang = (pack.Language ?? "").ToLowerInvariant();
                    var result = await Task.Run(() => sync.SyncAsync(wireGame, wireLang, CancellationToken.None));
                    success = result.Ok &&
                        GameDataPaths.HasAnyTextMap(pack.Game, pack.Language);
                    // A relabelled pack (same content,
                    // new version) needs no restart: the loaded matcher is already it.
                    _lastPackSyncChangedContent = result.Downloaded > 0;
                    // Success without a map still means no subtitles.
                    // Only the selected pack can clear its startup failure.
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

        // Download the row's game and language even if another pair is active.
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

            string originalContent = btn.Content as string ?? "Download";
            btn.IsEnabled = false;
            btn.Content = L("Translations_Row_Downloading", "Downloading\u2026");

            SetTranslationsSummary($"Downloading {pack.LanguageDisplayName} for {pack.GameDisplayName}\u2026");

            try
            {
                bool installed = await DownloadPackCoreAsync(pack);
                if (installed && _lastPackSyncChangedContent &&
                    string.Equals(pack.Game, Config.Get("Game", "Genshin"), StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(pack.Language, Config.Get("Output", "PL"), StringComparison.OrdinalIgnoreCase))
                {
                    _ = ReloadTranslationAsync(TranslationReloadScope.Pack, $"{pack.Language} pack downloaded");
                }
            }
            finally
            {
                // Refresh may already have detached this button.
                btn.Content = originalContent;
                btn.IsEnabled = true;
            }
        }

        private void TranslationsOpenFolder_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is System.Windows.Controls.Button btn) || !(btn.Tag is string localPath))
                return;
            if (string.IsNullOrEmpty(localPath)) return;

            try
            {
                string dir = System.IO.Path.GetDirectoryName(localPath);
                if (string.IsNullOrEmpty(dir) || !System.IO.Directory.Exists(dir)) return;
                System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{localPath}\"");
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Translations: open folder failed: {ex.Message}");
            }
        }

        #endregion

        // Closing Settings leaves translation running in the tray. Only Exit closes the app.
        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            Config.FlushPending();
            if (!REAL_CLOSE)
            {
                e.Cancel = true;
                Hide();
                notifyIcon?.ShowCloseToTrayToastOnce();
                return;
            }
            base.OnClosing(e);
        }

        public void RealClose()
        {
            REAL_CLOSE = true;
            _subtitleWatchStop.Cancel();
            Close();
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
