using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Core.Input;
using GI_Subtitles.Services.Community;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    public partial class SettingsWindow
    {
        private TranslationLayers _myFixesLayers;
        private string _myFixesCombo;
        private bool _myFixesComboStale = true;
        private int _myFixesRefresh;
        private IReadOnlyList<MyFixRow> _myFixesRows = [];

        internal sealed class MyFixRow(UserFix fix)
        {
            public string Key { get; } = fix.En;
            public string Text { get; } = OneLine(fix.Text);
            public string English { get; } = OneLine(fix.En);
            public bool Expanded { get; set; }

            // Fold once on the refresh worker. Deletion always uses the untouched Key.
            private readonly string _original = SearchText(fix.En);
            private readonly string _translation = SearchText(fix.Text);
            public bool Matches(string query) =>
                _original.Contains(query, StringComparison.Ordinal) || _translation.Contains(query, StringComparison.Ordinal);
        }

        internal static IReadOnlyList<MyFixRow> MyFixRows(IEnumerable<UserFix> fixes) =>
            (fixes ?? Enumerable.Empty<UserFix>())
                .Select(f => new MyFixRow(f))
                .ToList();

        private static string OneLine(string s) => (s ?? "").Replace("\r\n", " ").Replace('\n', ' ');

        private static string SearchText(string value) =>
            FoldForSearch(string.Join(" ", (value ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries)));

        private void MyFixesCard_Loaded(object sender, RoutedEventArgs e)
        {
            // Refresh the shortcut once per visit because it can change on another page.
            _myFixesComboStale = true;
            BindMyFixes(refresh: true);
        }

        private void RebindMyFixes()
        {
            if (_myFixesLayers != null) BindMyFixes(refresh: false);
        }

        private void BindMyFixes(bool refresh)
        {
            try
            {
                var layers = TranslationLayerRegistry.For(Config.Get("Game", Game) ?? "Genshin", Config.Get("Output", OutputLanguage) ?? "PL");
                if (!ReferenceEquals(layers, _myFixesLayers))
                {
                    DetachMyFixes();
                    _myFixesLayers = layers;
                    layers.Changed += OnMyFixesChanged;
                    SuggestionSubmitter.Shared.QueueChanged += OnMyFixesChanged;
                    // The previous pair's rows must not stay clickable while these load.
                    _myFixesRows = [];
                    MyFixesList.ItemsSource = null;
                    MyFixesList.Visibility = MyFixesEmpty.Visibility = MyFixesPending.Visibility = Visibility.Collapsed;
                    MyFixesSearchBar.Visibility = Visibility.Collapsed;
                    MyFixesSearch.Clear();
                    refresh = true;
                }
                if (refresh) RefreshMyFixes();
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"My fixes: list not shown: {ex.Message}");
            }
        }

        private void MyFixesCard_Unloaded(object sender, RoutedEventArgs e) => DetachMyFixes();

        private void DetachMyFixes()
        {
            if (_myFixesLayers == null) return;
            _myFixesLayers.Changed -= OnMyFixesChanged;
            SuggestionSubmitter.Shared.QueueChanged -= OnMyFixesChanged;
            _myFixesLayers = null;
        }

        // Saves can finish on a worker. BeginInvoke tolerates dispatcher shutdown.
        private void OnMyFixesChanged(object sender, EventArgs e) =>
            Dispatcher.BeginInvoke(new Action(RefreshMyFixes));

        // Read queue and shortcut files on a worker and publish only the newest refresh.
        private async void RefreshMyFixes()
        {
            var layers = _myFixesLayers;
            if (layers == null || MyFixesList == null) return;
            int refresh = ++_myFixesRefresh;
            bool readCombo = _myFixesComboStale;
            IReadOnlyList<MyFixRow> rows;
            int pending;
            string combo;
            try
            {
                (rows, pending, combo) = await Task.Run(() =>
                {
                    layers.EnsureLoaded(); // Settings can open before the overlay ever read the fixes
                    return (MyFixRows(layers.UserFixes),
                        SuggestionSubmitter.Shared.Queue.CountFor(layers.WireGame, layers.Lang, SuggestionSubmitter.Shared.Author),
                        readCombo ? HotkeySettingsManager.DescribeBinding(HotkeySettingsManager.FixLineHotkeyId) : null);
                });
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"My fixes: list not refreshed: {ex.Message}");
                return;
            }
            if (refresh != _myFixesRefresh || !ReferenceEquals(layers, _myFixesLayers)) return;
            if (readCombo)
            {
                _myFixesCombo = combo;
                _myFixesComboStale = false;
            }
            _myFixesRows = rows;
            MyFixesSearchBar.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (rows.Count == 0) MyFixesSearch.Clear();
            FilterMyFixes();
            MyFixesPending.Visibility = pending > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (pending > 0)
                MyFixesPending.Text = FormatOr(L("fix_Mine_Pending", "Waiting to be sent: {0}"), pending.ToString());
        }

        private void FilterMyFixes()
        {
            string query = SearchText(MyFixesSearch.Text);
            IReadOnlyList<MyFixRow> matches = query.Length == 0 ? _myFixesRows : _myFixesRows.Where(r => r.Matches(query)).ToList();
            MyFixesList.ItemsSource = matches;
            MyFixesList.Visibility = matches.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            MyFixesEmpty.Visibility = matches.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
            if (matches.Count > 0) return;
            if (_myFixesRows.Count > 0)
            {
                MyFixesEmpty.SetResourceReference(TextBlock.TextProperty, "fix_Mine_NoMatch");
                return;
            }
            MyFixesEmpty.Text = _myFixesCombo == null
                ? L("fix_Mine_Empty_Tray", "No fixes yet. When a subtitle reads wrong, right-click the Kaption icon by the clock and pick Fix the last subtitle.")
                : FormatOr(L("fix_Mine_Empty", "No fixes yet. When a subtitle reads wrong, press {0} and write your version."), _myFixesCombo);
        }

        private void MyFixesSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            bool empty = MyFixesSearch.Text.Length == 0;
            MyFixesPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            MyFixesClear.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            if (_myFixesRows.Count > 0) FilterMyFixes();
        }

        private void MyFixesClear_Click(object sender, RoutedEventArgs e)
        {
            MyFixesSearch.Clear();
            MyFixesSearch.Focus();
        }

        private void MyFixesSearch_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape || MyFixesSearch.Text.Length == 0) return;
            MyFixesSearch.Clear();
            e.Handled = true;
        }

        // The stack measures the unabridged text even when the preview is showing.
        private void MyFixOriginal_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (sender is TextBlock text)
                text.Tag = e.NewSize.Height > 2 * text.LineHeight + 0.5;
        }

        private async void MyFixDelete_Click(object sender, RoutedEventArgs e)
        {
            var layers = _myFixesLayers;
            if (!(sender is FrameworkElement button) || !(button.Tag is string key) || layers == null) return;
            button.IsEnabled = false;
            try
            {
                await Task.Run(() => SuggestionSubmitter.RemoveFix(layers, SuggestionSubmitter.Shared, key));
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"My fixes: a fix was not removed: {ex.Message}");
                button.IsEnabled = true;
                ModernDialog.Warn(owner: this, title: L("fix_Mine_Title", "My fixes"),
                    body: L("fix_Error_Delete", "Couldn't remove the fix. Try again."));
                return;
            }
            RefreshMyFixes();
        }

        private static string FormatOr(string template, string arg) => SuggestFixWindow.FormatOr(template, arg);
    }
}
