using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using GI_Subtitles.Services.Characters;

namespace GI_Subtitles.Views
{
    /// <summary>The Teams drawer reads the local roster only when opened.</summary>
    public partial class TeamFinderView : UserControl
    {
        private const int PreviewRows = 3;
        private CharacterOverviewViewModel Vm => DataContext as CharacterOverviewViewModel;
        private Choice[] _options = Array.Empty<Choice>();
        private IReadOnlyList<TeamMatch> _matches = Array.Empty<TeamMatch>();
        private int _revision;
        private bool _refreshAgain;
        internal Task<bool> PendingWrite { get; private set; } = Task.FromResult(true);
        private string _writeGame;
        private bool _showAll;
        internal bool IsRefreshing { get; private set; }
        // Changed is synchronous on the writer thread. Other drawers should reload, the writer already does.
        [ThreadStatic] private static TeamFinderView _writer;
        [ThreadStatic] private static int _writerRevision;

        public event Action<int> TeamRequested;
        public event Action<string> GuideRequested;

        public TeamFinderView()
        {
            InitializeComponent();
            DataContextChanged += (_, _) => Prepare();
            Loaded += (_, _) =>
            {
                OwnedRoster.Changed += OnRosterChanged;
                if (Expand.IsChecked == true) Refresh();
            };
            Unloaded += (_, _) =>
            {
                OwnedRoster.Changed -= OnRosterChanged;
                _revision++;
                IsRefreshing = false;
            };
        }

        private void Prepare()
        {
            _revision++;
            // A rebind may briefly clear the context. Keep the chain across all characters,
            // but do not display a previous game's failed save in the new drawer.
            if (Vm?.Game is string game && !string.Equals(_writeGame, game, StringComparison.OrdinalIgnoreCase))
            {
                _writeGame = game;
                PendingWrite = ResetErrorAfter(PendingWrite);
            }
            _showAll = false;
            IsRefreshing = false;
            Expand.IsChecked = false;
            Panel.Visibility = Visibility.Collapsed;
            _options = Vm == null ? Array.Empty<Choice>() : TeamFinder.Options(Vm.Model).Select(m => new Choice(m)).ToArray();
            Expand.Visibility = _options.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            Choices.ItemsSource = null;
            Matches.ItemsSource = null;
            Tools.Visibility = More.Visibility = Summary.Visibility = Error.Visibility = Visibility.Collapsed;
        }

        private static async Task<bool> ResetErrorAfter(Task<bool> prior)
        {
            await prior.ConfigureAwait(false);
            return true;
        }

        private void OnRosterChanged(string game)
        {
            int? ownRevision = ReferenceEquals(_writer, this) ? _writerRevision : null;
            Dispatcher.InvokeAsync(() =>
            {
                if (ownRevision == _revision) return;
                if (!IsLoaded || Expand.IsChecked != true ||
                    !string.Equals(game, Vm?.Game, StringComparison.OrdinalIgnoreCase)) return;
                if (!IsRefreshing) Refresh();
                else _refreshAgain = true;
            });
        }

        internal void RestoreFrom(TeamFinderView previous)
        {
            if (previous == null || Vm == null || previous.Vm == null ||
                !string.Equals(Vm.Game, previous.Vm.Game, StringComparison.OrdinalIgnoreCase)) return;
            // Saves belong to the game's roster, while drawer state belongs to one character.
            PendingWrite = previous.PendingWrite;
            if (string.IsNullOrEmpty(Vm.Model.CharacterId) || Vm.Model.CharacterId != previous.Vm.Model.CharacterId) return;
            if (previous.Expand.IsChecked != true) return;
            Expand.IsChecked = true;
            _showAll = previous._showAll;
            Panel.Visibility = Visibility.Visible;
            Apply(previous._options.Where(x => x.Selected).Select(x => x.Id).ToArray());
        }

        private void Expand_Click(object sender, RoutedEventArgs e)
        {
            Panel.Visibility = Expand.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            if (Expand.IsChecked == true && !IsRefreshing) Refresh();
        }

        private void Choice_Click(object sender, RoutedEventArgs e)
        {
            if (sender is ToggleButton { DataContext: Choice choice })
            {
                string game = Vm.Game;
                bool selected = choice.Selected;
                choice.SetSelected(!selected);
                Refresh(() => selected ? OwnedRoster.Remove(game, choice.Id) : OwnedRoster.AddRange(game, new[] { choice.Id }));
            }
        }

