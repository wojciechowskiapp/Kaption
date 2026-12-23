using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using GI_Subtitles.Common;
using GI_Subtitles.Services.Observability;

namespace GI_Subtitles.Views
{
    /// <summary>
    /// The privacy question: what Kaption may send, one switch per choice, all off until the player turns one on. Asked
    /// once (<see cref="CrashConsent.QuestionOwed"/>) from the main window (SettingsWindow.PcCheck.cs). Save answers every
    /// row; closing answers nothing and the old answer stands.
    /// </summary>
    public partial class PrivacyQuestionWindow : Window
    {
        public const string CrashChoice = "crash-reports";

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

        private readonly CrashConsent _consent;
        private bool _saved;

        public IReadOnlyList<Choice> Rows { get; }

        public PrivacyQuestionWindow(CrashConsent consent)
        {
            _consent = consent;
            InitializeComponent();
            Rows = BuildChoices(L);
            ApplyTexts(FindName, Rows, askingAgain: consent.AnsweredTextVersion > 0, L);
        }

        private static string L(string key, string fallback) => Application.Current?.TryFindResource(key) as string ?? fallback;

        /// <summary>The rows, every switch off (a ticked box is no consent). The next stream adds its row here.</summary>
        public static IReadOnlyList<Choice> BuildChoices(Func<string, string, string> L) => new[]
        {
            new Choice(CrashChoice, L("CrashReporting_Setting_Label", "Send crash reports"),
                L("CrashReporting_Setting_Description", "If something breaks, Kaption sends us the error, the app and Windows versions, and what your PC has: memory, processor, graphics card and how fast it reads the game's text. A report may hold a line of game text Kaption was reading. If reading is too slow on this PC, Kaption tells us that too, at most once a day. It carries a random install ID we can match to your device, but never your email or a screen image.")),
        };

        /// <summary>Fills the window's words and rows (the render tests call this on the loose XAML).</summary>
        public static void ApplyTexts(Func<string, object> find, IReadOnlyList<Choice> rows, bool askingAgain, Func<string, string, string> L)
        {
            if (find("TitleText") is TextBlock title) title.Text = L("Privacy_Question_Title", "What Kaption may send");
            if (find("LeadText") is TextBlock lead)
                lead.Text = askingAgain
                    ? L("Privacy_Question_Lead_Again", "Crash reports now say a bit more about your PC, so we're asking again. Switch on what you're happy to send. If you close this window, your earlier answer stays. You can change this any time under Help › Privacy.")
                    : L("Privacy_Question_Lead_First", "Choose what Kaption may send us. Nothing is sent unless you switch it on. You can change this any time under Help › Privacy.");
            if (find("Choices") is ItemsControl list) list.ItemsSource = rows;
            if (find("SaveButton") is Button save) save.Content = L("Privacy_Question_Save", "Save");
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _consent.Answer(Rows.First(r => r.Id == CrashChoice).On, "privacy question");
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
                try { _consent.QuestionClosed(); }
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
