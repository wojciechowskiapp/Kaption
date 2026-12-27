using System;
using System.IO;
using GI_Subtitles.Services.Usage;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test;

[TestClass]
public sealed class SubtitleUsageTests
{
    [TestMethod]
    public void BrokenHistoryIsPreservedAndOnlyNewActiveTimeIsRecorded()
    {
        var path = Directory.CreateTempSubdirectory("kaption-usage-");
        try
        {
            var time = new DateTime(2026, 12, 16, 10, 0, 0);
            var usage = new SubtitleUsage(path.FullName);
            usage.Tick("account", "game", time, 0);
            usage.Tick("account", "game", time.AddSeconds(10), 10000);
            usage.Flush();
            File.WriteAllText(path.GetFiles("*.json")[0].FullName, "[{");

            var recovered = new SubtitleUsage(path.FullName);
            recovered.Tick("account", "game", time, 0);
            recovered.BreakInterval();
            recovered.Tick("account", "game", time.AddSeconds(10), 10000);
            recovered.Tick("account", "game", time.AddSeconds(20), 20000);
            recovered.Flush();

            var reopened = new SubtitleUsage(path.FullName);
            reopened.Tick("account", null, time, 0);
            Assert.AreEqual(10L, reopened.Year("account", 2026).Seconds);
            Assert.AreEqual("[{", File.ReadAllText(path.GetFiles("*.corrupt")[0].FullName));
        }
        finally { path.Delete(true); }
    }

    [TestMethod]
    public void ATemporaryWriteFailureDoesNotLoseTheNextMinuteOfActiveSubtitles()
    {
        var path = Directory.CreateTempSubdirectory("kaption-usage-");
        try
        {
            var time = new DateTime(2026, 12, 16, 10, 0, 0);
            string folder = Path.Combine(path.FullName, "usage");
            var usage = new SubtitleUsage(folder);
            usage.Tick("account", "game", time, 0);
            // Block directory creation just for the first periodic save.
            File.WriteAllText(folder, "busy");
            for (int seconds = 10; seconds <= 120; seconds += 10)
            {
                usage.Tick("account", "game", time.AddSeconds(seconds), seconds * 1000);
                if (seconds == 60) File.Delete(folder);
            }
            var reopened = new SubtitleUsage(folder);
            reopened.Tick("account", null, time, 0);
            Assert.AreEqual(120L, reopened.Year("account", 2026).Seconds);
        }
        finally { path.Delete(true); }
    }

    [TestMethod]
    public void LinesAreKeptPerDay_AndAFileFromBeforeThemKeepsItsTime()
    {
        var path = Directory.CreateTempSubdirectory("kaption-usage-");
        try
        {
            var time = new DateTime(2026, 12, 16, 10, 0, 0);
            var usage = new SubtitleUsage(path.FullName);
            usage.Tick("account", "game", time, 0);
            usage.Tick("account", "game", time.AddSeconds(10), 10000);
            usage.Flush();
            string file = path.GetFiles("*.json")[0].FullName;
            File.WriteAllText(file, File.ReadAllText(file).Replace(",\"Lines\":0", ""));

            var newer = new SubtitleUsage(path.FullName);
            newer.Tick("account", null, time, 0);
            newer.Line("account", "game", time);
            newer.Line("account", "game", time.AddDays(1)); // a day with a line and no counted time yet
            newer.Line("other", "game", time);
            newer.Flush();

            var reopened = new SubtitleUsage(path.FullName);
            reopened.Tick("account", null, time, 0);
            var year = reopened.Year("account", 2026);
            Assert.AreEqual((10L, 2L, 1), (year.Seconds, year.Lines, year.Days));
        }
        finally { path.Delete(true); }
    }

    [TestMethod]
    public void AnnualTotalsSplitAtMidnightAndSurviveRestartWithoutSharingAccounts()
    {
        var path = Directory.CreateTempSubdirectory("kaption-usage-");
        try
        {
            var usage = new SubtitleUsage(path.FullName);
            var time = new DateTime(2026, 12, 31, 23, 59, 57);
            usage.Tick("first", "a", time, 0);
            usage.Tick("first", "a", time.AddSeconds(10), 10000);
            usage.Tick("first", "b", time.AddSeconds(20), 20000);
            usage.Tick("first", "b", time.AddSeconds(30), 30000);
            usage.Tick("first", "b", time.AddHours(2), 7200000);
            usage.Tick("first", null, time.AddHours(3), 10800000);
            Assert.AreEqual(3L, usage.Year("first", 2026).Seconds);
            Assert.AreEqual(0L, usage.Year("second", 2027).Seconds);
            var reopened = new SubtitleUsage(path.FullName);
            reopened.Tick("first", null, time, 0);
            var year = reopened.Year("first", 2027);
            Assert.AreEqual(1, year.Days);
            Assert.AreEqual(17L, year.Seconds);
            Assert.AreEqual(7L, year.ByGame["a"]);
            Assert.AreEqual(10L, year.ByGame["b"]);
            reopened.Tick("second", null, time, 0);
            Assert.AreEqual(0L, reopened.Year("second", 2027).Seconds);
            foreach (var file in path.GetFiles()) Assert.IsFalse(File.ReadAllText(file.FullName).Contains("first"));
        }
        finally { path.Delete(true); }
    }
}
