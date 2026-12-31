using System;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using GI_Subtitles.Core.Monitors;

namespace Screenshot
{
    public static class Screenshot
    {
        // Region coordinates are physical screen pixels.
        public static BitmapSource CaptureRegion(Rect region)
        {
            using (var bitmap = new System.Drawing.Bitmap(
                (int)region.Width,
                (int)region.Height,
                System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                using (var g = System.Drawing.Graphics.FromImage(bitmap))
                {
                    g.CopyFromScreen(
                        (int)region.Left,
                        (int)region.Top,
                        0, 0,
                        bitmap.Size,
                        System.Drawing.CopyPixelOperation.SourceCopy);
                }

                return Freeze(bitmap);
            }
        }

        private static BitmapSource Freeze(System.Drawing.Bitmap bitmap)
        {
            var hBitmap = bitmap.GetHbitmap();
            try
            {
                var source = Imaging.CreateBitmapSourceFromHBitmap(
                    hBitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                return source;
            }
            finally { DeleteObject(hBitmap); }
        }

        // Freeze the frame at the virtual desktop origin, which can be negative.
        public static Rect PickSnapshot(out BitmapSource pixels, out System.Drawing.Point origin,
            Func<System.Drawing.Rectangle, System.Drawing.Bitmap> capture = null) =>
            GetRegion(null, out pixels, out origin, capture);

        // The overlap callback and final selection both use physical screen pixels.
        // Red warns of overlap.
        public static Rect GetRegion(Func<Rect, bool> overlapPredicate) => GetRegion(overlapPredicate, out _, out _);

        private static Rect GetRegion(Func<Rect, bool> overlapPredicate, out BitmapSource pixels, out System.Drawing.Point origin,
            Func<System.Drawing.Rectangle, System.Drawing.Bitmap> capture = null)
        {
            SelectionLog.Write("A new area is being marked.");
            foreach (var screen in Screen.AllScreens)
                SelectionLog.Write($"Screen: {screen.DeviceName}, Main screen: {screen.Primary}, Bounds: {screen.Bounds}");

            // A single frozen capture preserves tooltips that disappear on movement
            // or focus loss, even across monitors.
            var desktop = DesktopCover.VirtualDesktop();
            origin = desktop.Location;
            if (capture == null) pixels = CaptureRegion(new Rect(desktop.X, desktop.Y, desktop.Width, desktop.Height));
            else
            {
                using var shot = capture(desktop);
                pixels = shot == null ? null : Freeze(shot);
                if (pixels == null) return Rect.Empty;
            }

            var options = new ScreenshotOptions();
            var window = new RegionSelectionWindow
            {
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                Topmost = true,
                ShowInTaskbar = false,
                BorderThickness = new Thickness(0),
                BackgroundImage =
                {
                    Source = pixels,
                    Opacity = options.BackgroundOpacity
                },
                InnerBorder = { BorderBrush = options.SelectionRectangleBorderBrush },
            };

            // Cache brushes to avoid allocating on every mouse move.
            if (overlapPredicate != null)
            {
                var safeBrush = options.SelectionRectangleBorderBrush ?? System.Windows.Media.Brushes.Red;
                var overlapBrush = System.Windows.Media.Brushes.Red;
                var safeSolid = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(0x32, 0xCD, 0x32));
                safeSolid.Freeze();
                // Use green for safe selections unless the caller supplied a custom brush.
                // Reserve red for overlap.
                if (ReferenceEquals(options.SelectionRectangleBorderBrush, System.Windows.Media.Brushes.Red))
                    safeBrush = safeSolid;

                window.SetBorderBrush(safeBrush);

                window.SelectionChanged += proposed =>
                {
                    try
                    {
                        // Skip empty rectangles before the drag has area.
                        if (proposed.Width <= 1 || proposed.Height <= 1) return;
                        window.SetBorderBrush(overlapPredicate(proposed) ? overlapBrush : safeBrush);
                    }
                    catch (Exception ex)
                    {
                        SelectionLog.Write($"Overlap predicate threw: {ex.Message}");
                    }
                };
            }

            window.ShowDialog();

            if (window.SelectedRegion is not { } region)
            {
                SelectionLog.Write("User cancelled the screenshot");
                return Rect.Empty;
            }

            SelectionLog.Write($"User selected region: X={region.X}, Y={region.Y}, W={region.Width}, H={region.Height}");
            return region;
        }

        [System.Runtime.InteropServices.DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);
    }
}
