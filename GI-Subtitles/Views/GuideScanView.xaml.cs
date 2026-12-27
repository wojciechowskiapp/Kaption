using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Experiments;
using GI_Subtitles.Services.Usage;

namespace GI_Subtitles.Views
{
    public partial class GuideScanView : UserControl
    {
        private SettingsWindow _window;
        private CharacterCatalog _catalog;
        private IReadOnlyList<CharacterListItem> _items;
        private Action _back;
        private CancellationTokenSource _scan;
        private Choice[] _choices = [];
        private QuestGuide[] _quests;

        private string Word(string key) => TryFindResource(key) as string ?? "";
        private bool Polish => TryFindResource("Char_SiteLocale") as string == "pl";
        // Outside Settings (no window) nothing is saved or read: the picker fails closed.
        private bool SameGame(string game) => _window is ICharacterPageHost host &&
            string.Equals(GameRegionProfile.Get(host.CharacterGame).GameId, game, StringComparison.OrdinalIgnoreCase);

        public GuideScanView()
        {
            InitializeComponent();
            Unloaded += (_, _) => Stop();
        }

        /// <summary>
        /// The screen scan's switch (Help › Experiments). Off, this view is only the hand picker the endgame panel opens:
        /// no control or word about reading the screen, and a read never starts.
        /// </summary>
        internal Func<bool> ReadingAllowed { get; set; } = () => ExperimentSwitches.ScreenScanOn;

        internal void Start(SettingsWindow window, CharacterCatalog catalog, IReadOnlyList<CharacterListItem> items, Action back)
        {
            _window = window;
            _catalog = catalog;
            _items = items;
            _back = back;
            if (!string.Equals(catalog.Game, "genshin", StringComparison.OrdinalIgnoreCase))
            {
                Watch.Visibility = WatchInfo.Visibility = Quests.Visibility = QuestInfo.Visibility = Visibility.Collapsed;
                Help.SetResourceReference(TextBlock.TextProperty, "Scan_HelpNames");
            }
            ApplyReading();
            if (ReadingAllowed()) Names.Focus();
            else Back.Focus();
        }

        /// <summary>Shows the view as the switch is now; switched off, a read in progress stops and its quest results go.</summary>
        internal void ApplyReading()
        {
            bool on = ReadingAllowed();
            Intro.Visibility = Badge.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            Heading.SetResourceReference(TextBlock.TextProperty, on ? "Scan_Title" : "Endgame_Pick");
            if (on) return;
            Stop();
            Guides.ItemsSource = null;
            Planner.Visibility = Visibility.Collapsed;
        }

        internal bool Stop()
        {
            if (_scan == null) return false;
            _scan.Cancel();
            return true;
        }

        private void Back_Click(object sender, RoutedEventArgs e) => _back();
        private void Cancel_Click(object sender, RoutedEventArgs e) => Stop();
        private void Manual_Click(object sender, RoutedEventArgs e) => ShowCharacters(_items, true);
        private void Choice_Click(object sender, RoutedEventArgs e) => UpdateConfirm();

        private void Clear()
        {
            Choices.ItemsSource = null;
            Guides.ItemsSource = null;
            Planner.Visibility = Visibility.Collapsed;
            _choices = [];
            Confirm.Visibility = Visibility.Collapsed;
        }

