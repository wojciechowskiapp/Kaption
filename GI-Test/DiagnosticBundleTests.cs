// RootOverride isolates log collection from the player's profile.

using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using GI_Subtitles.Common;
using GI_Subtitles.Core.Logging;
using GI_Subtitles.Services;
using GI_Subtitles.Services.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    [TestClass]
    public class DiagnosticBundleTests
    {
        private string _root;

        [TestInitialize]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "kaption-test-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(_root);
            DiagnosticBundle.RootOverride = _root;
        }

        [TestCleanup]
        public void TearDown()
        {
            DiagnosticBundle.RootOverride = null;
            try { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
            catch { }
        }

        private void WriteLog(string name, string content) =>
            File.WriteAllText(Path.Combine(_root, name), content);

        private static async Task<ZipArchive> BuildAsync(string note = null)
        {
            var result = await DiagnosticBundle.CreateAsync(note);
            Assert.IsNotNull(result, "No result returned.");
            Assert.IsTrue(File.Exists(result.FilePath), $"Bundle not written: {result.FilePath}");
            return ZipFile.OpenRead(result.FilePath);
        }

        private static string ReadEntry(ZipArchive zip, string name)
        {
            var entry = zip.GetEntry(name);
            Assert.IsNotNull(entry, $"Bundle has no '{name}'.");
            using (var reader = new StreamReader(entry.Open())) return reader.ReadToEnd();
        }

        [TestMethod]
        public async Task Create_ProducesReadableZipWithCoreArtifacts()
        {
            using (var zip = await BuildAsync())
            {
                var names = zip.Entries.Select(e => e.FullName).ToArray();

                CollectionAssert.Contains(names, "manifest.txt");
                CollectionAssert.Contains(names, "environment.txt");
                CollectionAssert.Contains(names, "state.txt");
                CollectionAssert.Contains(names, "user-note.txt");
                Assert.IsTrue(names.Any(n => n.StartsWith("logs/", StringComparison.Ordinal)),
                    "Bundle contained no logs folder at all.");
            }
        }

        [TestMethod]
        public async Task Create_ManifestCarriesASupportId()
        {
            var result = await DiagnosticBundle.CreateAsync(null);

            // The ID links the uploaded ZIP to its Discord message.
            StringAssert.Matches(result.SupportId,
                new System.Text.RegularExpressions.Regex(@"^KAP-[0-9A-F]{4}-[0-9A-F]{4}$"));

            using (var zip = ZipFile.OpenRead(result.FilePath))
            {
                StringAssert.Contains(ReadEntry(zip, "manifest.txt"), result.SupportId);
            }
        }

        [TestMethod]
        public async Task Create_TwoBundles_GetDistinctSupportIds()
        {
            var first = await DiagnosticBundle.CreateAsync(null);
            var second = await DiagnosticBundle.CreateAsync(null);

            Assert.AreNotEqual(first.SupportId, second.SupportId,
                "Two reports sharing an ID would be indistinguishable in a support thread.");
        }

        [TestMethod]
        public async Task OldArchives_AreCleared_ButNotTheOnesAPlayerNamed()
        {
            string folder = Directory.CreateDirectory(DiagnosticBundle.OutputDirectory).FullName;
            string own = Path.Combine(folder, "Kaption-diagnostics-before-reinstall.zip");
            string[] old = [.. Enumerable.Range(1, 6).Select(i => Path.Combine(folder, $"Kaption-diagnostics-2026010{i}-1200-KAP-0000-000{i}.zip"))];
            foreach (string file in old.Append(own))
            {
                File.WriteAllText(file, "");
                File.SetLastWriteTimeUtc(file, new DateTime(2026, 1, 1).AddHours(Array.IndexOf(old, file)));
            }
            try
            {
                await DiagnosticBundle.CreateAsync(null);
                Assert.IsTrue(File.Exists(own));
                CollectionAssert.AreEqual(new[] { false, false, true, true, true, true }, old.Select(File.Exists).ToArray());
            }
            finally { foreach (string file in old.Append(own)) File.Delete(file); }
        }

        [TestMethod]
        public async Task Create_CollectsTheKnownLogFiles()
        {
            WriteLog("app.log", "[INFO ] engine ready");
            WriteLog("app.log.1", "[INFO ] previous session");
            WriteLog("crash.log", "FATAL: something exploded");

            using (var zip = await BuildAsync())
            {
                StringAssert.Contains(ReadEntry(zip, "logs/app.log"), "engine ready");
                StringAssert.Contains(ReadEntry(zip, "logs/app.log.1"), "previous session");
                StringAssert.Contains(ReadEntry(zip, "logs/crash.log"), "something exploded");
            }
        }

        [TestMethod]
        public async Task Create_ReadsALogThatIsStillOpenForWriting()
        {
            // log4net keeps app.log open for the process lifetime, so the collector needs FileShare.ReadWrite.
            string logPath = Path.Combine(_root, "app.log");
            using (var held = new FileStream(logPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            {
                var writer = new StreamWriter(held) { AutoFlush = true };
                writer.WriteLine("[INFO ] written while the handle is still open");

                using (var zip = await BuildAsync())
                {
                    StringAssert.Contains(ReadEntry(zip, "logs/app.log"), "still open");
                }
            }
        }

        [TestMethod]
        public async Task Create_OversizedLog_IsTrimmedAndSaysSo()
        {
            // Mark truncation so missing entries are not mistaken for gaps in logging.
            WriteLog("crash.log", new string('x', 5 * 1024 * 1024));

            var result = await DiagnosticBundle.CreateAsync(null);
            using (var zip = ZipFile.OpenRead(result.FilePath))
            {
                StringAssert.Contains(ReadEntry(zip, "logs/crash.log"), "[trimmed:");
            }
            Assert.IsTrue(result.Notes.Any(n => n.Contains("trimmed")),
                "Trimming happened but was not reported in the bundle notes.");
        }

        [TestMethod]
        public async Task Create_NoLogsAtAll_StillProducesAUsableBundle()
        {
            // Distinguish a fresh install with no logs from a failed collector.
            var result = await DiagnosticBundle.CreateAsync(null);

            using (var zip = ZipFile.OpenRead(result.FilePath))
            {
                StringAssert.Contains(ReadEntry(zip, "logs/README.txt"), "No log files");
            }
            Assert.IsTrue(result.Notes.Any(n => n.Contains("no log files")),
                "The absence of logs should be recorded, not passed over in silence.");
        }

        [TestMethod]
        public async Task Create_ExcludesTranscriptExports()
        {
            // Transcripts are user-initiated exports of game dialogue, not
            // diagnostics — they are deliberately not collected.
            Directory.CreateDirectory(Path.Combine(_root, "logs"));
            File.WriteAllText(Path.Combine(_root, "logs", "transcript_2026-08-17_101500.txt"), "dialogue");

            using (var zip = await BuildAsync())
            {
                Assert.IsFalse(zip.Entries.Any(e => e.FullName.Contains("transcript_")),
                    "A transcript export leaked into the bundle.");
            }
        }

        [TestMethod]
        public async Task Create_UserNoteIsPreserved()
        {
            const string note = "Subtitles stopped appearing after I alt-tabbed back into the game.";

            using (var zip = await BuildAsync(note))
            {
                Assert.AreEqual(note, ReadEntry(zip, "user-note.txt").Trim());
            }
        }

        [TestMethod]
        public async Task Create_RedactsEverythingItWrites()
        {
            // Free-form notes need the same redaction as logs.
            const string note = "my token is eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJhIn0.c2ln and I am at C:\\Users\\player\\Desktop";

            using (var zip = await BuildAsync(note))
            {
                string text = ReadEntry(zip, "user-note.txt");
                Assert.IsFalse(text.Contains("eyJhbGci"), "A token reached the bundle.");
                Assert.IsFalse(text.Contains("player"), "A Windows username reached the bundle.");
            }
        }

        [TestMethod]
        public async Task Create_RedactsSecretsInsideCollectedLogs()
        {
            const string player = "Zdzislawa", line = "The wind remembers you";
            WriteLog("Config.json", "{ \"PlayerName\": \"" + player + "\", \"Game\": \"Genshin\" }");
            WriteLog("app.log",
                "[INFO ] Time：2026-12-22 20:00:00,000 Content：auth ok for player@example.com from C:\\Users\\player\\AppData\n" +
                // Detailed logs can put the second dialogue row on a separate line.
                $"[DEBUG] Time：2026-12-22 20:00:01,000 Content：OCR Content: {player}\n{line}\n" +
                $"[INFO ] Time：2026-12-22 20:00:02,000 Content：hello {player}, engine ready\n");
            Directory.CreateDirectory(Path.Combine(_root, "logs"));
            File.WriteAllText(Path.Combine(_root, "logs", "dialogue_2026-12-22.txt"), $"[20:00:01] {player}: {line}");
            LogBuffer.Add(DateTime.Now, "DEBUG", Logger.Dialogue($"HOT CACHE HIT for \"{player}\n{line}\""));

            using (var zip = await BuildAsync())
            {
                string text = ReadEntry(zip, "logs/app.log");
                Assert.IsFalse(text.Contains("player@"), "An email survived inside a collected log.");
                Assert.IsFalse(text.Contains("Users\\player"), "A username survived inside a collected log.");
                StringAssert.Contains(text, "@example.com", "The domain should be kept for triage.");
                StringAssert.Contains(text, "engine ready", "The record after a dialogue line is kept.");
                foreach (var entry in zip.Entries)
                {
                    string all = ReadEntry(zip, entry.FullName);
                    Assert.IsFalse(all.Contains(line), $"A dialogue line reached {entry.FullName}.");
                    Assert.IsFalse(all.Contains(player), $"The player's name reached {entry.FullName}.");
                }
            }

            // Only the player's choice for this one file puts the dialogue in, and the name stays out even then.
            var chosen = await DiagnosticBundle.CreateAsync(null, includeDialogue: true);
            using (var zip = ZipFile.OpenRead(chosen.FilePath))
            {
                StringAssert.Contains(ReadEntry(zip, "logs/dialogue_2026-12-22.txt"), line);
                Assert.IsFalse(zip.Entries.Any(e => ReadEntry(zip, e.FullName).Contains(player)), "The name went out with the dialogue.");
            }
        }

        [TestMethod]
        public async Task TheReportStaysReadable_WhateverThePlayerIsCalled()
        {
            WriteLog("Config.json", "{ \"PlayerName\": \"False\" }");
            WriteLog("app.log", "[INFO ] Time：2026-12-22 20:00:00,000 Content：hello False\n");
            using var zip = await BuildAsync();
            using var report = System.Text.Json.JsonDocument.Parse(ReadEntry(zip, "report.json"));
            Assert.AreEqual(System.Text.Json.JsonValueKind.Object, report.RootElement.GetProperty("app").ValueKind);
            Assert.IsFalse(ReadEntry(zip, "logs/app.log").Contains("False"), "elsewhere the name still goes");
        }

        [TestMethod]
        public void DialogueHistory_ChangesFileAtMidnight()
        {
            // A session can cross midnight while still writing to the previous day's log.
            var evening = new DateTime(2026, 12, 31, 23, 59, 58);
            DialogueLog.Write(_root, evening, "Paimon", "Good night");
            DialogueLog.Write(_root, evening.AddSeconds(4), "Paimon", "Good morning");

            StringAssert.Contains(File.ReadAllText(DialogueLog.FileFor(_root, evening)), "Good night");
            string nextDay = File.ReadAllText(Path.Combine(_root, "dialogue_2027-01-01.txt"));
            StringAssert.Contains(nextDay, "Good morning");
            Assert.IsFalse(nextDay.Contains("Good night"));
        }

        [TestMethod]
        public async Task Create_SurvivesAStateProviderThatThrows()
        {
            DiagnosticBundle.RegisterStateProvider(
                "ZZ deliberately broken probe", () => throw new InvalidOperationException("boom"));

            using (var zip = await BuildAsync())
            {
                string text = ReadEntry(zip, "state.txt");
                StringAssert.Contains(text, "ZZ deliberately broken probe");
                StringAssert.Contains(text, "boom");
            }
        }

        [TestMethod]
        public async Task Create_ReportsRegisteredState()
        {
            DiagnosticBundle.RegisterStateProvider("AA test probe", () => "engine=Ready");

            using (var zip = await BuildAsync())
            {
                StringAssert.Contains(ReadEntry(zip, "state.txt"), "engine=Ready");
            }
        }
    }
}
