using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace GI_Subtitles.Views.Shell
{
    // Respect disabled Windows animations and high contrast by skipping motion.
    public static class Motion
    {
        public const int DurationMs = 160;
        // Pictures move slower than controls.
        private const int HoverMs = 260, PictureFadeMs = 450, PictureSettleMs = 1400;
        private const double HoverZoom = 1.06, PictureZoom = 1.07;

        internal static bool? Override { get; set; }

        public static bool Allowed => Override ?? (SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast);

        private static readonly IEasingFunction Ease = Frozen(new CubicEase { EasingMode = EasingMode.EaseOut });

        private static Duration Duration => new Duration(TimeSpan.FromMilliseconds(DurationMs));

        // End on the element's own values so the animation does not override later updates.
        public static void Enter(UIElement element, double rise = 8, double fromOpacity = 0)
        {
            if (element == null || !Allowed) return;
            double to = element.GetAnimationBaseValue(UIElement.OpacityProperty) is double own ? own : 1; // not a value mid-animation
            element.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(fromOpacity, to, Duration) { EasingFunction = Ease, FillBehavior = FillBehavior.Stop });
            if (rise != 0 && Shift(element) is TranslateTransform shift)
                shift.BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(rise, 0, Duration) { EasingFunction = Ease, FillBehavior = FillBehavior.Stop });
        }

        public static void SlideFrom(UIElement knob, double distance)
        {
            if (knob == null || !Allowed || distance == 0 || !(Shift(knob) is TranslateTransform shift)) return;
            shift.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(-distance, 0, Duration) { EasingFunction = Ease, FillBehavior = FillBehavior.Stop });
        }

        /// <summary>On a tile's picture: it comes a little closer under the pointer.</summary>
        public static readonly DependencyProperty ZoomOnHoverProperty = DependencyProperty.RegisterAttached(
            "ZoomOnHover", typeof(bool), typeof(Motion), new PropertyMetadata(false, OnZoomOnHoverChanged));
        public static bool GetZoomOnHover(DependencyObject d) => (bool)d.GetValue(ZoomOnHoverProperty);
        public static void SetZoomOnHover(DependencyObject d, bool value) => d.SetValue(ZoomOnHoverProperty, value);

        private static void OnZoomOnHoverChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not Border { TemplatedParent: Control tile }) return;
            tile.MouseEnter -= OnTileHover;
            tile.MouseLeave -= OnTileHover;
            if (e.NewValue is not true) return;
            tile.MouseEnter += OnTileHover;
            tile.MouseLeave += OnTileHover;
        }

        private static void OnTileHover(object sender, MouseEventArgs e)
        {
            if (sender is Control tile && tile.Template?.FindName("art", tile) is Border art)
                Zoom(art.Background, tile.IsMouseOver ? HoverZoom : 1, HoverMs);
        }

        /// <summary>A new picture fades in and settles. Once, so an open window costs nothing afterwards.</summary>
        internal static void Settle(Brush picture)
        {
            if (!Allowed || picture is not { IsFrozen: false }) return;
            picture.BeginAnimation(Brush.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(PictureFadeMs)) { EasingFunction = Ease, FillBehavior = FillBehavior.Stop });
            Zoom(picture, 1, PictureSettleMs, from: PictureZoom);
        }

        private static void Zoom(Brush picture, double to, int ms, double? from = null)
        {
            if (!Allowed || picture is not { IsFrozen: false }) return;
            if (picture.RelativeTransform is not ScaleTransform { IsFrozen: false } scale)
                picture.RelativeTransform = scale = new ScaleTransform(1, 1, 0.5, 0.5);
            var move = new DoubleAnimation { From = from, To = to, Duration = TimeSpan.FromMilliseconds(ms), EasingFunction = Ease };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, move);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, move);
        }

        private static TranslateTransform Shift(UIElement element)
        {
            if (element.RenderTransform is TranslateTransform own && !own.IsFrozen) return own;
            if (element.RenderTransform != null && element.RenderTransform != Transform.Identity) return null;
            var shift = new TranslateTransform();
            element.RenderTransform = shift;
            return shift;
        }

        private static T Frozen<T>(T freezable) where T : Freezable
        {
            freezable.Freeze();
            return freezable;
        }

        public static readonly DependencyProperty SlideKnobProperty = DependencyProperty.RegisterAttached(
            "SlideKnob", typeof(bool), typeof(Motion), new PropertyMetadata(false, OnSlideKnobChanged));
        public static bool GetSlideKnob(DependencyObject d) => (bool)d.GetValue(SlideKnobProperty);
        public static void SetSlideKnob(DependencyObject d, bool value) => d.SetValue(SlideKnobProperty, value);

        private static void OnSlideKnobChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (!(d is CheckBox box)) return;
            box.Checked -= OnToggled;
            box.Unchecked -= OnToggled;
            if (e.NewValue is true)
            {
                box.Checked += OnToggled;
                box.Unchecked += OnToggled;
            }
        }

        // Animate only player input.
        // Loading or synchronizing settings should leave the switch still.
        private static void OnToggled(object sender, RoutedEventArgs e)
        {
            if (sender is CheckBox box && box.IsLoaded && (box.IsMouseOver || box.IsKeyboardFocusWithin)) Toggled(box);
        }

        internal static void Toggled(CheckBox box)
        {
            if (!(box.Template?.FindName("knob", box) is FrameworkElement knob) || !(knob.Parent is FrameworkElement track)) return;
            double travel = Math.Max(0, track.ActualWidth - knob.ActualWidth - 2 * Math.Max(knob.Margin.Left, knob.Margin.Right));
            SlideFrom(knob, box.IsChecked == true ? travel : -travel);
        }
    }
}
