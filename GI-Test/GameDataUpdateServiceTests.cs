using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Services.Translation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    // The second English text file contains dialogue.
    // Downloading only the first leaves players without subtitles.
    [TestClass]
    public class GameDataUpdateServiceTests
    {
        private string _root;
        private string _game = "Genshin";

        private string Text => Path.Combine(_root, _game, "TextMapEN.json");

        [TestInitialize]
        public void OwnFolder()
        {
            _root = Path.Combine(TestEnvironment.ConfigDir, "textmap-" + Guid.NewGuid().ToString("N"));
        }

        [TestCleanup]
        public void Clean() => Directory.Delete(_root, recursive: true);

        // Files without a merge marker may still contain dialogue.
        [TestMethod]
        [DataRow(false, true)]
        [DataRow(true, true)]
        [DataRow(true, false)]
        public async Task APatchThatChangesOnlyTheFirstFile_KeepsTheDialogue(bool dialogueGone, bool merged)
        {
            SaveOldText(merged: merged);
            // The first file alone is about 59 MB, so size cannot prove completeness.
            var upstream = new Upstream
            {
                First = JsonSerializer.Serialize(new Dictionary<string, string> { ["1"] = "new item", ["3"] = new string('x', 31 << 20) }),
                DialogueGoneFrom = _ => dialogueGone,
            };

            await Check(upstream);
            AssertText("new item", "dialogue");

            if (!dialogueGone) return;
            await Check(upstream);
            upstream.DialogueGoneFrom = _ => false;
            upstream.Dialogue = """{"2":"new dialogue"}""";
            await Check(upstream);
            AssertText("new item", "new dialogue");
            Assert.AreEqual(1, upstream.FirstFilesSent);
        }

        // The GitHub mirror can have the dialogue file even when GitLab lacks it.
        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task TextThatIsGoneFromDisk_IsDownloadedEvenThoughTheServerHasNothingNewer(bool gitLabHasNoDialogue)
        {
            SaveOldText(etag: "new");
            File.Delete(Text);

            await Check(new Upstream { DialogueGoneFrom = host => gitLabHasNoDialogue && host == "gitlab.com" });

            AssertText("new item", "dialogue");
        }

        [TestMethod]
        public async Task APageThatIsNotTheText_LeavesTheOldTextAndItsCachesInPlace()
        {
            _game = "StarRail";
            SaveOldText();
            string cache = Path.Combine(_root, _game, "TextMapEN_TextMapPL.v2.gisub"), joined = Path.Combine(_root, _game, "TextMapEN_TextMapDE.v2.json");
            string[] players = [.. new[] { "TextMapEN_TextMapDE.backup.json", "TextMapEN_TextMapDE.v2.notes.json", "TextMapEN_TextMapDEbackup.json", "TextMapEN_TextMapDE.v20261229.json", "TextMapEN_mine.gisub" }.Select(name => Path.Combine(_root, _game, name))];
            foreach (string file in players.Append(cache).Append(joined)) File.WriteAllText(file, "");

            foreach (string page in new[] { "<html>Sign in</html>", """{"message":"Too many requests"}""", """{"1":"new item","2":"cut o""" })
            {
                await Check(new Upstream { First = page });
                AssertText("old item", "dialogue");
                Assert.IsTrue(File.Exists(cache), "what was built from the old text");
            }

            await Check(new Upstream());
            AssertText("new item", null);
            Assert.IsFalse(File.Exists(cache) || File.Exists(joined), "a good file replaces both");
            foreach (string file in players) Assert.IsTrue(File.Exists(file), $"{Path.GetFileName(file)} is the player's own");
        }

        [TestMethod]
        public async Task WhenTheDialogueFileFails_TheOldTextStaysAndTheNextCheckRepairsIt()
        {
            SaveOldText();
            var upstream = new Upstream { DialogueFails = true };

            await Check(upstream);
            AssertText("old item", "dialogue");

            upstream.DialogueFails = false;
            await Check(upstream);
            AssertText("new item", "dialogue");
        }

        private Task Check(Upstream upstream) => new GameDataUpdateService(upstream, _root)
            .CheckAndUpdateAsync(_game, "EN", null, CancellationToken.None);

        private void SaveOldText(string etag = "old", bool merged = true)
        {
            Directory.CreateDirectory(Path.Combine(_root, _game));
            File.WriteAllText(Text, """{"1":"old item","2":"dialogue"}""");
            string url = GameDataUpdateService.ResolveUpstream(_game, "EN").url;
            File.WriteAllText(Path.ChangeExtension(Text, ".meta.json"),
                $$"""{"url":"{{url}}","etag":"\"{{etag}}\"","merged":{{(merged ? "true" : "false")}}}""");
            File.WriteAllText(Path.Combine(_root, _game, "TextMap_MediumEN.meta.json"),
                $$"""{"url":"{{url.Replace("TextMapEN", "TextMap_MediumEN")}}","etag":"\"dialogue\""}""");
        }

        private void AssertText(string item, string dialogue)
        {
            var text = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Text));
            Assert.AreEqual(item, text.GetValueOrDefault("1"));
            Assert.AreEqual(dialogue, text.GetValueOrDefault("2"), "the dialogue line");
        }

        private sealed class Upstream : HttpMessageHandler
        {
            public string First { get; init; } = """{"1":"new item"}""";
            public bool DialogueFails { get; set; }
            public Func<string, bool> DialogueGoneFrom { get; set; } = _ => false;
            public string Dialogue { get; set; } = """{"2":"dialogue"}""";
            public int FirstFilesSent { get; private set; }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                bool dialogue = request.RequestUri.AbsolutePath.Contains("TextMap_Medium");
                if (dialogue && DialogueFails) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                if (dialogue && DialogueGoneFrom(request.RequestUri.Host)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

                var etag = new EntityTagHeaderValue(dialogue ? "\"dialogue\"" : "\"new\"");
                if (request.Headers.IfNoneMatch.Contains(etag)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));

                if (!dialogue) FirstFilesSent++;
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(dialogue ? Dialogue : First),
                };
                response.Headers.ETag = etag;
                return Task.FromResult(response);
            }
        }
    }
}
