using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Rendering;
using GI_Subtitles.Core.Monitors;

namespace GI_Subtitles.Views.Shell
{
    // Preview geometry uses the overlay's DIPs.
    // Prefer the game window, then the dialogue monitor, then primary.
    public sealed record LookScene(Rect Frame, Rect Monitor, Rect Area, string Label, bool IsGameWindow)
    {
        public static LookScene Fallback(string game) => FromProfile(new Rect(0, 0, 1920, 1080), game, string.Empty);

        public static LookScene FromProfile(Rect monitor, string game, string label)
        {
            var p = GameRegionProfile.Get(game);
            var area = new Rect(monitor.X + p.DialogueXPct * monitor.Width, monitor.Y + p.DialogueYPct * monitor.Height,
                p.DialogueWPct * monitor.Width, p.DialogueHPct * monitor.Height);
            return new LookScene(monitor, monitor, area, label, false);
        }
    }

    public static class LookGeometry
    {
        // Match the overlay's extra 200 DIPs of width and grow away from the dialogue.
        public static Rect PanelRect(LookScene scene, int padVertical, int padHorizontal, Size panel, double referenceWindowHeight)
        {
            double windowHeight = panel.Height + OverlayStyle.WindowMargin * 2;
            double windowTop = OverlayPlacement.WindowTop(scene.Area.Top, padVertical, referenceWindowHeight, windowHeight);
            windowTop = Math.Max(scene.Monitor.Top, Math.Min(windowTop, scene.Monitor.Bottom - windowHeight));
            double game = scene.Frame.Left + scene.Frame.Width / 2;   // where OverlayPlacement.CentreDip has it
            double centreX = (scene.IsGameWindow && game >= scene.Monitor.Left && game < scene.Monitor.Right
                ? game : scene.Monitor.Left + scene.Monitor.Width / 2) + padHorizontal;
            return new Rect(centreX - panel.Width / 2, windowTop + OverlayStyle.WindowMargin, panel.Width, panel.Height);
        }

        public static double TextWidth(LookScene scene, int maxOverlayWidth)
        {
            double window = scene.Area.Width + 200 - 32;
            return maxOverlayWidth > 0 ? Math.Min(maxOverlayWidth, window) : window;
        }

        // Saved x,y,w,h and game bounds use physical pixels.
        // Show monitor resolution in its native pixels.
        public static LookScene Compute(string region, string game, Rect? gameWindowPx,
                                        Func<string, string, string> L)
        {
            bool saved = CaptureRegionValidator.TryParse(region, out int x, out int y, out int w, out int h);
            Rect? window = gameWindowPx is { Width: > 200, Height: > 150 } ? gameWindowPx : null;
            var frameMiddle = new System.Drawing.Point(x + w / 2, y + h / 2);
            var screen = window is Rect at ? Screen.FromPoint(new System.Drawing.Point((int)(at.X + at.Width / 2), (int)(at.Y + at.Height / 2)))
                : saved ? Screen.FromPoint(frameMiddle)
                : Screen.PrimaryScreen;
            // The game has moved away from it since, or on to another screen.
            saved &= window is not Rect shown || shown.Contains(new Point(frameMiddle.X, frameMiddle.Y)) && screen.Bounds.Contains(frameMiddle);
            double monitorScale = MonitorScale(screen);
            var area = saved ? new Rect(x / monitorScale, y / monitorScale, w / monitorScale, h / monitorScale) : Rect.Empty;
            var b = screen.Bounds;
            var monitor = new Rect(b.Left / monitorScale, b.Top / monitorScale, b.Width / monitorScale, b.Height / monitorScale);
            string digits = new string((screen.DeviceName ?? string.Empty).Where(char.IsDigit).ToArray());
            string label = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                L("shell_Region_Monitor_Format", "Monitor {0} · {1}×{2}"), int.TryParse(digits, out int n) ? n : 1, b.Width, b.Height);
            var scene = area.IsEmpty ? LookScene.FromProfile(monitor, game, label) : new LookScene(monitor, monitor, area, label, false);
            if (window is Rect g)
            {
                var frame = new Rect(g.X / monitorScale, g.Y / monitorScale, g.Width / monitorScale, g.Height / monitorScale);
                if (!saved) scene = scene with { Area = LookScene.FromProfile(frame, game, label).Area };
                string gameLabel = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    L("look_Frame_Game_Format", "Game window · {0}×{1}"), (int)g.Width, (int)g.Height);
                scene = scene with { Frame = frame, Label = gameLabel, IsGameWindow = true };
            }
            return scene;
        }

        private static double MonitorScale(Screen screen)
        {
            try { return MainWindow.GetScaleForScreen(screen); }
            catch (Exception) { return 1.0; }
        }

        // Enumerating processes can block.
        // Look up the game window off the UI thread only when the page opens.
        public static Rect? FindGameWindow(string game)
        {
            try
            {
                var profile = GameRegionProfile.Get(game);
                foreach (string name in profile?.ProcessNames ?? Array.Empty<string>())
                {
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    foreach (var p in Process.GetProcessesByName(name))
                    {
                        using (p)
                        {
                            IntPtr hwnd;
                            try { hwnd = p.MainWindowHandle; } catch { continue; }
                            if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd) || IsIconic(hwnd)) continue;
                            // A generic executable (WuWa's Unreal shell) is
                            // the game only with the game's title.
                            if (profile.RequiresWindowTitle && !GameProcessMatch.TitleMatches(profile.WindowTitles, MainTitleOf(p))) continue;
                            if (DwmGetWindowAttribute(hwnd, DwmaExtendedFrameBounds, out RECT r, Marshal.SizeOf<RECT>()) != 0
                                && !GetWindowRect(hwnd, out r)) continue;
                            if (r.Right - r.Left > 200 && r.Bottom - r.Top > 150)
                                return new Rect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
                        }
                    }
                }
            }
            catch (Exception)
            {
                // No game window: the monitor is the frame.
            }
            return null;
        }

        private static string MainTitleOf(Process p)
        {
            try { return p.MainWindowTitle; } catch (InvalidOperationException) { return null; }
        }

        private const int DwmaExtendedFrameBounds = 9;
        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out RECT value, int size);
    }
}
