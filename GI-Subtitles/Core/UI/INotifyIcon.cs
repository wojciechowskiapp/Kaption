using Microsoft.Win32;
using Screenshot;
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using GI_Subtitles.Common;
using GI_Subtitles.Core.Monitors;
using GI_Subtitles.Services.Security;
using GI_Subtitles.Services.Usage;
using System.Drawing;

namespace GI_Subtitles.Core.UI
{
    public class INotifyIcon
    {
        // Capture exclusion requires Windows 10 version 2004 or later.
        [DllImport("user32.dll")]
        private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
        private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

        private MenuItem startStopItem, charactersItem, playerChatItem, fixLineItem, farmTodayItem, openItem, exitItem;
        private StartWithWindowsTrayItem startWithWindowsItem;
        private TrayState _trayState = TrayState.Idle;
        private bool AutoStart = Config.Config.Get(Services.Startup.WindowsStartup.SettingKey, false);
        public string[] Region = Config.Config.Get<string>("Region", "").Split(',');
        public string[] Region2 = Config.Config.Get<string>("Region2", "").Split(',');
        double Scale = 1;
        /// <summary>The tray menu is open: the capture tick waits, so the menu is not read as dialogue.</summary>
        public bool IsMenuOpen { get; private set; }
        private Views.SettingsWindow data;

        public TrayIcon InitializeNotifyIcon(double scale)
        {
            Scale = scale;
            _trayIcon = new TrayIcon(BuildMenu(), TrayIcons.For(TrayState.Idle), BuildTrayTooltip());
            _trayIcon.MenuOpening += RefreshMenuTexts;
            _trayIcon.DoubleClick += () => Run("double-click", () => data?.ShowStartPage());
            try
            {
                if (App.LicenseService != null)
                {
                    App.LicenseService.ActivationStateChanged += (_, __) =>
                    {
                        // Once Start supplies a status, a licence heartbeat must
                        // not replace it with the plan name.
                        if (_trayLabel != null) return;
                        try { _trayIcon.Text = BuildTrayTooltip(); }
                        catch (Exception ex) { Logger.Log.Warn($"NotifyIcon: tooltip refresh failed: {ex.Message}"); }
                    };
                }
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"NotifyIcon: could not subscribe to ActivationStateChanged: {ex.Message}");
            }
            // Repairs the Run entry at every launch: an older build may have left one Windows cannot run.
            Services.Startup.WindowsStartup.ApplySetting(AutoStart);
            return _trayIcon;
        }

        internal ContextMenu BuildMenu()
        {
            openItem = Line("open", () => data?.ShowStartPage());
            // Same gated path as the Start button and Ctrl+Shift+S.
            startStopItem = Line("start/stop", () => data?.OnToggleOCR?.Invoke());
            charactersItem = Line("characters", () => data?.ShowCharactersPage());
            playerChatItem = Line("player chat", () => Main?.ShowPlayerChat());
            fixLineItem = Line("fix line", () => Main?.OpenSuggestFix(fromHotkey: false));
            farmTodayItem = Line("today card", () => Main?.ShowFarmCardOnDemand());
            exitItem = Line("quit", () => System.Windows.Application.Current.Shutdown());
            startWithWindowsItem = new StartWithWindowsTrayItem(Services.Startup.StartWithWindowsSwitch.Default,
                () => GetLocalizedString("Config_AutoStart", "Start with Windows"));

            var menu = new ContextMenu();
            menu.SetResourceReference(FrameworkElement.StyleProperty, "BarMenu");
            menu.SetResourceReference(System.Windows.Controls.Control.FontFamilyProperty, "FontBody");
            void Add(System.Windows.Controls.Control item, string style)
            {
                item.SetResourceReference(FrameworkElement.StyleProperty, style);
                menu.Items.Add(item);
            }
            Add(new MenuItem { Header = "Kaption " + Assembly.GetExecutingAssembly().GetName().Version.ToString(3) }, "BarMenuCaption");
            foreach (MenuItem item in new[] { openItem, startStopItem, charactersItem, playerChatItem, fixLineItem, farmTodayItem }) Add(item, "BarMenuItem");
            Add(new Separator(), "BarMenuSeparator");
            Add(startWithWindowsItem.Item, "BarMenuItem");
            Add(exitItem, "BarMenuItem");
            menu.Opened += (_, _) => IsMenuOpen = true;
            menu.Closed += (_, _) => IsMenuOpen = false;
            RefreshMenuTexts();
            return menu;
        }

