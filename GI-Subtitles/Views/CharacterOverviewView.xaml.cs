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

    /// <summary>
    /// Read-only character page; shared by the Ctrl+Q popup and the Characters tab. It scrolls itself so the
    /// section tabs can stay pinned once the hero has scrolled away.
    /// </summary>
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
            // The hero, the summary and the build paint first; the long lists follow a frame later.
            Dispatcher.BeginInvoke(new Action(RevealLowerSections), DispatcherPriority.Background);
        }

        private CharacterOverviewViewModel Vm => DataContext as CharacterOverviewViewModel;

        public double VerticalOffset => Scroller.VerticalOffset;

        /// <summary>The Ctrl+Q popup hides the hero when its character strip heads the page.</summary>
        public bool ShowHero
        {
            get => Hero.Visibility == Visibility.Visible;
            set => Hero.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>
        /// Restores a reading position (a host redraws the page once images arrive). The lower sections are laid
        /// out first when the offset needs them, or the offset would clamp to the top part's height.
        /// </summary>
        public void ScrollTo(double offset)
        {
            if (offset > Scroller.ScrollableHeight && LowerSections.Visibility != Visibility.Visible)
            {
                RevealLowerSections();
                UpdateLayout();
            }
            Scroller.ScrollToVerticalOffset(offset);
        }

        // The host palette says whether the surface is dark; element text is tuned to it before the first paint.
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

        // The page link follows the strings in use: Polish opens the Polish page, every other language the English one. The
        // rotation strips' words (flags, headings, the source link and tooltips) follow them too.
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

        // The title row (name, chips, the actions) stays clear of the art's opaque part; when the actions do not fit
        // beside the title, they wrap under it, and the build card under the kaption.one button. Never narrower than a
        // button or the title: wrap, never clip.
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

        private void RevealLowerSections()
        {
            if (LowerSections.Visibility != Visibility.Visible) LowerSections.Visibility = Visibility.Visible;
        }

        /// <summary>Scrolls so the section's heading sits under the pinned tabs.</summary>
        public bool ScrollToSection(string key)
        {
            if (LowerSections.Visibility != Visibility.Visible)
            {
                RevealLowerSections();
                UpdateLayout();
            }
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
            if (previous?.Vm == null || Vm == null || previous.Vm.Model != Vm.Model) return;
            for (int i = 0; i < Vm.Skills.Count; i++) Vm.Skills[i].IsExpanded = previous.Vm.Skills[i].IsExpanded;
            for (int i = 0; i < Vm.Progression.Count; i++) Vm.Progression[i].IsExpanded = previous.Vm.Progression[i].IsExpanded;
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

        // Left / Right on a tab moves to the previous / next section, like the arrows of a tab strip.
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

        /// <summary>Both tab rows (inline and pinned) scroll sideways to show the active tab whole.</summary>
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

        // Pins the tabs once the inline row leaves the top and marks the section being read.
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
                // At the very bottom the last section is the one being read, however short it is.
                if (Scroller.ScrollableHeight > 0 && Scroller.VerticalOffset >= Scroller.ScrollableHeight - 1 && vm.Sections.Count > 0)
                    active = vm.Sections[vm.Sections.Count - 1].Key;
                if (active != null) SetActive(active);
            }
            catch (InvalidOperationException)
            {
                // a section was not in the tree yet; the next scroll event catches up
            }
        }

        // Shown within the page (itself and every parent up to the scroller); unlike IsVisible, this holds for a
        // page laid out off screen too.
        private bool IsShown(FrameworkElement el)
        {
            for (DependencyObject d = el; d != null && !ReferenceEquals(d, Scroller); d = VisualTreeHelper.GetParent(d))
                if (d is UIElement u && u.Visibility != Visibility.Visible) return false;
            return true;
        }

        // Links come from game data verified at build time, and only https ever reaches the UI.
        private void Link_Click(object sender, RoutedEventArgs e) => OpenHttps((sender as ButtonBase)?.Tag as string);

        // A rotation's source link after its heading: the same rule, https only.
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

        /// <summary>
        /// Lets "Gra też w drużynach" open the host's page: <paramref name="open"/> gets the character id. Only a host
        /// that can switch pages calls this (the Characters tab); elsewhere the rows are plain cards.
        /// </summary>
        public void EnableCharacterLinks(Action<string> open)
        {
            _openCharacter = open;
            if (Vm != null) Vm.CanOpenCharacters = open != null;
        }

        private Func<Action<string>, Task> _openBuildCard;

        /// <summary>
        /// Shows "Karta buildu" next to the kaption.one button: <paramref name="open"/> opens the build card maker and gets
        /// the line to show under the buttons (null hides it). Only the Characters tab calls this; elsewhere (the Ctrl+Q
        /// popup) the button stays hidden. Null hides it again.
        /// </summary>
        public void EnableBuildCard(Func<Action<string>, Task> open)
        {
            _openBuildCard = open;
            BuildCardButton.Visibility = open != null ? Visibility.Visible : Visibility.Collapsed;
            if (open == null) ShowBuildCardNote(null);
        }

        /// <summary>The quiet line under the header's buttons: reading the UID, it could not be read, or none (null).</summary>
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
