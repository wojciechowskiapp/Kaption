using System;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace GI_Subtitles.Core.Monitors
{
    /// <summary>
    /// Lays a window over every monitor, in physical pixels. WPF turns Left and Top into pixels with the scale of the
    /// monitor the app was started from: with another scale on the main one, such a window stood aside.
    /// </summary>
    public sealed class DesktopCover
    {
        private readonly Window _window;
        private bool _waiting;

        public DesktopCover(Window window)
        {
            _window = window;
            Desktop = VirtualDesktop();
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.SourceInitialized += (_, _) => Place();
            // WPF still resizes the window after it has told about a new scale.
            window.DpiChanged += (_, _) =>
            {
                if (_waiting) return;
                _waiting = true;
                window.Dispatcher.BeginInvoke(DispatcherPriority.Send, () => { _waiting = false; Place(); });
            };
        }

        /// <summary>The window has its place and scale. Raised before the first frame, and again when the scale changes.</summary>
        public event Action Placed;

        /// <summary>Every monitor together, in physical pixels. The origin can be negative.</summary>
        public Rectangle Desktop { get; private set; }

        public double Scale { get; private set; } = 1;

        public static Rectangle VirtualDesktop() => Screen.AllScreens.Select(s => s.Bounds).Aggregate(Rectangle.Union);

        /// <summary>For a window that is kept: the monitors may have changed since it was last shown.</summary>
        public void Refresh()
        {
            Desktop = VirtualDesktop();
            var window = new WindowInteropHelper(_window);
            if (window.Handle == IntPtr.Zero) window.EnsureHandle(); // places it as well
            else Place();
        }

        public Rect ToWindow(Rect pixels) => new(
            (pixels.X - Desktop.X) / Scale, (pixels.Y - Desktop.Y) / Scale, pixels.Width / Scale, pixels.Height / Scale);

        public Rect ToPixels(Rect inWindow) => new(
            Desktop.X + inWindow.X * Scale, Desktop.Y + inWindow.Y * Scale, inWindow.Width * Scale, inWindow.Height * Scale);

        private void Place()
        {
            // Before its first show the window has a handle but is no visual of it yet.
            IntPtr handle = new WindowInteropHelper(_window).Handle;
            if (handle == IntPtr.Zero || HwndSource.FromHwnd(handle) is not { CompositionTarget: { } target } source) return;
            SetWindowPos(source.Handle, IntPtr.Zero, Desktop.X, Desktop.Y, Desktop.Width, Desktop.Height, NoZOrder | NoActivate);
            Scale = target.TransformToDevice.M11;
            Placed?.Invoke();
        }

        private const uint NoZOrder = 0x4, NoActivate = 0x10;

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
    }
}
