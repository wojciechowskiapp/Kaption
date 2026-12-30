using System;
using System.IO;
using System.Linq;
using GI_Subtitles.Services.Data;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    // Only remove files from the player's folder when no version still reads them.
    [TestClass]
    public class LeftoversTests
    {
        [TestMethod]
        public void OnlyFilesNoVersionReads_AreRemoved()
        {
            string root = Directory.CreateTempSubdirectory("kaption-leftovers-").FullName;
            try
            {
                var now = new DateTime(2026, 12, 29);
                void Write(string path, DateTime? at = null)
                {
                    path = Path.Combine(root, path);
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    File.WriteAllText(path, "12345");
                    File.SetLastWriteTime(path, at ?? now);
                }
                string[] kept =
                [
                    "Config.json", "app.log", "logs/dialogue_2026-01-05.txt", "Genshin/TextMapPL.gisub", "Genshin/TextMapEN.json",
                    "Genshin/DialogGraph.gisub", "Genshin/cache/note.txt", "StarRail/cache/TalkExcelConfigData_0.json",
                    // the player's own files, whatever they look like
                    "logs/dialogue_favourites.txt", "Genshin/cache/MyExcelConfigDataBackup.json", "Genshin/LocalSubtitles/mine.gsmx.gisub",
                    "mine.gsmx.gisub", "Genshin/mine.gsmx.gisub", "Genshin/TextMapEN_TextMapPL.backup.gsmx.gisub", "Genshin/TextMapEN_TextMapPLold.gsmx.gisub", "WuWa/mine.kmx.gisub",
                    "TextMapEN_TextMapPL.gsmx.gisub", "Backups/TextMapEN_TextMapPL.gsmx.gisub", "Backups/TextMapEN_TextMapPL.kmx.gisub",
                    "Backups/DialogGraph.gisub", "Backups/cache/DialogExcelConfigData.json",
                ];
                foreach (string file in kept) Write(file, now.AddDays(file.Contains("2026-01") ? -300 : -900));
                string[] gone =
                [
                    "Genshin/TextMapEN_TextMapPL.gsmx.gisub", "Genshin/TextMapEN_TextMapPL.v2.gsmx.gisub", "WuWa/TextMapEN_TextMapPL.kmx.gisub", "Genshin/cache/DialogExcelConfigData.json",
                    "StarRail/TextMapEN_TextMapPL_TextMapDE.gsmx.gisub",
                    "screenshot_log.txt", $"Genshin/LocalSubtitles/EN-PL-{new string('A', 64)}.gsmx.gisub",
                ];
                foreach (string file in gone) Write(file);
                Write("logs/dialogue_2025-12-01.txt", now.AddDays(-393));

                Assert.AreEqual(5 * (gone.Length + 1), Leftovers.Remove(root, now));
                Assert.AreEqual(0, Leftovers.Remove(root, now));
                CollectionAssert.AreEquivalent(kept, Directory.GetFiles(root, "*", SearchOption.AllDirectories)
                    .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/')).ToArray());
            }
            finally { Directory.Delete(root, true); }
        }
    }
}