        private async void Read_Click(object sender, RoutedEventArgs e)
        {
            // The switch first: off, no game is looked for, no list fetched, no timer or stop window made.
            if (_scan != null || !ReadingAllowed()) return;
            Clear();
            bool watch = sender == Watch;
            bool quest = sender == Quests || watch;
            if (_window == null || _window.Engine != SettingsWindow.EngineStatus.Ready || _window.engine == null)
            {
                Status.Text = Word("Scan_Loading");
                return;
            }
            UsageCounters.Default.Add(UsageItems.GuideScan);
            using var cancel = new CancellationTokenSource();
            _scan = cancel;
            var token = cancel.Token;
            void PowerChanged(object _, Microsoft.Win32.PowerModeChangedEventArgs args)
            {
                if (args.Mode == Microsoft.Win32.PowerModes.Suspend)
                    Dispatcher.InvokeAsync(() => { if (_scan == cancel) Stop(); });
            }
            Actions.Visibility = Visibility.Collapsed;
            Cancel.Visibility = Visibility.Visible;
            Cancel.Focus();
            try
            {
                Microsoft.Win32.SystemEvents.PowerModeChanged += PowerChanged;
                string game = _catalog.Game;
                var (state, handle) = await Task.Run(() => GuideScreen.FindGame(game), token);
                token.ThrowIfCancellationRequested();
                // In exclusive fullscreen, switching to Kaption can minimise a running game.
                if (state == GameWindowState.NotFound)
                {
                    Status.Text = Word("Scan_NoGame");
                    return;
                }
                if (quest && _quests == null)
                {
                    Status.Text = Word("Scan_Wait");
                    try
                    {
                        var guides = await QuestGuides.LoadAsync(token);
                        if (guides.Length != 0) _quests = guides;
                    }
                    catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or OperationCanceledException)
                    {
                        token.ThrowIfCancellationRequested();
                    }
                    if (_quests == null)
                    {
                        Status.Text = Word("Scan_NoFeed");
                        return;
                    }
                }
                long countdown = Environment.TickCount64;
                for (int seconds = 6; seconds > 0; seconds--)
                {
                    Status.Text = string.Format(Word("Scan_Count"), seconds);
                    await Task.Delay(1000, token);
                    if (Environment.TickCount64 - countdown > 8000) { Status.Text = Word("Scan_Stopped"); return; }
                }
                token.ThrowIfCancellationRequested();
                if (_window.Engine != SettingsWindow.EngineStatus.Ready || !SameGame(game))
                {
                    Status.Text = Word("Scan_Loading");
                    return;
                }
                if (watch)
                {
                    await WatchAsync(game, handle, token);
                    return;
                }
                Status.Text = Word("Scan_Reading");
                var engine = _window.engine;
                var exclude = _window.ScanMasks();
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                var matches = await Task.Run(() => GuideScreen.Read(handle, game, engine, exclude,
                    _catalog, quest ? _quests : null, deadline.Token), deadline.Token);
                deadline.Token.ThrowIfCancellationRequested();
                if (matches == null) Status.Text = Word("Scan_NoGame");
                else if (quest) ShowQuests(matches.Quests);
                else
                {
                    var found = matches.Characters.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
                    ShowCharacters(_items.Where(x => found.Contains(x.Id)), false);
                }
            }
            catch (Exception ex)
            {
                if (ex is not OperationCanceledException)
                    Common.Logger.Log.Warn($"Guide scan failed ({ex.GetType().Name})");
                // Switched off mid-read: the hand picker says nothing about a scan.
                Status.Text = !ReadingAllowed() ? "" : Word(token.IsCancellationRequested ? "Scan_Stopped" : quest ? "Scan_QuestFail" : "Scan_Fail");
            }
            finally
            {
                _scan = null;
                Microsoft.Win32.SystemEvents.PowerModeChanged -= PowerChanged;
                Actions.Visibility = Visibility.Visible;
                bool restore = Cancel.IsKeyboardFocusWithin;
                Cancel.Visibility = Visibility.Collapsed;
                if (restore && IsVisible && _window.IsActive) (!ReadingAllowed() ? Back : watch ? Watch : quest ? Quests : Names).Focus();
            }
        }

