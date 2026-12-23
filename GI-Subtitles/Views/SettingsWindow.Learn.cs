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
    /// Closed until learn.kaption.one can open these links: no card, no link, and no line is kept. To open it for
    /// everyone, make the default true; the key in Config.json opens it on one PC.
    /// </summary>
    internal const string LastGameLessonKey = "LastGameLesson";
    // Must not turn true before the privacy text (spec, section 11) and the link page of learn.kaption.one are both live.
    private const bool LastGameLessonDefault = false;
    private readonly bool _lastGameLesson = Config.Get(LastGameLessonKey, LastGameLessonDefault);

    /// <summary>The conversations of the last game: memory only, and only the player's click takes them out.</summary>
    internal StudySession Study { get; } = new();
    private enum LessonBlock { None, Language, Game }
    private LessonBlock _lessonBlock;
    private bool _openingLesson;
    internal Action<string> OpenLesson { get; set; } = OpenUrlInBrowser;

    /// <summary>The button, or why it is not there yet.</summary>
    internal void RefreshLastGame()
    {
        if (!_lastGameLesson) return;
        LearnLastGameCard.Visibility = Visibility.Visible;
        var lesson = Study.Lesson;
        LearnLastGameReady.Visibility = lesson != null ? Visibility.Visible : Visibility.Collapsed;
        LearnLastGameTitle.Visibility = lesson != null ? Visibility.Collapsed : Visibility.Visible;
        LearnLastGameInfo.Text = lesson != null
            ? FormatL("LearnLastGameInfo", "A short English lesson made from the conversations you last saw in {0}.",
                GameRegistry.Current.FindByWireId(lesson.Game)?.Name)
            : _lessonBlock switch
            {
                LessonBlock.Language => L("LearnLastGameLanguages", "For now: English in the game and Kaption's Polish subtitles"),
                LessonBlock.Game => FormatL("LearnLastGameGames", "For now, lessons work with: {0}",
                    string.Join(", ", GameRegistry.Current.Listed.Where(g => g.Desktop?.Study != null).Select(g => g.Name))),
                _ => FormatL("LearnLastGameFew", "Play with subtitles on. Lines of dialogue so far: {0} of {1}.",
                    Study.Collected.Count, StudySession.LessonLines),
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
        bool pack = _canShowLearnWords && stack.LocalPair == null;
        Study.UsePack(pack && _lastGameLesson ? stack.Game : null);
        _lessonBlock = !pack ? LessonBlock.Language
            : GameRegistry.Current.Find(stack.Game)?.Desktop?.Study == null ? LessonBlock.Game : LessonBlock.None;
        RefreshLastGame();
        ShowLearnHelp();
    }

    /// <summary>What the player will see with this choice, an example beside it, or why words cannot show.</summary>
    private void ShowLearnHelp()
    {
        LearnMode mode = _learnWords?.Mode ?? LearnMode.Full;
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
            bool enabled = mode != LearnMode.Full;
            LearnPickWords.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            if (!enabled)
            {
                LearnPickWords.IsExpanded = false;
                LearnWordList.ItemsSource = null;
                LearnWordFilter.Clear();
            }
            RefreshLearnWordSelection();
            ShowLearnHelp();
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

        LearnMode saved = LearnWords.SavedMode(settings);
        (saved switch { LearnMode.Words => LearnWordsOnly, LearnMode.Both => LearnBothLines, _ => LearnFullLines }).IsChecked = true;
        ChangeMode(saved);
        void ChooseMode(object sender, RoutedEventArgs args)
        {
            LearnMode mode = sender == LearnWordsOnly ? LearnMode.Words : sender == LearnBothLines ? LearnMode.Both : LearnMode.Full;
            LearnWords.SaveMode(settings, mode);
            ChangeMode(mode);
            if (mode != LearnMode.Full) RevealPicker();
        }
        void RevealPicker() => LearnInGameCard.Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Loaded, () => LearnInGameCard.BringIntoView());
        LearnFullLines.Checked += ChooseMode;
        LearnBothLines.Checked += ChooseMode;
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
        LearnPickWords.Header = FormatL("LearnPickedWords", "Your words · {0} picked", count);
        LearnWordExample.Text = LearnWords.Example(_learnWords.Selection.Last());
    }
}
