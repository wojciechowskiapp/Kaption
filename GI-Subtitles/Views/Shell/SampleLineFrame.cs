using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Rendering;
using GI_Subtitles.Themes;

namespace GI_Subtitles.Views.Shell
{
    /// <summary>
    /// Setup's preview before the game is on screen: the picked game's sample line (games/&lt;id&gt;.json desktop.sample)
    /// as it would play. A scene in the game's accent; at the bottom a dark dialogue band with the game's English line
    /// under the speaker's name, as a game draws its dialogue box; above it the overlay's own
    /// <see cref="SubtitleCard"/> with the speaker and the pack's Polish, shrunk to fit. The scene is the game's, so it
    /// looks the same in both palettes. A chip says it is an example.
    /// </summary>
    public sealed class SampleLineFrame : Border
    {
        public static readonly DependencyProperty GameProperty = DependencyProperty.Register(nameof(Game), typeof(string),
            typeof(SampleLineFrame), new FrameworkPropertyMetadata(null, (d, _) => ((SampleLineFrame)d).Apply()));
        public static readonly DependencyProperty LookProperty = DependencyProperty.Register(nameof(Look), typeof(OverlayStyle),
            typeof(SampleLineFrame), new FrameworkPropertyMetadata(OverlayStyle.Default, (d, _) => ((SampleLineFrame)d).Apply()));
        public static readonly DependencyProperty ChipProperty = DependencyProperty.Register(nameof(Chip), typeof(string),
            typeof(SampleLineFrame), new FrameworkPropertyMetadata("Example", (d, e) =>
            {
                var frame = (SampleLineFrame)d;
                frame._chip.Text = (string)e.NewValue;
                frame.Apply(); // the spoken name starts with it
            }));

        /// <summary>Any GameId or alias of a listed game.</summary>
        public string Game { get => (string)GetValue(GameProperty); set => SetValue(GameProperty, value); }
        /// <summary>The overlay's look (the player's own in a rerun, the default in a first run).</summary>
        public OverlayStyle Look { get => (OverlayStyle)GetValue(LookProperty); set => SetValue(LookProperty, value); }
        public string Chip { get => (string)GetValue(ChipProperty); set => SetValue(ChipProperty, value); }

        /// <summary>The line shown, or null when the game has none (the pane then keeps its empty text).</summary>
        public GameSampleLine Sample { get; private set; }
        /// <summary>The scale the panel is drawn at after fitting.</summary>
        public double CardScale { get; private set; } = MaxScale;
        /// <summary>The panel sits between the chip and the band at a readable scale, and the English line takes at most two rows.</summary>
        public bool Fits { get; private set; }
        /// <summary>The game's speaker name shows in the band, as every listed game shows one in its dialogue box.</summary>
        public bool BandSpeakerShown => _bandSpeaker.Visibility == Visibility.Visible;
        public SubtitleCard Card { get; }
        public TextBlock English { get; }
        public Border Band { get; }

        /// <summary>The largest the panel is drawn (PresetSwatch's scale), and the smallest before the Polish stops reading.</summary>
        public const double MaxScale = 0.46, MinScale = 0.4;
        /// <summary>The game's line: about the Polish line's size at <see cref="MaxScale"/> (22 × 0.46 ≈ 10 px).</summary>
        public const double EnglishSize = 10, BandSpeakerSize = 9;
        /// <summary>The band: the game's dialogue box, near-opaque ink, so the white line reads on any scene.</summary>
        public static readonly Color BandColor = Color.FromArgb(0xEB, 0x07, 0x08, 0x0F);
        public static readonly Color EnglishColor = Color.FromRgb(0xF4, 0xF5, 0xF8);
        private const double Gap = 2, ChipReserve = 18, MaxEnglishRows = 2;

        private readonly TextBlock _chip, _bandSpeaker;
        private Size _fittedFor;

        public SampleLineFrame()
        {
            ClipToBounds = true;
            SnapsToDevicePixels = true;
            IsHitTestVisible = false;
            CornerRadius = new CornerRadius(7); // inside the pane's 8 px corner and its hairline
            Focusable = false;

            var root = new Grid();
            Card = new SubtitleCard
            {
                SmoothResize = false, BackdropLuminance = 0.15, IsHitTestVisible = false, Cursor = null,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
            };
            root.Children.Add(Card);

            _bandSpeaker = BandText(BandSpeakerSize, FontWeights.SemiBold);
            English = BandText(EnglishSize, FontWeights.Normal);
            English.Foreground = OverlayTokens.Brush(EnglishColor);
            var lines = new StackPanel();
            lines.Children.Add(_bandSpeaker);
            lines.Children.Add(English);
            Band = new Border
            {
                VerticalAlignment = VerticalAlignment.Bottom, Padding = new Thickness(8, 3, 8, 4),
                CornerRadius = new CornerRadius(0, 0, 7, 7), Background = OverlayTokens.Brush(BandColor), Child = lines,
            };
            root.Children.Add(Band);

            _chip = new TextBlock { FontSize = 9, FontWeight = FontWeights.SemiBold, Text = Chip };
            _chip.SetResourceReference(TextBlock.ForegroundProperty, "BandDetailBrush");
            TextOptions.SetTextFormattingMode(_chip, TextFormattingMode.Display);
            var ink = OverlayTokens.Get("Ink950", Color.FromRgb(0x0B, 0x0D, 0x17));
            root.Children.Add(new Border
            {
                Margin = new Thickness(5), Padding = new Thickness(5, 0, 5, 1), CornerRadius = new CornerRadius(6),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                Background = OverlayTokens.Brush(Color.FromArgb(0xB3, ink.R, ink.G, ink.B)),
                Child = _chip,
            });
            Child = root;
            Apply();
        }

