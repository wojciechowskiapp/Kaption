using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Core.Logging;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Diagnostics;
using GI_Subtitles.Services.Network;
using GI_Subtitles.Services.Translation;
using GI_Subtitles.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    [TestClass]
    public class PlayerReportTests
    {
        private static JsonElement Built(ReportFor purpose, string player, params (string, Func<ReportFor, JsonNode>)[] parts)
        {
            string text = PlayerReport.Build(purpose, parts, DiagnosticBundle.PlayerNamePattern(player));
            Assert.IsTrue(text.Length <= PlayerReport.MaxChars, $"{text.Length} characters");
            return JsonDocument.Parse(text).RootElement;
        }

        [TestMethod]
        public void AFailingPartCostsOnlyItself()
        {
            var report = Built(ReportFor.Run, null,
                ("pc", _ => new JsonObject { ["cores"] = 8 }),
                ("reader", _ => throw new InvalidOperationException("not ready")),
                ("ctrl_q", _ => null));
            Assert.AreEqual(8, report.GetProperty("pc").GetProperty("cores").GetInt32());
            Assert.AreEqual("reader: InvalidOperationException", report.GetProperty("failed")[0].GetString());
            Assert.IsFalse(report.TryGetProperty("ctrl_q", out _), "an empty part is left out");
        }

        [TestMethod]
        public void EveryTextIsScrubbed_NestedOnesToo()
        {
            var report = Built(ReportFor.Note, "Aether",
                ("x", _ => new JsonObject
                {
                    ["error"] = @"cannot read C:\Users\Jan Kowalski\AppData\pack.gisub for jan@example.com",
                    ["reader"] = @"FileNotFoundException: 'D:\Gry Jana\Kaption\models\det.onnx' is missing",
                    ["list"] = new JsonArray("Hello, Aether!", new JsonObject { ["token"] = "Bearer abcdefghijklmnopqrstuvwxyz" }, "「Aetherさん、ありがとう」", "Aetheria"),
                }));
            string text = report.GetRawText();
            foreach (string secret in new[] { "Kowalski", "jan@", "Aether,", "Aether!", "Aetherさん", "abcdefghijklmnop", "Gry Jana" })
                Assert.IsFalse(text.Contains(secret), $"{secret} in {text}");
            StringAssert.Contains(text, "Aetheria", "a longer word is not the name");
        }

        [TestMethod]
        public void TooLong_LosesTheOldestProblemsFirst_AndKeepsTheNumbers()
        {
            var report = Built(ReportFor.Run, null,
                ("reading", _ => new JsonObject { ["median_ms"] = 42 }),
                ("problems", _ => new JsonArray(Enumerable.Range(0, 100).Select(i => (JsonNode)$"{i} {new string('ż', 350)}").ToArray())));
            Assert.AreEqual(42, report.GetProperty("reading").GetProperty("median_ms").GetInt32());
            var problems = report.GetProperty("problems");
            StringAssert.StartsWith(problems[problems.GetArrayLength() - 1].GetString(), "99 ", "the newest stays");
        }

        [TestMethod]
        public void MissedLinesAreGameText_OnlyWithANoteThePlayerSends()
        {
            RunStats.Default.Outcome(ReadOutcome.Unmatched, "A line no pack has, for this test");
            using var note = JsonDocument.Parse(PlayerReport.Build(ReportFor.Note));
            using var run = JsonDocument.Parse(PlayerReport.Build(ReportFor.Run));
            StringAssert.Contains(note.RootElement.GetProperty("missed").GetRawText(), "for this test");
            Assert.IsFalse(run.RootElement.TryGetProperty("missed", out _), "the automatic report holds no game text");
            foreach (string part in new[] { "app", "pc", "reading" })
                Assert.IsTrue(run.RootElement.TryGetProperty(part, out _), $"{part}: {run.RootElement.GetRawText()}");
        }

        [TestMethod]
        public void Problems_AreGrouped_WithoutDialogueOrInfo()
        {
            DateTime t = new(2026, 12, 29, 10, 0, 0);
            var problems = PlayerReport.Problems(new[]
            {
                new LogEntry(t, "INFO", "started"),
                new LogEntry(t, "WARN", "read took 1500 ms"),
                new LogEntry(t.AddSeconds(1), "WARN", GI_Subtitles.Common.Logger.Dialogue("Paimon: hello")),
                new LogEntry(t.AddSeconds(2), "WARN", "read took 1700 ms\n   at Somewhere"),
                new LogEntry(t.AddSeconds(3), "ERROR", "pack is broken"),
            });
            CollectionAssert.AreEqual(new[] { "10:00:02 WARN x2 read took 1700 ms", "10:00:03 ERROR pack is broken" },
                problems.Select(p => p.GetValue<string>()).ToArray());
        }

        [TestMethod]
        public void Settings_OnlyTheListedOnesThePlayerChanged()
        {
            var store = new MemorySettingsStore().With("Size", (object)30).With("PlayerName", "Aether").With("ShowcaseUid_Genshin", "700000001");
            var settings = PlayerReport.SettingsOf(store, store.Values.ContainsKey);
            Assert.AreEqual("""{"Size":"30"}""", settings.ToJsonString());
            foreach (string key in PlayerReport.SettingKeys)
                Assert.IsFalse(key.Contains("Uid") || key.Contains("Name") || key.Contains("Token"), key);
        }

        [TestMethod]
        public void ALineStillBeingTyped_IsNotAMissOnceItIsFound()
        {
            var stats = new RunStats();
            stats.Outcome(ReadOutcome.Unmatched, "The wind is ri");
            stats.Outcome(ReadOutcome.Unmatched, "The wind is rising to");
            stats.Outcome(ReadOutcome.Matched, "The wind is rising today, traveler.");
            Assert.AreEqual(0, stats.Reading()["lines_missing"].GetValue<int>());

            stats.Outcome(ReadOutcome.Unmatched, "Nobody translated this one.");
            Assert.AreEqual(1, stats.Reading()["lines_missing"].GetValue<int>(), "still on screen");
            stats.Outcome(ReadOutcome.Matched, "Another line that is known.");
            stats.Outcome(ReadOutcome.Unmatched, "Another line that ls kn0wn.");
            stats.Outcome(ReadOutcome.Matched, "Another line that is known.");
            Assert.AreEqual(1, stats.Reading()["lines_missing"].GetValue<int>(), "a line that was found and then misread is no miss");
            CollectionAssert.AreEqual(new[] { "Nobody translated this one." }, stats.Misses());
        }

        [TestMethod]
        public void TwoLinesThatBeginAlike_AreTwoMisses()
        {
            var stats = new RunStats();
            stats.Outcome(ReadOutcome.Matched, "Thank you for coming.");
            stats.Outcome(ReadOutcome.Unmatched, "Thank you for waiting.");
            stats.Outcome(ReadOutcome.Unmatched, "Thank you for your help, traveler.");
            Assert.AreEqual(2, stats.Reading()["lines_missing"].GetValue<int>());
            CollectionAssert.AreEqual(new[] { "Thank you for waiting.", "Thank you for your help, traveler." }, stats.Misses());
        }

        [TestMethod]
        public void TextReadWithoutTheGameInFront_IsCounted_NeverKept()
        {
            var stats = new RunStats();
            stats.Outcome(ReadOutcome.Unmatched, "See you at the doctor's at five?", gameInFront: false);
            stats.Outcome(ReadOutcome.Ignored, "I will tell mum about it tonight.", unnamedMiss: true, gameInFront: false);
            stats.Outcome(ReadOutcome.Matched, "A line of the game.");
            Assert.AreEqual(0, stats.Misses().Length);
            Assert.AreEqual(1, stats.Reading()["outcomes"]["Unmatched"].GetValue<long>());
        }

        [TestMethod]
        public void ALineWithoutASpeaker_IsCountedApart()
        {
            var stats = new RunStats();
            stats.Outcome(ReadOutcome.Ignored, "Night fell over the harbour.", unnamedMiss: true);
            stats.Outcome(ReadOutcome.Ignored, "Lv. 90");
            stats.Outcome(ReadOutcome.Matched, "Is anybody there?");
            JsonObject r = stats.Reading();
            Assert.AreEqual("0/1", $"{r["lines_missing"]}/{r["lines_missing_unnamed"]}");
            Assert.AreEqual("""{"Ignored":2,"Matched":1}""", Sorted(r["outcomes"]));

            var none = new SubtitleResolution { Source = ResolutionSource.Matcher };
            Assert.IsTrue(SessionEvidence.IsUnnamedMiss("Night fell over the harbour.", "", none, gameUi: false));
            Assert.IsFalse(SessionEvidence.IsUnnamedMiss("Night fell over the harbour.", "Kaeya", none, gameUi: false), "an ordinary miss");
            Assert.IsFalse(SessionEvidence.IsUnnamedMiss("Lv. 90", "", none, gameUi: false));

            static string Sorted(JsonNode o) => new JsonObject(o.AsObject().OrderBy(p => p.Key).Select(p => KeyValuePair.Create(p.Key, p.Value.DeepClone()))).ToJsonString();
        }

        [TestMethod]
        public void TimeThatReadNothing_GoesToItsReason()
        {
            var stats = new RunStats();
            stats.GameFrame(false, 0); stats.Held(HeldBy.GameNotInFront, 1500); stats.Held(HeldBy.GameNotInFront, 3000);
            stats.Held(HeldBy.SubtitlesOnDialogue, 60_000); // subtitles were off in between
            stats.Held(HeldBy.SubtitlesOnDialogue, 61_000); stats.NoPicture(62_000);
            stats.GateClosed("engine"); stats.GateClosed("engine");
            JsonObject r = stats.Reading();
            Assert.AreEqual("""{"SubtitlesOnDialogue":1,"GameNotInFront":3}""", r["held_s"].ToJsonString());
            Assert.AreEqual("1/1", $"{r["in_front_s"]}/{r["no_picture"]}");
            Assert.AreEqual("""{"engine":2}""", r["start_stopped_by"].ToJsonString());
        }

        [TestMethod]
        public void OnlyTheNewestMissesAreKept()
        {
            var stats = new RunStats();
            for (int i = 0; i < 25; i++) stats.Outcome(ReadOutcome.Unmatched, new string((char)('a' + i), 300));
            string[] kept = stats.Misses();
            Assert.AreEqual(RunStats.KeptMisses, kept.Length, "with the one on screen");
            StringAssert.StartsWith(kept[^1], "yyy");
            Assert.AreEqual(25, stats.Reading()["lines_missing"].GetValue<int>());
        }

        [TestMethod]
        public void Percentiles_AreRightToFivePercent_AndTheDelayIgnoresLongPauses()
        {
            var stats = new RunStats();
            for (int i = 1; i <= 100; i++) stats.Read(i * 10);
            stats.ReadTimedOut(15_000);
            JsonObject r = stats.Reading();
            Assert.AreEqual(510, r["median_ms"].GetValue<int>(), 510 * 0.06);
            Assert.AreEqual(910, r["p90_ms"].GetValue<int>(), 910 * 0.06);
            Assert.AreEqual(15_000, r["longest_ms"].GetValue<int>());
            Assert.AreEqual(1, r["timeouts"].GetValue<int>());

            stats.LineShown(800);
            stats.LineShown(null);
            stats.LineShown(300_000);
            r = stats.Reading();
            Assert.AreEqual(3, r["lines_found"].GetValue<int>());
            Assert.AreEqual(800, r["delay_p90_ms"].GetValue<int>(), 800 * 0.06);
        }

        [TestMethod]
        public void AClippedLineCountsOnce_AndTimeInFrontSkipsPauses()
        {
            var stats = new RunStats();
            stats.LineClipped("long"); stats.LineClipped("long"); stats.LineClipped("other");
            stats.GameFrame(false, 0); stats.GameFrame(true, 1000); stats.GameFrame(false, 2000); stats.GameFrame(false, 60_000);
            JsonObject r = stats.Reading();
            Assert.AreEqual(2, r["lines_clipped"].GetValue<int>());
            Assert.AreEqual(2, r["in_front_s"].GetValue<long>());
            Assert.AreEqual(1, r["black_frames"].GetValue<int>());
        }

        private static readonly string Folder = Directory.CreateTempSubdirectory("kaption-run-").FullName;

        [ClassCleanup]
        public static void RemoveFolder() => Directory.Delete(Folder, true);

        private sealed class Line
        {
            public DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(1);
            public bool Allowed = true;
            public string Device = "device-1";
            public Exception Fails;
            public Action WhileBuilding;
            public readonly List<string> Sent = new();
            public readonly string File = Path.Combine(Folder, Guid.NewGuid().ToString("N") + ".json");
            public PlayerReportSender Sender(long session = 1, string report = "{}") => new(() => Allowed, () => "jwt", () => Device,
                () =>
            {
                var built = new RunReport(session, "WuWa", "2.9.3.0", Device, report);
                WhileBuilding?.Invoke();
                return built;
            }, (_, r, _) =>
            {
                if (Fails != null) throw Fails;
                Sent.Add($"{r.Session} {r.Report}");
                return Task.CompletedTask;
            }, () => Now, () => File);
        }

        [TestMethod]
        public async Task TheLastNumbersOfARun_GoWithTheNextStart_Once()
        {
            var line = new Line();
            line.Sender(7, "last").KeepForNextStart();
            line.Fails = new ApiUnavailableException("offline", null);
            var next = line.Sender(8);
            Assert.IsFalse(await next.SendWaitingAsync());
            Assert.IsTrue(File.Exists(line.File), "offline: it waits");
            line.Fails = null;
            Assert.IsTrue(await next.SendWaitingAsync());
            Assert.IsFalse(await next.SendWaitingAsync());
            CollectionAssert.AreEqual(new[] { "7 last" }, line.Sent);
            Assert.IsTrue(await next.SendAsync(), "the run's own report is not held back by it");
        }

        [TestMethod]
        public async Task RunsWithoutAConnection_LoseNoneOfTheNewestFew()
        {
            var line = new Line { Fails = new ApiUnavailableException("offline", null) };
            for (int run = 1; run <= PlayerReportSender.MaxWaiting + 2; run++)
            {
                var sender = line.Sender(run, "last");
                Assert.IsFalse(await sender.SendWaitingAsync());
                sender.KeepForNextStart();
                sender.KeepForNextStart(); // the window closes, then the process ends: one report
            }
            line.Fails = null;
            Assert.IsTrue(await line.Sender(99).SendWaitingAsync());
            CollectionAssert.AreEqual(new[] { "3 last", "4 last", "5 last", "6 last", "7 last" }, line.Sent);
            Assert.IsFalse(File.Exists(line.File));
        }

        [TestMethod]
        public async Task AYesTakenBackWhileTheReportIsBuilt_SendsNothing()
        {
            var line = new Line();
            line.WhileBuilding = () => line.Allowed = false;
            Assert.IsFalse(await line.Sender().SendAsync());
            line.Allowed = true;
            line.WhileBuilding = () => line.Device = "another account";
            Assert.IsFalse(await line.Sender().SendAsync());
            Assert.AreEqual(0, line.Sent.Count);
        }

        [TestMethod]
        public async Task TheLastNumbers_AreDroppedWithoutTheYesOrOnAnotherAccount()
        {
            var line = new Line();
            line.Sender().KeepForNextStart();
            line.Allowed = false;
            Assert.IsFalse(await line.Sender().SendWaitingAsync());
            Assert.IsFalse(File.Exists(line.File), "the yes was taken back");
            line.Sender().KeepForNextStart();
            Assert.IsFalse(File.Exists(line.File), "nothing is kept without it");

            line.Allowed = true;
            line.Sender().KeepForNextStart();
            line.Device = "device-2";
            Assert.IsFalse(await line.Sender().SendWaitingAsync());
            Assert.IsFalse(File.Exists(line.File));
            Assert.AreEqual(0, line.Sent.Count);

            line.Sender(line.Now.ToUnixTimeSeconds() - 5).KeepForNextStart();
            Assert.IsFalse(File.Exists(line.File), "opened and closed at once");
        }

        [TestMethod]
        public async Task NothingIsBuiltOrSentWithoutTheYes()
        {
            var line = new Line { Allowed = false };
            Assert.IsFalse(await line.Sender().SendAsync());
            Assert.AreEqual(0, line.Sent.Count);
        }

        [TestMethod]
        public async Task StopsInARow_SendOneReport()
        {
            var line = new Line();
            var sender = line.Sender();
            Assert.IsTrue(await sender.SendAsync());
            line.Now += TimeSpan.FromMinutes(1);
            Assert.IsFalse(await sender.SendAsync());
            line.Now += PlayerReportSender.MinGap;
            Assert.IsTrue(await sender.SendAsync());
        }

        [TestMethod]
        public async Task ARefusalEndsTheRun_ANetworkFailureDoesNot()
        {
            var line = new Line { Fails = new ApiUnavailableException("offline", null) };
            var sender = line.Sender();
            Assert.IsFalse(await sender.SendAsync());
            line.Now += PlayerReportSender.Every;
            line.Fails = null;
            Assert.IsTrue(await sender.SendAsync(), "back online");

            line.Now += PlayerReportSender.Every;
            line.Fails = new ApiValidationException(HttpStatusCode.TooManyRequests, new ApiError());
            Assert.IsFalse(await sender.SendAsync());
            line.Now += PlayerReportSender.Every;
            line.Fails = new ApiValidationException(HttpStatusCode.NotFound, new ApiError());
            Assert.IsFalse(await sender.SendAsync());
            line.Now += PlayerReportSender.Every;
            line.Fails = null;
            Assert.IsFalse(await sender.SendAsync(), "an older server has no such address: not asked again");
        }

        [TestMethod]
        public void AStepThatFailsAsKaptionCloses_CostsOnlyItself()
        {
            var ran = new List<string>();
            GI_Subtitles.Common.CloseSteps.Run(
                ("report", () => ran.Add("report")),
                ("not there yet", () => ((string)null).Trim()),
                ("tray icon", () => ran.Add("tray icon")));
            CollectionAssert.AreEqual(new[] { "report", "tray icon" }, ran);
        }

        [TestMethod]
        public void AFullLengthNoteWithACategory_StaysWithinTheServersLimit()
        {
            string full = new('a', 2000);
            string sent = SendFeedbackWindow.WithCategory("Bug", full);
            Assert.AreEqual(full, sent, "every word of the note arrives; the tag gives way");
            Assert.AreEqual("[Idea] short", SendFeedbackWindow.WithCategory("Idea", "short"));
            Assert.AreEqual("short", SendFeedbackWindow.WithCategory(null, "short"));
        }

        [TestMethod]
        public async Task AFilesName_GoesInTheBody_NeverInTheAddress()
        {
            using var form = KaptionApiClient.FeedbackFileForm("zrzut \"ą\".png", new byte[] { 65, 66 });
            string boundary = form.Headers.ContentType.Parameters.Single(p => p.Name == "boundary").Value.Trim('"');
            // The Worker's own test sends exactly this form (backend/test-workers/player-reports.test.ts).
            Assert.AreEqual($"--{boundary}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Disposition: form-data; name=\"name\"\r\n\r\n"
                + $"zrzut \"ą\".png\r\n--{boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"file\"\r\n\r\nAB\r\n--{boundary}--\r\n",
                await form.ReadAsStringAsync());
            Assert.IsNotNull(form.Headers.ContentLength, "the server refuses a body whose length it does not know");
        }

        [TestMethod]
        public async Task OnlyFilesTheServerTakes_AsTheyWereWhenAdded()
        {
            string dir = Directory.CreateTempSubdirectory("kaption-note-").FullName;
            try
            {
                string Make(string name, int bytes)
                {
                    string path = Path.Combine(dir, name);
                    using var f = File.Create(path);
                    f.SetLength(bytes);
                    return path;
                }
                string picture = Make("Shot.PNG", 10);
                var (file, refusal) = await SendFeedbackWindow.TakeFileAsync(picture, 0);
                Assert.IsNull(refusal);
                File.WriteAllText(picture, "something private, saved over it before Send");
                CollectionAssert.AreEqual(new byte[10], file.Content, "what the player picked is what goes");

                foreach (var (path, added) in new[]
                {
                    (Make("tool.exe", 10), 0), (Make("noextension", 10), 0), (Make("empty.txt", 0), 0), (Path.Combine(dir, "gone.txt"), 0),
                    (Make("big.zip", 10 * 1024 * 1024 + 1), 0), (Make("fifth.txt", 10), 4),
                })
                {
                    (file, refusal) = await SendFeedbackWindow.TakeFileAsync(path, added);
                    Assert.IsNull(file, path);
                    Assert.IsNotNull(refusal, path);
                }
            }
            finally { Directory.Delete(dir, true); }
        }
    }
}
