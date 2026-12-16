using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GI_Subtitles.Services.Chat;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Views.Shell;

namespace GI_Subtitles.Views
{
    public sealed class PlayerChatGame : TextBlock
    {
        public static readonly DependencyProperty GameIdProperty = DependencyProperty.Register(
            nameof(GameId), typeof(string), typeof(PlayerChatGame), new PropertyMetadata(null, GameChanged));
        public string GameId { get => (string)GetValue(GameIdProperty); set => SetValue(GameIdProperty, value); }

        public PlayerChatGame() => SetResourceReference(TextProperty, "Chat_AnyGame");

        private static readonly ConcurrentDictionary<string, BitmapImage> Icons = new();
        public static readonly DependencyProperty IconProperty = DependencyProperty.Register(
            nameof(Icon), typeof(BitmapImage), typeof(PlayerChatGame));
        public BitmapImage Icon => (BitmapImage)GetValue(IconProperty);

        // Only a known manifest ID can select an embedded resource. A new game may have no art yet.
        private static BitmapImage LoadIcon(string id)
        {
            using var stream = typeof(PlayerChatGame).Assembly.GetManifestResourceStream($"Kaption.GameIcons.{id}.png");
            if (stream == null) return null;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.DecodePixelWidth = 40;
            image.EndInit();
            image.Freeze();
            return image;
        }

        private static void GameChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
        {
            var label = (PlayerChatGame)target;
            var game = GameRegistry.Current.FindByWireId(label.GameId);
            label.SetValue(IconProperty, game == null ? null : Icons.GetOrAdd(game.Id, LoadIcon));
            if (game != null) label.Text = game.ShortName;
            else label.SetResourceReference(TextProperty, label.GameId == null ? "Chat_AnyGame" : "Chat_Lfg");
        }
    }

    public partial class PlayerChatView : UserControl
    {
        private readonly DispatcherTimer _poll = new(DispatcherPriority.Background);
        private readonly DispatcherTimer _expiry = new(DispatcherPriority.Background);
        private PlayerChatViewModel _model;
        private bool _followTail = true;
        // A touch display needs visible moderation actions even before the first tap.
        public bool TouchControls { get; } = Tablet.TabletDevices.Cast<TabletDevice>().Any(d => d.Type == TabletDeviceType.Touch);
        internal ScrollViewer History => Transcript.Template?.FindName("History", Transcript) as ScrollViewer;

        // WPF hosts a tooltip in its own HWND: it shows in screenshots like the chat, and its area is masked from
        // Kaption's own reads while it is open (PrivatePopupBounds), including the part outside chat.
        private ToolTip _openTip;
        private volatile IntPtr _tipHandle;
        internal bool HasPrivatePopup => _tipHandle != IntPtr.Zero;
        internal System.Drawing.Rectangle PrivatePopupBounds => HintWindowHost.Bounds(_tipHandle);

        private void PrivateTip_Opened(object sender, RoutedEventArgs e)
        {
            if (sender is not ToolTip tip) return;
            if (PresentationSource.FromVisual(tip) is not HwndSource source || source.Handle == IntPtr.Zero)
            {
                tip.IsOpen = false;
                return;
            }
            if (_openTip != null && _openTip != tip) _openTip.IsOpen = false;
            _openTip = tip;
            _tipHandle = source.Handle;
            // The listing style opens transparent; it paints once its handle is tracked for the mask.
            if (ReferenceEquals(tip.Style, Resources["PrivateTip"])) Reveal(tip, true);
        }

        private static void Reveal(ToolTip tip, bool shown)
        {
            if (shown)
            {
                tip.Opacity = 1;
                tip.IsHitTestVisible = true;
                return;
            }
            tip.ClearValue(OpacityProperty);
            tip.ClearValue(IsHitTestVisibleProperty);
        }

        private void PrivateTip_Closed(object sender, RoutedEventArgs e)
        {
            // The next open starts transparent again, whatever Windows answers then.
            if (sender is ToolTip tip) Reveal(tip, false);
            if (sender != _openTip) return;
            _tipHandle = IntPtr.Zero;
            _openTip = null;
        }

