using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Services.QuickTranslate;
using GI_Subtitles.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Test.RenderTestKit;

namespace GI_Test
{
    [TestClass]
    public class QuickTranslateGuideTests
    {
        [TestMethod]
        public void NonDefaultSkillOpensItsOwnKitAndCopiesTheGuideWithoutATranslation()
        {
            var catalog = CharacterOverviewBuilderTests.WithVariants();
            string[] lines = ["Cloudlancer Art: Torrent"];
            var hit = new CharacterDetector(catalog).ForPopup(lines);
            Assert.IsTrue(hit.Automatic);
            var model = CharacterOverviewBuilder.Build(hit.Record, catalog, null, hit.Skill.Variant);
            Assert.AreEqual("original", model.Variant);
            RunSta(() =>
            {
                var context = new QuickTranslateContext(model, hit.Record, lines, hit.Skill);
                var view = new CharacterOverviewView(model);
                var popup = new QuickTranslatePopup([QuickTranslateSegment.Unmatched(lines[0])], QuickTranslateSettings.FromValues("Manual", 8, 16),
                    new System.Drawing.Rectangle(20, 20, 400, 90));
                popup.SetCharacter(view, context, () => "guide", hit.Automatic);
                DoEvents();
                Assert.AreEqual(lines[0], context.Skill.EnglishName);
                Assert.IsTrue(((CharacterOverviewViewModel)view.DataContext).Skills[1].IsExpanded);
                Assert.AreEqual("guide", popup.CopyText());
                popup.BackButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.AreEqual(lines[0], popup.CopyText());
                var run = new System.Windows.Documents.Run(lines[0]);
                var text = new TextBlock(run);
                Assert.IsTrue(QuickTranslatePopup.IsWithin(run, text));
                Assert.IsFalse(QuickTranslatePopup.IsWithin(run, popup.CloseButton));
            });
        }

        [TestMethod]
        public void AutomaticGuideShowsTheRecognizedSkillAndKeepsTheTranslationAndBackChoice()
        {
            var catalog = CharacterOverviewBuilderTests.WithVariants();
            var record = catalog.Find("1002");
            CheckGuide(record, CharacterOverviewBuilder.Build(record, catalog, null, "original"), 2);
        }

        [TestMethod]
        public void ASelectionWithNoMatchShowsOnlyTheOriginalAndAnUncertainGuideStaysManual()
        {
            var catalog = CharacterOverviewBuilderTests.WithVariants();
            var record = catalog.Find("1002");
            var model = CharacterOverviewBuilder.Build(record, catalog, null, "original");
            string[] lines = model.Skills.Take(2).Select(s => s.EnglishName).ToArray();
            RunSta(() =>
            {
                var popup = new QuickTranslatePopup(lines.Select(QuickTranslateSegment.Unmatched).ToArray(),
                    QuickTranslateSettings.FromValues("Manual", 8, 16), new System.Drawing.Rectangle(20, 20, 400, 90));
                foreach (var d in Strings("pl-PL")) popup.Resources.MergedDictionaries.Add(d);
                Assert.AreEqual(Visibility.Collapsed, popup.ContextStrip.Visibility);
                Assert.AreEqual(Visibility.Collapsed, popup.OriginalToggle.Visibility);
                StringAssert.Contains(popup.CopyText(), lines[0]);
                var suggestion = new QuickTranslateContext(model, record, lines, tentative: true);
                popup.SetCharacter(new CharacterOverviewView(model), suggestion, () => "guide", automatic: true);
                Assert.AreEqual("Pokaż poradnik", popup.OpenCardButton.Content);
                Assert.AreEqual(Visibility.Collapsed, popup.RecognisedIcon.Visibility);
                Assert.AreEqual(popup.FindResource("QuickTranslate_Possible"), popup.Recognition.Text);
                Assert.IsFalse(suggestion.IsExpanded);
                Assert.IsNull(suggestion.Skill);
                popup.OpenCardButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.IsTrue(suggestion.IsExpanded);
                Assert.IsNull(suggestion.SectionToOpen);
                popup.BackButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.AreEqual(Visibility.Collapsed, popup.OriginalToggle.Visibility);
            });
        }

