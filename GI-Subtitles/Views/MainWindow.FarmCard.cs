using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Today;
using GI_Subtitles.Views.Shell;
using GI_Subtitles.Services.Usage;
using GI_Subtitles.Core.Monitors;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    // Check once per game day outside the OCR loop.
    // Omit unavailable sections without interrupting play.
    public partial class MainWindow
    {
        private static readonly TimeSpan FarmWatchInterval = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan FarmIconWait = TimeSpan.FromSeconds(4);
        private DispatcherTimer _farmWatch;
        private readonly GameProbe _farmProbe = new();
        private readonly FarmCardTrigger _farmTrigger = new();
        private FarmCardWindow _farmCard;
        private bool _farmProbing, _farmShowing;
        private string _farmWatchedGame;

        private void InitFarmCard()
        {
            _farmWatch = new DispatcherTimer(DispatcherPriority.Background) { Interval = FarmWatchInterval };
            _farmWatch.Tick += (_, __) => WatchFarmCard();
            _farmWatch.Start();
            Closed += (_, __) =>
            {
                _farmWatch?.Stop();
                _farmCard?.CloseNow();
            };
            if (data != null) data.OnShowFarmCard = ShowFarmCardOnDemand;
        }

        public void ShowFarmCardOnDemand() => _ = ShowFarmCardAsync(onDemand: true);

        // Off the UI thread: the probe lists processes now and then.
        private async void WatchFarmCard()
        {
            if (_farmProbing || _farmShowing) return;
            _farmProbing = true;
            try
            {
                GameManifest game = TodayCardSettings.ActiveGame();
                // Snapshot game, server, UID and game day
                // before awaiting the probe and card build.
                TodayCardRequest request = TodayCardRequest.Capture(game, DateTimeOffset.UtcNow);
                string key = request.DayKey;
                // Another game was selected: the time the old one spent
                // in front does not count for this one.
                if (!string.Equals(_farmWatchedGame, game?.Id, StringComparison.Ordinal))
                {
                    _farmWatchedGame = game?.Id;
                    _farmTrigger.Reset();
                }
                if (!FarmCardTrigger.ShouldWatch(FarmCardSettings.Enabled, TodayCardSettings.HasCard(game), TodayCardSettings.LastShownDay(game), key))
                {
                    _farmTrigger.Reset();
                    return;
                }
                var profile = GameRegionProfile.Get(game.GameId);
                string[] names = profile?.ProcessNames ?? Array.Empty<string>();
                // A generic executable (WuWa's Unreal shell) counts
                // only with one of the game's window titles.
                string[] titles = profile?.RequiresWindowTitle == true ? profile.WindowTitles ?? Array.Empty<string>() : null;
                var probe = await Task.Run(() => _farmProbe.Probe(names, DateTime.UtcNow, titles));
                if (_farmTrigger.Tick(FarmCardSettings.Enabled, probe.Foreground, TodayCardSettings.LastShownDay(game), key, DateTime.UtcNow))
                {
                    // An on-demand card can start during the probe.
                    // Do not mark the day used if the automatic card cannot start.
                    if (_farmShowing) return;
                    // Once per game day, even when this showing finds nothing to show.
                    string before = TodayCardSettings.LastShownDay(game);
                    TodayCardSettings.SetLastShownDay(game, key);
                    Logger.Log.Info($"Today card: {game.Id} in front in a new game day.");
                    await ShowFarmCardAsync(onDemand: false, request, before);
                }
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Today card watch failed: {ex.Message}");
            }
            finally
            {
                _farmProbing = false;
            }
        }

        // Restore the previous day if the selection
        // or game day changes during loading so the watcher can retry.
        private async Task ShowFarmCardAsync(bool onDemand, TodayCardRequest request = null, string dayBefore = null)
        {
            if (_farmShowing) return;
            _farmShowing = true;
            try
            {
                request ??= TodayCardRequest.Capture(TodayCardSettings.ActiveGame(), DateTimeOffset.UtcNow);
                GameManifest game = request.Game;
                var clock = Stopwatch.StartNew();
                string lang = UiLanguage.Current;
                long builtMs = 0;
                // Reset countdowns alone do not trigger the automatic card.
                // Show them on request.
                bool Shows(TodayCardModel m) => m != null && (onDemand ? m.HasSections : m.WorthShowing);

                async Task<(TodayCardModel Model, System.Drawing.Rectangle WorkArea, IReadOnlyList<Rect> Avoid)> Prepare(TodayCardRequest r)
                {
                    TodayCardModel m = await TodayCardLoader.BuildAsync(r, lang, TodayCardSources.Live);
                    builtMs = clock.ElapsedMilliseconds;
                    if (!Shows(m)) return (m, default, null);
                    if (m.Farm != null) await FetchFarmIconsAsync(m.Farm);
                    var (area, off) = await Task.Run(() => FarmCardScreen(game));
                    return (m, area, off);
                }

                // Discard stale automatic cards. For a manual request keep the chosen game
                // and rebuild once if server, UID or day changed.
                var attempt = await TodayCardLoader.PrepareAndShowAsync(request, Prepare,
                    r => r.StillCurrent(onDemand ? game : TodayCardSettings.ActiveGame(), TodayCardSettings.ServerId, FarmCardSettings.Uid,
                        DateTimeOffset.UtcNow),
                    () => TodayCardRequest.Capture(game, DateTimeOffset.UtcNow), rebuilds: onDemand ? 1 : 0,
                    (_, prepared) => Present(prepared.Model, prepared.WorkArea, prepared.Avoid));
                if (!attempt.Current)
                {
                    if (!onDemand) TodayCardSettings.SetLastShownDay(game, dayBefore);
                    Logger.Log.Info($"Today card: the game, the server, the UID or the game day changed while {game?.Id}'s card was being built "
                        + $"({attempt.Builds} build(s)); not shown.");
                }
                else if (attempt.Builds > 1)
                {
                    Logger.Log.Info($"Today card: the server, the UID or the game day changed while {game?.Id}'s card was being built; built again.");
                }

                // Synchronous on purpose: nothing may come between
                // the freshness answer and the card.
                void Present(TodayCardModel model, System.Drawing.Rectangle workArea, IReadOnlyList<Rect> avoid)
                {
                    if (!Shows(model))
                    {
                        Logger.Log.Info($"Today card: nothing to show for {game?.Id ?? "this game"} today, so no card.");
                        if (onDemand) notify?.ShowBalloonTip(FarmL("TodayCard_Nothing_Title", "Nothing for today yet"),
                            FarmL("TodayCard_Nothing_Body", "The card fills in once Kaption has read your stamina in the game or can reach kaption.one."));
                        return;
                    }

                    var vm = new TodayCardViewModel(model, lang, FarmL);
                    _farmCard?.CloseNow();
                    var card = new FarmCardWindow(vm, workArea, avoid, GI_Subtitles.Themes.ThemeService.IsDark);
                    card.View.DontShowRequested += (_, __) =>
                    {
                        FarmCardSettings.Enabled = false;
                        Logger.Log.Info("Today card: turned off from the card.");
                        card.BeginFadeClose();
                        data?.RefreshFarmBlock();
                        data?.RefreshTodayBlock();
                    };
                    card.View.AddUidRequested += (_, __) =>
                    {
                        card.BeginFadeClose();
                        data?.ShowFarmBlockUid();
                    };
                    card.View.FullListRequested += (_, __) => OpenFarmLink(model.FullListUrl);
                    card.View.LinkRequested += OpenFarmLink;
                    card.Closed += (_, __) => { if (ReferenceEquals(_farmCard, card)) _farmCard = null; };
                    _farmCard = card;
                    card.Show();
                    if (onDemand) Count(UsageItems.FarmCard);
                    // Timing stays in the local log.
                    Logger.Log.Info($"Today card shown for {model.Game} ({model.Weekday}; stamina {(model.Stamina != null ? "yes" : "no")}, "
                        + $"ending {model.Ending.Count}, seen {model.Seen.Count}, farm {(model.Farm != null ? model.Farm.Player.ToString() : "no")}); "
                        + $"built in {builtMs} ms, shown after {clock.ElapsedMilliseconds} ms.");
                }
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Today card not shown: {ex.Message}");
            }
            finally
            {
                _farmShowing = false;
            }
        }

        private static async Task FetchFarmIconsAsync(FarmCardModel model)
        {
            var cache = CharacterImageCache.ForGame(FarmCardSettings.GameId);
            var downloads = model.IconUrls().Where(u => cache.CachedPathOrNull(u) == null).Select(u => cache.GetAsync(u)).ToList();
            if (downloads.Count > 0) await Task.WhenAny(Task.WhenAll(downloads), Task.Delay(FarmIconWait));
            foreach (var b in model.Books) b.IconPath = cache.CachedPathOrNull(b.IconUrl);
            foreach (var r in model.Rows)
            {
                r.IconPath = cache.CachedPathOrNull(r.IconUrl);
                foreach (var s in r.Steps) s.IconPath = cache.CachedPathOrNull(s.IconUrl);
            }
        }

        // Avoid the dialogue and stamina strip in physical pixels on the game monitor,
        // falling back to the cursor's monitor.
        private (System.Drawing.Rectangle WorkArea, IReadOnlyList<Rect> Avoid) FarmCardScreen(GameManifest game)
        {
            Screen screen = null;
            var avoid = new List<Rect>();
            try
            {
                var info = GameWindowDetector.FindGameWindow(GameRegionProfile.Get(game.GameId));
                if (info != null)
                {
                    screen = Screen.FromPoint(new System.Drawing.Point(info.Value.GameX + info.Value.GameW / 2, info.Value.GameY + info.Value.GameH / 2));
                    Rect bar = StaminaBar(game, new Rect(info.Value.GameX, info.Value.GameY, info.Value.GameW, info.Value.GameH));
                    if (!bar.IsEmpty) avoid.Add(bar);
                }
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Today card: game window not found: {ex.Message}");
            }
            screen ??= Screen.FromPoint(DesktopState.CursorPosition);
            foreach (var r in new[] { notify?.Region, notify?.Region2 })
                if (TryRegionRect(r, out var rect)) avoid.Add(rect);
            return (screen.WorkingArea, avoid);
        }

        // The manifest expresses the stamina strip as fractions of the game image.
        // Keep the number visible to the reader.
        internal static Rect StaminaBar(GameManifest game, Rect gameWindow)
        {
            var s = game?.Desktop?.StaminaScreen?.Search;
            if (s == null || gameWindow.IsEmpty || !(s.W > 0) || !(s.H > 0)) return Rect.Empty;
            return new Rect(gameWindow.X + s.X * gameWindow.Width, gameWindow.Y + s.Y * gameWindow.Height, s.W * gameWindow.Width, s.H * gameWindow.Height);
        }

        private static bool TryRegionRect(string[] region, out Rect rect)
        {
            rect = Rect.Empty;
            if (region == null || region.Length < 4) return false;
            var v = new double[4];
            for (int i = 0; i < 4; i++)
                if (!double.TryParse(region[i], NumberStyles.Float, CultureInfo.InvariantCulture, out v[i])) return false;
            if (v[2] <= 0 || v[3] <= 0) return false;
            rect = new Rect(v[0], v[1], v[2], v[3]);
            return true;
        }

        private static void OpenFarmLink(string url)
        {
            if (!CharacterPageLink.IsSitePage(url)) return;
            try { Shell.SiteUrl.Open(url); }
            catch (Exception ex) { Logger.Log.Warn($"Today card: link not opened: {ex.GetType().Name}"); }
        }

        private string FarmL(string key, string fallback) => TryFindResource(key) as string ?? fallback;
    }
}
