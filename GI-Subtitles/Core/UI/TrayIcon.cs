using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Threading;

namespace GI_Subtitles.Core.UI
{
    // Preserve the Shell_NotifyIcon ID so Windows keeps the player's pin.
    public sealed class TrayIcon : IDisposable
    {
        internal const int TrayMessage = 0x0400 + 1024;
        private const int DoubleClicked = 0x0203, RightReleased = 0x0205;
        private const int NoticeClicked = 0x0405;
        private const int Add = 0, Modify = 1, Delete = 2;
        private const int HasMessage = 1, HasIcon = 2, HasTip = 4, HasInfo = 16;
        private const int InfoPicture = 1;

        private static readonly int TaskbarCreated = RegisterWindowMessage("TaskbarCreated");

        private readonly HwndSource _window;
        private readonly ContextMenu _menu;
        private readonly DispatcherTimer _menuWatch, _tryAgain;
        private IntPtr _menuWindow, _menuFront;
        private Icon _icon;
        private string _text = "";
        private bool _added;
        private Action _noticeClicked;

        public TrayIcon(ContextMenu menu, Icon icon, string text, bool visible = true)
        {
            _menu = menu ?? throw new ArgumentNullException(nameof(menu));
            _icon = icon;
            _text = text ?? "";
            // A hidden top-level window: a message-only one never hears that Explorer started again.
            _window = new HwndSource(new HwndSourceParameters("Kaption tray") { WindowStyle = 0, Width = 0, Height = 0 });
            Handle = _window.Handle;
            _window.AddHook(OnMessage);
            _menuWatch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            _menuWatch.Tick += (_, _) => WatchMenu();
            _menu.Closed += (_, _) => _menuWatch.Stop();
            _tryAgain = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _tryAgain.Tick += (_, _) => Show();
            Visible = visible;
            if (visible) Show();
        }

        public event Action DoubleClick;

        public event Action MenuOpening;

        public bool Visible { get; private set; }

        // Cache the handle for updates from other threads.
        internal IntPtr Handle { get; }

        public Icon Icon
        {
            get => _icon;
            set { _icon = value; if (Visible) Show(); }
        }

        /// <summary>The tooltip, at most 127 characters.</summary>
        public string Text
        {
            get => _text;
            set { _text = value ?? ""; if (Visible) Show(); }
        }

        // Only a click on this notice invokes the callback, once.
        public bool ShowNotice(string title, string body, Action onClick)
        {
            if (!Visible) return false;
            var data = Data(HasInfo);
            data.Title = title ?? "";
            data.Info = body ?? "";
            data.InfoFlags = InfoPicture;
            if (!Shell_NotifyIcon(Modify, ref data)) return false;
            // Windows shows one notice of an icon at a time, so a click always means the newest one.
            _noticeClicked = onClick;
            return true;
        }

        private void Show()
        {
            var data = Data(HasMessage | HasTip | (_icon == null ? 0 : HasIcon));
            data.Message = TrayMessage;
            data.Icon = _icon?.Handle ?? IntPtr.Zero;
            data.Tip = _text;
            // The taskbar can be busy at sign-in.
            // Retry because the tray may be the player's only way into the app.
            _added = _added ? Shell_NotifyIcon(Modify, ref data) : Shell_NotifyIcon(Add, ref data) || Shell_NotifyIcon(Modify, ref data);
            _window.Dispatcher.InvokeAsync(() => _tryAgain.IsEnabled = Visible && !_added);
        }

        private NotifyIconData Data(int flags) => new() { Size = Marshal.SizeOf<NotifyIconData>(), Window = Handle, Id = 1, Flags = flags };

        private IntPtr OnMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (message == TaskbarCreated)
            {
                _added = false;
                if (Visible) Show();
            }
            else if (message == TrayMessage)
            {
                handled = true;
                switch ((int)lParam)
                {
                    case DoubleClicked: DoubleClick?.Invoke(); break;
                    case RightReleased: OpenMenu(); break;
                    case NoticeClicked:
                        Action clicked = _noticeClicked;
                        _noticeClicked = null;
                        clicked?.Invoke();
                        break;
                }
            }
            return IntPtr.Zero;
        }

        private void OpenMenu()
        {
            MenuOpening?.Invoke();
            _menu.Placement = PlacementMode.MousePoint;
            _menu.IsOpen = true;
            // Windows closes a menu on a click elsewhere only when the menu is in front; the timer covers a refusal.
            _menuWindow = System.Windows.PresentationSource.FromVisual(_menu) is HwndSource popup ? popup.Handle : IntPtr.Zero;
            SetForegroundWindow(_menuWindow);
            _menu.Focus();
            _menuFront = GetForegroundWindow();
            _menuWatch.Start();
        }

        private void WatchMenu()
        {
            IntPtr front = GetForegroundWindow();
            if (front == _menuWindow) _menuFront = front;
            else if (front != _menuFront) _menu.IsOpen = false;
        }

        public void Dispose()
        {
            if (_window.IsDisposed) return;
            _menuWatch.Stop();
            _tryAgain.Stop();
            _menu.IsOpen = false;
            Visible = false;
            if (_added)
            {
                var data = Data(0);
                Shell_NotifyIcon(Delete, ref data);
                _added = false;
            }
            _window.Dispose();
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NotifyIconData
        {
            public int Size;
            public IntPtr Window;
            public int Id;
            public int Flags;
            public int Message;
            public IntPtr Icon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
            public int State;
            public int StateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
            public int Version;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Title;
            public int InfoFlags;
            public Guid Item;
            public IntPtr BalloonIcon;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "Shell_NotifyIconW")]
        private static extern bool Shell_NotifyIcon(int message, ref NotifyIconData data);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegisterWindowMessageW")]
        private static extern int RegisterWindowMessage(string name);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr window);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();
    }
}