        public PlayerChatView()
        {
            InitializeComponent();
            SizeChanged += (_, e) =>
            {
                // A narrow window keeps the rooms and the switch: the site door waits for the default width.
                var wide = e.NewSize.Width < 380 ? Visibility.Collapsed : Visibility.Visible;
                SwitchLabel.Visibility = OnSite.Visibility = wide;
            };
            _poll.Tick += async (_, _) => { if (_model != null) await _model.PollAsync(); };
            _expiry.Tick += (_, _) => { _expiry.Stop(); _model?.ExpireStatuses(); ScheduleExpiry(); };
            DataContextChanged += (_, e) =>
            {
                if (_model != null)
                {
                    _model.PropertyChanged -= Changed;
                    _model.SetVisible(false);
                }
                _model = e.NewValue as PlayerChatViewModel;
                if (_model != null)
                {
                    _poll.Interval = _model.PollInterval;
                    _model.PropertyChanged += Changed;
                }
                UpdateLabels();
                UpdateProfile();
                if (IsLoaded) UpdateVisibility();
            };
            Loaded += (_, _) => UpdateVisibility();
            Unloaded += (_, _) => Stop();
            IsVisibleChanged += (_, _) => { if (IsLoaded) UpdateVisibility(); };
        }

        private void UpdateVisibility()
        {
            if (!IsVisible || _model == null) { Stop(); return; }
            _model.SetVisible(true);
            _poll.IsEnabled = _model.Enabled;
            ScheduleExpiry();
        }

        private void Stop()
        {
            _model?.SetVisible(false);
            _poll.Stop();
            _expiry.Stop();
        }

        private void ScheduleExpiry()
        {
            _expiry.Stop();
            if (!IsVisible || _model == null || _model.NextExpiry == 0) return;
            long wait = _model.NextExpiry - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _expiry.Interval = TimeSpan.FromMilliseconds(Math.Clamp(wait, 1, 3600000));
            _expiry.Start();
        }

