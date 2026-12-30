using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using GI_Subtitles.Views.Shell;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Test.RenderTestKit;

namespace GI_Test
{
    // Saved tab IDs and indices must still reach the same content.
    [TestClass]
    public class SettingsNavigationTests
    {
        [TestMethod]
        [DataRow("Dashboard", "Dashboard", null)]
        [DataRow("Regions", "Game", "Region")]
        [DataRow("Appearance", "Appearance", null)]
        [DataRow("General", "Game", "Advanced")]
        [DataRow("Hotkeys", "Hotkeys", null)]
        [DataRow("Translations", "Game", "Packs")]
        [DataRow("Characters", "Characters", null)]
        [DataRow("Community", "More", "Community")]
        [DataRow("Chat", "Tavern", "Chat")]
        [DataRow("Logs", "Help", "Log")]
        [DataRow("Home", "Dashboard", null)]
        [DataRow(" logs ", "Help", "Log")]
        [DataRow("Nope", null, null)]
        [DataRow(null, null, null)]
        public void OldTabIds_LandOnTheirNewPage(string id, string page, string section)
        {
            Assert.AreEqual((page, section), SettingsNavigation.Resolve(id));
        }

        [TestMethod]
        public void TheRailHasThePagesInOrder()
        {
            RunSta(() =>
            {
                LoadLooseWindow("Views/SettingsWindow.xaml", "pl-PL", out var window);
                var tabs = (TabControl)window.FindName("NavTabs");
                string[] tags = tabs.Items.OfType<TabItem>().Select(t => (string)t.Tag).ToArray();
                CollectionAssert.AreEqual(SettingsNavigation.Pages.ToArray(), tags);
                string[] rail = tabs.Items.OfType<TabItem>().Where(t => t.Visibility == Visibility.Visible).Select(t => (string)t.Tag).ToArray();
                CollectionAssert.AreEqual(SettingsNavigation.Rail.ToArray(), rail);
            });
        }

