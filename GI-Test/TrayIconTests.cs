using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using Ellipse = System.Windows.Shapes.Ellipse;
using GI_Subtitles.Core.Monitors;
using GI_Subtitles.Core.UI;
using GI_Subtitles.Views;
using GI_Subtitles.Views.Shell;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Test.RenderTestKit;
using Drawing = System.Drawing;
using Media = System.Windows.Media;

namespace GI_Test
{
    [TestClass]
    public class TrayIconTests
    {
        private static readonly int[] TraySizes = { 16, 20, 24, 32 };

        [TestMethod]
        public void TrayStates_MatchTheStatusChip()
        {
            RunSta(() =>
            {
                foreach (StartCardKind kind in Enum.GetValues(typeof(StartCardKind)))
                {
                    var dot = new Ellipse();
                    dot.Resources["SuccessBrush"] = Media.Brushes.Green;
                    dot.Resources["WarnBrush"] = Media.Brushes.Orange;
                    dot.Resources["ErrorBrush"] = Media.Brushes.Red;
                    dot.Resources["TextTertiaryBrush"] = Media.Brushes.Gray;
                    object Find(string name) => name == "StateChipDot" ? dot : null;
                    SettingsWindow.ApplyStateChipTo(Find, new StartCardState { Kind = kind }, (k, f) => f);
                    var chip = dot.Fill == Media.Brushes.Green ? TrayIcons.Success
                        : dot.Fill == Media.Brushes.Orange ? TrayIcons.Warn
                        : dot.Fill == Media.Brushes.Red ? TrayIcons.Error : (Drawing.Color?)null;
                    var tray = SettingsWindow.TrayStateFor(kind);
                    Assert.AreEqual(chip, TrayIcons.DotFor(tray), $"{kind}: the tray's dot is the chip's ({tray})");
                }
            });
        }

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int index);

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

        // Windows distinguishes icon double-clicks from notification clicks. Handle a notice only once.
        [TestMethod]
        public void TheIcon_AnswersWhatWindowsSends()
        {
            RunSta(() =>
            {
                using var icon = new TrayIcon(new System.Windows.Controls.ContextMenu(), null, "Kaption", visible: false);
                int opened = 0;
                icon.DoubleClick += () => opened++;
                void Windows(int what) => SendMessage(icon.Handle, TrayIcon.TrayMessage, new IntPtr(1), new IntPtr(what));

                Windows(0x0203);
                Assert.AreEqual(1, opened);
                Assert.IsFalse(icon.ShowNotice("t", "b", () => Assert.Fail("never shown")), "no icon, no notice, and it says so");
                Windows(0x0405);
                Assert.AreEqual(1, opened, "a click on a notice is not a double-click on the icon");

                icon.Dispose();
                icon.Dispose();
            });
        }

        [TestMethod]
        public void Screens_AreTheMonitorsOfTheDesktop()
        {
            Screen[] all = Screen.AllScreens;
            // Without a monitor list Kaption takes the whole desktop for one monitor called DISPLAY, and the checks below would still pass.
            const int visibleMonitors = 80;
            if (GetSystemMetrics(visibleMonitors) is > 0 and var count) Assert.AreEqual(count, all.Length);
            Assert.IsTrue(all.All(s => s.DeviceName != "DISPLAY") || GetSystemMetrics(visibleMonitors) == 0);
            Assert.AreEqual(1, all.Count(s => s.Primary));
            Assert.AreEqual(Drawing.Point.Empty, Screen.PrimaryScreen.Bounds.Location, "the main monitor is the origin");
            foreach (Screen s in all)
            {
                Assert.IsTrue(DesktopState.VirtualScreen.Contains(s.Bounds) && s.Bounds.Contains(s.WorkingArea), s.DeviceName);
                var middle = new Drawing.Point(s.Bounds.X + s.Bounds.Width / 2, s.Bounds.Y + s.Bounds.Height / 2);
                Assert.AreEqual(s.DeviceName, Screen.FromPoint(middle).DeviceName);
                Assert.AreEqual(s.DeviceName, Screen.FromRectangle(s.Bounds).DeviceName);
            }
        }

