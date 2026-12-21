using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using GI_Subtitles.Core.Settings;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Translation;
using GI_Subtitles.Views.Shell;

namespace GI_Subtitles.Views;

public partial class SettingsWindow
{
    private void InitializeLearnPage()
    {
        ISettingsStore settings = ConfigSettingsStore.Instance;
        InitializeLearnWords(settings);
        var minutes = LearnPlan.Duration(settings.Get(LearnPlan.MinutesKey, 20));
        (minutes == 40 ? Learn40 : minutes == 30 ? Learn30 : Learn20).IsChecked = true;
        LearnCourse.SelectedValue = LearnPlan.Preference(settings.Get(LearnPlan.TrackKey, "auto"));

        LearnPlan Plan()
        {
            string track = LearnCourse.SelectedValue as string;
            var recent = track == "auto" ? (Application.Current?.MainWindow as MainWindow)?.LastShownLine.Snapshot() : null;
            return new LearnPlan(track, minutes, settings.Get("Game", "Genshin"), recent, DateTime.UtcNow);
        }

        void Preview(LearnPlan plan = null)
        {
            if (!LearnTab.IsSelected) return;
            var preview = plan ?? Plan();
            LearnAutoHint.Visibility = LearnCourse.SelectedValue is "auto" ? Visibility.Visible : Visibility.Collapsed;
            var game = GameRegistry.Current.FindByWireId(preview.Track);
            LearnName.SetResourceReference(TextBlock.TextProperty,
                game == null ? "LearnTrack_" + preview.Track : "Game_" + game.GameId);
            LearnSummary.Text = preview.Topic == "general" ? L("LearnTime" + minutes, minutes + " min")
                : FormatL("LearnPlanLabel", "{0} min · {1}", minutes, L("LearnTopic_" + preview.Topic, ""));
        }

        void SetDuration(object sender, RoutedEventArgs args)
        {
            minutes = sender == Learn40 ? 40 : sender == Learn30 ? 30 : 20;
            settings.Set(LearnPlan.MinutesKey, minutes);
            Preview();
        }

        Learn20.Checked += SetDuration;
        Learn30.Checked += SetDuration;
        Learn40.Checked += SetDuration;
        LearnCourse.SelectionChanged += (_, _) =>
        {
            settings.Set(LearnPlan.TrackKey, LearnPlan.Preference(LearnCourse.SelectedValue as string));
            Preview();
        };
        NavTabs.SelectionChanged += (_, e) => { if (e.OriginalSource == NavTabs) Preview(); };
        Activated += (_, _) => Preview();
        void LanguageChanged(object sender, EventArgs e)
        {
            Preview();
            RefreshLearnWordSelection();
        }
        UiLanguage.Changed += LanguageChanged;
        Closed += (_, _) => UiLanguage.Changed -= LanguageChanged;
        GameShortcuts.LessonUrl = () => Plan().Url(UiLanguage.Current);
        LearnStart.Click += (_, _) =>
        {
            var current = Plan();
            Preview(current);
            OpenUrlInBrowser(current.Url(UiLanguage.Current));
        };
    }

    // The loaded stack can differ from the pending language selection while a pack downloads.
    private bool _canShowLearnWords;
    private LearnWords _learnWords;
    internal LearnWords ActiveLearnWords => _canShowLearnWords ? _learnWords : null;

    private sealed class WordChoice(string term, LearnWords words, Action save)
    {
        public string Label { get; } = LearnWords.Example(term);
        public bool Selected
        {
            get => words.Selection.Contains(term);
            set
            {
                if (words.SetSelected(term, value)) save();
            }
        }
    }

    private void ApplyLearnLanguage(TranslationStackRequest stack)
    {
        _canShowLearnWords = LearnWords.Supports(stack);
        LearnWordHelp.SetResourceReference(TextBlock.TextProperty,
            _canShowLearnWords ? "LearnWordHint" : "LearnWordUnsupported");
    }

    private void InitializeLearnWords(ISettingsStore settings)
    {
        void ChangeMode()
        {
            bool enabled = LearnWordsOnly.IsChecked == true;
            _learnWords = enabled ? new LearnWords(settings.Get(LearnWords.SelectionKey, "")) : null;
            LearnPickWords.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            if (!enabled)
            {
                LearnPickWords.IsExpanded = false;
                LearnWordList.ItemsSource = null;
                LearnWordFilter.Clear();
            }
            RefreshLearnWordSelection();
        }

        void Filter()
        {
            if (_learnWords == null || !LearnPickWords.IsExpanded) return;
            string query = LearnWordFilter.Text.Trim().Replace('’', '\'');
            var choices = LearnWords.Terms
                .Where(term => LearnWords.MatchesFilter(term, query))
                .Select(term => new WordChoice(term, _learnWords, SaveSelection))
                .OrderByDescending(choice => choice.Selected).ToArray();
            LearnWordList.ItemsSource = choices;
            if (choices.Length != 0) LearnWordList.ScrollIntoView(choices[0]);
            LearnWordMissing.Visibility = choices.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        void SaveSelection()
        {
            settings.Set(LearnWords.SelectionKey, string.Join('|', _learnWords.Selection));
            RefreshLearnWordSelection();
        }

        if (settings.Get(LearnWords.ModeKey, false)) LearnWordsOnly.IsChecked = true;
        ChangeMode();
        void ChooseMode(object sender, RoutedEventArgs args)
        {
            settings.Set(LearnWords.ModeKey, sender == LearnWordsOnly);
            ChangeMode();
            if (sender == LearnWordsOnly) RevealPicker();
        }
        void RevealPicker() => LearnInGameCard.Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Loaded, () => LearnInGameCard.BringIntoView());
        LearnFullLines.Checked += ChooseMode;
        LearnWordsOnly.Checked += ChooseMode;
        LearnPickWords.Expanded += (_, _) =>
        {
            Filter();
            RevealPicker();
        };
        LearnWordFilter.TextChanged += (_, _) => Filter();
        LearnWordAll.Click += (_, _) =>
        {
            _learnWords.UseAll();
            SaveSelection();
            if (LearnWordFilter.Text.Length > 0) LearnWordFilter.Clear();
            else Filter();
        };
    }

    private void RefreshLearnWordSelection()
    {
        int count = _learnWords?.Selection.Count ?? 0;
        LearnWordAll.IsEnabled = count > 0;
        if (count == 0)
        {
            LearnPickWords.SetResourceReference(HeaderedContentControl.HeaderProperty, "LearnPickWords");
            LearnWordExample.SetResourceReference(TextBlock.TextProperty, "LearnWordExample");
            return;
        }
        LearnPickWords.Header = FormatL("LearnPickedWords", "Choose words · {0} selected", count);
        LearnWordExample.Text = LearnWords.Example(_learnWords.Selection.Last());
    }
}
