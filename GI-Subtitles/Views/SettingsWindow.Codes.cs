using System;
using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Codes;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Network;
using GI_Subtitles.Views.Shell;

namespace GI_Subtitles.Views
{
    // Poll off the UI thread only while the window is visible. Apply results on the dispatcher.
    public partial class SettingsWindow
    {
        public const string CodesCardFoldedKey = "Ui.CodesCard.Folded";

        private CodesPoller _codesPoller;
        // Expire stale codes even when no new response arrives.
        private DispatcherTimer _codesDeadline;
        private volatile bool _codesWindowOnScreen;

        private void InitializeCodesCard()
        {
            if (CodesCard == null) return;
            CodesCard.OpenUrl += OpenUrlInBrowser;
            GameShortcuts.OpenUrl += OpenUrlInBrowser;
            GameShortcuts.OpenBuildCard += OpenBuildCardFromStart;
            CodesCard.FoldChanged += folded => Config.Set(CodesCardFoldedKey, folded);

            var api = new KaptionApiClient();
            var schedule = CodesSchedule.Resolve(CodesSchedulePins.FromConfig());
            _codesPoller = new CodesPoller(api.GetRedeemCodesAsync, CodesGameWireId, () => _codesWindowOnScreen, () => schedule);
            _codesPoller.ListRead += _ => PostCodesCardUpdate();
            _codesPoller.ReadFailed += _ => PostCodesCardUpdate();
            // Make Home usable before Loaded starts the first network read.
            GameShortcuts.Apply(GameRegistry.Current.Find(Config.Get("Game", "Genshin")), UiLanguage.Current, L);

            IsVisibleChanged += (_, __) => OnCodesWindowShown();
            StateChanged += (_, __) => OnCodesWindowShown();
            UiLanguage.Changed += OnCodesLanguageChanged;
            Loaded += (_, __) =>
            {
                _codesWindowOnScreen = IsVisible && WindowState != WindowState.Minimized;
                _codesPoller.Start();
            };
            _codesDeadline = new DispatcherTimer(DispatcherPriority.Background, Dispatcher);
            _codesDeadline.Tick += (_, __) =>
            {
                _codesDeadline.Stop();
                ApplyCodesCard();
            };
            Closed += (_, __) =>
            {
                _codesDeadline.Stop();
                UiLanguage.Changed -= OnCodesLanguageChanged;
                _codesPoller.Dispose();
            };
        }

        // Skip network reads for games without a codes page.
        private static string CodesGameWireId()
        {
            GameManifest game = GameRegistry.Current.Find(Config.Get("Game", "Genshin"));
            return CodesLinks.HasCodesPage(game) ? game.Id : null;
        }

        private void OnCodesWindowShown()
        {
            _codesWindowOnScreen = IsVisible && WindowState != WindowState.Minimized;
            if (_codesWindowOnScreen)
            {
                ApplyCodesCard();               // drops what went stale or expired while the window was away
                _codesPoller?.RequestRefresh();
            }
            else
            {
                _codesDeadline?.Stop();
            }
        }

        private void OnCodesLanguageChanged(object sender, EventArgs e) => PostCodesCardUpdate();

        private void RefreshCodesCard()
        {
            ApplyCodesCard();
            _codesPoller?.RequestRefresh();
        }

        // BeginInvoke tolerates dispatcher shutdown.
        private void PostCodesCardUpdate()
        {
            if (Dispatcher.HasShutdownStarted) return;
            Dispatcher.BeginInvoke(new Action(ApplyCodesCard));
        }

        private void ApplyCodesCard()
        {
            if (CodesCard == null || _codesPoller == null) return;
            GameManifest game = GameRegistry.Current.Find(Config.Get("Game", "Genshin"));
            CodesSnapshot last = _codesPoller.Last(game?.Id);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            TimeSpan staleAfter = _codesPoller.Schedule.StaleAfter;
            CodesCardView view = CodesCardModel.Build(game, last?.List, last?.ReadAt, now, staleAfter, UiLanguage.Current,
                CultureInfo.CurrentUICulture, words: GameCodesCard.DateWords(L));
            bool leavingCodes = !view.Visible && CodesCard.IsKeyboardFocusWithin;
            CodesCard.Apply(view, Config.Get(CodesCardFoldedKey, false), L, CultureInfo.CurrentUICulture);
            GameShortcuts.Apply(game, UiLanguage.Current, L);
            if (leavingCodes) GameShortcuts.OnlineCodes.Focus(); // Move focus if the last code expires under the keyboard.

            _codesDeadline?.Stop();
            DateTimeOffset? next = CodesCardModel.NextChangeAt(game, last?.List, last?.ReadAt, now, staleAfter);
            if (next.HasValue && _codesWindowOnScreen && _codesDeadline != null)
            {
                _codesDeadline.Interval = CodesCardModel.WaitUntil(next.Value, now);
                _codesDeadline.Start();
            }
        }
    }
}
