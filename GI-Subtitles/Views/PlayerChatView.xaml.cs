using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GI_Subtitles.Services.Cards;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Services.Chat;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Views.Shell;

namespace GI_Subtitles.Views
{
    public sealed class PlayerChatLine : TextBlock
    {
        internal sealed record Destination(string Address);

        private static Button PageLink(string address)
        {
            string[] parts = new Uri(address).AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            int kind = parts[0] == "pl" ? 1 : 0;
            string hub = parts.ElementAtOrDefault(kind + 1);
            string slug = parts.ElementAtOrDefault(kind + 2);
            string GameName() => hub == null ? null : GameRegistry.Current.Listed.FirstOrDefault(g => g.Site?.Hub == hub)?.ShortName;
            (string key, string detail) = parts[kind] switch
            {
                "guides" or "poradniki" when slug == "reliving-the-past" => ("Chat_GuideRelivingThePast", null),
                "guides" or "poradniki" when hub == "silver-palace" => ("Chat_GuideSilverPalace", null),
                "guides" or "poradniki" => ("Chat_Guides", null),
                "characters" or "postacie" => ("Chat_Characters", slug == null ? GameName() :
                    System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(slug.Replace('-', ' '))),
                "tier-list" or "tier-lista" => ("Chat_Tiers", GameName()),
                _ => ("Chat_Build", null)
            };
            var label = new Run();
            label.SetResourceReference(Run.TextProperty, key);
            var content = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
            content.Inlines.Add(label);
            if (!string.IsNullOrEmpty(detail)) content.Inlines.Add(new Run(" · " + detail));
            content.Inlines.Add(new Run(" ↗"));
            var link = new Button { Content = content, Tag = new Destination(address) };
            link.SetResourceReference(StyleProperty, "ChatSharedLink");
            return link;
        }

        public static readonly DependencyProperty MessageTextProperty = DependencyProperty.Register(
            nameof(MessageText), typeof(string), typeof(PlayerChatLine), new PropertyMetadata(null, RenderText));
        public string MessageText { get => (string)GetValue(MessageTextProperty); set => SetValue(MessageTextProperty, value); }

        private static void RenderText(DependencyObject target, DependencyPropertyChangedEventArgs args)
        {
            var line = (PlayerChatLine)target;
            string text = (string)args.NewValue ?? "";
            line.Inlines.Clear();
            int offset = 0;
            foreach (System.Text.RegularExpressions.Match match in ChatText.PublicLink().Matches(text))
            {
                if (offset < match.Index) line.Inlines.Add(new Run(text[offset..match.Index]));
                line.Inlines.Add(new InlineUIContainer(PageLink(match.Value)) { BaselineAlignment = BaselineAlignment.Center });
                offset = match.Index + match.Length;
            }
            if (offset < text.Length) line.Inlines.Add(new Run(text[offset..]));
        }
    }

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
        // Allow subpixel layout rounding, never a clipped line of text.
        private const double TailTolerance = 0.5;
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

