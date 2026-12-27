using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using GI_Subtitles.Core.Settings;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Study;
using GI_Subtitles.Services.Translation;
using GI_Subtitles.Views.Shell;
using Logger = GI_Subtitles.Common.Logger;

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
            RefreshLastGame();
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
        GameShortcuts.OpenLearn += () => SelectTabByTag(SettingsNavigation.Learn);
        LearnStart.Click += (_, _) =>
        {
            var current = Plan();
            Preview(current);
            OpenUrlInBrowser(current.Url(UiLanguage.Current));
        };
        LearnLastGame.Click += async (_, _) => await OpenLastGameAsync();
        RefreshLastGame();
    }

    /// <summary>
    /// The lesson from the last game. The key set to false in Config.json closes it on one PC: no card, no link, and no
    /// line is kept.
    /// </summary>
    internal const string LastGameLessonKey = "LastGameLesson";
    // The privacy text (spec, section 11) and the link page of learn.kaption.one have been live since 23 December 2026.
    private const bool LastGameLessonDefault = true;
    private readonly bool _lastGameLesson = Config.Get(LastGameLessonKey, LastGameLessonDefault);

    /// <summary>The conversations of the last game: memory only, and only the player's click takes them out.</summary>
    internal StudySession Study { get; } = new();
    private enum LessonBlock { None, OwnFiles, TwoLanguages, Language, Game }
    private LessonBlock _lessonBlock;
    private bool _openingLesson;
    internal Action<string> OpenLesson { get; set; } = OpenUrlInBrowser;

    /// <summary>The button, or why it is not there yet.</summary>
    internal void RefreshLastGame()
    {
        if (!_lastGameLesson) return;
        var lesson = Study.Lesson;
        // One button for one lesson: the first-visit card stands in for the ordinary one.
        _learnIntro &= lesson != null;
        LearnIntro.ShowLine(_learnIntro ? lesson.Lines.LastOrDefault(IsGoodSample) : null); // this lesson's, not the first one's
        LearnIntro.Visibility = _learnIntro ? Visibility.Visible : Visibility.Collapsed;
        LearnLastGameCard.Visibility = _learnIntro ? Visibility.Collapsed : Visibility.Visible;
        LearnLastGameReady.Visibility = lesson != null ? Visibility.Visible : Visibility.Collapsed;
        // One button stands out: the lesson from the game when there is one, the course otherwise.
        LearnStart.SetResourceReference(StyleProperty, lesson != null ? "SecondaryButton" : "PrimaryHeroButton");
        LearnLastGameTitle.Visibility = lesson != null ? Visibility.Collapsed : Visibility.Visible;
        LearnLastGameInfo.Text = lesson != null
            ? FormatL("LearnLastGameInfo", "A short English lesson made from the conversations you last saw in {0}.",
                GameRegistry.Current.FindByWireId(lesson.Game)?.Name)
            : _lessonBlock switch
            {
                LessonBlock.OwnFiles => L("LearnLastGameOwnFiles", "Lessons are made from Kaption's subtitles, and you're using your own files."),
                LessonBlock.TwoLanguages => L("LearnLastGameTwo", "Lessons work with one subtitle language, and you have two on."),
                LessonBlock.Language => L("LearnLastGameLanguages", "Lessons need English text in the game and Kaption's Polish subtitles."),
                LessonBlock.Game => FormatL("LearnLastGameGames", "Lessons work with {0}.",
                    string.Join(", ", GameRegistry.Current.Listed.Where(g => g.Desktop?.Study != null).Select(g => g.Name))),
                _ when !Study.TooShort => FormatL("LearnLastGameNone",
                    "Play with subtitles on. Once you have seen {0} lines of dialogue, a short English lesson made from them will be here.", StudySession.LessonLines),
                _ => L("LearnLastGameFew", "Not enough dialogue for a lesson yet. Play a bit longer and the lesson will show up by itself.")
                    + (Study.Collected.Count == 0 ? "" : "\n" + FormatL("LearnLastGameCount", "Lines from conversations: {0} of {1}",
                        Study.Collected.Count, StudySession.LessonLines)),
            };
    }

    private async Task OpenLastGameAsync()
    {
        if (_openingLesson || Study.Lesson is not { } lesson) return;
        _openingLesson = true;
        try
        {
            string language = UiLanguage.Current;
            // Packing a long evening takes a moment, and a game may be running beside this window.
            OpenLesson(await Task.Run(() => StudyHandoff.Serve(StudyLink.Url(lesson, language)) ?? StudyLink.Url(lesson, language, brief: true)));
            IntroMemory.Add(IntroMemory.LessonBadge, "used");
            EndLearnIntro("used");
        }
        catch (Exception ex)
        {
            Logger.Log.Error($"Lesson from the last game did not open: {ex.GetType().Name}");
        }
        finally { _openingLesson = false; }
    }

    // The loaded stack can differ from the pending language selection while a pack downloads.
    private bool _canShowLearnWords;
    private LearnWords _learnWords;
    private string _learnBlockedBy;
    internal LearnWords ActiveLearnWords => _canShowLearnWords && _learnWords is { Mode: not LearnMode.Full } ? _learnWords : null;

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

    internal void ApplyLearnLanguage(TranslationStackRequest stack)
    {
        _canShowLearnWords = LearnWords.Supports(stack);
        _learnBlockedBy = _canShowLearnWords ? null
            : stack.Source == "EN" && stack.Target == "PL" ? "LearnWordTwoLanguages" : "LearnWordUnsupported";
        // The player's own subtitle files are theirs: a lesson takes Kaption's pack only.
        _lessonBlock = stack.LocalPair != null ? LessonBlock.OwnFiles
            : _learnBlockedBy == "LearnWordTwoLanguages" ? LessonBlock.TwoLanguages
            : !_canShowLearnWords ? LessonBlock.Language
            : GameRegistry.Current.Find(stack.Game)?.Desktop?.Study == null ? LessonBlock.Game : LessonBlock.None;
        Study.UsePack(_lessonBlock == LessonBlock.None && _lastGameLesson ? stack.Game : null);
        RefreshLastGame();
        ShowLearnChoice();
    }

    /// <summary>What the player will see with this choice, or why words cannot show. The saved choice stays either way.</summary>
    private void ShowLearnChoice()
    {
        LearnMode mode = _learnWords?.Mode ?? LearnMode.Full;
        LearnBothLines.IsEnabled = LearnWordsOnly.IsEnabled = _learnBlockedBy == null;
        LearnPickWords.Visibility = _learnBlockedBy == null && mode != LearnMode.Full ? Visibility.Visible : Visibility.Collapsed;
        LearnWordHelp.SetResourceReference(TextBlock.TextProperty, _learnBlockedBy ?? mode switch
        {
            LearnMode.Words => "LearnWordHint",
            LearnMode.Both => "LearnBothHint",
            _ => "LearnFullHint",
        });
        LearnWordExample.Visibility = _learnBlockedBy == null && mode != LearnMode.Full ? Visibility.Visible : Visibility.Collapsed;
    }

    private void InitializeLearnWords(ISettingsStore settings)
    {
        _learnWords = new LearnWords(settings.Get(LearnWords.SelectionKey, ""));

        void ChangeMode(LearnMode mode)
        {
            _learnWords.Mode = mode;
            if (mode == LearnMode.Full)
            {
                LearnPickWords.IsExpanded = false;
                LearnWordList.ItemsSource = null;
                LearnWordFilter.Clear();
            }
            // Ticks inside a closed list look lost.
            else if (_learnWords.Selection.Count > 0) LearnPickWords.IsExpanded = true;
            RefreshLearnWordSelection();
            ShowLearnChoice();
            if (IsLoaded) UpdateDashboardStatus(); // Start says "words only"
        }

        void Filter()
        {
            if (!LearnPickWords.IsExpanded) return;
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

        void ChooseMode(object sender, RoutedEventArgs args)
        {
            LearnMode mode = sender == LearnWordsOnly ? LearnMode.Words : sender == LearnBothLines ? LearnMode.Both : LearnMode.Full;
            LearnWords.SaveMode(settings, mode);
            ChangeMode(mode);
            if (mode != LearnMode.Full) RevealPicker();
        }
        void RevealPicker() => LearnInGameCard.Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Loaded, () => LearnInGameCard.BringIntoView());
        LearnPickWords.Expanded += (_, _) =>
        {
            Filter();
            RevealPicker();
        };
        LearnMode saved = LearnWords.SavedMode(settings);
        (saved switch { LearnMode.Words => LearnWordsOnly, LearnMode.Both => LearnBothLines, _ => LearnFullLines }).IsChecked = true;
        ChangeMode(saved);
        LearnFullLines.Checked += ChooseMode;
        LearnBothLines.Checked += ChooseMode;
        LearnWordsOnly.Checked += ChooseMode;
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
        LearnPickWords.Header = FormatL("LearnPickedWords", "Your words · {0} picked", count);
        LearnWordExample.Text = LearnWords.Example(_learnWords.Selection.Last());
    }
}