        [TestMethod]
        public void TrayIcons_TileAndDot_AtEverySmallIconSize()
        {
            foreach (TrayState state in Enum.GetValues(typeof(TrayState)))
            foreach (int size in TraySizes)
            {
                using var bmp = TrayIcons.Render(state, size);
                // The tile, left of the K: the brand gradient while Kaption is on, grey when stopped or stuck.
                var tile = bmp.GetPixel((int)(size * 0.12), size / 2);
                if (TrayIcons.BrandTile(state)) Assert.IsTrue(tile.B > tile.R + 40, $"{state} {size}px: brand tile, got {tile}");
                else Assert.IsTrue(Math.Abs(tile.R - TrayIcons.Idle.R) < 12 && Math.Abs(tile.B - TrayIcons.Idle.B) < 12, $"{state} {size}px: grey tile, got {tile}");

                var centre = TrayIcons.DotCentre(size);
                var px = bmp.GetPixel(Math.Min(size - 1, centre.X), Math.Min(size - 1, centre.Y));
                if (TrayIcons.DotFor(state) is Drawing.Color dot)
                    Assert.IsTrue(Math.Abs(px.R - dot.R) + Math.Abs(px.G - dot.G) + Math.Abs(px.B - dot.B) < 40, $"{state} {size}px: the chip's dot, got {px}");
                else
                    Assert.IsFalse(Near(px, TrayIcons.Success) || Near(px, TrayIcons.Warn) || Near(px, TrayIcons.Error), $"{state} {size}px: no dot");
            }
        }

        private static bool Near(Drawing.Color a, Drawing.Color b) => Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B) < 40;

        [TestMethod]
        public void AppIcons_HaveAFrameForEveryWindowsScale()
        {
            string root = RepoRoot();
            if (root == null) Assert.Inconclusive("Repository root not found.");
            foreach (string name in new[] { "kaption.ico", "kaption-running.ico" })
            {
                byte[] b = File.ReadAllBytes(Path.Combine(root, "GI-Subtitles", "Resources", name));
                int n = BitConverter.ToUInt16(b, 4);
                var sizes = Enumerable.Range(0, n).Select(i => b[6 + 16 * i] == 0 ? 256 : b[6 + 16 * i]).OrderBy(s => s).ToArray();
                CollectionAssert.AreEqual(new[] { 16, 20, 24, 32, 40, 48, 64, 96, 128, 256 }, sizes, name);
            }
        }

        [TestMethod]
        public void RendersTheTrayStates_OnLightAndDarkTaskbars()
        {
            string path = null;
            RunSta(() =>
            {
                var states = (TrayState[])Enum.GetValues(typeof(TrayState));
                const int scale = 4, gap = 12;
                int width = gap + TraySizes.Sum(s => s * scale / 2 + gap) + 120;
                int band = states.Length * (32 * scale / 2 + gap) + gap;
                using var sheet = new Drawing.Bitmap(width, 2 * band + gap);
                using (var g = Drawing.Graphics.FromImage(sheet))
                {
                    g.InterpolationMode = Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
                    g.PixelOffsetMode = Drawing.Drawing2D.PixelOffsetMode.Half;
                    int y = gap;
                    foreach (var taskbar in new[] { Drawing.Color.FromArgb(0xF3, 0xF3, 0xF3), Drawing.Color.FromArgb(0x1F, 0x1F, 0x1F) })
                    {
                        using (var bg = new Drawing.SolidBrush(taskbar))
                            g.FillRectangle(bg, 0, y - gap / 2, sheet.Width, states.Length * (32 * scale / 2 + gap) + gap);
                        foreach (var state in states)
                        {
                            int x = gap;
                            foreach (int size in TraySizes)
                            {
                                using var icon = TrayIcons.Render(state, size);
                                g.DrawImage(icon, x, y, size * scale / 2, size * scale / 2);
                                x += size * scale / 2 + gap;
                            }
                            y += 32 * scale / 2 + gap;
                        }
                        y += gap;
                    }
                }
                using var ms = new MemoryStream();
                sheet.Save(ms, Drawing.Imaging.ImageFormat.Png);
                ms.Position = 0;
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = ms;
                image.EndInit();
                image.Freeze();
                path = SaveReview(image, "tray/tray-states.png");
            });
            Console.WriteLine(path);
        }
    }
}
