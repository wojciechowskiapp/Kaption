using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GI_Subtitles.Views.Shell;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Test.RenderTestKit;

namespace GI_Test
{
    // These renders load XAML without running code-behind.
    [TestClass]
    public class WindowRenderTests
    {
        // The Settings window's default size (no native frame: the whole window is client area).
        private const double SettingsWidth = 1180, SettingsHeight = 780;
        public static readonly string[] Palettes = { "Dark", "Light" };

        [TestMethod]
        public void RendersEverySettingsPage()
        {
            var written = new List<string>();
            RunSta(() =>
            {
                foreach (string palette in Palettes)
                foreach (string lang in new[] { "pl-PL", "en-US" })
                {
                    var host = LoadLooseWindow("Views/SettingsWindow.xaml", lang, out var window, palette);
                    var tabs = (TabControl)window.FindName("NavTabs");
                    Assert.AreEqual(SettingsNavigation.Pages.Count, tabs.Items.Count, "one rail item per page");
                    for (int i = 0; i < tabs.Items.Count; i++)
                    {
                        var tab = (TabItem)tabs.Items[i];
                        Assert.AreEqual(SettingsNavigation.Pages[i], tab.Tag as string, "rail order = SettingsNavigation.Pages");
                        if (lang == "en-US" && i > 0) break;
                        tabs.SelectedIndex = i;
                        Layout(host, SettingsWidth, SettingsHeight);
                        string name = $"window-settings-{i}-{Tag(tab)}-{lang.Substring(0, 2)}-{palette.ToLowerInvariant()}";
                        written.Add(Save(Snapshot(host), name + ".png"));
                        if (lang == "pl-PL") written.Add(Save(Snapshot(host, 1.25), name + "@125.png"));
                    }
                    // Narrow layouts move names below icons.
                    ShellRenderTests.Fill(host, window, ShellRenderTests.Scene.Stopped, lang);
                    ShellRenderTests.FillCodes(host, window, lang);
                    tabs.SelectedIndex = 0;
                    NavRail.SetIsCompact(tabs, true);
                    Layout(host, 960, 640);
                    written.Add(Save(Snapshot(host), $"window-settings-compact-{lang.Substring(0, 2)}-{palette.ToLowerInvariant()}.png"));
                }
            });
            foreach (string p in written) Console.WriteLine(p);
        }

        [TestMethod]
        public void RendersTheSmallWindows()
        {
            var windows = new (string View, double Width, double Height)[]
            {
                ("Views/ModernDialog.xaml", 460, double.NaN),
                ("Views/LoginWindow.xaml", 480, 560),
                ("Views/EulaAcceptanceWindow.xaml", 560, 620),
                ("Views/FileProtectionBootstrapWindow.xaml", 420, 220),
                ("Views/ReferralsWindow.xaml", 560, 640),
            };
            var written = new List<string>();
            RunSta(() =>
            {
                foreach (string palette in Palettes)
                foreach (var (view, width, height) in windows)
                {
                    var host = LoadLooseWindow(view, "pl-PL", out _, palette);
                    if (host.Background is SolidColorBrush b && b.Color.A == 0)
                        host.Background = new SolidColorBrush(Color.FromRgb(0x5A, 0x5F, 0x6B)); // transparent windows
                    Layout(host, width, height);
                    string name = view.Substring(view.LastIndexOf('/') + 1).Replace(".xaml", "");
                    written.Add(Save(Snapshot(host), $"window-{name}-pl-{palette.ToLowerInvariant()}.png"));
                    written.Add(Save(Snapshot(host, 1.25), $"window-{name}-pl-{palette.ToLowerInvariant()}@125.png"));
                }
            });
            foreach (string p in written) Console.WriteLine(p);
        }

