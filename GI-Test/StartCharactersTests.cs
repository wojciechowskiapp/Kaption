using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Services.Data;
using GI_Subtitles.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Test.RenderTestKit;

namespace GI_Test
{
    [TestClass]
    public class StartCharactersTests
    {
        private static readonly DateTimeOffset Now = new(2025, 12, 29, 12, 0, 0, TimeSpan.Zero);

        // Use portraits already on disk without downloading images.
        private static List<CharacterListItem> Items(CharacterCatalog catalog, string iconDir = null, DateTimeOffset? now = null) =>
            NewestCharacters.Pick(catalog, now ?? Now, StartCharacters.Most).Select(c =>
            {
                var item = CharactersPage.MakeItem(c, catalog, null, new CharacterImageCache(
                    iconDir ?? Path.Combine(Path.GetTempPath(), "kaption-no-icons"), new System.Net.Http.HttpClient()));
                item.IsNew = NewestCharacters.IsNew(c, now ?? Now);
                return item;
            }).ToList();

        private static Button[] Faces(StartCharacters row) => Descendants<Button>((DependencyObject)row.FindName("Faces")).ToArray();

        [TestMethod]
        public void NewestFirst_AndNobodyWhoIsNotOutYet()
        {
            const string json = """
                {"schema":1,"game":"genshin","game_version":"6.3","icon_base":{"character":"https://img.example/"},"icon_ext":{"character":".png"},
                 "stats":{"hp":"HP"},"characters":[
                  {"id":"1","name":"Launch","rarity":4,"element":"Pyro"},
                  {"id":"2","name":"Tomorrow","rarity":5,"element":"Cryo","release_date":"2026-01-14"},
                  {"id":"3","name":"Fresh","rarity":5,"icon":"fresh","element":"Hydro","release_date":"2025-12-24","skills":[{"name":"Wave"}]},
                  {"id":"4","name":"Rumour","rarity":5,"element":"Cryo","release_status":"upcoming"},
                  {"id":"5","name":"Older","rarity":5,"element":"Geo","release_date":"2025-10-01"},
                  {"id":"6","name":"Manekin","rarity":5,"release_date":"2025-12-01"}]}
                """;
            CharacterCatalog Read(bool namesOnly) => CharacterCatalog.Load(new MemoryStream(Encoding.UTF8.GetBytes(json)), "Genshin", namesOnly);
            var names = Read(true);
            var picked = NewestCharacters.Pick(names, Now, 8);
            CollectionAssert.AreEqual(new[] { "Fresh", "Older", "Launch" }, picked.Select(c => c.Name).ToArray(), "a character before its day is a spoiler");
            CollectionAssert.AreEqual(new[] { true, false, false }, picked.Select(c => NewestCharacters.IsNew(c, Now)).ToArray());

            var full = Read(false);
            CollectionAssert.AreEqual(full.Characters.Select(c => (c.Id, c.Name, c.Rarity, c.Element, c.ReleaseDate, c.Upcoming)).ToArray(),
                names.Characters.Select(c => (c.Id, c.Name, c.Rarity, c.Element, c.ReleaseDate, c.Upcoming)).ToArray());
            Assert.AreEqual("https://img.example/fresh.png", names.IconUrl(IconKind.Character, names.Find("3").Icon));
            Assert.AreEqual(1, full.Find("3").Skills.Count);
            Assert.AreEqual(0, names.Find("3").Skills.Count + names.Stats.Count);
        }

