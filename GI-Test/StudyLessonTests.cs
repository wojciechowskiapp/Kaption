using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Core.Settings;
using GI_Subtitles.Services.Notices.WhatsNew;
using GI_Subtitles.Services.Study;
using GI_Subtitles.Services.Translation;
using GI_Subtitles.Views;
using GI_Subtitles.Views.Shell;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Test.RenderTestKit;

namespace GI_Test;

/// <summary>"Lesson from your last game": what is collected, what the link carries, and who can read it. The dialogue is made up.</summary>
[TestClass]
[DoNotParallelize] // reads the log and builds the real Settings window
public class StudyLessonTests
{
    private const string PlayerRole = "TALK_ROLE_PLAYER", NpcRole = "TALK_ROLE_NPC";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "StudyLessonTests_" + Guid.NewGuid().ToString("N"));
    private DateTime _now = new(2026, 12, 22, 19, 0, 0, DateTimeKind.Utc);

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private sealed record Node(long Id, string En, string Role = NpcRole, string Actor = "npc-a", params long[] Next);

    private NormalizedDialogueContext Graph(string game, params Node[] nodes) => Graph(game, "Archivist", nodes);

    private NormalizedDialogueContext Graph(string game, string speaker, params Node[] nodes)
    {
        string dir = Directory.CreateDirectory(Path.Combine(_dir, Guid.NewGuid().ToString("N"))).FullName;
        void Write(string name, object value) => File.WriteAllText(Path.Combine(dir, name), JsonSerializer.Serialize(value));
        Write("DialogGraph.json", nodes.ToDictionary(n => n.Id, n => new { h = n.Id, nh = 9000, n = n.Next, rt = n.Role, ri = n.Actor }));
        var text = nodes.ToDictionary(n => n.Id, n => n.En);
        text[9000] = speaker;
        Write("TextMapEN.json", text);
        Write("NpcNames.json", new Dictionary<string, int> { ["npc-a"] = 9000, ["9000"] = 9000 });
        var graph = new NormalizedDialogueContext(game);
        graph.Load(dir, Path.Combine(dir, "TextMapEN.json"));
        graph.ForceLoadForTests();
        return graph;
    }

    /// <summary>One subtitle tick as MainWindow runs it: the confirmed line moves the graph, then the session hears of it.</summary>
    private void Say(StudySession session, NormalizedDialogueContext graph, Dictionary<string, string> pack, string key, bool partial = false)
    {
        if (!partial) graph.OnTextMatched(key, "", pack);
        var line = new SubtitleResolution { Key = key, Content = pack[key] };
        session.Shown(SubtitleComposer.Compose(line, true, null, null, "Lumine"), partial, graph, pack);
        _now = _now.AddSeconds(6);
    }

    private StudySession Session(string game)
    {
        var session = new StudySession(() => _now);
        session.UsePack(game);
        return session;
    }

    private static (NormalizedDialogueContext Graph, Dictionary<string, string> Pack) Evening(Func<string, Node[], NormalizedDialogueContext> graph, int lines)
    {
        var nodes = Enumerable.Range(1, lines).Select(i => new Node(i, $"This is line number {i}.")).ToArray();
        return (graph("genshin", nodes), nodes.ToDictionary(n => n.En, n => $"To jest linia numer {n.Id}."));
    }

    // Without this a lesson asks about a menu label, a half-typed line or the player's own name.
    [TestMethod]
    public void OnlyShownDialogueIsCollected_FromThePack_EachLineOnce()
    {
        var graph = Graph("genshin",
            new Node(1, "Did you find the key, {NICKNAME}?"),
            new Node(2, "Give my {M#sister}{F#brother} back!"),
            new Node(3, "It is under the bridge."),
            new Node(4, "It is under the bridge.", Actor: "npc-b"),
            new Node(5, "Archivist"),
            new Node(6, "Give my"));
        var pack = new Dictionary<string, string>
        {
            ["Did you find the key, {NICKNAME}?"] = "Traveler, masz klucz?", // the pack reader has already filled the name in
            ["Give my sister back!"] = "Oddaj mi siostrę!",
            ["Archivist"] = "Archivist",
            ["Give my"] = "Daj mi",
            ["It is under the bridge."] = "Jest pod mostem.",
            ["Max HP"] = "Maks. HP",
            ["A Book of Old Tales, Vol. 1"] = "Księga dawnych opowieści, t. 1",
        };
        var session = Session("Genshin");
        Say(session, graph, pack, "Max HP");
        Say(session, graph, pack, "Did you find the key, {NICKNAME}?", partial: true);
        Say(session, graph, pack, "Did you find the key, {NICKNAME}?");
        Say(session, graph, pack, "Did you find the key, {NICKNAME}?");
        Say(session, graph, pack, "A Book of Old Tales, Vol. 1");
        Say(session, graph, pack, "Did you find the key, {NICKNAME}?");
        // The name alone and the first typed words are whole lines of the game too, but nobody said them.
        Say(session, graph, pack, "Archivist");
        Say(session, graph, pack, "Give my");
        Say(session, graph, pack, "Give my sister back!");
        Say(session, graph, pack, "It is under the bridge.");
        CollectionAssert.AreEqual(new[]
        {
            ("Did you find the key, {NICKNAME}?", "{NICKNAME}, masz klucz?", "Archivist"),
            ("Give my sister back!", "Oddaj mi siostrę!", null), // its pack key cannot name one speaker
            ("It is under the bridge.", "Jest pod mostem.", null), // two people say it
        }, session.Collected.Select(l => (l.En, l.Pl, l.Speaker)).ToArray());

        // Every game's data names a speaker its own way, and an unknown role must never put a name on a line.
        foreach (var (game, role, actor, speaker) in new[]
        {
            ("StarRail", null, "9000", "Archivist"), ("StarRail", null, "npc-a", null),
            ("ZZZ", "ZZZ_CHAT_P1", "npc-a", "Archivist"), ("ZZZ", "ZZZ_CHOICE", "npc-a", null),
        })
        {
            var other = Session(game);
            Say(other, Graph(game == "ZZZ" ? "zzz" : "starrail", new Node(1, "It is under the bridge.", role, actor)), pack, "It is under the bridge.");
            Assert.AreEqual(speaker, other.Collected.Single().Speaker, $"{game} {role} {actor}");
        }
        // The page refuses the whole link over one such name, so the line goes without it.
        foreach (string name in new[] { "{NICKNAME}", "<b>Guide</b>" })
        {
            var other = Session("Genshin");
            Say(other, Graph("genshin", name, new Node(1, "It is under the bridge.")), pack, "It is under the bridge.");
            Assert.IsNull(other.Collected.Single().Speaker, name);
        }

        // Their own files, another language or a game nobody has tried yet: nothing is kept.
        session.UsePack(null);
        Say(session, graph, pack, "Give my sister back!");
        Assert.AreEqual(0, session.Collected.Count);
    }

    // Without this the player reads words their character never said.
    [TestMethod]
    public void OnePossibleAnswerIsThePlayersLine_SeveralOnlyMarkTheNextOne()
    {
        Node[] talk =
        [
            new(1, "Did you find the key?", Next: [2]),
            new(2, "#Yes. I want {F#him}{M#her} back.", PlayerRole, "", 3), // a real reply, with the marks it has in the game's data
            new(3, "Will you help me again?", Next: [4, 5]),
            new(4, "Of course.", PlayerRole, "", 6),
            new(5, "Not today.", PlayerRole, "", 6),
            new(6, "I will remember that.", Next: [7]),
            new(7, "A line the pack does not have.", PlayerRole, "", 8),
            new(8, "See you soon."),
        ];
        const string reply = "Yes. I want her back.";
        var pack = talk.Where(n => n.Id != 7).ToDictionary(n => n.Id == 2 ? reply : n.En, n => "PL " + n.Id);
        StudyLine[] Play(string game, string id)
        {
            var session = Session(game);
            var graph = Graph(id, talk);
            foreach (var line in talk.Where(n => n.Role == NpcRole))
            {
                Say(session, graph, pack, line.En);
                // The game can show the reply as a subtitle too: still one line.
                if (line.Id == 1) Say(session, graph, pack, reply);
            }
            return session.Collected.ToArray();
        }

        var lines = Play("Genshin", "genshin");
        CollectionAssert.AreEqual(new[]
        {
            ("PL 1", StudyMark.None), ("PL 2", StudyMark.You), ("PL 3", StudyMark.None),
            ("PL 6", StudyMark.ReplyBefore), ("PL 8", StudyMark.ReplyBefore),
        }, lines.Select(l => (l.Pl, l.Marks)).ToArray());
        Assert.AreEqual(reply, lines[1].En);
        Assert.IsNull(lines[1].Speaker);
        Assert.IsTrue(Play("StarRail", "starrail").All(l => l.Marks == StudyMark.None), "no answer role has been checked there");
    }

    // Without this the button opens yesterday's game, another player's evening or a page with nothing to learn.
    [TestMethod]
    public void TheLessonIsTheLastGame_AndNeverAnotherPlayers()
    {
        var (graph, pack) = Evening(Graph, 700);
        string[] keys = [.. pack.Keys];
        void Read(StudySession s, int from, int count) { foreach (string key in keys.Skip(from).Take(count)) Say(s, graph, pack, key); }
        var session = Session("Genshin");
        session.Watch(gameRunning: true, "player-a");
        // Ten lines and the game closed: the page must not tell this player to turn the subtitles on.
        Read(session, 0, 10);
        session.Watch(false, "player-a");
        Assert.IsTrue(session.TooShort);
        session.Watch(true, "player-a");
        Read(session, 0, 39);
        Assert.IsNull(session.Lesson);
        Read(session, 39, 1);
        Assert.AreEqual(40, session.Lesson.Lines.Count);

        // The game crashed and came back: ten new lines do not take the evening away, forty do.
        session.Watch(false, "player-a");
        session.Watch(true, "player-a");
        Read(session, 50, 10);
        Assert.AreEqual(keys[0], session.Lesson.Lines[0].En);
        Read(session, 60, 30);
        Assert.AreEqual(keys[50], session.Lesson.Lines[0].En);

        // An hour without a line starts a new one as well.
        _now = _now.AddMinutes(61);
        Read(session, 100, 600);
        Assert.AreEqual(500, session.Lesson.Lines.Count);
        Assert.AreEqual(keys[699], session.Lesson.Lines[^1].En);

        session.Watch(true, "player-b");
        Assert.IsNull(session.Lesson);
        Assert.AreEqual(0, session.Collected.Count);
        Assert.IsFalse(session.TooShort);
    }

    // The page refuses a link over a limit as a whole, so one long evening would open an error.
    [TestMethod]
    public void TheLinkKeepsTheNewestLines_InsideThePagesLimits()
    {
        var random = new Random(7); // text that does not compress, unlike a repeated sentence
        string Words(int n) => string.Join(' ', Enumerable.Range(0, n).Select(_ => string.Concat(Enumerable.Range(0, 6).Select(_ => (char)random.Next('a', 'z' + 1)))));
        var lines = Enumerable.Range(0, 500).Select(i =>
            new StudyLine(Words(9), Words(9) + " żółć", i % 3 == 0 ? null : "Speaker " + i, 1_797_972_000 + i * 5, StudyMark.None)).ToList();
        lines[498] = lines[498] with { En = new string('x', 601) };
        lines[499] = lines[499] with { At = 1_797_972_000, Marks = StudyMark.ReplyBefore }; // the PC's clock went back
        var lesson = new StudyLesson("starrail", lines);

        string url = StudyLink.Url(lesson, "pl-PL");
        StringAssert.Matches(url, new Regex(@"\Ahttps://learn\.kaption\.one/pl/#study=starrail&minutes=20&topic=dialogue&pick=0&lines=1\.[A-Za-z0-9_-]+\z"));
        string data = url[(url.IndexOf("&lines=", StringComparison.Ordinal) + 7)..];
        Assert.IsTrue(data.Length is <= 40_000 and > 39_000, $"{data.Length} characters");
        var root = Unpack(data);
        Assert.AreEqual("starrail", root.GetProperty("g").GetString());
        var names = root.GetProperty("w").EnumerateArray().Select(n => n.GetString()).ToArray();
        Assert.IsTrue(names.Length <= 100);
        var rows = root.GetProperty("l").EnumerateArray().ToArray();
        var first = lines[498 - (rows.Length - 1)];
        Assert.AreEqual(first.En, rows[0][1].GetString());
        Assert.AreEqual(first.Pl, rows[0][2].GetString());
        Assert.AreEqual(first.At, root.GetProperty("s").GetInt64());
        Assert.AreEqual(0, rows[0][4].GetInt32());
        Assert.AreEqual(5, rows[1][4].GetInt32());
        var last = rows[^1];
        Assert.AreEqual(lines[499].En, last[1].GetString());
        Assert.AreEqual(1 + 4, last[3].GetInt32(), "a line is missing before it, and a reply was given");
        Assert.AreEqual(rows[^2][4].GetInt32(), last[4].GetInt32());
        Assert.IsTrue(rows.All(row => row[0].GetInt32() < names.Length));

        // Windows may refuse a longer address, so without the local page only the end of the talk goes along.
        string brief = StudyLink.Url(lesson, "en-US", brief: true);
        StringAssert.StartsWith(brief, "https://learn.kaption.one/#study=");
        Assert.IsTrue(brief.Length <= 2_000, $"{brief.Length} characters");
        Assert.AreEqual(lines[499].En, Unpack(brief[(brief.IndexOf("&lines=", StringComparison.Ordinal) + 7)..]).GetProperty("l").EnumerateArray().Last()[1].GetString());
    }

    private static JsonElement Unpack(string data)
    {
        using var packed = new MemoryStream(Base64Url.DecodeFromChars(data.AsSpan(2)));
        using var json = new DeflateStream(packed, CompressionMode.Decompress);
        using var text = new MemoryStream();
        json.CopyTo(text);
        Assert.IsTrue(text.Length <= 256 * 1024);
        return JsonDocument.Parse(text.ToArray()).RootElement;
    }

    private static string LinkOn(string page) =>
        JsonSerializer.Deserialize<string>(Regex.Match(page, @"location\.replace\((""[^""]*"")\)").Groups[1].Value);

    // A conversation cut short opens as an error; one that can be fetched twice can be read by another program.
    [TestMethod]
    public async Task ALongLinkArrivesWhole_Once_AndOnlyWithItsCode()
    {
        string link = "https://learn.kaption.one/pl/#study=genshin&minutes=20&topic=dialogue&pick=0&lines=1." + new string('A', 39_998);
        using var http = new HttpClient();
        var address = new Uri(StudyHandoff.Serve(link));
        Assert.AreEqual("127.0.0.1", address.Host);
        Assert.AreEqual(64, address.AbsolutePath.Length - 1);
        Assert.AreEqual(HttpStatusCode.NotFound, (await http.GetAsync(new Uri(address, "/favicon.ico"))).StatusCode);

        using var page = await http.GetAsync(address);
        Assert.AreEqual(HttpStatusCode.OK, page.StatusCode);
        Assert.IsTrue(page.Headers.CacheControl.NoStore);
        Assert.AreEqual("no-referrer", page.Headers.GetValues("Referrer-Policy").Single());
        Assert.AreEqual(link, LinkOn(await page.Content.ReadAsStringAsync()));
        Assert.AreEqual(HttpStatusCode.NotFound, (await http.GetAsync(address)).StatusCode);

        string unused = StudyHandoff.Serve(link, TimeSpan.FromMilliseconds(100));
        await Task.Delay(1_500);
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => http.GetAsync(unused));
    }

    // The page as the player finds it, and the promise next to its button: nothing is saved and nothing is sent.
    [TestMethod]
    public void TheLearnPageOffersTheLesson_OrSaysWhyNot_AndLeavesNoTrace()
    {
        const string marker = "Zygzakowaty";
        var requests = new List<string>();
        using var watching = System.Diagnostics.DiagnosticListener.AllListeners.Subscribe(new Requests(requests));
        var log = new log4net.Appender.MemoryAppender();
        var logger = (log4net.Repository.Hierarchy.Hierarchy)log4net.LogManager.GetRepository(typeof(GI_Subtitles.App).Assembly);
        logger.Root.AddAppender(log);
        var (graph, pack) = Evening(Graph, 45);
        foreach (string key in pack.Keys.ToArray()) pack[key] += " " + marker;
        try
        {
            RunSta(() =>
            {
                using var license = TestProtection.UseFakeLicense();
                SettingsWindow window = null;
                void Pack(string input, string output, string game = "Genshin") => window.ApplyLearnLanguage(
                    new TranslationStackRequest { Game = game, InputLanguage = input, OutputLanguage = output });
                void Play()
                {
                    foreach (string key in pack.Keys)
                    {
                        graph.OnTextMatched(key, "", pack);
                        window.Study.Shown(SubtitleComposer.Compose(new SubtitleResolution { Key = key, Content = pack[key] }, true, null, null, ""), false, graph, pack);
                    }
                    window.RefreshLastGame();
                }

                // Closed on this PC: no card, and nothing is kept.
                Config.Set(SettingsWindow.LastGameLessonKey, false);
                window = new SettingsWindow("2.5.0", null, 1.0);
                try
                {
                    window.LearnTab.IsSelected = true;
                    Pack("EN", "PL");
                    Play();
                    Assert.AreEqual(Visibility.Collapsed, window.LearnLastGameCard.Visibility);
                    Assert.AreEqual(0, window.Study.Collected.Count);
                }
                finally { window.Close(); }

                Config.Remove(SettingsWindow.LastGameLessonKey); // a default install
                Config.Remove(IntroMemory.Key);
                window = new SettingsWindow("2.5.0", null, 1.0);
                try
                {
                    window.LearnTab.IsSelected = true;
                    Assert.AreEqual(Visibility.Visible, window.LearnLastGameCard.Visibility);
                    bool Offered() => window.LearnLastGameReady.Visibility == Visibility.Visible;
                    Pack("EN", "PL");
                    string few = window.LearnLastGameInfo.Text;
                    Assert.IsFalse(Offered());
                    Pack("JP", "PL");
                    string languages = window.LearnLastGameInfo.Text;
                    Pack("EN", "PL", "WuWa");
                    string games = window.LearnLastGameInfo.Text;
                    Assert.AreEqual(3, new[] { few, languages, games }.Distinct().Count(), "each reason has its own sentence");
                    StringAssert.Contains(games, "Genshin Impact");

                    Pack("EN", "PL");
                    Play();
                    Assert.IsTrue(Offered());

                    // The first-visit card stands in for the ordinary one: always one button for the lesson.
                    void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    void Reopen()
                    {
                        window.NavTabs.SelectedIndex = 0;
                        window.LearnTab.IsSelected = true;
                    }
                    (bool Intro, bool Ordinary) Shown() => (window.LearnIntro.Visibility == Visibility.Visible,
                        window.LearnLastGameCard.Visibility == Visibility.Visible);
                    Assert.AreEqual((false, true), Shown(), "no card slides in on an open page");
                    Reopen();
                    Assert.AreEqual((true, false), Shown());
                    StringAssert.Contains(window.LearnIntro.LinePolish.Text, marker, "the player's own line is on the card");

                    string opened = null;
                    window.OpenLesson = url => opened = url;
                    void Open(Button button)
                    {
                        opened = null;
                        Click(button);
                        for (int i = 0; opened == null && i < 200; i++) { Thread.Sleep(10); DoEvents(); }
                    }
                    Open(window.LearnIntro.Action);
                    StringAssert.StartsWith(opened, "http://127.0.0.1:");
                    Reopen();
                    Assert.AreEqual((false, true), Shown(), "a used card does not come back");

                    Config.Remove(IntroMemory.Key);
                    Reopen();
                    Click(window.LearnIntro.Dismiss);
                    Assert.AreEqual((false, true), Shown());
                    Assert.AreEqual("", window.LearnIntro.LinePolish.Text);
                    Open(window.LearnLastGame);
                    StringAssert.StartsWith(opened, "http://127.0.0.1:");
                    using var browser = new HttpClient();
                    string link = LinkOn(Task.Run(() => browser.GetStringAsync(opened)).GetAwaiter().GetResult());
                    CollectionAssert.AreEqual(pack.Keys.ToArray(), Unpack(link[(link.IndexOf("&lines=", StringComparison.Ordinal) + 7)..])
                        .GetProperty("l").EnumerateArray().Select(row => row[1].GetString()).ToArray(), "the lesson holds the lines just seen");
                }
                finally
                {
                    window.Close();
                    Config.Remove(IntroMemory.Key);
                }
            });
            string Said(log4net.Core.LoggingEvent e) => e.RenderedMessage + e.GetExceptionString();
            Assert.IsFalse(log.GetEvents().Any(e => Said(e).Contains(marker) || Said(e).Contains("lines=1.")), "a conversation reached the log");
        }
        finally { logger.Root.RemoveAppender(log); }

        Assert.IsFalse(requests.Any(r => r.Contains("/learn/") || r.Contains(marker)), string.Join(", ", requests));
        foreach (string file in Directory.EnumerateFiles(TestEnvironment.ConfigDir, "*", SearchOption.AllDirectories))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            Assert.IsFalse(reader.ReadToEnd().Contains(marker), $"a conversation was written to {Path.GetFileName(file)}");
        }
    }

    // A choice that does nothing looks like a broken app, and a choice lost on the way is asked for again.
    [TestMethod]
    public void WordsThatCannotShowAreGreyedOut_AndTheChoiceComesBackWithItsTicks()
    {
        RunSta(() =>
        {
            using var license = TestProtection.UseFakeLicense();
            string[] keys = [LearnWords.ModeKey, LearnWords.SelectionKey];
            Config.SetMany(new Dictionary<string, object> { [keys[0]] = "words", [keys[1]] = "clues" });
            var window = new SettingsWindow("2.5.0", null, 1.0);
            try
            {
                // The news row's button is the way here.
                WhatsNewEntry news = WhatsNewCatalog.Default.Entries.First(e => e.Action == "open:Learn");
                window.WhatsNewLeadCard.Apply(WhatsNewRows.Build([news], false, null, null), false, (_, text) => text);
                Layout(window.WhatsNewLeadCard, 960);
                Descendants<Button>(window.WhatsNewLeadCard).Single(b => b.Visibility == Visibility.Visible && Equals(b.Content, news.English.Action))
                    .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.IsTrue(window.LearnTab.IsSelected);

                void Languages(string input, string second = null) => window.ApplyLearnLanguage(
                    new TranslationStackRequest { Game = "Genshin", InputLanguage = input, OutputLanguage = "PL", OutputLanguage2 = second });
                Languages("JP");
                Assert.IsFalse(window.LearnWordsOnly.IsEnabled || window.LearnBothLines.IsEnabled);
                Assert.IsTrue(window.LearnFullLines.IsEnabled);
                Assert.AreNotEqual(Visibility.Visible, window.LearnPickWords.Visibility);
                Assert.IsNull(window.ActiveLearnWords);

                Languages("EN");
                Assert.IsTrue(window.LearnWordsOnly.IsEnabled && window.LearnWordsOnly.IsChecked == true);
                Assert.AreEqual(LearnMode.Words, LearnWords.SavedMode(ConfigSettingsStore.Instance));
                Assert.IsTrue(window.LearnPickWords.Visibility == Visibility.Visible);
                Assert.IsTrue(window.LearnPickWords.IsExpanded, "the ticked words are in sight");
                CollectionAssert.AreEqual(new[] { "clues" }, window.ActiveLearnWords.Selection.ToArray());
            }
            finally
            {
                window.RealClose();
                foreach (string key in keys) Config.Remove(key);
            }
        });
    }

    private sealed class Requests(List<string> seen) : IObserver<System.Diagnostics.DiagnosticListener>, IObserver<KeyValuePair<string, object>>
    {
        public void OnNext(System.Diagnostics.DiagnosticListener listener)
        {
            if (listener.Name == "HttpHandlerDiagnosticListener") listener.Subscribe(this);
        }

        public void OnNext(KeyValuePair<string, object> e)
        {
            if (e.Value?.GetType().GetProperty("Request")?.GetValue(e.Value) is HttpRequestMessage request)
                lock (seen) seen.Add(request.RequestUri + " " + request.Content?.ReadAsStringAsync().GetAwaiter().GetResult());
        }

        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }
}
