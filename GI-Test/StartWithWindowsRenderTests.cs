// Pictures of the two new ways to switch "Start with Windows" off, for the pull request: the "New in Kaption" card with
// its one-click button and the line it shows afterwards, and the tray icon's menu with the ticked item. Output:
// %TEMP%\kaption-render\startwin-*.png. Nothing is shown on the desktop and nothing touches the real profile.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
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

        // Nothing clipped: every visible text inside the card's width.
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

        /// <summary>The tray menu as the app builds it: the same item class, drawn through WinForms without showing it.</summary>
        [TestMethod]
        public void RendersTheTrayMenu_WithTheTickedItem()
        {
            var written = new List<string>();
            RunSta(() =>
            {
                foreach (string lang in Langs)
                {
                    var strings = Strings(lang).ToList();
                    string T(string key, string fallback) =>
                        strings.Select(d => d.Contains(key) ? d[key] as string : null).LastOrDefault(s => s != null) ?? fallback;
                    foreach (bool on in new[] { true, false })
                    {
                        var store = new MemorySettingsStore().With(WindowsStartup.SettingKey, on);
                        var sw = new StartWithWindowsSwitch(store, _ => { });
                        using var tray = new StartWithWindowsTrayItem(sw, () => T("Config_AutoStart", "Start with Windows"));
                        using var menu = new System.Windows.Forms.ContextMenuStrip();
                        menu.Items.Add(new System.Windows.Forms.ToolStripMenuItem("2.6.5") { Enabled = false });
                        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
                        menu.Items.Add(new System.Windows.Forms.ToolStripMenuItem(T("shell_Tray_Start", "Start translating")));
                        menu.Items.Add(new System.Windows.Forms.ToolStripMenuItem(T("shell_Tray_Characters", "Characters")));
                        menu.Items.Add(new System.Windows.Forms.ToolStripMenuItem(T("Tray_FixLine", "Fix the last subtitle")));
                        menu.Items.Add(new System.Windows.Forms.ToolStripMenuItem(T("shell_Tray_Settings", "Settings")));
                        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
                        menu.Items.Add(tray.Item);
                        menu.Items.Add(new System.Windows.Forms.ToolStripMenuItem(T("shell_Tray_Exit", "Quit Kaption")));
                        Assert.AreEqual(on, tray.Item.Checked);

                        menu.PerformLayout();
                        var size = menu.PreferredSize;
                        menu.Size = size;
                        using var bitmap = new Bitmap(size.Width, size.Height);
                        menu.DrawToBitmap(bitmap, new Rectangle(Point.Empty, size));
                        string path = Path.Combine(OutputDir, $"startwin-tray-{lang.Substring(0, 2)}-{(on ? "on" : "off")}.png");
                        Directory.CreateDirectory(OutputDir);
                        bitmap.Save(path, ImageFormat.Png);
                        written.Add(path);
                    }
                }
            });
            foreach (string p in written) Console.WriteLine(p);
        }
    }
}
