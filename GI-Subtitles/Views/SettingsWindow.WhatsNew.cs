using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Capture;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Notices;
using GI_Subtitles.Services.Notices.WhatsNew;
using GI_Subtitles.Services.Stamina;
using GI_Subtitles.Services.Startup;
using GI_Subtitles.Services.Today;
using GI_Subtitles.Services.Usage;
using GI_Subtitles.Views.Shell;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    // Release entries come from Resources/WhatsNew/entries.json.
    // Ask once per feature before enabling it.
    public partial class SettingsWindow
    {
        private readonly IWhatsNewMemory _whatsNewMemory = ConfigWhatsNewMemory.Default;
        private WhatsNewPlan _whatsNewPlan = WhatsNewPlan.None;
        private bool _whatsNewPresented, _whatsNewFresh, _syncingNoticeToggles;

        internal bool WhatsNewLeadUp => WhatsNewLeadCard != null && WhatsNewLeadCard.Visibility == Visibility.Visible && !WhatsNewLeadCard.IsList;

        /// <summary>The card tells about the play statistics, now or once Start is open. The privacy question then leaves them out.</summary>
        private bool WhatsNewTellsPlayStats => WhatsNewLeadUp && _whatsNewPlan.Rows.Any(r => PlayStatsNotice.IsEntry(r.Id));

        // A card that had rows at launch counts as the startup notice even after dismissal.
        internal bool WhatsNewLedThisStart { get; private set; }

        internal static bool WhatsNewIsFreshInstall(bool setupRanThisLaunch, bool setupCompleted, bool setupDismissed) =>
            setupRanThisLaunch || (!setupCompleted && !setupDismissed);

        internal bool WhatsNewPresentedThisRun => _whatsNewPresented;

        internal Version WhatsNewLevel => _whatsNewPlan.State == WhatsNewPlanState.Show ? _whatsNewPlan.Level : null;

        internal IReadOnlyList<string> WhatsNewTitles =>
            _whatsNewPlan.State == WhatsNewPlanState.Show ? BuildWhatsNewRows(_whatsNewPlan.Rows).Select(r => r.Title).ToList() : Array.Empty<string>();

        private void InitializeWhatsNewLead()
        {
            if (WhatsNewLeadCard == null) return;
            // New installations begin at the current release.
            // Closing a rerun of setup does not make a player new.
            _whatsNewFresh = WhatsNewIsFreshInstall(App.FirstRunOutcome != OnboardingWindow.Outcome.None,
                Config.Get("SetupCompleted", false), Config.Get("SetupDismissed", false));
            WhatsNewLeadCard.TurnOnRequested += row => AnswerWhatsNew(row, WhatsNewAnswer.On);
            WhatsNewLeadCard.NotNowRequested += row => AnswerWhatsNew(row, WhatsNewAnswer.Later);
            WhatsNewLeadCard.NeverRequested += row => AnswerWhatsNew(row, WhatsNewAnswer.Never);
            WhatsNewLeadCard.ActionRequested += RunWhatsNewAction;
            WhatsNewLeadCard.SwitchRequested += (row, on) =>
            {
                SetWhatsNewFeature(row.Entry.Feature, on, "the news list");
                WhatsNewLeadCard.SyncSwitches(WhatsNewFeatureOn);
            };
            WhatsNewLeadCard.CloseRequested += CloseWhatsNew;
            WhatsNewLeadCard.ListRequested += () => ShowWhatsNewList();
            WhatsNewLeadCard.Emptied += RetireWhatsNew;

            SyncNoticeToggles();
            ConfigWhatsNewMemory.EnabledChanged += OnNoticeSettingsChanged;
            DayNoticeSettings.Changed += OnNoticeSettingsChanged;
            StaminaSettings.Changed += OnNoticeSettingsChanged;
            // "Don't show again" on the hint card switches it off while the list may be open.
            Services.Hints.HintSettings.Changed += OnNoticeSettingsChanged;
            // Keep the Windows startup choice in sync across setup,
            // Settings, news and the tray.
            StartWithWindowsSwitch.Default.Changed += OnStartWithWindowsChanged;
            UiLanguage.Changed += OnWhatsNewLanguageChanged;
            NavTabs.SelectionChanged += OnWhatsNewTabChanged;
            IsVisibleChanged += (_, __) => MarkWhatsNewPresented();
            StateChanged += (_, __) => MarkWhatsNewPresented();
            Loaded += (_, __) => MarkWhatsNewPresented();
            StartScroller.ScrollChanged += (_, __) => MarkPlayStatsTold();
            // A window that comes forward may go on to another page at once: only what stands there afterwards was shown.
            Activated += (_, __) => Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, new Action(MarkPlayStatsTold));
            Closed += (_, __) =>
            {
                ConfigWhatsNewMemory.EnabledChanged -= OnNoticeSettingsChanged;
                DayNoticeSettings.Changed -= OnNoticeSettingsChanged;
                StaminaSettings.Changed -= OnNoticeSettingsChanged;
                Services.Hints.HintSettings.Changed -= OnNoticeSettingsChanged;
                StartWithWindowsSwitch.Default.Changed -= OnStartWithWindowsChanged;
                UiLanguage.Changed -= OnWhatsNewLanguageChanged;
            };
            PlanWhatsNewLead();
            WhatsNewLedThisStart = WhatsNewLeadUp;
        }

        private void OnWhatsNewLanguageChanged(object sender, EventArgs e)
        {
            if (WhatsNewLeadCard == null || WhatsNewLeadCard.Visibility != Visibility.Visible) return;
            if (WhatsNewLeadCard.IsList) ShowWhatsNewList(scroll: false);
            else ShowWhatsNewRows();
        }

        private void OnWhatsNewTabChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!ReferenceEquals(e.OriginalSource, NavTabs)) return;
            MarkWhatsNewPresented();
            // Back on Start with the list open: a switch flipped
            // on another page shows as it is now.
            SyncWhatsNewSwitches();
        }

        private WhatsNewInputs WhatsNewInputsNow()
        {
            GameManifest game = GameRegistry.Current.Find(Config.Get("Game", "Genshin"));
            return new WhatsNewInputs
            {
                Enabled = _whatsNewMemory.Enabled,
                SeenThrough = _whatsNewMemory.SeenThrough,
                FreshInstall = _whatsNewFresh,
                Game = game?.Id,
                Answered = feature => _whatsNewMemory.AnswerOf(feature) != null,
                FeatureOn = WhatsNewFeatureOn,
                Meets = requirement => WhatsNewMeets(requirement, game),
            };
        }

        private void PlanWhatsNewLead()
        {
            _whatsNewPlan = WhatsNewPlanner.Lead(WhatsNewCatalog.Default, WhatsNewInputsNow());
            switch (_whatsNewPlan.State)
            {
                case WhatsNewPlanState.Baseline:
                    _whatsNewMemory.SeenThrough = _whatsNewPlan.Level;
                    Logger.Log.Info($"New in Kaption: a new install starts from {_whatsNewPlan.Level}.");
                    break;
                case WhatsNewPlanState.Retire:
                    RetireWhatsNew();
                    break;
                case WhatsNewPlanState.Show:
                    ShowWhatsNewRows();
                    break;
            }
        }

        private IReadOnlyList<WhatsNewRow> BuildWhatsNewRows(IEnumerable<WhatsNewEntry> entries)
        {
            GameManifest game = GameRegistry.Current.Find(Config.Get("Game", "Genshin"));
            return WhatsNewRows.Build(entries, UiLanguage.Current == UiLanguage.Polish, WhatsNewValues(game, L, CultureInfo.CurrentUICulture), WhatsNewFeatureOn);
        }

        private void ShowWhatsNewRows()
        {
            // Rebuilding the card must not repeat answered questions.
            // Retain confirmation for features enabled here.
            bool TurnedOn(WhatsNewRow r) => r.IsAsk && r.FeatureOn && _whatsNewMemory.AnswerOf(r.Entry.Feature) == WhatsNewAnswer.On;
            var rows = BuildWhatsNewRows(_whatsNewPlan.Rows)
                .Where(r => !r.IsAsk || TurnedOn(r) || (!r.FeatureOn && _whatsNewMemory.AnswerOf(r.Entry.Feature) == null)).ToList();
            if (rows.Count == 0)
            {
                RetireWhatsNew();
                return;
            }
            var also = WhatsNewPlanner.List(WhatsNewCatalog.Default, WhatsNewInputsNow())
                .Where(e => e.Since == _whatsNewPlan.Level && e.Kind == WhatsNewKind.Info && rows.All(r => r.Entry.Id != e.Id));
            WhatsNewLeadCard.Apply(rows, list: false, L, BuildWhatsNewRows(also).Select(r => r.Title).ToList());
            foreach (WhatsNewRow row in rows.Where(TurnedOn)) WhatsNewLeadCard.MarkDone(row);
            // News takes priority over other introductions on Start.
            if (Intro25Card != null) Intro25Card.Visibility = Visibility.Collapsed;
            if (SpotlightCard != null) SpotlightCard.Visibility = Visibility.Collapsed;
            if (!_whatsNewPresented) Logger.Log.Info($"New in Kaption {_whatsNewPlan.Level}: {string.Join(", ", rows.Select(r => r.Entry.Id))}.");
            MarkWhatsNewPresented();
        }

        // Count a release only once Start is visible and restored.
        // A tray launch leaves it pending.
        private void MarkWhatsNewPresented()
        {
            // The row has its place only after the layout.
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(MarkPlayStatsTold));
            if (_whatsNewPresented || !WhatsNewLeadUp || !IsVisible || WindowState == WindowState.Minimized) return;
            if ((NavTabs?.SelectedItem as TabItem)?.Tag as string != SettingsNavigation.Home) return;
            _whatsNewPresented = true;
            _whatsNewMemory.SeenThrough = _whatsNewPlan.Level;
            Logger.Log.Info($"New in Kaption {_whatsNewPlan.Level}: on screen; later starts do not lead with it.");
        }

        // Counting starts with this, so the row itself must have been on screen, not only its page, and no other window before it.
        // A player who never scrolled to it is asked by the privacy question at a later start.
        private void MarkPlayStatsTold()
        {
            if (!PlayStatsNotice.Default.QuestionOwed || !WhatsNewTellsPlayStats || !IsActive || WindowState == WindowState.Minimized) return;
            if (WhatsNewLeadCard.IsInView(r => PlayStatsNotice.IsEntry(r.Entry.Id), StartScroller)) PlayStatsNotice.Default.Shown("New in Kaption");
        }

        private void RetireWhatsNew()
        {
            if (_whatsNewPlan.Level != null) _whatsNewMemory.SeenThrough = _whatsNewPlan.Level;
            _whatsNewPlan = WhatsNewPlan.None;
            if (WhatsNewLeadCard != null && !WhatsNewLeadCard.IsList) WhatsNewLeadCard.Apply(null, false, L);
            ShowIntro25IfNew();
        }

        private void AnswerWhatsNew(WhatsNewRow row, WhatsNewAnswer answer)
        {
            // Enable before saving the answer. An interruption in the other order
            // could suppress the question without enabling the feature.
            if (answer == WhatsNewAnswer.On) SetWhatsNewFeature(row.Entry.Feature, true, "the news card");
            _whatsNewMemory.Answer(row.Entry.Feature, answer);
            Logger.Log.Info($"New in Kaption: {row.Entry.Id} answered {answer}.");
            // Confirm only successful changes. Windows can refuse a startup entry.
            if (answer == WhatsNewAnswer.On && WhatsNewFeatureOn(row.Entry.Feature)) WhatsNewLeadCard.MarkDone(row);
            else WhatsNewLeadCard.Remove(row);
        }

        private void RunWhatsNewAction(WhatsNewRow row)
        {
            if (row.Entry.Action == WhatsNewActions.TodayCard) OnShowFarmCard?.Invoke();
            else if (WhatsNewActions.SectionOf(row.Entry.Action) is { } section) SelectTabByTag(section);
            else if (row.Entry.Action == WhatsNewActions.StartWithWindowsOff)
            {
                SetWhatsNewFeature(WhatsNewFeatures.StartWithWindows, false, "the news card");
                if (!WhatsNewFeatureOn(WhatsNewFeatures.StartWithWindows)) WhatsNewLeadCard.MarkDone(row);
            }
        }

        private void CloseWhatsNew()
        {
            if (WhatsNewLeadCard.IsList)
            {
                WhatsNewLeadCard.Apply(null, false, L);
                if (_whatsNewPlan.State == WhatsNewPlanState.Show) ShowWhatsNewRows();
                return;
            }
            Logger.Log.Info($"New in Kaption {_whatsNewPlan.Level}: closed by the player.");
            RetireWhatsNew();
        }

        private void ShowWhatsNewList(bool scroll = true)
        {
            if (WhatsNewLeadCard == null) return;
            var rows = BuildWhatsNewRows(WhatsNewPlanner.List(WhatsNewCatalog.Default, WhatsNewInputsNow()));
            WhatsNewLeadCard.Apply(rows, list: true, L);
            if (!scroll) return;
            SelectTabByTag(SettingsNavigation.Home);
            StartScroller?.ScrollToTop();
        }

        private void WhatsNewList_Click(object sender, RoutedEventArgs e) => ShowWhatsNewList();

        internal static bool WhatsNewFeatureOn(string feature) => feature switch
        {
            WhatsNewFeatures.StaminaNotice => StaminaSettings.Enabled && StaminaSettings.Notice,
            WhatsNewFeatures.StartWithWindows => StartWithWindowsSwitch.Default.IsOn,
            WhatsNewFeatures.ShowInRecordings => CaptureVisibility.ShowInRecordings,
            WhatsNewFeatures.DayNotice => DayNoticeSettings.Enabled,
            WhatsNewFeatures.InGameHints => Services.Hints.HintSettings.Enabled,
            _ => false,
        };

        private void SetWhatsNewFeature(string feature, bool on, string where)
        {
            switch (feature)
            {
                case WhatsNewFeatures.StaminaNotice:
                    // Reading stamina requires consent. Enable the notice first and reading last.
                    // Turning this offer off disables only the notice.
                    StaminaSettings.Notice = on;
                    if (on) StaminaSettings.Enabled = true;
                    break;
                case WhatsNewFeatures.StartWithWindows:
                    StartWithWindowsSwitch.Default.Set(on, where);
                    return;
                case WhatsNewFeatures.ShowInRecordings:
                    Config.Set(CaptureVisibility.ShowInRecordingsKey, on);
                    if (Application.Current?.MainWindow is MainWindow overlay) overlay.ApplyCaptureVisibility();
                    _syncingLook = true;
                    try { SyncRecordingCard(); }
                    finally { _syncingLook = false; }
                    break;
                case WhatsNewFeatures.DayNotice:
                    DayNoticeSettings.Enabled = on;
                    break;
                case WhatsNewFeatures.InGameHints:
                    Services.Hints.HintSettings.Enabled = on;
                    break;
                default:
                    return;
            }
            Logger.Log.Info($"{feature} turned {(on ? "on" : "off")} on {where}.");
        }

        internal static bool WhatsNewMeets(string requirement, GameManifest game) => requirement switch
        {
            WhatsNewRequirements.StaminaScreen => StaminaCardModel.Supports(game),
            WhatsNewRequirements.TodayCard => TodayCardSettings.HasCard(game),
            _ => false,
        };

        internal static IReadOnlyDictionary<string, string> WhatsNewValues(GameManifest game, Func<string, string, string> l, CultureInfo culture)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            if (game == null) return values;
            values["game"] = game.Name;
            if (StaminaCardModel.Supports(game))
            {
                values["stamina"] = game.Stamina.Name;
                values["staminaWhere"] = l("Stamina_Where_" + game.GameId, l("Stamina_Where_Other", "It shows beside the stamina icon in the game."));
                values["staminaLead"] = StaminaText.Duration(StaminaSettings.NoticeLead, l);
            }
            return values;
        }

        private void OnNoticeSettingsChanged()
        {
            if (Dispatcher.HasShutdownStarted) return;
            if (!Dispatcher.CheckAccess()) Dispatcher.BeginInvoke(new Action(SyncNoticeToggles));
            else SyncNoticeToggles();
        }

        private void OnStartWithWindowsChanged(bool on)
        {
            if (Dispatcher.HasShutdownStarted) return;
            if (!Dispatcher.CheckAccess()) Dispatcher.BeginInvoke(new Action(SyncStartWithWindows));
            else SyncStartWithWindows();
        }

        private void SyncStartWithWindows()
        {
            SyncAutoStartControls();
            WhatsNewLeadCard?.SyncDoneRows(WhatsNewFeatureOn);
            SyncWhatsNewSwitches();
        }

        private void SyncNoticeToggles()
        {
            _syncingNoticeToggles = true;
            try
            {
                if (WhatsNewToggle != null) WhatsNewToggle.IsChecked = _whatsNewMemory.Enabled;
                if (DayNoticeToggle != null) DayNoticeToggle.IsChecked = DayNoticeSettings.Enabled;
            }
            finally
            {
                _syncingNoticeToggles = false;
            }
            SyncWhatsNewSwitches();
        }

        private void SyncWhatsNewSwitches()
        {
            if (WhatsNewLeadCard != null && WhatsNewLeadCard.IsList && WhatsNewLeadCard.Visibility == Visibility.Visible)
                WhatsNewLeadCard.SyncSwitches(WhatsNewFeatureOn);
        }

        private void WhatsNewToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (!IsInitialized || _syncingNoticeToggles) return;
            bool on = WhatsNewToggle.IsChecked == true;
            _whatsNewMemory.Enabled = on;
            Logger.Log.Info($"New in Kaption after an update turned {(on ? "on" : "off")}.");
            // Disabling news acknowledges the pending release
            // even while Help's full list covers it.
            if (!on && _whatsNewPlan.State == WhatsNewPlanState.Show) RetireWhatsNew();
        }

        private void DayNoticeToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (!IsInitialized || _syncingNoticeToggles) return;
            SetWhatsNewFeature(WhatsNewFeatures.DayNotice, DayNoticeToggle.IsChecked == true, "Napisy");
        }
    }
}
