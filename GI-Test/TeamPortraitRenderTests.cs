using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Windows.Controls;
using System.Windows.Media;
using GI_Subtitles.Services.Characters;
using System.Text.Json;
using System.Text.Json.Nodes;
using GI_Subtitles.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Test.RenderTestKit;

namespace GI_Test
{
    [TestClass]
    public class TeamPortraitRenderTests
    {
        private sealed class Offline : HttpMessageHandler
        {
            public int Requests;
            protected override System.Threading.Tasks.Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken token)
            {
                System.Threading.Interlocked.Increment(ref Requests);
                throw new InvalidOperationException("The render must stay offline.");
            }
        }

        internal static CharacterCatalog PublicRoster()
        {
            // The public roster and desktop wire format share team records. Adapt only the public image path.
            string path = Environment.GetEnvironmentVariable("KAPTION_TEST_CHARACTER_ROSTER");
            if (string.IsNullOrEmpty(path)) Assert.Inconclusive("Set KAPTION_TEST_CHARACTER_ROSTER to a public Genshin roster JSON.");
            var roster = JsonNode.Parse(File.ReadAllText(path));
            roster["icon_base"] = new JsonObject { ["character"] = "https://enka.network/ui/" };
            roster["icon_ext"] = new JsonObject { ["character"] = ".png" };
            foreach (var row in roster["characters"].AsArray())
                row["icon"] = Path.GetFileNameWithoutExtension((string)row["image"]);
            using var input = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(roster));
            return CharacterCatalog.Load(input, "genshin");
        }

        [TestMethod]
        public void PublicRoster_UsesCachedPortraitsWithoutNetworkRequests()
        {
            string root = Environment.GetEnvironmentVariable("KAPTION_TEST_CHARACTER_DIR");
            if (string.IsNullOrEmpty(root)) Assert.Inconclusive("Set KAPTION_TEST_CHARACTER_DIR to an installed Genshin data folder.");
            var catalog = PublicRoster();
            var model = CharacterOverviewBuilder.Build(catalog.Find(CharacterTeamIndexTests.Columbina), catalog, null);
            var offline = new Offline();
            using var client = new HttpClient(offline);
            var cache = new CharacterImageCache(Path.Combine(root, "icons"), client);
            CharacterIcons.ApplyCached(model, cache);
            CharacterOverviewViewModel.PrepareVisuals(model);
            var members = model.Teams.SelectMany(t => t.Members).ToList();
            Console.WriteLine($"Teams: {model.Teams.Count}, slots: {members.Count}, URLs: {members.Count(m => m.IconUrl != null)}, cached: {members.Count(m => m.IconPath != null)}");
            RunSta(() =>
            {
                var view = new CharacterOverviewView(model);
                var host = new Border { Child = view, Background = Brushes.Black };
                foreach (var dictionary in Strings("pl-PL")) host.Resources.MergedDictionaries.Add(dictionary);
                host.Resources.MergedDictionaries.Add(Dictionary("Themes/Palette.Dark.xaml"));
                host.Resources.MergedDictionaries.Add(Dictionary("Resources/CharacterPaletteDark.xaml"));
                host.Resources.MergedDictionaries.Add(Dictionary("Resources/CharacterLayoutPage.xaml"));
                Layout(host, 880, 1160);
                Assert.IsTrue(view.ScrollToSection("Teams"));
                Layout(host, 880, 1160);
                Save(Snapshot(host, 1), "team-portraits.png");
                var cards = (ItemsControl)view.FindName("TeamCards");
                var portraits = Descendants<System.Windows.Shapes.Ellipse>(cards).Where(c => c.Fill is ImageBrush).ToList();
                Console.WriteLine($"Rendered: {portraits.Count(c => ((ImageBrush)c.Fill).ImageSource != null)} of {portraits.Count}");
                Assert.AreEqual(members.Count, portraits.Count);
                Assert.IsTrue(portraits.All(c => ((ImageBrush)c.Fill).ImageSource != null));
                view.Finder.Expand.IsChecked = true;
                view.Finder.Panel.Visibility = System.Windows.Visibility.Visible;
                view.Finder.Apply(model.Teams[0].Members.Select(m => m.Id).ToArray());
                foreach (int width in new[] { 880, 560 })
                {
                    Layout(host, width, 1050);
                    view.ScrollToSection("Teams");
                    Layout(host, width, 1050);
                    Save(Snapshot(host, 1), $"team-portraits-{width}.png");
                    var chips = Descendants<Image>(view.Finder.Choices).ToList();
                    Assert.IsTrue(chips.Count > 0 && chips.All(c => c.Source != null));
                }
            });
            Assert.AreEqual(0, offline.Requests);
        }
    }
}
