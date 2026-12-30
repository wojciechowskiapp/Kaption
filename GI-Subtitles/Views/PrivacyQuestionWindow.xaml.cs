using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using GI_Subtitles.Common;
using GI_Subtitles.Services.Observability;
using GI_Subtitles.Services.Usage;

namespace GI_Subtitles.Views
{
    /// <summary>
    /// The privacy question: what Kaption may send, one switch per choice. Crash reports and usage counts are off until the
    /// player turns them on. Play statistics are on, and this line is how the player learns of them (PlayStatsNotice). Asked
    /// once (<see cref="CrashConsent.QuestionOwed"/>, <see cref="UsageConsent.QuestionOwed"/>) from the main window
    /// (SettingsWindow.PcCheck.cs), with a row for each choice still owed. Save answers every row; closing answers nothing
    /// and the old answer stands.
    /// </summary>
    public partial class PrivacyQuestionWindow : Window
    {
        public const string CrashChoice = "crash-reports", UsageChoice = "usage-counts", PlayChoice = "play-stats";

        public sealed class Choice : INotifyPropertyChanged
        {
            private bool _on;
            public Choice(string id, string title, string body) { Id = id; Title = title; Body = body; }
            public string Id { get; }
            public string Title { get; }
            public string Body { get; }
            public bool On
            {
                get => _on;
                set { if (_on == value) return; _on = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(On))); }
            }
            public event PropertyChangedEventHandler PropertyChanged;
        }

        private readonly CrashConsent _crash;
        private readonly UsageConsent _usage;
        private readonly PlayStatsNotice _play;
        private bool _tried;

        public IReadOnlyList<Choice> Rows { get; }

        /// <param name="play">Null when the play statistics need no line here.</param>
        internal PrivacyQuestionWindow(CrashConsent crash, UsageConsent usage, PlayStatsNotice play)
        {
            _play = play;
            _crash = crash;
            _usage = usage;
            InitializeComponent();
            Rows = BuildChoices(L, crash.QuestionOwed, usage.QuestionOwed, play != null);
            ApplyTexts(FindName, Rows, askingAgain: Row(CrashChoice) != null && crash.AnsweredTextVersion > 0, L);
        }

        private Choice Row(string id) => Rows.FirstOrDefault(r => r.Id == id);

        private static string L(string key, string fallback) => Application.Current?.TryFindResource(key) as string ?? fallback;

        /// <summary>The rows still owed. A ticked box is no consent, so what needs one starts off. What is on comes first, seen without scrolling.</summary>
        public static IReadOnlyList<Choice> BuildChoices(Func<string, string, string> L, bool crash = true, bool usage = true, bool play = true) => new[]
        {
            !play ? null : new Choice(PlayChoice, L("Chat_Track", "Play statistics on my account"),
                L("PlayStats_Question_Body", "Your account page gets only numbers for each day and game, never the text you read: time with subtitles, lines, quick translations, the hours you play and which characters spoke.")) { On = true },
            !crash ? null : new Choice(CrashChoice, L("CrashReporting_Setting_Label", "Send error and performance reports"),
                L("CrashReporting_Setting_Description", "If something breaks, Kaption sends us the error, the app and Windows versions, and what your PC has: memory, processor, graphics card and how fast it reads the game's text. An error report may hold a line of game text Kaption was reading. Kaption also sends a short report each time you use it and we keep it with your account for 30 days: your PC, the game, how fast and how well it read, your Kaption settings and its latest warnings. When you write to us, we can then see what went wrong. Reports never hold your email or a picture of your screen.")),
            !usage ? null : new Choice(UsageChoice, L("UsageCounts_Setting_Label", "Send usage counts"),
                L("UsageCounts_Setting_Description", "Only numbers: which game you play, how long subtitles run and how many lines they show, what you use and have switched on in Kaption, the app's language, how updates and the first setup go, what fails, whether your graphics card or processor reads the text and how fast, and about how much memory and how many cores your PC has. Nothing from your screen. They go into daily totals that don't show who sent them.")),
        }.Where(row => row != null).ToList();

        public static void ApplyTexts(Func<string, object> find, IReadOnlyList<Choice> rows, bool askingAgain, Func<string, string, string> L)
        {
            if (find("TitleText") is TextBlock title) title.Text = L("Privacy_Question_Title", "What Kaption may send");
            if (find("LeadText") is TextBlock lead)
                lead.Text = string.Join(" ", new[]
                {
                    askingAgain ? L("Privacy_Question_Lead_Again", "Kaption's reports now also say how reading went, so we can help when you write to us. That's why we're asking again. Switch on what you're happy to send. If you close this window, your earlier answers stand.")
                    : rows.Any(r => r.Id != PlayChoice) ? L("Privacy_Question_Lead_First", "Choose what Kaption may send us. Error and performance reports and usage counts are sent only if you switch them on.")
                    : null,
                    rows.Any(r => r.Id == PlayChoice) ? L("Privacy_Question_Lead_Play", "Play statistics are new and already on. Switch them off here if you don't want them.") : null,
                    L("Privacy_Question_Lead_Change", "You can change this any time under More › Help › Privacy."),
                }.Where(sentence => sentence != null));
            if (find("Choices") is ItemsControl list) list.ItemsSource = rows;
            if (find("SaveButton") is Button save) save.Content = L("Privacy_Question_Save", "Save");
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            _tried = true;
            try
            {
                // First, as the only one that is on unless this answer arrives.
                if (Row(PlayChoice) is { } play) _play.Answer(play.On);
                if (Row(CrashChoice) is { } crash) _crash.Answer(crash.On, "privacy question");
                if (Row(UsageChoice) is { } usage) _usage.Answer(usage.On, "privacy question");
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Privacy question: saving failed: {ex.Message}");
                ErrorText.Visibility = Visibility.Visible;
                return;
            }
            Close();
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();

        protected override void OnClosed(EventArgs e)
        {
            // Closed without an answer: asked once, the earlier one stands. After a failed save it is asked again.
            if (!_tried)
            {
                try
                {
                    if (Row(CrashChoice) != null) _crash.QuestionClosed();
                    if (Row(UsageChoice) != null) _usage.QuestionClosed();
                    if (Row(PlayChoice) != null) _play.Shown("privacy question, closed");
                }
                catch (Exception ex) { Logger.Log.Warn($"Privacy question: closing failed: {ex.Message}"); }
            }
            base.OnClosed(e);
        }

        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape) Close();
        }

        private void Border_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed && !(e.OriginalSource is CheckBox) && !(e.OriginalSource is Button))
            {
                try { DragMove(); } catch (InvalidOperationException) { }
            }
        }
    }
}