        [TestMethod]
        public void OptionalPublicGuideRender()
        {
            string path = Environment.GetEnvironmentVariable("KAPTION_TEST_CHARACTER_ROSTER");
            if (string.IsNullOrEmpty(path)) Assert.Inconclusive("Set KAPTION_TEST_CHARACTER_ROSTER to a public Genshin roster JSON.");
            using var data = JsonDocument.Parse(File.ReadAllText(path));
            var row = data.RootElement.GetProperty("characters").EnumerateArray().Single(r => r.GetProperty("name").GetString() == "Chiori");
            var skills = row.GetProperty("skills").EnumerateArray().ToArray();
            var root = Environment.GetEnvironmentVariable("KAPTION_TEST_CHARACTER_DIR");
            using var http = new HttpClient();
            var cache = new CharacterImageCache(Path.Combine(root ?? OutputDir, "icons"), http);
            string Cached(string image) => cache.CachedPathOrNull("https://enka.network/ui/" + Path.GetFileNameWithoutExtension(image) + ".png");
            static string Name(JsonElement skill, string lang) => skill.GetProperty("name").ValueKind == JsonValueKind.String
                ? skill.GetProperty("name").GetString() : skill.GetProperty("name").GetProperty(lang).GetString();
            var record = new CharacterRecord
            {
                Id = row.GetProperty("id").GetString(), Name = "Chiori",
                Skills = skills.Select(s => new CharacterSkill
                {
                    Name = Name(s, "en"),
                    Kind = s.GetProperty("kind").GetString()
                }).ToList()
            };
            var markers = SkillMarkers.ForRecord("genshin", record.Skills, null);
            var model = new CharacterOverviewModel
            {
                CharacterId = record.Id, Name = record.Name, Game = "genshin", Rarity = 5, Element = "Geo",
                PageUrlPl = CharacterPageLink.PageUrl("genshin-impact", row.GetProperty("slug").GetString(), "pl"),
                PageUrlEn = CharacterPageLink.PageUrl("genshin-impact", row.GetProperty("slug").GetString(), "en"),
                IconPath = Cached(row.GetProperty("image").GetString()),
                Skills = skills.Select((s, i) => new OverviewSkill
                {
                    EnglishName = record.Skills[i].Name, Name = Name(s, "pl"),
                    Marker = markers[i], KindKey = "Char_Kind_" + record.Skills[i].Kind,
                    Kind = record.Skills[i].Kind, Description = s.GetProperty("desc").GetProperty("pl").GetString(),
                    IconPath = Cached(s.GetProperty("icon").GetString())
                }).ToList()
            };
            CheckGuide(record, model, 6);
        }

