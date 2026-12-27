using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Services.Experiments;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.QuickTranslate;
using GI_Subtitles.Services.Translation;
using GI_Subtitles.Services.Usage;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    /// <summary>
    /// Where the Characters page gets the translation pack and the active game, and what opens the build card from its
    /// header (the Settings window).
    /// </summary>
    public interface ICharacterPageHost
    {
        OptimizedMatcher CharacterPack { get; }
        bool IsCharacterPackReady { get; }
        string CharacterGame { get; }
        string QuickTranslateShortcut => null;

        /// <summary>
        /// "Karta buildu": opens the build card maker on kaption.one with the player's UID when one can be had.
        /// <paramref name="showNote"/> gets the line to show under the header's buttons, or null to hide it.
        /// </summary>
        Task OpenBuildCardAsync(Action<string> showNote);
    }

    /// <summary>List row. Public so WPF binding can read it; IconPath updates in place once downloaded.</summary>
    public sealed class CharacterListItem : INotifyPropertyChanged
    {
        private string _iconPath;

        public string Id { get; set; } = "";
        /// <summary>Sort key: the English name, plus the Polish protagonist title when there is one.</summary>
        public string Display { get; set; } = "";
        public string Name { get; set; } = "";
        /// <summary>Polish protagonist title ("Podróżnik"), else empty. See <see cref="CharacterNames"/>.</summary>
        public string Gloss { get; set; } = "";
        public string Initial { get; set; } = "";
        public string Rarity { get; set; } = "";
        public string RarityTier { get; set; } = "";
        public Brush ElementFill { get; set; }
        public Brush ElementInk { get; set; }
        public Brush ElementSoft { get; set; }
        public Brush ElementWash { get; set; }
        internal string ElementKey { get; set; } = "";
        internal string IconUrl { get; set; }
        internal string SearchKey { get; set; } = "";

        public string IconPath
        {
            get => _iconPath;
            set
            {
                if (_iconPath == value) return;
                _iconPath = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IconPath)));
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;

        // Screen readers and UI Automation name a list row by its item's text.
        public override string ToString() => Name;
    }

    /// <summary>Element filter swatch. No selection means every element.</summary>
    public sealed class CharacterElementFilterItem
    {
        public string Key { get; set; } = "";
        public string Label { get; set; } = "";
        public Brush Fill { get; set; }

        public override string ToString() => Label;
    }

    public partial class CharactersPage : UserControl
    {
        internal enum PageState { Loading, Ready, Empty, Error }

        private static readonly double[] SkeletonWidths = { 118, 84, 132, 96, 74, 124, 104, 90, 128, 82 };
        // A load that finishes this fast never shows the skeleton, so quick tab switches do not flicker.
        private static readonly TimeSpan SkeletonDelay = TimeSpan.FromMilliseconds(150);
        private static readonly TimeSpan SelectionSettle = TimeSpan.FromMilliseconds(90);

        private CharacterCatalog _catalog = CharacterCatalog.Empty;
        private List<CharacterListItem> _items = new List<CharacterListItem>();
        private MatcherTranslationLookup _lookup;
        private string _loadedFor;
        private int _loadVersion;
        private int _selectionVersion;
        private CharacterListItem _focusWhenReady;
        private string _shownId;
        private EndgameTeam _requestedTeam;
        private bool _hooked;
        // Resolved on the UI thread: lookups run on worker threads and must not touch the visual tree.
        private ICharacterPageHost _host;
        private object _translatedWith;
        private DispatcherTimer _packWatch;
        private DispatcherTimer _skeletonTimer;
        private Func<string, Task<CharacterCatalog>> _catalogSource = CharacterCatalogService.GetAsync;

        public CharactersPage()
        {
            InitializeComponent();
            ListSkeleton.ItemsSource = SkeletonWidths;
            SyncPaletteWithApp(); // the app's palette, before the first paint
            // Subscribed for the page's life, not per Loaded: a tab page unloads whenever another tab is shown,
            // and a data update while it is hidden must still mark it stale.
            CharacterCatalogService.CatalogChanged += OnCatalogChanged;
            Loaded += (s, e) =>
            {
                _host = _host ?? Window.GetWindow(this) as ICharacterPageHost;
                if (_hooked || !(Window.GetWindow(this) is Window window)) return;
                _hooked = true;
                // With the window's own cleanup: a page that never joins a window never listens. A switch flipped
                // before this still counts: every ShowState reads it.
                ExperimentSwitches.Changed += OnExperimentChanged;
                window.Closed += (ws, we) =>
                {
                    CharacterCatalogService.CatalogChanged -= OnCatalogChanged;
                    ExperimentSwitches.Changed -= OnExperimentChanged;
                    _packWatch?.Stop();
                    _skeletonTimer?.Stop();
                };
            };
        }

        /// <summary>
        /// The screen scan's switch (Help › Experiments): off, the page has no Read game screen button and the endgame
        /// panel's picker is a hand picker only.
        /// </summary>
        internal Func<bool> ScanAllowed { get; set; } = () => ExperimentSwitches.ScreenScanOn;

        // Raised on the thread that flipped the switch. Switched off, an open scan closes; the endgame panel's picker
        // stays and only loses its reading controls.
        private void OnExperimentChanged(string id)
        {
            if (id != ExperimentSwitches.ScreenScan || Dispatcher.HasShutdownStarted) return;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (ScanHost.Content is GuideScanView scan)
                {
                    if (!ScanAllowed() && EndgameHost.Content is not EndgameView)
                    {
                        CloseScan();
                        return;
                    }
                    scan.ApplyReading();
                }
                ShowState(State);
            }));
        }

        /// <summary>Overrides the host lookups (tests, or a host that is not the Settings window).</summary>
        internal Func<OptimizedMatcher> PackSource { get; set; }
        internal Func<bool> PackReady { get; set; }
        internal Func<string> GameSource { get; set; }
        internal ITranslationLookup LookupOverride { get; set; }
        /// <summary>False keeps the page on images already on disk (render tests: no network, no stray work).</summary>
        internal bool FetchImages { get; set; } = true;
        /// <summary>Overrides the host's build card (tests, or a host that is not the Settings window).</summary>
        internal Func<Action<string>, Task> BuildCardSource { get; set; }
        internal PageState State { get; private set; } = PageState.Loading;

        private ICharacterPageHost Host => _host;
        private OptimizedMatcher Pack => PackSource != null ? PackSource() : Host?.CharacterPack;
        private bool IsPackReady => PackReady != null ? PackReady() : Host?.IsCharacterPackReady == true;
        private string CurrentGame() => GameSource?.Invoke() ?? Host?.CharacterGame ?? Config.Get("Game", "Genshin") ?? "Genshin";

        private ITranslationLookup Lookup() => LookupOverride ?? _lookup ?? (_lookup = new MatcherTranslationLookup(() => Pack));

        // ── loading ──────────────────────────────────────────────────────

        private void Page_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (!IsVisible) { CloseScan(); CloseEndgame(); _requestedTeam = null; }
            if (!(e.NewValue is bool visible) || !visible) return;
            _host = _host ?? Window.GetWindow(this) as ICharacterPageHost;
            ShowShortcut(Host?.QuickTranslateShortcut);
            string game = CurrentGame();
            FarmBlock.Refresh(game);
            if (!string.Equals(_loadedFor, game, StringComparison.OrdinalIgnoreCase) ||
                State == PageState.Error || // whatever held the file may have let go
                NeedsRetranslation(_translatedWith, Pack, IsPackReady))
                _ = LoadAsync(game);
        }

        internal void ShowShortcut(string keys)
        {
            _shortcut = keys;
            ShortcutHint.Text = string.Format(CultureInfo.CurrentUICulture,
                L("Char_Page_Hint", "Press {0} in the game and select the character or skill name."), keys);
            PlaceIntro();
        }

        private string _shortcut;
        private bool _intro;
        internal bool IntroUp => Intro.Visibility == Visibility.Visible;
        /// <summary>The first-visit card has come or gone.</summary>
        internal event Action IntroPlaced;

        /// <summary>The first-visit card with the player's shortcut, once the list is there; null takes it away.</summary>
        internal void ShowIntro(string keys)
        {
            _intro = !string.IsNullOrWhiteSpace(keys);
            if (_intro) ShowShortcut(keys);
            else PlaceIntro();
        }

        // The card says what the line under the list says, so only one of them shows.
        private void PlaceIntro()
        {
            bool shortcut = !string.IsNullOrWhiteSpace(_shortcut), was = IntroUp;
            _intro &= shortcut;
            bool up = _intro && State == PageState.Ready && Browser.Visibility == Visibility.Visible;
            if (up)
            {
                Intro.ShowKeys(_shortcut);
                Intro.Text = string.Format(CultureInfo.CurrentUICulture, QuickTranslateSettings.Load().AutoGuide
                    ? L("Char_Intro_Text", "In the game, press {0} and select just the character's name. Kaption opens their guide right there.")
                    : L("Char_Intro_TextCard", "In the game, press {0} and select just the character's name. You can open their guide from the translation card."), _shortcut);
            }
            Intro.Visibility = up ? Visibility.Visible : Visibility.Collapsed;
            ShortcutHint.Visibility = shortcut && !up ? Visibility.Visible : Visibility.Collapsed;
            if (up != was) IntroPlaced?.Invoke();
        }

        /// <summary>True when text was built without the now-ready pack (or with an older one).</summary>
        internal static bool NeedsRetranslation(object translatedWith, object current, bool currentReady) =>
            currentReady && !ReferenceEquals(translatedWith, current);

        // Raised from the gamedata sync's background thread.
        private void OnCatalogChanged(string game)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!string.Equals(game, CurrentGame(), StringComparison.OrdinalIgnoreCase)) return;
                _loadedFor = null;
                if (IsVisible) _ = LoadAsync(game);
            }));
        }

        // While the page shows English because the pack is still loading, check again once a second.
        private void WatchForPack()
        {
            if (_packWatch != null || IsPackReady) return;
            _packWatch = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _packWatch.Tick += (s, e) =>
            {
                if (!IsVisible || !NeedsRetranslation(_translatedWith, Pack, IsPackReady)) return;
                _packWatch.Stop();
                _packWatch = null;
                _ = LoadAsync(CurrentGame());
            };
            _packWatch.Start();
        }

        /// <param name="catalogSource">Test seam; the app reads the installed file through CharacterCatalogService.</param>
        internal async Task LoadAsync(string game, Func<string, Task<CharacterCatalog>> catalogSource = null)
        {
            // Same-game background refreshes must not discard the open picker's snapshot.
            if (!string.Equals(game, _catalog?.Game, StringComparison.OrdinalIgnoreCase)) CloseScan();
            // The panel stays only for a reload of the same game, and only while its manifest offers it.
            if (!ReferenceEquals(GameRegistry.Current.Find(game), GameRegistry.EndgameTeamsGame(_catalog?.Game))) DismissEndgame();
            EndgameButton.Visibility = Visibility.Collapsed;
            _requestedTeam = null;
            if (catalogSource != null) _catalogSource = catalogSource;
            int version = ++_loadVersion;
            _loadedFor = game;
            object translatedWith = IsPackReady ? Pack : null;
            string selectedId = (CharacterList.SelectedItem as CharacterListItem)?.Id ?? _shownId;
            string elementKey = (ElementFilter.SelectedItem as CharacterElementFilterItem)?.Key;
            if (_items.Count == 0) ShowStateSoon(PageState.Loading, version);
            try
            {
                var lookup = Lookup();
                var icons = CharacterImageCache.ForGame(game);
                var source = _catalogSource;
                var loaded = await Task.Run(async () =>
                {
                    var catalog = await source(game).ConfigureAwait(false);
                    var items = catalog.Characters
                        .Select(c => MakeItem(c, catalog, lookup, icons))
                        .OrderBy(i => i.Display, StringComparer.CurrentCultureIgnoreCase)
                        .ToList();
                    return (catalog, items, filters: MakeFilters(catalog, lookup));
                });
                if (version != _loadVersion) return; // a newer load superseded this one

                _catalog = loaded.catalog;
                _items = loaded.items;
                _translatedWith = translatedWith;
                if (translatedWith == null) WatchForPack();
                if (loaded.catalog.IsEmpty)
                {
                    bool broken = CharacterCatalogService.StateOf(game) == CatalogLoadState.Unreadable;
                    ShowState(broken ? PageState.Error : PageState.Empty);
                    return;
                }

                OverviewHost.Content = null;
                _shownId = null;
                ElementFilter.ItemsSource = loaded.filters;
                ElementFilter.SelectedItem =
                    loaded.filters.FirstOrDefault(f => string.Equals(f.Key, elementKey, StringComparison.OrdinalIgnoreCase));
                ShowState(PageState.Ready);
                ApplyFilter();
                // Keep the open character after a refresh, else open the first one: the page is never blank.
                var shown = CharacterList.ItemsSource as IList<CharacterListItem>;
                var keep = shown?.FirstOrDefault(i => i.Id == selectedId) ??
                    shown?.FirstOrDefault(i => i.Id == Config.Get<string>(LastCharacterKey(game), null)) ?? shown?.FirstOrDefault();
                if (keep != null)
                {
                    CharacterList.SelectedItem = keep;
                    CharacterList.ScrollIntoView(keep);
                }

                if (EndgameHost.Content is EndgameView panel) panel.Bind(_catalog, _items, keep);
                if (FetchImages) _ = FetchListIconsAsync(loaded.items, icons, version);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Characters page load failed: {ex.Message}");
                if (version == _loadVersion) ShowState(PageState.Error);
            }
        }

        private void ShowStateSoon(PageState state, int version)
        {
            _skeletonTimer?.Stop();
            _skeletonTimer = new DispatcherTimer { Interval = SkeletonDelay };
            _skeletonTimer.Tick += (s, e) =>
            {
                _skeletonTimer.Stop();
                if (version == _loadVersion && _items.Count == 0) ShowState(state);
            };
            _skeletonTimer.Start();
        }

        internal void ShowState(PageState state)
        {
            State = state;
            if (state != PageState.Loading) _skeletonTimer?.Stop();
            if (state is PageState.Error or PageState.Empty && EndgameHost.Content != null)
            {
                CloseEndgame();
                return;
            }
            bool season = EndgameHost.Content != null;
            bool picking = ScanHost.Content != null;
            FarmHost.Visibility = season ? Visibility.Collapsed : Visibility.Visible;
            // The roster picker opened from the panel covers it; the panel stays mounted and comes back.
            EndgameHost.Visibility = season && !picking ? Visibility.Visible : Visibility.Collapsed;
            EndgameButton.Visibility = state == PageState.Ready && GameRegistry.EndgameTeamsGame(_catalog.Game) != null
                ? Visibility.Visible : Visibility.Collapsed;
            ScanHost.Visibility = picking ? Visibility.Visible : Visibility.Collapsed;
            bool browsing = !season && !picking && (state == PageState.Ready || state == PageState.Loading);
            Browser.Visibility = browsing ? Visibility.Visible : Visibility.Collapsed;
            ScanButton.Visibility = ScanAllowed() ? Visibility.Visible : Visibility.Collapsed;
            ScanButton.IsEnabled = !picking && state == PageState.Ready;
            EmptyState.Visibility = !picking && state == PageState.Empty ? Visibility.Visible : Visibility.Collapsed;
            ErrorState.Visibility = !picking && state == PageState.Error ? Visibility.Visible : Visibility.Collapsed;
            SetSkeleton(ListSkeleton, state == PageState.Loading);
            SetSkeleton(DetailSkeleton, state == PageState.Loading || (state == PageState.Ready && OverviewHost.Content == null));
            CharacterList.Visibility = state == PageState.Loading ? Visibility.Hidden : Visibility.Visible;
            if (state == PageState.Loading) CountText.Text = "";
            PlaceIntro();
        }

        private void SetSkeleton(FrameworkElement skeleton, bool on)
        {
            if (on == (skeleton.Visibility == Visibility.Visible)) return;
            skeleton.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            var pulse = (Storyboard)FindResource("Pulse");
            if (on) pulse.Begin(skeleton, true);
            else pulse.Remove(skeleton);
        }

        private static CharacterListItem MakeItem(CharacterRecord c, CharacterCatalog catalog,
            ITranslationLookup lookup, CharacterImageCache icons)
        {
            string gloss = CharacterNames.Gloss(c.Name, e => lookup.TryTranslateExact(e, out string t) ? t : null);
            var hue = ElementPalette.For(catalog.Game, c.Element);
            string rarity = CharacterOverviewBuilder.RarityText(catalog.Game, c.Rarity);
            string url = catalog.IconUrl(IconKind.Character, c.Icon);
            return new CharacterListItem
            {
                Id = c.Id,
                Display = gloss.Length == 0 ? c.Name : $"{c.Name} ({gloss})",
                Name = c.Name,
                Gloss = gloss,
                Initial = CharacterOverviewViewModel.InitialOf(c.Name),
                // ZZZ ranks are letters; star games show "5★" rather than five stars in a narrow column.
                Rarity = rarity.Length == 1 && char.IsLetter(rarity[0]) ? rarity : c.Rarity > 0 ? c.Rarity + "★" : "",
                RarityTier = CharacterOverviewViewModel.Tier(catalog.Game, c.Rarity),
                ElementKey = c.Element ?? "",
                ElementFill = ElementPalette.Brush(hue),
                ElementInk = ElementPalette.Brush(ElementPalette.InkOn(hue)),
                ElementSoft = ElementPalette.Brush(hue, 0x40),
                ElementWash = ElementPalette.Brush(hue, 0x1F),
                IconUrl = url,
                IconPath = icons.CachedPathOrNull(url),
                SearchKey = FoldForSearch(c.Name + " " + gloss),
            };
        }

        private static List<CharacterElementFilterItem> MakeFilters(CharacterCatalog catalog, ITranslationLookup lookup) =>
            catalog.Characters
                .Select(c => c.Element)
                .Where(e => !string.IsNullOrWhiteSpace(e))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(ElementPalette.Order).ThenBy(e => e, StringComparer.OrdinalIgnoreCase)
                .Select(e => new CharacterElementFilterItem
                {
                    Key = e,
                    Label = lookup.TryTranslateExact(e, out string t) && !string.IsNullOrWhiteSpace(t) ? t : e,
                    Fill = ElementPalette.Brush(ElementPalette.For(catalog.Game, e)),
                })
                .ToList();

        // Rows show what is on disk at once; the rest arrive in the background (the cache caps parallelism).
        private async Task FetchListIconsAsync(IReadOnlyList<CharacterListItem> items, CharacterImageCache icons, int version)
        {
            try
            {
                var missing = items.Where(i => i.IconPath == null && i.IconUrl != null).ToList();
                await Task.WhenAll(missing.Select(async item =>
                {
                    string path = await icons.GetAsync(item.IconUrl).ConfigureAwait(false);
                    if (path == null) return;
                    _ = Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (version == _loadVersion) item.IconPath = path;
                    }));
                })).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Character icons: {ex.Message}");
            }
        }

        // ── filtering ────────────────────────────────────────────────────

        private void ApplyFilter()
        {
            string q = FoldForSearch(SearchBox.Text ?? "");
            string element = (ElementFilter.SelectedItem as CharacterElementFilterItem)?.Key;
            FilterClear.Visibility = element == null ? Visibility.Collapsed : Visibility.Visible;
            var shown = _items.Where(i =>
                (q.Length == 0 || i.SearchKey.Contains(q)) &&
                (element == null || string.Equals(i.ElementKey, element, StringComparison.OrdinalIgnoreCase))).ToList();
            CharacterList.ItemsSource = shown;
            NoResults.Visibility = shown.Count == 0 && _items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (shown.Count == 0 && OverviewHost.Content == null) SetSkeleton(DetailSkeleton, false); // nothing will load
            CountText.Text = shown.Count == _items.Count
                ? string.Format(CultureInfo.CurrentCulture, L("Char_Count_Format", "{0} characters"), _items.Count)
                : string.Format(CultureInfo.CurrentCulture, L("Char_CountFiltered_Format", "{0} of {1}"), shown.Count, _items.Count);
            // Keep the highlight on the character still on screen; it is not rebuilt (same id).
            var current = shown.FirstOrDefault(i => i.Id == _shownId);
            if (current != null) CharacterList.SelectedItem = current;
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            bool empty = string.IsNullOrEmpty(SearchBox.Text);
            SearchPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            SearchClear.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            ApplyFilter();
        }

        private void ElementFilter_SelectionChanged(object sender, SelectionChangedEventArgs e) => ApplyFilter();

        // A second click on the active swatch turns the filter off.
        private void ElementFilter_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            for (var d = e.OriginalSource as DependencyObject; d != null && d != ElementFilter; d = VisualTreeHelper.GetParent(d))
            {
                if (!(d is ListBoxItem item)) continue;
                if (item.IsSelected)
                {
                    ElementFilter.SelectedItem = null;
                    e.Handled = true;
                }
                return;
            }
        }

        private void FilterClear_Click(object sender, RoutedEventArgs e) => ElementFilter.SelectedItem = null;

        private void SearchClear_Click(object sender, RoutedEventArgs e)
        {
            SearchBox.Clear();
            SearchBox.Focus();
        }

        private void ClearAll_Click(object sender, RoutedEventArgs e)
        {
            ElementFilter.SelectedItem = null;
            SearchBox.Clear();
            SearchBox.Focus();
        }

        private void Retry_Click(object sender, RoutedEventArgs e)
        {
            CharacterCatalogService.Invalidate(CurrentGame()); // drops the cached result; CatalogChanged reloads
            _loadedFor = null;
            _ = LoadAsync(CurrentGame());
        }

        // ── keyboard ─────────────────────────────────────────────────────

        // Ctrl+F searches from anywhere on the page; Esc in the detail returns to the list.
        private void Page_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            // The picker can sit over the endgame panel: Esc closes the top one first.
            if (ScanHost.Content is GuideScanView scan)
            {
                if (e.Key == Key.Escape)
                {
                    if (!scan.Stop()) CloseScan();
                    e.Handled = true;
                }
                return;
            }
            if (EndgameHost.Content is EndgameView panel)
            {
                if (e.Key == Key.Escape && !panel.Modes.IsDropDownOpen && !panel.Bosses.IsDropDownOpen)
                {
                    CloseEndgame();
                    e.Handled = true;
                }
                return;
            }
            if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            {
                SearchBox.Focus();
                SearchBox.SelectAll();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape && OverviewHost.IsKeyboardFocusWithin)
            {
                FocusList();
                e.Handled = true;
            }
        }

        private void Endgame_Click(object sender, RoutedEventArgs e)
        {
            if (State != PageState.Ready || GameRegistry.EndgameTeamsGame(_catalog.Game) is not { } game ||
                !ReferenceEquals(game, GameRegistry.Current.Find(CurrentGame())) ||
                ScanHost.Content != null || EndgameHost.Content != null) return;
            var panel = new EndgameView();
            panel.Bind(_catalog, _items, CharacterList.SelectedItem as CharacterListItem);
            panel.Leave += CloseEndgame;
            panel.PickRoster += PickRosterForEndgame;
            EndgameHost.Content = panel;
            ShowState(State);
        }

        // "Pick your characters" on the panel: the manual roster picker over it; its Back returns to the panel.
        private void PickRosterForEndgame()
        {
            if (EndgameHost.Content is not EndgameView || ScanHost.Content != null) return;
            var scan = new GuideScanView { ReadingAllowed = ScanAllowed };
            ScanHost.Content = scan;
            ShowState(State);
            scan.Start(Window.GetWindow(this) as SettingsWindow, _catalog, _items, CloseScan);
            scan.Back.SetResourceReference(ContentProperty, "Endgame_PickBack");
            scan.ShowCharacters(_items, manual: true);
        }

        private void CloseEndgame(EndgameTeam team = null)
        {
            if (!DismissEndgame() || !IsVisible) return;
            if (team == null || !OpenCharacter(team.HostId)) { EndgameButton.Focus(); return; }
            FocusList();
            _requestedTeam = team;
            if (_shownId == team.HostId && OverviewHost.Content is CharacterOverviewView current) VisitTeam(current);
        }

        // Every way onto the page's own content (a character, the farm settings) removes the panel first,
        // without moving focus: the caller decides where focus goes.
        private bool DismissEndgame()
        {
            if (EndgameHost?.Content is not EndgameView panel) return false;
            panel.Leave -= CloseEndgame;
            panel.PickRoster -= PickRosterForEndgame;
            panel.Stop();
            EndgameHost.Content = null;
            ShowState(State);
            return true;
        }

        /// <summary>"Add UID" on the farm card: the farm block's settings, never hidden behind the endgame panel.</summary>
        internal void OpenFarmSettings(bool focusUid)
        {
            DismissEndgame();
            FarmBlock.OpenSettings(focusUid);
        }

        // Wait for the selected character's view, not for its optional icon downloads.
        private void VisitTeam(CharacterOverviewView view)
        {
            var team = _requestedTeam;
            _requestedTeam = null;
            if (team == null || team.HostId != _shownId) return;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!IsVisible || OverviewHost.Content != view || !view.IsVisible ||
                    CharacterList.SelectedItem is not CharacterListItem item || item.Id != team.HostId) return;
                view.ScrollToSection("Teams"); // the lower sections are mounted lazily
                view.UpdateLayout();
                view.ShowTeamCard(team.Index);
            }), DispatcherPriority.Loaded);
        }

        private void Scan_Click(object sender, RoutedEventArgs e)
        {
            if (!ScanAllowed() || State != PageState.Ready || _catalog == null || _catalog.IsEmpty ||
                !string.Equals(_catalog.Game, GI_Subtitles.Services.Detection.GameRegionProfile.Get(CurrentGame()).GameId, StringComparison.OrdinalIgnoreCase) ||
                Window.GetWindow(this) is not SettingsWindow window) return;
            var scan = new GuideScanView { ReadingAllowed = ScanAllowed };
            ScanHost.Content = scan;
            ShowState(State);
            scan.Start(window, _catalog, _items, CloseScan);
        }

        internal void CloseScan()
        {
            if (ScanHost?.Content is not GuideScanView scan) return;
            scan.Stop();
            ScanHost.Content = null;
            ShowState(State);
            if (EndgameHost.Content is EndgameView panel)
            {
                // Back to the panel it was opened from, sorted by whatever was just saved.
                panel.Rematch();
                if (IsVisible) panel.Back.Focus();
                return;
            }
            if (IsVisible && ScanButton.IsEnabled) ScanButton.Focus();
        }

        private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            switch (e.Key)
            {
                case Key.Down:
                case Key.Enter:
                    FocusList();
                    e.Handled = true;
                    break;
                case Key.Escape when SearchBox.Text.Length > 0:
                    SearchBox.Clear();
                    e.Handled = true;
                    break;
            }
        }

        // Enter or Right opens the page: focus moves to the first section link.
        private void CharacterList_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter && e.Key != Key.Right) return;
            if (CharacterList.SelectedItem is CharacterListItem selected && selected.Id != _shownId)
            {
                // Enter during the selection delay belongs to the new guide, not the old link.
                _focusWhenReady = selected;
                e.Handled = true;
                return;
            }
            if (OverviewHost.Content is UIElement view &&
                view.MoveFocus(new TraversalRequest(FocusNavigationDirection.First)))
                e.Handled = true;
        }

        private void FocusList()
        {
            if (CharacterList.Items.Count == 0) return;
            if (CharacterList.SelectedItem == null) CharacterList.SelectedIndex = 0;
            CharacterList.ScrollIntoView(CharacterList.SelectedItem);
            CharacterList.UpdateLayout();
            if (CharacterList.ItemContainerGenerator.ContainerFromItem(CharacterList.SelectedItem) is ListBoxItem row) row.Focus();
            else CharacterList.Focus();
        }

        // ── detail ───────────────────────────────────────────────────────

        /// <summary>The character open last in a game, so the page opens on it after a restart or a game switch.</summary>
        private static string LastCharacterKey(string game) =>
            "Characters.Last." + GI_Subtitles.Services.Detection.GameRegionProfile.Get(game).GameId;

        internal Task PendingSelection { get; private set; } = Task.CompletedTask;

        private void CharacterList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
            PendingSelection = ShowSelectionAsync();

        private async Task ShowSelectionAsync()
        {
            _focusWhenReady = null;
            try
            {
                var item = CharacterList.SelectedItem as CharacterListItem;
                // A search that hides the open character selects nothing, and the guide stays usable.
                OverviewHost.IsEnabled = item == null ? OverviewHost.Content != null : item.Id == _shownId;
                if (item == null || item.Id == _shownId) return;
                var catalog = _catalog;
                var record = catalog.Find(item.Id);
                if (record == null) return;

                int version = ++_selectionVersion;
                // Arrow keys move through the list faster than a page lays out: build only where the user stops.
                if (_shownId != null) await Task.Delay(SelectionSettle);
                if (version != _selectionVersion || CharacterList.SelectedItem != item) return;
                var lookup = Lookup();
                var icons = CharacterImageCache.ForGame(CurrentGame());
                // Build, read cached images and decode them off the UI thread; the view then only lays out.
                var model = await Task.Run(() =>
                {
                    var m = CharacterOverviewBuilder.Build(record, catalog, lookup);
                    CharacterIcons.ApplyCached(m, icons);
                    CharacterOverviewViewModel.PrepareVisuals(m);
                    return m;
                });
                if (version != _selectionVersion || model == null || CharacterList.SelectedItem != item) return;

                var next = Overview(model);
                next.Finder.RestoreFrom((OverviewHost.Content as CharacterOverviewView)?.Finder);
                // The page opens on the last character by itself: only a character the player goes to is counted.
                if (_shownId != null) UsageCounters.Default.Add(UsageItems.CharacterView);
                _shownId = item.Id;
                string lastKey = LastCharacterKey(catalog.Game);
                if (Host != null && Config.Get<string>(lastKey, null) != item.Id) Config.Set(lastKey, item.Id);
                OverviewHost.Content = next;
                VisitTeam(next);
                OverviewHost.IsEnabled = true;
                SetSkeleton(DetailSkeleton, false);
                if (_focusWhenReady == item)
                {
                    _focusWhenReady = null;
                    _ = Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (CharacterList.IsKeyboardFocusWithin && CharacterList.SelectedItem == item &&
                            Mounted(model) is { } current)
                            current.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
                    }), DispatcherPriority.Loaded);
                }

                if (FetchImages) await RefreshMountedImagesAsync(model, CharacterOverviewViewModel.FetchVisualsAsync(model, icons));
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Character page failed: {ex.Message}");
            }
        }

        private CharacterOverviewView Mounted(CharacterOverviewModel model) =>
            OverviewHost.Content is CharacterOverviewView view &&
            view.DataContext is CharacterOverviewViewModel vm && vm.Model == model ? view : null;

        // A temporary selection can cancel a build without replacing the mounted model.
        internal async Task RefreshMountedImagesAsync(CharacterOverviewModel model, Task<bool> fetch)
        {
            if (!await fetch || Mounted(model) == null) return;
            await Task.Run(() => CharacterOverviewViewModel.PrepareVisuals(model));
            var previous = Mounted(model);
            if (previous == null) return;
            // The rows snapshot their image paths. Delay rebuilding them until keyboard navigation
            // leaves the guide, preserving the actual focused control (including inside team lists).
            while (previous.IsKeyboardFocusWithin)
            {
                var left = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnFocusLeft(object sender, DependencyPropertyChangedEventArgs args) => left.TrySetResult(true);
                previous.IsKeyboardFocusWithinChanged += OnFocusLeft;
                await left.Task;
                previous.IsKeyboardFocusWithinChanged -= OnFocusLeft;
                if (OverviewHost.Content != previous) return;
            }
            var view = Overview(model);
            view.Finder.RestoreFrom(previous.Finder);
            view.RestoreSkills(previous);
            double offset = previous.VerticalOffset;
            OverviewHost.Content = view;
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (OverviewHost.Content == view && view.VerticalOffset < 1) view.ScrollTo(offset);
            }), DispatcherPriority.Loaded);
        }

        // The tab's page: a "Gra też w drużynach" row opens the host here, and the header has "Karta buildu".
        private CharacterOverviewView Overview(CharacterOverviewModel model)
        {
            var view = new CharacterOverviewView(model);
            view.EnableCharacterLinks(id => OpenCharacter(id));
            Func<Action<string>, Task> openCard = BuildCardSource;
            if (openCard == null && Host is ICharacterPageHost host) openCard = host.OpenBuildCardAsync;
            if (openCard != null)
            {
                view.EnableBuildCard(_ => openCard(ShowBuildCardNote));
                view.ShowBuildCardNote(_buildCardNote);
            }
            return view;
        }

        private string _buildCardNote;

        // The line belongs to the page, not to one character: it stays when another character opens, until the next
        // click replaces it.
        private void ShowBuildCardNote(string text)
        {
            _buildCardNote = text;
            (OverviewHost.Content as CharacterOverviewView)?.ShowBuildCardNote(text);
        }

        /// <summary>
        /// Switches the page to another character, as picking it in the list would; a search or element filter that
        /// hides it is cleared first, and an open endgame panel closes. False when the character is not in the list.
        /// </summary>
        internal bool OpenCharacter(string id)
        {
            var item = _items.FirstOrDefault(i => i.Id == id);
            if (item == null) return false;
            DismissEndgame();
            if (!(CharacterList.ItemsSource is IEnumerable<CharacterListItem> shown) || !shown.Contains(item))
            {
                ElementFilter.SelectedItem = null;
                SearchBox.Clear();
                ApplyFilter();
            }
            CharacterList.SelectedItem = item;
            CharacterList.ScrollIntoView(item);
            return true;
        }

        /// <summary>Lower-case, no diacritics ("Łowca" → "lowca"), whitespace kept.</summary>
        internal static string FoldForSearch(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "";
            string decomposed = s.Trim().ToLowerInvariant().Replace('ł', 'l').Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(decomposed.Length);
            foreach (char ch in decomposed)
                if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) sb.Append(ch);
            return sb.ToString().Normalize(NormalizationForm.FormC);
        }

        /// <summary>
        /// Follows the app's palette: the dark character palette on a dark surface, the light one on a light surface.
        /// The resolved colour decides, so a black high-contrast theme gets the dark page too. The shell calls this
        /// when the theme changes; the page also checks when it is created and when it joins a host.
        /// </summary>
        public void SyncPaletteWithApp()
        {
            if (TryFindResource("BgColor") is Color surface) UsePalette(IsDarkSurface(surface));
        }

        internal static bool IsDarkSurface(Color c) => 0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B < 128;

        protected override void OnVisualParentChanged(DependencyObject oldParent)
        {
            base.OnVisualParentChanged(oldParent);
            if (VisualParent != null) SyncPaletteWithApp();
        }

        /// <summary>
        /// Puts the page on the dark or light character palette and redraws the character shown, whose element
        /// colours are tuned to the surface. Hosts normally call <see cref="SyncPaletteWithApp"/> instead.
        /// </summary>
        public void UsePalette(bool dark)
        {
            string wanted = dark ? "CharacterPaletteDark.xaml" : "CharacterPaletteLight.xaml";
            var merged = Resources.MergedDictionaries;
            var current = merged.FirstOrDefault(d => d.Source?.OriginalString.Contains("CharacterPalette") == true);
            if (current?.Source.OriginalString.EndsWith(wanted, StringComparison.Ordinal) == true) return;
            var next = new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/{typeof(CharactersPage).Assembly.GetName().Name};component/Resources/{wanted}"),
            };
            if (current != null) merged[merged.IndexOf(current)] = next;
            else merged.Add(next);

            if (OverviewHost.Content is CharacterOverviewView shown && shown.DataContext is CharacterOverviewViewModel vm)
            {
                double offset = shown.VerticalOffset;
                // Through Overview, so the redrawn page keeps its team links and the build card.
                var redrawn = Overview(vm.Model);
                redrawn.Finder.RestoreFrom(shown.Finder);
                OverviewHost.Content = redrawn;
                _ = Dispatcher.BeginInvoke(new Action(() => redrawn.ScrollTo(offset)), DispatcherPriority.Loaded);
            }
        }

        private string L(string key, string fallback) => TryFindResource(key) as string ?? fallback;
    }
}
