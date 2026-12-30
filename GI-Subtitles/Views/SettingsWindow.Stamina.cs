using System;
using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Stamina;
using GI_Subtitles.Views.Shell;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    // Screen reading requires opt-in.
    // The card uses saved readings and refreshes twice a minute while visible.
    public partial class SettingsWindow
    {
        private DispatcherTimer _staminaCardClock;

        private void InitializeStaminaCard()
        {
            if (StaminaCard == null) return;
            StaminaCard.OpenUrl += OpenUrlInBrowser;
            StaminaCard.ReadChanged += on =>
            {
                StaminaSettings.Enabled = on;
                Logger.Log.Info($"Stamina reading from the screen turned {(on ? "on" : "off")} on Start.");
            };
            StaminaCard.NoticeChanged += on => StaminaSettings.Notice = on;
            StaminaSettings.Changed += RefreshStaminaCard;
            UiLanguage.Changed += OnStaminaLanguageChanged;

            _staminaCardClock = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = StaminaCardModel.RefreshEvery };
            _staminaCardClock.Tick += (_, __) => ApplyStaminaCard();
            IsVisibleChanged += (_, __) => OnStaminaWindowShown();
            StateChanged += (_, __) => OnStaminaWindowShown();
            Loaded += (_, __) => OnStaminaWindowShown();
            Closed += (_, __) =>
            {
                _staminaCardClock.Stop();
                StaminaSettings.Changed -= RefreshStaminaCard;
                UiLanguage.Changed -= OnStaminaLanguageChanged;
            };
        }

        private void OnStaminaLanguageChanged(object sender, EventArgs e) => RefreshStaminaCard();

        private void OnStaminaWindowShown()
        {
            bool onScreen = IsVisible && WindowState != WindowState.Minimized;
            if (onScreen)
            {
                ApplyStaminaCard();
                _staminaCardClock?.Start();
            }
            else
            {
                _staminaCardClock?.Stop();
            }
        }

        public void RefreshStaminaCard()
        {
            if (Dispatcher.HasShutdownStarted) return;
            // Worker updates use BeginInvoke so dispatcher shutdown cannot throw.
            if (!Dispatcher.CheckAccess()) Dispatcher.BeginInvoke(new Action(ApplyStaminaCard));
            else ApplyStaminaCard();
        }

        private void ApplyStaminaCard()
        {
            if (StaminaCard == null) return;
            GameManifest game = GameRegistry.Current.Find(Config.Get("Game", "Genshin"));
            StaminaCard.Apply(StaminaCardModel.Build(game, StaminaSettings.Enabled, StaminaSettings.Notice, StaminaSettings.NoticeLead,
                StaminaSettings.LoadReading(game?.Id), StaminaSettings.LoadSeen(game?.Id), DateTimeOffset.UtcNow, UiLanguage.Current, L,
                CultureInfo.CurrentUICulture));
        }
    }
}
