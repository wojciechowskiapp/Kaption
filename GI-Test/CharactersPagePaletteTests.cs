using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Services.Translation;
using GI_Subtitles.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    // The host supplies shared control styles in every palette.
    [TestClass]
    public class CharactersPagePaletteTests
    {
        private static void WaitFor(Task task)
        {
            CharacterOverviewRenderTests.Pump(() => task.IsCompleted);
            Assert.IsTrue(task.IsCompletedSuccessfully, task.Exception?.ToString());
        }

        private static CharacterOverviewView Shown(CharactersPage page) => (CharacterOverviewView)page.OverviewHost.Content;
        private static CharacterOverviewViewModel Current(CharactersPage page) => (CharacterOverviewViewModel)Shown(page).DataContext;

        private static void WithPage(Action<CharactersPage> check)
        {
            RenderTestKit.RunSta(() =>
            {
                var page = new CharactersPage { GameSource = () => "Genshin", PackReady = () => true, FetchImages = false };
                foreach (var d in RenderTestKit.Strings("en-US")) page.Resources.MergedDictionaries.Add(d);
                var window = new Window { Content = page, Width = 900, Height = 500, Left = -4000, ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None };
                try
                {
                    page.OpenWhenReady(CharacterTeamIndexTests.Columbina);
                    WaitFor(page.LoadAsync("Genshin", _ => Task.FromResult(CharacterTeamIndexTests.Roster())));
                    WaitFor(page.PendingSelection);
                    window.Show();
                    RenderTestKit.DoEvents();
                    check(page);
                }
                finally { window.Close(); }
            });
        }

        [TestMethod]
        public void CatalogReloadKeepsTheOpenSkillAndFinderWhenAnotherSkillIsInserted()
        {
            WithPage(page =>
            {
                bool insert = false;
                page.BuildPage = (record, catalog, lookup) =>
                {
                    var model = CharacterOverviewBuilder.Build(record, catalog, lookup);
                    var skill = new OverviewSkill { Kind = "skill", Name = "Wave", Short = "Water", Description = string.Join("\n", Enumerable.Range(1, 50)) };
                    model.Skills = insert ? [new OverviewSkill { Kind = "skill", Name = "Tide", Description = "Water" }, skill] : [skill];
                    return model;
                };
                void Reload()
                {
                    WaitFor(page.LoadAsync("Genshin"));
                    WaitFor(page.PendingSelection);
                    RenderTestKit.DoEvents();
                }
                Reload();
                var before = Shown(page);
                before.Finder.Expand.IsChecked = true;
                before.ScrollToSection("Skills");
                before.ShowSkill(Current(page).Model.Skills.Single(), scroll: true);
                RenderTestKit.DoEvents();
                before.ScrollTo(before.VerticalOffset + 180);
                before.UpdateLayout();
                Assert.IsTrue(Current(page).Skills.Single().IsExpanded);
                var line = before.Place.Lines.First();
                insert = true;
                Reload();
                Assert.AreNotSame(before, Shown(page));
                Assert.IsTrue(Shown(page).Finder.Expand.IsChecked);
                Assert.IsFalse(Current(page).Skills.First().IsExpanded);
                Assert.IsTrue(Current(page).Skills.Last().IsExpanded);
                Assert.AreEqual(line.Top, Shown(page).Place.Lines.Single(l => l.Text == line.Text).Top, 1.5);
            });
        }

        [TestMethod]
        public void ChangingPaletteDuringRedrawKeepsTheIncomingGuide()
        {
            WithPage(page =>
            {
                page.UsePalette(false);
                var shown = Current(page).Model;
                var catalog = CharacterTeamIndexTests.Roster();
                var latest = CharacterOverviewBuilder.Build(catalog.Find(shown.CharacterId), catalog, null);
                latest.BuildGuide = new OverviewBuildGuide { Lead = new AiLocalized { En = "One" } };
                var redraw = page.RedrawAsync(shown, latest, newText: true);
                page.UsePalette(true);
                WaitFor(redraw);
                Assert.IsTrue(redraw.Result);
                Assert.AreSame(latest, Current(page).Model);
            });
        }

        private static BuildGuide Guide() => BuildGuide.Parse(
            """{"schema":1,"game":"genshin","id":"10000120","take":{"lead":{"en":"One"}}}""", "genshin", CharacterTeamIndexTests.Flins);

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public void AFailedGuideRebuildLeavesTheCachedCharacterUsable(bool immediate)
        {
            WithPage(page =>
            {
                var reply = new TaskCompletionSource<BuildGuide>(TaskCreationOptions.RunContinuationsAsynchronously);
                int builds = 0;
                page.FetchImages = true;
                page.FetchVisuals = (_, _) => Task.FromResult(false);
                page.LatestGuide = (_, _) => reply.Task;
                page.BuildPage = (record, catalog, lookup) => ++builds == 1
                    ? CharacterOverviewBuilder.Build(record, catalog, lookup) : throw new InvalidOperationException();
                if (immediate) reply.SetResult(Guide());
                page.OpenCharacter(CharacterTeamIndexTests.Flins);
                if (!immediate)
                {
                    CharacterOverviewRenderTests.Pump(() => Current(page).Model.CharacterId == CharacterTeamIndexTests.Flins);
                    Assert.AreEqual(CharacterTeamIndexTests.Flins, Current(page).Model.CharacterId);
                    reply.SetResult(Guide());
                }
                WaitFor(page.PendingSelection);
                Assert.AreEqual(2, builds);
                Assert.AreEqual(CharacterTeamIndexTests.Flins, Current(page).Model.CharacterId);
                Assert.IsTrue(Shown(page).IsVisible && Shown(page).IsEnabled);
            });
        }

        [TestMethod]
        public void ADownloadedSkillIconAppearsWhileTheGuideIsStillPending()
        {
            WithPage(page =>
            {
                var reply = new TaskCompletionSource<BuildGuide>(TaskCreationOptions.RunContinuationsAsynchronously);
                var pictures = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                string path = Path.Combine(RenderTestKit.RepoRoot(), "GI-Subtitles", "Assets", "GameIcons", "genshin.png");
                page.FetchImages = true;
                page.BuildPage = (record, catalog, lookup) => new CharacterOverviewModel
                {
                    Game = catalog.Game, CharacterId = record.Id, Name = record.Name, Skills = [new OverviewSkill { Name = "Wave" }]
                };
                page.LatestGuide = (_, _) => reply.Task;
                page.FetchVisuals = async (model, _) =>
                {
                    await pictures.Task;
                    model.Skills.Single().IconPath = path;
                    return true;
                };
                page.OpenCharacter(CharacterTeamIndexTests.Flins);
                CharacterOverviewRenderTests.Pump(() => Current(page).Model.CharacterId == CharacterTeamIndexTests.Flins);
                Assert.IsNull(Current(page).Skills.Single().IconPath);
                pictures.SetResult(true);
                CharacterOverviewRenderTests.Pump(() => Current(page).Skills.Single().IconPath == path);
                Assert.AreEqual(path, Current(page).Skills.Single().IconPath);
                reply.SetResult(Guide());
                WaitFor(page.PendingSelection);
                Assert.IsNotNull(Current(page).Model.BuildGuide);
                Assert.AreEqual(path, Current(page).Skills.Single().IconPath);
            });
        }

        [TestMethod]
        public void ReplacingAPackRetiresTheHiddenSelectionWithoutOpeningTheTab()
        {
            RenderTestKit.RunSta(() =>
            {
                var page = new CharactersPage { GameSource = () => "Genshin", PackReady = () => true };
                var weak = LoadHidden(page);
                var hidden = page.PendingSelection;
                Assert.IsFalse(hidden.IsCompleted);
                page.PackSource = () => null;
                page.PackChanged();
                WaitFor(hidden);
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                Assert.IsFalse(weak.IsAlive);
                GC.KeepAlive(page);
            });

            static WeakReference LoadHidden(CharactersPage page)
            {
                var matcher = new OptimizedMatcher(new() { ["Wave"] = "Fala" }, "EN");
                page.PackSource = () => matcher;
                WaitFor(page.LoadAsync("Genshin", static _ => Task.FromResult(
                    CharacterTeamIndexTests.Catalog("""{"id":"1","name":"Wave","skills":[]}"""))));
                CharacterOverviewRenderTests.Pump(() => page.OverviewHost.Content != null);
                Assert.IsNotNull(page.OverviewHost.Content);
                return new WeakReference(matcher);
            }
        }

        private static string CharacterPalette(CharactersPage page) =>
            page.Resources.MergedDictionaries.Select(d => d.Source?.OriginalString ?? "")
                .FirstOrDefault(s => s.Contains("CharacterPalette")) ?? "";

        [TestMethod]
        public void FollowsTheHostPalette_AndTheThemeSwitch()
        {
            RenderTestKit.RunSta(() =>
            {
                var host = new Border();
                host.Resources.MergedDictionaries.Add(RenderTestKit.Dictionary("Themes/Palette.Dark.xaml"));
                host.Resources.MergedDictionaries.Add(RenderTestKit.Dictionary("Resources/ModernStyles.xaml"));
                foreach (var d in RenderTestKit.Strings("pl-PL")) host.Resources.MergedDictionaries.Add(d);

                var page = new CharactersPage { FetchImages = false };
                host.Child = page;
                StringAssert.EndsWith(CharacterPalette(page), "CharacterPaletteDark.xaml", "a dark host gets the dark page, with no call from the host");

                // ThemeService swaps the palette slot in place, then the shell asks the page to follow.
                host.Resources.MergedDictionaries[0] = RenderTestKit.Dictionary("Themes/Palette.Light.xaml");
                page.SyncPaletteWithApp();
                StringAssert.EndsWith(CharacterPalette(page), "CharacterPaletteLight.xaml");
            });
        }

        [TestMethod]
        public void TheResolvedColourDecides_HighContrastIncluded()
        {
            Assert.IsTrue(CharactersPage.IsDarkSurface(Colors.Black), "high contrast black");
            Assert.IsTrue(CharactersPage.IsDarkSurface(Color.FromRgb(0x0B, 0x0D, 0x17)), "ink canvas");
            Assert.IsFalse(CharactersPage.IsDarkSurface(Colors.White), "high contrast white");
            Assert.IsFalse(CharactersPage.IsDarkSurface(Color.FromRgb(0xF7, 0xF8, 0xFC)), "light canvas");
        }

        [TestMethod]
        public void NoPrivateCopyOfTheSharedStyles()
        {
            RenderTestKit.RunSta(() =>
            {
                var page = new CharactersPage { FetchImages = false };
                Assert.IsFalse(page.Resources.MergedDictionaries.Any(d => d.Source?.OriginalString.Contains("ModernStyles") == true),
                    "Settings merges ModernStyles.xaml; a copy inside the page duplicates every style and shadows the app's");
            });
        }
    }
}
