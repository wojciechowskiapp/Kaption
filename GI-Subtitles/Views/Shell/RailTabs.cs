using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace GI_Subtitles.Views.Shell
{
    // A standard TabControl omits the sibling navigation strip from the screen reader tree.
    public sealed class RailTabs : TabControl
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new RailTabsPeer(this);

        public override void OnApplyTemplate()
        {
            base.OnApplyTemplate();
            KeepTabOrder();
        }

        protected override void OnSelectionChanged(SelectionChangedEventArgs e)
        {
            base.OnSelectionChanged(e);
            KeepTabOrder();
        }

        // A hidden TabOnceActiveElement makes WPF skip the whole control. Clear it to reach the strip with Tab.
        // Moving focus to the parent instead would open that tab.
        private void KeepTabOrder()
        {
            if (SelectedItem is not TabItem page || NavRail.GetUnder(page) == null) return;
            LocalValueEnumerator values = GetLocalValueEnumerator();
            while (values.MoveNext())
                if (values.Current.Property.Name == "TabOnceActiveElement")
                {
                    ClearValue(values.Current.Property);
                    return;
                }
        }

        /// <summary>
        /// The open page's list starts with the strip, and the strip changes with the page. Never call this from GetChildrenCore:
        /// when a program listens, WPF looks for the changed page in the menu at once, and a menu that is still answering throws.
        /// </summary>
        internal static void TellScreenReader(TabControl tabs)
        {
            if (UIElementAutomationPeer.FromElement(tabs) is not { } peer) return;
            peer.ResetChildrenCache();
            foreach (AutomationPeer page in peer.GetChildren() ?? []) page.ResetChildrenCache();
        }

        private sealed class RailTabsPeer(RailTabs owner) : TabControlAutomationPeer(owner)
        {
            protected override ItemAutomationPeer CreateItemAutomationPeer(object item) => new OpenPagePeer(item, this);
        }

        /// <summary>A page and what is on it. The strip comes first, where it stands on screen: above the page.</summary>
        private sealed class OpenPagePeer(object item, RailTabsPeer owner) : TabItemAutomationPeer(item, owner)
        {
            protected override List<AutomationPeer> GetChildrenCore()
            {
                List<AutomationPeer> children = base.GetChildrenCore() ?? new List<AutomationPeer>();
                var tabs = (RailTabs)ItemsControlAutomationPeer.Owner;
                if (!ReferenceEquals(tabs.SelectedItem, Item)
                    || tabs.Template?.FindName("PART_Strip", tabs) is not UIElement { Visibility: Visibility.Visible } strip) return children;
                var buttons = new List<AutomationPeer>();
                Collect(strip, buttons);
                children.InsertRange(0, buttons);
                return children;
            }

            private static void Collect(DependencyObject at, List<AutomationPeer> found)
            {
                for (int i = 0; i < VisualTreeHelper.GetChildrenCount(at); i++)
                {
                    DependencyObject child = VisualTreeHelper.GetChild(at, i);
                    if (child is UIElement { Visibility: not Visibility.Visible }) continue;
                    if (child is ButtonBase button) found.Add(UIElementAutomationPeer.CreatePeerForElement(button));
                    else Collect(child, found);
                }
            }
        }
    }
}
