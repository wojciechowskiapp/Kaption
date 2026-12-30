using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using GI_Subtitles.Views.Shell;

namespace GI_Subtitles.Views
{
    public partial class StartCharacters : UserControl
    {
        // Show fewer portraits in narrow windows to preserve a single row.
        internal const int Most = 8;
        private const double FaceWidth = 100;

        private IReadOnlyList<CharacterListItem> _items = Array.Empty<CharacterListItem>();

        public StartCharacters()
        {
            InitializeComponent();
            SizeChanged += (_, _) => Fit();
        }

        // A null character ID opens the full page.
        internal event Action<string> Open;

        internal void Show(IReadOnlyList<CharacterListItem> items)
        {
            _items = items ?? Array.Empty<CharacterListItem>();
            KeepKeyboard();
            Cover.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            All.Visibility = Faces.Visibility = _items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            Fit();
        }

        /// <summary>
        /// New portraits are new buttons, so the one that had the keyboard may go. It moves to the same character's new
        /// button, or to the one that leads to the whole page, unless the player has gone elsewhere meanwhile.
        /// </summary>
        private void KeepKeyboard()
        {
            if (!IsKeyboardFocusWithin) return;
            string id = (Keyboard.FocusedElement as FrameworkElement)?.Tag as string;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (!KeyboardPlace.IsLost(this)) return;
                (ButtonOf(Faces, id) ?? (All.IsVisible ? All : Cover)).Focus();
            }));
        }

        private static Button ButtonOf(DependencyObject at, string id)
        {
            for (int i = 0; id != null && i < VisualTreeHelper.GetChildrenCount(at); i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(at, i);
                if (child is Button button && button.Tag as string == id) return button;
                if (ButtonOf(child, id) is { } deeper) return deeper;
            }
            return null;
        }

        private void Fit()
        {
            int fit = ActualWidth > 0 ? Math.Clamp((int)(ActualWidth / FaceWidth), 3, Most) : Most;
            var shown = _items.Take(fit).ToList();
            if (Faces.ItemsSource is IEnumerable<CharacterListItem> now && now.SequenceEqual(shown)) return;
            KeepKeyboard();
            Faces.ItemsSource = shown;
        }

        private void All_Click(object sender, RoutedEventArgs e) => Open?.Invoke(null);

        private void Face_Click(object sender, RoutedEventArgs e) => Open?.Invoke((sender as FrameworkElement)?.Tag as string);
    }
}
