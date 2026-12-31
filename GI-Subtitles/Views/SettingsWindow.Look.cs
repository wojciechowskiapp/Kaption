using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Capture;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Rendering;
using GI_Subtitles.Views.Shell;
using GI_Subtitles.Services.Usage;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    // Apply player changes to the running overlay immediately.
    // Never write settings during construction.
    public partial class SettingsWindow
    {
        private bool _syncingLook;
        // Game bounds use physical pixels. Without a game window, preview the monitor.
        private Rect? _lookGameWindow;
        private bool _lookGameWindowBusy;

        private void InitializeLookPage()
        {
            if (LookPreview == null) return;
            LookPreview.PositionChanged += LookPreview_PositionChanged;
            SyncLookPage();
            _ = LoadLookArtAsync();
            // The frame follows the game window
            // when it is open: look again whenever the page shows.
            NavTabs.SelectionChanged += (s, e) =>
            {
                if (!ReferenceEquals(e.OriginalSource, NavTabs) || (NavTabs.SelectedItem as TabItem)?.Tag as string != SettingsNavigation.Look) return;
                SyncPlaceNote();
                _ = RefreshLookGameWindowAsync();
            };
        }

        private async Task RefreshLookGameWindowAsync()
        {
            if (_lookGameWindowBusy) return;
            _lookGameWindowBusy = true;
            try
            {
                string game = Config.Get("Game", "Genshin");
                var found = await Task.Run(() => LookGeometry.FindGameWindow(game)).ConfigureAwait(true);
                if (found != _lookGameWindow)
                {
                    _lookGameWindow = found;
                    SyncLookPage();
                }
            }
            catch (Exception ex)
            {
                Logger.Log.Info($"Look preview: game window lookup skipped: {ex.Message}");
            }
            finally
            {
                _lookGameWindowBusy = false;
            }
        }

        private void SyncLookPage()
        {
            if (LookPreview == null) return;
            _syncingLook = true;
            try
            {
                string game = Config.Get("Game", "Genshin");
                var look = OverlayStyle.FromConfig();
                var scene = LookGeometry.Compute(Config.Get<string>("Region", ""), game, _lookGameWindow, L);
                // The controls belong to the place in use. The choice below them stays the saved one.
                ApplyLookTo(FindName, look with { OnDialogue = LiesOnDialogue() }, game, scene, GameRegionProfile.ForCurrentGame().SubtitlePadVertical,
                    Config.Get("MaxOverlayWidth", SubtitleOverlayDefaults.MaxOverlayWidth), art: null, L);
                (PlaceOnDialogue.IsChecked, PlaceOwn.IsChecked) = (look.OnDialogue, !look.OnDialogue);
                SyncRecordingCard();
                SyncPlaceNote();
            }
            finally
            {
                _syncingLook = false;
            }
        }

        private async Task LoadLookArtAsync()
        {
            try
            {
                var art = await AmbienceArt.LoadAsync(AmbienceArt.World(Config.Get("Game", "Genshin"))).ConfigureAwait(true);
                if (art == null) return;
                if (LookPreview != null) LookPreview.Art = art;
                if (LookTrueSize != null) LookTrueSize.Art = art;
            }
            catch (Exception ex)
            {
                Logger.Log.Info($"Look preview art skipped: {ex.Message}");
            }
        }

        internal static (string Speaker, string Line) LookSample(string game, Func<string, string, string> L)
        {
            var registry = GI_Subtitles.Services.Games.GameRegistry.Current;
            string id = (registry.FindLoose(game) ?? registry.Default)?.GameId;
            return (L($"look_Sample_{id}_Speaker", null) ?? L("look_Sample_Speaker", "Paimon"),
                    L($"look_Sample_{id}_Line", null) ?? L("look_Sample_Line", "Ej, poczekaj!"));
        }

        internal static void ApplyLookTo(Func<string, object> find, OverlayStyle look, string game, LookScene scene, int defaultPad,
                                         int maxOverlayWidth, ImageSource art, Func<string, string, string> L)
        {
            var (speaker, line) = LookSample(game, L);
            double textWidth = LookGeometry.TextWidth(scene, look.OnDialogue ? 0 : maxOverlayWidth);
            foreach (string name in new[] { "VerticalPosition", "HorizontalPosition", "HeightLimit", "WidthLimit" })
                if (find(name) is FrameworkElement control)
                {
                    control.IsEnabled = !look.OnDialogue;
                    control.Opacity = look.OnDialogue ? 0.75 : 1;
                }
            void Hint(string name, string key)
            {
                if (find(name) is TextBlock hint)
                    hint.SetResourceReference(TextBlock.TextProperty, look.OnDialogue ? "look_OwnOnly" : key);
            }
            Hint("MoveHint", "look_Move_Hint");
            Hint("LimitHint", "Config_DisplayZone_Hint");
            Hint("DarkenHint", "look_AutoDarken_Hint");
            if (find("PreviewHint") is TextBlock help)
                help.SetResourceReference(TextBlock.TextProperty, look.OnDialogue ? "look_Preview_Hint" : "look_Preview_Move");
            if (find("LookPreview") is SubtitlePreview preview)
            {
                preview.IsEnabled = !look.OnDialogue;
                preview.Scene = scene;
                preview.DefaultPad = defaultPad;
                preview.TextWidth = textWidth;
                preview.Speaker = speaker;
                preview.Line = line;
                if (art != null) preview.Art = art;
                preview.Look = look;
                System.Windows.Automation.AutomationProperties.SetName(preview, L("look_Preview_Help", "Subtitle preview") + " " + scene.Label);
            }
            if (find("LookTrueSize") is SubtitleTrueSize trueSize)
            {
                trueSize.TextWidth = textWidth;
                trueSize.Speaker = speaker;
                trueSize.Line = line;
                if (art != null) trueSize.Art = art;
                trueSize.Look = look;
            }
            var match = look.MatchingPreset();
            foreach (var (name, preset) in new[] { ("PresetClassic", OverlayPreset.Classic), ("PresetContrast", OverlayPreset.Contrast), ("PresetCinema", OverlayPreset.Cinema) })
                if (find(name) is RadioButton card) card.IsChecked = match == preset;
            foreach (string swatch in new[] { "SwatchClassic", "SwatchContrast", "SwatchCinema" })
                if (find(swatch) is PresetSwatch s) s.Face = look.FontFamily;
            if (find("PlaceOnDialogue") is RadioButton onDialogue) onDialogue.IsChecked = look.OnDialogue;
            if (find("PlaceOwn") is RadioButton own) own.IsChecked = !look.OnDialogue;
            if (find("AnswersToggle") is CheckBox answers)
            {
                answers.IsChecked = Config.Get(MainWindow.AnswersKey, true);
                answers.IsEnabled = look.OnDialogue;
            }
            if (find("AutoDarkenToggle") is CheckBox darken)
            {
                darken.IsEnabled = !look.OnDialogue;
                darken.IsChecked = look.AutoDarken;
            }
            if (find("KaptionMarkToggle") is CheckBox mark) mark.IsChecked = look.Mark;
        }

        private void LookPreset_Checked(object sender, RoutedEventArgs e)
        {
            if (_syncingLook || !IsInitialized || !(sender is RadioButton rb) || !Enum.TryParse(rb.Tag as string, out OverlayPreset preset)) return;
            var saved = OverlayStyle.FromConfig();
            var next = saved.WithPreset(preset);
            next.Save(saved);
            Logger.Log.Info($"Subtitle look: {preset} (size {next.Size}, panel {next.BackgroundOpacity}, outline {next.Outline}).");
            OverlayLookChanged();
        }

        private void LookReset_Click(object sender, RoutedEventArgs e)
        {
            OverlayStyle.ResetConfig();
            Logger.Log.Info("Subtitle look: restored the defaults.");
            OverlayLookChanged();
        }

        private void LookPreview_PositionChanged(int padVertical, int padHorizontal)
        {
            Config.SetDeferred(OverlayStyle.PadKey, new[] { padVertical, padHorizontal });
            OverlayLookChanged();
        }

        private void LookPlace_Checked(object sender, RoutedEventArgs e)
        {
            if (_syncingLook || !IsInitialized) return;
            bool on = ReferenceEquals(sender, PlaceOnDialogue);
            Config.Set(OverlayStyle.OnDialogueKey, on);
            var look = OverlayStyle.FromConfig();
            double reference = SubtitleCard.ReferenceHeight(look) + OverlayStyle.WindowMargin * 2;
            // A place saved on the dialogue is no way off it, so the game's usual place above it comes back.
            if (!on && look.PadVertical is int pad && pad > -reference && pad < LookPreview.Scene.Area.Height) Config.Remove(OverlayStyle.PadKey);
            Logger.Log.Info($"Subtitle place: {(on ? "on the dialogue" : "the player's own")}.");
            OverlayLookChanged();
        }

        private static bool LiesOnDialogue() => Config.Get(OverlayStyle.OnDialogueKey, true) &&
            (System.Windows.Application.Current?.MainWindow as MainWindow)?.WhyNotOnTextLine() == null;

        // Only a running translation knows why this PC cannot do it.
        internal void SyncPlaceNote()
        {
            if (PlaceNote == null) return;
            var main = System.Windows.Application.Current?.MainWindow as MainWindow;
            string why = main?.WhyNotOnTextLine();
            if (!_syncingLook && LookPreview?.Look is { } look && look.OnDialogue != LiesOnDialogue())
            {
                SyncLookPage(); // comes back here
                return;
            }
            TurnOffRecordings.Visibility = main?.WhyNotOnText == OnTextRefusal.Recordings ? Visibility.Visible : Visibility.Collapsed;
            PlaceNote.Text = why ?? string.Empty;
            PlaceNote.Visibility = why == null ? Visibility.Collapsed : Visibility.Visible;
        }

        internal void ShowSubtitlePlace()
        {
            if (!IsVisible) Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            SelectTabByTag(SettingsNavigation.Look);
            PlaceOnDialogue.BringIntoView();
        }

        internal void TurnOffSubtitlesInRecordings() => ShowInRecordingsToggle.IsChecked = false;

        private void TurnOffRecordings_Click(object sender, RoutedEventArgs e) => TurnOffSubtitlesInRecordings();

        private void AnswersToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (_syncingLook || !IsInitialized) return;
            Config.Set(MainWindow.AnswersKey, AnswersToggle.IsChecked == true);
        }

        private void AutoDarkenToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (_syncingLook || !IsInitialized) return;
            Config.Set(OverlayStyle.AutoDarkenKey, AutoDarkenToggle.IsChecked == true);
            OverlayLookChanged();
        }

        // Show the actual capture result when the overlay is running.
        // The preference alone cannot predict it.
        private void SyncRecordingCard()
        {
            if (ShowInRecordingsToggle == null) return;
            bool show = CaptureVisibility.ShowInRecordings;
            var status = System.Windows.Application.Current?.MainWindow is MainWindow overlay
                ? overlay.CaptureStatus
                : CaptureVisibility.Status(show, WindowsHideAnswer.NotAsked);
            ApplyRecordingTo(FindName, show, status, L);
        }

        internal static void ApplyRecordingTo(Func<string, object> find, bool show, CaptureStatus status, Func<string, string, string> L)
        {
            string line = RecordingStatusLine(status, L);
            if (find("RecordingStatusText") is TextBlock text) text.Text = line;
            if (find("ShowInRecordingsToggle") is CheckBox toggle)
            {
                toggle.IsChecked = show;
                System.Windows.Automation.AutomationProperties.SetHelpText(toggle, line);
            }
        }

        internal static string RecordingStatusLine(CaptureStatus status, Func<string, string, string> L) =>
            CaptureVisibility.StatusKey(status) is string key
                ? L(key, CaptureVisibility.StatusFallback(status))
                : L("look_Recording_Status_Unknown", "When this is off, Kaption asks Windows to keep the subtitles out of screen capture.");

        private void ShowInRecordingsToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (_syncingLook || !IsInitialized) return;
            bool show = ShowInRecordingsToggle.IsChecked == true;
            Config.Set(CaptureVisibility.ShowInRecordingsKey, show);
            if (System.Windows.Application.Current?.MainWindow is MainWindow overlay) overlay.ApplyCaptureVisibility();
            SyncLookPage();
        }

        private void KaptionMarkToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (_syncingLook || !IsInitialized) return;
            Config.Set(OverlayStyle.MarkKey, KaptionMarkToggle.IsChecked == true);
            OverlayLookChanged();
        }

        // Avoid updating controls during a slider drag
        // so the preview cannot overwrite the player's input.
        private void OverlayLookChanged(bool syncControls = true)
        {
            if (System.Windows.Application.Current?.MainWindow is MainWindow overlay) overlay.ApplyOverlayStyle();
            if (syncControls) SyncLookControls(OverlayStyle.FromConfig());
            SyncLookPage();
            // Count only on the visible page and once a day.
            // Slider changes can fire on every step.
            if (IsVisible && (NavTabs.SelectedItem as TabItem)?.Tag as string == Shell.SettingsNavigation.Look)
                UsageCounters.Default.AddDaily(UsageItems.StyleChange);
        }

        private void SyncLookControls(OverlayStyle look)
        {
            if (FontSizeSlider == null) return;
            bool was = _suppressSliderUpdate;
            _suppressSliderUpdate = true;
            try
            {
                FontSizeSlider.Value = Math.Clamp(look.Size, FontSizeSlider.Minimum, FontSizeSlider.Maximum);
                FontSizeTextBox.Text = look.Size.ToString();
                int pad = look.PadVertical ?? DefaultPadVertical;
                PadVerticalSlider.Value = Math.Clamp(pad, PadVerticalSlider.Minimum, PadVerticalSlider.Maximum);
                PadTextBox.Text = pad.ToString();
                PadHorizontalSlider.Value = Math.Clamp(look.PadHorizontal, PadHorizontalSlider.Minimum, PadHorizontalSlider.Maximum);
                PadHorizontalTextBox.Text = look.PadHorizontal.ToString();
                int maxHeight = Config.Get("MaxOverlayHeight", SubtitleOverlayDefaults.MaxOverlayHeight);
                MaxHeightSlider.Value = maxHeight > 0 ? Math.Clamp(maxHeight, MaxHeightSlider.Minimum, MaxHeightSlider.Maximum) : MaxHeightSlider.Minimum;
                MaxHeightTextBox.Text = maxHeight > 0 ? maxHeight.ToString() : "Auto";
                int maxWidth = Config.Get("MaxOverlayWidth", SubtitleOverlayDefaults.MaxOverlayWidth);
                MaxWidthSlider.Value = maxWidth > 0 ? Math.Clamp(maxWidth, MaxWidthSlider.Minimum, MaxWidthSlider.Maximum) : MaxWidthSlider.Minimum;
                MaxWidthTextBox.Text = maxWidth > 0 ? maxWidth.ToString() : "Auto";
                _syncingLook = true;
                foreach (ComboBoxItem item in FontFamilyComboBox.Items)
                    if (string.Equals(item.Tag as string, look.FontFamily, StringComparison.OrdinalIgnoreCase)) { FontFamilyComboBox.SelectedItem = item; break; }
            }
            finally
            {
                _syncingLook = false;
                _suppressSliderUpdate = was;
            }
        }
    }
}
