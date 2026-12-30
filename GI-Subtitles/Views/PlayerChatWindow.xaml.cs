using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Core.Input;
using GI_Subtitles.Core.Monitors;
using GI_Subtitles.Services.Chat;
using GI_Subtitles.Services.Capture;
using GI_Subtitles.Services.Detection;
using Logger = GI_Subtitles.Common.Logger;
using Rectangle = System.Drawing.Rectangle;

namespace GI_Subtitles.Views;

public partial class PlayerChatWindow : Window
{
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
    private const string PositionKey = "PlayerChatPosition";
    private IntPtr _returnTo;
    private readonly PlayerChatViewModel _model;
    // Chat appears in screenshots and recordings. Mask it in every frame Kaption reads.
    internal bool CanBeInFrame(bool honoursHiding) =>
        HintWindowHost.CanBeInFrame(WindowsHideAnswer.NotAsked, 0, honoursHiding);

    internal PlayerChatWindow(IPlayerChatClient client, IntPtr returnTo, Screen target = null,
        PlayerChatViewModel.Cooldowns limits = null)
        : this(new PlayerChatView { DataContext = new PlayerChatViewModel(client, limits) }, returnTo, target) { }

    internal PlayerChatWindow(PlayerChatView panel, IntPtr returnTo, Screen target)
    {
        _returnTo = returnTo;
        InitializeComponent();
        _model = (PlayerChatViewModel)panel.DataContext;
        panel.MoveTo(Host, floating: true);
        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            target ??= Screen.FromHandle(handle);
            Place(target);
            HwndSource.FromHwnd(handle)?.AddHook(RememberPosition);
        };
        // Per-monitor DPI may change during the initial move from the default monitor.
        Loaded += (_, _) => Place(target);
        Activated += (_, _) => _model.RefreshSession();
    }

    internal void BringForward(IntPtr returnTo, Screen target)
    {
        _returnTo = returnTo;
        if (Screen.FromHandle(new WindowInteropHelper(this).Handle).DeviceName != target.DeviceName)
            Place(target);
        Activate();
    }

    // Work areas and SetWindowPos use physical pixels,
    // including negative origins on secondary monitors.
    internal static Rectangle BoundsFor(Rectangle area, double scale, double[] saved = null)
    {
        int margin = Math.Min((int)Math.Round(20 * scale), Math.Min(area.Width, area.Height) / 4);
        var safe = Rectangle.Inflate(area, -margin, -margin);
        int width = Math.Min(safe.Width, (int)Math.Round(410 * scale));
        int height = Math.Min(safe.Height, (int)Math.Round(558 * scale));
        int x = safe.Right - width, y = safe.Top + (safe.Height - height) / 2;
        if (saved is [>= 0 and <= 1, >= 0 and <= 1])
        {
            x = Math.Clamp(area.Left + (int)(area.Width * saved[0]) - width / 2, safe.Left, safe.Right - width);
            y = Math.Clamp(area.Top + (int)(area.Height * saved[1]) - height / 2, safe.Top, safe.Bottom - height);
        }
        return new Rectangle(x, y, width, height);
    }

    private void Place(Screen screen)
    {
        double scale = MainWindow.GetScaleForScreen(screen);
        if (scale <= 0) scale = 1;
        var box = BoundsFor(screen.WorkingArea, scale, Config.Get<double[]>(PositionKey, null));
        MinWidth = Math.Min(MinWidth, box.Width / scale);
        MinHeight = Math.Min(MinHeight, box.Height / scale);
        const uint noZOrderOrActivation = 0x0004 | 0x0010;
        SetWindowPos(new WindowInteropHelper(this).Handle, IntPtr.Zero, box.X, box.Y, box.Width, box.Height, noZOrderOrActivation);
    }

    private IntPtr RememberPosition(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int ExitSizeMove = 0x0232;
        if (message != ExitSizeMove || WindowState != WindowState.Normal) return IntPtr.Zero;
        var area = Screen.FromHandle(hwnd).WorkingArea;
        var origin = PointToScreen(new Point());
        var dpi = VisualTreeHelper.GetDpi(this);
        // A relative centre still fits if the game moves to a differently sized monitor.
        Config.Set(PositionKey, new[]
        {
            Math.Clamp((origin.X + ActualWidth * dpi.DpiScaleX / 2 - area.Left) / area.Width, 0, 1),
            Math.Clamp((origin.Y + ActualHeight * dpi.DpiScaleY / 2 - area.Top) / area.Height, 0, 1)
        });
        return IntPtr.Zero;
    }

    private void ChatKeyDown(object sender, KeyEventArgs e)
    {
        // Let the game picker dismiss its popup first,
        // without hiding the roster or closing chat.
        if (e.Key != Key.Escape || Keyboard.FocusedElement is ComboBox { IsDropDownOpen: true } or ComboBoxItem) return;
        e.Handled = true;
        if ((Host.Child as PlayerChatView)?.CloseMenu() == true) return;
        if (_model.Editing) { _model.CancelProfile(); return; }
        if (_model.Managing) { _model.Managing = false; return; }
        if (_model.RosterOpen) { _model.RosterOpen = false; return; }
        ReturnToGame();
    }

    internal void ReturnToGame()
    {
        Close();
        if (_returnTo != IntPtr.Zero && IsWindow(_returnTo)) SetForegroundWindow(_returnTo);
    }
}

