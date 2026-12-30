using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using GI_Subtitles.Services.Characters;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    public sealed class TeamCardBorder : Border
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);
    }

    public partial class CharacterOverviewView : UserControl
    {
        private bool _surfaceKnown;
        private string _activeKey;

        public CharacterOverviewView()
        {
            InitializeComponent();
            Finder.GuideRequested += OpenHttps;
            Finder.TeamRequested += ShowTeamCard;
            Hero.SizeChanged += (s, e) => FitTitleRow();
            Loaded += (s, e) => SyncSiteLanguage(); // the interface language may have changed while the page was hidden
        }

        public CharacterOverviewView(CharacterOverviewModel model) : this()
        {
            if (model == null) return;
            var vm = new CharacterOverviewViewModel(model);
            DataContext = vm;
            SyncSiteLanguage();
            if (vm.Sections.Count > 0) SetActive(vm.Sections[0].Key);
            // The rest of the page follows in small steps, so a click or the wheel never waits for all of it.
            Dispatcher.BeginInvoke(() => { vm.ShowTeams(1); LowerSections.Visibility = Visibility.Visible; }, DispatcherPriority.Background);
            for (int i = 2; i <= vm.Teams.Count; i++)
            {
                int count = i;
                Dispatcher.BeginInvoke(() => vm.ShowTeams(count), DispatcherPriority.Background);
            }
        }

        private CharacterOverviewViewModel Vm => DataContext as CharacterOverviewViewModel;

        public double VerticalOffset => Scroller.VerticalOffset;

        /// <summary>The Ctrl+Q popup hides the hero when its character strip heads the page.</summary>
        public bool ShowHero
        {
            get => Hero.Visibility == Visibility.Visible;
            set => Hero.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        }

        // Lay out deferred sections before restoring scroll position
        // or WPF clamps it to the shorter page.
        public void ScrollTo(double offset)
        {
            if (offset > Scroller.ScrollableHeight) Complete();
            Scroller.ScrollToVerticalOffset(offset);
        }

        /// <summary>What the player is reading: the lines on the screen, the section at the top (null for the page's head) and how far into it.</summary>
        internal readonly record struct ReadingPlace(string Section, double Into, double Offset, IReadOnlyList<(string Text, double Top)> Lines);

        internal ReadingPlace Place
        {
            get
            {
                var place = new ReadingPlace(null, 0, Scroller.VerticalOffset, LinesOnce()
                    .Where(l => l.Value is { } at && at.Bottom > InlineTabs.ActualHeight && at.Top < Scroller.ViewportHeight)
                    .Select(l => (Text: l.Key, l.Value.Value.Top)).OrderBy(l => l.Top).ToList());
                foreach (var s in Vm?.Sections ?? [])
                    if (TopOf(s.Key) is { } top && top <= InlineTabs.ActualHeight + 24) place = place with { Section = s.Key, Into = -top };
                return place;
            }
        }

        // The page's texts and where they stand now; null for one that stands on it more than once and so marks no place.
        private Dictionary<string, Rect?> LinesOnce()
        {
            var lines = new Dictionary<string, Rect?>();
            void Walk(DependencyObject parent)
            {
                for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
                {
                    if (VisualTreeHelper.GetChild(parent, i) is not UIElement { Visibility: Visibility.Visible } child) continue;
                    if (child is not TextBlock text) Walk(child);
                    else if ((SkillChipText.GetText(text) ?? text.Text) is { Length: > 0 } key)
                        lines[key] = lines.ContainsKey(key) ? null : text.TransformToAncestor(Scroller).TransformBounds(new Rect(text.RenderSize));
                }
            }
            if (Scroller.Content is Visual page && Scroller.IsAncestorOf(page)) Walk(page); // not before the first layout
            return lines;
        }

        private double? TopOf(string section) =>
            FindName("Section_" + section) is FrameworkElement el && IsShown(el) && Scroller.IsAncestorOf(el)
                ? el.TransformToAncestor(Scroller).Transform(new Point(0, 0)).Y : null;

        /// <summary>
        /// Goes back to a place on the page this one replaces, and to its focused button. What was read stays at the same height
        /// although the text above it may have grown. All before the page is drawn, so the player never sees its top in between.
        /// </summary>
        internal void ReturnTo(ReadingPlace place, string focused)
        {
            UpdateLayout();
            var button = focused == null ? null : FindName(focused) as FrameworkElement;
            // The lower sections come a moment later by themselves; hidden, they take neither the focus nor a place.
            bool Lower(FrameworkElement part) => part != null && LowerSections.IsAncestorOf(part);
            if (Lower(button) || Lower(place.Section == null ? null : FindName("Section_" + place.Section) as FrameworkElement)) Complete();
            button?.Focus();
            if (place.Offset < 1) return;
            // The first line that was on the screen and is on this page too stays where it was; else the section does.
            var now = LinesOnce();
            foreach (var (text, was) in place.Lines)
                if (now.GetValueOrDefault(text) is { } at) { Go(Scroller.VerticalOffset + at.Top - was); return; }
            Go(place.Section != null && TopOf(place.Section) is { } top ? Scroller.VerticalOffset + top + place.Into : place.Offset);

            void Go(double offset)
            {
                ScrollTo(Math.Max(0, offset));
                UpdateLayout();
            }
        }

        protected override Size MeasureOverride(Size constraint)
        {
            if (!_surfaceKnown && Vm != null)
            {
                _surfaceKnown = true;
                Vm.SetSurface(TryFindResource("Char_IsDark") is bool dark && dark);
                SyncSiteLanguage();
            }
            return base.MeasureOverride(constraint);
        }

        // Site links follow the UI language, with English as the fallback.
        private void SyncSiteLanguage()
        {
            var vm = Vm;
            if (vm == null) return;
            vm.SetSiteLanguage(TryFindResource("Char_SiteLocale") as string);
            var en = RotationWords.English;
            string Word(string key, string fallback) => TryFindResource(key) is string s && s.Length > 0 ? s : fallback;
            vm.SetRotationWords(new RotationWords(Word("Char_Rotation_Hold", en.Hold), Word("Char_Rotation_Optional", en.Optional),
                Word("Char_Rotation_Either", en.Either))
            {
                Guide = Word("Char_Rotation", en.Guide),
                Suggested = Word("Char_Rotation_Suggested", en.Suggested),
                Per = Word("Char_Rotation_Per", en.Per),
                TipGuideFrom = Word("Char_Rotation_TipGuideFrom", en.TipGuideFrom),
                TipGuide = Word("Char_Rotation_TipGuide", en.TipGuide),
                TipSuggested = Word("Char_Rotation_TipSuggested", en.TipSuggested),
                TipSuggestedFrom = Word("Char_Rotation_TipSuggestedFrom", en.TipSuggestedFrom),
            });
        }

        // Wrap the actions before they overlap the art or clip the title.
        private void FitTitleRow()
        {
            double art = TryFindResource("Char_ArtWidth") is double w ? w : 300;
            double gutters = TitleRow.Margin.Left + TitleRow.Margin.Right;
            var unbounded = new Size(double.PositiveInfinity, double.PositiveInfinity);
            SitePageButton.Measure(unbounded);
            BuildCardButton.Measure(unbounded);
            TitleBlock.Measure(unbounded);
            double widest = Math.Max(Math.Max(SitePageButton.DesiredSize.Width, BuildCardButton.DesiredSize.Width), TitleBlock.DesiredSize.Width);
            TitleRow.MaxWidth = Math.Max(widest, Hero.ActualWidth - gutters - art * 0.55);
        }

        // The whole page at once, for a jump that needs everything above its target in place.
        private void Complete()
        {
            if (Vm is not { } vm || (LowerSections.Visibility == Visibility.Visible && vm.AllTeamsShown)) return;
            vm.ShowTeams(vm.Teams.Count);
            LowerSections.Visibility = Visibility.Visible;
            UpdateLayout();
        }

        public bool ScrollToSection(string key)
        {
            Complete();
            if (!(FindName("Section_" + key) is FrameworkElement target) || target.Visibility != Visibility.Visible) return false;
            try
            {
                double top = target.TransformToAncestor(Scroller).Transform(new Point(0, 0)).Y;
                double pinned = InlineTabs.ActualHeight;
                Scroller.ScrollToVerticalOffset(Math.Max(0, Scroller.VerticalOffset + top - pinned + 8));
            }
            catch (InvalidOperationException)
            {
                target.BringIntoView(); // not laid out yet
            }
            SetActive(key);
            return true;
        }

        internal void RestoreSkills(CharacterOverviewView previous)
        {
            if (previous?.Vm == null || Vm == null || previous.Vm.Game != Vm.Game || previous.Vm.Model.CharacterId != Vm.Model.CharacterId) return;
            SyncSiteLanguage(); // Resolving the host's language can recreate the guide rows.
            var before = previous.Vm.OpenableRows().ToLookup(r => r.Key, r => r.Row.IsExpanded);
            foreach (var group in Vm.OpenableRows().GroupBy(r => r.Key))
                foreach (var (current, expanded) in group.Zip(before[group.Key]))
                    current.Row.IsExpanded = expanded;
        }

        internal void ShowSkill(OverviewSkill skill, bool scroll)
        {
            if (skill == null || Vm == null) return;
            bool rank = SkillMarkers.IsRankKind(skill.Kind);
            int index = Vm.Model.Skills.Where(s => SkillMarkers.IsRankKind(s.Kind) == rank).ToList().IndexOf(skill);
            if (index < 0) return;
            var cards = rank ? RankCards : SkillCards;
            if (index >= cards.Items.Count || cards.Items[index] is not ExpandableRow row) return;
            row.IsExpanded = true;
            if (!scroll || !ScrollToSection(rank ? "Ranks" : "Skills")) return;
            UpdateLayout();
            if (cards.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement item || !Scroller.IsAncestorOf(item)) return;
            double top = item.TransformToAncestor(Scroller).Transform(new Point(0, 0)).Y;
            Scroller.ScrollToVerticalOffset(Math.Max(0, Scroller.VerticalOffset + top - InlineTabs.ActualHeight - 8));
        }

        private void SectionTab_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is string key) ScrollToSection(key);
        }

        private Border _activeTeam;

        internal void ShowTeamCard(int index)
        {
            Complete();
            if (TeamCards.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement card) return;
            _activeTeam?.ClearValue(Border.BorderBrushProperty);
            _activeTeam = Descendants<Border>(card).FirstOrDefault();
            _activeTeam?.SetResourceReference(Border.BorderBrushProperty, "Char_Accent");
            if (_activeTeam?.Focusable == true) _activeTeam.Focus();
            double top = card.TransformToAncestor(Scroller).Transform(new Point(0, 0)).Y;
            Scroller.ScrollToVerticalOffset(Math.Max(0, Scroller.VerticalOffset + top - InlineTabs.ActualHeight - 8));
            SetActive("Teams");
        }

        private void TabsBack_Click(object sender, RoutedEventArgs e) =>
            HorizontalOverflow.Page((sender as FrameworkElement)?.Tag as ScrollViewer, -1);

        private void TabsForward_Click(object sender, RoutedEventArgs e) =>
            HorizontalOverflow.Page((sender as FrameworkElement)?.Tag as ScrollViewer, +1);

        private void Tabs_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            var vm = Vm;
            if (e.Key == Key.Enter && e.OriginalSource is RadioButton { Tag: "Teams" } &&
                vm?.HasTeamCards == true && ScrollToSection("Teams"))
            {
                // The next Tab in document order could otherwise be in the first section.
                var action = Finder.Expand.IsVisible ? (ButtonBase)Finder.Expand : Finder.Guide;
                if (!action.IsVisible) return;
                action.Focus();
                e.Handled = true;
                return;
            }
            if ((e.Key != Key.Left && e.Key != Key.Right) || vm == null || vm.Sections.Count == 0) return;
            int current = Math.Max(0, IndexOfActive(vm));
            int next = Math.Max(0, Math.Min(vm.Sections.Count - 1, current + (e.Key == Key.Right ? 1 : -1)));
            string key = vm.Sections[next].Key;
            ScrollToSection(key);
            if (TabFor(sender as ScrollViewer, key) is RadioButton tab) tab.Focus();
            e.Handled = true;
        }

        private static int IndexOfActive(CharacterOverviewViewModel vm)
        {
            for (int i = 0; i < vm.Sections.Count; i++) if (vm.Sections[i].IsActive) return i;
            return -1;
        }

        private static RadioButton TabFor(ScrollViewer row, string key)
        {
            if (row == null) return null;
            foreach (var tab in Descendants<RadioButton>(row))
                if (tab.Tag as string == key) return tab;
            return null;
        }

        private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
        {
            int n = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < n; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is T match) yield return match;
                foreach (var deeper in Descendants<T>(child)) yield return deeper;
            }
        }

        internal void KeepActiveTabInView()
        {
            var vm = Vm;
            int active = vm == null ? -1 : IndexOfActive(vm);
            if (active < 0) return;
            string key = vm.Sections[active].Key;
            foreach (var host in new FrameworkElement[] { InlineTabs, PinnedTabs })
            {
                if (host.Visibility != Visibility.Visible) continue;
                var row = Descendants<ScrollViewer>(host).FirstOrDefault(s => s.Name == "TabsRow");
                HorizontalOverflow.ScrollIntoView(row, TabFor(row, key));
            }
        }

        private void SetActive(string key)
        {
            var vm = Vm;
            if (vm == null || key == null || key == _activeKey) return;
            _activeKey = key;
            vm.SetActiveSection(key);
            // After the tab's IsChecked re-renders, so its position is final.
            Dispatcher.BeginInvoke(new Action(KeepActiveTabInView), DispatcherPriority.Loaded);
        }

        private void Scroller_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (e.VerticalChange == 0 && e.ExtentHeightChange == 0) return;
            try
            {
                double inlineTop = InlineTabs.TransformToAncestor(Scroller).Transform(new Point(0, 0)).Y;
                var pinned = inlineTop < 0 && InlineTabs.Visibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
                if (PinnedTabs.Visibility != pinned)
                {
                    PinnedTabs.Visibility = pinned;
                    if (pinned == Visibility.Visible) Dispatcher.BeginInvoke(new Action(KeepActiveTabInView), DispatcherPriority.Loaded);
                }

                var vm = Vm;
                if (vm == null) return;
                double line = InlineTabs.ActualHeight + 24;
                string active = vm.Sections.Count > 0 ? vm.Sections[0].Key : null;
                foreach (var s in vm.Sections)
                {
                    if (!(FindName("Section_" + s.Key) is FrameworkElement el) || !IsShown(el)) continue;
                    if (el.TransformToAncestor(Scroller).Transform(new Point(0, 0)).Y <= line) active = s.Key;
                }
                // At the very bottom the last section is the one being read,
                // however short it is.
                if (Scroller.ScrollableHeight > 0 && Scroller.VerticalOffset >= Scroller.ScrollableHeight - 1 && vm.Sections.Count > 0)
                    active = vm.Sections[vm.Sections.Count - 1].Key;
                if (active != null) SetActive(active);
            }
            catch (InvalidOperationException)
            {
            }
        }

        // Check visibility through the scroller
        // because IsVisible excludes pages laid out off screen.
        private bool IsShown(FrameworkElement el)
        {
            for (DependencyObject d = el; d != null && !ReferenceEquals(d, Scroller); d = VisualTreeHelper.GetParent(d))
                if (d is UIElement u && u.Visibility != Visibility.Visible) return false;
            return true;
        }

        // Links come from game data verified at build time, and only https ever reaches the UI.
        private void Link_Click(object sender, RoutedEventArgs e) => OpenHttps((sender as ButtonBase)?.Tag as string);

        private void Hyperlink_Click(object sender, RoutedEventArgs e) => OpenHttps((sender as FrameworkContentElement)?.Tag as string);

        internal static void OpenHttps(string url)
        {
            if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                return;
            try
            {
                Shell.SiteUrl.Open(uri.AbsoluteUri);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Could not open {uri.Host}: {ex.GetType().Name}");
            }
        }

        private Action<string> _openCharacter;

        // Only hosts that can switch characters should enable team links.
        public void EnableCharacterLinks(Action<string> open)
        {
            _openCharacter = open;
            if (Vm != null) Vm.CanOpenCharacters = open != null;
        }

        private Func<Action<string>, Task> _openBuildCard;

        public void EnableBuildCard(Func<Action<string>, Task> open)
        {
            _openBuildCard = open;
            BuildCardButton.Visibility = open != null ? Visibility.Visible : Visibility.Collapsed;
            if (open == null) ShowBuildCardNote(null);
        }

        public void ShowBuildCardNote(string text)
        {
            BuildCardNote.Text = text ?? string.Empty;
            BuildCardNote.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        private async void BuildCard_Click(object sender, RoutedEventArgs e)
        {
            var open = _openBuildCard;
            if (open == null) return;
            BuildCardButton.IsEnabled = false;
            try
            {
                await open(ShowBuildCardNote);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Build card from the Characters header: {ex.Message}");
            }
            finally
            {
                BuildCardButton.IsEnabled = true;
            }
        }

        private void BudgetTeam_Click(object sender, RoutedEventArgs e)
        {
            if (Vm?.Budget is not { HasTeam: true } budget) return;
            ShowTeamCard(budget.TeamIndex);
        }

        private void TeamHost_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as ButtonBase)?.Tag is string id && id.Length > 0) _openCharacter?.Invoke(id);
        }

        private void MoreTeamHosts_Click(object sender, RoutedEventArgs e)
        {
            Vm?.ShowAllTeamHosts();
            // Keyboard users carry on at the first host the button revealed.
            if (!IsKeyboardFocusWithin) return;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                var buttons = Descendants<ButtonBase>(TeamHostsList).Where(b => b.IsVisible).ToList();
                if (buttons.Count > CharacterOverviewViewModel.TeamHostCap) buttons[CharacterOverviewViewModel.TeamHostCap].Focus();
            }), DispatcherPriority.Loaded);
        }
    }
}
