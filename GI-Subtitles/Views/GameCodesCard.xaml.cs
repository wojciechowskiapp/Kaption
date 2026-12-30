using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using GI_Subtitles.Services.Codes;
using GI_Subtitles.Views.Shell;
using GI_Subtitles.Services.Usage;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    // Confirm copying on the button alone, without a sound or notification.
    public partial class GameCodesCard : UserControl
    {
        public static readonly TimeSpan CopiedFor = TimeSpan.FromSeconds(2);
        // Another application can hold the clipboard lock (CLIPBRD_E_CANT_OPEN).
        public const int ClipboardAttempts = 4;
        public static readonly TimeSpan ClipboardRetryDelay = TimeSpan.FromMilliseconds(60);
        private const string CopiedTag = "copied";

        private string _allCodesUrl;

        public event Action<string> OpenUrl;
        public event Action<bool> FoldChanged;

        public const string CopyPart = "copy", RedeemPart = "redeem";

        private Button _focusButton;
        private string _focusCode, _focusPart;
        public Func<UIElement, bool> FocusControl { get; set; } = control => control.Focus();

        public GameCodesCard()
        {
            InitializeComponent();
            Rows.AddHandler(Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(Rows_GotKeyboardFocus), true);
            Rows.AddHandler(Keyboard.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(Rows_LostKeyboardFocus), true);
        }

        private void Rows_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (e.NewFocus is Button button && button.DataContext is CodeRowView row)
            {
                _focusButton = button;
                _focusCode = row.Code;
                _focusPart = button.Name;
            }
        }

        // Forget focus only when the player moves away. WPF also drops focus when rows move.
        private void Rows_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (e.NewFocus != null && !(e.NewFocus is System.Windows.Media.Visual to && Rows.IsAncestorOf(to))) ForgetFocus();
        }

        private void ForgetFocus()
        {
            _focusButton = null;
            _focusCode = _focusPart = null;
        }

        public CodesCardView Current { get; private set; }

        public static CodeDateWords DateWords(Func<string, string, string> L)
        {
            CodeDateWords en = CodeDateWords.English;
            return L == null ? en : new CodeDateWords(L("codes_Added", en.Added), L("codes_Listed", en.Listed), L("codes_Until", en.Until),
                L("codes_NoEnd", en.NoEnd), L("codes_EndsIn", en.EndsIn), L("codes_Days", en.Days));
        }

        public bool IsFolded => FoldToggle.IsChecked != true;

        public void Apply(CodesCardView view, bool folded, Func<string, string, string> L, CultureInfo culture)
        {
            Current = view;
            if (view == null || !view.Visible)
            {
                Visibility = Visibility.Collapsed;
                Rows.ItemsSource = null;
                return;
            }
            culture ??= CultureInfo.CurrentUICulture;
            TitleRun.Text = string.Format(culture, L("codes_Title", "{0} codes"), view.GameName);
            CountRun.Text = "  ·  " + Plural.Format(L("codes_Count", "{0} active|{0} active|{0} active"), view.ActiveCount, culture);
            ShowRows(view.Rows);
            _allCodesUrl = view.AllCodesUrl;
            AllCodesButton.Visibility = string.IsNullOrEmpty(view.AllCodesUrl) ? Visibility.Collapsed : Visibility.Visible;
            AllCodesButton.Content = view.MoreCount > 0
                ? string.Format(culture, L("codes_All_More", "All codes (+{0})"), view.MoreCount)
                : L("codes_All", "All codes");
            AllCodesButton.ToolTip = view.AllCodesUrl;

            if (view.InGamePath is { Count: > 0 } path)
            {
                string steps = string.Join(" › ", path);
                InGameHint.Text = view.InGameUnlock == null
                    ? string.Format(culture, L("codes_InGame", "Enter it in the game: {0}."), steps)
                    : string.Format(culture, L("codes_InGame_Unlock", "Enter it in the game: {0} (unlocks at {1})."), steps, view.InGameUnlock);
                InGameHint.Visibility = Visibility.Visible;
            }
            else
            {
                InGameHint.Visibility = Visibility.Collapsed;
            }
            SetFolded(folded, L);
            Visibility = Visibility.Visible;
        }

        // Update countdowns in place to preserve keyboard focus
        // and the temporary copy confirmation.
        private void ShowRows(IReadOnlyList<CodesCardRow> rows)
        {
            if (Rows.ItemsSource is not ObservableCollection<CodeRowView> shown)
            {
                ForgetFocus();
                Rows.ItemsSource = new ObservableCollection<CodeRowView>(rows.Select(r => new CodeRowView(r)));
                return;
            }
            string focusCode = _focusCode, focusPart = _focusPart;
            bool reshaped = false;
            for (int i = 0; i < rows.Count; i++)
            {
                int at = -1;
                for (int j = i; j < shown.Count && at < 0; j++) if (shown[j].Code == rows[i].Code) at = j;
                if (at < 0) { shown.Insert(i, new CodeRowView(rows[i])); reshaped = true; continue; }
                if (at != i) { shown.Move(at, i); reshaped = true; }
                shown[i].Update(rows[i]);
            }
            while (shown.Count > rows.Count) { shown.RemoveAt(shown.Count - 1); reshaped = true; }
            if (reshaped && focusCode != null) RestoreFocus(shown, focusCode, focusPart);
        }

        // Restore focus by code and action.
        // If the code expired, prefer the first Copy button, then All codes.
        private void RestoreFocus(ObservableCollection<CodeRowView> shown, string code, string part)
        {
            if (_focusButton is { IsKeyboardFocused: true } && Rows.IsAncestorOf(_focusButton)) return;
            Rows.UpdateLayout();   // a moved row's controls are made again here
            CodeRowView same = shown.FirstOrDefault(r => r.Code == code);
            CodeRowView target = same ?? shown.FirstOrDefault();
            Button button = target == null ? null : (same != null ? RowButton(target, part) : null) ?? RowButton(target, CopyPart);
            UIElement to = (UIElement)button ?? AllCodesButton;
            if (to == null || !FocusControl(to)) return;
            if (button != null) { _focusButton = button; _focusCode = target.Code; _focusPart = button.Name; }
            else ForgetFocus();
        }

        public Button RowButton(CodeRowView row, string part)
        {
            if (Rows.ItemContainerGenerator.ContainerFromItem(row) is not ContentPresenter host) return null;
            host.ApplyTemplate();
            return host.ContentTemplate?.FindName(part, host) is Button { Visibility: Visibility.Visible } button ? button : null;
        }

        private void SetFolded(bool folded, Func<string, string, string> L)
        {
            FoldToggle.IsChecked = !folded;
            Body.Visibility = folded ? Visibility.Collapsed : Visibility.Visible;
            string tip = folded ? L("codes_Unfold", "Show codes") : L("codes_Fold", "Hide codes");
            FoldToggle.ToolTip = tip;
            AutomationProperties.SetName(FoldToggle, tip);
        }

        private string Text(string key, string fallback) => TryFindResource(key) as string ?? fallback;

        private void FoldToggle_Click(object sender, RoutedEventArgs e)
        {
            bool folded = FoldToggle.IsChecked != true;
            SetFolded(folded, Text);
            FoldChanged?.Invoke(folded);
            if (!folded) UsageCounters.Default.Add(UsageItems.CodesOpen);
        }

        private void AllCodes_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(_allCodesUrl)) return;
            OpenUrl?.Invoke(_allCodesUrl);
            UsageCounters.Default.Add(UsageItems.CodesOpen);
        }

        private void Redeem_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as Button)?.CommandParameter is not string url || !url.StartsWith("https://", StringComparison.Ordinal)) return;
            OpenUrl?.Invoke(url);
            UsageCounters.Default.Add(UsageItems.CodeUsed);
        }

        private async void Copy_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || button.CommandParameter is not string code || code.Length == 0) return;
            if (!await TryCopyAsync(code)) return;
            UsageCounters.Default.Add(UsageItems.CodeUsed);
            button.Tag = CopiedTag;
            AutomationProperties.SetName(button, Text("codes_Copied", "Copied"));
            var timer = new DispatcherTimer { Interval = CopiedFor };
            timer.Tick += (_, __) =>
            {
                timer.Stop();
                button.ClearValue(TagProperty);
                AutomationProperties.SetName(button, Text("codes_Copy_Tip", "Copy the code"));
            };
            timer.Start();
        }

        public sealed class CodeRowView : INotifyPropertyChanged
        {
            private CodesCardRow _row;
            public CodeRowView(CodesCardRow row) => _row = row;
            public event PropertyChangedEventHandler PropertyChanged;
            public string Code => _row.Code;
            public string Rewards => _row.Rewards;
            public string RedeemUrl => _row.RedeemUrl;
            public string Dates => _row.Dates;
            public bool IsNew => _row.IsNew;
            public string EndsIn => _row.EndsIn;

            public void Update(CodesCardRow row)
            {
                CodesCardRow old = _row;
                _row = row;
                if (old.Rewards != row.Rewards) Changed(nameof(Rewards));
                if (old.RedeemUrl != row.RedeemUrl) Changed(nameof(RedeemUrl));
                if (old.Dates != row.Dates) Changed(nameof(Dates));
                if (old.IsNew != row.IsNew) Changed(nameof(IsNew));
                if (old.EndsIn != row.EndsIn) Changed(nameof(EndsIn));
            }

            private void Changed(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }

        private static async Task<bool> TryCopyAsync(string code)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    Clipboard.SetText(code);
                    return true;
                }
                catch (ExternalException ex)
                {
                    if (attempt >= ClipboardAttempts)
                    {
                        Logger.Log.Info($"Codes: the clipboard stayed busy after {attempt} tries ({ex.Message}).");
                        return false;
                    }
                }
                await Task.Delay(ClipboardRetryDelay);
            }
        }
    }
}