public partial class MainWindow
{
    private PlayerChatWindow _playerChat;
    private readonly PlayerChatViewModel.Cooldowns _chatCooldowns = new(() => App.LicenseService?.CurrentActivation?.UserId);

    private PlayerChatView _chatPanel;
    private PlayerChatViewModel _chatModel;
    private PlayerChatView ChatPanel => _chatPanel ??= new PlayerChatView { DataContext = ChatModel };

    private PlayerChatViewModel ChatModel
    {
        get
        {
            if (_chatModel != null) return _chatModel;
            var client = new PlayerChatClient(() => App.LicenseService?.CurrentActivation?.DeviceSessionJwt) { ReadUsage = ChatTotals };
            var model = new PlayerChatViewModel(client, _chatCooldowns);
            model.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(PlayerChatViewModel.Enabled))
                {
                    data?.RefreshChatShortcut();
                    data?.RefreshPlayerChatPrivacy();
                }
                if (e.PropertyName is nameof(PlayerChatViewModel.BackgroundChecks) or nameof(PlayerChatViewModel.SoundEnabled))
                    data?.RefreshPlayerChatPrivacy();
                if (e.PropertyName == nameof(PlayerChatViewModel.Unread) && data != null)
                {
                    data.ShowTavernUnread(model.Unread);
                }
            };
            model.PlaySound += System.Media.SystemSounds.Asterisk.Play;
            return _chatModel = model;
        }
    }

    private void InitChatActivity()
    {
        var model = ChatModel;
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = PlayerChatViewModel.ActivityInterval };
        timer.Tick += async (_, _) => await model.PollActivityAsync();
        void RefreshTimer()
        {
            bool enabled = model.Enabled && model.BackgroundChecks;
            if (timer.IsEnabled == enabled) return;
            timer.IsEnabled = enabled;
            if (enabled) _ = model.PollActivityAsync();
        }
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(PlayerChatViewModel.Enabled) or nameof(PlayerChatViewModel.BackgroundChecks)) RefreshTimer();
        };
        Closed += (_, _) => { timer.Stop(); model.ResetActivity(); };
        RefreshTimer();
    }

    internal void RefreshOpenChat() => _chatModel?.RefreshPrivacy();

    internal void ShowTavernTab()
    {
        if (data == null) return;
        if (!data.IsVisible) data.Show();
        if (data.WindowState == WindowState.Minimized) data.WindowState = WindowState.Normal;
        data.SelectTabByTag(Shell.SettingsNavigation.Tavern);
        data.Activate();
    }

    internal void DockPlayerChat()
    {
        if (data == null) return;
        ChatPanel.MoveTo(data.TavernHost);
        _playerChat?.Close();
    }

    private Screen ChatScreen(IntPtr foreground)
    {
        if (foreground != IntPtr.Zero && ClassifyForegroundWindow(foreground) == ForegroundTarget.Game)
            return Screen.FromHandle(foreground);
        try
        {
            if (GameWindowDetector.FindGameWindow(GameRegionProfile.Get(Game)) is { } g)
                return Screen.FromRectangle(new Rectangle(g.GameX, g.GameY, g.GameW, g.GameH));
        }
        catch (Exception ex) { Logger.Log.Warn($"Chat monitor unavailable ({ex.GetType().Name})."); }
        return Screen.FromPoint(DesktopState.CursorPosition);
    }

    internal void ShowPlayerChat(bool fromHotkey = false)
    {
        try
        {
            if (fromHotkey && _playerChat?.IsActive == true)
            {
                _playerChat.ReturnToGame();
                return;
            }
            var foreground = GetForegroundWindow();
            var screen = ChatScreen(foreground);
            var returnTo = fromHotkey ? foreground : IntPtr.Zero;
            if (_playerChat != null) { _playerChat.BringForward(returnTo, screen); return; }
            var window = new PlayerChatWindow(ChatPanel, returnTo, screen);
            window.Closed += (_, _) =>
            {
                window.Host.Child = null;
                _playerChat = null;
            };
            _playerChat = window;
            window.Show();
            if (data?.TavernTab.IsSelected == true) data.SelectTabByTag(Shell.SettingsNavigation.Home);
        }
        catch (Exception error)
        {
            if (_playerChat is { IsVisible: false } failed)
            {
                _playerChat = null;
                failed.Host.Child = null;
                if (data?.TavernTab.IsSelected == true) DockPlayerChat();
            }
            // Error goes through the opt-in reporting sink.
            // Never include player content or a response body.
            Logger.Log.Error($"Player chat window failed to open ({error.GetType().Name}, 0x{error.HResult:X8}).");
            ModernDialog.Error(null, LocalizedString("Chat_WindowTitle", "Tavern"),
                LocalizedString("Chat_OpenError", "Couldn’t open chat. Try restarting Kaption."));
        }
    }
}

