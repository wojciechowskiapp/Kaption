using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Controls;
using GI_Subtitles.Core.UI;
using GI_Subtitles.Services.Notices.WhatsNew;
using GI_Subtitles.Services.Startup;
using GI_Subtitles.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Test.RenderTestKit;

namespace GI_Test
{
    [TestClass]
    public class StartWithWindowsRenderTests
    {
        private static readonly string[] Langs = { "pl-PL", "en-US" };

        private static void AssertFits(WhatsNewLead card, string name)
        {
            foreach (var t in Descendants<TextBlock>(card).Where(t => t.IsVisible && t.ActualWidth > 0))
            {
                var box = t.TransformToAncestor(card).TransformBounds(new System.Windows.Rect(0, 0, t.ActualWidth, t.ActualHeight));
                Assert.IsTrue(box.Right <= card.ActualWidth + 0.5, $"{name}: \"{t.Text}\" runs past the card ({box.Right:0} > {card.ActualWidth:0})");
            }
        }

        [TestMethod]
        public void RendersTheCardWithItsButton_AndTheLineAfterItWasClicked()
        {
            var written = new List<string>();
            WhatsNewEntry entry = WhatsNewCatalog.Default.Entries.Single(e => e.Id == "start-with-windows-on-2.6.5");
            RunSta(() =>
            {
                foreach (string lang in Langs)
                foreach (string palette in WindowRenderTests.Palettes)
                {
                    var card = new WhatsNewLead();
                    var host = new Border { Child = card, Padding = new System.Windows.Thickness(24, 8, 24, 24), UseLayoutRounding = true, SnapsToDevicePixels = true };
                    host.Resources.MergedDictionaries.Add(Dictionary("Themes/Tokens.xaml"));
                    host.Resources.MergedDictionaries.Add(Dictionary($"Themes/Palette.{palette}.xaml"));
                    host.Resources.MergedDictionaries.Add(Dictionary("Resources/ModernStyles.xaml"));
                    host.Resources.MergedDictionaries.Add(Dictionary("Themes/Shell.xaml"));
                    foreach (var d in Strings(lang)) host.Resources.MergedDictionaries.Add(d);
                    host.SetResourceReference(Border.BackgroundProperty, "BgBrush");
                    string L(string key, string fallback) => host.TryFindResource(key) as string ?? fallback;

                    var rows = WhatsNewRows.Build(new[] { entry }, lang == "pl-PL", new Dictionary<string, string>(), _ => true);
                    card.Apply(rows, list: false, L);
                    Layout(host, 912 + 48);
                    AssertFits(card, $"startwin-{lang}-{palette}");
                    Assert.AreEqual(System.Windows.Visibility.Visible, card.Shown[0].OffVisibility);
                    written.Add(Save(Snapshot(host), $"startwin-card-{lang.Substring(0, 2)}-{palette.ToLowerInvariant()}.png"));

                    card.SyncDoneRows(_ => false);
                    Layout(host, 912 + 48);
                    AssertFits(card, $"startwin-off-{lang}-{palette}");
                    Assert.AreEqual(System.Windows.Visibility.Visible, card.Shown[0].DoneVisibility);
                    written.Add(Save(Snapshot(host), $"startwin-card-off-{lang.Substring(0, 2)}-{palette.ToLowerInvariant()}.png"));
                }
            });
            foreach (string p in written) Console.WriteLine(p);
        }

        [TestMethod]
        public void RendersTheTrayMenu_WithTheTickedItem()
        {
            var written = new List<string>();
            RunSta(() =>
            {
                foreach (string palette in WindowRenderTests.Palettes)
                foreach (bool on in new[] { true, false })
                {
                    GI_Subtitles.Core.Config.Config.Set(WindowsStartup.SettingKey, on);
                    var tray = new INotifyIcon();
                    ContextMenu menu = tray.BuildMenu();
                    // Inside a popup only a real menu lays out, so the picture is of its panel in a plain host.
                    var items = menu.Items.Cast<Control>().ToList();
                    menu.Items.Clear();
                    var panel = new StackPanel { Margin = new System.Windows.Thickness(4), MinWidth = 216 };
                    var host = new Border { Child = panel, UseLayoutRounding = true, SnapsToDevicePixels = true };
                    host.Resources.MergedDictionaries.Add(Dictionary("Themes/Tokens.xaml"));
                    host.Resources.MergedDictionaries.Add(Dictionary($"Themes/Palette.{palette}.xaml"));
                    host.Resources.MergedDictionaries.Add(Dictionary("Themes/Shell.xaml"));
                    host.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
                    foreach (Control item in items) panel.Children.Add(item);
                    Layout(host, 300);

                    var toggle = items.OfType<MenuItem>().Single(m => m.IsCheckable);
                    Assert.AreEqual(on, toggle.IsChecked, "the tick is the setting");
                    Assert.IsTrue(items.OfType<MenuItem>().All(m => m.Visibility != System.Windows.Visibility.Visible || m.Header is string { Length: > 0 }), "every line has its words");
                    written.Add(Save(Snapshot(host), $"startwin-tray-{palette.ToLowerInvariant()}-{(on ? "on" : "off")}.png"));
                }
            });
            foreach (string p in written) Console.WriteLine(p);
        }
    }
}
