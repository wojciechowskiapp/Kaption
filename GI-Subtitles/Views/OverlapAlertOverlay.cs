// Reuse the warning window on the UI thread between overlaps. Dispose it at shutdown.

using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using GI_Subtitles.Core.Monitors;

namespace GI_Subtitles.Views
{
    internal sealed class OverlapAlertOverlay : IDisposable
    {
        [DllImport("user32.dll")]
        private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
        private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

        // IsHitTestVisible affects only WPF.
        // The HWND can still intercept drags meant for the subtitle.
        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_LAYERED = 0x00080000;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int WM_NCHITTEST = 0x0084;
        private const int HTTRANSPARENT = -1;

        private Window _window;
        private Canvas _canvas;
        private Rectangle _regionOutline;
        private Rectangle _intersectionFill;
        private Border _banner;
        private TextBlock _bannerTitle;
        private TextBlock _bannerBody;
        private HwndSource _windowSource;

        private DesktopCover _cover;
        private Action _layOut;

        public bool IsShown => _window != null && _window.IsVisible;

        // The validator supplies rectangles in physical screen pixels.
        public void Show(
            Rect regionScreenPx,
            Rect intersectionScreenPx,
            string titleText,
            string bodyText)
        {
            EnsureBuilt();
            _layOut = () =>
            {
                UpdateBanner(titleText, bodyText, regionScreenPx);
                UpdateRegionOutline(regionScreenPx);
                UpdateIntersection(intersectionScreenPx);
            };
            if (!_window.IsVisible) _cover.Refresh();
            _layOut();

            if (!_window.IsVisible)
            {
                _window.Show();
                ApplyWin32WindowStyles();
            }
        }

        public void Hide()
        {
            if (_window != null && _window.IsVisible)
                _window.Hide();
        }

        public void Dispose()
        {
            try { _windowSource?.RemoveHook(WindowMessageHook); } catch { }
            _windowSource = null;
            try { _window?.Close(); } catch { }
            _window = null;
        }

        private void EnsureBuilt()
        {
            if (_window != null) return;

            _canvas = new Canvas();

            _regionOutline = new Rectangle
            {
                Stroke = Brushes.Red,
                StrokeThickness = 3,
                Fill = new SolidColorBrush(Color.FromArgb(35, 255, 0, 0)),
                IsHitTestVisible = false,
            };
            _canvas.Children.Add(_regionOutline);

            _intersectionFill = new Rectangle
            {
                Stroke = Brushes.Red,
                StrokeThickness = 2,
                StrokeDashArray = new DoubleCollection { 4, 2 },
                Fill = new SolidColorBrush(Color.FromArgb(110, 255, 0, 0)),
                IsHitTestVisible = false,
            };
            _canvas.Children.Add(_intersectionFill);

            var bannerStack = new StackPanel { Orientation = Orientation.Vertical };
            _bannerTitle = new TextBlock
            {
                Foreground = Brushes.White,
                FontWeight = FontWeights.Bold,
                FontSize = 18,
                TextWrapping = TextWrapping.Wrap,
            };
            _bannerBody = new TextBlock
            {
                Foreground = Brushes.White,
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0),
                Opacity = 0.95,
            };
            bannerStack.Children.Add(_bannerTitle);
            bannerStack.Children.Add(_bannerBody);

