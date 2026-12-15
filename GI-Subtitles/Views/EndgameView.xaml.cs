using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Today;
using GI_Subtitles.Views.Shell;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    internal sealed record EndgameRow(EndgameTeam Team, string Title, CharacterListItem[] Members, string Status, string Accessible)
    {
        /// <summary>Listed before anything is saved: every member is drawn as not owned.</summary>
        public bool Unowned => Team.Owned == 0;
    }

    public partial class EndgameView : UserControl
    {
        private CharacterCatalog _catalog;
        private Dictionary<string, CharacterListItem> _portraits;
        private CharacterListItem _selected;
        private readonly DispatcherTimer _timer = new(DispatcherPriority.Background);
        private CancellationTokenSource _request;
        private EndgameMode Mode => Modes.SelectedItem as EndgameMode;
        private EndgameBoss Boss => Bosses.SelectedItem as EndgameBoss;
        private SeasonPhase? _phase;
        private bool _binding;
        private bool _running;
        private int _revision;
        private int _limit;
        private DateTimeOffset _lastAttempt;
        private IReadOnlyList<EndgameTeam> _teams = [];
        // Null: the bound catalog's game decides the feed (its manifest) and the roster (its wire id).
        internal Func<CancellationToken, Task<EndgameMode[]>> Fetch { get; set; }
        internal Func<string> GetLanguage { get; set; } = () => UiLanguage.Current;
        internal Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;
        internal Func<IReadOnlyCollection<string>> ReadRoster { get; set; }
        internal event Action<EndgameTeam> Leave;
        /// <summary>"Pick your characters": the page shows the roster picker and brings the player back here.</summary>
        internal event Action PickRoster;
        internal Task PendingTeams { get; private set; } = Task.CompletedTask;
        internal Task PendingFetch { get; private set; } = Task.CompletedTask;
        private bool Polish => CharacterPageLink.IsPolish(GetLanguage());

        public EndgameView()
        {
            InitializeComponent();
            Modes.IsEnabled = false;
            Loaded += (_, _) => Start();
            Unloaded += (_, _) => Stop();
            _timer.Tick += (_, _) => Tick();
        }

        internal void Bind(CharacterCatalog catalog, IReadOnlyList<CharacterListItem> items, CharacterListItem selected)
        {
            _catalog = catalog;
            _portraits = items.DistinctBy(i => i.Id).ToDictionary(i => i.Id);
            _selected = selected;
            // A new catalog can reorder or drop lineups: rows built from the old one must never stay clickable.
            if (_running && Mode != null) Present();
        }

        /// <summary>The player is back from the roster picker: match the saved roster again.</summary>
        internal void Rematch()
        {
            if (_running && Mode != null) Match();
        }

        internal void Start()
        {
            if (_running || _catalog == null) return;
            _running = true;
            OwnedRoster.Changed += RosterChanged;
            UiLanguage.Changed += LanguageChanged;
            _timer.Interval = TimeSpan.FromSeconds(15);
            _timer.Start();
            Reload();
            Back.Focus();
        }

        internal void Stop()
        {
            if (!_running) return;
            _running = false;
            _timer.Stop();
            OwnedRoster.Changed -= RosterChanged;
            UiLanguage.Changed -= LanguageChanged;
            _revision++;
            var request = _request;
            _request = null;
            request?.Cancel();
        }

        private string L(string key) => TryFindResource(key) as string ?? key;
        private string Format(string key, params object[] args) => string.Format(CultureInfo.CurrentUICulture, L(key), args);
        private static Visibility Show(bool yes) => yes ? Visibility.Visible : Visibility.Collapsed;

        private void RosterChanged(string game)
        {
            if (!string.Equals(game, _catalog?.Game, StringComparison.OrdinalIgnoreCase) || Dispatcher.HasShutdownStarted) return;
            Dispatcher.BeginInvoke(new Action(() => { if (_running) Match(); }));
        }

        private void LanguageChanged(object sender, EventArgs e)
        {
            if (_running && Mode != null) Present();
        }

        private void Message(string key)
        {
            Notice.Visibility = Show(key != null);
            if (key != null) Notice.SetResourceReference(TextBlock.TextProperty, key);
        }

        private void Reload()
        {
            if (!_running || _request != null) return;
            _lastAttempt = Now();
            _request = new CancellationTokenSource();
            Refresh.IsEnabled = false;
            // A notice above a shown season would push the list down while the refresh runs.
            if (Mode == null) Message("Endgame_Loading");
            PendingFetch = LoadAsync(_request);
        }

        private async Task LoadAsync(CancellationTokenSource request)
        {
            EndgameMode[] data = null;
            try
            {
                var fetch = Fetch;
                var game = GameRegistry.EndgameTeamsGame(_catalog.Game);
                data = fetch != null ? await fetch(request.Token)
                    : game != null ? await EndgameData.FetchAsync(game, request.Token) : null;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Logger.Log.Warn($"Endgame data unavailable ({ex.GetType().Name})."); }
            finally { request.Dispose(); }
            if (_request != request) return;
            _request = null;
            Refresh.IsEnabled = true;
            if (data == null)
            {
                Modes.IsEnabled = Mode != null;
                Message(Mode == null ? "Endgame_Unavailable" : "Endgame_Cached");
                if (Mode != null) Present(keepPlace: true);
                return;
            }
            Message(data.Length == 0 ? "Endgame_Empty" : null);
            var prior = Mode;
            string priorBoss = Boss?.Name;
            _binding = true;
            Modes.ItemsSource = data;
            int offset = ServerDay.OffsetOf(FarmCardSettings.Region);
            var now = Now();
            Modes.SelectedItem = data.FirstOrDefault(m => m.Slug == prior?.Slug)
                ?? data.FirstOrDefault(m => m.Period(offset).At(now) == SeasonPhase.Active) ?? data.FirstOrDefault();
            _binding = false;
            Modes.IsEnabled = data.Length > 0;
            Body.Visibility = Show(Mode != null);
            _revision++;
            if (Mode != null) PickMode(prior?.Slug == Mode.Slug ? priorBoss : null, keepPlace: SameSeason(prior, Mode));
        }

        // Records compare their arrays by reference, so a fetched copy of the same season is never Equal.
        private static bool SameSeason(EndgameMode a, EndgameMode b) => a != null && b != null &&
            a.Slug == b.Slug && a.Season == b.Season && a.StartMs == b.StartMs && a.EndMs == b.EndMs;

        private void ModeChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_binding && Mode != null) PickMode(null);
        }

        // keepPlace: a background refresh of the season and boss on screen keeps the filter, the list length and the
        // scroll position; the player's own change of mode starts at the top.
        private void PickMode(string previousBoss, bool keepPlace = false)
        {
            _binding = true;
            Bosses.ItemsSource = Mode.Bosses;
            Bosses.SelectedItem = Mode.Bosses.FirstOrDefault(b => b.Name == previousBoss) ?? Mode.Bosses.FirstOrDefault();
            Bosses.Visibility = Show(Mode.Bosses.Length > 0);
            _binding = false;
            keepPlace &= Boss?.Name == previousBoss;
            if (!keepPlace)
            {
                Filter.IsChecked = false;
                Scroll.ScrollToTop();
            }
            Present(keepPlace);
        }

        private void BossChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_binding || Mode == null) return;
            Filter.IsChecked = false;
            Present();
        }

        private void Present(bool keepPlace = false)
        {
            var mode = Mode;
            Season.Text = mode.Season;
            Rewards.Text = string.Join("   ·   ", new[]
            {
                mode.Primogems is int gems ? Format("Endgame_Gems", gems) : null,
                mode.Teams is int count ? Format("Endgame_Teams", count) : null,
            }.Where(s => s != null));
            Rewards.Visibility = Show(Rewards.Text.Length > 0);
            Tips.ItemsSource = mode.Tips.Concat(Boss?.Tips ?? []).Select(t => t.Pick(Polish)).ToArray();
            Rule.Text = Describe(mode, Boss);
            Rule.Visibility = Show(Rule.Text.Length > 0);
            Guide.ToolTip = CharacterPageLink.Site + mode.Href.Pick(Polish);
            _phase = UpdateClock();
            Match(keepPlace);
        }

        private string Describe(EndgameMode mode, EndgameBoss boss)
        {
            var lines = new List<string>();
            void List(string key, IEnumerable<string> values)
            {
                string text = string.Join(", ", values);
                if (text.Length != 0) lines.Add(L(key) + " · " + text);
            }
            IEnumerable<string> Elements(string[] elements) => elements.Select(s => char.ToUpperInvariant(s[0]) + s[1..]);
            IEnumerable<string> Names(string[] slugs) => _catalog.Characters
                .Where(c => slugs.Contains(CharacterPageLink.SlugFor(c, _catalog))).Select(c => c.Name);
            if (mode.Slug == "imaginarium-theater" && mode.HasRule(boss))
            {
                lines.Add(L("Endgame_Theater"));
                List("Endgame_Elements", Elements(mode.Elements));
                List("Endgame_Opening", Names(mode.Opening));
                List("Endgame_Guests", Names(mode.Guests));
            }
            else if (mode.Slug == "stygian-onslaught" && boss != null)
            {
                List("Endgame_Advantage", Elements(boss.Elements));
                List("Endgame_Healers", Names(boss.Healers));
            }
            else if (mode.Slug == "spiral-abyss" && mode.HasRule(null)) lines.Add(L("Endgame_Reaction"));
            return string.Join(Environment.NewLine, lines);
        }

        internal void Tick()
        {
            if (!_running) return;
            if (Mode != null)
            {
                var phase = UpdateClock();
                if (phase != _phase)
                {
                    _phase = phase;
                    Match();
                }
            }
            // Re-evaluate the absolute clock after sleep. At most one background request per hour.
            var elapsed = Now() - _lastAttempt;
            if (elapsed >= TimeSpan.FromHours(1) || elapsed < TimeSpan.Zero) Reload();
        }

        private SeasonPhase UpdateClock()
        {
            var region = FarmCardSettings.Region;
            string server = TryFindResource("FarmBlock_Region_" + region) as string ?? region.ToString();
            var period = Mode.Period(ServerDay.OffsetOf(region));
            var now = Now();
            var phase = period.At(now);
            string Date(DateTimeOffset d) => d.ToString("d MMM yyyy, HH:mm", CultureInfo.GetCultureInfo(Polish ? "pl-PL" : "en-US"));
            long minutes = Math.Max(1L, (long)Math.Ceiling((period.End - now).TotalMinutes));
            string when = phase switch
            {
                SeasonPhase.Upcoming => Format("Endgame_Upcoming", Date(period.Start)),
                SeasonPhase.Ended => Format("Endgame_Ended", Date(period.End)),
                _ => Format("Endgame_Active", Date(period.End), minutes >= 1440
                    ? Format("Endgame_Days", minutes / 1440, minutes / 60 % 24)
                    : Format("Endgame_Hours", minutes / 60, minutes % 60)),
            };
            Clock.Text = string.Join("   ·   ", new[] { L("Endgame_Server") + " (" + server + ")", when,
                Mode.EndDerived && phase != SeasonPhase.Upcoming ? L("Endgame_Estimated") : null }.Where(s => s != null));
            return phase;
        }

        private void ClearRows()
        {
            _teams = [];
            _limit = 4;
            Matches.ItemsSource = null;
            More.Visibility = Filter.Visibility = Pick.Visibility = Visibility.Collapsed;
        }

        private void Match(bool keepPlace = false)
        {
            int revision = ++_revision;
            bool matching = Mode != null && _phase == SeasonPhase.Active && Mode.HasRule(Boss);
            // Kept rows stay on screen until the new ones replace them, so the list never empties and the offset holds.
            keepPlace &= matching && _teams.Count > 0;
            if (!keepPlace) ClearRows();
            if (Mode == null) return;
            if (_phase != SeasonPhase.Active) Summary.Text = L(_phase == SeasonPhase.Upcoming ? "Endgame_Future" : "Endgame_Closed");
            else if (!Mode.HasRule(Boss)) Summary.Text = L("Endgame_NoRule");
            else
            {
                if (!keepPlace) Summary.Text = "";
                PendingTeams = MatchAsync(revision, Mode, Boss, _catalog, GetLanguage());
            }
        }

        private async Task MatchAsync(int revision, EndgameMode mode, EndgameBoss boss, CharacterCatalog catalog, string language)
        {
            try
            {
                var read = ReadRoster;
                string game = catalog.Game;
                var result = await Task.Run(() =>
                {
                    var owned = read != null ? read() : OwnedRoster.TryRead(game, out var ids) ? ids : null;
                    var teams = EndgameTeams.Find(mode, boss, catalog, owned ?? [], language);
                    return (owned, teams);
                });
                if (_revision != revision || !_running) return;
                if (mode.Period(ServerDay.OffsetOf(FarmCardSettings.Region)).At(Now()) != _phase)
                {
                    Tick();
                    return;
                }
                if (result.teams.Count == 0) ClearRows(); // rows kept through a refresh never outlive their result
                _teams = result.teams;
                // Nothing saved yet: the teams in the guides' order, and one way to pick characters.
                bool unsorted = result.owned is { Count: 0 } && _teams.Count > 0;
                Pick.Visibility = Show(unsorted);
                if (result.owned == null) Summary.SetResourceReference(TextBlock.TextProperty, "Char_Finder_ReadError");
                else if (_teams.Count == 0) Summary.Text = L("Endgame_None");
                else
                {
                    Summary.Text = L(unsorted ? "Endgame_MissingRoster" : "Endgame_How");
                    bool available = _selected != null && _teams.Any(t => t.Members.Any(c => c.Id == _selected.Id));
                    Filter.Visibility = Show(available);
                    if (available) Filter.Content = Format("Endgame_Filter", _selected.Display);
                    else Filter.IsChecked = false;
                    ShowRows();
                }
            }
            catch (Exception ex)
            {
                if (_revision != revision) return;
                Logger.Log.Warn($"Endgame team lookup failed ({ex.GetType().Name}).");
                ClearRows();
                Summary.SetResourceReference(TextBlock.TextProperty, "Char_Finder_ReadError");
            }
        }

        private void ShowRows()
        {
            var teams = _teams.Where(t => Filter.IsChecked != true || t.Members.Any(c => c.Id == _selected.Id)).ToList();
            var rows = new List<EndgameRow>();
            foreach (var team in teams.Take(_limit))
            {
                var members = team.Members.Select(c => _portraits[c.Id]).ToArray();
                string title = string.IsNullOrWhiteSpace(team.Name) ? _portraits[team.HostId].Display : team.Name;
                // With nothing owned the portraits already say who is missing: the count alone.
                string status = $"{team.Owned} / {members.Length}" + (team.Owned == 0 ? "" : "  ·  " + (team.Owned == members.Length
                    ? TryFindResource("Char_Finder_Complete") : TryFindResource("Char_Finder_Missing") + " · " + team.Missing));
                string accessible = $"{L("Endgame_View")}. {title}. {string.Join(", ", members.Select(m => m.Display))}. {status}";
                rows.Add(new(team, title, members, status, accessible));
            }
            Matches.ItemsSource = rows;
            More.Visibility = Show(teams.Count > _limit);
        }

        private void Filter_Click(object sender, RoutedEventArgs e) { _limit = 4; ShowRows(); }
        private void More_Click(object sender, RoutedEventArgs e)
        {
            int first = _limit;
            _limit += 4;
            ShowRows();
            Matches.UpdateLayout();
            if (Matches.ItemContainerGenerator.ContainerFromIndex(first) is UIElement item)
                item.MoveFocus(new System.Windows.Input.TraversalRequest(System.Windows.Input.FocusNavigationDirection.First));
        }

        private void Refresh_Click(object sender, RoutedEventArgs e) => Reload();
        private void Guide_Click(object sender, RoutedEventArgs e)
        {
            if (Mode != null) CharacterOverviewView.OpenHttps(CharacterPageLink.Site + Mode.Href.Pick(Polish));
        }
        private void Back_Click(object sender, RoutedEventArgs e) => Leave?.Invoke(null);
        private void Pick_Click(object sender, RoutedEventArgs e) => PickRoster?.Invoke();
        private void Team_Click(object sender, RoutedEventArgs e)
        {
            Tick();
            if (_phase == SeasonPhase.Active && (sender as Button)?.DataContext is EndgameRow row && _teams.Contains(row.Team))
                Leave?.Invoke(row.Team);
        }
    }
}
