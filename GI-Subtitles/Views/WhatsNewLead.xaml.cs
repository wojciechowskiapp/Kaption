using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GI_Subtitles.Services.Notices.WhatsNew;
using GI_Subtitles.Views.Shell;

namespace GI_Subtitles.Views
{
    public partial class WhatsNewLead : UserControl
    {
        public sealed class RowModel : INotifyPropertyChanged
        {
            // The shape of the news pictures in Assets/Games/news.
            private static readonly ImageSource PictureRoom = (ImageSource)new DrawingImage(
                new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 1000, 523)))).GetAsFrozen();

            private bool _done, _first, _switchOn;
            private ImageSource _picture;

            public RowModel(WhatsNewRow row, Geometry icon, bool list, bool first, Func<string, string, string> l)
            {
                Row = row;
                Icon = icon;
                List = list;
                _first = first;
                _picture = row.Entry.Picture == null ? null : PictureRoom;
                _switchOn = row.FeatureOn;
                // After a language change, show the saved result
                // even if the change event already fired.
                _done = !list && row.Entry.Action == WhatsNewActions.StartWithWindowsOff && row.HasSwitch &&!row.FeatureOn && !string.IsNullOrEmpty(row.Done);
                TurnOnName = l("WhatsNew_TurnOn", "Turn on") + ": " + row.Title;
                NotNowName = l("WhatsNew_NotNow", "Not now") + ": " + row.Title;
                NeverName = l("WhatsNew_Never", "Don't ask again") + ": " + row.Title;
            }

            public WhatsNewRow Row { get; }
            public Geometry Icon { get; }
            public bool List { get; }
            public bool First
            {
                get => _first;
                set
                {
                    _first = value;
                    Changed(nameof(RuleVisibility));
                }
            }
            /// <summary>The scene of the leading news. An empty one of the same shape keeps its place until it is read.</summary>
            public ImageSource Picture
            {
                get => _picture;
                set
                {
                    _picture = value;
                    Changed(nameof(Picture), nameof(PictureVisibility), nameof(PictureColumn), nameof(IconVisibility), nameof(TitleSize));
                }
            }

            public Visibility PictureVisibility => Picture != null ? Visibility.Visible : Visibility.Collapsed;
            public Visibility IconVisibility => Picture == null ? Visibility.Visible : Visibility.Collapsed;
            public GridLength PictureColumn => Picture != null ? new GridLength(1.2, GridUnitType.Star) : new GridLength(0);
            public double TitleSize => Picture != null ? 20 : 13;

            public string Title => Row.Title;
            public string Body => Row.Body;
            public string Done => Row.Done;
            public string ActionLabel => Row.ActionLabel;
            public string TurnOnName { get; }
            public string NotNowName { get; }
            public string NeverName { get; }

            public bool IsDone
            {
                get => _done;
                set
                {
                    if (_done == value) return;
                    _done = value;
                    Changed(nameof(IsDone), nameof(AskVisibility), nameof(DoneVisibility), nameof(OffVisibility), nameof(BodyVisibility));
                }
            }

            public bool SwitchOn
            {
                get => _switchOn;
                set
                {
                    if (_switchOn == value) return;
                    _switchOn = value;
                    Changed(nameof(SwitchOn));
                }
            }

            public Visibility RuleVisibility => First ? Visibility.Collapsed : Visibility.Visible;
            public Visibility AskVisibility => !List && Row.IsAsk && !IsDone ? Visibility.Visible : Visibility.Collapsed;
            public Visibility DoneVisibility => !List && IsDone && !string.IsNullOrEmpty(Done) ? Visibility.Visible : Visibility.Collapsed;
            public bool IsOffAction => Row.Entry.Action == WhatsNewActions.StartWithWindowsOff;
            public Visibility ActionVisibility => !string.IsNullOrEmpty(ActionLabel) && !IsOffAction ? Visibility.Visible : Visibility.Collapsed;
            public Visibility OffVisibility => !List && IsOffAction && !IsDone && !string.IsNullOrEmpty(ActionLabel) ? Visibility.Visible : Visibility.Collapsed;
            public Visibility BodyVisibility => !List && IsOffAction && IsDone ? Visibility.Collapsed : Visibility.Visible;
            public string OffName => ActionLabel + ": " + Title;
            public Visibility SwitchVisibility => List && Row.HasSwitch ? Visibility.Visible : Visibility.Collapsed;

            public event PropertyChangedEventHandler PropertyChanged;

            private void Changed(params string[] names)
            {
                foreach (string n in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
            }
        }

        private readonly ObservableCollection<RowModel> _rows = new();

        public event Action<WhatsNewRow> TurnOnRequested;
        public event Action<WhatsNewRow> NotNowRequested;
        public event Action<WhatsNewRow> NeverRequested;
        public event Action<WhatsNewRow> ActionRequested;
        public event Action<WhatsNewRow, bool> SwitchRequested;
        public event Action CloseRequested;
        public event Action ListRequested;
        public event Action Emptied;

        public WhatsNewLead()
        {
            InitializeComponent();
            Rows.ItemsSource = _rows;
        }

        public bool IsList { get; private set; }

        public IReadOnlyList<RowModel> Shown => _rows;

        /// <param name="also">Titles of the same release that found no room on the card.</param>
        public void Apply(IReadOnlyList<WhatsNewRow> rows, bool list, Func<string, string, string> l, IReadOnlyList<string> also = null)
        {
            IsList = list;
            _rows.Clear();
            if (rows == null || rows.Count == 0)
            {
                Visibility = Visibility.Collapsed;
                return;
            }
            l ??= (_, fallback) => fallback;
            for (int i = 0; i < rows.Count; i++) _rows.Add(new RowModel(rows[i], IconOf(rows[i].Entry.Icon), list, i == 0, l));
            foreach (RowModel row in _rows) ShowPicture(row);
            Also.ItemsSource = also;
            AlsoPart.Visibility = also is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
            Heading.Text = list ? l("WhatsNew_List_Eyebrow", "What's new in Kaption") : l("WhatsNew_Eyebrow", "New in Kaption");
            string close = list ? l("WhatsNew_Close", "Close") : l("WhatsNew_GotIt", "Got it");
            DoneButton.Content = close;
            // In the list the player is already where the footer points to.
            FooterHint.Visibility = list ? Visibility.Hidden : Visibility.Visible;
            Visibility = Visibility.Visible;
        }

        private static async void ShowPicture(RowModel row)
        {
            if (row.Row.Entry.Picture is { } name) row.Picture = await AmbienceArt.LoadAsync(name);
        }

        internal bool IsInView(Predicate<WhatsNewRow> which, ScrollViewer page)
        {
            int at = _rows.ToList().FindIndex(r => which(r.Row));
            if (at < 0 || Rows.ItemContainerGenerator.ContainerFromIndex(at) is not FrameworkElement row || !row.IsVisible || row.ActualHeight <= 0) return false;
            double top = row.TransformToAncestor(page).Transform(new Point()).Y;
            return top >= 0 && top + row.ActualHeight <= page.ViewportHeight;
        }

        public void MarkDone(WhatsNewRow row)
        {
            RowModel model = _rows.FirstOrDefault(r => ReferenceEquals(r.Row, row));
            if (model == null) return;
            if (string.IsNullOrEmpty(model.Done)) Remove(row);
            else model.IsDone = true;
        }

        public void Remove(WhatsNewRow row)
        {
            RowModel model = _rows.FirstOrDefault(r => ReferenceEquals(r.Row, row));
            if (model == null) return;
            int at = _rows.IndexOf(model);
            _rows.RemoveAt(at);
            if (at == 0 && _rows.Count > 0 && !_rows[0].First)
                _rows[0].First = true;
            if (_rows.Count == 0)
            {
                Visibility = Visibility.Collapsed;
                Emptied?.Invoke();
            }
        }

        public void SetSwitch(WhatsNewRow row, bool on)
        {
            RowModel model = _rows.FirstOrDefault(r => ReferenceEquals(r.Row, row));
            if (model != null) model.SwitchOn = on;
        }

        // The feature may have been disabled in Settings,
        // the tray or setup while this card was open.
        public void SyncDoneRows(Func<string, bool> featureOn)
        {
            if (featureOn == null) return;
            foreach (RowModel model in _rows)
                if (model.IsOffAction && !model.List && model.Row.HasSwitch && !string.IsNullOrEmpty(model.Done))
                    model.IsDone = !featureOn(model.Row.Entry.Feature);
        }

        public void SyncSwitches(Func<string, bool> featureOn)
        {
            if (featureOn == null) return;
            foreach (RowModel model in _rows)
                if (model.Row.HasSwitch) model.SwitchOn = featureOn(model.Row.Entry.Feature);
        }

        private Geometry IconOf(string name) => TryFindResource(name switch
        {
            "hourglass" => "WnHourglass",
            "calendar" => "WnCalendar",
            "power" => "WnPower",
            "record" => "WnRecord",
            "frame" => "WnFrame",
            "keys" => "WnKeys",
            _ => "WnSpark",
        }) as Geometry;

        private static RowModel ModelOf(object sender) => (sender as FrameworkElement)?.DataContext as RowModel;

        private void TurnOn_Click(object sender, RoutedEventArgs e)
        {
            if (ModelOf(sender) is RowModel m) TurnOnRequested?.Invoke(m.Row);
        }

        private void NotNow_Click(object sender, RoutedEventArgs e)
        {
            if (ModelOf(sender) is RowModel m) NotNowRequested?.Invoke(m.Row);
        }

        private void Never_Click(object sender, RoutedEventArgs e)
        {
            if (ModelOf(sender) is RowModel m) NeverRequested?.Invoke(m.Row);
        }

        private void Action_Click(object sender, RoutedEventArgs e)
        {
            if (ModelOf(sender) is RowModel m) ActionRequested?.Invoke(m.Row);
        }

        // Screen reader toggles can skip Click.
        // Compare against the one-way binding to distinguish input from a redraw.
        private void Switch_Changed(object sender, RoutedEventArgs e)
        {
            if (sender is not CheckBox box || ModelOf(sender) is not RowModel m) return;
            bool wanted = box.IsChecked == true;
            if (wanted == m.SwitchOn) return;
            // Shown as it really is until the host says the setting took.
            // SetCurrentValue keeps the binding.
            box.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, m.SwitchOn);
            SwitchRequested?.Invoke(m.Row, wanted);
        }

        private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

        private void List_Click(object sender, RoutedEventArgs e) => ListRequested?.Invoke();
    }
}
