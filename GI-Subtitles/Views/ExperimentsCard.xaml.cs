using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Experiments;
using GI_Subtitles.Services.Games;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    /// <summary>
    /// Help › Experiments: every experiment of this build for the selected game, each with its own switch. The switches
    /// are <see cref="ExperimentSwitches"/>; a switch-on the player never confirmed shows the row's question first, and
    /// only "Turn on" sets it. The host calls <see cref="Refresh"/> when the page shows, the game or the language changes.
    /// </summary>
    public partial class ExperimentsCard : UserControl
    {
        /// <summary>One row with the state its template shows.</summary>
        public sealed class RowModel : INotifyPropertyChanged
        {
            private bool _switchOn, _asking;

            public RowModel(ExperimentRow row, Geometry icon, bool first, bool on, Func<string, string, string> l)
            {
                Row = row;
                Icon = icon;
                First = first;
                _switchOn = on;
                TurnOnName = l("WhatsNew_TurnOn", "Turn on") + ": " + row.Title;
                NotNowName = l("WhatsNew_NotNow", "Not now") + ": " + row.Title;
            }

            public ExperimentRow Row { get; }
            public Geometry Icon { get; }
            public bool First { get; }
            public string Title => Row.Title;
            public string Sentence => Row.Sentence;
            public string Ask => Row.Ask;
            public string TurnOnName { get; }
            public string NotNowName { get; }
            public Visibility RuleVisibility => First ? Visibility.Collapsed : Visibility.Visible;
            public Visibility AskVisibility => _asking ? Visibility.Visible : Visibility.Collapsed;

            public bool SwitchOn
            {
                get => _switchOn;
                set { if (_switchOn != value) { _switchOn = value; Changed(nameof(SwitchOn)); } }
            }

            /// <summary>The question of a first switch-on is open under the row.</summary>
            public bool Asking
            {
                get => _asking;
                set { if (_asking != value) { _asking = value; Changed(nameof(Asking), nameof(AskVisibility)); } }
            }

            public event PropertyChangedEventHandler PropertyChanged;

            private void Changed(params string[] names)
            {
                foreach (string n in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
            }
        }

        private readonly ObservableCollection<RowModel> _rows = new();

        public ExperimentsCard()
        {
            InitializeComponent();
            Rows.ItemsSource = _rows;
        }

        /// <summary>The selected game, whose manifest may hold experimental readers (tests set their own).</summary>
        internal Func<GameManifest> GameSource { get; set; } = () => GameRegistry.Current.Find(Config.Get("Game", "Genshin"));

        public IReadOnlyList<RowModel> Shown => _rows;

        /// <summary>Draws the rows again from the switches; an open question stays open for a row that is still there.</summary>
        public void Refresh()
        {
            var asking = _rows.Where(r => r.Asking).Select(r => r.Row.Id).ToHashSet(StringComparer.Ordinal);
            IReadOnlyList<ExperimentRow> rows = ExperimentSwitches.Rows(GameSource(), L);
            _rows.Clear();
            for (int i = 0; i < rows.Count; i++)
            {
                bool on = ExperimentSwitches.IsOn(rows[i].Id);
                _rows.Add(new RowModel(rows[i], IconOf(rows[i].Icon), i == 0, on, L) { Asking = !on && asking.Contains(rows[i].Id) });
            }
            Visibility = _rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private string L(string key, string fallback) => TryFindResource(key) as string ?? fallback;

        private Geometry IconOf(string name) => TryFindResource(name == "screen" ? "ExScreen" : "ExSpark") as Geometry;

        private static RowModel ModelOf(object sender) => (sender as FrameworkElement)?.DataContext as RowModel;

        // The binding is one way: the switch shows what is true. A flip away from that is the player's (a click, the space
        // bar, a screen reader's Toggle); a change that agrees with the row is the binding drawing it.
        private void Switch_Changed(object sender, RoutedEventArgs e)
        {
            if (sender is not CheckBox box || ModelOf(sender) is not RowModel m) return;
            bool wanted = box.IsChecked == true;
            if (wanted == m.SwitchOn) return;
            box.SetCurrentValue(ToggleButton.IsCheckedProperty, m.SwitchOn);
            Flip(m, wanted);
            if (m.Asking) FocusAnswer(box);
        }

        // The question opened: the keyboard goes to "Turn on" once it is laid out, so Space or Enter answers it.
        private void FocusAnswer(CheckBox box) => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (box.Parent is Grid row && Answers(row).FirstOrDefault() is { IsVisible: true } turnOn) turnOn.Focus();
        }), System.Windows.Threading.DispatcherPriority.Loaded);

        private static IEnumerable<Button> Answers(DependencyObject root)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is Button button) yield return button;
                foreach (var nested in Answers(child)) yield return nested;
            }
        }

        internal void Flip(RowModel m, bool wanted)
        {
            if (wanted && !ExperimentSwitches.HasAgreed(m.Row.Id))
            {
                m.Asking = true; // nothing is on until "Turn on"
                return;
            }
            m.Asking = false;
            Set(m, wanted);
        }

        private void TurnOn_Click(object sender, RoutedEventArgs e)
        {
            if (ModelOf(sender) is not RowModel m) return;
            ExperimentSwitches.Agree(m.Row.Id);
            FocusSwitch(sender);
            m.Asking = false;
            Set(m, true);
        }

        private void NotNow_Click(object sender, RoutedEventArgs e)
        {
            if (ModelOf(sender) is not RowModel m) return;
            FocusSwitch(sender);
            m.Asking = false;
        }

        // The question closes under the keyboard: the focus goes back to the row's own switch, never to the window.
        private static void FocusSwitch(object sender)
        {
            for (var d = sender as DependencyObject; d != null; d = VisualTreeHelper.GetParent(d))
                if (d is Grid grid && grid.Children.OfType<CheckBox>().FirstOrDefault() is { } box)
                {
                    box.Focus();
                    return;
                }
        }
        private static void Set(RowModel m, bool on)
        {
            ExperimentSwitches.SetOn(m.Row.Id, on);
            m.SwitchOn = ExperimentSwitches.IsOn(m.Row.Id);
            Logger.Log.Info($"Experiments: {m.Row.Id} turned {(m.SwitchOn ? "on" : "off")} in Help.");
        }
    }
}