        private static Views.MainWindow Main => System.Windows.Application.Current?.MainWindow as Views.MainWindow;

        private static MenuItem Line(string name, Action open)
        {
            var item = new MenuItem();
            item.Click += (_, _) => Run(name, open);
            return item;
        }

        /// <summary>A window that fails to open must not take the app down from its tray menu.</summary>
        private static void Run(string name, Action open)
        {
            try { open(); }
            catch (Exception ex) { Logger.Log.Warn($"Tray {name} failed: {ex.Message}"); }
        }

        // Older Windows tray icons truncate tooltips after 63 characters.
        private static string BuildTrayTooltip()
        {
            try
            {
                var data = App.LicenseService?.CurrentActivation;
                string text = data == null
                    ? "Kaption"
                    : $"Kaption · {LicenseStatusFormatter.ShortLabel(data)}";
                if (text.Length > 63) text = text.Substring(0, 60) + "...";
                return text;
            }
            catch
            {
                return "Kaption";
            }
        }

        private string GetLocalizedString(string resourceKey, string fallback)
        {
            try
            {
                var app = System.Windows.Application.Current;
                if (app != null)
                {
                    var value = app.TryFindResource(resourceKey) as string;
                    if (!string.IsNullOrEmpty(value))
                    {
                        return value;
                    }
                }
            }
            catch (Exception e)
            {
                Logger.Log.Error($"Failed {e} to find localized string for {resourceKey}. Falling back to {fallback}.");
            }
            return fallback;
        }

        public void SetData(Views.SettingsWindow data)
        {
            this.data = data;
        }