            _banner = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26)),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(18, 14, 18, 14),
                MaxWidth = 680,
                Child = bannerStack,
                IsHitTestVisible = false,
                Effect = new System.Windows.Media.Effects.DropShadowEffect
                {
                    BlurRadius = 14,
                    ShadowDepth = 2,
                    Opacity = 0.45,
                    Color = Colors.Black,
                },
            };
            _canvas.Children.Add(_banner);

            _window = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                Topmost = true,
                ShowInTaskbar = false,
                ShowActivated = false,
                ResizeMode = ResizeMode.NoResize,
                IsHitTestVisible = false,
                Focusable = false,
                Content = _canvas,
                Title = "Kaption alert",
            };
            _cover = new DesktopCover(_window);
            _cover.Placed += () => _layOut?.Invoke();
        }

        private void Put(Rectangle shape, Rect screenPx)
        {
            Rect at = _cover.ToWindow(screenPx);
            shape.Width = at.Width;
            shape.Height = at.Height;
            Canvas.SetLeft(shape, at.X);
            Canvas.SetTop(shape, at.Y);
        }

        private void UpdateRegionOutline(Rect regionScreenPx)
        {
            if (regionScreenPx.IsEmpty) { _regionOutline.Visibility = Visibility.Collapsed; return; }
            _regionOutline.Visibility = Visibility.Visible;
            Put(_regionOutline, regionScreenPx);
        }

        private void UpdateIntersection(Rect intersectionScreenPx)
        {
            if (intersectionScreenPx.IsEmpty || intersectionScreenPx.Width <= 0 || intersectionScreenPx.Height <= 0)
            {
                _intersectionFill.Visibility = Visibility.Collapsed;
                return;
            }
            _intersectionFill.Visibility = Visibility.Visible;
            Put(_intersectionFill, intersectionScreenPx);
        }

        private void UpdateBanner(string title, string body, Rect regionScreenPx)
        {
            _bannerTitle.Text = title ?? string.Empty;
            _bannerBody.Text = body ?? string.Empty;

            // Measure before centring to prevent a one-frame jump.
            _banner.Measure(new Size(_banner.MaxWidth, double.PositiveInfinity));
            double bannerWidth = _banner.DesiredSize.Width;
            double bannerHeight = _banner.DesiredSize.Height;

            // The virtual desktop centre can straddle monitors.
            // Keep the banner on the region's monitor.
            var bounds = ResolveTargetScreen(regionScreenPx).Bounds;
            Rect screen = _cover.ToWindow(new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height));

            // Place the banner opposite the region
            // so the warning cannot obscure the area being fixed.
            bool placeAtTop = !regionScreenPx.IsEmpty
                && regionScreenPx.Y + regionScreenPx.Height / 2 > bounds.Y + bounds.Height / 2.0;

            Canvas.SetLeft(_banner, screen.X + (screen.Width - bannerWidth) / 2);
            Canvas.SetTop(_banner, placeAtTop ? screen.Y + 40 : screen.Bottom - bannerHeight - 60);
        }

        // Use the region's top-left pixel when it spans monitors.
        private static Screen ResolveTargetScreen(Rect regionScreenPx)
        {
            try
            {
                if (!regionScreenPx.IsEmpty)
                {
                    var anchor = new System.Drawing.Point((int)regionScreenPx.X, (int)regionScreenPx.Y);
                    foreach (var s in Screen.AllScreens)
                    {
                        if (s.Bounds.Contains(anchor)) return s;
                    }
                    var regionCenter = new System.Drawing.Point(
                        (int)(regionScreenPx.X + regionScreenPx.Width / 2),
                        (int)(regionScreenPx.Y + regionScreenPx.Height / 2));
                    Screen nearest = Screen.PrimaryScreen;
                    double bestDist = double.MaxValue;
                    foreach (var s in Screen.AllScreens)
                    {
                        double cx = s.Bounds.Left + s.Bounds.Width / 2.0;
                        double cy = s.Bounds.Top + s.Bounds.Height / 2.0;
                        double d = (cx - regionCenter.X) * (cx - regionCenter.X) + (cy - regionCenter.Y) * (cy - regionCenter.Y);
                        if (d < bestDist) { bestDist = d; nearest = s; }
                    }
                    return nearest;
                }
            }
            catch { /* fall through to primary */ }

            return Screen.PrimaryScreen;
        }

        private void ApplyWin32WindowStyles()
        {
            try
            {
                var handle = new WindowInteropHelper(_window).Handle;
                if (handle == IntPtr.Zero) return;

                // Exclude the warning from capture to prevent OCR feedback.
                SetWindowDisplayAffinity(handle, WDA_EXCLUDEFROMCAPTURE);

                // WS_EX_TRANSPARENT controls paint order and cannot guarantee click-through.
                // Handle WM_NCHITTEST as well.
                int ex = GetWindowLong(handle, GWL_EXSTYLE);
                SetWindowLong(handle, GWL_EXSTYLE,
                    ex | WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_NOACTIVATE);

                var source = HwndSource.FromHwnd(handle);
                if (!ReferenceEquals(_windowSource, source))
                {
                    try { _windowSource?.RemoveHook(WindowMessageHook); } catch { }
                    _windowSource = source;
                    _windowSource?.AddHook(WindowMessageHook);
                }
            }
            catch
            {
                // Players can still redraw the region with Ctrl+Shift+R if native setup fails.
            }
        }

        // HTTRANSPARENT lets Windows continue hit-testing the draggable subtitle underneath.
        private IntPtr WindowMessageHook(
            IntPtr hwnd,
            int message,
            IntPtr wParam,
            IntPtr lParam,
            ref bool handled)
        {
            if (IsTransparentHitTestMessage(message))
            {
                handled = true;
                return new IntPtr(HTTRANSPARENT);
            }

            return IntPtr.Zero;
        }

        internal static bool IsTransparentHitTestMessage(int message) => message == WM_NCHITTEST;
    }
}