        private void Clear_Click(object sender, RoutedEventArgs e) => ConfirmClear(true);
        private void Cancel_Click(object sender, RoutedEventArgs e) => ConfirmClear(false);

        private void ConfirmClear(bool show)
        {
            Clear.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
            Confirm.Visibility = Cancel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (show) Cancel.Focus();
        }

        private void Confirm_Click(object sender, RoutedEventArgs e)
        {
            string game = Vm.Game;
            var ids = _options.Where(o => o.Selected).Select(o => o.Id).ToArray();
            Refresh(() => OwnedRoster.RemoveRange(game, ids));
        }

        internal async void Refresh(Func<bool> save = null)
        {
            if (Vm == null) return;
            int request = ++_revision;
            string game = Vm.Game;
            bool clearing = Confirm.IsKeyboardFocused;
            ConfirmClear(false);
            if (clearing) Expand.Focus();
            _refreshAgain = false;
            // Keep the focused chip enabled while writing. WPF moves focus if its panel is disabled.
            // A read-only reload must not clear the last failed write. A new edit can retry.
            bool pending = save == null || IsRefreshing || !PendingWrite.IsCompleted;
            IsRefreshing = true;
            Tools.IsEnabled = false;
            // Serialize chip changes in click order, even when the previous view unloaded mid-save.
            var previous = PendingWrite;
            PendingWrite = Task.Run(async () =>
            {
                bool ok = await previous;
                _writer = this;
                _writerRevision = request;
                try { return (save == null || save()) && (!pending || ok); }
                finally { _writer = null; }
            });
            var writes = PendingWrite;
            var result = await Task.Run(async () =>
            {
                bool saved = await writes;
                bool read = OwnedRoster.TryRead(game, out var ids);
                return (saved, read, ids);
            });
            if (request != _revision) return;
            IsRefreshing = false;
            Tools.IsEnabled = true;
            Error.Visibility = result.read && result.saved ? Visibility.Collapsed : Visibility.Visible;
            Error.SetResourceReference(TextBlock.TextProperty, result.read ? "Char_Finder_SaveError" : "Char_Finder_ReadError");
            Choices.IsEnabled = result.read;
            Apply(result.ids);
            if (_refreshAgain && Expand.IsChecked == true) Refresh();
        }

        internal void Apply(IReadOnlyCollection<string> ids)
        {
            foreach (var choice in _options) choice.SetSelected(ids.Contains(choice.Id));
            Choices.ItemsSource = _options;
            _matches = TeamFinder.Match(Vm.Model, ids);
            Tools.Visibility = Summary.Visibility = _matches.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            Summary.SetResourceReference(TextBlock.TextProperty, _matches.Any(m => m.Complete) ? "Char_Finder_Ready" : "Char_Finder_Closest");
            Matches.ItemsSource = _showAll ? _matches : _matches.Take(PreviewRows);
            More.Visibility = !_showAll && _matches.Count > PreviewRows ? Visibility.Visible : Visibility.Collapsed;
        }

        private void More_Click(object sender, RoutedEventArgs e)
        {
            _showAll = true;
            More.Visibility = Visibility.Collapsed;
            Matches.ItemsSource = _matches;
            Matches.UpdateLayout();
            if (Matches.ItemContainerGenerator.ContainerFromIndex(PreviewRows) is FrameworkElement row)
                row.MoveFocus(new System.Windows.Input.TraversalRequest(System.Windows.Input.FocusNavigationDirection.First));
        }

        private void Team_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { DataContext: TeamMatch match }) TeamRequested?.Invoke(match.Index);
        }

        private void Guide_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrEmpty(Vm?.TeamUrl)) GuideRequested?.Invoke(Vm.TeamUrl);
        }

        private sealed class Choice(OverviewTeamMember member) : INotifyPropertyChanged
        {
            public string Id => member.Id;
            public string Name => member.Name;
            public string Initial => CharacterOverviewViewModel.InitialOf(member.Name);
            public string Icon => member.IconPath;
            public bool Selected { get; private set; }
            public event PropertyChangedEventHandler PropertyChanged;

            public void SetSelected(bool selected)
            {
                Selected = selected;
                // Notify even on failure to restore the previous check mark.
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Selected)));
            }
        }
    }
}
