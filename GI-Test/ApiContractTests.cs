// App fixtures must match the JSON schemas used to check Worker responses.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using GI_Subtitles.Common;
using GI_Subtitles.Services.Codes;
using GI_Subtitles.Services.Network;
using Json.Schema;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    [TestClass]
    public class ApiContractTests
    {
        private const string Codes = "app-codes.schema.json";
        private const string Overlay = "community-overlay.schema.json";
        private const string LicenseFiles = "license-files.schema.json";
        private const string HeartbeatRequest = "license-heartbeat-request.schema.json";

        // Building a schema registers its $id, so build it only once.
        private static readonly ConcurrentDictionary<string, JsonSchema> Schemas = new();

        // Public checkouts omit contracts. Skip here so a negative test cannot mistake the skip
        // for a validation error.
        [TestInitialize]
        public void TheContractsAreInThisCheckout()
        {
            string root = RenderTestKit.RepoRoot();
            if (root == null) Assert.Inconclusive("GI-Subtitles.sln not found above the test binaries");
            if (!Directory.Exists(Path.Combine(root, "contracts", "api")))
                Assert.Inconclusive("contracts/api is not in this checkout (the public source mirror).");
        }

        private static string Root() =>
            RenderTestKit.RepoRoot() ?? throw new AssertInconclusiveException("GI-Subtitles.sln not found above the test binaries");

        private static string ContractsDir() => Path.Combine(Root(), "contracts", "api");

        private static string Fixture(string name) => File.ReadAllText(Path.Combine(Root(), "GI-Test", "Fixtures", "api", name));

        private static JsonSchema Schema(string file) =>
            Schemas.GetOrAdd(file, f => JsonSchema.FromText(File.ReadAllText(Path.Combine(ContractsDir(), f))));

        private static void AssertMatches(string schemaFile, string json, string label)
        {
            using var doc = JsonDocument.Parse(json);
            var result = Schema(schemaFile).Evaluate(doc.RootElement, new EvaluationOptions { OutputFormat = OutputFormat.List, RequireFormatValidation = true });
            if (result.IsValid) return;
            var lines = (result.Details ?? new List<EvaluationResults>())
                .Where(d => d.Errors is { Count: > 0 })
                .SelectMany(d => d.Errors.Select(e => $"  {d.InstanceLocation} ({d.EvaluationPath}): {e.Key}: {e.Value}"));
            Assert.Fail($"{label} does not match contracts/api/{schemaFile}:\n{string.Join("\n", lines)}");
        }

        [TestMethod]
        public void TheAppsContractsAreTheOnesCheckedHere()
        {
            using var index = JsonDocument.Parse(File.ReadAllText(Path.Combine(ContractsDir(), "index.json")));
            var mine = index.RootElement.GetProperty("contracts").EnumerateArray()
                .Where(c => c.GetProperty("consumers").EnumerateArray().Any(x => x.GetString() == "desktop"))
                .Select(c => c.GetProperty("schema").GetString()).OrderBy(s => s, StringComparer.Ordinal).ToArray();
            CollectionAssert.AreEqual(new[] { Codes, Overlay, LicenseFiles, HeartbeatRequest }, mine, "a new desktop contract needs its fixtures checked here");
            foreach (string file in mine)
            {
                using var schema = JsonDocument.Parse(File.ReadAllText(Path.Combine(ContractsDir(), file)));
                Assert.AreEqual("https://json-schema.org/draft/2020-12/schema", schema.RootElement.GetProperty("$schema").GetString(), file);
                Assert.IsNotNull(Schema(file), file);
            }
        }

        [TestMethod]
        public void CodesSamples_MatchTheContract_AndParse()
        {
            AssertMatches(Codes, CodesSamples.Genshin, "CodesSamples.Genshin");
            AssertMatches(Codes, CodesSamples.NeverChecked, "CodesSamples.NeverChecked");
            Assert.AreEqual(2, RedeemCodeList.Parse(CodesSamples.Genshin, "genshin").Active.Count);
            Assert.IsFalse(RedeemCodeList.Parse(CodesSamples.NeverChecked, "zzz").Checked);
        }

        [TestMethod]
        public void CommunityOverlayFixture_MatchesTheContract_AndParses()
        {
            string json = Fixture("community-overlay.sample.json");
            AssertMatches(Overlay, json, "Fixtures/api/community-overlay.sample.json");
            using var doc = JsonDocument.Parse(json);
            var page = KaptionApiClient.ParseOverlay(doc.RootElement.Clone(), requestedFull: false);
            Assert.IsFalse(page.Full);
            Assert.AreEqual("2026-11-09T11:58:00.000Z", page.Until);
            CollectionAssert.AreEqual(new[] { "Powinniśmy ruszać, zanim się ściemni.", "Dzięki za pomoc, Podróżniku.", "" },
                page.Entries.Select(e => e.Target).ToArray(), "two lines and one removal");
        }

        [TestMethod]
        public void LicenseFilesFixture_MatchesTheContract_AndParses()
        {
            string json = Fixture("license-files.sample.json");
            AssertMatches(LicenseFiles, json, "Fixtures/api/license-files.sample.json");
            var items = JsonSerializer.Deserialize<ApiListEnvelope<FileMetadata>>(json).Items;
            Assert.AreEqual(2, items.Count);
            Assert.AreEqual("7.2.0-r2", items[0].Version);
            Assert.AreEqual(103_809_040, items[0].Size);
            Assert.AreEqual(64, items[0].ContentSha256?.Length, "pack_sha256 read");
            Assert.IsNull(items[1].ContentSha256, "a pack without a content hash");
        }

        [TestMethod]
        public void HeartbeatRequests_MatchTheContract()
        {
            var today = new GI_Subtitles.Services.Network.HeartbeatRequest(600);
            AssertMatches(HeartbeatRequest, JsonSerializer.Serialize(today, today.GetType(), JsonDefaults.IgnoreNulls), "HeartbeatRequest(600)");
            AssertMatches(HeartbeatRequest, Fixture("license-heartbeat-request.sample.json"), "Fixtures/api/license-heartbeat-request.sample.json");

            // The Worker drops invalid items individually but rejects a malformed batch in full.
            var folder = Directory.CreateTempSubdirectory("kaption-usage-contract-");
            try
            {
                var now = new DateTime(2026, 12, 23, 20, 0, 0);
                var games = GI_Subtitles.Services.Games.GameRegistry.Current.WireIds.ToList();
                var counts = new GI_Subtitles.Services.Usage.UsageCounters(folder.FullName, games, on: true, () => now);
                var items = GI_Subtitles.Services.Usage.UsageItems.All;
                int expected = 0;
                for (int day = 0; day < 2; day++, now = now.AddDays(1))
                {
                    counts.AddDaily(items.First(i => i.Event == "app_day"));
                    foreach (string game in games)
                    {
                        counts.SetGame(game);
                        foreach (var item in items) counts.Add(item, 3);
                    }
                    expected += items.Sum(i => i.Game == GI_Subtitles.Services.Usage.UsageGame.None ? 1 : games.Count);
                }
                int sent = 0;
                GI_Subtitles.Services.Network.UsagePayload fullestUsage = null;
                while (counts.Take() is { } batch)
                {
                    var request = new GI_Subtitles.Services.Network.HeartbeatRequest(600, batch.Payload);
                    string json = JsonSerializer.Serialize(request, request.GetType(), JsonDefaults.IgnoreNulls);
                    AssertMatches(HeartbeatRequest, json, "a usage batch");
                    Assert.IsLessThan(16 * 1024, json.Length, "the server does not read a larger body");
                    sent += batch.Payload.Events.Count;
                    if (JsonSerializer.Serialize(batch.Payload).Length > JsonSerializer.Serialize(fullestUsage).Length) fullestUsage = batch.Payload;
                }
                Assert.AreEqual(expected, sent);

                // A day of play past every bound: the server drops a row that breaks one.
                var date = new DateOnly(2026, 12, 23);
                var days = new GI_Subtitles.Services.Usage.AccountDays(folder.FullName, () => true);
                days.Answered("player", null, on: true, stored: false);
                for (int hour = 0; hour < 24; hour++) days.Played("player", "endfield", date, hour, 7300);
                for (int line = 0; line < 50_100; line++) days.Line("player", "endfield", date, line < 60 ? $"chr_{line:0000}_xy" : "chr_0004_pelica");
                for (int quick = 0; quick < 10_100; quick++) days.QuickTranslation("player", "endfield", date);
                var play = new GI_Subtitles.Services.Network.HeartbeatRequest(600, days: days.Take("player", "pc", date).Days);
                AssertMatches(HeartbeatRequest, JsonSerializer.Serialize(play, play.GetType(), JsonDefaults.IgnoreNulls), "a day of play");

                // The longest call: 40 days, each at every bound, beside a full batch of usage counts.
                var fullest = new GI_Subtitles.Services.Network.PlayDay("2026-12-23", "endfield", 86_400, 50_000, 10_000,
                    Enumerable.Repeat(120, 24).ToArray(), Enumerable.Range(1000, 30).ToDictionary(i => $"chr_{i}_{new string('x', 16)}", _ => 50_000));
                var longest = new GI_Subtitles.Services.Network.HeartbeatRequest(3600, fullestUsage,
                    Enumerable.Repeat(fullest, GI_Subtitles.Services.Usage.AccountDays.MaxRows).ToArray());
                string call = JsonSerializer.Serialize(longest, longest.GetType(), JsonDefaults.IgnoreNulls);
                AssertMatches(HeartbeatRequest, call, "the longest call");
                Assert.IsLessThan(64 * 1024, call.Length, "the server does not read a larger body");
            }
            finally { folder.Delete(true); }
        }

        [TestMethod]
        public void TheCheckBites()
        {
            const string drifted = """{"game":"genshin","checkedAt":"yesterday","active":[],"expired":[],"program":null,"extra":1}""";
            var e = Assert.ThrowsExactly<AssertFailedException>(() => AssertMatches(Codes, drifted, "drifted"));
            StringAssert.Contains(e.Message, "/checkedAt");
            StringAssert.Contains(e.Message, "extra");
        }

        [TestMethod]
        public void ABadTimestampAloneFails()
        {
            // Timestamp patterns are enforced even without a format keyword.
            const string badTime = """{"game":"genshin","checkedAt":"yesterday","active":[],"expired":[],"program":null}""";
            var e = Assert.ThrowsExactly<AssertFailedException>(() => AssertMatches(Codes, badTime, "bad time"));
            StringAssert.Contains(e.Message, "/checkedAt");
        }
    }
}
