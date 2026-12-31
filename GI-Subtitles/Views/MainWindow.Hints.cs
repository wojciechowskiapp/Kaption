using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Core.Input;
using GI_Subtitles.Core.Monitors;
using GI_Subtitles.Services.Assist;
using GI_Subtitles.Services.Capture;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Diagnostics;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Hints;
using GI_Subtitles.Services.Notices;
using GI_Subtitles.Services.Rendering;
using GI_Subtitles.Views.Shell;
using GI_Subtitles.Services.Usage;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    // Hints use local app state only.
    // Never read the screen, control translation or take focus from the game.
    public partial class MainWindow
    {
        private const int HintRestAfterMs = 6000;
        private const int HintNeverMs = 5000;
        /// <summary>DIPs between the card and its strip.</summary>
        private const double HintStripGapDip = 6;
        private static readonly TimeSpan HintIdleTick = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan HintUpTick = TimeSpan.FromMilliseconds(HintInteractivity.TickMs);

        [StructLayout(LayoutKind.Sequential)]
        private struct CURSORINFO
        {
            public int cbSize, flags;
            public IntPtr hCursor;
            public System.Drawing.Point ptScreenPos;
        }

        [DllImport("user32.dll")]
        private static extern bool GetCursorInfo(ref CURSORINFO info);
        private const int CURSOR_SHOWING = 0x00000001;

        private DispatcherTimer _hintTimer;
        private HintCardWindow _hintCard;
        private HintStripWindow _hintStrip;
        private HintTally _hintTally = new();

        // Settings and shortcuts as last read: the tick never goes
        // to Config or to the shortcuts file.
        private bool _hintsBlocked, _hintsEnabled, _hintsPinned;
        private HintPlace _hintsPlace;
        private string _hintsGame, _hintsWireId;
        private HintBindings? _hintBindings;

        private HintState _hintState;
        private HintRun _hintRun;
        private readonly List<int> _hintKeysBeforeState = new();

        private HintShowing _hintShowing;
        private HintEntry _hintEntry;
        private HintCardViewModel _hintModel;
        private System.Windows.Size _hintFullDip, _hintCompactDip;
        private HintPlaced _hintPlaced;
        private double _hintSecondsLeft, _hintSecondsTotal;
        private long _hintLastStepMs, _hintFullSinceMs, _hintShownAtMs, _hintNeverUntilMs;
        private HintPointerState _hintPointer;
        // A tip removed before the player has time to read it is eligible again.
        private bool _hintUncounted;
        private HintEntry _hintLeaving;
        // Cache both measured sizes so repeated placement failures need no layout work.
        private (HintShowing What, HintEntry Entry)? _hintNoPlaceFor;
        private (System.Windows.Size Full, System.Windows.Size Compact)? _hintNoPlaceSizes;

        private Rectangle _hintClient, _hintDialogue, _hintReserve;
        private List<Rectangle> _hintGameAreas;
        private double _hintScale = 1;
        private bool _hintInGame;

        private bool _hintWasTranslating, _hintLineWasUp;
        private long? _hintLineGoneAtMs, _hintHiddenEchoAtMs;
        private (HintEntry Tip, long AtMs)? _hintLastTip;

        // Only the hide shortcut needs a reminder.
        // Players who hid subtitles in Settings already know.
        private long? _hintHiddenByKeyAtMs, _hintMatchedAtMs;
        private int _hintMatchedReads, _hintLinesShown;

        private void InitHints()
        {
            _hintsBlocked = !HintSettings.AllowedInThisMode;
            if (_hintsBlocked) return; // the end-to-end mode: no window, no timer, nothing written
            LoadHintSettings();
            HintSettings.Changed += OnHintSettingsChanged;
            _hintTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = HintIdleTick };
            _hintTimer.Tick += (_, _) => StepHints(HintRequest.None);
            if (data != null)
            {
                data.OnShowHintSheet = () => RequestHint(HintRequest.Sheet);
                data.OnHotkeysRegistered = () =>
                {
                    _hintBindings = null;
                    _hintNoPlaceSizes = null; // the sheet's rows, and so its size, follow the shortcuts
                };
                data.AskHintCard = AnswerSessionCheck;
            }
            DiagnosticBundle.RegisterStateProvider("Hints", DescribeHints);
            Closed += (_, _) =>
            {
                HintSettings.Changed -= OnHintSettingsChanged;
                _hintTimer?.Stop();
                try { _hintStrip?.Close(); } catch (InvalidOperationException) { /* closing with the app */ }
                try { _hintCard?.Close(); } catch (InvalidOperationException) { /* closing with the app */ }
            };
        }

        private void OnHintSettingsChanged()
        {
            if (!Dispatcher.CheckAccess())
            {
                if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(OnHintSettingsChanged));
                return;
            }
            LoadHintSettings();
        }

        private void LoadHintSettings()
        {
            _hintsEnabled = HintSettings.Enabled;
            _hintsPinned = HintSettings.Pinned;
            _hintsGame = Config.Get<string>("Game", Game ?? "Genshin");
            _hintsWireId = GameRegistry.Current.Find(_hintsGame)?.Id;
            _hintsPlace = HintSettings.Place(_hintsWireId);
            _hintNoPlaceSizes = null;
        }

        private HintBindings HintBindingsNow => _hintBindings ??= HintBindings.From(HotkeySettingsManager.DescribeBinding);

        // Diagnostics must exclude the text players read.
        private string DescribeHints() =>
            $"{(_hintsEnabled ? "on" : "off")}, pinned {(_hintsPinned ? "yes" : "no")}, place {HintPlacement.NameOf(_hintsPlace)} ({_hintsWireId ?? "no game"}), "
            + $"card {(_hintCard == null ? "not shown yet" : "Windows: " + _hintCard.HideAnswer)}, state {_hintState?.ToJson().ToJsonString() ?? "not loaded"}";

        private void OnHintRunStarted()
        {
            // After a card failure, clear the previous run's answers so the tray can take over.
            if (_hintsBlocked) _hintRun = null;
            GuardHints(StartHintRun);
        }

        private void StartHintRun()
        {
            var now = DateTimeOffset.Now;
            if (_hintState == null)
            {
                // The first start is the moment that tells a new install (setup done,
                // no line ever) from an old one.
                HintState loaded = HintSettings.LoadState(Config.Get(SettingsWindow.FirstLinePendingKey, false), now);
                HintState state = loaded;
                foreach (int key in _hintKeysBeforeState) state = state.WithKeyUsed(key);
                _hintKeysBeforeState.Clear();
                if (!ReferenceEquals(state, loaded)) HintSettings.SaveState(state);
                _hintState = state;
            }
            _hintRun = HintRun.Start(now);
            _hintLineWasUp = false;
            _hintLineGoneAtMs = null;
            _hintNoPlaceFor = null;
            _hintMatchedReads = 0;
            _hintMatchedAtMs = null;
            _hintLinesShown = 0;
            LoadHintSettings(); // the game may have changed since the last run
            _hintTimer.Start();
        }

        // Never teach a shortcut the player already uses.
        private void NoteHintKey(int keyId) => GuardHints(() => NoteHintKeyCore(keyId));

        private void NoteHintKeyCore(int keyId)
        {
            if (_hintLastTip is { } tip && tip.Tip.KeyId == keyId && Environment.TickCount64 - tip.AtMs <= HintTally.TipKeyWithinMs)
            {
                _hintTally.TipKeyUsed();
                _hintLastTip = null;
            }
            if (_hintState == null)
            {
                if (!_hintKeysBeforeState.Contains(keyId)) _hintKeysBeforeState.Add(keyId);
                return;
            }
            HintState state = _hintState.WithKeyUsed(keyId);
            if (ReferenceEquals(state, _hintState)) return;
            _hintState = state;
            HintSettings.SaveState(state);
        }

        // Count only new visible lines, excluding restorations.
        private void NoteHintLineShown()
        {
            if (ShowText) _hintLinesShown++;
        }

        private void OnHintSubtitlesToggledInWindow() => _hintHiddenByKeyAtMs = null;

        private void OnHintSubtitlesToggledByKey(bool shown)
        {
            _hintHiddenByKeyAtMs = shown ? null : Environment.TickCount64;
            if (shown && _hintHiddenEchoAtMs is long at && Environment.TickCount64 - at <= HintTally.UndoneWithinMs) _hintTally.Undone();
            if (shown) _hintHiddenEchoAtMs = null;
            RequestHint(shown ? HintRequest.SubtitlesBack : HintRequest.SubtitlesHidden);
        }

        // A key press gets one immediate response. Never queue it for a later tick.
        private void RequestHint(HintRequest request) => GuardHints(() =>
        {
            LoadHintSettings();
            StepHintsCore(request);
        });

        // Start tracks waiting time outside Kaption. Once the tray takes a check, the card stays silent for this run.
        // A failed card still accounts for messages the player already read.
        private HintCheckAnswer AnswerSessionCheck(SessionCheckKind kind, double waitedSeconds)
        {
            if (_hintTimer == null) return HintCheckAnswer.Cannot;
            try
            {
                bool noPlace = _hintNoPlaceFor is (HintShowing.Tip, HintEntry missed) && ReferenceEquals(missed, HintPlanner.TipFor(kind));
                var signals = new HintSignals
                {
                    Blocked = _hintsBlocked, Enabled = _hintsEnabled, Translating = OCRTimer.IsEnabled, Showing = _hintShowing, ShowingEntry = _hintEntry,
                    // Taken down a moment ago and still fading: on screen,
                    // so the balloon waits for that too.
                    LeavingEntry = _hintCard?.IsUp == true ? _hintLeaving : null,
                    AreaHold = _areaHold,
                };
                HintCheckAnswer answer = HintPlanner.CheckAnswer(kind, signals, _hintRun, noPlace, waitedSeconds);
                if (answer == HintCheckAnswer.Cannot) _hintRun = HintPlanner.CheckLeftToTray(_hintRun, kind);
                return answer;
            }
            catch (Exception ex)
            {
                if (!_hintsBlocked) HintsFailed(ex);
                return HintCheckAnswer.Cannot;
            }
        }

        // Guard all entry points and buttons so a hint failure cannot interrupt play.
        private void GuardHints(Action step)
        {
            if (_hintsBlocked || _hintTimer == null) return;
            try
            {
                step();
            }
            catch (Exception ex)
            {
                HintsFailed(ex);
            }
        }

        // Report once and disable hints until restart to avoid failing every tick.
        private void HintsFailed(Exception ex)
        {
            Logger.Log.Error("The hint card failed and is off until the next start.", ex);
            _hintsBlocked = true;
            _hintTimer?.Stop();
            try
            {
                TakeHintDown(fade: false);
                CloseHintStrip();
            }
            catch (Exception again)
            {
                Logger.Log.Warn($"Hint card: could not be taken down: {again.Message}");
            }
        }

        private void StepHints(HintRequest request)
        {
            try
            {
                StepHintsCore(request);
            }
            catch (Exception ex)
            {
                HintsFailed(ex);
            }
        }

        private void StepHintsCore(HintRequest request)
        {
            long nowMs = Environment.TickCount64;
            var now = DateTimeOffset.Now;
            bool translating = OCRTimer.IsEnabled;
            bool stoppedNow = _hintWasTranslating && !translating;
            _hintWasTranslating = translating;

            // Hidden dialogue still counts as speech. The ready placeholder does not.
            bool lineUp = translating && (!string.IsNullOrEmpty(lastContent) || !string.IsNullOrEmpty(lastHeader));
            if (_hintLineWasUp && !lineUp) _hintLineGoneAtMs = nowMs;
            _hintLineWasUp = lineUp;

            // A falling count means the area changed and reset the session.
            int matched = _sessionEvidence.MatchedReads;
            if (translating && matched > _hintMatchedReads) _hintMatchedAtMs = nowMs;
            _hintMatchedReads = matched;

            bool up = _hintShowing != HintShowing.None;
            bool held = false;
            if (up)
            {
                held = StepHintPointer(nowMs);
                if (_hintSecondsTotal > 0)
                {
                    if (!held) _hintSecondsLeft -= (nowMs - _hintLastStepMs) / 1000.0;
                    _hintCard.SetClock(_hintSecondsLeft / _hintSecondsTotal);
                    if (_hintSecondsLeft <= 0 && request == HintRequest.None)
                    {
                        TakeHintDown(fade: true);
                        up = false;
                    }
                }
            }
            else if (_hintStrip?.IsVisible == true && nowMs >= _hintNeverUntilMs)
            {
                CloseHintStrip();
            }
            _hintLastStepMs = nowMs;

            bool gameInFront = GetForegroundTarget() == ForegroundTarget.Game;
            var signals = new HintSignals
            {
                Enabled = _hintsEnabled,
                Pinned = _hintsPinned,
                Translating = translating,
                GameInFront = gameInFront,
                OwnWindowUp = HintOwnWindowUp(),
                Showing = _hintShowing,
                ShowingEntry = _hintEntry,
                Request = request,
                LineUp = lineUp,
                SecondsSinceLine = _hintLineGoneAtMs is long gone ? (nowMs - gone) / 1000.0 : null,
                HiddenByKeySeconds = !ShowText && _hintHiddenByKeyAtMs is long hidden ? (nowMs - hidden) / 1000.0 : null,
                SecondsSinceLineMatched = _hintMatchedAtMs is long matchedAt ? (nowMs - matchedAt) / 1000.0 : null,
                LinesShown = _hintLinesShown,
                Check = data?.SessionCheckNow ?? SessionCheckKind.None,
                AreaHold = _areaHold,
                TeachingOn = true,
                Bindings = HintBindingsNow,
            };
            HintState state = _hintState ?? HintState.Create(NoticeGate.DayOf(now), newInstall: false);
            HintDecision decision = HintPlanner.Next(signals, state, _hintRun, now);
            switch (decision.Action)
            {
                case HintAction.Show:
                    ShowHint(decision, gameInFront, now, nowMs);
                    break;
                case HintAction.Hide:
                    TakeHintDown(fade: true);
                    break;
                default:
                    if (up) KeepHintInPlace(gameInFront, held, nowMs);
                    break;
            }
            // Count only cards retained by this tick.
            // Replacements have had no reading time yet.
            if (_hintUncounted && HintPlanner.CountsNow(decision, (nowMs - _hintShownAtMs) / 1000.0)) CountHint(now);

            if (stoppedNow)
            {
                // Include the stop shortcut's reply in this run.
                if (!_hintTally.IsEmpty) Logger.Log.Info(_hintTally.Describe(_hintsPinned) + ".");
                _hintTally = new HintTally();
            }

            bool busy = _hintShowing != HintShowing.None || _hintStrip?.IsVisible == true;
            if (!busy && !translating) _hintTimer.Stop();
            else
            {
                TimeSpan tick = busy ? HintUpTick : HintIdleTick;
                if (_hintTimer.Interval != tick) _hintTimer.Interval = tick;
                if (!_hintTimer.IsEnabled) _hintTimer.Start();
            }
        }

        // Check specific windows. A blanket check would hide hints behind the overlay
        // or the frame that requested them.
        private bool HintOwnWindowUp() =>
            ChooseRegion || _quickTranslateBusy || _quickTranslatePopup?.IsVisible == true
            || _suggestFixWindow?.IsVisible == true || _overlapAlertOverlay?.IsShown == true
            || ComponentDispatcher.IsThreadModal;

        private void ShowHint(HintDecision decision, bool gameInFront, DateTimeOffset now, long nowMs)
        {
            bool wasUp = _hintShowing != HintShowing.None;
            bool sheet = decision.Entry == null;
            bool whereItWas = wasUp || ReferenceEquals(decision.Entry, HintCatalog.EchoHintsOff);
            HintPlace first = whereItWas ? _hintPlaced.Place : _hintsPlace;
            (HintShowing, HintEntry) card = (decision.What, decision.Entry);
            if (_hintNoPlaceFor == card && _hintNoPlaceSizes is { } kept)
            {
                HintScene asItWas = BuildHintScene(gameInFront, fresh: false);
                if (!HintPlacement.TryPlace(asItWas, first, HintPixels(kept.Full, asItWas.Scale), HintPixels(kept.Compact, asItWas.Scale), out _)) return;
            }

            HintBindings bindings = HintBindingsNow;
            HintCardViewModel model = sheet
                ? HintCardViewModel.Sheet(bindings, LocalizedString, clock: decision.What != HintShowing.PinnedSheet)
                : HintCardViewModel.Line(decision.Entry, bindings, LocalizedString);

            _hintCard ??= new HintCardWindow();
            var accent = GameAccents.For(_hintsGame);
            _hintCard.SetContent(model, accent);
            HintScene scene = BuildHintScene(gameInFront, fresh: true);
            System.Windows.Size fullDip = _hintCard.MeasureContent(model, compact: false);
            System.Windows.Size compactDip = sheet ? _hintCard.MeasureContent(model, compact: true) : default;
            Size full = HintPixels(fullDip, scene.Scale), compact = HintPixels(compactDip, scene.Scale);
            if (!HintPlacement.TryPlace(scene, first, full, compact, out HintPlaced placed))
            {
                _hintNoPlaceSizes = (fullDip, compactDip);
                // Count a placement failure once per card despite the one-second retries.
                if (_hintNoPlaceFor != card)
                {
                    _hintNoPlaceFor = card;
                    _hintTally.NoPlace();
                    Logger.Log.Info($"Hint card: no free place for {decision.What}{(decision.Entry == null ? "" : " " + decision.Entry.Id)}.");
                }
                if (wasUp) _hintCard.SetContent(_hintModel, accent, _hintPlaced.Compact);
                return;
            }

            CloseHintStrip();
            _hintCard.SetContent(model, accent, placed.Compact);
            _hintCard.Present(placed.Bounds.Location, fade: !wasUp);
            // Start reading time after layout and placement,
            // which can include creating the window.
            long shownMs = Environment.TickCount64;

            // What was up and not yet counted is replaced uncounted, and comes again.
            _hintRun = HintPlanner.Shown(decision, _hintRun, now);
            _hintLeaving = null;

            _hintShowing = decision.What;
            _hintEntry = decision.Entry;
            _hintModel = model;
            _hintFullDip = fullDip;
            _hintCompactDip = compactDip;
            _hintPlaced = placed;
            _hintSecondsTotal = decision.What == HintShowing.Tip ? HintCatalog.TipSeconds(model.Message.Length) : decision.Seconds;
            _hintSecondsLeft = _hintSecondsTotal;
            _hintFullSinceMs = _hintShownAtMs = _hintLastStepMs = shownMs;
            _hintUncounted = decision.What is HintShowing.WelcomeSheet or HintShowing.Tip;
            _hintPointer = default;
            _hintNoPlaceFor = null;
            _hintNoPlaceSizes = null;
            _hintTally.Shown(decision.What, decision.Entry, placed.Place);
            if (decision.What == HintShowing.AskedSheet) Count(UsageItems.FrameSheet); // Only an explicit request counts as use.
            if (ReferenceEquals(decision.Entry, HintCatalog.EchoSubtitlesHidden)) _hintHiddenEchoAtMs = nowMs;
            if (decision.What == HintShowing.Tip) _hintLastTip = (decision.Entry, nowMs);
        }

        private void KeepHintInPlace(bool gameInFront, bool held, long nowMs)
        {
            HintScene scene = BuildHintScene(gameInFront, fresh: false);
            if (!HintPlacement.TryKeep(scene, _hintPlaced, HintPixels(_hintFullDip, scene.Scale), HintPixels(_hintCompactDip, scene.Scale), out HintPlaced placed))
            {
                _hintNoPlaceFor = (_hintShowing, _hintEntry);
                _hintNoPlaceSizes = (_hintFullDip, _hintCompactDip);
                _hintTally.NoPlace();
                TakeHintDown(fade: true);
                return;
            }
            if (placed != _hintPlaced)
            {
                if (placed.Compact != _hintPlaced.Compact) _hintCard.SetContent(_hintModel, GameAccents.For(_hintsGame), placed.Compact);
                _hintPlaced = placed;
                _hintPointer = default;
                CloseHintStrip();
                _hintCard.MoveTo(placed.Bounds.Location);
            }

            if (held) _hintFullSinceMs = nowMs;
            _hintCard.SetResting(_hintShowing == HintShowing.PinnedSheet && !held && nowMs - _hintFullSinceMs >= HintRestAfterMs);
        }

        // Count a tip after enough reading time or an explicit dismissal.
        // A line that interrupts it leaves it eligible.
        private void CountHint(DateTimeOffset now, bool closed = false)
        {
            _hintUncounted = false;
            if (_hintState == null) return;
            (HintState after, HintRun run) = closed
                ? HintPlanner.Closed(_hintShowing, _hintEntry, _hintState, _hintRun, now)
                : HintPlanner.Stayed(_hintShowing, _hintEntry, _hintState, _hintRun, now);
            _hintRun = run;
            if (ReferenceEquals(after, _hintState)) return;
            _hintState = after;
            HintSettings.SaveState(after);
        }

        private void TakeHintDown(bool fade)
        {
            // Keep tracking a fade until the card disappears,
            // even across repeated hide requests.
            if (_hintShowing != HintShowing.None) _hintLeaving = fade && _hintShowing == HintShowing.Tip ? _hintEntry : null;
            _hintCard?.Dismiss(fade);
            _hintUncounted = false;
            _hintShowing = HintShowing.None;
            _hintEntry = null;
            _hintModel = null;
            _hintPointer = default;
            if (Environment.TickCount64 >= _hintNeverUntilMs) CloseHintStrip();
        }

        private static Size HintPixels(System.Windows.Size dips, double scale) =>
            new((int)Math.Ceiling(dips.Width * scale), (int)Math.Ceiling(dips.Height * scale));

        // Outside the game prefer the dialogue monitor, then game, app and primary monitors.
        // Reuse cached settings while the window and dialogue area stay put.
        private HintScene BuildHintScene(bool gameInFront, bool fresh)
        {
            Rectangle client = Rectangle.Empty, dialogue = Rectangle.Empty;
            bool inGame = gameInFront && GameWindowDetector.TryGetClientArea(GetForegroundWindow(), out client);
            if (inGame)
            {
                if (CaptureRegionValidator.TryParse(notify?.Region, out int x, out int y, out int w, out int h))
                {
                    var area = new Rectangle(x, y, w, h);
                    if (area.IntersectsWith(client)) dialogue = area;
                }
            }
            // Cache the monitor while visible
            // because looking up the game window enumerates processes.
            else client = fresh || _hintInGame || _hintClient.IsEmpty ? ScreenOfTheTranslation() : _hintClient;

            if (fresh || inGame != _hintInGame || client != _hintClient || dialogue != _hintDialogue || _hintGameAreas == null)
            {
                _hintInGame = inGame;
                _hintClient = client;
                _hintDialogue = dialogue;
                _hintScale = GetScaleForScreen(Screen.FromRectangle(client));
                _hintGameAreas = inGame
                    ? HintPlacement.GameAreas(GameRegistry.Current.Find(_hintsGame)?.Desktop, client, AssistSettings.IsOn(AssistSettings.StaminaReader))
                    : new List<Rectangle>(0);
                _hintReserve = inGame && !dialogue.IsEmpty && OCRTimer.IsEnabled ? SubtitlePanelReserve(client) : Rectangle.Empty;
            }

            var keepClear = new List<Rectangle>(_hintGameAreas.Count + 4);
            keepClear.AddRange(_hintGameAreas);
            if (inGame)
            {
                keepClear.AddRange(SubtitleAndPopupAreas());
                if (!_hintReserve.IsEmpty) keepClear.Add(_hintReserve);
            }
            else
            {
                // Keep dialogue and subtitles clear even when the game loses focus.
                if (CaptureRegionValidator.TryParse(notify?.Region, out int x, out int y, out int w, out int h))
                {
                    var area = new Rectangle(x, y, w, h);
                    if (area.IntersectsWith(client)) keepClear.Add(area);
                }
                keepClear.AddRange(SubtitleAndPopupAreas());
            }
            return new HintScene(client, dialogue, keepClear, _hintScale);
        }

        private Rectangle ScreenOfTheTranslation()
        {
            var screens = new List<(Rectangle Bounds, Rectangle WorkArea, bool Primary)>();
            foreach (Screen s in Screen.AllScreens) screens.Add((s.Bounds, s.WorkingArea, s.Primary));
            Rectangle area = CaptureRegionValidator.TryParse(notify?.Region, out int x, out int y, out int w, out int h) ? new Rectangle(x, y, w, h) : Rectangle.Empty;
            Rectangle game = Rectangle.Empty;
            // A saved area left on a monitor that is gone says
            // nothing: the game's window decides then.
            bool areaOnScreen = screens.Exists(s => s.Bounds.IntersectsWith(area));
            if (!areaOnScreen && _lastGameRunning)
            {
                try
                {
                    if (GameWindowDetector.FindGameWindow(GameRegionProfile.Get(_hintsGame ?? Game)) is { } found)
                        game = new Rectangle(found.GameX, found.GameY, found.GameW, found.GameH);
                }
                catch (Exception ex) { Logger.Log.Warn($"Hint card: the game's window could not be found: {ex.Message}"); }
            }
            Rectangle kaption = data?.IsVisible == true ? Screen.FromHandle(new WindowInteropHelper(data).Handle).Bounds : Rectangle.Empty;
            return HintPlacement.ScreenOutsideGame(screens, area, game, kaption);
        }

        // Reserve the largest possible panel so a long line cannot displace a pinned sheet.
        private Rectangle SubtitlePanelReserve(Rectangle client)
        {
            try
            {
                if (!IsVisible || SubtitleBackground == null || System.Windows.PresentationSource.FromVisual(this) == null) return Rectangle.Empty;
                Rectangle window = ScreenBox(this, new System.Windows.Rect(0, 0, ActualWidth, ActualHeight));
                double scale = System.Windows.Media.VisualTreeHelper.GetDpi(this).DpiScaleX;
                System.Windows.Thickness pad = SubtitleBackground.Padding;
                double maxText = SubtitleText.MaxTextWidth > 0 && !double.IsInfinity(SubtitleText.MaxTextWidth)
                    ? SubtitleText.MaxTextWidth
                    : Config.Get<int>("MaxOverlayWidth", SubtitleOverlayDefaults.MaxOverlayWidth);
                int maxWidth = (int)Math.Ceiling((maxText + pad.Left + pad.Right + 8) * scale);
                int saved = Config.Get<int>("MaxOverlayHeight", SubtitleOverlayDefaults.MaxOverlayHeight);
                int maxHeight = saved > 0
                    ? (int)Math.Ceiling(saved * scale)
                    : (int)Math.Ceiling(Screen.FromRectangle(client).Bounds.Height * DefaultSubtitleLayoutEngine.DefaultMaxHeightScreenFraction);
                return HintPlacement.PanelReserve(window, SubtitleBackground.GrowsUpward, maxWidth, maxHeight);
            }
            catch (InvalidOperationException)
            {
                return Rectangle.Empty; // the overlay is not on screen yet
            }
        }

        // Mask each window only when it can appear in the captured frame.
        private IReadOnlyList<Rectangle> HintAreasInFrame(bool throughCaptureBackend = true)
        {
            if (!HintWindowsCanBeInFrame(throughCaptureBackend)) return Array.Empty<Rectangle>();
            bool honours = throughCaptureBackend && DialogueReader is DxgiScreenCapture;
            bool card = _hintCard.CanBeInFrame(honours), strip = _hintStrip?.CanBeInFrame(honours) == true;
            var areas = new List<Rectangle>(2);
            if (card && _hintCard.PhysicalBounds is { Width: > 0, Height: > 0 } cardArea) areas.Add(cardArea);
            if (strip && _hintStrip.PhysicalBounds is { Width: > 0, Height: > 0 } stripArea) areas.Add(stripArea);
            return areas;
        }

        // Avoid allocations on the capture path when no hints are visible.
        private bool HintWindowsCanBeInFrame(bool throughCaptureBackend = true)
        {
            if (_hintCard == null) return false;
            bool honours = throughCaptureBackend && DialogueReader is DxgiScreenCapture;
            return _hintCard.CanBeInFrame(honours) || _hintStrip?.CanBeInFrame(honours) == true;
        }

        private static bool CursorShows()
        {
            var info = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
            return !GetCursorInfo(ref info) || (info.flags & CURSOR_SHOWING) != 0;
        }

        private bool StepHintPointer(long nowMs)
        {
            var info = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
            bool visible = GetCursorInfo(ref info) && (info.flags & CURSOR_SHOWING) != 0;
            Rectangle strip = _hintStrip?.IsVisible == true ? _hintStrip.PhysicalBounds : Rectangle.Empty;
            bool wasOpen = _hintPointer.StripOpen;
            Rectangle card = _hintCard.PhysicalBounds is { Width: > 0, Height: > 0 } real ? real : _hintPlaced.Bounds;
            _hintPointer = HintInteractivity.Next(_hintPointer, visible, info.ptScreenPos, card, strip, nowMs,
                (int)Math.Ceiling(HintInteractivity.RestSlopDip * _hintScale));
            if (_hintPointer.StripOpen && !wasOpen)
            {
                OpenHintStrip(_hintModel.IsSheet ? HintStripMode.Sheet : TeachingTipUp ? HintStripMode.Teaching : HintStripMode.Line);
                _hintTally.StripOpened();
            }
            else if (!_hintPointer.StripOpen && wasOpen) CloseHintStrip();
            return _hintPointer.Holds;
        }

        private bool TeachingTipUp => _hintShowing == HintShowing.Tip && _hintEntry?.Kind == HintEntryKind.TeachingTip;

        private void OpenHintStrip(HintStripMode mode)
        {
            if (_hintStrip == null)
            {
                _hintStrip = new HintStripWindow();
                _hintStrip.PinClicked += () => GuardHints(OnHintPinClicked);
                _hintStrip.MoveClicked += () => GuardHints(OnHintMoveClicked);
                _hintStrip.CloseClicked += () => GuardHints(OnHintCloseClicked);
                _hintStrip.NeverClicked += () => GuardHints(OnHintNeverClicked);
            }
            _hintStrip.SetMode(mode, _hintsPinned);
            Size size = HintPixels(_hintStrip.MeasureContent(), _hintScale);
            Rectangle card = _hintPlaced.Bounds;
            int gap = (int)Math.Round(HintStripGapDip * _hintScale);
            int x = Math.Max(_hintClient.Left, card.Right - size.Width);
            int y = card.Top - gap - size.Height;
            if (y < _hintClient.Top) y = card.Bottom + gap;
            _hintStrip.Present(new System.Drawing.Point(x, y));
        }

        private void CloseHintStrip()
        {
            _hintNeverUntilMs = 0;
            _hintStrip?.Dismiss();
            if (_hintPointer.StripOpen) _hintPointer = default;
        }

        private void OnHintPinClicked()
        {
            bool pin = !_hintsPinned;
            HintSettings.Pinned = pin;
            if (!pin)
            {
                if (_hintShowing == HintShowing.PinnedSheet)
                {
                    // Unpinning must not immediately trigger another welcome.
                    _hintRun = HintPlanner.SheetDismissed(_hintRun);
                    TakeHintDown(fade: true);
                }
            }
            else if (_hintShowing is (HintShowing.WelcomeSheet or HintShowing.AskedSheet) && OCRTimer.IsEnabled && _hintInGame)
            {
                // Outside the game the sheet still times out after ten seconds.
                // Pinning takes effect when translation resumes.
                _hintUncounted = false; // A pinned sheet replaces the welcome without using a day.
                _hintShowing = HintShowing.PinnedSheet;
                _hintSecondsTotal = _hintSecondsLeft = 0;
                _hintModel = HintCardViewModel.Sheet(HintBindingsNow, LocalizedString, clock: false);
                _hintFullDip = _hintCard.MeasureContent(_hintModel, compact: false);
                _hintCompactDip = _hintCard.MeasureContent(_hintModel, compact: true);
                _hintCard.SetContent(_hintModel, GameAccents.For(_hintsGame), _hintPlaced.Compact);
                _hintFullSinceMs = Environment.TickCount64;
            }
            if (_hintStrip?.IsVisible == true) _hintStrip.SetMode(HintStripMode.Sheet, pin);
        }

        private void OnHintMoveClicked()
        {
            if (_hintShowing == HintShowing.None || _hintModel == null) return;
            HintPlace other = _hintPlaced.Place == HintPlace.Left ? HintPlace.Top : HintPlace.Left;
            HintScene scene = BuildHintScene(_hintInGame, fresh: true);
            bool fits = HintPlacement.TryPlace(scene, other, HintPixels(_hintFullDip, scene.Scale), HintPixels(_hintCompactDip, scene.Scale), out HintPlaced placed)
                && placed.Place == other;
            if (!fits) return;
            if (placed.Compact != _hintPlaced.Compact) _hintCard.SetContent(_hintModel, GameAccents.For(_hintsGame), placed.Compact);
            if (_hintInGame) HintSettings.SetPlace(_hintsWireId, other);
            _hintPlaced = placed;
            _hintPointer = default;
            CloseHintStrip();
            _hintCard.MoveTo(placed.Bounds.Location);
        }

        // Closing a teaching tip suppresses it permanently.
        // Closing a pinned sheet must also unpin it.
        private void OnHintCloseClicked()
        {
            bool wasSheet = _hintModel?.IsSheet == true;
            _hintTally.Hidden();
            // A deliberate hover counts as seeing the tip.
            // Save permanent dismissal even if already counted.
            if (_hintUncounted || TeachingTipUp) CountHint(DateTimeOffset.Now, closed: true);
            if (_hintsPinned && wasSheet) HintSettings.Pinned = false;
            // Manual dismissal suppresses automatic sheets for this run
            // without using today's welcome.
            if (wasSheet) _hintRun = HintPlanner.SheetDismissed(_hintRun);
            _hintNeverUntilMs = wasSheet && _hintsEnabled ? Environment.TickCount64 + HintNeverMs : 0;
            TakeHintDown(fade: true);
            if (_hintNeverUntilMs > 0) OpenHintStrip(HintStripMode.Never);
        }

        private void OnHintNeverClicked()
        {
            _hintTally.NeverAgain();
            HintSettings.Enabled = false;
            CloseHintStrip();
            RequestHint(HintRequest.HintsSwitchedOff);
        }
    }
}
