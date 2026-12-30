using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using GI_Subtitles.Common;
using GI_Subtitles.Services.Games;

namespace GI_Subtitles.Services.Data
{
    /// <summary>
    /// Files Kaption wrote and does not need any more. Runs in the background after the subtitles are loaded.
    /// Only exact names Kaption gave: a player may keep files of their own in these folders.
    /// </summary>
    internal static partial class Leftovers
    {
        private static readonly TimeSpan DialogueLogsKept = TimeSpan.FromDays(365);

        private static readonly string[] RawTables = ["DialogExcelConfigData.json", "NpcExcelConfigData.json",
            "TalkExcelConfigData_0.json", "TalkExcelConfigData_1.json", "MainQuestExcelConfigData.json"];

        [GeneratedRegex(@"^\w+-\w+-[0-9A-F]{64}\.gsmx\.gisub$", RegexOptions.CultureInvariant)]
        private static partial Regex LocalIndexName();

        private static bool IsDialogueLog(FileInfo file) => DateTime.TryParseExact(file.Name, "'dialogue_'yyyy-MM-dd'.txt'",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

        private static FileInfo[] In(string folder, string pattern)
        {
            try { return Directory.Exists(folder) ? new DirectoryInfo(folder).GetFiles(pattern) : []; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Log.Warn($"Clean-up skipped {folder}: {ex.Message}");
                return [];
            }
        }

        /// <summary>Returns the bytes that came back.</summary>
        public static long Remove(string root, DateTime now)
        {
            var files = new List<FileInfo>(In(root, "screenshot_log.txt"));
            foreach (string game in GameRegistry.Current.Manifests.Select(m => Path.Combine(root, m.GameId)).Where(Directory.Exists))
            {
                // Unused search indexes can occupy 371 MB per game.
                files.AddRange(In(game, "*.gsmx.gisub").Concat(In(game, "*.kmx.gisub")).Where(file => GameDataPaths.IsBuiltFromMaps(file.Name)));
                files.AddRange(In(Path.Combine(game, "LocalSubtitles"), "*.gsmx.gisub").Where(file => LocalIndexName().IsMatch(file.Name)));
                // The game's raw tables, 255 MB for Genshin: only a graph built on this PC needs them, and the bundle replaced it.
                if (File.Exists(Path.Combine(game, "DialogGraph.gisub")))
                    files.AddRange(RawTables.Select(name => new FileInfo(Path.Combine(game, "cache", name))).Where(file => file.Exists));
            }
            files.AddRange(In(Path.Combine(root, "logs"), "dialogue_*.txt").Where(file => IsDialogueLog(file) && now - file.LastWriteTime > DialogueLogsKept));

            long freed = 0;
            foreach (var file in files)
                try
                {
                    long size = file.Length;
                    file.Delete();
                    freed += size;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // the next start tries again
            if (freed > 0) Logger.Log.Info($"Removed files of older versions: {freed / 1_000_000:N0} MB.");
            return freed;
        }
    }
}