        // The tab and the floating window share this view, its drafts, the current game and a single poll timer.
        // Reparenting raises visibility and load events in either order. Only an actual hide ends the session.
        private bool _moving;
        private volatile bool _floating;
        internal bool IsFloating => _floating;
        private Window _hostWindow;
        private volatile IntPtr _hostHandle;
        internal bool HasVisibleHost => _hostHandle != IntPtr.Zero;
        internal System.Drawing.Rectangle HostBounds => HintWindowHost.Bounds(_hostHandle);
        internal void RefreshSession() => _model?.RefreshSession();

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr window, uint command);

        internal bool BehindGame(IntPtr game) =>
            !_floating && BelowGame(_hostHandle, game, static w => GetWindow(w, 3 /* GW_HWNDPREV */));

        // Focus alone says nothing about a pinned window. Only subtract the game if it is
        // actually above the host. A missing window or churn in the Z order keeps the full mask.
        internal static bool BelowGame(IntPtr host, IntPtr game, Func<IntPtr, IntPtr> above)
        {
            if (game == IntPtr.Zero || host == game) return false;
            for (int i = 0; i < 128 && host != IntPtr.Zero; i++)
            {
                host = above(host);
                if (host == game) return true;
            }
            return false;
        }

        // Screen pixels, including negative origins on secondary monitors. The floating window is
        // topmost. The docked host sits behind the foreground game, so mask only exposed strips.
        internal static void AddReadMask(System.Collections.Generic.List<System.Drawing.Rectangle> areas,
            System.Drawing.Rectangle host, System.Drawing.Rectangle game, bool floating)
        {
            if (floating || !host.IntersectsWith(game)) { areas.Add(host); return; }
            var overlap = System.Drawing.Rectangle.Intersect(host, game);
            Add(host.Left, host.Top, host.Right, overlap.Top);
            Add(host.Left, overlap.Bottom, host.Right, host.Bottom);
            Add(host.Left, overlap.Top, overlap.Left, overlap.Bottom);
            Add(overlap.Right, overlap.Top, host.Right, overlap.Bottom);

            void Add(int x, int y, int right, int bottom)
            {
                if (right > x && bottom > y) areas.Add(System.Drawing.Rectangle.FromLTRB(x, y, right, bottom));
            }
        }

        internal void MoveTo(Border host, bool floating = false)
        {
            if (host.Child == this) return;
            string action = floating ? "Chat_Dock" : "Chat_PopOutTip";
            MoveChat.SetResourceReference(ToolTipProperty, action);
            MoveChat.SetResourceReference(System.Windows.Automation.AutomationProperties.NameProperty, action);
            MoveIcon.Data = floating ? Geometry.Parse("M2,2 H18 V18 H2 Z M8,2 V18 M16,10 H10 M13,7 L10,10 L13,13")
                : (Geometry)FindResource("IconExternal");
            _moving = true;
            _floating = floating;
            TrackWindow(null);
            if (Parent is Border previous) previous.Child = null;
            host.Child = this;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                _moving = false;
                UpdateVisibility();
            });
        }

        // A TabControl unloads inactive content. Keep watching its window so hiding the shell on
        // another page still clears chat, and minimizing (which leaves IsVisible true) pauses reads.
        private void TrackWindow(Window window)
        {
            if (_hostWindow == window) return;
            if (_hostWindow != null)
            {
                _hostWindow.Activated -= FocusChanged;
                _hostWindow.Deactivated -= FocusChanged;
                _hostWindow.StateChanged -= WindowStateChanged;
                _hostWindow.IsVisibleChanged -= WindowVisibilityChanged;
                _hostWindow.Closed -= WindowClosed;
            }
            _hostWindow = window;
            if (window != null)
            {
                window.Activated += FocusChanged;
                window.Deactivated += FocusChanged;
                window.StateChanged += WindowStateChanged;
                window.IsVisibleChanged += WindowVisibilityChanged;
                window.Closed += WindowClosed;
            }
        }

        private void WindowStateChanged(object sender, EventArgs e) => UpdateVisibility();
        private void WindowVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) => UpdateVisibility();
        private void WindowClosed(object sender, EventArgs e)
        {
            TrackWindow(null);
            Stop();
        }

        public PlayerChatView()
        {
            InitializeComponent();
            AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(Link_Click));
            SizeChanged += (_, e) =>
            {
                GeneralIcon.Visibility = PartyIcon.Visibility = e.NewSize.Width < 380 ? Visibility.Collapsed : Visibility.Visible;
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

        private void FocusChanged(object sender, EventArgs e)
        {
            if (_hostWindow?.IsActive != true) CloseMenu();
            UpdateReading();
        }

        // Following future messages is an intent. Only a viewport at the last line can mark them read.
        private void UpdateReading() => UpdateReading(HasVisibleHost &&
            _hostWindow is { IsActive: true, WindowState: not WindowState.Minimized });

        internal void UpdateReading(bool foreground) => _model?.ReadAtEnd(foreground &&
            MenuLayer.Visibility != Visibility.Visible && History is { ViewportHeight: > 0 } history &&
            history.ScrollableHeight - history.VerticalOffset <= TailTolerance, _followTail);

        private void UpdateVisibility()
        {
            if (IsLoaded && IsVisible && Window.GetWindow(this) is { } window) TrackWindow(window);
            if (!IsLoaded || !IsVisible || _model == null ||
                _hostWindow is { IsVisible: false } or { WindowState: WindowState.Minimized })
            {
                Stop();
                return;
            }
            _hostHandle = (PresentationSource.FromVisual(this) as HwndSource)?.Handle ?? IntPtr.Zero;
            _model.RefreshSession();
            UpdateReading();
            _model.SetVisible(true);
            _poll.IsEnabled = _model.Enabled;
            ScheduleExpiry();
        }

        private void Stop()
        {
            _hostHandle = IntPtr.Zero;
            _model?.ReadAtEnd(false);
            MenuLayer.Visibility = ActionMenu.Visibility = PreferenceMenu.Visibility = Visibility.Collapsed;
            if (!_moving)
            {
                if (_hostWindow?.IsVisible == true && Parent is Border) _model?.Pause();
                else _model?.SetVisible(false);
            }
            _poll.Stop();
            _expiry.Stop();
        }

        private void ScheduleExpiry()
        {
            _expiry.Stop();
            if (!HasVisibleHost || _model == null || _model.NextExpiry == 0) return;
            long wait = _model.NextExpiry - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _expiry.Interval = TimeSpan.FromMilliseconds(Math.Clamp(wait, 1, 3600000));
            _expiry.Start();
        }

        private void Changed(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(PlayerChatViewModel.Enabled))
                _poll.IsEnabled = HasVisibleHost && _model.Enabled;
            if (e.PropertyName == nameof(PlayerChatViewModel.PollInterval)) _poll.Interval = _model.PollInterval;
            if (e.PropertyName == nameof(PlayerChatViewModel.NextExpiry)) ScheduleExpiry();
            if (e.PropertyName is nameof(PlayerChatViewModel.Ready) or nameof(PlayerChatViewModel.Managing)
                or nameof(PlayerChatViewModel.RosterOpen) or nameof(PlayerChatViewModel.Editing)
                or nameof(PlayerChatViewModel.OnlyLooking)) UpdateReading();
            if (e.PropertyName is nameof(PlayerChatViewModel.StateKey) or nameof(PlayerChatViewModel.NoticeKey)
                or nameof(PlayerChatViewModel.RosterOpen))
                UpdateLabels();
            if (e.PropertyName == nameof(PlayerChatViewModel.Ready))
            {
                if (!_model.Ready)
                {
                    if (ActionMenu.Visibility == Visibility.Visible) CloseMenu();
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
            UpdateReading();
            UpdateLatest();
        }

        private void UpdateLatest() => Latest.Visibility =
            _model is { Ready: true, RosterOpen: false } && !_followTail &&
            History is { } history && history.ScrollableHeight - history.VerticalOffset > 64
                ? Visibility.Visible : Visibility.Collapsed;

        private void Latest_Click(object sender, RoutedEventArgs e)
        {
            _followTail = true;
            UpdateReading();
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
        internal static string RoomUrl(string culture, ChatMessage message) =>
            message is { InvitationOpen: true } && ChatAction.Checked(message.Action) is { } room
                ? TavernUrl(culture) + (culture == UiLanguage.Polish ? "pojedynek/" : "duel/") + "#duel=" + room.Id
                : null;

        private void OpenOnSite(string url)
        {
            CloseMenu();
            try { SiteUrl.Open(url); }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                Notice.SetResourceReference(TextBlock.TextProperty, "Eula_LinkError_Title");
                Notice.Visibility = Visibility.Visible;
            }
        }

        private void Move_Click(object sender, RoutedEventArgs e)
        {
            if (Application.Current?.MainWindow is not MainWindow main) return;
            if (Window.GetWindow(this) is PlayerChatWindow) main.ShowTavernTab();
            else main.ShowPlayerChat();
        }

        private void Link_Click(object sender, RoutedEventArgs e)
        {
            if (e.OriginalSource is not Button { Tag: PlayerChatLine.Destination { Address: string link }, DataContext: ChatMessage message }) return;
            e.Handled = true;
            _model?.RefreshSession();
            if (_model?.Messages.Contains(message) == true && ChatText.PublicLink().Matches(message.Text).Any(match => match.Value == link))
                OpenOnSite(link);
        }

        private void ShowMenu(bool actions)
        {
            ActionMenu.Visibility = actions ? Visibility.Visible : Visibility.Collapsed;
            PreferenceMenu.Visibility = actions ? Visibility.Collapsed : Visibility.Visible;
            MenuLayer.Visibility = Visibility.Visible;
            UpdateReading();
            if (actions) Arena.Focus(); else ChatSwitch.Focus();
        }

        private void Actions_Click(object sender, RoutedEventArgs e) => ShowMenu(true);
        private void Preferences_Click(object sender, RoutedEventArgs e) => ShowMenu(false);
        private void DismissMenu(object sender, MouseButtonEventArgs e) { e.Handled = true; CloseMenu(); }
        private void Menu_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape) e.Handled = CloseMenu();
        }

        internal bool CloseMenu()
        {
            if (MenuLayer.Visibility != Visibility.Visible) return false;
            bool actions = ActionMenu.Visibility == Visibility.Visible;
            MenuLayer.Visibility = ActionMenu.Visibility = PreferenceMenu.Visibility = Visibility.Collapsed;
            UpdateReading();
            if (_hostWindow?.IsActive == true)
            {
                if (actions) Composer.Focus(); else Preferences.Focus();
            }
            return true;
        }

        internal static string ResourceUrl(string culture, string key)
        {
            bool pl = CharacterPageLink.IsPolish(culture);
            return key switch
            {
                "build" => BuildCardLink.Url(null, null, culture),
                "characters" => CharacterPageLink.Site + (pl ? "/pl/postacie/" : "/characters/"),
                "guides" => CharacterPageLink.Site + (pl ? "/pl/poradniki/" : "/guides/"),
                _ when PlayerChatViewModel.TierGames.Any(g => g.Site.Hub == key) =>
                    CharacterPageLink.Site + (pl ? "/pl/tier-lista/" : "/tier-list/") + key + "/",
                _ => null
            };
        }

        private void Share_Click(object sender, RoutedEventArgs e)
        {
            if (_model == null || sender is not Button { Tag: string key }) return;
            CloseMenu();
            _model.InsertLink(ResourceUrl(UiLanguage.Current, key));
            Composer.CaretIndex = Composer.Text.Length;
        }

        private void Resource_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: string key } && ResourceUrl(UiLanguage.Current, key) is { } url)
                OpenOnSite(url);
        }

        private void Watch_Click(object sender, RoutedEventArgs e)
        {
            _model?.RefreshSession();
            if (_model?.CanWatch != true) return;
            OpenOnSite(LoungeUrl(UiLanguage.Current));
        }

        private void Site_Click(object sender, RoutedEventArgs e) => OpenOnSite(TavernUrl(UiLanguage.Current));
        private void Arena_Click(object sender, RoutedEventArgs e) => OpenOnSite(ArenaUrl(UiLanguage.Current));

        private void OpenRoom_Click(object sender, RoutedEventArgs e)
        {
            _model?.RefreshSession();
            if (sender is FrameworkElement { DataContext: ChatMessage message } &&
                _model?.Messages.Contains(message) == true && RoomUrl(UiLanguage.Current, message) is { } url)
                OpenOnSite(url);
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
            // Keep the transcript covered throughout the transition to the hidden-player list.
            if (_model != null) _model.Managing = !_model.Managing;
            CloseMenu();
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
            if (_model is not { CanSend: true } model) return;
            string room = model.Room;
            Composer.Focus();
            if (await model.SendAsync() && _model == model && model.Ready && model.Room == room)
            {
                _followTail = true;
                History?.ScrollToEnd();
            }
        }
    }
}
