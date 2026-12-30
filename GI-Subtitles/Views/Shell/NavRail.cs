using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace GI_Subtitles.Views.Shell
{
    // Preserve tab indices and tags so programmatic navigation still works in compact mode.
    public static class NavRail
    {
        public static readonly DependencyProperty IconProperty = DependencyProperty.RegisterAttached(
            "Icon", typeof(Geometry), typeof(NavRail), new PropertyMetadata(null));
        public static Geometry GetIcon(DependencyObject d) => (Geometry)d.GetValue(IconProperty);
        public static void SetIcon(DependencyObject d, Geometry value) => d.SetValue(IconProperty, value);

        public static readonly DependencyProperty BadgeProperty = DependencyProperty.RegisterAttached(
            "Badge", typeof(string), typeof(NavRail), new PropertyMetadata(null));
        public static string GetBadge(DependencyObject d) => (string)d.GetValue(BadgeProperty);
        public static void SetBadge(DependencyObject d, string value) => d.SetValue(BadgeProperty, value);

        // Child pages share their parent's selected rail item.
        // The strip provides sibling navigation and a way back.
        public static readonly DependencyProperty UnderProperty = DependencyProperty.RegisterAttached(
            "Under", typeof(string), typeof(NavRail), new PropertyMetadata(null, (d, e) =>
            {
                if (d is TabItem page) page.Visibility = e.NewValue is string ? Visibility.Collapsed : Visibility.Visible;
            }));
        public static string GetUnder(DependencyObject d) => (string)d.GetValue(UnderProperty);
        public static void SetUnder(DependencyObject d, string value) => d.SetValue(UnderProperty, value);

        public static readonly DependencyProperty StripNameProperty = DependencyProperty.RegisterAttached(
            "StripName", typeof(string), typeof(NavRail), new PropertyMetadata(null));
        public static string GetStripName(DependencyObject d) => (string)d.GetValue(StripNameProperty);
        public static void SetStripName(DependencyObject d, string value) => d.SetValue(StripNameProperty, value);

        public static readonly DependencyProperty StripHintProperty = DependencyProperty.RegisterAttached(
            "StripHint", typeof(string), typeof(NavRail), new PropertyMetadata(null));
        public static string GetStripHint(DependencyObject d) => (string)d.GetValue(StripHintProperty);
        public static void SetStripHint(DependencyObject d, string value) => d.SetValue(StripHintProperty, value);

        public static readonly DependencyProperty StripIconProperty = DependencyProperty.RegisterAttached(
            "StripIcon", typeof(Geometry), typeof(NavRail), new PropertyMetadata(null));
        public static Geometry GetStripIcon(DependencyObject d) => (Geometry)d.GetValue(StripIconProperty);
        public static void SetStripIcon(DependencyObject d, Geometry value) => d.SetValue(StripIconProperty, value);

        public static readonly DependencyProperty IsCurrentProperty = DependencyProperty.RegisterAttached(
            "IsCurrent", typeof(bool), typeof(NavRail), new PropertyMetadata(false));
        public static bool GetIsCurrent(DependencyObject d) => (bool)d.GetValue(IsCurrentProperty);
        public static void SetIsCurrent(DependencyObject d, bool value) => d.SetValue(IsCurrentProperty, value);

        public static readonly DependencyProperty StripProperty = DependencyProperty.RegisterAttached(
            "Strip", typeof(RailStrip), typeof(NavRail), new PropertyMetadata(null));
        public static RailStrip GetStrip(DependencyObject d) => (RailStrip)d.GetValue(StripProperty);
        public static void SetStrip(DependencyObject d, RailStrip value) => d.SetValue(StripProperty, value);

        public static readonly DependencyProperty IsCompactProperty = DependencyProperty.RegisterAttached(
            "IsCompact", typeof(bool), typeof(NavRail),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));
        public static bool GetIsCompact(DependencyObject d) => (bool)d.GetValue(IsCompactProperty);
        public static void SetIsCompact(DependencyObject d, bool value) => d.SetValue(IsCompactProperty, value);

        // Inherit the palette resource reference so theme changes update the game's indicator.
        public static readonly DependencyProperty AccentProperty = DependencyProperty.RegisterAttached(
            "Accent", typeof(Brush), typeof(NavRail),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits, OnAccentChanged));
        public static Brush GetAccent(DependencyObject d) => (Brush)d.GetValue(AccentProperty);
        public static void SetAccent(DependencyObject d, Brush value) => d.SetValue(AccentProperty, value);

        public static readonly DependencyProperty HasAccentProperty = DependencyProperty.RegisterAttached(
            "HasAccent", typeof(bool), typeof(NavRail), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));
        public static bool GetHasAccent(DependencyObject d) => (bool)d.GetValue(HasAccentProperty);

        private static void OnAccentChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is TabControl) d.SetValue(HasAccentProperty, e.NewValue != null);
        }

        public static string AccentKeyFor(string game) => GI_Subtitles.Themes.GameLook.RailIndicatorKey(game);

        public static void UseGameAccent(TabControl rail, string game) => rail?.SetResourceReference(AccentProperty, AccentKeyFor(game));

        public static readonly DependencyProperty CompactBelowProperty = DependencyProperty.RegisterAttached(
            "CompactBelow", typeof(double), typeof(NavRail), new PropertyMetadata(double.NaN, OnCompactBelowChanged));
        public static double GetCompactBelow(DependencyObject d) => (double)d.GetValue(CompactBelowProperty);
        public static void SetCompactBelow(DependencyObject d, double value) => d.SetValue(CompactBelowProperty, value);

        public static bool ShouldBeCompact(double windowWidth, double threshold) =>
            !double.IsNaN(threshold) && windowWidth > 0 && windowWidth < threshold;

        private static void OnCompactBelowChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not TabControl tabs) return;
            tabs.PreviewKeyDown -= OnRailKeyDown;
            tabs.PreviewKeyDown += OnRailKeyDown;
            tabs.Loaded -= OnRailLoaded;
            tabs.Loaded += OnRailLoaded;
            tabs.SelectionChanged -= OnPageChanged;
            tabs.SelectionChanged += OnPageChanged;
            tabs.RemoveHandler(ToggleButton.CheckedEvent, (RoutedEventHandler)OnStripChosen);
            tabs.AddHandler(ToggleButton.CheckedEvent, (RoutedEventHandler)OnStripChosen);
            tabs.RemoveHandler(ButtonBase.ClickEvent, (RoutedEventHandler)OnStripBack);
            tabs.AddHandler(ButtonBase.ClickEvent, (RoutedEventHandler)OnStripBack);
            Update(tabs);
        }

        // Ignore selection events bubbling from lists and combo boxes inside the active page.
        private static void OnPageChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!ReferenceEquals(e.OriginalSource, sender) || sender is not TabControl tabs) return;
            bool keyboard = tabs.IsKeyboardFocusWithin;
            ShowWhere(tabs);
            if (tabs.IsLoaded) PageEntered(tabs);
            // The launching tile disappears and child pages have no visible tab.
            // Give keyboard focus to the navigation strip.
            if (keyboard && tabs.SelectedItem is TabItem page && GetUnder(page) != null)
                tabs.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => FocusStrip(tabs)));
        }

        internal static void ShowWhere(TabControl tabs)
        {
            var pages = tabs.Items.OfType<TabItem>().ToList();
            var open = tabs.SelectedItem as TabItem;
            string parentId = open == null ? null : GetUnder(open) ?? open.Tag as string;
            foreach (TabItem page in pages) SetIsCurrent(page, page == open || (parentId != null && Equals(page.Tag, parentId)));

            TabItem parent = pages.FirstOrDefault(p => parentId != null && Equals(p.Tag, parentId));
            RailStrip strip = null;
            if (parent != null && GetStripName(parent) != null)
                strip = new RailStrip(pages.Where(p => p == parent || Equals(GetUnder(p), parentId)).Select(p => new RailPage(p)).ToList(), null);
            else if (parent != null && parent != open)
                strip = new RailStrip([], new RailPage(parent));
            // The same choices keep their buttons, and with them the keyboard's place.
            if (GetStrip(tabs)?.SameAs(strip) != true) SetStrip(tabs, strip);
            // A screen reader keeps the old list of buttons until it is told, once the new ones are drawn.
            if (UIElementAutomationPeer.FromElement(tabs) != null)
                tabs.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() => RailTabs.TellScreenReader(tabs)));
        }

        private static void OnStripChosen(object sender, RoutedEventArgs e)
        {
            if (e.OriginalSource is not RadioButton { DataContext: RailPage choice } button || choice.Page.IsSelected) return;
            bool focused = button.IsKeyboardFocusWithin;
            choice.Page.IsSelected = true;
            if (focused) button.Focus(); // the TabControl moved it into the page
        }

        private static void FocusStrip(TabControl tabs)
        {
            if (tabs.Template?.FindName("PART_Strip", tabs) is not Grid strip) return;
            RailTabs.TellScreenReader(tabs); // it looks for the focused button on the page right away
            if (GetStrip(tabs) is { Back: not null }) (tabs.Template.FindName("PART_Back", tabs) as Button)?.Focus();
            else if (!strip.IsKeyboardFocusWithin) strip.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        }

        private static void OnStripBack(object sender, RoutedEventArgs e)
        {
            if (e.OriginalSource is not Button { Name: "PART_Back", DataContext: RailPage parent }) return;
            parent.Page.IsSelected = true;
            parent.Page.Focus();
            e.Handled = true;
        }

        internal static void PageEntered(TabControl tabs)
        {
            if (tabs.Template?.FindName("PART_SelectedContentHost", tabs) is UIElement page) Motion.Enter(page, rise: 8);
        }

        private static void OnRailLoaded(object sender, RoutedEventArgs e)
        {
            var tabs = (TabControl)sender;
            // Loaded comes again after a theme change, so each is listened to once.
            var window = Window.GetWindow(tabs);
            if (window != null && !ReferenceEquals(tabs.GetValue(SizedByProperty), window))
            {
                tabs.SetValue(SizedByProperty, window);
                window.SizeChanged += (_, _) => Update(tabs);
            }
            tabs.SizeChanged -= OnRailSized;
            tabs.SizeChanged += OnRailSized; // larger Windows text shrinks the room without resizing the window
            ShowWhere(tabs);
            Update(tabs);
        }

        private static readonly DependencyProperty SizedByProperty = DependencyProperty.RegisterAttached(
            "SizedBy", typeof(Window), typeof(NavRail), new PropertyMetadata(null));

        private static void OnRailSized(object sender, SizeChangedEventArgs e) => Update((TabControl)sender);

        private static void Update(TabControl tabs)
        {
            // In the content's own units: at double text size
            // a 1280 px window has room for 640.
            Window window = Window.GetWindow(tabs);
            double width = window == null ? tabs.ActualWidth : window.ActualWidth / ShellWindow.TextScaleOf(window);
            SetIsCompact(tabs, ShouldBeCompact(width, GetCompactBelow(tabs)));
        }

        private static void OnRailKeyDown(object sender, KeyEventArgs e)
        {
            var tabs = (TabControl)sender;
            if (!(e.OriginalSource is TabItem current) || !tabs.Items.Contains(current)) return;
            var items = tabs.Items.OfType<TabItem>().Where(t => t.IsEnabled && t.Visibility == Visibility.Visible).ToList();
            int i = items.IndexOf(current);
            if (i < 0 || items.Count == 0) return;
            TabItem target = e.Key switch
            {
                Key.Down => items[(i + 1) % items.Count],
                Key.Up => items[(i - 1 + items.Count) % items.Count],
                Key.Home => items[0],
                Key.End => items[^1],
                _ => null,
            };
            if (target != null)
            {
                target.IsSelected = true;
                target.Focus();
                e.Handled = true;
                return;
            }
            if (e.Key is Key.Enter or Key.Right)
            {
                current.IsSelected = true;
                tabs.Dispatcher.BeginInvoke(new Action(() =>
                {
                    var presenter = FindDescendant<ContentPresenter>(tabs, p => p.Name == "PART_SelectedContentHost");
                    (presenter as UIElement)?.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
                }), System.Windows.Threading.DispatcherPriority.Input);
                e.Handled = true;
            }
        }

        private static T FindDescendant<T>(DependencyObject root, Func<T, bool> match) where T : DependencyObject
        {
            int n = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < n; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is T t && match(t)) return t;
                var deeper = FindDescendant(child, match);
                if (deeper != null) return deeper;
            }
            return null;
        }
    }

    public sealed record RailPage(TabItem Page);

    public sealed record RailStrip(IReadOnlyList<RailPage> Pages, RailPage Back)
    {
        internal bool SameAs(RailStrip other) => other != null && Back == other.Back && Pages.SequenceEqual(other.Pages);
    }

    // Strip access-key markers for tooltips and screen reader names.
    public sealed class AccessKeyTextConverter : IValueConverter
    {
        public static string Strip(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            int i = s.IndexOf('_');
            while (i >= 0 && i + 1 < s.Length && s[i + 1] == '_') i = s.IndexOf('_', i + 2);
            return i < 0 ? s.Replace("__", "_") : (s.Remove(i, 1)).Replace("__", "_");
        }

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => Strip(value as string);
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
    }
}