        // Pages without a rail entry need a visible route back.
        [TestMethod]
        public void APageBehindAnotherLightsItsParentAndLeadsBack()
        {
            RunSta(() =>
            {
                var host = LoadLooseWindow("Views/SettingsWindow.xaml", "pl-PL", out var window);
                var tabs = (TabControl)window.FindName("NavTabs");
                TabItem Page(string tag) => tabs.Items.OfType<TabItem>().First(t => (string)t.Tag == tag);
                string[] Lit() => tabs.Items.OfType<TabItem>().Where(t => t.Visibility == Visibility.Visible && NavRail.GetIsCurrent(t)).Select(t => (string)t.Tag).ToArray();
                Layout(host, 1180, 780);

                foreach (string page in SettingsNavigation.Pages)
                {
                    Page(page).IsSelected = true;
                    Layout(host, 1180, 780);
                    string parent = NavRail.GetUnder(Page(page)) ?? page;
                    CollectionAssert.AreEqual(new[] { parent }, Lit(), page);
                    CollectionAssert.Contains(SettingsNavigation.Rail.ToArray(), parent, page);
                }

                // The navigation strip must also appear in the UI Automation tree.
                var peer = UIElementAutomationPeer.CreatePeerForElement(tabs);
                string[] Heard()
                {
                    RailTabs.TellScreenReader(tabs);
                    var page = peer.GetChildren().OfType<TabItemAutomationPeer>().Single(p => ReferenceEquals(p.Item, tabs.SelectedItem));
                    return page.GetChildren().TakeWhile(p => p is ButtonAutomationPeer or RadioButtonAutomationPeer).Select(p => p.GetName()).ToArray();
                }
                Page(SettingsNavigation.Help).IsSelected = true;
                Layout(host, 1180, 780);
                CollectionAssert.AreEqual(new[] { "Więcej" }, Heard(), "before the page, as on screen");
                Page(SettingsNavigation.Look).IsSelected = true;
                Layout(host, 1180, 780);
                CollectionAssert.AreEqual(new[] { "Gra", "Wygląd" }, Heard());

                // Behind Więcej: the way back.
                Page(SettingsNavigation.Help).IsSelected = true;
                Layout(host, 1180, 780);
                var back = (Button)tabs.Template.FindName("PART_Back", tabs);
                back.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, back));
                Assert.IsTrue(Page(SettingsNavigation.More).IsSelected);

                // Napisy: the two pages side by side, each one click from the other.
                Page(SettingsNavigation.Game).IsSelected = true;
                Layout(host, 1180, 780);
                RadioButton[] Choices() => Descendants<RadioButton>(tabs).Where(r => r.GroupName == "RailStrip").ToArray();
                CollectionAssert.AreEqual(new[] { "Gra", "Wygląd" }, Choices().Select(r => (string)r.Content).ToArray());
                Choices()[1].IsChecked = true;
                Layout(host, 1180, 780);
                Assert.IsTrue(Page(SettingsNavigation.Look).IsSelected);
                Choices()[0].IsChecked = true;
                Assert.IsTrue(Page(SettingsNavigation.Game).IsSelected);
            });
        }

        [TestMethod]
        public void StartShowsOneCardOfItsOwnAtATime()
        {
            RunSta(() =>
            {
                LoadLooseWindow("Views/SettingsWindow.xaml", "pl-PL", out var window);
                var stack = (Panel)window.FindName("StartOnceCards");
                var story = (UIElement)window.FindName("NewStoryCard");
                var news = (UIElement)window.FindName("WhatsNewCard");
                UIElement[] Shown() => stack.Children.OfType<Decorator>().Where(d => d.Visibility == Visibility.Visible).Select(d => d.Child).ToArray();
                Assert.AreEqual(0, Shown().Length);
                news.Visibility = Visibility.Visible;
                CollectionAssert.AreEqual(new[] { news }, Shown());
                story.Visibility = Visibility.Visible;
                CollectionAssert.AreEqual(new[] { story }, Shown(), "the first in the list comes before");
                story.Visibility = Visibility.Collapsed;
                CollectionAssert.AreEqual(new[] { news }, Shown(), "the next one takes the place");
                // News behind another card must not consume a showing.
                var place = (OneAtATime)stack;
                int changes = 0;
                place.Changed += () => changes++;
                Assert.IsTrue(place.Shows(news) && !place.Shows(story));
                news.Visibility = Visibility.Collapsed;
                Assert.IsFalse(place.Shows(news));
                Assert.AreEqual(1, changes);
            });
        }

        // Off-screen input root, WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW. Keep native focus with the player.
        private static HwndSource OffScreen() => new(new HwndSourceParameters("Rail", 1180, 780)
        {
            PositionX = -32000, PositionY = -32000, WindowStyle = unchecked((int)0x90000000),
            ExtendedWindowStyle = 0x08000080, TreatAsInputRoot = true, AcquireHwndFocusInMenuMode = false
        });

        // The launch tile disappears with its page. Move focus so the keyboard stays in the window.
        [TestMethod]
        public void OpeningAPageBehindAnotherKeepsTheKeyboardInTheWindow()
        {
            RunSta(() =>
            {
                using var source = OffScreen();
                var host = LoadLooseWindow("Views/SettingsWindow.xaml", "pl-PL", out var window);
                var tabs = (TabControl)window.FindName("NavTabs");
                TabItem Page(string tag) => tabs.Items.OfType<TabItem>().First(t => (string)t.Tag == tag);
                void Open(string tag) { Page(tag).IsSelected = true; Layout(host, 1180, 780); DoEvents(); }
                source.RootVisual = host;
                Open(SettingsNavigation.More);
                InputManager.Current.PushMenuMode(source);
                try
                {
                    foreach (string page in new[] { SettingsNavigation.Help, SettingsNavigation.Hotkeys })
                    {
                        Open(SettingsNavigation.More);
                        Assert.IsTrue(((Button)window.FindName("MoreHelp")).Focus());
                        Open(page);
                        Assert.AreSame(tabs.Template.FindName("PART_Back", tabs), Keyboard.FocusedElement, page);
                    }
                    Open(SettingsNavigation.Game);
                    Assert.IsTrue(Page(SettingsNavigation.Game).Focus());
                    Open(SettingsNavigation.Look);
                    Assert.AreEqual("RailStrip", (Keyboard.FocusedElement as RadioButton)?.GroupName);

                    Open(SettingsNavigation.Help);
                    Assert.IsTrue(host.MoveFocus(new TraversalRequest(FocusNavigationDirection.First)));
                    var walked = new List<DependencyObject> { Keyboard.FocusedElement as DependencyObject };
                    for (int i = 0; i < 6; i++)
                    {
                        if (Keyboard.FocusedElement is not UIElement at || !at.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next))) break;
                        walked.Add(Keyboard.FocusedElement as DependencyObject);
                    }
                    Assert.IsTrue(walked.Any(w => w != null && Page(SettingsNavigation.Help).Content is Visual page && page.IsAncestorOf(w)),
                        "Tab skipped the page: " + string.Join(", ", walked));
                }
                finally { InputManager.Current.PopMenuMode(source); }
            });
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

        // A listening program makes WPF look for the changed page in its menu at once, also while the menu names its pages.
        [TestMethod]
        public void WithAScreenReaderListening_TheKeyboardMovesThroughThePages()
        {
            var events = typeof(UIElement).Assembly.GetType("MS.Internal.Automation.EventMap", throwOnError: true);
            void Listen(string how)
            {
                foreach (var one in new[] { AutomationElementIdentifiers.StructureChangedEvent, AutomationElementIdentifiers.AutomationFocusChangedEvent })
                    events.GetMethod(how, System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic).Invoke(null, [one.Id]);
            }
            RunSta(() =>
            {
                using var source = OffScreen();
                var host = LoadLooseWindow("Views/SettingsWindow.xaml", "pl-PL", out var window);
                var tabs = (TabControl)window.FindName("NavTabs");
                TabItem Page(string tag) => tabs.Items.OfType<TabItem>().First(t => (string)t.Tag == tag);
                void Open(string tag) { Page(tag).IsSelected = true; Layout(host, 1180, 780); DoEvents(); }
                source.RootVisual = host;
                Open(SettingsNavigation.More);
                const int getObject = 0x003D, uiaRoot = -25;
                SendMessage(source.Handle, getObject, IntPtr.Zero, new IntPtr(uiaRoot)); // what a screen reader sends first
                InputManager.Current.PushMenuMode(source);
                Listen("AddEvent");
                try
                {
                    foreach (string page in new[] { SettingsNavigation.Help, SettingsNavigation.Look, SettingsNavigation.Hotkeys })
                    {
                        Open(SettingsNavigation.More);
                        Assert.IsTrue(((Button)window.FindName("MoreHelp")).Focus());
                        Open(page);
                        var heard = UIElementAutomationPeer.FromElement(tabs).GetChildren().OfType<TabItemAutomationPeer>()
                            .Single(p => ReferenceEquals(p.Item, tabs.SelectedItem)).GetChildren();
                        CollectionAssert.Contains(heard, UIElementAutomationPeer.FromElement((UIElement)Keyboard.FocusedElement), page);
                    }
                }
                finally
                {
                    Listen("RemoveEvent");
                    InputManager.Current.PopMenuMode(source);
                }
            });
        }

        [TestMethod]
        public void EverySwitchHasANameForAScreenReader()
        {
            RunSta(() =>
            {
                LoadLooseWindow("Views/SettingsWindow.xaml", "pl-PL", out var window);
                var tabs = (TabControl)window.FindName("NavTabs");
                foreach (CheckBox box in ShellRenderTests.Logical<CheckBox>(tabs))
                {
                    // The first is in the collapsed holder of old controls; the stamina card names the second for its game.
                    if (box.Name is "ReadToggle") continue;
                    string name = AutomationProperties.GetName(box);
                    if (string.IsNullOrEmpty(name)) name = box.Content as string;
                    Assert.IsFalse(string.IsNullOrWhiteSpace(name), $"{box.Name}: a screen reader says only \"on\"");
                }
            });
        }
    }
}