        private void Changed(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(PlayerChatViewModel.Enabled))
                _poll.IsEnabled = IsLoaded && IsVisible && _model.Enabled;
            if (e.PropertyName == nameof(PlayerChatViewModel.PollInterval)) _poll.Interval = _model.PollInterval;
            if (e.PropertyName == nameof(PlayerChatViewModel.NextExpiry)) ScheduleExpiry();
            if (e.PropertyName is nameof(PlayerChatViewModel.StateKey) or nameof(PlayerChatViewModel.NoticeKey)
                or nameof(PlayerChatViewModel.RosterOpen))
                UpdateLabels();
            if (e.PropertyName == nameof(PlayerChatViewModel.Ready))
            {
                if (!_model.Ready)
                {
                    _followTail = true;
                    Latest.Visibility = Visibility.Collapsed;
                }
                else Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
                {
                    if (Composer.IsVisible && !IsKeyboardFocusWithin && Window.GetWindow(this)?.IsActive == true)
                        Composer.Focus();
                });
            }
            if (e.PropertyName == nameof(PlayerChatViewModel.Editing)) UpdateProfile();
        }

        private void UpdateLabels()
        {
            // Resource references follow the app's live language switch even if the status hasn't changed.
            EmptyState.Visibility = _model?.StateKey == null || _model.RosterOpen ? Visibility.Collapsed : Visibility.Visible;
            if (_model?.StateKey != null) State.SetResourceReference(TextBlock.TextProperty, _model.StateKey);
            Notice.Visibility = _model?.NoticeKey == null ? Visibility.Collapsed : Visibility.Visible;
            if (_model?.NoticeKey != null) Notice.SetResourceReference(TextBlock.TextProperty, _model.NoticeKey);
            UpdateLatest();
        }

        private void History_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (e.OriginalSource is not ScrollViewer scroll || scroll != History) return;
            // Measuring newly visible, wrapped rows can change the extent during the same upward scroll.
            double gap = scroll.ScrollableHeight - scroll.VerticalOffset;
            bool resized = e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0;
            // Only the reader's own scroll decides whether the view follows the newest line, never a resize.
            // A resize can only pull the offset down to a smaller end (gap 0), so a gap here is the reader's.
            if (!resized) { if (e.VerticalChange != 0) _followTail = gap < 16; } // A width change alone keeps it too.
            else if (e.VerticalChange < 0 && gap >= 16) _followTail = false;
            else if (e.VerticalChange > 0 && gap < 16) _followTail = true;
            // Following the tail: any gap a resize or a new message leaves would clip the newest line.
            if (_followTail && resized && gap > 0 && e.VerticalChange >= 0) scroll.ScrollToEnd();
            UpdateLatest();
        }

        private void UpdateLatest() => Latest.Visibility =
            _model is { Ready: true, RosterOpen: false } && !_followTail &&
            History is { } history && history.ScrollableHeight - history.VerticalOffset > 64
                ? Visibility.Visible : Visibility.Collapsed;

        private void Latest_Click(object sender, RoutedEventArgs e)
        {
            _followTail = true;
            UpdateLatest();
            History.ScrollToEnd();
            Composer.Focus();
        }

        // The site's Tavern (landing/src/data/tavern.ts). The app opens it only on a click and never hands it a session.
        internal static string TavernUrl(string culture) => culture == UiLanguage.Polish
            ? "https://kaption.one/pl/spolecznosc/salon/" : "https://kaption.one/community/lounge/";
        internal static string LoungeUrl(string culture) => TavernUrl(culture) + "#watch";
        // #play opens the site's room picker once (duels.ts); a room page takes its id in the fragment.
        internal static string ArenaUrl(string culture) => TavernUrl(culture) + "#play";
        internal static string RoomUrl(string culture, string id) =>
            TavernUrl(culture) + (culture == UiLanguage.Polish ? "pojedynek/" : "duel/") + "#duel=" + id;

        private void OpenOnSite(string url)
        {
            try { SiteUrl.Open(url); }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                Notice.SetResourceReference(TextBlock.TextProperty, "Eula_LinkError_Title");
                Notice.Visibility = Visibility.Visible;
            }
        }

        private void Watch_Click(object sender, RoutedEventArgs e)
        {
            _model?.RefreshSession();
            if (_model?.CanWatch != true) return;
            OpenOnSite(LoungeUrl(UiLanguage.Current));
        }

        private void Site_Click(object sender, RoutedEventArgs e) => OpenOnSite(TavernUrl(UiLanguage.Current));
        private void Arena_Click(object sender, RoutedEventArgs e) => OpenOnSite(ArenaUrl(UiLanguage.Current));

        private void Join_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is ChatMessage { Action: { } room })
                OpenOnSite(RoomUrl(UiLanguage.Current, room.Id));
        }

        private void Edit_Click(object sender, RoutedEventArgs e) => _model?.EditProfile();

        private async void Looking_Click(object sender, RoutedEventArgs e)
        {
            if (_model != null) await _model.SetLookingAsync(!_model.Looking);
        }

        private void Roster_Click(object sender, RoutedEventArgs e)
        {
            if (_model?.ReadyParty == true) _model.RosterOpen = !_model.RosterOpen;
        }

        private void Reply_Click(object sender, RoutedEventArgs e)
        {
            if (_model?.Reply(((Button)sender).DataContext as PlayerChatViewModel.PartyRow) != true) return;
            Composer.Focus();
            Composer.CaretIndex = Composer.Text.Length;
        }

        private void UpdateProfile()
        {
            // Instantiate the portrait grid only on demand. No profile details stay in the visual tree on close.
            bool editing = _model?.Editing == true;
            ProfileHost.Content = editing ? new PlayerChatProfileView() : null;
            ProfileHost.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        }

        private void Options_Click(object sender, RoutedEventArgs e)
        {
            var button = (Button)sender;
            button.ContextMenu.PlacementTarget = button;
            button.ContextMenu.Placement = PlacementMode.Bottom;
            button.ContextMenu.IsOpen = true;
        }

        private void Options_Opened(object sender, RoutedEventArgs e)
        {
            // Left click, native right click and the keyboard all take the same snapshot.
            var menu = (ContextMenu)sender;
            menu.DataContext = (menu.PlacementTarget as Button)?.DataContext as ChatMessage;
            if (menu.DataContext is not ChatMessage { Mine: false }) menu.IsOpen = false;
        }

        private static void ClearOptions(object sender)
        {
            // A recycled button must never transfer an open Block or Report action to its new row.
            if (sender is not Button { ContextMenu: { } menu }) return;
            menu.DataContext = null;
            menu.IsOpen = false;
        }

        private void Options_TargetChanged(object sender, DependencyPropertyChangedEventArgs e) => ClearOptions(sender);
        private void Options_Unloaded(object sender, RoutedEventArgs e) => ClearOptions(sender);

        private void Mute_Click(object sender, RoutedEventArgs e) =>
            _model?.Mute(((MenuItem)sender).DataContext as ChatMessage);

        private async void Block_Click(object sender, RoutedEventArgs e)
        {
            if (_model != null) await _model.BlockAsync(((MenuItem)sender).DataContext as ChatMessage);
        }

        private async void Report_Click(object sender, RoutedEventArgs e)
        {
            if (_model != null) await _model.ReportAsync(((MenuItem)sender).DataContext as ChatMessage);
        }

        private void Manage_Click(object sender, RoutedEventArgs e)
        {
            if (_model != null) _model.Managing = !_model.Managing;
        }

        private async void Restore_Click(object sender, RoutedEventArgs e)
        {
            if (_model != null) await _model.RestoreAsync(((Button)sender).DataContext as PlayerChatViewModel.HiddenPlayer);
        }

        private void Composer_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter || e.IsRepeat || Keyboard.Modifiers != ModifierKeys.None) return;
            e.Handled = true;
            Send_Click(sender, e);
        }

        private async void Send_Click(object sender, RoutedEventArgs e)
        {
            if (_model?.CanSend != true) return;
            Composer.Focus();
            _followTail = true;
            await _model.SendAsync();
        }
    }
}
