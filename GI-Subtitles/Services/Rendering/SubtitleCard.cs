using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace GI_Subtitles.Services.Rendering
{
    // The overlay and preview share this panel. Keep SubtitleText and HeaderText names for the renderer.
    // Draw the panel directly so it can resize from the dialogue edge and darken over bright scenes.
    public class SubtitleCard : Border
    {
        public OutlinedTextBlock HeaderText { get; }
        public Border HeaderPill { get; }
        public OutlinedTextBlock WordText { get; }
        public Border WordPill { get; }
        public OutlinedTextBlock SubtitleText { get; }

        /// <summary>The panel's drawn size while it follows a size change (NaN = the control's own size).</summary>
        public static readonly DependencyProperty PanelWidthProperty = DependencyProperty.Register(
            nameof(PanelWidth), typeof(double), typeof(SubtitleCard),
            new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty PanelHeightProperty = DependencyProperty.Register(
            nameof(PanelHeight), typeof(double), typeof(SubtitleCard),
            new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));

        /// <summary>Brightness of the scene behind the panel, 0 (dark) to 1 (bright); the panel darkens above about 0.55.</summary>
        public static readonly DependencyProperty BackdropLuminanceProperty = DependencyProperty.Register(
            nameof(BackdropLuminance), typeof(double), typeof(SubtitleCard),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

        /// <summary>The panel lies on the game's own text: instead of the player's background it wears the colours of the scene behind it.</summary>
        public static readonly DependencyProperty CoversGameTextProperty = DependencyProperty.Register(
            nameof(CoversGameText), typeof(bool), typeof(SubtitleCard),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
        public bool CoversGameText { get => (bool)GetValue(CoversGameTextProperty); set => SetValue(CoversGameTextProperty, value); }

        public double PanelWidth { get => (double)GetValue(PanelWidthProperty); set => SetValue(PanelWidthProperty, value); }
        public double PanelHeight { get => (double)GetValue(PanelHeightProperty); set => SetValue(PanelHeightProperty, value); }
        public double BackdropLuminance { get => (double)GetValue(BackdropLuminanceProperty); set => SetValue(BackdropLuminanceProperty, value); }

        /// <summary>The panel grows upward (bottom edge fixed), as when it sits above the game's dialogue.</summary>
        public bool GrowsUpward { get; set; } = true;
        /// <summary>Follow size changes smoothly (off in the Settings preview's static renders and when motion is reduced).</summary>
        public bool SmoothResize { get; set; } = true;
        public bool AutoDarken { get; private set; } = true;
        public OverlayStyle Look { get; private set; } = OverlayStyle.Default;

        private Color _speakerHue = Colors.Transparent;
        private bool _hasSpeakerHue;
        private Size _lastSize;
        private readonly NameRow _nameRow;
        private bool _tagOnly;

        public bool ShowsOnlyTheTag => _tagOnly;

        public SubtitleCard()
        {
            Cursor = Cursors.Hand;
            HorizontalAlignment = HorizontalAlignment.Center;
            VerticalAlignment = VerticalAlignment.Center;
            SnapsToDevicePixels = true;
            Background = OverlayTokens.Brush(OverlayTokens.Panel, (byte)SubtitleOverlayDefaults.BackgroundOpacity);

            HeaderText = new OutlinedTextBlock
            {
                Name = "HeaderText",
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                Visibility = Visibility.Collapsed,
            };
            HeaderPill = new Border
            {
                Name = "HeaderPill",
                Child = HeaderText,
                HorizontalAlignment = HorizontalAlignment.Center,
                Visibility = Visibility.Collapsed,
                SnapsToDevicePixels = true,
            };
            WordText = new OutlinedTextBlock { Name = "WordText", TextWrapping = TextWrapping.NoWrap };
            WordPill = new Border { Name = "WordPill", Child = WordText, Visibility = Visibility.Collapsed, SnapsToDevicePixels = true };
            _nameRow = new NameRow(HeaderPill, WordPill);
            SubtitleText = new OutlinedTextBlock
            {
                Name = "SubtitleText",
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                BalanceLines = true,
            };

            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(_nameRow);
            stack.Children.Add(SubtitleText);
            Child = stack;

            var visibility = DependencyPropertyDescriptor.FromProperty(VisibilityProperty, typeof(OutlinedTextBlock));
            var text = DependencyPropertyDescriptor.FromProperty(OutlinedTextBlock.TextProperty, typeof(OutlinedTextBlock));
            visibility.AddValueChanged(HeaderText, (_, __) => SyncHeaderPill());
            text.AddValueChanged(HeaderText, (_, __) => SyncHeaderPill());
            text.AddValueChanged(SubtitleText, (_, __) => SyncTagOnly());

            ApplyStyle(OverlayStyle.Default);
        }

        private void SyncHeaderPill()
        {
            HeaderPill.Visibility = HeaderText.Visibility == Visibility.Visible && !string.IsNullOrEmpty(HeaderText.Text) && !_inTheGamesLine
                ? Visibility.Visible : Visibility.Collapsed;
            SyncTagOnly();
        }

        /// <summary>A tag with no line under it ("Słówka": this line has no word to teach) sits in a panel of its own size.</summary>
        private void SyncTagOnly()
        {
            bool tagOnly = HeaderPill.Visibility == Visibility.Visible && string.IsNullOrEmpty(SubtitleText.Text);
            if (tagOnly == _tagOnly) return;
            _tagOnly = tagOnly;
            ApplyTagOnly();
        }

        private void ApplyTagOnly()
        {
            SubtitleText.Height = _tagOnly ? 0 : double.NaN;
            Padding = _tagOnly ? new Thickness(9 * Look.Scale, 6 * Look.Scale, 9 * Look.Scale, 0) : Look.Padding;
        }

        /// <summary>The height of a text of one row at the size set now.</summary>
        public double LineHeight(double pixelsPerDip) => OutlinedTextBlock.MeasureText("Ag", SubtitleText.FontSize, SubtitleText.FontFamily,
            SubtitleText.FontWeight, FontStyles.Normal, double.PositiveInfinity, SubtitleText.StrokeThickness, pixelsPerDip).Height;

        private bool _inTheGamesLine;
        private double _shadeAbove = ShadeY, _shadeLeft = ShadeX;

        /// <summary>
        /// The text starts in the game's first row, whatever else changes. The speaker's name is not repeated: the game's own one stands
        /// right above. <paramref name="above"/> is how far the background may fade out upwards without touching it. With
        /// <paramref name="nameBeside"/> the name stands before the line: the text starts at the left edge, and nothing fades out over the name.
        /// </summary>
        public void StandInTheGamesLine(double paddingTop, double above, bool nameBeside = false)
        {
            _inTheGamesLine = true;
            SubtitleText.ShadeLetters = true;
            _shadeAbove = Math.Clamp(above, 0, ShadeY);
            _shadeLeft = nameBeside ? 0 : ShadeX;
            SetTextToTheLeft(nameBeside);
            SyncHeaderPill();
            if (WordPill.Visibility == Visibility.Visible) PlaceNameRow(under: true);
            ((StackPanel)Child).VerticalAlignment = VerticalAlignment.Top;
            // A tall name box can reach into the whitespace above the first glyph.
            // Trim that whitespace at the name instead of pushing the words down.
            Child.ClipToBounds = paddingTop < 0;
            SubtitleText.Margin = new Thickness(0, Math.Min(0, paddingTop), 0, 0);
            Padding = new Thickness(Look.Padding.Left, Math.Max(0, paddingTop), Look.Padding.Right, 4);
        }

        // The panel can grow while the game types. Words set to the left stay where they are.
        private void SetTextToTheLeft(bool left)
        {
            SubtitleText.TextAlignment = left ? TextAlignment.Left : TextAlignment.Center;
            SubtitleText.HorizontalAlignment = left ? HorizontalAlignment.Left : HorizontalAlignment.Center;
        }

        public void LeaveTheGamesLine()
        {
            if (!_inTheGamesLine) return;
            _inTheGamesLine = false;
            SubtitleText.ShadeLetters = false;
            SetBody(null, 1);
            HorizontalAlignment = HorizontalAlignment.Center;
            VerticalAlignment = VerticalAlignment.Center;
            RenderTransform = Transform.Identity;
            SceneFrame = default;
            Child.ClipToBounds = false;
            SubtitleText.Margin = default;
            (_shadeAbove, _shadeLeft) = (ShadeY, ShadeX);
            SetTextToTheLeft(false);
            ((StackPanel)Child).VerticalAlignment = VerticalAlignment.Center;
            SyncHeaderPill();
            if (WordPill.Visibility == Visibility.Visible) PlaceNameRow(under: HeaderPill.Visibility != Visibility.Visible && !GrowsUpward);
            ApplyTagOnly();
        }

        private System.Drawing.Rectangle[] _body;
        private double _sceneScale;
        private ScenePatch _patch;
        internal bool ShowingPatch => _patch != null;

        internal void SetBody(DialogueSpot spot, double scale)
        {
            if (_body == spot?.Body && _sceneScale == scale) return;
            _body = spot?.Body;
            _sceneScale = scale;
            ShowPatch(null);
            InvalidateVisual();
        }

        internal void ShowPatch(ScenePatch patch)
        {
            if (_patch == patch) return;
            _patch = patch;
            InvalidateVisual();
        }

        private byte[] _scene;
        private readonly System.Collections.Generic.Dictionary<(Rect Area, Rect Frame), ImageSource> _scenePictures = []; // one for each row, empty after a change of the colours
        internal Rect SceneFrame { get; set; }

        /// <summary>Shows the colours of the scene behind the panel (<see cref="SceneBackdrop"/>). Repaints, and returns true, only when the change can be seen.</summary>
        internal bool ShowScene(byte[] cells)
        {
            if (_scene == null) _scene = (byte[])cells.Clone();
            else if (!SceneBackdrop.Follow(_scene, cells)) return false;
            _scenePictures.Clear();
            if (CoversGameText) InvalidateVisual();
            return true;
        }

        // Add the word pair beside the name or on the free edge so the current subtitle stays put.
        // Skip a pair that would widen an already visible panel.
        public bool ShowPair(string pair, bool lineIsUp, double room)
        {
            HidePair();
            if (string.IsNullOrEmpty(pair)) return false;
            bool named = HeaderPill.Visibility == Visibility.Visible;
            PlaceNameRow(under: !named && !GrowsUpward);
            WordText.Text = pair;
            WordPill.Visibility = Visibility.Visible;
            if (lineIsUp) room = DesiredSize.Width - Padding.Left - Padding.Right;
            if (_nameRow.WidthWithPair() <= room) return true;
            HidePair();
            return false;
        }

        public void HidePair()
        {
            WordPill.Visibility = Visibility.Collapsed;
            WordText.Text = string.Empty;
            PlaceNameRow(under: false);
        }

        /// <summary>
        /// The size of what the panel shows now. A new text marks only itself for measuring, so a plain Measure of the panel
        /// would answer with the size of the line before.
        /// </summary>
        public Size MeasureNow(double width)
        {
            foreach (UIElement part in new UIElement[] { HeaderPill, WordPill, _nameRow, Child, this }) part.InvalidateMeasure();
            Measure(new Size(width, double.PositiveInfinity));
            return DesiredSize;
        }

        private bool NameRowIsUnder => ((StackPanel)Child).Children.IndexOf(_nameRow) != 0;

        private void PlaceNameRow(bool under)
        {
            WordPill.Margin = under ? new Thickness(0, HeaderPill.Margin.Bottom, 0, 0) : HeaderPill.Margin;
            if (under == NameRowIsUnder) return;
            var parts = ((StackPanel)Child).Children;
            parts.Remove(_nameRow);
            parts.Insert(under ? parts.IndexOf(SubtitleText) + 1 : 0, _nameRow);
        }

        private sealed class NameRow : Panel
        {
            private const double Gap = 8;
            private readonly UIElement _name, _pair;

            public NameRow(UIElement name, UIElement pair)
            {
                Children.Add(_name = name);
                Children.Add(_pair = pair);
            }

            private bool Named => _name.Visibility == Visibility.Visible;
            private bool Paired => _pair.Visibility == Visibility.Visible;

            /// <summary>As much is kept free on the left as the pair takes on the right: the name stays in the middle.</summary>
            private double RowWidth(double name, double pair) => !Paired ? name : !Named ? pair : name + 2 * (Gap + pair);

            public double WidthWithPair()
            {
                var free = new Size(double.PositiveInfinity, double.PositiveInfinity);
                _name.Measure(free);
                _pair.Measure(free);
                return RowWidth(_name.DesiredSize.Width, _pair.DesiredSize.Width);
            }

            protected override Size MeasureOverride(Size available)
            {
                _name.Measure(available);
                _pair.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                double width = RowWidth(_name.DesiredSize.Width, _pair.DesiredSize.Width);
                return new Size(Math.Min(width, available.Width), Named ? _name.DesiredSize.Height : _pair.DesiredSize.Height);
            }

            protected override Size ArrangeOverride(Size final)
            {
                double name = _name.DesiredSize.Width, pair = _pair.DesiredSize.Width;
                _name.Arrange(new Rect((final.Width - name) / 2, 0, name, final.Height));
                _pair.Arrange(new Rect(Named ? (final.Width + name) / 2 + Gap : (final.Width - pair) / 2, 0, pair, final.Height));
                return final;
            }
        }

        public void ApplyStyle(OverlayStyle style)
        {
            style ??= OverlayStyle.Default;
            Look = style;
            AutoDarken = style.AutoDarken;
            var family = OverlayFonts.Resolve(style.FontFamily);
            var outline = OverlayTokens.Brush(OverlayTokens.Outline);
            var shadow = OverlayTokens.Brush(OverlayTokens.Shadow);

            SubtitleText.FontFamily = family;
            SubtitleText.FontWeight = style.Weight;
            SubtitleText.LetterSpacing = style.Tracking;
            SubtitleText.StrokeBrush = outline;
            SubtitleText.StrokeThickness = style.StrokeThickness;
            SubtitleText.ShadowBrush = shadow;
            SubtitleText.ShadowOffset = style.ShadowOffset;
            SubtitleText.Foreground = OverlayTokens.Brush(OverlayTokens.Text);

            HeaderText.FontFamily = family;
            HeaderText.FontWeight = FontWeights.SemiBold;
            HeaderText.LetterSpacing = 0.01 + style.LetterSpacing / 2;
            HeaderText.StrokeBrush = outline;
            HeaderText.StrokeThickness = Math.Round(style.StrokeThickness * 0.6, 2);
            HeaderText.ShadowBrush = null;

            WordText.FontFamily = family;
            WordText.FontWeight = HeaderText.FontWeight;
            WordText.LetterSpacing = HeaderText.LetterSpacing;
            WordText.StrokeBrush = outline;
            WordText.StrokeThickness = HeaderText.StrokeThickness;
            WordText.Foreground = OverlayTokens.Brush(OverlayTokens.WordText);

            CornerRadius = new CornerRadius(style.CornerRadius);
            HeaderPill.Padding = new Thickness(8 * style.Scale, 1 * style.Scale, 8 * style.Scale, 2 * style.Scale);
            HeaderPill.Margin = new Thickness(0, 0, 0, 6 * style.Scale);
            WordPill.Padding = new Thickness(7 * style.Scale, Math.Max(0, HeaderPill.Padding.Top - 1), 7 * style.Scale, Math.Max(0, HeaderPill.Padding.Bottom - 1));
            PlaceNameRow(NameRowIsUnder);
            WordPill.BorderThickness = new Thickness(1);
            WordPill.Background = OverlayTokens.Brush(OverlayTokens.WordFill);
            WordPill.BorderBrush = OverlayTokens.Brush(OverlayTokens.WordEdge);
            ApplyTagOnly();
            Background = OverlayTokens.Brush(OverlayTokens.Panel, (byte)Math.Clamp(style.BackgroundOpacity, 0, 255));
            ApplySpeakerTint();
            SetTextSize(style.Size);
        }

        // Scale both the face and speaker tag with the effective font size after shrinking.
        public void SetTextSize(double size)
        {
            double face = OverlayFonts.FaceScale(Look.FontFamily);
            SubtitleText.FontSize = Math.Max(1, size * face);
            HeaderText.FontSize = Math.Max(11, Math.Round(size * 0.68)) * face;
            WordText.FontSize = HeaderText.FontSize;
        }

        public void SetSpeakerHue(Color? hue)
        {
            _hasSpeakerHue = hue.HasValue;
            _speakerHue = hue ?? Colors.Transparent;
            ApplySpeakerTint();
        }

        private void ApplySpeakerTint()
        {
            if (_hasSpeakerHue)
            {
                var h = _speakerHue;
                HeaderPill.Background = OverlayTokens.Brush(h, 0x3D);
                HeaderPill.BorderBrush = OverlayTokens.Brush(h, 0x66);
                HeaderPill.BorderThickness = new Thickness(1);
                HeaderText.Foreground = OverlayTokens.Brush(Color.FromRgb(
                    (byte)(h.R + (255 - h.R) * 0.45), (byte)(h.G + (255 - h.G) * 0.45), (byte)(h.B + (255 - h.B) * 0.45)));
            }
            else
            {
                HeaderPill.Background = OverlayTokens.Brush(OverlayTokens.NameFill);
                HeaderPill.BorderBrush = null;
                HeaderPill.BorderThickness = new Thickness(0);
                HeaderText.Foreground = OverlayTokens.Brush(OverlayTokens.NameText);
            }
            double pillHeight = HeaderText.FontSize * 1.4 + HeaderPill.Padding.Top + HeaderPill.Padding.Bottom;
            HeaderPill.CornerRadius = new CornerRadius(Math.Max(4, pillHeight / 2));
            WordPill.CornerRadius = HeaderPill.CornerRadius;
        }

        public Brush EffectivePanelBrush()
        {
            if (Background is not SolidColorBrush solid) return Background;
            byte a = PanelAlpha(solid.Color.A, BackdropLuminance);
            return a == solid.Color.A ? solid : OverlayTokens.Brush(Color.FromArgb(a, solid.Color.R, solid.Color.G, solid.Color.B));
        }

        private byte PanelAlpha(byte saved, double luminance) => AutoDarken ? DarkenedAlpha(saved, luminance) : saved;

        private const int VisibleAlphaStep = 6;
        private double _settledOn;

        /// <summary>
        /// Follows the scene's brightness. A change nobody could see repaints nothing:
        /// the animation draws the whole transparent window at the screen's refresh rate.
        /// </summary>
        internal void SettleOnBackdrop(double luminance)
        {
            byte saved = Background is SolidColorBrush solid ? solid.Color.A : byte.MaxValue;
            if (Math.Abs(PanelAlpha(saved, luminance) - PanelAlpha(saved, _settledOn)) < VisibleAlphaStep) return;
            _settledOn = luminance;
            BeginAnimation(BackdropLuminanceProperty, new DoubleAnimation(luminance, Fade(300)));
        }

        // Luminance ranges from 0 to 1. Increase alpha smoothly
        // to 232 (91%) without lightening the saved tint.
        public static byte DarkenedAlpha(byte saved, double luminance)
        {
            const double from = 0.55, to = 0.85, max = 232;
            if (saved >= max || double.IsNaN(luminance)) return saved;
            double t = Math.Clamp((luminance - from) / (to - from), 0, 1);
            t = t * t * (3 - 2 * t);
            return (byte)Math.Round(saved + (max - saved) * t);
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = RenderSize.Width, h = RenderSize.Height;
            if (w <= 0 || h <= 0) return;
            double pw = double.IsNaN(PanelWidth) ? w : PanelWidth;
            double ph = double.IsNaN(PanelHeight) ? h : PanelHeight;
            var rect = new Rect((w - pw) / 2, GrowsUpward ? h - ph : 0, Math.Max(0, pw), Math.Max(0, ph));
            if (CoversGameText && (_scene != null || _body != null)) DrawSceneBehind(dc, rect);
            else DrawPanel(dc, rect);
            if (Look.Mark && !_tagOnly) DrawMark(dc, rect);
        }

        private void DrawPanel(DrawingContext dc, Rect rect)
        {
            double r = Math.Min(CornerRadius.TopLeft, Math.Min(rect.Width, rect.Height) / 2);
            Pen pen = null;
            if (BorderBrush != null && BorderThickness.Left > 0)
            {
                double t = BorderThickness.Left;
                pen = new Pen(BorderBrush, t);
                rect.Inflate(-t / 2, -t / 2);
            }
            dc.DrawRoundedRectangle(EffectivePanelBrush(), pen, rect, r, r);
        }

        /// <summary>How far the background reaches past the panel on the game's text, in DIPs.</summary>
        public const double ShadeX = 90, ShadeY = 10;

        /// <summary>The part of the screen that the background covers for a panel in <paramref name="panel"/>, in pixels.</summary>
        internal System.Drawing.Rectangle SceneArea(System.Drawing.Rectangle panel, double scale) => System.Drawing.Rectangle.FromLTRB(
            (int)(panel.Left - _shadeLeft * scale), (int)(panel.Top - _shadeAbove * scale), (int)(panel.Right + ShadeX * scale), (int)(panel.Bottom + ShadeY * scale));

        /// <summary>White letters keep a contrast of 7 to 1 on a scene this bright, and with an outline they need less.</summary>
        internal double BrightestScene => Look.StrokeThickness > 0 ? 0.18 : 0.1;

        // The game's letters are gone under it. Around it the background fades out, so it has no edge and looks like the game's own.
        private void DrawSceneBehind(DrawingContext dc, Rect panel)
        {
            if (_body is { Length: > 0 })
            {
                Rect At(System.Drawing.Rectangle r) => new(SceneFrame.X + r.X / _sceneScale, SceneFrame.Y + r.Y / _sceneScale,
                    r.Width / _sceneScale, r.Height / _sceneScale);
                if (_patch?.Picture != null) dc.DrawImage(_patch.Picture, At(_patch.Bounds));
                else
                {
                    foreach (var row in _body)
                    {
                        var box = At(row);
                        double left = Math.Min(24, Math.Max(0, box.Left + _shadeLeft));
                        double above = Math.Min(6, Math.Max(0, box.Top + _shadeAbove));
                        DrawColours(dc, new Rect(box.X - left, box.Y - above, box.Width + left + 24, box.Height + above + 6),
                            left, 24, above, 6);
                    }
                }
                return;
            }
            var area = new Rect(panel.X - _shadeLeft, panel.Y - _shadeAbove, panel.Width + _shadeLeft + ShadeX, panel.Height + _shadeAbove + ShadeY);
            DrawColours(dc, area, _shadeLeft, ShadeX, _shadeAbove, ShadeY);
        }

        private void DrawColours(DrawingContext dc, Rect area, double left, double right, double above, double below)
        {
            if (!_scenePictures.TryGetValue((area, SceneFrame), out var picture))
            {
                if (_scenePictures.Count >= 8) _scenePictures.Clear();
                var (columns, rows, pixels) = SceneBackdrop.Paint(_scene ?? NeutralScene(), area.Width, area.Height,
                    left, right, above, below, new Rect(SceneFrame.X - area.X - left, SceneFrame.Y - area.Y - above, SceneFrame.Width, SceneFrame.Height));
                picture = BitmapSource.Create(columns, rows, 96, 96, PixelFormats.Pbgra32, null, pixels, columns * 4);
                picture.Freeze();
                _scenePictures[(area, SceneFrame)] = picture;
            }
            dc.DrawImage(picture, area);
        }

        private static byte[] NeutralScene()
        {
            var cells = new byte[SceneBackdrop.Bytes];
            Array.Fill(cells, (byte)56);
            return cells;
        }

        // Draw the mark with the panel so both fade and mask together.
        // Wait for enough width to avoid covering text.
        private void DrawMark(DrawingContext dc, Rect drawn)
        {
            var mark = OverlayTokens.Mark;
            var box = KaptionMarkLayout.Box(new Rect(RenderSize), Look.Size, Padding, SubtitleText.FontSize);
            if (mark == null || box.IsEmpty || !drawn.Contains(box)) return;
            double scale = box.Width / OverlayTokens.MarkUnits;
            dc.PushOpacity(KaptionMarkLayout.Opacity);
            dc.PushTransform(new MatrixTransform(scale, 0, 0, scale, box.X, box.Y));
            dc.DrawDrawing(mark);
            dc.Pop();
            dc.Pop();
        }

        protected override void OnRenderSizeChanged(SizeChangedInfo info)
        {
            base.OnRenderSizeChanged(info);
            var now = info.NewSize;
            var was = _lastSize;
            _lastSize = now;
            if (!SmoothResize || CoversGameText || !MotionAllowed || was.Width <= 0 || was.Height <= 0 || !IsVisible || Opacity < 0.05)
            {
                BeginAnimation(PanelWidthProperty, null);
                BeginAnimation(PanelHeightProperty, null);
                return;
            }
            // Start from what is on screen now (an unfinished change included) and settle on the new size.
            double fromW = double.IsNaN(PanelWidth) ? was.Width : PanelWidth;
            double fromH = double.IsNaN(PanelHeight) ? was.Height : PanelHeight;
            Follow(PanelWidthProperty, fromW, now.Width);
            Follow(PanelHeightProperty, fromH, now.Height);
        }

        private void Follow(DependencyProperty property, double from, double to)
        {
            if (Math.Abs(from - to) < 0.5)
            {
                BeginAnimation(property, null);
                return;
            }
            var animation = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(SubtitleOverlayDefaults.ResizeMs))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop,
            };
            animation.Freeze();
            BeginAnimation(property, animation);
        }

        /// <summary>Windows' "show animations" setting; off means every change lands at once.</summary>
        public static bool MotionAllowed => SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;

        public static TimeSpan Fade(int ms) => MotionAllowed ? TimeSpan.FromMilliseconds(ms) : TimeSpan.Zero;

        // Anchor saved positions to a one-line subtitle with a speaker.
        public static double ReferenceHeight(OverlayStyle style, double pixelsPerDip = 1.0)
        {
            style ??= OverlayStyle.Default;
            var family = OverlayFonts.Resolve(style.FontFamily);
            double face = OverlayFonts.FaceScale(style.FontFamily);
            var line = OutlinedTextBlock.MeasureText("Ag", style.Size * face, family, style.Weight, FontStyles.Normal,
                double.PositiveInfinity, style.StrokeThickness, pixelsPerDip);
            double headerSize = Math.Max(11, Math.Round(style.Size * 0.68)) * face;
            var name = OutlinedTextBlock.MeasureText("Ag", headerSize, family, FontWeights.SemiBold, FontStyles.Normal,
                double.PositiveInfinity, Math.Round(style.StrokeThickness * 0.6, 2), pixelsPerDip);
            var pad = style.Padding;
            double tag = name.Height + (1 + 2) * style.Scale + 6 * style.Scale;
            return Math.Ceiling(pad.Top + tag + line.Height + pad.Bottom);
        }
    }
}