        private async Task WatchAsync(string game, IntPtr initial, CancellationToken token)
        {
            var handle = await Task.Run(() => GuideScreen.FindGame(game).Handle, token);
            token.ThrowIfCancellationRequested();
            if (!GuideScreen.IsForeground(handle) || (initial != IntPtr.Zero && handle != initial) ||
                !GameWindowDetector.TryGetClientArea(handle, out var area) || GuideScreen.Area(area).IsEmpty)
            {
                Status.Text = Word("Scan_NoGame");
                return;
            }
            if (!GuideScreen.OnOneMonitor(area))
            {
                Status.Text = Word("Scan_WatchUnavailable");
                return;
            }
            var found = new Dictionary<string, QuestGuide>();
            bool interrupted = false;
            bool engineLost = false;
            bool completedRead = false;
            using var end = CancellationTokenSource.CreateLinkedTokenSource(token);
            var indicator = new QuestWatchWindow(() => end.Cancel());
            var clock = new QuestWatch(Environment.TickCount64);
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            bool Active(long now)
            {
                if (!IsVisible || !SameGame(game) ||
                    !clock.Check(now, GuideScreen.IsForeground(handle))) return false;
                if (_window.Engine != SettingsWindow.EngineStatus.Ready)
                {
                    engineLost = true;
                    return false;
                }
                if (area.Contains(indicator.Bounds) && indicator.StopProbe()?.Invoke() == true &&
                    GameWindowDetector.TryGetClientArea(handle, out var current) && area == current) return true;
                interrupted = true;
                return false;
            }
            timer.Tick += (_, _) =>
            {
                long now = Environment.TickCount64;
                if (!Active(now)) { end.Cancel(); return; }
                Status.Text = indicator.Readout.Text = string.Format(Word("Scan_WatchTick"), clock.SecondsLeft(now), found.Count);
            };
            try
            {
                indicator.Readout.Text = string.Format(Word("Scan_WatchTick"), 45, 0);
                indicator.Show();
                indicator.Place(area);
                // Allow Windows to present the visible stop control before the very first capture.
                await Task.Delay(350, end.Token);
                indicator.Place(area);
                timer.Start();
                while (!end.IsCancellationRequested && Active(Environment.TickCount64))
                {
                    if (!clock.TryBeginRead(Environment.TickCount64))
                    {
                        await Task.Delay(250, end.Token);
                        continue;
                    }
                    var masks = _window.ScanMasks().Append(indicator.Bounds).ToArray();
                    var canStop = indicator.StopProbe();
                    var engine = _window.engine;
                    using var read = CancellationTokenSource.CreateLinkedTokenSource(end.Token);
                    read.CancelAfter(TimeSpan.FromSeconds(10));
                    var matches = await Task.Run(() => GuideScreen.Read(handle, game, engine, masks,
                        _catalog, _quests, read.Token, area, clock, canStop), read.Token);
                    read.Token.ThrowIfCancellationRequested();
                    if (matches == null) { interrupted = true; break; }
                    if (!Active(Environment.TickCount64)) break;
                    completedRead = true;
                    foreach (var guide in matches.Quests)
                        if (guide.MatchedStep.HasValue || !found.ContainsKey(guide.En)) found[guide.En] = guide;
                    clock.Finished(Environment.TickCount64);
                }
            }
            catch (OperationCanceledException) when (end.IsCancellationRequested) { }
            catch (Exception ex) when (found.Count > 0)
            {
                interrupted = true;
                if (ex is not OperationCanceledException)
                    Common.Logger.Log.Warn($"Quest watch interrupted ({ex.GetType().Name})");
            }
            finally
            {
                timer.Stop();
                indicator.Close();
            }
            // Switched off while watching: what was found so far is dropped, unlike after the watch's own Stop.
            if (!ReadingAllowed())
            {
                Status.Text = "";
                return;
            }
            if (engineLost && found.Count == 0)
            {
                Status.Text = Word("Scan_Loading");
                return;
            }
            if (!engineLost && !interrupted && !completedRead)
            {
                Status.Text = Word("Scan_Stopped");
                return;
            }
            ShowWatchResults(found.Values.ToList(), interrupted || engineLost);
        }

