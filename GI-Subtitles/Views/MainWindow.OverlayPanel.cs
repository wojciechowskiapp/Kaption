using System;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Core.Monitors;
using GI_Subtitles.Services.Capture;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Rendering;
using GI_Subtitles.Services.Usage;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    public partial class MainWindow
    {
        private const int WM_MOUSEACTIVATE = 0x0021, WM_NCHITTEST = 0x0084, MA_NOACTIVATE = 3, WS_EX_NOACTIVATE = 0x08000000;

        private readonly DispatcherTimer _idleHideTimer = new() { Interval = TimeSpan.FromSeconds(SubtitleOverlayDefaults.IdleHideSeconds) };
        private readonly DispatcherTimer _readyBoxTimer = new() { Interval = TimeSpan.FromSeconds(SubtitleOverlayDefaults.ReadyBoxSeconds) };
        private readonly DispatcherTimer _forcedLineTimer = new() { Interval = TimeSpan.FromSeconds(SubtitleOverlayDefaults.ForcedLineSeconds) };
        /// <summary>The player holds the panel: layout waits until it is dropped.</summary>
        private bool _dragging;
        private bool _overlapAway;
        private readonly DispatcherTimer _cursorTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
        private bool _letsClicksThrough, _takesTheMouse;
        /// <summary>Where the cursor was at the last look. Null after the text was hidden.</summary>
        private System.Drawing.Point? _cursorBefore;
        private bool _panelPlaced;
        /// <summary>The window reaches this much further up and down to show the whole shade, in DIPs.</summary>
        private double _shadeRoom;

        private void InitOverlayPanel()
        {
            _idleHideTimer.Tick += (_, _) => HideAfterQuiet();
            _cursorTimer.Tick += (_, _) =>
            {
                // Windows gives no cursor while it asks for permission: ask again, or the panel would let every click through for good.
                if (GetCursorPos(out System.Drawing.Point cursor) && !LetClicksThrough(cursor)) _cursorTimer.Stop();
            };
            Closed += (_, _) => _cursorTimer.Stop();
            _readyBoxTimer.Tick += (_, _) => ClearReadyPlaceholderIfActive();
            _forcedLineTimer.Tick += (_, _) =>
            {
                _forcedLineTimer.Stop();
                if (!OCRTimer.IsEnabled) HideSubtitleNow(); // started meanwhile: the line belongs to the running translation
            };
        }

        private void HideAfterQuiet()
        {
            _idleHideTimer.Stop();
            // Ignore old fade timers while the player needs the warning as a drag handle.
            if (_inRuntimeOverlapDragMode)
            {
                EnsureRuntimeOverlapHandleVisible();
                return;
            }
            if (SubtitleBackground.ShowsOnlyTheTag)
                HidePanelNow(); // the tag goes with the speaker below: a fade would show the panel empty
            else if (_subtitleVisible)
                SubtitleBackground.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, SubtitleCard.Fade(SubtitleOverlayDefaults.IdleFadeOutMs)));
            ForgetShownLine();
        }

        // Clear the subtitle immediately on stop because its expiry timer also stops.
        private void HideSubtitleNow()
        {
            HideAnswers();
            _idleHideTimer.Stop();
            _forcedLineTimer.Stop();
            if (_inRuntimeOverlapDragMode) ExitRuntimeOverlapState();
            ForgetReadyBox();
            ForgetShownLine();
            _hiddenForFocusLoss = false;
            SubtitleText.Text = string.Empty;
            HidePanelNow();
        }

        // Use Hidden so WPF can measure the next line before showing it.
        private void HidePanelNow()
        {
            SubtitleBackground.BeginAnimation(OpacityProperty, null);
            SubtitleBackground.Opacity = 0;
            SubtitleBackground.Visibility = Visibility.Hidden;
            _subtitleVisible = false;
            _cursorBefore = null;
        }

        private void ForgetShownLine()
        {
            _subtitleVisible = false;
            _cursorBefore = null;
            _quietLearnLine = false;
            _linePair = "";
            _wordLine = default;
            lastContent = null;
            ForgetSpeaker();
            data?.ContextEngine?.Reset();
            _subtitleResolver.ClearCache();
        }

        private void ForgetSpeaker()
        {
            lastHeader = null;
            HeaderText.Visibility = _headerVisibilityBeforeOverlap = Visibility.Collapsed;
        }

        private void ForgetReadyBox()
        {
            _readyBoxTimer.Stop();
            _placeholderActive = false;
            _readyPlaceholderText = null;
        }

        // Start the ready timeout only when the game comes to the foreground.
        private void CountReadyBoxDown()
        {
            if (_readyBoxTimer.IsEnabled || _foregroundGameForChat == IntPtr.Zero) return;
            _readyBoxTimer.Start();
            CountWordSample();
        }

        // A forced read while stopped has no running expiry timer.
        private void HideForcedLineLater()
        {
            if (OCRTimer.IsEnabled || !_subtitleVisible || _inRuntimeOverlapDragMode) return;
            _forcedLineTimer.Stop();
            _forcedLineTimer.Start();
        }

        private void ToggleSubtitles()
        {
            ShowText = !ShowText;
            Count(UsageItems.HideToggle);
            ApplyPanelVisibility();
            if (!ShowText) ClearReadyPlaceholderIfActive();
        }

        // The overlap warning remains draggable even with subtitles hidden.
        private void ApplyPanelVisibility() =>
            PanelRoot.Visibility = (_inRuntimeOverlapDragMode ? !_overlapAway : ShowText) ? Visibility.Visible : Visibility.Hidden;

        // Handle focus here when capture ticks are paused for a drag or a one-off read.
        private void KeepPanelToTheGame(ForegroundTarget inFront)
        {
            bool away = inFront == ForegroundTarget.Other;
            if (_inRuntimeOverlapDragMode)
            {
                if (away == _overlapAway) return;
                _overlapAway = away;
                ApplyPanelVisibility();
                if (away) _overlapAlertOverlay?.Hide();
                else CheckRuntimeOverlapAndApply();
            }
            else if (away && !OCRTimer.IsEnabled && _subtitleVisible)
            {
                HideSubtitleNow();
            }
        }

        // WM_MOUSEACTIVATE leaves keyboard focus with the game during a drag.
        private static void NeverTakeFocus(IntPtr hwnd) =>
            SetWindowLong(hwnd, GWL_EXSTYLE, GetWindowLong(hwnd, GWL_EXSTYLE) | WS_EX_NOACTIVATE);

        // Windows gives this window every click on a pixel that is not fully transparent. On the dialogue a click is mostly meant for the game,
        // and the player who points at the text may want to drag it. Windows asks where the cursor is before a click can come.
        // True while the cursor is over the panel or the background around it.
        private bool LetClicksThrough(System.Drawing.Point cursor)
        {
            if (_dragging) return true;
            bool over = false, takes = false;
            if (SubtitleBackground.CoversGameText && SubtitleBackground.IsVisible && SubtitleBackground.Opacity > 0 &&
                !_placeholderActive && PresentationSource.FromVisual(this) != null)
            {
                var panel = PanelScreenArea(this, SubtitleBackground);
                over = SubtitleBackground.SceneArea(panel, VisualTreeHelper.GetDpi(this).DpiScaleX).Contains(cursor);
                takes = over && TakesTheMouse(panel, cursor, _cursorBefore, _takesTheMouse) && CursorShows();
                _cursorBefore = cursor;
            }
            _takesTheMouse = takes;
            bool through = over && !takes;
            if (through != _letsClicksThrough) SetClickThrough(_letsClicksThrough = through);
            if (over) _cursorTimer.Start(); // a window that lets everything through is not asked again
            return over;
        }

        // Only a cursor that moved onto the text can drag it. Where the text comes up under a resting cursor, the player is clicking through the dialogue.
        internal static bool TakesTheMouse(System.Drawing.Rectangle panel, System.Drawing.Point cursor, System.Drawing.Point? before, bool did) =>
            panel.Contains(cursor) && (did || before is { } was && was != cursor && !panel.Contains(was));

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool GetCursorPos(out System.Drawing.Point point);

        // Save only an actual drag. A click must leave placement unchanged.
        private void DragPanel(MouseButtonEventArgs e)
        {
            double left = Left, top = Top;
            IntPtr front = GetForegroundWindow();
            _dragging = true;
            try
            {
                DragMove();
                e.Handled = true;
            }
            catch (InvalidOperationException ex)
            {
                // The mouse button can be released before DragMove starts.
                if (Logger.IsDebugEnabled) Logger.Log.Debug($"Overlay DragMove was not started: {ex.Message}");
            }
            finally
            {
                _dragging = false;
                // Should Windows have activated the panel after all,
                // the game gets the keyboard back.
                if (front != _mainWindowHandle && GetForegroundWindow() == _mainWindowHandle) RestoreForeground(front);
            }

            bool moved = Math.Abs(Left - left) > SubtitleOverlayDefaults.DragThreshold || Math.Abs(Top - top) > SubtitleOverlayDefaults.DragThreshold;
            if (!moved) _takesTheMouse = false; // it was a click: the next ones go to the game, until the cursor comes onto the text again
            PanelDropped(moved);
        }

        private void PanelDropped(bool moved)
        {
            if (moved)
            {
                // A nudge within the game's line keeps the player's own place for later. Dragging off the line always ends the check.
                bool onDialogue = DroppedOnTheDialogue();
                if (!onDialogue || _fitPlace == null) PersistManualPadAfterDrag();
                if (_learnMode != Services.Translation.LearnMode.Words && onDialogue != _overlayStyle.OnDialogue)
                {
                    Config.Set(OverlayStyle.OnDialogueKey, onDialogue);
                    _overlayStyle = _overlayStyle with { OnDialogue = onDialogue };
                }
                PanelPutDown(manual: PanelTouchesReadArea());
            }
            UpdateWindowPosition();
            UpdateWindowHeightAndTopNow();
        }

        private static int ReachablePad(double scale, double centre) => OverlayPlacement.ReachablePad(
            Screen.AllScreens.Select(s => s.Bounds).ToList(), scale, centre, Config.GetPadHorizontal());
    }
}
