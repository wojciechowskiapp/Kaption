using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using GI_Subtitles.Common;

namespace GI_Subtitles.Services.Detection
{
    public static class GameWindowDetector
    {
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        /// <summary>Client bounds are in screen pixels.</summary>
        public struct WindowInfo
        {
            public IntPtr Handle;
            public int GameX;
            public int GameY;
            public int GameW;
            public int GameH;
            public string Title;
        }

        public static WindowInfo? FindGameWindow(GameRegionProfile profile)
        {
            if (profile == null)
                throw new ArgumentNullException(nameof(profile));

            var targetPids = new HashSet<uint>();
            if (profile.ProcessNames != null && profile.ProcessNames.Length > 0)
            {
                try
                {
                    foreach (var proc in Process.GetProcesses())
                    {
                        try
                        {
                            foreach (var name in profile.ProcessNames)
                            {
                                if (string.Equals(proc.ProcessName, name, StringComparison.OrdinalIgnoreCase))
                                {
                                    targetPids.Add((uint)proc.Id);
                                    break;
                                }
                            }
                        }
                        finally
                        {
                            proc.Dispose();
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Log.Warn($"Process enumeration failed: {ex.Message}");
                }
            }

            // For generic executables only the window carrying the game's title qualifies.
            string[] requiredTitles = profile.RequiresWindowTitle ? profile.WindowTitles ?? Array.Empty<string>() : null;

            if (targetPids.Count > 0)
            {
                var result = FindWindowByPids(targetPids, requiredTitles);
                if (result != null)
                {
                    if (Logger.IsDebugEnabled)
                    {
                        Logger.Log.Debug($"Found game window by process: \"{result.Value.Title}\" " +
                                         $"at ({result.Value.GameX},{result.Value.GameY}) " +
                                         $"{result.Value.GameW}x{result.Value.GameH}");
                    }
                    return result;
                }
            }

            // A title alone can match a browser tab.
            // Never use this fallback for generic executables.
            if (requiredTitles == null && profile.WindowTitles != null && profile.WindowTitles.Length > 0)
            {
                var result = FindWindowByTitles(profile.WindowTitles);
                if (result != null)
                {
                    if (Logger.IsDebugEnabled)
                    {
                        Logger.Log.Debug($"Found game window by title: \"{result.Value.Title}\" " +
                                         $"at ({result.Value.GameX},{result.Value.GameY}) " +
                                         $"{result.Value.GameW}x{result.Value.GameH}");
                    }
                    return result;
                }
            }

            Logger.Log.Warn($"Game window not found for profile \"{profile.GameId}\"");
            return null;
        }

        /// <summary>
        /// Placement needs the game's own process unless the profile lacks process names.
        /// Enumerate processes off the UI thread or on an explicit click.
        /// </summary>
        public static (GameWindowState State, WindowInfo? Window) FindGameClient(GameRegionProfile profile)
        {
            if (profile == null) throw new ArgumentNullException(nameof(profile));
            if (profile.ProcessNames == null || profile.ProcessNames.Length == 0)
            {
                var byTitle = profile.WindowTitles is { Length: > 0 } ? FindWindowByTitles(profile.WindowTitles) : null;
                return (byTitle != null ? GameWindowState.Found : GameWindowState.NotFound, byTitle);
            }

            var pids = new HashSet<uint>();
            try
            {
                foreach (string name in profile.ProcessNames)
                {
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    foreach (var proc in Process.GetProcessesByName(name))
                    {
                        try { pids.Add((uint)proc.Id); }
                        catch (InvalidOperationException) { /* exited while listing */ }
                        finally { proc.Dispose(); }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Process enumeration failed: {ex.Message}");
            }
            if (pids.Count == 0) return (GameWindowState.NotFound, null);

            string[] requiredTitles = profile.RequiresWindowTitle ? profile.WindowTitles ?? Array.Empty<string>() : null;
            WindowInfo? found = null, small = null;
            bool minimised = false;
            var title = requiredTitles != null ? new StringBuilder(256) : null;
            EnumWindows((hWnd, _) =>
            {
                if (!IsWindowVisible(hWnd)) return true;
                GetWindowThreadProcessId(hWnd, out uint pid);
                if (!pids.Contains(pid)) return true;
                if (title != null)
                {
                    title.Clear();
                    GetWindowText(hWnd, title, title.Capacity);
                    if (!GameProcessMatch.TitleMatches(requiredTitles, title.ToString())) return true;
                }
                if (IsIconic(hWnd))
                {
                    minimised = true;
                    return true;
                }
                var info = GetWindowClientInfo(hWnd);
                if (info == null || info.Value.GameW <= 100 || info.Value.GameH <= 100) return true;
                if (DialogueAreaPlacement.IsUsable(new System.Drawing.Rectangle(info.Value.GameX, info.Value.GameY, info.Value.GameW, info.Value.GameH)))
                {
                    found = info;
                    return false;
                }
                // A launcher or splash of the same process may come first: keep looking for the game's own window.
                small ??= info;
                return true;
            }, IntPtr.Zero);

            if (found != null) return (GameWindowState.Found, found);
            if (minimised) return (GameWindowState.Minimised, null);
            return small != null ? (GameWindowState.Found, small) : (GameWindowState.NotFound, null);
        }

        /// <summary>Returns x,y,w,h in absolute screen pixels.</summary>
        public static string CalculateFromRatios(
            GameRegionProfile profile, int gameX, int gameY, int gameW, int gameH)
        {
            if (profile == null)
                throw new ArgumentNullException(nameof(profile));

            // Use the largest centred 16:9 rectangle to handle side bars on
            // ultrawide and top or bottom bars on taller displays.
            double aspect = (double)gameW / gameH;
            const double target = 16.0 / 9.0;

            int refX = 0, refY = 0, refW = gameW, refH = gameH;

            if (aspect > target + 0.01)
            {
                refW = (int)(gameH * target);
                refX = (gameW - refW) / 2;
            }
            else if (aspect < target - 0.01)
            {
                refH = (int)(gameW / target);
                refY = (gameH - refH) / 2;
            }

            int dX = gameX + refX + (int)(profile.DialogueXPct * refW);
            int dY = gameY + refY + (int)(profile.DialogueYPct * refH);
            int dW = (int)(profile.DialogueWPct * refW);
            int dH = (int)(profile.DialogueHPct * refH);

            string dialogueRegion = $"{dX},{dY},{dW},{dH}";

            if (Logger.IsDebugEnabled)
            {
                Logger.Log.Debug($"Ratio-based regions (ref {refW}x{refH} at +{refX},+{refY}): " +
                                 $"dialogue={dialogueRegion}");
            }

            return dialogueRegion;
        }

        private static WindowInfo? FindWindowByPids(HashSet<uint> targetPids, string[] requiredTitles)
        {
            WindowInfo? found = null;
            var title = requiredTitles != null ? new StringBuilder(256) : null;

            EnumWindows((hWnd, _) =>
            {
                if (!IsWindowVisible(hWnd))
                    return true;

                GetWindowThreadProcessId(hWnd, out uint pid);
                if (!targetPids.Contains(pid))
                    return true;

                if (title != null)
                {
                    title.Clear();
                    GetWindowText(hWnd, title, title.Capacity);
                    if (!GameProcessMatch.TitleMatches(requiredTitles, title.ToString()))
                        return true; // another window of the process (a launcher, a splash)
                }

                var info = GetWindowClientInfo(hWnd);
                if (info != null && info.Value.GameW > 100 && info.Value.GameH > 100)
                {
                    found = info;
                    return false;
                }
                return true;
            }, IntPtr.Zero);

            return found;
        }

        private static WindowInfo? FindWindowByTitles(string[] titles)
        {
            WindowInfo? found = null;

            EnumWindows((hWnd, _) =>
            {
                if (!IsWindowVisible(hWnd))
                    return true;

                var sb = new StringBuilder(256);
                GetWindowText(hWnd, sb, sb.Capacity);
                string windowTitle = sb.ToString();

                if (string.IsNullOrEmpty(windowTitle))
                    return true;

                foreach (var title in titles)
                {
                    if (windowTitle.IndexOf(title, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        var info = GetWindowClientInfo(hWnd);
                        if (info != null && info.Value.GameW > 100 && info.Value.GameH > 100)
                        {
                            found = info;
                            return false;
                        }
                    }
                }
                return true;
            }, IntPtr.Zero);

            return found;
        }

        /// <summary>
        /// Return client bounds in screen pixels without allocating
        /// or reading titles on the capture tick.
        /// </summary>
        public static bool TryGetClientArea(IntPtr hWnd, out System.Drawing.Rectangle area)
        {
            area = System.Drawing.Rectangle.Empty;
            if (hWnd == IntPtr.Zero || !GetClientRect(hWnd, out RECT rect)) return false;
            int w = rect.Right - rect.Left, h = rect.Bottom - rect.Top;
            var origin = new POINT { X = 0, Y = 0 };
            if (w <= 0 || h <= 0 || !ClientToScreen(hWnd, ref origin)) return false;
            area = new System.Drawing.Rectangle(origin.X, origin.Y, w, h);
            return true;
        }

        private static WindowInfo? GetWindowClientInfo(IntPtr hWnd)
        {
            if (!GetClientRect(hWnd, out RECT clientRect))
                return null;

            int w = clientRect.Right - clientRect.Left;
            int h = clientRect.Bottom - clientRect.Top;
            if (w <= 0 || h <= 0)
                return null;

            var pt = new POINT { X = 0, Y = 0 };
            if (!ClientToScreen(hWnd, ref pt))
                return null;

            var sb = new StringBuilder(256);
            GetWindowText(hWnd, sb, sb.Capacity);

            return new WindowInfo
            {
                Handle = hWnd,
                GameX = pt.X,
                GameY = pt.Y,
                GameW = w,
                GameH = h,
                Title = sb.ToString(),
            };
        }
    }
}