        internal void ShowWatchResults(IReadOnlyList<QuestGuide> matches, bool interrupted)
        {
            if (!ReadingAllowed()) return; // results of a read the switch has since stopped
            if (interrupted && matches.Count == 0)
            {
                Clear();
                Status.Text = Word("Scan_WatchUnavailable");
                return;
            }
            ShowQuests(matches);
            Status.Text = Word(interrupted ? "Scan_WatchInterrupted" : "Scan_WatchEnded") + " " + Status.Text;
        }

        internal void ShowCharacters(IEnumerable<CharacterListItem> rows, bool manual)
        {
            Clear();
            if (!OwnedRoster.TryRead(_catalog.Game, out var saved))
            {
                Status.Text = Word("Scan_SaveFail");
                return;
            }
            var duplicateNames = _items.GroupBy(i => i.Display).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
            _choices = rows.Select(item => new Choice(item, saved.Contains(item.Id), duplicateNames.Contains(item.Display))).ToArray();
            Choices.ItemsSource = _choices;
            Status.Text = Word(_choices.Length == 0 ? "Scan_None" : manual ? "Scan_Select" : "Scan_Choose");
            UpdateConfirm();
        }

        private void UpdateConfirm()
        {
            int count = _choices.Count(c => c.Selected && c.Available);
            Confirm.Visibility = _choices.Any(c => c.Available) ? Visibility.Visible : Visibility.Collapsed;
            Confirm.IsEnabled = count > 0;
            Confirm.Content = string.Format(Word("Scan_Confirm"), count);
        }

        private async void Confirm_Click(object sender, RoutedEventArgs e)
        {
            string game = _catalog.Game;
            var ids = _choices.Where(c => c.Selected && c.Available).Select(c => c.Item.Id).ToArray();
            if (ids.Length == 0 || !SameGame(game)) return;
            Confirm.IsEnabled = Actions.IsEnabled = Choices.IsEnabled = false;
            bool saved;
            try { saved = await Task.Run(() => OwnedRoster.AddRange(game, ids)); }
            catch (Exception ex)
            {
                Common.Logger.Log.Warn($"Roster save failed ({ex.GetType().Name})");
                saved = false;
            }
            Actions.IsEnabled = Choices.IsEnabled = true;
            if (!saved)
            {
                Status.Text = Word("Scan_SaveFail");
                UpdateConfirm();
                return;
            }
            Clear();
            Status.Text = Word("Scan_Saved");
            if (IsVisible && _window.IsActive) Back.Focus();
        }

        internal void ShowQuests(IReadOnlyList<QuestGuide> matches)
        {
            if (!ReadingAllowed()) return; // quest results come only from a read
            Clear();
            bool polish = Polish;
            Planner.Visibility = Visibility.Visible;
            Status.Text = Word(matches.Count > 0 ? "Scan_QuestChoice" : "Scan_NoneQuest");
            Guides.ItemsSource = matches.Select(q => new Link(
                q.Label(polish) +
                    (q.MatchedStep is int step ? " · " + string.Format(Word("Scan_Step"), step) : ""), q.Url(polish),
                q.Primogems.HasValue ? string.Format(Word("Scan_Reward"), q.Primogems.Value) : Word("Scan_Unknown"))).ToArray();
        }

        private void Planner_Click(object sender, RoutedEventArgs e) => _window.OpenUrl(Polish
            ? "https://kaption.one/pl/questy/genshin-impact/#primogems"
            : "https://kaption.one/quests/genshin-impact/#primogems");

        private void Quest_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { DataContext: Link link }) _window.OpenUrl(link.Url);
        }

        private sealed record Link(string Label, string Url, string Reward);

        private sealed class Choice(CharacterListItem item, bool owned, bool duplicate)
        {
            public CharacterListItem Item { get; } = item;
            public string Label { get; } = duplicate ? $"{item.Display} · {item.Id}" : item.Display;
            public bool Available => !owned;
            public bool Selected { get; set; }
            public Visibility Badge => owned ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
