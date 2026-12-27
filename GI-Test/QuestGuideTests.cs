using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls.Primitives;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Services.Translation;
using GI_Subtitles.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Test.RenderTestKit;

namespace GI_Test;

/// <summary>Start's guide for the quest being played: a wrong one is a spoiler, so anything unsure shows no card.</summary>
[TestClass]
[DoNotParallelize] // the game and the language are Config keys, the list's download is one per process
public class QuestGuideTests
{
    private const int WithYou = 10, Twin = 20, OtherTwin = 21, NoGuide = 30, SameNameOnSite = 40;
    private readonly string _dir = Directory.CreateTempSubdirectory("QuestGuideTests_").FullName;

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_dir, true);

    private NormalizedDialogueContext Graph()
    {
        // One conversation per row; dialogue 701 is part of two quests' conversations.
        (int Quest, int[] Nodes)[] talks =
        [
            (WithYou, [101, 102, 103, 104, 701]), (Twin, [201, 202, 203]), (NoGuide, [301, 302, 303, 701]), (SameNameOnSite, [401, 402]), (0, [501, 502]),
        ];
        var text = talks.SelectMany(t => t.Nodes).Distinct().ToDictionary(n => n, n => $"This is what line {n} says.");
        text[104] = text[303] = text[502] = "Let's go.";
        text[9010] = "With You";
        text[9020] = text[9021] = "A Name of Two Quests";
        text[9030] = "Nobody Wrote About Me";
        text[9040] = "Two Guides, One Name";
        void Write(string name, object value) => File.WriteAllText(Path.Combine(_dir, name), JsonSerializer.Serialize(value));
        Write("DialogGraph.json", talks.SelectMany(t => t.Nodes.Select((n, i) => (n, next: t.Nodes.Skip(i + 1).Take(1).ToArray())))
            .DistinctBy(r => r.n).ToDictionary(r => r.n, r => new { h = r.n, nh = 0, n = r.next, rt = "TALK_ROLE_NPC", ri = "a" }));
        Write("TalkIndex.json", talks.ToDictionary(t => t.Quest + 1000, t => new { init = t.Nodes[0], quest = t.Quest }));
        Write("QuestInfo.json", new[] { WithYou, Twin, OtherTwin, NoGuide, SameNameOnSite }.ToDictionary(q => q, q => new { title = 9000 + q, type = "WQ" }));
        Write("TextMapEN.json", text);
        var graph = new NormalizedDialogueContext("genshin");
        graph.Load(_dir, Path.Combine(_dir, "TextMapEN.json"));
        graph.ForceLoadForTests();
        return graph;
    }

    private static string Site(string url)
    {
        // The other games have no quest pages.
        if (!url.EndsWith("/data/quests/genshin.json", StringComparison.Ordinal)) throw new HttpRequestException("", null, HttpStatusCode.NotFound);
        object Guide(string title, string slug, bool polish = true) => new
        {
            title, aliases = Array.Empty<string>(), en = $"/quests/genshin-impact/{slug}/",
            pl = polish ? $"/pl/questy/genshin-impact/{slug}/" : null, objectives = Array.Empty<object>(),
        };
        return JsonSerializer.Serialize(new
        {
            schema = 1, game = "genshin", quests = new[]
            {
                Guide("With You", "with-you"), Guide("A Name of Two Quests", "two-quests"),
                Guide("Two Guides, One Name", "one"), Guide("Two Guides, One Name", "two"),
            },
        });
    }

    [TestMethod]
    public void StartOffersTheGuideOfTheQuestBeingPlayed_AndNothingWhenUnsure()
    {
        var download = QuestGuides.Download;
        string language = Config.Get<string>("UILang", null), game = Config.Get<string>("Game", null);
        var asked = new List<string>();
        QuestGuides.Download = (url, _) => { asked.Add(url); return Task.FromResult(Site(url)); };
        try
        {
            RunSta(() =>
            {
                using var license = TestProtection.UseFakeLicense();
                Config.Set("Game", "Genshin");
                Config.Set("UILang", "pl-PL");
                var window = new SettingsWindow("2.5.0", null, 1.0);
                string opened = null;
                window.OpenUrl = url => opened = url;
                bool Card()
                {
                    var look = window.RefreshQuestGuideAsync();
                    CharacterOverviewRenderTests.Pump(() => look.IsCompleted);
                    return window.QuestGuideCard.Visibility == Visibility.Visible;
                }
                void Play(NormalizedDialogueContext graph, params int[] lines)
                {
                    window.ContextEngine = graph;
                    foreach (int line in lines)
                        graph.OnTextMatched(line is 104 ? "Let's go." : $"This is what line {line} says.", "", []);
                }
                try
                {
                    var graph = Graph();
                    Assert.IsFalse(Card(), "nothing loaded");
                    Play(graph, 101);
                    Assert.IsFalse(Card(), "one line can be a misread");
                    Play(graph, 104, 701, 501);
                    Assert.IsFalse(Card(), "lines that other conversations have too prove nothing");
                    Assert.AreEqual(0, asked.Count, "no quest known, no request");
                    Play(graph, 102);
                    Assert.IsTrue(Card());
                    Assert.AreEqual("With You", window.QuestGuideName.Text);
                    window.QuestGuideCard.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.AreEqual("https://kaption.one/pl/questy/genshin-impact/with-you/?utm_source=start-guide", opened);

                    graph.Reset(); // the dialogue faded out: the quest goes on
                    Play(graph, 501);
                    Assert.IsTrue(Card());
                    Assert.IsNull(graph.GetPlayedQuestTitle(DateTime.UtcNow.AddMinutes(61)), "an hour without a line of it");

                    Config.Set("Game", "StarRail");
                    Assert.IsFalse(Card(), "a game without quest pages");
                    Config.Set("Game", "Genshin");
                    Play(graph, 301);
                    Assert.IsFalse(Card(), "another quest speaks");
                    Play(graph, 302);
                    Assert.IsFalse(Card(), "no guide for it");
                    Play(graph, 201, 202, 203);
                    Assert.IsFalse(Card(), "two quests of the game share this name");
                    Play(graph, 401, 402);
                    Assert.IsFalse(Card(), "two guides share this name");
                    Assert.AreEqual(2, asked.Count, "one request for each game's list");
                }
                finally { window.Close(); }
            });
        }
        finally
        {
            QuestGuides.Download = download;
            if (game == null) Config.Remove("Game"); else Config.Set("Game", game);
            if (language == null) Config.Remove("UILang"); else Config.Set("UILang", language);
        }
    }
}