        private static void CheckGuide(CharacterRecord record, CharacterOverviewModel model, int rankIndex)
        {
            RunSta(() =>
            {
                foreach (var (culture, width, rowIndex) in new[] { ("pl-PL", 540, 1), ("en-US", 390, rankIndex) })
                {
                    var pick = model.Skills[rowIndex];
                    var exact = record.Skills.Single(s => s.Name == pick.EnglishName);
                    QuickTranslateContext Reading() => new(model, record, [pick.EnglishName], exact);
                    var popup = new QuickTranslatePopup([new QuickTranslateSegment(pick.EnglishName, "k", pick.Name, true)],
                        QuickTranslateSettings.FromValues("Timed", 15, 16), new System.Drawing.Rectangle(20, 20, width, 90));
                    popup.MaxHeight = 660;
                    var chrome = (FrameworkElement)popup.Content;
                    var resources = popup.Resources;
                    popup.Content = null;
                    popup.Resources = new ResourceDictionary();
                    var host = new Border { Child = chrome, Background = Brushes.Black, Padding = new Thickness(8) };
                    host.Resources.MergedDictionaries.Add(resources);
                    foreach (var d in Strings(culture)) host.Resources.MergedDictionaries.Add(d);
                    var view = new CharacterOverviewView(model);
                    var reading = Reading();
                    popup.SetCharacter(view, reading, () => model.ToPlainText(), automatic: true);
                    Layout(host, width, 660);
                    DoEvents();
                    Layout(host, width, 660);
                    Assert.IsTrue(reading.IsExpanded);
                    Assert.AreEqual(Visibility.Visible, popup.BodyScroll.Visibility);
                    Assert.AreEqual(Visibility.Visible, popup.BackButton.Visibility);
                    var skillEdge = popup.SkillLabel.TransformToAncestor(popup.ContextStrip)
                        .Transform(new Point(popup.SkillLabel.ActualWidth, 0)).X;
                    if (popup.SiteButton.Visibility == Visibility.Visible)
                        Assert.IsTrue(skillEdge <= popup.SiteButton.TransformToAncestor(popup.ContextStrip).Transform(new Point()).X);
                    if (model.PageUrlFor(culture).Length > 0)
                    {
                        Assert.AreEqual(Visibility.Visible, popup.SiteButton.Visibility);
                        Assert.AreEqual(model.PageUrlFor(culture), popup.SiteButton.Tag);
                        Assert.IsTrue(popup.SiteButton.Focusable && popup.SiteButton.IsTabStop);
                    }
                    Assert.AreEqual(pick.Name, popup.CopyText());
                    Assert.IsFalse(popup.ShowActivated);
                    var tabs = Descendants<RadioButton>(view.InlineTabs).ToList();
                    Assert.IsTrue(tabs.Count >= 1 && tabs.All(tab => !tab.Focusable));
                    typeof(Window).GetMethod("OnActivated", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                        .Invoke(popup, [EventArgs.Empty]);
                    Layout(host, width, 660);
                    Assert.IsTrue(tabs.All(tab => tab.Focusable && tab.IsTabStop));
                    Assert.IsTrue(tabs.All(tab => !string.IsNullOrWhiteSpace(System.Windows.Automation.AutomationProperties.GetName(tab))));
                    foreach (ButtonBase button in new ButtonBase[] { popup.OriginalToggle, popup.CopyButton, popup.PinButton, popup.CloseButton })
                    {
                        Assert.IsTrue(button.Focusable && button.IsTabStop);
                        var name = System.Windows.Automation.AutomationProperties.GetName(button);
                        Assert.IsFalse(string.IsNullOrWhiteSpace(name));
                        Assert.AreEqual(button.ToolTip, name);
                    }
                    var vm = (CharacterOverviewViewModel)view.DataContext;
                    Assert.IsTrue(rowIndex == 1 ? vm.Skills[1].IsExpanded : vm.Progression[0].IsExpanded);
                    var cards = rowIndex == 1 ? view.SkillCards : view.RankCards;
                    var card = (FrameworkElement)cards.ItemContainerGenerator.ContainerFromIndex(rowIndex == 1 ? 1 : 0);
                    var action = Descendants<ToggleButton>(card).First();
                    Assert.IsTrue(action.Focusable && action.IsTabStop);
                    Assert.IsFalse(string.IsNullOrEmpty(System.Windows.Automation.AutomationProperties.GetName(action)));
                    double y = card.TransformToAncestor(view.Scroller).Transform(new Point(0, 0)).Y;
                    Assert.IsTrue(y >= view.InlineTabs.ActualHeight - 2 && y + 20 <= view.Scroller.ActualHeight,
                        $"Selected skill should be visible under the tabs at {y} in a {view.Scroller.ActualHeight} high guide.");
                    Save(Snapshot(host), $"quick-guide-{record.Name}-{culture}.png");
                    Save(Snapshot(host, 2), $"quick-guide-{record.Name}-{culture}-200.png");
                    popup.BackButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.AreEqual(Visibility.Collapsed, popup.SiteButton.Visibility);
                    Assert.IsFalse(reading.IsExpanded);
                    var reloaded = Reading();
                    popup.SetCharacter(new CharacterOverviewView(model), reloaded, () => model.ToPlainText(), automatic: true);
                    Assert.IsFalse(reloaded.IsExpanded);
                    Assert.AreEqual(Visibility.Collapsed, popup.OverviewHost.Visibility);
                    Assert.AreEqual(Visibility.Visible, popup.OpenCardButton.Visibility);
                    var optedOut = new QuickTranslatePopup([], QuickTranslateSettings.FromValues("Manual", 8, 16, false),
                        new System.Drawing.Rectangle(20, 20, width, 90));
                    var manual = Reading();
                    optedOut.SetCharacter(new CharacterOverviewView(model), manual, () => model.ToPlainText(), automatic: true);
                    Assert.IsFalse(manual.IsExpanded);
                    Assert.AreEqual(Visibility.Visible, optedOut.OpenCardButton.Visibility);
                }
            });
        }
    }
}
