using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace GI_Subtitles.Views
{
    // Scroll overflowing tabs sideways and fade only the edges with more content.
    public static class HorizontalOverflow
    {
        public const double FadeWidth = 16;
        private const double DragThreshold = 6;

        public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
            "IsEnabled", typeof(bool), typeof(HorizontalOverflow), new PropertyMetadata(false, OnIsEnabledChanged));

        public static bool GetIsEnabled(DependencyObject d) => (bool)d.GetValue(IsEnabledProperty);
        public static void SetIsEnabled(DependencyObject d, bool value) => d.SetValue(IsEnabledProperty, value);

        private static readonly DependencyPropertyKey CanScrollLeftKey = DependencyProperty.RegisterAttachedReadOnly(
            "CanScrollLeft", typeof(bool), typeof(HorizontalOverflow), new PropertyMetadata(false));
        public static readonly DependencyProperty CanScrollLeftProperty = CanScrollLeftKey.DependencyProperty;
        public static bool GetCanScrollLeft(DependencyObject d) => (bool)d.GetValue(CanScrollLeftProperty);

        private static readonly DependencyPropertyKey CanScrollRightKey = DependencyProperty.RegisterAttachedReadOnly(
            "CanScrollRight", typeof(bool), typeof(HorizontalOverflow), new PropertyMetadata(false));
        public static readonly DependencyProperty CanScrollRightProperty = CanScrollRightKey.DependencyProperty;
        public static bool GetCanScrollRight(DependencyObject d) => (bool)d.GetValue(CanScrollRightProperty);

        private static readonly DependencyProperty DragProperty = DependencyProperty.RegisterAttached(
            "Drag", typeof(DragState), typeof(HorizontalOverflow), new PropertyMetadata(null));

        private sealed class DragState
        {
            public Point Start;
            public double Offset;
            public bool Moving;
        }

        private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (!(d is ScrollViewer sv)) return;
            sv.ScrollChanged -= OnScrollChanged;
            sv.SizeChanged -= OnSizeChanged;
            sv.PreviewMouseWheel -= OnWheel;
            sv.PreviewMouseLeftButtonDown -= OnDown;
            sv.PreviewMouseMove -= OnMove;
            sv.PreviewMouseLeftButtonUp -= OnUp;
            sv.LostMouseCapture -= OnLostCapture;
            if (!(bool)e.NewValue) return;
            sv.ScrollChanged += OnScrollChanged;
            sv.SizeChanged += OnSizeChanged;
            sv.PreviewMouseWheel += OnWheel;
            sv.PreviewMouseLeftButtonDown += OnDown;
            sv.PreviewMouseMove += OnMove;
            sv.PreviewMouseLeftButtonUp += OnUp;
            sv.LostMouseCapture += OnLostCapture;
            sv.PanningMode = PanningMode.HorizontalOnly;
        }

        private static void OnScrollChanged(object sender, ScrollChangedEventArgs e) => Refresh((ScrollViewer)sender);
        private static void OnSizeChanged(object sender, SizeChangedEventArgs e) => Refresh((ScrollViewer)sender);

        public static void Refresh(ScrollViewer sv)
        {
            if (sv == null) return;
            bool left = sv.HorizontalOffset > 0.5;
            bool right = sv.HorizontalOffset < sv.ScrollableWidth - 0.5;
            if (GetCanScrollLeft(sv) != left) sv.SetValue(CanScrollLeftKey, left);
            if (GetCanScrollRight(sv) != right) sv.SetValue(CanScrollRightKey, right);
            sv.OpacityMask = left || right ? EdgeFade(sv.ActualWidth, left, right) : null;
        }

        private static Brush EdgeFade(double width, bool left, bool right)
        {
            if (width <= FadeWidth * 2) return null;
            double f = FadeWidth / width;
            var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
            brush.GradientStops.Add(new GradientStop(left ? Colors.Transparent : Colors.Black, 0));
            brush.GradientStops.Add(new GradientStop(Colors.Black, f));
            brush.GradientStops.Add(new GradientStop(Colors.Black, 1 - f));
            brush.GradientStops.Add(new GradientStop(right ? Colors.Transparent : Colors.Black, 1));
            brush.Freeze();
            return brush;
        }

        public static void ScrollIntoView(ScrollViewer sv, FrameworkElement item)
        {
            if (sv == null || item == null || !sv.IsAncestorOf(item) || sv.ScrollableWidth <= 0) return;
            double x;
            try { x = item.TransformToAncestor(sv).Transform(new Point(0, 0)).X; }
            catch (InvalidOperationException) { return; } // not in the tree yet
            double margin = FadeWidth + 8;
            double overLeft = margin - x;
            double overRight = x + item.ActualWidth + margin - sv.ViewportWidth;
            if (overLeft > 0) sv.ScrollToHorizontalOffset(sv.HorizontalOffset - overLeft);
            else if (overRight > 0) sv.ScrollToHorizontalOffset(sv.HorizontalOffset + overRight);
        }

        public static void Page(ScrollViewer sv, int direction)
        {
            if (sv == null) return;
            sv.ScrollToHorizontalOffset(sv.HorizontalOffset + Math.Sign(direction) * Math.Max(48, sv.ViewportWidth * 0.7));
        }

        // Use the wheel for horizontal overflow only when the row cannot fit.
        private static void OnWheel(object sender, MouseWheelEventArgs e)
        {
            var sv = (ScrollViewer)sender;
            if (sv.ScrollableWidth <= 0) return;
            sv.ScrollToHorizontalOffset(sv.HorizontalOffset - e.Delta / 3.0);
            e.Handled = true;
        }

        private static void OnDown(object sender, MouseButtonEventArgs e)
        {
            var sv = (ScrollViewer)sender;
            if (sv.ScrollableWidth <= 0) return;
            sv.SetValue(DragProperty, new DragState { Start = e.GetPosition(sv), Offset = sv.HorizontalOffset });
        }

        private static void OnMove(object sender, MouseEventArgs e)
        {
            var sv = (ScrollViewer)sender;
            if (!(sv.GetValue(DragProperty) is DragState drag)) return;
            if (e.LeftButton != MouseButtonState.Pressed) { sv.ClearValue(DragProperty); return; }
            double dx = e.GetPosition(sv).X - drag.Start.X;
            if (!drag.Moving)
            {
                if (Math.Abs(dx) < DragThreshold) return;
                drag.Moving = true;
                sv.CaptureMouse(); // the tab under the pointer loses its press: a drag is never a click
            }
            sv.ScrollToHorizontalOffset(drag.Offset - dx);
            e.Handled = true;
        }

        private static void OnUp(object sender, MouseButtonEventArgs e)
        {
            var sv = (ScrollViewer)sender;
            if (!(sv.GetValue(DragProperty) is DragState drag)) return;
            sv.ClearValue(DragProperty);
            if (!drag.Moving) return;
            sv.ReleaseMouseCapture();
            e.Handled = true;
        }

        // A tab losing capture to its row also bubbles this event.
        // Only the row losing capture ends a drag.
        private static void OnLostCapture(object sender, MouseEventArgs e)
        {
            var sv = (ScrollViewer)sender;
            if (ReferenceEquals(e.OriginalSource, sv) && sv.GetValue(DragProperty) is DragState drag && drag.Moving)
                sv.ClearValue(DragProperty);
        }
    }
}
