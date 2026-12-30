using System;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Stamina;
using GI_Subtitles.Services.Today;
using GI_Subtitles.Views.Shell;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    public partial class SettingsWindow
    {
        // Ten minutes keeps hour-based countdowns current without polling continuously.
        private static readonly TimeSpan TodayBlockRefreshEvery = TimeSpan.FromMinutes(10);

        private DispatcherTimer _todayBlockClock;
        private int _todayBlockBuild;

        private void InitializeTodayBlock()
        {
            if (TodayBlock == null) return;
            TodayBlock.OpenUrl += url =>
            {
                if (CharacterPageLink.IsSitePage(url)) OpenUrlInBrowser(url);
            };
            TodayBlock.ShowCardRequested += () => OnShowFarmCard?.Invoke();
            TodayBlock.ServerChanged += id =>
            {
                TodayCardSettings.SetServer(id);
                Logger.Log.Info($"Today card: server set to {id} on Start.");
                RefreshTodayBlock();
                RefreshFarmBlock(); // the Characters page shows the same choice
            };
            StaminaSettings.Changed += RefreshTodayBlock;
            UiLanguage.Changed += OnTodayLanguageChanged;
            _todayBlockClock = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TodayBlockRefreshEvery };
            _todayBlockClock.Tick += (_, __) => RefreshTodayBlock();
            IsVisibleChanged += (_, __) => OnTodayWindowShown();
            StateChanged += (_, __) => OnTodayWindowShown();
            Loaded += (_, __) => OnTodayWindowShown();
            Closed += (_, __) =>
            {
                _todayBlockClock.Stop();
                StaminaSettings.Changed -= RefreshTodayBlock;
                UiLanguage.Changed -= OnTodayLanguageChanged;
            };
        }

        private void OnTodayLanguageChanged(object sender, EventArgs e) => RefreshTodayBlock();

        private void OnTodayWindowShown()
        {
            if (IsVisible && WindowState != WindowState.Minimized)
            {
                RefreshTodayBlock();
                _todayBlockClock?.Start();
            }
            else
            {
                _todayBlockClock?.Stop();
            }
        }

        // Any thread can request a refresh. Older results must never overwrite newer ones.
        public void RefreshTodayBlock()
        {
            if (Dispatcher.HasShutdownStarted) return;
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(RefreshTodayBlock));
                return;
            }
            _ = ApplyTodayBlockAsync();
        }

        private async Task ApplyTodayBlockAsync()
        {
            if (TodayBlock == null) return;
            int build = ++_todayBlockBuild;
            try
            {
                GameManifest game = TodayCardSettings.ActiveGame();
                string lang = UiLanguage.Current;
                TodayCardRequest request = TodayCardRequest.Capture(game, DateTimeOffset.UtcNow);
                TodayCardModel model = TodayCardSettings.HasCard(game)
                    ? await TodayCardLoader.BuildAsync(request, lang, TodayCardSources.Live)
                    : null;
                if (build != _todayBlockBuild) return;
                // Discard the build if the game, server,
                // UID or game day changed during loading.
                if (!request.StillCurrent(TodayCardSettings.ActiveGame(), TodayCardSettings.ServerId, FarmCardSettings.Uid, DateTimeOffset.UtcNow))
                {
                    RefreshTodayBlock();
                    return;
                }
                TodayBlock.Apply(model == null ? null : new TodayCardViewModel(model, lang, L),
                    string.Format(CultureInfo.CurrentUICulture, L("TodayCard_Eyebrow_Format", "Today in {0}"), game?.Name ?? ""));
                TodayBlock.SetServers(TodayCardSettings.Servers(game, L), game?.Resets?.Server(TodayCardSettings.ServerId)?.Id);
            }
            catch (Exception ex)
            {
                // Omit an unavailable block without opening a dialog.
                Logger.Log.Warn($"Today block not built: {ex.Message}");
                if (build == _todayBlockBuild) TodayBlock.Apply(null, null);
            }
        }
    }
}
