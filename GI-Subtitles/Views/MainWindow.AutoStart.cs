using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows.Threading;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Automation;
using GI_Subtitles.Views.Shell;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    // Auto-start must pass the same gates as a manual start without opening dialogs.
    public partial class MainWindow
    {
        private AutoStartController _autoStart;
        private DispatcherTimer _autoStartWatch;
        private Action _toggleCore;
        private bool _watchPrimed, _lastGameRunning, _lastGameForeground, _probing;
        private bool _autoStartStarting;
        private readonly GameProbe _gameProbe = new();
        private bool _gameSwitchHeld;

        private sealed class AutoStartHost : IAutoStartHost
        {
            private readonly MainWindow _w;
            public AutoStartHost(MainWindow w) { _w = w; }

            public bool IsTranslationRunning => _w.OCRTimer.IsEnabled;

            public StartGate FirstClosedGate() => _w.SilentFirstClosedGate();

            public bool StartThroughGates()
            {
                // A switch waiting for the restart: the loaded data belongs to the other game.
                if (_w.GameSwitchPending()) return false;
                _w._autoStartStarting = true;
                try
                {
                    if (!_w.OCRTimer.IsEnabled) _w._toggleCore?.Invoke();
                }
                finally
                {
                    _w._autoStartStarting = false;
                }
                return _w.OCRTimer.IsEnabled;
            }

            public void StopTranslation()
            {
                if (_w.OCRTimer.IsEnabled) _w._toggleCore?.Invoke();
            }
        }

        private void InitAutoStart()
        {
            _toggleCore = data.OnToggleOCR;
            data.OnToggleOCR = () =>
            {
                bool was = OCRTimer.IsEnabled;
                if (!was && LoadFirst(() => { if (!OCRTimer.IsEnabled) data.OnToggleOCR(); })) return;
                _toggleCore();
                // Keep controller actions separate from player actions
                // so automatic stops cannot pause auto-start.
                NotifyUserToggled(was);
            };

            data.OnStopReadingForChange = StopReadingForChange;

            bool setting = Config.Get(SettingsWindow.AutoStartTranslationKey, true);
            bool enabled = GameSwitchHold.AutoStartEnabled(setting, GameSwitchPending());
            _autoStart = new AutoStartController(new AutoStartHost(this), enabled);
            _autoStart.StateChanged += (_, __) =>
            {
                string gate = _autoStart.BlockingGate != StartGate.None ? $" ({_autoStart.BlockingGate})" : string.Empty;
                Logger.Log.Info($"Auto-start: {_autoStart.State}{gate}.");
                data?.UpdateDashboardStatus();
            };
            data.IsWaitingForGame = () => _autoStart != null && AutoStartGates.IsWaitingForGame(_autoStart.State, _autoStart.BlockingGate);
            data.AutoStartBlockedGate = AutoStartBlockingGateForCard;
            data.OnResolveGate = ResolveGate;
            data.GatesChanged = () => _autoStart?.OnGatesChanged();
            data.AutoStartSettingChanged = on => _autoStart?.SetEnabled(GameSwitchHold.AutoStartEnabled(on, GameSwitchPending()));
            data.GameSwitchAwaitsRestart = GameSwitchPending;
            data.LoadedGame = () => Game;
            InitDialogueArea();
            data.GetSessionEvidence = _sessionEvidence.Snapshot;
            // A cloud session ("continue anyway") or the dev switch: no local
            // game window whose black picture means full screen.
            data.HasLocalGameWindow = () => !_gameGateBypassedThisSession && !Config.Get("DevSkipGameGate", false);

            _autoStartWatch = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(1500) };
            _autoStartWatch.Tick += (_, __) => WatchGame();
            _autoStartWatch.Start();
            Closed += (_, __) => _autoStartWatch?.Stop();
            Logger.Log.Info($"Auto-start: {(enabled ? "on" : "off")} at launch.");
        }

        private bool GameSwitchPending() => GameSwitchHold.AwaitsRestart(Game, Config.Get<string>("Game", "Genshin"));

        private void OfferGameSwitchRestart()
        {
            string selected = Config.Get<string>("Game", "Genshin");
            Logger.Log.Info($"OCR start blocked: {selected} is selected but {Game} stays loaded until the restart.");
            bool restart = ModernDialog.Confirm(
                owner: this,
                title: LocalizedString("Dialog_RestartGame_Title", "Restart to switch games"),
                body: string.Format(LocalizedString("Dialog_RestartGame_Body",
                        "Switching from {0} to {1}. Kaption needs a restart to finish loading the new game's data. Some features won't work correctly until it does. Restart now?"),
                    Services.Detection.GameRegionProfile.DisplayNameOf(Game), Services.Detection.GameRegionProfile.DisplayNameOf(selected)),
                primaryText: LocalizedString("Dialog_RestartGame_Restart", "Restart now"),
                secondaryText: LocalizedString("Dialog_RestartGame_Later", "Later"));
            if (restart) AppRestartPrompt.Restart();
        }

        private void ApplyGameSwitchHold()
        {
            bool pending = GameSwitchPending();
            if (pending != _gameSwitchHeld)
            {
                _gameSwitchHeld = pending;
                Logger.Log.Info(pending
                    ? $"Auto-start: held, {Config.Get<string>("Game", "Genshin")} is selected but {Game} stays loaded until the restart."
                    : "Auto-start: the loaded game is selected again.");
                data?.UpdateDashboardStatus();
            }
            _autoStart.SetEnabled(GameSwitchHold.AutoStartEnabled(Config.Get(SettingsWindow.AutoStartTranslationKey, true), pending));
        }

        // Check non-game gates even while Settings has focus so Start can explain the delay.
        private StartGate AutoStartBlockingGateForCard()
        {
            if (_areaNeedsMark && !OCRTimer.IsEnabled && !AreaPlacedOnSight()) return StartGate.Region;
            if (_autoStart == null) return StartGate.None;
            if (_autoStart.State is AutoStartState.Disabled or AutoStartState.PausedByUser or AutoStartState.Translating) return StartGate.None;
            if (OCRTimer.IsEnabled) return StartGate.None;
            var gate = SilentFirstClosedGate(assumeGameRunning: true);
            // No area yet in automatic mode: Kaption places it when the game shows up,
            // so the card waits for the game.
            if (gate == StartGate.Region && AreaPlacedOnSight()) return StartGate.None;
            return gate == StartGate.GameRunning ? StartGate.None : gate;
        }

        private void ResolveGate(StartGate gate)
        {
            try
            {
                switch (gate)
                {
                    case StartGate.Session: TryGateSession(); break;
                    case StartGate.InitialSync: TryGateInitialDictionarySync(); break;
                    case StartGate.Engine: TryGateEngineReady(); break;
                    case StartGate.Matcher: TryGateMatcherReady(); break;
                    case StartGate.Region: data?.OnSelectRegion?.Invoke(); break;
                    case StartGate.DisplayModeTip: TryGateFullscreenTip(); break;
                    case StartGate.OverlayOverlap: TryGateOverlayNotInRegion(); break;
                }
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Auto-start: resolving {gate} failed: {ex.Message}");
            }
            _autoStart?.OnGatesChanged();
            data?.UpdateDashboardStatus();
        }

        // A manual stop pauses auto-start until the player starts translation again.
        private void NotifyUserToggled(bool wasRunning)
        {
            bool now = OCRTimer.IsEnabled;
            if (!wasRunning && now) _autoStart?.OnUserStarted();
            else if (wasRunning && !now) _autoStart?.OnUserStopped();
        }

        // Losing sign-in or clearing the region stops translation without requesting a pause.
        private void NotifyStoppedByApp() => _autoStart?.OnTranslationStoppedExternally();

        private void StopReadingForChange()
        {
            if (!OCRTimer.IsEnabled)
            {
                ResetOcrPipelineState(clearImageCaches: true); // drops a single read that is still on its way
                return;
            }
            _toggleCore();
            NotifyStoppedByApp();
        }

        // Off the UI thread: listing processes costs tens of milliseconds
        // and the overlay animates on this thread.
        private async void WatchGame()
        {
            if (_autoStart == null || _probing) return;
            _probing = true;
            try
            {
                ApplyGameSwitchHold();
                var profile = Services.Detection.GameRegionProfile.Get(Config.Get<string>("Game", "Genshin"));
                string[] names = profile?.ProcessNames ?? Array.Empty<string>();
                // A generic executable (WuWa's Unreal shell) counts
                // only with one of the game's window titles.
                string[] titles = profile?.RequiresWindowTitle == true ? profile.WindowTitles ?? Array.Empty<string>() : null;
                bool requireFocus = Config.Get(SettingsWindow.AutoStartFocusKey, true);
                var (probe, front) = await Task.Run(() =>
                {
                    var seen = _gameProbe.Probe(names, DateTime.UtcNow, titles);
                    return (seen, seen.Foreground ? profile.GameId
                        : GameProbe.ForegroundGame(Services.Detection.GameRegionProfile.RegisteredProfiles));
                });
                if (_autoStart == null) return;
                bool running = probe.Running;
                bool foreground = requireFocus ? probe.Foreground : probe.Running;
                LetGoAfterPlay(running);
                data?.Study.Watch(running, App.LicenseService?.CurrentActivation?.UserId);
                data?.OnLessonWatched();
                bool gameNowAbsent = !running && (!_watchPrimed || _lastGameRunning);
                if (!_watchPrimed || running != _lastGameRunning)
                {
                    _lastGameRunning = running;
                    _autoStart.OnGameRunningChanged(running);
                }
                if (!_watchPrimed || foreground != _lastGameForeground)
                {
                    _lastGameForeground = foreground;
                    _autoStart.OnGameForeground(foreground);
                }
                _watchPrimed = true;
                // Wait until the game probe reports no game
                // before displaying the privacy question.
                if (gameNowAbsent) data?.AskOwedPrivacyQuestion();
                // Running in the background can qualify for auto-start
                // without granting foreground focus.
                WatchDialogueArea(probe.Foreground, _gameProbe.GamePid);
                if (_autoStart == null) return;
                // During a pending switch the probe describes the selected game,
                // not the loaded one.
                bool loadedGameProbed = !GameSwitchPending();
                if (loadedGameProbed ? probe.Foreground : IsLoadedGame(front)) _gameLastInFront = Environment.TickCount64;
                // "Continue anyway" was for a film or a game streamed from the
                // cloud: this one has a process here after all.
                if (running && loadedGameProbed) _playbackWindow = null;
                WatchOtherGame(front, running);
                if (_autoStart.State == AutoStartState.Blocked) _autoStart.OnGatesChanged();
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Auto-start watch failed: {ex.Message}");
            }
            finally
            {
                _probing = false;
            }
        }

        private static string[] SelectedGameProcessNames() =>
            Services.Detection.GameRegionProfile.Get(Config.Get<string>("Game", "Genshin"))?.ProcessNames ?? Array.Empty<string>();

        private StartGate SilentFirstClosedGate(bool assumeGameRunning = false)
        {
            bool overlap = false;
            try { overlap = !_overlapOverrideAccepted && notify != null && EvaluateOverlayRegionOverlap().HasOverlap; }
            catch (Exception ex) { Logger.Log.Debug($"Auto-start: overlap check failed: {ex.Message}"); }

            // Reuse the background probe on the UI thread
            // and honour the same game-check exceptions as manual starts.
            bool gameOpen = assumeGameRunning || SelectedGameProcessNames().Length == 0 || _lastGameRunning
                            || Config.Get("DevSkipGameGate", false) || _gameGateBypassedThisSession;

            bool displayModeTip = Services.Games.GameRegistry.ShowsDisplayModeTip(Config.Get("Game", Game ?? "Genshin"));
            return AutoStartGates.FirstClosed(new GateSnapshot(
                SessionActive: App.LicenseService?.IsActivated == true,
                InitialSyncRunning: FirstSubtitlesOnTheWay,
                EngineReady: ReaderUsable,
                MatcherReady: data?.IsMatcherReady == true,
                RegionSet: HasConfiguredRegion(),
                GameRunning: gameOpen,
                DisplayModeTipPending: displayModeTip && !Config.Get("FullscreenTipAcknowledged", false),
                OverlayOverlapsRegion: overlap));
        }
    }
}