        [TestMethod]
        public void RendersTheFeedbackWindow()
        {
            var written = new List<string>();
            RunSta(() =>
            {
                foreach (string palette in Palettes)
                foreach (string lang in new[] { "pl-PL", "en-US" })
                foreach (var (state, height) in new[] { ("empty", 700.0), ("files", 700.0), ("files-small", 574.0), ("not-all-sent", 700.0) }) // 574: 1366x768 at 125 % without the taskbar
                {
                    var host = LoadLooseWindow("Views/SendFeedbackWindow.xaml", lang, out var window, palette);
                    if (state != "empty")
                        ((ItemsControl)window.FindName("FileList")).ItemsSource = new[]
                        {
                            new GI_Subtitles.Views.SendFeedbackWindow.AddedFile(@"C:\p\zrzut ekranu 2026-12-28 161402.png", new byte[1_830_000]),
                            new GI_Subtitles.Views.SendFeedbackWindow.AddedFile(@"C:\p\a very long name of a file that does not fit on one line of the window.txt", new byte[900]),
                        };
                    if (state == "not-all-sent")
                    {
                        foreach (string gone in new[] { "ComposePanel", "CategoryPanel", "CharCount", "BtnSend", "BtnCancel", "AttachPanel", "BtnAddFile" })
                            ((UIElement)window.FindName(gone)).Visibility = Visibility.Collapsed;
                        ((UIElement)window.FindName("ThanksPanel")).Visibility = Visibility.Visible;
                        var note = (TextBlock)window.FindName("FilesNotSent");
                        note.Text = string.Format((string)host.FindResource("Feedback_FilesNotSent"), "zrzut ekranu.png");
                        note.Visibility = Visibility.Visible;
                    }
                    Layout(host, 540, height);
                    if (state.StartsWith("files"))
                    {
                        var send = (FrameworkElement)window.FindName("BtnSend");
                        double sendEnds = send.TranslatePoint(new Point(0, send.ActualHeight), (UIElement)host).Y;
                        double compose = ((FrameworkElement)window.FindName("ComposePanel")).ActualHeight;
                        Console.WriteLine($"{lang} {state}: {compose:0} px to write, Send ends at {sendEnds:0} of {height:0}");
                        Assert.IsTrue(sendEnds <= height, $"{lang} {state}: Send is cut off, it ends at {sendEnds:0} of {height:0}");
                        Assert.IsTrue(compose >= 60, $"{lang} {state}: room to write, {compose:0} px");
                    }
                    written.Add(Save(Snapshot(host), $"window-feedback-{state}-{lang.Substring(0, 2)}-{palette.ToLowerInvariant()}.png"));
                }
            });
            foreach (string p in written) Console.WriteLine(p);
        }

        [TestMethod]
        public void RendersTheSignInWindowWhenSignInFails()
        {
            var written = new List<string>();
            RunSta(() =>
            {
                foreach (string palette in Palettes)
                foreach (string lang in new[] { "pl-PL", "en-US" })
                foreach (string state in new[] { "rejected", "no-browser" })
                {
                    var host = LoadLooseWindow("Views/LoginWindow.xaml", lang, out var window, palette);
                    string L(string key) => host.TryFindResource(key) as string is { Length: > 0 } text ? text
                        : throw new AssertFailedException($"{lang}: no text for {key}");
                    ((UIElement)window.FindName("InitialPanel")).Visibility = Visibility.Collapsed;
                    if (state == "rejected")
                    {
                        ((UIElement)window.FindName("ErrorPanel")).Visibility = Visibility.Visible;
                        var (title, message) = GI_Subtitles.Views.LoginWindow.FailureText(GI_Subtitles.Services.Security.ActivationFailureReason.ServerRejected);
                        ((TextBlock)window.FindName("ErrorTitle")).Text = L(title.Key);
                        ((TextBlock)window.FindName("ErrorMessage")).Text = L(message.Key);
                        StringAssert.DoesNotMatch(L(message.Key), new System.Text.RegularExpressions.Regex("token"), "no service sentence");
                    }
                    else
                    {
                        // The browser did not open: still waiting, with the link to paste by hand.
                        ((UIElement)window.FindName("LoadingPanel")).Visibility = Visibility.Visible;
                        ((UIElement)window.FindName("ManualLinkPanel")).Visibility = Visibility.Visible;
                        ((TextBox)window.FindName("ManualLinkBox")).Text = "https://kaption.one/activate?port=53682&state=0f3c9a";
                    }
                    Layout(host, 480, 560);
                    written.Add(Save(Snapshot(host), $"window-LoginWindow-{state}-{lang.Substring(0, 2)}-{palette.ToLowerInvariant()}.png"));
                }
            });
            foreach (string p in written) Console.WriteLine(p);
        }

        private static string Tag(TabItem tab) => (tab.Tag as string ?? "tab").ToLowerInvariant();
    }
}