        // Record a notice as shown only if Windows accepted it. The click callback runs once.
        public bool ShowBalloonTip(string title, string body, Action onClick = null)
        {
            try
            {
                if (!CanShowBalloon(_trayIcon != null, _trayIcon?.Visible == true)) return false;
                return _trayIcon.ShowNotice(title, body, onClick == null ? null : () =>
                {
                    try { onClick(); }
                    catch (Exception ex) { Logger.Log.Warn($"Balloon click handler threw: {ex.Message}"); }
                });
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"ShowBalloonTip failed: {ex.Message}");
                return false;
            }
        }

        internal static bool CanShowBalloon(bool hasIcon, bool iconVisible) => hasIcon && iconVisible;

        private TrayIcon _trayIcon;

        public void RefreshMenuTexts()
        {
            if (openItem == null) return;
            try
            {
                openItem.Header = GetLocalizedString("shell_Tray_Open", "Open Kaption");
                startStopItem.Header = (data?.IsOcrRunning?.Invoke() ?? false)
                    ? GetLocalizedString("shell_Tray_Stop", "Stop translating")
                    : GetLocalizedString("shell_Tray_Start", "Start translating");
                charactersItem.Header = GetLocalizedString("shell_Tray_Characters", "Characters");
                playerChatItem.Header = GetLocalizedString("Chat_WindowTitle", "Tavern");
                fixLineItem.Header = GetLocalizedString("Tray_FixLine", "Fix the last subtitle…");
                farmTodayItem.Header = TodayItemText();
                farmTodayItem.Visibility = Services.Today.TodayCardSettings.HasCard(Services.Today.TodayCardSettings.ActiveGame())
                    ? Visibility.Visible : Visibility.Collapsed;
                exitItem.Header = GetLocalizedString("shell_Tray_Exit", "Quit Kaption");
                startWithWindowsItem.Refresh();
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"Error refreshing tray menu texts: {ex.Message}");
            }
        }

        public bool ChooseRegion()
        {
            try
            {
                // Hide the old coordinates before the player draws a replacement.
                CloseRegionOverlayIfOpen();

                // Project the future overlay during the drag.
                // Without MainWindow the picker stays green.
                var rect = Screenshot.Screenshot.GetRegion(Views.Shell.RegionPicker.WarnWhen(BuildLiveOverlapPredicate()));
                // Cancel returns Rect.Empty with infinite dimensions.
                // Converting them to integers throws.
                if (!IsCommittableRect(rect)) return false;
                if (Convert.ToInt32(rect.Width) > 0 && Convert.ToInt32(rect.Height) > 0)
                {
                    int rawX = Convert.ToInt32(rect.TopLeft.X);
                    int rawY = Convert.ToInt32(rect.TopLeft.Y);
                    int rawW = Convert.ToInt32(rect.Width);
                    int rawH = Convert.ToInt32(rect.Height);

                    // Clip in physical screen pixels. Out-of-bounds regions force
                    // every DXGI capture to fall back to GDI.
                    var desktop = DesktopState.VirtualScreen;
                    if (!GI_Subtitles.Services.Validation.CaptureRegionBounds.TryClamp(
                            rawX, rawY, rawW, rawH,
                            desktop.Left, desktop.Top, desktop.Width, desktop.Height,
                            out int x, out int y, out int w, out int h))
                    {
                        Logger.Log.Warn(
                            $"ChooseRegion: selection {rawX},{rawY} {rawW}x{rawH} lies outside the desktop " +
                            $"({desktop.Left},{desktop.Top} {desktop.Width}x{desktop.Height}) — not saved.");
                        return false;
                    }
                    if (!Views.Shell.RegionPicker.HoldsDialogue(new System.Windows.Rect(x, y, w, h)))
                    {
                        Logger.Log.Info($"ChooseRegion: {w}x{h} is too small for dialogue, not saved.");
                        Views.Shell.RegionPicker.TellTooSmall(System.Windows.Application.Current?.MainWindow as Views.MainWindow);
                        return false;
                    }

                    if (GI_Subtitles.Services.Validation.CaptureRegionBounds.WasClamped(
                            rawX, rawY, rawW, rawH, x, y, w, h))
                    {
                        Logger.Log.Warn(
                            $"ChooseRegion: selection {rawX},{rawY} {rawW}x{rawH} ran off the desktop and was " +
                            $"trimmed to {x},{y} {w}x{h}. Left unclamped this would have forced the slower " +
                            "GDI capture path for every read.");
                    }

                    // Respect exact selections. Widen a hint only if it cuts off game text.
                    Region = new[] { x.ToString(), y.ToString(), w.ToString(), h.ToString() };
                    GI_Subtitles.Services.Detection.DialogueAreaStore.CommitDrawing(new System.Drawing.Rectangle(x, y, w, h));
                    UsageCounters.Default.Add(UsageItems.RegionSelect);
                    return true;
                }
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"ChooseRegion failed: {ex}");
            }
            return false;
        }

        // Reject nonfinite or out-of-range DPI results before converting to Int32.
        private static bool IsCommittableRect(System.Windows.Rect r)
        {
            if (r.IsEmpty) return false;
            if (double.IsNaN(r.X) || double.IsNaN(r.Y) ||
                double.IsNaN(r.Width) || double.IsNaN(r.Height)) return false;
            if (double.IsInfinity(r.X) || double.IsInfinity(r.Y) ||
                double.IsInfinity(r.Width) || double.IsInfinity(r.Height)) return false;
            if (r.Width <= 0 || r.Height <= 0) return false;
            const double max = int.MaxValue;
            const double min = int.MinValue;
            if (r.X < min || r.X > max || r.Y < min || r.Y > max) return false;
            if (r.Width > max || r.Height > max) return false;
            return true;
        }

        private Func<System.Windows.Rect, bool> BuildLiveOverlapPredicate()
        {
            var main = System.Windows.Application.Current?.MainWindow
                       as GI_Subtitles.Views.MainWindow;
            if (main == null) return null;
            double scale = Scale > 0 ? Scale : 1.0;

            return proposed =>
            {
                try
                {
                    if (main.PanelMayLieOn(proposed)) return false;
                    // proposed is already in screen physical pixels
                    // (Screenshot.GetRegion converted before invoking us).
                    var overlayProjected = GI_Subtitles.Services.Validation.OverlayRegionValidator
                        .ProjectOverlayRectUsingConfig(
                            proposed,
                            GetScreenBoundsForPoint(proposed),
                            scale);
                    if (overlayProjected.IsEmpty) return false;
                    var inter = overlayProjected;
                    inter.Intersect(proposed);
                    return !inter.IsEmpty && inter.Width > 0 && inter.Height > 0;
                }
                catch
                {
                    return false;
                }
            };
        }

        // Use the monitor containing the top-left corner, in physical pixels.
        private static System.Windows.Rect GetScreenBoundsForPoint(System.Windows.Rect probe)
        {
            try
            {
                var pt = new System.Drawing.Point((int)probe.X, (int)probe.Y);
                foreach (var s in Screen.AllScreens)
                {
                    if (s.Bounds.Contains(pt))
                        return new System.Windows.Rect(s.Bounds.Left, s.Bounds.Top, s.Bounds.Width, s.Bounds.Height);
                }
                var primary = Screen.PrimaryScreen;
                return new System.Windows.Rect(primary.Bounds.Left, primary.Bounds.Top, primary.Bounds.Width, primary.Bounds.Height);
            }
            catch
            {
                return new System.Windows.Rect(0, 0, 1920, 1080);
            }
        }

        private string TodayItemText() =>
            Services.Today.FarmCardSettings.IsActiveGame()
                ? GetLocalizedString("Tray_FarmToday", "What to farm today")
                : GetLocalizedString("Tray_Today", "Today in the game");

        public void SetTrayState(TrayState state, string label = null)
        {
            if (_trayIcon == null) return;
            if (state != _trayState)
            {
                _trayState = state;
                try { _trayIcon.Icon = TrayIcons.For(state); }
                catch (Exception ex) { Logger.Log.Warn($"Tray icon update failed: {ex.Message}"); }
            }
            if (string.IsNullOrWhiteSpace(label) || label == _trayLabel) return;
            _trayLabel = label;
            try
            {
                string text = "Kaption · " + label;
                _trayIcon.Text = text.Length > 63 ? text.Substring(0, 60) + "..." : text;
            }
            catch (Exception ex) { Logger.Log.Warn($"Tray tooltip update failed: {ex.Message}"); }
        }

        private string _trayLabel;

        /// <summary>The first time the window is closed to the tray, say where Kaption went.</summary>
        public void ShowCloseToTrayToastOnce()
        {
            if (Config.Config.Get("Ui.TrayToastShown", false)) return;
            Config.Config.Set("Ui.TrayToastShown", true);
            ShowBalloonTip(GetLocalizedString("shell_Tray_Toast_Title", "Kaption is still running"),
                GetLocalizedString("shell_Tray_Toast_Body", "You'll find it in the tray, next to the clock."),
                () => data?.ShowStartPage());
        }

        private System.Windows.Window _activeRegionOverlayWindow;
        private System.Windows.Threading.DispatcherTimer _activeRegionOverlayTimer;

        // Pause capture while the frame covers the dialogue.
        public bool IsRegionOverlayOpen => _activeRegionOverlayWindow != null;

        public void ShowRegionOverlay()
        {
            ShowRegionOverlay(TimeSpan.FromSeconds(10));
        }

        public void CloseRegionOverlayIfOpen()
        {
            try
            {
                _activeRegionOverlayTimer?.Stop();
                _activeRegionOverlayTimer = null;
                if (_activeRegionOverlayWindow != null)
                {
                    try { _activeRegionOverlayWindow.Close(); }
                    catch { }
                    _activeRegionOverlayWindow = null;
                }
            }
            catch { }
        }

        public void ShowRegionOverlay(TimeSpan duration)
        {
            // Replace the previous frame before its ten-second timer expires.
            CloseRegionOverlayIfOpen();

            if (!GI_Subtitles.Services.Detection.CaptureRegionValidator.TryParse(
                    Region, out int rawX, out int rawY, out int rawW, out int rawH)) return;
            // Use one overlap snapshot for the rectangle and its label.
            var overlapCheck = ComputeOverlapForVisualOverlay();

            var overlay = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = System.Windows.Media.Brushes.Transparent,
                Topmost = true,
                ShowInTaskbar = false,
                // Leave focus on the game so the shortcuts sheet opens on the same monitor.
                ShowActivated = false,
            };
            var cover = new DesktopCover(overlay);

            var canvas = new Canvas();

            bool dialogueOverlaps = overlapCheck != null
                                    && overlapCheck.HasOverlap
                                    && overlapCheck.Kind == GI_Subtitles.Services.Validation.OverlapRegionKind.Dialogue;

            var dialogueStrokeBrush = dialogueOverlaps
                ? System.Windows.Media.Brushes.Red
                : System.Windows.Media.Brushes.LimeGreen;
            var dialogueFillBrush = dialogueOverlaps
                ? new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromArgb(35, 255, 0, 0))
                : new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromArgb(25, 0, 255, 0));

            var dialogueRect = new System.Windows.Shapes.Rectangle
            {
                Stroke = dialogueStrokeBrush,
                StrokeThickness = 3,
                Fill = dialogueFillBrush,
                IsHitTestVisible = false
            };
            canvas.Children.Add(dialogueRect);

            // The badge also identifies overlap without relying on colour.
            string dialogueLabelText = GetLocalizedString("Overlay_DialogueRegion_Label", "Dialogue Region");
            if (dialogueOverlaps)
            {
                dialogueLabelText += "  " + GetLocalizedString(
                    "Overlap_Badge_Warning", "⚠ Subtitles cover the dialogue. Translation won't work here.");
            }
            var dialogueLabel = new System.Windows.Controls.TextBlock
            {
                Text = dialogueLabelText,
                Foreground = dialogueStrokeBrush,
                FontSize = 14,
                FontWeight = System.Windows.FontWeights.Bold
            };
            canvas.Children.Add(dialogueLabel);

            // Draw the masked area over the stroke only on the affected frame.
            var covered = dialogueOverlaps ? AddOverlapIntersection(canvas, overlapCheck.IntersectionRect) : null;

            cover.Placed += () =>
            {
                var frame = cover.ToWindow(new System.Windows.Rect(rawX, rawY, rawW, rawH));
                Put(dialogueRect, frame);
                Canvas.SetLeft(dialogueLabel, frame.X + 6);
                Canvas.SetTop(dialogueLabel, frame.Y - 22);
                if (covered != null) Put(covered, cover.ToWindow(overlapCheck.IntersectionRect));
            };

            overlay.Content = canvas;
            // Pass clicks through so players can advance dialogue without losing focus.
            overlay.SourceInitialized += (_, __) =>
                GI_Subtitles.Views.HintWindowHost.ApplyStyles(new WindowInteropHelper(overlay).Handle, clickThrough: true);
            overlay.Show();

            // Exclude from screen capture to avoid OCR interference
            try
            {
                var overlayHandle = new WindowInteropHelper(overlay).Handle;
                SetWindowDisplayAffinity(overlayHandle, WDA_EXCLUDEFROMCAPTURE);
            }
            catch { }

            var timer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = duration
            };
            timer.Tick += (_, __) =>
            {
                timer.Stop();
                try { overlay.Close(); } catch { }
                if (ReferenceEquals(_activeRegionOverlayWindow, overlay))
                {
                    _activeRegionOverlayWindow = null;
                    _activeRegionOverlayTimer = null;
                }
            };
            _activeRegionOverlayWindow = overlay;
            _activeRegionOverlayTimer = timer;
            timer.Start();
        }

        // A missing window or failed overlap check should still allow the frame to appear.
        private GI_Subtitles.Services.Validation.OverlapCheckResult ComputeOverlapForVisualOverlay()
        {
            try
            {
                var main = System.Windows.Application.Current?.MainWindow
                           as GI_Subtitles.Views.MainWindow;
                return main?.EvaluateOverlayRegionOverlap();
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"ComputeOverlapForVisualOverlay: {ex.Message}");
                return null;
            }
        }

        private static void Put(FrameworkElement shape, System.Windows.Rect at)
        {
            shape.Width = at.Width;
            shape.Height = at.Height;
            Canvas.SetLeft(shape, at.X);
            Canvas.SetTop(shape, at.Y);
        }

        // Red marks pixels that OCR masks out.
        private static FrameworkElement AddOverlapIntersection(Canvas canvas, System.Windows.Rect intersectionScreenPx)
        {
            if (intersectionScreenPx.IsEmpty || intersectionScreenPx.Width <= 0 || intersectionScreenPx.Height <= 0)
                return null;

            var fill = new System.Windows.Shapes.Rectangle
            {
                Stroke = System.Windows.Media.Brushes.Red,
                StrokeThickness = 2,
                StrokeDashArray = new System.Windows.Media.DoubleCollection { 4, 2 },
                Fill = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromArgb(90, 255, 0, 0)),
                IsHitTestVisible = false,
            };
            canvas.Children.Add(fill);
            return fill;
        }
    }
}

