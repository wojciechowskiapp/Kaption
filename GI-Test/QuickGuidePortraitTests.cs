using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Services.QuickTranslate;
using GI_Subtitles.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Test.RenderTestKit;

namespace GI_Test
{
    [TestClass]
    public class QuickGuidePortraitTests
    {
        [TestMethod]
        public void GuideLimitsLeaveRoomAroundTheCardAndPreserveLargeSelections()
        {
            Assert.AreEqual(new Size(480, 457.6), QuickTranslatePopup.GuideLimits(new Size(380, 364), new Size(960, 520)));
            Assert.AreEqual(new Size(640, 728), QuickTranslatePopup.GuideLimits(new Size(640, 728), new Size(1920, 1040)));
            Assert.AreEqual(360, QuickTranslatePopup.GuideLimits(new Size(340, 364), new Size(376, 520)).Width);
        }

        [TestMethod]
        public void DraggedGuideStaysOnItsMonitorWithoutMovingAnAlreadyVisibleWindow()
        {
            var work = new Rect(-1920, 40, 1920, 1040);
            var size = new Size(960, 916);
            Assert.AreEqual(new Point(-960, 164), QuickTranslatePopup.KeepVisible(new Point(-740, 330), size, work));
            Assert.AreEqual(new Point(-1440, 60), QuickTranslatePopup.KeepVisible(new Point(-1440, 60), size, work));
        }

        [TestMethod]
        public void CleanCacheLoadsTheCharacterAndEveryTeamSlotAtThreeScales()
        {
            string source = Environment.GetEnvironmentVariable("KAPTION_TEST_PORTRAIT_CACHE");
            if (string.IsNullOrEmpty(source))
                Assert.Inconclusive("Set KAPTION_TEST_PORTRAIT_CACHE to a folder containing the public Genshin portraits.");
            var catalog = TeamPortraitRenderTests.PublicRoster();
            string[] lines = ["Columbina", "Lv. 90/90"];
            var match = new CharacterDetector(catalog).ForPopup(lines);
            Assert.IsTrue(match.Automatic);
            var model = CharacterOverviewBuilder.Build(match.Record, catalog, null);
            using var reader = new HttpClient();
            using var client = new HttpClient(new LocalPortraits(new CharacterImageCache(source, reader)));
            var cache = new CharacterImageCache(Path.Combine(OutputDir, "portraits-" + Guid.NewGuid().ToString("N")), client);
            CharacterIcons.ApplyCached(model, cache);
            CharacterOverviewViewModel.PrepareVisuals(model);
            Assert.IsNull(model.IconPath);
            var members = model.Teams.SelectMany(t => t.Members).ToList();
            Assert.IsTrue(members.Count >= 8 && members.All(m => m.IconPath == null));
            RunSta(() =>
            {
                foreach (double scale in new[] { 1.0, 1.5, 2.0 })
                {
                    var limits = QuickTranslatePopup.GuideLimits(new Size(Math.Max(380, 600 / scale + 40), 1040 * .7 / scale),
                        new Size(1920 / scale, 1040 / scale));
                    double width = Math.Floor(limits.Width);
                    double height = Math.Floor(limits.Height);
                    var popup = new QuickTranslatePopup([QuickTranslateSegment.Unmatched(lines[0])],
                        QuickTranslateSettings.FromValues("Manual", 8, 16), new System.Drawing.Rectangle(20, 20, 600, 90))
                        { MaxHeight = height };
                    var chrome = (FrameworkElement)popup.Content;
                    var resources = popup.Resources;
                    popup.Content = null;
                    popup.Resources = new ResourceDictionary();
                    var host = new Border { Child = chrome, Background = Brushes.Black };
                    host.Resources.MergedDictionaries.Add(resources);
                    foreach (var d in Strings("pl-PL")) host.Resources.MergedDictionaries.Add(d);
                    var view = new CharacterOverviewView(model);
                    popup.SetCharacter(view, new QuickTranslateContext(model, match.Record, lines), () => model.ToPlainText(), match.Automatic);
                    Layout(host, width, height);
                    if (scale == 1.0)
                    {
                        Assert.AreEqual(Visibility.Visible, popup.OverviewHost.Visibility);
                        Assert.IsTrue(Descendants<Image>(popup.ContextStrip).All(i => i.Source == null));
                        Assert.IsTrue(CharacterOverviewViewModel.FetchVisualsAsync(model, cache).GetAwaiter().GetResult());
                        CharacterOverviewViewModel.PrepareVisuals(model);
                        Assert.IsTrue(members.All(m => m.IconPath != null));
                        Assert.IsNotNull(model.IconPath);
                        Assert.IsFalse(CharacterOverviewViewModel.FetchVisualsAsync(model, cache).GetAwaiter().GetResult());
                        view = new CharacterOverviewView(model);
                        popup.SetCharacter(view, new QuickTranslateContext(model, match.Record, lines), () => model.ToPlainText());
                        Layout(host, width, height);
                        Assert.AreEqual(Visibility.Visible, popup.OverviewHost.Visibility);
                        Assert.AreSame(view, popup.OverviewHost.Content);
                    }
                    Assert.IsTrue(Descendants<Image>(popup.ContextStrip).Any(i => i.Source != null));
                    var site = Descendants<Button>(popup.ContextStrip).SingleOrDefault(b => b.Tag as string == model.PageUrlPl);
                    Assert.IsNotNull(site);
                    Assert.AreEqual(Visibility.Visible, site.Visibility);
                    Assert.IsTrue(site.Focusable && site.IsTabStop);
                    Assert.AreEqual(model.PageUrlPl + "#team", view.Finder.Guide.ToolTip);
                    Assert.AreEqual(Visibility.Visible, view.Finder.Guide.Visibility);
                    Assert.IsTrue(view.ScrollToSection("Teams"));
                    Layout(host, width, height);
                    var icons = Descendants<System.Windows.Shapes.Ellipse>(view.TeamCards).Where(i => i.Fill is ImageBrush).ToList();
                    Assert.AreEqual(members.Count, icons.Count);
                    Assert.IsTrue(icons.All(i => ((ImageBrush)i.Fill).ImageSource != null));
                    Save(Snapshot(host, scale), $"quick-teams-{scale * 100}.png");
                    view.Scroller.ScrollToBottom();
                    Layout(host, width, height);
                    Assert.IsTrue(Math.Abs(view.VerticalOffset - view.Scroller.ScrollableHeight) < 1);
                    Assert.AreEqual(Visibility.Collapsed, popup.BodyScroll.Visibility);
                    Save(Snapshot(host, scale), $"quick-bottom-{scale * 100}.png");
                    popup.BackButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    Assert.AreEqual(Visibility.Visible, popup.BodyScroll.Visibility);
                }
            });
        }

        // Replay real cached image bytes through the production download path. No network or player profile access.
        private sealed class LocalPortraits(CharacterImageCache cache) : HttpMessageHandler
        {
            protected override System.Threading.Tasks.Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
                System.Threading.CancellationToken cancellationToken)
            {
                string path = cache.CachedPathOrNull(request.RequestUri.AbsoluteUri);
                if (path == null) return System.Threading.Tasks.Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
                var content = new ByteArrayContent(File.ReadAllBytes(path));
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
                return System.Threading.Tasks.Task.FromResult(new HttpResponseMessage { Content = content });
            }
        }
    }
}
