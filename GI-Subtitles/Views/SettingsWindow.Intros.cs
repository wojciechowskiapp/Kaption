using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Threading;
using GI_Subtitles.Services.Study;
using GI_Subtitles.Views.Shell;

namespace GI_Subtitles.Views;

/// <summary>
/// The first-visit cards, each for one visit and never again. A visit ends when the window hides: Kaption lives in the
/// tray for days, so a run of the app says nothing. A card comes only when its page opens, never when the window is
/// activated: the player's click back into Kaption would then land on a button that has just moved.
/// </summary>
public partial class SettingsWindow
{
    private const int IntroLineLength = 60;
    private readonly DispatcherTimer _introClock = new() { Interval = TimeSpan.FromSeconds(3) };
    private bool _learnIntro, _charactersIntro, _lessonBadge;

    private void InitializeIntros()
    {
        _introClock.Tick += (_, _) => MarkIntrosSeen();
        NavTabs.SelectionChanged += (_, e) => { if (e.OriginalSource == NavTabs) OpenIntros(); };
        IsVisibleChanged += (_, _) =>
        {
            EndIntroVisit();
            if (IsVisible) OpenIntros();
        };
        StateChanged += (_, _) => RestartIntroClock();
        CharactersPage.IntroPlaced += RestartIntroClock;
        void LanguageChanged(object sender, EventArgs e) => CharactersPage.ShowShortcut(((ICharacterPageHost)this).QuickTranslateShortcut);
        UiLanguage.Changed += LanguageChanged;
        Closed += (_, _) =>
        {
            _introClock.Stop();
            UiLanguage.Changed -= LanguageChanged;
        };
        LearnIntro.Action.Click += async (_, _) => await OpenLastGameAsync();
        LearnIntro.Dismiss.Click += (_, _) => EndLearnIntro("closed");
        CharactersPage.Intro.Dismiss.Click += (_, _) => EndCharactersIntro("closed");
    }

    /// <summary>A page was opened, or the window was: the only moment a card may come.</summary>
    private void OpenIntros()
    {
        if (LearnTab.IsSelected && Study.HasLesson)
        {
            _learnIntro |= !IntroMemory.Seen(IntroMemory.Learn);
            RefreshLastGame();
        }
        if (CharactersTab.IsSelected)
        {
            // Whoever leaves a running game for this page wants a build, not a tip. Not known yet counts as running.
            _charactersIntro = IsGameRunning?.Invoke() == false && (_charactersIntro || !IntroMemory.Seen(IntroMemory.Characters));
            CharactersPage.ShowIntro(_charactersIntro ? ((ICharacterPageHost)this).QuickTranslateShortcut : null);
        }
        RefreshLessonBadge();
        RestartIntroClock();
    }

    private static bool IsGoodSample(StudyLine line) => !string.IsNullOrWhiteSpace(line.Speaker)
        && line.En.Length <= IntroLineLength && line.Pl.Length <= IntroLineLength && !(line.Speaker + line.En + line.Pl).Contains('{');

    internal void EndIntroVisit()
    {
        _learnIntro = _charactersIntro = false;
        RefreshLastGame();
        CharactersPage.ShowIntro(null);
        ShowLessonBadge(false);
        RestartIntroClock();
    }

    private void EndLearnIntro(string why)
    {
        IntroMemory.Add(IntroMemory.Learn, why);
        _learnIntro = false;
        RefreshLastGame();
        RestartIntroClock();
    }

    /// <summary>The × on the card, or a guide opened over the game: nothing left to tell.</summary>
    internal void EndCharactersIntro(string why)
    {
        IntroMemory.Add(IntroMemory.Characters, why);
        _charactersIntro = false;
        CharactersPage.ShowIntro(null);
    }

    /// <summary>After every look at the game (MainWindow, 1.5 s): a lesson has appeared, or it was another player's.</summary>
    internal void OnLessonWatched()
    {
        if (_learnIntro && !Study.HasLesson) RefreshLastGame();
        if (IsVisible) RefreshLessonBadge();
    }

    /// <summary>The "1" on Learn: during one visit only, ever.</summary>
    internal void RefreshLessonBadge()
    {
        bool ready = Study.HasLesson;
        // On the page the lesson is in sight: the badge has nothing left to say.
        if (ready && LearnTab.IsSelected) IntroMemory.Add(IntroMemory.LessonBadge, "Learn opened");
        ShowLessonBadge(ready && !LearnTab.IsSelected && (_lessonBadge || !IntroMemory.Seen(IntroMemory.LessonBadge)));
    }

    private void ShowLessonBadge(bool show)
    {
        if (show == _lessonBadge) return;
        _lessonBadge = show;
        NavRail.SetBadge(LearnTab, show ? "1" : null);
        if (show) LearnTab.SetResourceReference(AutomationProperties.ItemStatusProperty, "LearnLessonReady");
        else LearnTab.ClearValue(AutomationProperties.ItemStatusProperty);
        RestartIntroClock();
    }

    private void RestartIntroClock()
    {
        _introClock.Stop();
        if (IsVisible && WindowState != WindowState.Minimized && IntrosOnScreen().Any(id => !IntroMemory.Seen(id))) _introClock.Start();
    }

    private IEnumerable<string> IntrosOnScreen()
    {
        if (_lessonBadge) yield return IntroMemory.LessonBadge;
        if (_learnIntro && LearnTab.IsSelected) yield return IntroMemory.Learn;
        if (CharactersTab.IsSelected && CharactersPage.IntroUp) yield return IntroMemory.Characters;
    }

    /// <summary>Three seconds on screen, so a page flicked past keeps its card. What is up stays for this visit.</summary>
    internal void MarkIntrosSeen()
    {
        _introClock.Stop();
        foreach (string id in IntrosOnScreen()) IntroMemory.Add(id, "seen");
    }
}
