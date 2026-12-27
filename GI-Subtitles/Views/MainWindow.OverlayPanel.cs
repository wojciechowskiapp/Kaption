using System;
using System.Linq;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Rendering;
using GI_Subtitles.Services.Usage;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    /// <summary>
    /// When the subtitle panel is on screen and how it is moved: it goes with a stop, the hide key hides all of it, it
    /// stays over the game and Kaption only, and moving it never takes the focus from the game.
    /// </summary>
    public partial class MainWindow
    {
        private const int WM_MOUSEACTIVATE = 0x0021, MA_NOACTIVATE = 3, WS_EX_NOACTIVATE = 0x08000000;

        private readonly DispatcherTimer _idleHideTimer = new() { Interval = TimeSpan.FromSeconds(SubtitleOverlayDefaults.IdleHideSeconds) };
        private readonly DispatcherTimer _readyBoxTimer = new() { Interval = TimeSpan.FromSeconds(SubtitleOverlayDefaults.ReadyBoxSeconds) };
        private readonly DispatcherTimer _forcedLineTimer = new() { Interval = TimeSpan.FromSeconds(SubtitleOverlayDefaults.ForcedLineSeconds) };
        /// <summary>The player holds the panel: layout waits until it is dropped.</summary>
        private bool _dragging;
        /// <summary>The red "drag me" box waits hidden: another program is in front.</summary>
        private bool _overlapAway;

        private void InitOverlayPanel()
        {
            _idleHideTimer.Tick += (_, _) => HideAfterQuiet();
            _readyBoxTimer.Tick += (_, _) => ClearReadyPlaceholderIfActive();
            _forcedLineTimer.Tick += (_, _) =>
            {
                _forcedLineTimer.Stop();
                if (!OCRTimer.IsEnabled) HideSubtitleNow(); // started meanwhile: the line belongs to the running translation
            };
        }

        /// <summary>The game went quiet: fade the line out.</summary>
        private void HideAfterQuiet()
        {
            _idleHideTimer.Stop();
            // The red "drag me" box is a handle, not a line that expires: a countdown from before it must not take it away.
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

        /// <summary>Translation stopped, from any path: no timer is left to take the line away, so it goes now.</summary>
        private void HideSubtitleNow()
        {
            _idleHideTimer.Stop();
            _forcedLineTimer.Stop();
            if (_inRuntimeOverlapDragMode) ExitRuntimeOverlapState();
            ForgetReadyBox();
            ForgetShownLine();
            _hiddenForFocusLoss = false;
            SubtitleText.Text = string.Empty;
            HidePanelNow();
        }

        /// <summary>Hidden, not collapsed: the next line is measured before the panel shows again.</summary>
        private void HidePanelNow()
        {
            SubtitleBackground.BeginAnimation(OpacityProperty, null);
            SubtitleBackground.Opacity = 0;
            SubtitleBackground.Visibility = Visibility.Hidden;
            _subtitleVisible = false;
        }

        /// <summary>Nothing of the last line is kept, so it cannot come back, and the next conversation starts fresh.</summary>
        private void ForgetShownLine()
        {
            _subtitleVisible = false;
            _quietLearnLine = false;
            _linePair = ""; // the pill itself fades out with the panel; the next line clears it
            _wordLine = default;
            lastContent = null;
            ForgetSpeaker();
            _translatedAnswers = null;
            AnswerSeparator.Visibility = Visibility.Collapsed;
            AnswerText.Visibility = Visibility.Collapsed;
            data?.ContextEngine?.Reset();
            _subtitleResolver.ClearCache();
        }

        /// <summary>The name goes together with what is remembered of it, also the one the red box would bring back.</summary>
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

        /// <summary>The ready box's time runs from the first moment the game is in front: only there can it be seen where it matters.</summary>
        private void CountReadyBoxDown()
        {
            if (_readyBoxTimer.IsEnabled || _foregroundGameForChat == IntPtr.Zero) return;
            _readyBoxTimer.Start();
            CountWordSample();
        }

        /// <summary>Ctrl+1 while translation is stopped: nothing else would take the line away.</summary>
        private void HideForcedLineLater()
        {
            if (OCRTimer.IsEnabled || !_subtitleVisible || _inRuntimeOverlapDragMode) return;
            _forcedLineTimer.Stop();
            _forcedLineTimer.Start();
        }

        /// <summary>The hide key and the window's own switch.</summary>
        private void ToggleSubtitles()
        {
            ShowText = !ShowText;
            Count(UsageItems.HideToggle);
            ApplyPanelVisibility();
            if (!ShowText) ClearReadyPlaceholderIfActive();
        }

        /// <summary>The whole panel, whatever is painted into it meanwhile. The red box shows even with subtitles hidden.</summary>
        private void ApplyPanelVisibility() =>
            PanelRoot.Visibility = (_inRuntimeOverlapDragMode ? !_overlapAway : ShowText) ? Visibility.Visible : Visibility.Hidden;

        /// <summary>
        /// Another window came to the front. While translation runs the capture tick hides the line; the red box (the tick
        /// waits for it) and a line asked for while stopped are followed here.
        /// </summary>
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

        /// <summary>With the WM_MOUSEACTIVATE answer in WndProc: a click on the panel leaves the keyboard with the game.</summary>
        private static void NeverTakeFocus(IntPtr hwnd) =>
            SetWindowLong(hwnd, GWL_EXSTYLE, GetWindowLong(hwnd, GWL_EXSTYLE) | WS_EX_NOACTIVATE);

        /// <summary>Follows the pointer until the button is let go, then saves the new place. A click saves nothing.</summary>
        private void DragPanel(MouseButtonEventArgs e)
        {
            double left = Left, top = Top;
            IntPtr front = GetForegroundWindow();
            _dragging = true;
            try
            {
                DragMove(); // returns when the button is let go
                e.Handled = true;
            }
            catch (InvalidOperationException ex)
            {
                // The button was let go before the drag began; the next press tries again.
                if (Logger.IsDebugEnabled) Logger.Log.Debug($"Overlay DragMove was not started: {ex.Message}");
            }
            finally
            {
                _dragging = false;
                // Should Windows have activated the panel after all, the game gets the keyboard back.
                if (front != _mainWindowHandle && GetForegroundWindow() == _mainWindowHandle) RestoreForeground(front);
            }

            if (Math.Abs(Left - left) > SubtitleOverlayDefaults.DragThreshold || Math.Abs(Top - top) > SubtitleOverlayDefaults.DragThreshold)
                PersistManualPadAfterDrag();
            // The layout that waited for the drop.
            UpdateWindowPosition();
            UpdateWindowHeightAndTopNow();
        }

        private static int ReachablePad(double scale, double centre) => OverlayPlacement.ReachablePad(
            Screen.AllScreens.Select(s => s.Bounds).ToList(), scale, centre, Config.GetPadHorizontal());
    }
}