        private static TextBlock BandText(double size, FontWeight weight)
        {
            var t = new TextBlock
            {
                FontSize = size, FontWeight = weight, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            TextOptions.SetTextFormattingMode(t, TextFormattingMode.Display);
            return t;
        }

        private void Apply()
        {
            Sample = GameRegistry.SampleLine(Game);
            Color accent = GameLook.AccentOf(Game);
            Background = Scene(accent);
            _bandSpeaker.Foreground = OverlayTokens.Brush(accent);
            _bandSpeaker.Text = Sample?.Speaker ?? string.Empty;
            English.Text = Sample?.En ?? string.Empty;

            // The player's face, outline, spacing and panel at the default size, which the pane's scale is set for.
            Card.ApplyStyle((Look ?? OverlayStyle.Default) with { Size = SubtitleOverlayDefaults.FontSize, Mark = false });
            Card.HeaderText.Text = Sample?.Speaker ?? string.Empty;
            Card.HeaderText.Visibility = string.IsNullOrEmpty(Sample?.Speaker) ? Visibility.Collapsed : Visibility.Visible;
            Card.SubtitleText.Text = Sample?.Pl ?? string.Empty;
            Card.SetSpeakerHue(Sample == null ? null : SpeakerHue.For(Game, Sample.Speaker));
            AutomationProperties.SetName(this, Sample == null ? string.Empty : $"{Chip}: {Sample.Speaker}. {Sample.Pl} ({Sample.En})");
            _fittedFor = Size.Empty;
            InvalidateMeasure();
        }

        /// <summary>The game's scene: its accent sinking into ink towards the dialogue band.</summary>
        private static Brush Scene(Color accent)
        {
            var ink = OverlayTokens.Get("Ink950", Color.FromRgb(0x0B, 0x0D, 0x17));
            var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            brush.GradientStops.Add(new GradientStop(Mix(ink, accent, 0.34), 0));
            brush.GradientStops.Add(new GradientStop(Mix(ink, accent, 0.12), 0.7));
            brush.GradientStops.Add(new GradientStop(ink, 1));
            brush.Freeze();
            return brush;
        }

        private static Color Mix(Color a, Color b, double t) => Color.FromRgb(
            (byte)Math.Round(a.R + (b.R - a.R) * t), (byte)Math.Round(a.G + (b.G - a.G) * t), (byte)Math.Round(a.B + (b.B - a.B) * t));

        /// <summary>One picture for UI Automation, named by the chip, the speaker and both lines (set in Apply).</summary>
        protected override AutomationPeer OnCreateAutomationPeer() => new SamplePeer(this);

        private sealed class SamplePeer : FrameworkElementAutomationPeer
        {
            public SamplePeer(SampleLineFrame owner) : base(owner) { }
            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
            protected override string GetClassNameCore() => nameof(SampleLineFrame);
            protected override bool IsControlElementCore() => true;
            protected override System.Collections.Generic.List<AutomationPeer> GetChildrenCore() => null;
        }

        protected override Size MeasureOverride(Size constraint)
        {
            if (!double.IsInfinity(constraint.Width) && !double.IsInfinity(constraint.Height) && constraint != _fittedFor)
            {
                _fittedFor = constraint;
                Fit(constraint);
            }
            return base.MeasureOverride(constraint);
        }

        /// <summary>
        /// The band first, at its fixed size (the English line never shrinks); then the largest panel scale at which the
        /// Polish line, wrapped to the pane, sits between the chip and the band (the band always names the speaker).
        /// </summary>
        private void Fit(Size pane)
        {
            double width = Math.Max(0, pane.Width - 16);
            var pad = Card.Padding;
            English.MaxWidth = _bandSpeaker.MaxWidth = Math.Max(0, pane.Width - Band.Padding.Left - Band.Padding.Right);
            English.Measure(new Size(English.MaxWidth, double.PositiveInfinity));
            double row = EnglishSize * English.FontFamily.LineSpacing;
            bool englishFits = Math.Round(English.DesiredSize.Height / row) <= MaxEnglishRows; // pixel snapping adds a fraction

            bool placed = false;
            double chosen = MinScale;
            Card.Margin = new Thickness(0); // the last fit's band margin would count in the measures below
            _bandSpeaker.Visibility = string.IsNullOrEmpty(_bandSpeaker.Text) ? Visibility.Collapsed : Visibility.Visible;
            Band.Measure(new Size(pane.Width, double.PositiveInfinity));
            double room = pane.Height - ChipReserve - Gap - Band.DesiredSize.Height;
            for (double step = MaxScale; step >= MinScale - 1e-9; step -= 0.02)
            {
                double s = step;
                Card.SubtitleText.MaxTextWidth = Card.HeaderText.MaxTextWidth = Math.Max(40, width / s - pad.Left - pad.Right);
                Card.LayoutTransform = Transform.Identity;
                // A width of its own per scale: the same constraint twice would return the first measure.
                Card.Measure(new Size(width / s, double.PositiveInfinity));
                if (Card.DesiredSize.Height * s <= room && Card.DesiredSize.Width * s <= width + 0.5)
                {
                    chosen = s;
                    placed = true;
                    break;
                }
            }
            Fits = placed && englishFits;
            Card.Margin = new Thickness(0, 0, 0, Band.DesiredSize.Height + Gap);
            CardScale = Math.Round(chosen, 3);
            Card.SubtitleText.MaxTextWidth = Card.HeaderText.MaxTextWidth = Math.Max(40, width / CardScale - pad.Left - pad.Right);
            var scale = new ScaleTransform(CardScale, CardScale);
            scale.Freeze();
            Card.LayoutTransform = scale;
        }
    }
}
