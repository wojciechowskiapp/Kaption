using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using GI_Subtitles.Services.Community;
using GI_Subtitles.Core.Monitors;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    // Apply fixes locally at once and queue eligible suggestions
    // without waiting for the network.
    public partial class SuggestFixWindow : Window
    {
        // The server cap is binding. Three times the English length plus 40 is only a warning.
        public const int MaxFixLength = SuggestionRules.MaxLength;
        public const int MaxNoteLength = 300;

        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);

        internal enum FixDecision
        {
            Unchanged,
            // Removing a personal fix sends nothing to the server.
            Revert,
            Save,
        }

        private readonly ShownLine[] _lines;
        private int _index;
        private readonly TranslationLayers _layers;
        private readonly SuggestionSubmitter _submitter;
        private readonly string _accountId;
        private readonly IntPtr _returnFocusTo;
        private string _shown;
        private string _shared;
        private bool _saving;
        private bool _keepFocus;
        private double _openingHeight = double.PositiveInfinity;

        // Return focus to the game that received the hotkey.
        public SuggestFixWindow(ShownLine line, TranslationLayers layers, SuggestionSubmitter submitter, IntPtr returnFocusTo)
            : this([line], layers, submitter, returnFocusTo) { }

        internal SuggestFixWindow(ShownLine[] lines, TranslationLayers layers, SuggestionSubmitter submitter, IntPtr returnFocusTo)
        {
            InitializeComponent();
            _lines = lines;
            _layers = layers ?? throw new ArgumentNullException(nameof(layers));
            _submitter = submitter;
            _accountId = submitter?.Author ?? "";
            _returnFocusTo = returnFocusTo;
            FixBox.MaxLength = MaxFixLength;
            NoteBox.MaxLength = MaxNoteLength;
            if (lines.Length > 1) HistoryBar.Visibility = Visibility.Visible;
            ShowLine(lines.Length - 1);

            SourceInitialized += (s, e) =>
            {
                FitEditor();
                LocationChanged += (_, _) => FitEditor();
                DpiChanged += (_, e) => FitEditor(e.NewDpi.DpiScaleY);
                // Shown over the game: keep it out of the dialogue capture.
                try { MainWindow.TryExcludeFromCapture(new WindowInteropHelper(this).Handle); }
                catch (Exception ex) { Logger.Log.Warn($"Fix window capture exclusion: {ex.Message}"); }
            };
            Loaded += (s, e) =>
            {
                // A longer line must not grow the centered
                // window past the bottom of the display.
                _openingHeight = ActualHeight;
                FitEditor();
                // A short line can bring a partly off-screen
                // editor back into view without a move.
                SizeChanged += (_, change) =>
                {
                    if (change.NewSize.Height < change.PreviousSize.Height) FitEditor();
                };
                FixBox.Focus();
                FixBox.CaretIndex = FixBox.Text.Length;
            };
            Closed += (s, e) => ReturnFocus();
        }

        internal ShownLine Line => _lines[_index];

        private void FitEditor(double? scale = null)
        {
            var handle = new WindowInteropHelper(this).Handle;
            if (handle == IntPtr.Zero) return;
            var area = Screen.FromHandle(handle).WorkingArea;
            double dpi = scale ?? System.Windows.Media.VisualTreeHelper.GetDpi(this).DpiScaleY;
            // Before Loaded, WPF has yet to center the editor.
            // Afterwards both positions are screen pixels.
            double top = IsLoaded ? PointToScreen(new Point()).Y : area.Top;
            MaxHeight = HeightLimit(area, top, dpi, ActualHeight, _openingHeight);
        }

        internal static double HeightLimit(System.Drawing.Rectangle area, double top, double dpi, double current, double opening)
        {
            // Limit growth without shrinking under the pointer
            // if the player drags part of the window off screen.
            double room = Math.Max(current, (area.Bottom - top) / dpi);
            return Math.Min(opening, Math.Min(room, area.Height / dpi));
        }

        private void ShowLine(int index)
        {
            _index = index;
            var line = Line;
            // A fix may have been saved or removed since this subtitle was on screen.
            string pack = string.IsNullOrEmpty(line.PackPl) ? line.Pl ?? "" : line.PackPl;
            _shown = _layers.Resolve(line.EnKey, pack) ?? "";
            _shared = _layers.ResolveShared(line.EnKey, pack) ?? "";
            SpeakerText.Text = line.Speaker?.Trim() ?? "";
            SpeakerText.Visibility = SpeakerText.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            EnglishText.Text = line.EnKey ?? "";
            CurrentText.Text = _shown;
            SendHint.SetResourceReference(TextBlock.TextProperty, HintKey(_layers.WireGame, _layers.Lang, line.EnKey));
            LinePosition.Text = $"{index + 1} / {_lines.Length}";
            // Ctrl+Z must never pull in a draft belonging to another subtitle.
            NoteBox.IsUndoEnabled = FixBox.IsUndoEnabled = false;
            NoteBox.Clear();
            FixBox.Text = _shown;
            NoteBox.IsUndoEnabled = FixBox.IsUndoEnabled = true;
            FixBox.CaretIndex = FixBox.Text.Length;
            UpdateSaveEnabled();
        }

        private void PreviousLine_Click(object sender, RoutedEventArgs e) => MoveLine(-1);
        private void NextLine_Click(object sender, RoutedEventArgs e) => MoveLine(1);
        private void NoteBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateNavigation();

        private void MoveLine(int step)
        {
            int target = _index + step;
            if (!IsUntouched || target < 0 || target >= _lines.Length) return;
            bool navigating = HistoryBar.IsKeyboardFocusWithin;
            ShowLine(target);
            if (navigating && !HistoryBar.IsKeyboardFocusWithin)
                (PreviousLine.IsEnabled ? PreviousLine : NextLine).Focus();
            EditorScroll.ScrollToTop();
            var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.FromElement(LinePosition);
            peer?.RaiseAutomationEvent(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
        }

        private void UpdateNavigation()
        {
            PreviousLine.IsEnabled = IsUntouched && _index > 0;
            NextLine.IsEnabled = IsUntouched && _index < _lines.Length - 1;
        }

        // Only eligible Polish lines go to community review.
        // Tell the player when a fix stays local.
        internal static string HintKey(string wireGame, string lang, string en) =>
            !SuggestionRules.TakesLanguage(lang) ? "fix_Hint_OtherLanguage"
            : SuggestionRules.CanSuggest(wireGame, lang, en) ? "fix_Hint"
            : "fix_Hint_LocalOnly";

        /// <summary>A plain note: CRLF to LF, trimmed.</summary>
        internal static string Clean(string text) =>
            (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Trim();

        // Normalize all three texts and ignore spacing to match server comparisons.
        internal static FixDecision Decide(string en, string typed, string shown, string shared)
        {
            string text = SuggestionRules.Clean(en, typed);
            if (text.Length == 0 || SuggestionRules.SameProposal(text, SuggestionRules.Clean(en, shown))) return FixDecision.Unchanged;
            return SuggestionRules.SameProposal(text, SuggestionRules.Clean(en, shared)) ? FixDecision.Revert : FixDecision.Save;
        }

        internal static string Problem(string en, string typed)
        {
            switch (SuggestionRules.Check(en, typed, out string detail))
            {
                case SuggestionProblem.TooLong:
                    return L("fix_Error_TooLong", "That's too long for this line. Make it shorter.");
                case SuggestionProblem.LineBreaks:
                    return FormatOr(L("fix_Error_Breaks", "Keep as many line breaks as the English ({0})."), detail);
                case SuggestionProblem.Markup:
                    return FormatOr(L("fix_Error_Markup", "Keep these exactly as in the English: {0}"), detail);
                case SuggestionProblem.ExtraMarkup:
                    return FormatOr(L("fix_Error_Extra", "Remove {0}, the English line doesn't have it."), detail);
                default:
                    return null;
            }
        }

        // Run file writes and queue updates off the UI thread.
        internal static bool Apply(FixDecision decision, ShownLine line, TranslationLayers layers, SuggestionSubmitter submitter,
                                   string typed, string note, string shared, DateTimeOffset now, string accountId = "")
        {
            if (decision == FixDecision.Unchanged) return false;
            if (decision == FixDecision.Revert)
            {
                SuggestionSubmitter.RemoveFix(layers, submitter, line.EnKey);
                return false;
            }
            // Stored as the server will store it, so this PC shows what reviewers see.
            string text = SuggestionRules.Clean(line.EnKey, typed);
            string cleanNote = Clean(note);
            string speaker = (line.Speaker ?? "").Trim();
            bool suggest = submitter != null && SuggestionRules.CanSuggest(layers.WireGame, layers.Lang, line.EnKey);
            string id = suggest ? Guid.NewGuid().ToString("N") : "";
            layers.SaveUserFix(new UserFix(line.EnKey, text, shared, speaker, cleanNote, now, id));
            if (!suggest) return false;
            submitter.Submit(new PendingSuggestion
            {
                Id = id,
                AccountId = accountId,
                Game = layers.WireGame,
                Lang = layers.Lang,
                EnText = line.EnKey ?? "",
                CurrentText = shared ?? "",
                SuggestedText = text,
                Speaker = speaker,
                ContextPrev = line.PrevEn ?? "",
                Note = cleanNote,
                CreatedAt = now,
            });
            return true;
        }

        private void FixBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateSaveEnabled();

        private void UpdateSaveEnabled()
        {
            UpdateNavigation();
            var decision = Decide(Line.EnKey, FixBox.Text, _shown, _shared);
            string problem = decision == FixDecision.Save ? Problem(Line.EnKey, FixBox.Text) : null;
            BtnSave.IsEnabled = !_saving && decision != FixDecision.Unchanged && problem == null;
            ShowError(problem);
        }

        private void ShowError(string message)
        {
            ErrorText.Text = message ?? "";
            ErrorText.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        }

        internal static string FormatOr(string template, string arg)
        {
            try { return string.Format(template ?? "", arg); }
            catch (FormatException) { return (template ?? "").Replace("{0}", arg); }
        }

        /// <summary>True until the player types: a newer line may then replace this one.</summary>
        internal bool IsUntouched =>
            !_saving && FixBox.Text == _shown && NoteBox.Text.Length == 0;

        // Pass focus to the replacement editor instead of returning to the game.
        internal void CloseForNewerLine()
        {
            _keepFocus = true;
            Close();
        }

        internal bool HandleNavigation(Key reportedKey, Key systemKey, ModifierKeys modifiers)
        {
            var key = reportedKey == Key.System ? systemKey : reportedKey;
            if (modifiers != ModifierKeys.Alt || key is not (Key.Left or Key.Right)) return false;
            MoveLine(key == Key.Left ? -1 : 1);
            return true;
        }

        // Alt combinations are system keys in WPF. Enter alone stays a new line in the fix box.
        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (HandleNavigation(e.Key, e.SystemKey, Keyboard.Modifiers))
            {
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) != 0 && BtnSave.IsEnabled)
            {
                e.Handled = true;
                Save_Click(BtnSave, new RoutedEventArgs());
            }
        }

        private async void Save_Click(object sender, RoutedEventArgs e)
        {
            if (_saving) return;
            var line = Line;
            var decision = Decide(line.EnKey, FixBox.Text, _shown, _shared);
            if (decision == FixDecision.Unchanged) return;
            if (decision == FixDecision.Save && Problem(line.EnKey, FixBox.Text) != null) return;
            string typed = FixBox.Text, note = NoteBox.Text;
            SetSaving(true);
            bool queued;
            try
            {
                queued = await Task.Run(() => Apply(decision, line, _layers, _submitter, typed, note, _shared, DateTimeOffset.UtcNow, _accountId));
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Fix this line: the fix was not saved: {ex.Message}");
                SetSaving(false);
                ShowError(L("fix_Error_Save", "Couldn't save your version. Try again."));
                return;
            }
            Logger.Log.Info(decision == FixDecision.Revert
                ? "Fix this line: own fix removed, the shared translation applies again."
                : queued
                    ? "Fix this line: fix saved and queued for review."
                    : $"Fix this line: fix saved on this PC only ({_layers.WireGame}/{_layers.Lang} is not reviewed, or the line is not taken).");
            _saving = false;
            Close();
        }

        private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

        private void SetSaving(bool saving)
        {
            _saving = saving;
            FixBox.IsReadOnly = saving;
            NoteBox.IsReadOnly = saving;
            BtnCancel.IsEnabled = !saving;
            BtnSave.Content = saving ? L("fix_Saving", "Saving…") : L("fix_Save", "Save");
            UpdateSaveEnabled();
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            // Wait for the save so a failure remains visible.
            if (_saving) e.Cancel = true;
            base.OnClosing(e);
        }

        private void ReturnFocus()
        {
            if (_returnFocusTo == IntPtr.Zero || _keepFocus) return;
            try
            {
                if (IsWindow(_returnFocusTo)) SetForegroundWindow(_returnFocusTo);
            }
            catch (Exception ex)
            {
                if (Logger.IsDebugEnabled) Logger.Log.Debug($"Fix window: focus not returned: {ex.Message}");
            }
        }

        private static string L(string key, string fallback) =>
            Application.Current?.TryFindResource(key) as string ?? fallback;
    }
}