        [TestMethod]
        public void APortraitOpensItsCharacter_AndANarrowWindowShowsFewer()
        {
            RunSta(() =>
            {
                var host = LoadLooseWindow("Views/SettingsWindow.xaml", "pl-PL", out var window);
                Layout(host, 1180, 780);
                var row = (StartCharacters)window.FindName("StartCharacters");
                var opened = new List<string>();
                row.Open += opened.Add;

                // Before the game's data is here there is still a way to the page.
                var cover = (Button)row.FindName("Cover");
                Assert.IsTrue(cover.IsVisible || cover.Visibility == Visibility.Visible);
                cover.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                var items = Items(CharacterTeamIndexTests.Roster());
                row.Show(items);
                Layout(host, 1180, 780);
                Assert.AreEqual(Visibility.Collapsed, cover.Visibility);
                Assert.AreEqual(items.Count, Faces(row).Length);
                Faces(row)[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                CollectionAssert.AreEqual(new[] { null, CharacterTeamIndexTests.Columbina }, opened);

                Layout(host, 640, 780);
                Assert.IsTrue(Faces(row).Length < items.Count, $"{Faces(row).Length} portraits in a narrow window");
                Assert.IsTrue(Faces(row).All(f => f.ActualWidth >= 88), "portraits squeezed");
            });
        }

        // Portraits arrive while somebody may already be on the picture they replace.
        [TestMethod]
        public void NewPortraitsKeepTheKeyboardOnTheRow()
        {
            RunSta(() =>
            {
                // Off-screen input root, WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW. Keep native focus with the player.
                using var source = new HwndSource(new HwndSourceParameters("Portraits", 900, 200)
                {
                    PositionX = -32000, PositionY = -32000, WindowStyle = unchecked((int)0x90000000),
                    ExtendedWindowStyle = 0x08000080,
                    TreatAsInputRoot = true, AcquireHwndFocusInMenuMode = false
                });
                var row = new StartCharacters();
                var elsewhere = new Button();
                var host = new StackPanel { Children = { row, elsewhere } };
                source.RootVisual = host;
                void Settle() { Layout(host, 900, 200); DoEvents(); }
                Settle();
                InputManager.Current.PushMenuMode(source);
                try
                {
                    CharacterListItem[] Some(params string[] ids) => ids.Select(id => new CharacterListItem { Id = id, Name = id }).ToArray();
                    Assert.IsTrue(((Button)row.FindName("Cover")).Focus());
                    row.Show(Some("a", "b", "c"));
                    Settle();
                    Assert.AreSame(row.FindName("All"), Keyboard.FocusedElement, "the picture went, what leads to the same page has it");
                    Assert.IsTrue(Faces(row).Single(f => (string)f.Tag == "b").Focus());
                    row.Show(Some("new", "b", "a"));
                    Settle();
                    Assert.AreEqual("b", (Keyboard.FocusedElement as Button)?.Tag, "the same character");
                    Assert.IsTrue(elsewhere.Focus());
                    row.Show(Some("a", "b", "c"));
                    Settle();
                    Assert.AreSame(elsewhere, Keyboard.FocusedElement);
                }
                finally { InputManager.Current.PopMenuMode(source); }
            });
        }

        [TestMethod]
        public void ThePageOpensOnThePickedCharacter_EvenWhenItsListIsStillLoading()
        {
            RunSta(() =>
            {
                var catalog = CharacterTeamIndexTests.Roster();
                var page = new CharactersPage
                {
                    GameSource = () => "Genshin", PackSource = () => null, PackReady = () => true, FetchImages = false,
                };
                string Open() => ((page.FindName("CharacterList") as ListBox)?.SelectedItem as CharacterListItem)?.Name;

                var list = new TaskCompletionSource<CharacterCatalog>();
                var load = page.LoadAsync("Genshin", _ => list.Task);
                page.OpenWhenReady(CharacterTeamIndexTests.Nahida);
                list.SetResult(catalog);
                CharacterOverviewRenderTests.Pump(() => load.IsCompleted);
                Assert.AreEqual("Nahida", Open());

                page.OpenWhenReady(CharacterTeamIndexTests.Flins);
                Assert.AreEqual("Flins", Open(), "the list is there: at once");
                var again = page.LoadAsync("Genshin");
                CharacterOverviewRenderTests.Pump(() => again.IsCompleted);
                Assert.AreEqual("Flins", Open(), "a refresh does not bring an older pick back");
            });
        }

        // KAPTION_RENDER_LIVE=1 reads the local profile without writing to it.
        [TestMethod]
        public void Live_StartWithPortraits()
        {
            if (Environment.GetEnvironmentVariable("KAPTION_RENDER_LIVE") != "1") Assert.Inconclusive("Set KAPTION_RENDER_LIVE=1 for the live review renders.");
            RunSta(() =>
            {
                foreach (var (game, wire, lang, palette) in new[]
                {
                    ("Genshin", "genshin", "pl-PL", "Dark"), ("Genshin", "genshin", "en-US", "Light"), ("Genshin", "genshin", "en-US", "Dark"), ("StarRail", "starrail", "pl-PL", "Dark"),
                })
                {
                    CharacterCatalog names;
                    string iconDir, testRoot = GameDataPaths.TestRoot;
                    try
                    {
                        GameDataPaths.TestRoot = null; // the real profile, for this one read
                        iconDir = Path.Combine(GameDataPaths.GameDir(game), "icons");
                        names = CharacterCatalogService.NamesAsync(game).GetAwaiter().GetResult();
                        Assert.AreEqual(CharacterCatalogService.GetAsync(game).GetAwaiter().GetResult().Characters.Count, names.Characters.Count, $"{game}: the short read and the full one");
                        Console.WriteLine($"{game}: {CharacterCatalogService.StateOf(game)}");
                        CharacterCatalogService.Invalidate(game);
                    }
                    finally { GameDataPaths.TestRoot = testRoot; }
                    Console.WriteLine($"{game}: {names.Characters.Count} characters, newest: {string.Join(", ", NewestCharacters.Pick(names, DateTimeOffset.UtcNow, 8).Select(c => $"{c.Name} {c.ReleaseDate}"))}");
                    if (names.IsEmpty) continue;
                    var host = LoadLooseWindow("Views/SettingsWindow.xaml", lang, out var window, palette);
                    ShellRenderTests.Fill(host, window, ShellRenderTests.Scene.WaitingForGame, lang);
                    if (wire == "genshin") ShellRenderTests.FillCodes(host, window, lang);
                    var items = Items(names, iconDir, DateTimeOffset.UtcNow);
                    Console.WriteLine($"{game}, {names.Characters.Count}: " + string.Join(", ", items.Select(i => $"{i.Name}{(i.IconPath == null ? " (no picture)" : "")}")));
                    ((StartCharacters)window.FindName("StartCharacters")).Show(items);
                    foreach (var (w, h) in new[] { (1180.0, 780.0), (1180.0, 1500.0), (960.0, 780.0), (1280.0, 720.0) })
                    {
                        Layout(host, w, h);
                        DoEvents();
                        Layout(host, w, h);
                        Console.WriteLine(Save(Snapshot(host), $"start-faces-{wire}-{lang}-{palette}-{w:0}x{h:0}.png"));
                    }
                }
            });
        }
    }
}
