using System;
using System.Drawing;
using System.Threading.Tasks;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Core.Monitors;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Rendering;
using GI_Subtitles.Views.Shell;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    // Automatic areas follow the window. Check drawings once per session and widen only clipped dialogue.
    // Never adjust a frame marked exact.
    public partial class MainWindow
    {
        private readonly DialogueAreaWatch _areaWatch = new();
        private readonly DialogueAreaFollow _areaFollow = new();
        // Cache the mode to avoid reading Config on every tick.
        private DialogueAreaMode _areaMode = DialogueAreaMode.Auto;
        private bool _areaHandDecided, _areaNeedsMark;
        private Rectangle? _areaClient;
        // Suspend reading until the game window changes enough to fit the frame.
        private Rectangle? _areaUnplaceable;
        private Rectangle[] _areaMonitors = [];
        private AreaVerdict _areaVerdict;
        private AreaHold _areaHold;
        private Services.Automation.GateRecheck _gateRecheck;
        private IntPtr _foregroundWindow;

        private bool _areaPickerOpened;
        private int _areaPlacementsThisRun, _areaMatchedThisRun;
        private long _areaRunStartMs, _areaFirstMatchMs;

        private void InitDialogueArea()
        {
            _areaMode = DialogueAreaStore.Mode;
            _gateRecheck = new Services.Automation.GateRecheck(() => _autoStart?.OnGatesChanged(),
                a => Dispatcher.BeginInvoke(a, System.Windows.Threading.DispatcherPriority.Background));
            DialogueAreaStore.Changed += OnDialogueAreaChanged;
            Closed += (_, __) =>
            {
                DialogueAreaStore.Changed -= OnDialogueAreaChanged;
                DialogueAreaCounters.Default.Flush();
            };
            data.GetRegionAutoFillNote = DialogueAreaNote;
            data.GetAreaHold = () => _areaHold;
            data.DescribeDialogueAreaAtStop = DialogueAreaAtStop;
            NoticeDesktopChange();
            Logger.Log.Info($"Dialogue area: {DialogueArea.Name(_areaMode)} at launch.");
        }

        private static GameRegionProfile AreaProfile() => GameRegionProfile.ForCurrentGame();

        private static bool IsKnownGame(GameRegionProfile p) => p?.ProcessNames is { Length: > 0 } && p.DialogueText != null;

        private PlaceContext AreaContext(bool busy) => new(
            _areaMode, IsKnownGame(AreaProfile()), _areaHandDecided,
            Config.Get("DevSkipGameGate", false), _gameGateBypassedThisSession, busy);

        private void OnDialogueAreaChanged(AreaChange c)
        {
            try
            {
                notify?.CloseRegionOverlayIfOpen();
                _areaMode = c.Mode;
                _areaNeedsMark = c.Origin == AreaOrigin.Lost;
                if (c.Origin == AreaOrigin.Undone && !DialogueAreaStore.Usable(c.Region, _areaMonitors))
                {
                    DialogueAreaStore.FitScreens(_areaMonitors);
                    return;
                }
                // A new array: FitDetectorToArea and the tick key on the reference.
                if (notify != null) notify.Region = c.Region.Split(',');
                RestoreFastCaptureFor(notify?.Region);
                DialogueArea.SyncCaches(c, _areaFollow, _areaWatch);
                if (c.Origin is AreaOrigin.Placed or AreaOrigin.Followed)
                {
                    _areaClient = c.Client.IsEmpty ? _areaClient : c.Client;
                    _areaPlacementsThisRun++;
                    _areaUnplaceable = null;
                }
                if (c.Origin is AreaOrigin.Drawn or AreaOrigin.Typed or AreaOrigin.Chosen or AreaOrigin.Undone or AreaOrigin.Returned)
                {
                    _areaUnplaceable = null;
                    _areaHandDecided = false;
                    _areaVerdict = AreaVerdict.None;
                    _areaPickerOpened |= c.Origin == AreaOrigin.Drawn;
                }
                if (c.Quiet)
                {
                    // Automatic changes report overlap on Start without opening a dialog.
                    NotifyRegionChanged();
                    ResetOcrPipelineState(clearImageCaches: true);
                    _sessionEvidence.Reset();
                    data?.ResetSessionCheck();
                }
                // Move the panel even while stopped.
                // Otherwise a bottom-aligned WuWa frame can overlap it and block startup.
                UpdateWindowPosition();
                data?.UpdateDashboardRegionInfo();
                // Defer notification because the start gate itself can save a frame.
                _gateRecheck?.Request();
                data?.UpdateDashboardStatus();
                if (c.Origin == AreaOrigin.Drawn) CheckDrawingNow();
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Dialogue area: applying a change failed: {ex.Message}");
            }
        }

        // Check a new drawing before the first read, waiting for the game window if necessary.
        private void CheckDrawingNow()
        {
            if (!DialogueArea.MayPlace(AreaContext(busy: false))) return;
            var (state, window) = GameWindowDetector.FindGameClient(AreaProfile());
            if (state == GameWindowState.Found && window is { } w)
                DecideArea(new Rectangle(w.GameX, w.GameY, w.GameW, w.GameH), quiet: true);
        }

        private bool DecideArea(Rectangle client, bool quiet) => DecideArea(client, quiet, out _);

        private bool DecideArea(Rectangle client, bool quiet, out PlacementStatus status)
        {
            GameRegionProfile profile = AreaProfile();
            PlacementResult placed = DialogueAreaPlacement.Place(profile, client, DesktopState.VirtualScreen, DialogueAreaPlacement.MonitorBounds());
            status = placed.Status;
            if (placed.Status != PlacementStatus.Placed)
            {
                Logger.Log.Info($"Dialogue area: not placed on a {client.Width}x{client.Height} window ({placed.Status}).");
                return false;
            }
            Rectangle? saved = DialogueArea.Parse(Config.Get<string>(DialogueAreaStore.RegionKey, ""));
            DialogueAreaMode mode = _areaMode;
            AreaDecision d = DialogueAreaReconcile.Decide(saved, mode, client, placed.Area, placed.Text);
            string game = Config.Get("Game", Game ?? "Genshin");
            switch (d.Action)
            {
                case AreaAction.Place:
                    if (saved is Rectangle before)
                        DialogueAreaCounters.Default.CountPlacedAgain(game, before.Size == d.Area.Size ? "moved" : "resized");
                    DialogueAreaStore.Commit(d.Area, DialogueAreaMode.Auto, saved == null ? AreaOrigin.Placed : AreaOrigin.Followed, quiet, client);
                    Logger.Log.Info($"Dialogue area: the {profile.GameId} frame placed on a {client.Width}x{client.Height} window ({d.Verdict}).");
                    break;
                case AreaAction.Widen:
                    DialogueAreaStore.Commit(d.Area, DialogueAreaMode.Hand, AreaOrigin.Widened, quiet, client);
                    Logger.Log.Info($"Dialogue area: a drawing that cut the {profile.GameId} dialogue was widened to hold it.");
                    break;
            }
            if (mode == DialogueAreaMode.Hand)
            {
                _areaHandDecided = true;
                _areaVerdict = d.Verdict;
                DialogueAreaCounters.Default.CountDrawing(game, d.Verdict);
                if (d.Action == AreaAction.Keep) Logger.Log.Info($"Dialogue area: the drawing is kept ({d.Verdict}).");
            }
            _areaClient = client;
            return true;
        }

        // While idle, wait for three stable probes at 1.5 s intervals.
        // Reuse the foreground window to avoid a process scan.
        private void WatchDialogueArea(bool gameInFront, uint gamePid)
        {
            NoticeDesktopChange();
            bool busy = ChooseRegion || OCRTimer.IsEnabled || _quickTranslateBusy;
            if (!gameInFront || !DialogueArea.MayPlace(AreaContext(busy)))
            {
                if (!gameInFront) _areaWatch.Interrupt();
                return;
            }

            GameWindowState state = GameWindowState.NotFound;
            Rectangle client = default;
            IntPtr front = GetForegroundWindow();
            GetWindowThreadProcessId(front, out uint frontPid);
            // The probe ran a moment ago on another thread: the
            // window in front must still be the game's.
            if (front != IntPtr.Zero && (gamePid == 0 || frontPid == gamePid) && GameWindowDetector.TryGetClientArea(front, out client))
                state = GameWindowState.Found;

            WatchStep step = _areaWatch.Observe(state, client);
            if (step == WatchStep.GiveUp)
            {
                if (!HasConfiguredRegion())
                {
                    Logger.Log.Warn($"Dialogue area: no steady, usable game window ({state}, {client.Width}x{client.Height}); the Start card offers the picker.");
                    _autoStart?.OnGatesChanged();
                    data?.UpdateDashboardStatus();
                }
                return;
            }
            if (step != WatchStep.Ready) return;

            if (DecideArea(client, quiet: true))
            {
                _areaWatch.MarkDecided(client);
                _areaFollow.MarkPlaced(client);
            }
            else
            {
                _areaWatch.MarkUnplaceable(client);
            }
        }

        // Moving one monitor changes what a window with the very same coordinates shows, often without changing
        // the box around all of them.
        private void NoticeDesktopChange()
        {
            Rectangle[] monitors = DialogueAreaPlacement.MonitorBounds();
            if (monitors.AsSpan().SequenceEqual(_areaMonitors)) return;
            _areaMonitors = monitors;
            _areaUnplaceable = null;
            _areaFollow.Reset();
            _areaWatch.Forget();
            string second = Config.Get(DialogueAreaStore.SecondKey, "");
            if (!DialogueAreaStore.Usable(second, monitors)) second = "";
            if (second != string.Join(",", notify.Region2 ?? []))
            {
                notify.CloseRegionOverlayIfOpen();
                notify.Region2 = second.Split(',');
                data?.UpdateDashboardRegionInfo();
                ResetOcrPipelineState(clearImageCaches: true);
                Logger.Log.Info($"Dialogue area: the second saved frame is {(second == "" ? "off, it fits no screen" : "back")}.");
            }
            string before = DialogueAreaStore.Region;
            DialogueAreaStore.FitScreens(monitors);
            if (before != DialogueAreaStore.Region)
                Logger.Log.Info($"Dialogue area: {(DialogueAreaStore.Region == "" ? "the saved frame fits no screen, waiting for the game or a new drawing" : "the player's frame is back with its screen")}.");
        }

        // Pause automatic reads until movement settles.
        // Moving without resizing preserves the detector shape.
        private bool HoldReadForDialogueArea()
        {
            bool hold = HoldRead(out AreaHold why);
            SetAreaHold(why);
            return hold;
        }

        private bool HoldRead(out AreaHold why)
        {
            why = AreaHold.None;
            NoticeDesktopChange();
            if (_areaMode == DialogueAreaMode.Exact || (_areaMode == DialogueAreaMode.Hand && _areaHandDecided)) return false;
            if (!GameWindowDetector.TryGetClientArea(_foregroundWindow, out Rectangle client) || !DialogueAreaPlacement.IsUsable(client))
            {
                // A small or off-screen window can leave the automatic area pointing elsewhere.
                // Manual drawings stay in screen coordinates.
                bool tooSmall = _areaMode == DialogueAreaMode.Auto && DialogueArea.MayPlace(AreaContext(ChooseRegion || _quickTranslateBusy));
                if (tooSmall) why = AreaHold.TooSmall;
                return tooSmall;
            }
            if (_areaFollow.IsPlacedFor(client)) return false;
            if (_areaUnplaceable == client)
            {
                why = AreaHold.OffScreen;
                return true;
            }
            if (!DialogueArea.MayPlace(AreaContext(ChooseRegion || _quickTranslateBusy))) return false;

            if (_areaMode == DialogueAreaMode.Hand)
            {
                DecideArea(client, quiet: true);
                _areaFollow.MarkPlaced(client);
                return false;
            }

            PlacementResult placed = DialogueAreaPlacement.Place(AreaProfile(), client, DesktopState.VirtualScreen, _areaMonitors);
            bool fits = placed.Status == PlacementStatus.Placed && DialogueArea.Parse(notify?.Region) == placed.Area;
            switch (_areaFollow.Observe(client, fits))
            {
                case FollowStep.Read:
                    bool newClient = _areaClient != client;
                    _areaClient = client;
                    if (newClient) UpdateWindowPosition();
                    return false;
                case FollowStep.Hold:
                    return true;
                default:
                    if (DecideArea(client, quiet: true))
                    {
                        _areaFollow.MarkPlaced(client);
                        _areaUnplaceable = null;
                    }
                    else
                    {
                        _areaUnplaceable = client;
                        why = AreaHold.OffScreen;
                    }
                    return true;
            }
        }

        private void SetAreaHold(AreaHold why)
        {
            if (why == _areaHold) return;
            _areaHold = why;
            if (why != AreaHold.None) Logger.Log.Info($"Dialogue area: reads held, the game's window is {(why == AreaHold.TooSmall ? "too small" : "partly off the screen")}.");
            data?.UpdateDashboardStatus();
        }

        // Distinguish an unusable window from a missing game
        // so players get the right instructions.
        private bool TryPlaceAreaOnStart(out AreaPlaceFailure failure)
        {
            failure = AreaPlaceFailure.NoWindow;
            if (_areaMode != DialogueAreaMode.Auto || !DialogueArea.MayPlace(AreaContext(busy: false))) return false;
            try
            {
                var (state, window) = GameWindowDetector.FindGameClient(AreaProfile());
                if (state == GameWindowState.Minimised) failure = AreaPlaceFailure.Minimised;
                else if (state == GameWindowState.Found && window is { } w)
                {
                    var client = new Rectangle(w.GameX, w.GameY, w.GameW, w.GameH);
                    if (DecideArea(client, quiet: true, out PlacementStatus status))
                    {
                        _areaFollow.MarkPlaced(client);
                        _areaWatch.MarkDecided(client);
                        failure = AreaPlaceFailure.None;
                    }
                    else
                    {
                        failure = status == PlacementStatus.Unusable ? AreaPlaceFailure.TooSmall : AreaPlaceFailure.OffScreen;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Dialogue area: placing at start failed: {ex.Message}");
            }
            return HasConfiguredRegion();
        }

        // Offer manual selection only after automatic placement gives up
        // or when there is no local game window.
        private bool AreaPlacedOnSight() =>
            !HasConfiguredRegion() && !_areaWatch.GaveUp && DialogueArea.MayPlace(AreaContext(busy: false))
            && _areaMode == DialogueAreaMode.Auto;

        private RegionAutoFillNote DialogueAreaNote()
        {
            bool saved = HasConfiguredRegion();
            if (!saved) return (_areaNeedsMark || _areaWatch.GaveUp) && _areaMode == DialogueAreaMode.Auto ? RegionAutoFillNote.Failed : RegionAutoFillNote.None;
            if (_areaMode == DialogueAreaMode.Auto) return RegionAutoFillNote.Set;
            if (_areaMode != DialogueAreaMode.Hand) return RegionAutoFillNote.None;
            if (DialogueAreaStore.IsWidened) return RegionAutoFillNote.Adjusted;
            // A frame the player drew and answered a warning
            // about once is not warned about again.
            if (DialogueAreaStore.IsKeptMine) return RegionAutoFillNote.None;
            return _areaVerdict switch
            {
                AreaVerdict.TooBig => RegionAutoFillNote.TooBig,
                AreaVerdict.OutsideGame => RegionAutoFillNote.Outside,
                _ => RegionAutoFillNote.None,
            };
        }

        private void StartAreaRun()
        {
            _areaRunStartMs = Environment.TickCount64;
            _areaHold = AreaHold.None;
            _areaFirstMatchMs = 0;
            _areaMatchedThisRun = 0;
        }

        private void NoteAreaRead(ReadOutcome outcome)
        {
            if (outcome != ReadOutcome.Matched) return;
            if (_areaMatchedThisRun++ == 0) _areaFirstMatchMs = Environment.TickCount64;
        }

        // Report the first run after setup only once, using counts and buckets.
        private string DialogueAreaAtStop(bool sessionCheckRaised)
        {
            string game = Config.Get("Game", Game ?? "Genshin");
            try
            {
                if (Config.Get(DialogueAreaCounters.FirstRunPendingKey, false))
                {
                    Rectangle c = _areaClient ?? Rectangle.Empty;
                    string firstLine = _areaFirstMatchMs == 0 ? "none"
                        : (_areaFirstMatchMs - _areaRunStartMs) switch
                        {
                            < 10_000 => "under 10 s",
                            < 60_000 => "under 1 min",
                            < 300_000 => "under 5 min",
                            _ => "later",
                        };
                    string region = Config.Get<string>(DialogueAreaStore.RegionKey, "");
                    string how = _areaMode switch
                    {
                        DialogueAreaMode.Auto => "placed",
                        DialogueAreaMode.Exact => "typed or exact",
                        _ => region == Config.Get<string>(DialogueAreaStore.WidenedKey, null) ? "widened" : "drawn",
                    };
                    var report = new FirstRunReport(how, DialogueArea.Name(_areaMode),
                        c.IsEmpty ? "unknown" : DialogueAreaCounters.ShapeOf(c.Width, c.Height),
                        !c.IsEmpty && DialogueAreaCounters.IsMeasuredShape(c.Width, c.Height),
                        _areaPickerOpened, _areaPlacementsThisRun, _areaMatchedThisRun, firstLine, sessionCheckRaised);
                    if (DialogueAreaCounters.Default.RecordFirstRun(game, report))
                        Logger.Log.Info($"Dialogue area, first run: {report}");
                    Config.Set(DialogueAreaCounters.FirstRunPendingKey, false);
                }
                return DialogueAreaCounters.Default.Describe(game);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Dialogue area counters failed: {ex.Message}");
                return "";
            }
        }

        // Measure drag offsets and placement from the same centre in DIPs. Automatic mode follows the game across monitors.
        // Manual mode uses the monitor containing the frame's top-left corner.
        private double PanelScale => PanelScreen()?.Scale ?? Scale;

        private (Screen Screen, double Scale, double Centre)? PanelScreen()
        {
            if (!CaptureRegionValidator.TryParse(notify?.Region, out int x, out int y, out _, out _)) return null;
            Screen[] screens = Screen.AllScreens;
            var bounds = new Rectangle[screens.Length];
            for (int i = 0; i < screens.Length; i++) bounds[i] = screens[i].Bounds;
            Rectangle? game = _areaMode == DialogueAreaMode.Auto ? _areaClient : null;
            int index = OverlayPlacement.MonitorFor(bounds, new System.Drawing.Point(x, y), game);
            if (index < 0) return null;
            double scale = GetScaleForScreen(screens[index]);
            return (screens[index], scale, OverlayPlacement.CentreDip(bounds[index], scale, game));
        }
    }
}