public partial class SettingsWindow
{
    private void PlayerChatHelp_Opening(object sender, ToolTipEventArgs e)
    {
        var help = TryFindResource("Chat_PopOutTip");
        var shortcut = HotkeySettingsManager.DescribeBinding(HotkeySettingsManager.PlayerChatHotkeyId);
        BarChatButton.ToolTip = shortcut == null ? help : $"{help} ({shortcut})";
    }

    // The Tavern has no rail entry, so show its count on More too.
    internal void ShowTavernUnread(int unread)
    {
        _tavernUnread = unread;
        string number = unread == 0 ? null : unread > 99 ? "99+" : unread.ToString();
        string spoken = unread == 0 ? "" : $"{TryFindResource("Chat_Unread")} · {unread}";
        Shell.NavRail.SetBadge(MoreTab, number);
        BarChatUnreadCount.Text = number;
        BarChatUnread.Visibility = number == null ? Visibility.Collapsed : Visibility.Visible;
        foreach (UIElement place in new UIElement[] { MoreTab, MoreTavern, BarChatButton })
            System.Windows.Automation.AutomationProperties.SetItemStatus(place, spoken);
    }

    private int _tavernUnread;
    private bool _showingChatPrivacy;

    internal void RefreshPlayerChatPrivacy()
    {
        _showingChatPrivacy = true;
        try
        {
            SubtitleUsageToggle.IsChecked = Config.Get(PlayerChatClient.TrackUsageKey, true);
        }
        finally { _showingChatPrivacy = false; }
    }

    // Checked and Unchecked, not Click: a screen reader turns a switch without a click.
    private void PlayerChatPrivacy_Changed(object sender, RoutedEventArgs e)
    {
        if (_showingChatPrivacy) return;
        Config.Set(PlayerChatClient.TrackUsageKey, SubtitleUsageToggle.IsChecked == true);
        (Application.Current?.MainWindow as MainWindow)?.RefreshOpenChat();
    }

    private void PlayStatsAccount_Click(object sender, RoutedEventArgs e)
        => OpenUrlInBrowser(L("shell_Url_Account", "https://kaption.one/dashboard/"));

    private void PlayerChat_Click(object sender, RoutedEventArgs e)
        => (Application.Current?.MainWindow as MainWindow)?.ShowPlayerChat();
}
