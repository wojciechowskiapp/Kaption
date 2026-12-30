using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.QuickTranslate;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views.Shell
{
    // Enumerate processes only for UI requests, never on a timer or capture tick.
    // Generic executables also require a matching title.
    public static class GameDetection
    {
        public readonly record struct RunningProcess(string Name, uint Id);

        public static string FindRunningGame() => FindRunningGames().Dialogue;

        // Prefer the selected game when several run. The item reader may offer only a shortcut.
        internal static (string Dialogue, string ItemGame) FindRunningGames(string chosen = null)
        {
            Process[] all;
            try
            {
                all = Process.GetProcesses();
            }
            catch (Exception ex)
            {
                Logger.Log.Info($"GameDetection: process list unavailable: {ex.Message}");
                return default;
            }
            var running = new List<RunningProcess>(all.Length);
            string itemGame = null;
            foreach (var p in all)
            {
                try
                {
                    string name = p.ProcessName;
                    running.Add(new RunningProcess(name, (uint)p.Id));
                    if (itemGame == null && ItemGlossary.KnowsProcess(name))
                        itemGame = ItemGlossary.ForWindow(name, p.MainWindowTitle)?.Name;
                }
                catch { /* exited while listing */ }
                finally { p.Dispose(); }
            }
            return (Match(running, chosen: chosen), itemGame);
        }

        public static string Match(IReadOnlyCollection<RunningProcess> running, IEnumerable<GameProcessMatch.TopWindow> windows = null, string chosen = null)
        {
            if (running == null || running.Count == 0) return null;
            foreach (var profile in GameRegionProfile.RegisteredProfiles.OrderByDescending(p => string.Equals(p.GameId, chosen, StringComparison.OrdinalIgnoreCase)))
            {
                var pids = new List<uint>();
                foreach (var p in running)
                    if (GameProcessMatch.NameMatches(profile, p.Name)) pids.Add(p.Id);
                if (pids.Count > 0 && GameProcessMatch.GameProcesses(profile, pids, windows).Count > 0)
                    return profile.GameId;
            }
            return null;
        }
    }

    public static class SessionNotices
    {
        public static bool DeviceLimitReached { get; set; }
    }
}
