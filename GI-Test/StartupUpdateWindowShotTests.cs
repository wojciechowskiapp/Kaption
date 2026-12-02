using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using GI_Subtitles.Services.Update;
using GI_Subtitles.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Test.RenderTestKit;

namespace GI_Test
{
    /// <summary>
    /// "Aktualizuję Kaption…", the start's update window, as the player sees it: dark palette, Polish and English,
    /// mid-download and with "Skip" shown. A review render, not a check: only with KAPTION_RENDER_UPDATE_WINDOW=1, into
    /// %TEMP%\kaption-render\startup-update-*.png.
    /// </summary>
    [TestClass]
    public class StartupUpdateWindowShotTests
    {
        [TestMethod]
        public void StartupUpdateWindow_Renders()
        {
            if (Environment.GetEnvironmentVariable("KAPTION_RENDER_UPDATE_WINDOW") != "1")
                Assert.Inconclusive("Set KAPTION_RENDER_UPDATE_WINDOW=1 for the start's update window renders.");
            var written = new List<string>();
            RunSta(() =>
            {
                foreach (var (lang, tag) in new[] { ("pl-PL", "pl"), ("en-US", "en") })
                foreach (bool skip in new[] { false, true })
                {
                    var never = new TaskCompletionSource<bool>();
                    var w = new StartupUpdateWindow("2.6.4", (_, _) => never.Task, StartupUpdateOptions.Default);
                    try
                    {
                        ((ProgressBar)w.FindName("Bar")).Value = 42;
                        ((TextBlock)w.FindName("PercentText")).Text = "42%";
                        if (skip) ((FrameworkElement)w.FindName("SkipPanel")).Visibility = Visibility.Visible;
                        var detail = (TextBlock)w.FindName("DetailText");
                        var host = Host(w, lang);
                        // The window formats this line from the app's resources, which a test has none of.
                        detail.Text = string.Format((string)host.FindResource("Update_AtStart_Detail_Format"), "2.6.4");
                        Layout(host, 440);
                        written.Add(Save(Snapshot(host, 2.0), $"startup-update-{tag}-{(skip ? "skip" : "working")}.png"));
                    }
                    finally
                    {
                        w.Close();
                    }
                }
            });
            foreach (string p in written) Console.WriteLine(p);
        }

        private static Border Host(Window w, string lang)
        {
            var content = (UIElement)w.Content;
            var resources = w.Resources;
            w.Content = null;
            w.Resources = new ResourceDictionary();
            var host = new Border { Child = content, UseLayoutRounding = true, SnapsToDevicePixels = true };
            host.Resources.MergedDictionaries.Add(Dictionary("Themes/Tokens.xaml"));
            host.Resources.MergedDictionaries.Add(Dictionary("Themes/Palette.Dark.xaml"));
            host.Resources.MergedDictionaries.Add(Dictionary("Themes/Shell.xaml"));
            foreach (var d in Strings(lang)) host.Resources.MergedDictionaries.Add(d);
            host.Resources.MergedDictionaries.Add(resources);
            host.SetResourceReference(Border.BackgroundProperty, "BgBrush");
            host.SetResourceReference(TextElement.ForegroundProperty, "TextBrush");
            return host;
        }
    }
}
