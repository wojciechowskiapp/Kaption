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
    /// The privacy question: what Kaption may send, one switch per choice, all off until the player turns one on. Asked
    /// once (<see cref="CrashConsent.QuestionOwed"/>, <see cref="UsageConsent.QuestionOwed"/>) from the main window
    /// (SettingsWindow.PcCheck.cs), with a row for each choice still owed. Save answers every row; closing answers nothing
    /// and the old answer stands.
    /// </summary>
    public partial class PrivacyQuestionWindow : Window
    {
        public const string CrashChoice = "crash-reports", UsageChoice = "usage-counts";

        /// <summary>One row: a choice, its words and its switch.</summary>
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
        private bool _saved;

        public IReadOnlyList<Choice> Rows { get; }

        public PrivacyQuestionWindow(CrashConsent crash, UsageConsent usage)
        {
            _crash = crash;
            _usage = usage;
            InitializeComponent();
            Rows = BuildChoices(L, crash.QuestionOwed, usage.QuestionOwed);
            ApplyTexts(FindName, Rows, askingAgain: Row(CrashChoice) != null && crash.AnsweredTextVersion > 0, L);
        }

        private Choice Row(string id) => Rows.FirstOrDefault(r => r.Id == id);

        private static string L(string key, string fallback) => Application.Current?.TryFindResource(key) as string ?? fallback;

        /// <summary>The rows still owed, every switch off (a ticked box is no consent).</summary>
        public static IReadOnlyList<Choice> BuildChoices(Func<string, string, string> L, bool crash = true, bool usage = true) => new[]
        {
            !crash ? null : new Choice(CrashChoice, L("CrashReporting_Setting_Label", "Send crash reports"),
                L("CrashReporting_Setting_Description", "If something breaks, Kaption sends us the error, the app and Windows versions, and what your PC has: memory, processor, graphics card and how fast it reads the game's text. A report may hold a line of game text Kaption was reading. If reading is too slow on this PC, Kaption tells us that too, at most once a day. It carries a random install ID we can match to your device, but never your email or a screen image.")),
            !usage ? null : new Choice(UsageChoice, L("UsageCounts_Setting_Label", "Send usage counts"),
                L("UsageCounts_Setting_Description", "Only numbers: which game you play and at what hours, how long subtitles run and how many lines they show, what you use and have switched on in Kaption, the app's language, how updates and the first setup go, what fails, whether your graphics card or processor reads the text and how fast, and about how much memory and how many cores your PC has. Nothing from your screen. They go into daily totals that don't show who sent them.")),
        }.Where(row => row != null).ToList();

        /// <summary>Fills the window's words and rows (the render tests call this on the loose XAML).</summary>
        public static void ApplyTexts(Func<string, object> find, IReadOnlyList<Choice> rows, bool askingAgain, Func<string, string, string> L)
        {
            if (find("TitleText") is TextBlock title) title.Text = L("Privacy_Question_Title", "What Kaption may send");
            if (find("LeadText") is TextBlock lead)
                lead.Text = askingAgain
                    ? L("Privacy_Question_Lead_Again", "Crash reports now say a bit more about your PC, so we're asking again. Switch on what you're happy to send. If you close this window, nothing changes. You can change this any time under Help › Privacy.")
                    : L("Privacy_Question_Lead_First", "Choose what Kaption may send us. Nothing is sent unless you switch it on. You can change this any time under Help › Privacy.");
            if (find("Choices") is ItemsControl list) list.ItemsSource = rows;
            if (find("SaveButton") is Button save) save.Content = L("Privacy_Question_Save", "Save");
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (Row(CrashChoice) is { } crash) _crash.Answer(crash.On, "privacy question");
                if (Row(UsageChoice) is { } usage) _usage.Answer(usage.On, "privacy question");
                _saved = true;
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Privacy question: saving failed: {ex.Message}");
            }
            Close();
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();

        protected override void OnClosed(EventArgs e)
        {
            // Closed without saving: asked once, the earlier answer stands.
            if (!_saved)
            {
                try
                {
                    if (Row(CrashChoice) != null) _crash.QuestionClosed();
                    if (Row(UsageChoice) != null) _usage.QuestionClosed();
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
