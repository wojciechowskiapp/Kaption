using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using GI_Subtitles.Services.Answers;
using GI_Subtitles.Services.Capture;
using GI_Subtitles.Services.Rendering;

namespace GI_Subtitles.Views
{
    /// <summary>The translated answers, each drawn where the game prints its own. Clicks and keys go to the game.</summary>
    public sealed class AnswersWindow : Window
    {
        private readonly AnswersView _view = new();

        /// <param name="plainCopy">The screen is read by a plain copy: only a window hidden from recordings is missing there.</param>
        public AnswersWindow(bool plainCopy = false)
        {
            Title = "Kaption answers";
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            AllowsTransparency = true;
            Background = null;
            Topmost = true;
            ShowInTaskbar = ShowActivated = Focusable = IsHitTestVisible = false;
            Content = _view;
            SourceInitialized += (_, _) =>
            {
                IntPtr handle = new WindowInteropHelper(this).Handle;
                HintWindowHost.ApplyStyles(handle, clickThrough: true);
                _outOfDuplication = CaptureExclusion.TrySetOutOfDesktopDuplication(handle, true);
                if (plainCopy) StaysOutOfReads(plainCopy);
            };
        }

        /// <summary>Otherwise the next read would find our own letters.</summary>
        internal bool StaysOutOfReads(bool plainCopy) =>
            plainCopy ? _outOfCopies ??= MainWindow.TryExcludeFromCapture(new WindowInteropHelper(this).Handle) : _outOfDuplication;

        private bool _outOfDuplication;
        private bool? _outOfCopies; // asked when the plain copy is first used, the reader can change during a session

        internal void ShowOver(System.Drawing.Rectangle area, IReadOnlyList<(AnswerLine Line, string Text)> answers, OverlayStyle look)
        {
            bool shown = IsVisible;
            if (!shown)
            {
                _view.BeginAnimation(OpacityProperty, null); // a finished fade would keep holding its value
                _view.Opacity = 0;
            }
            Show();
            // Screen pixels. WPF would count them in the scale of the screen the app started on.
            HintWindowHost.Place(new WindowInteropHelper(this).Handle, area);
            _view.Set(answers, look, VisualTreeHelper.GetDpi(this).DpiScaleX, area.Size);
            if (shown) return;
            _view.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120)));
        }

        internal void Repaint() => _view.Repaint();
    }

    internal sealed class AnswersView : FrameworkElement
    {
        private readonly List<(AnswerLine Line, OutlinedTextBlock Text)> _answers = [];
        private double _scale = 1;

        protected override int VisualChildrenCount => _answers.Count;
        protected override Visual GetVisualChild(int index) => _answers[index].Text;

        internal void Set(IReadOnlyList<(AnswerLine Line, string Text)> answers, OverlayStyle look, double scale, System.Drawing.Size area)
        {
            foreach (var (_, text) in _answers) RemoveVisualChild(text);
            _answers.Clear();
            _scale = scale;
            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            foreach (var (line, translation) in answers)
            {
                var text = new OutlinedTextBlock
                {
                    Text = translation,
                    FontFamily = OverlayFonts.Resolve(look.FontFamily),
                    FontWeight = look.Weight,
                    LetterSpacing = look.Tracking,
                    StrokeBrush = OverlayTokens.Brush(OverlayTokens.Outline),
                    StrokeThickness = look.StrokeThickness,
                    ShadowBrush = OverlayTokens.Brush(OverlayTokens.Shadow),
                    ShadowOffset = look.ShadowOffset,
                    TextAlignment = TextAlignment.Left,
                    ShadeLetters = !line.Ink.Dark,
                    // The game's own long answers keep to its column.
                    MaxTextWidth = Math.Max(1, (line.Rows > 1 ? Math.Min(line.Bounds.Right - line.Left + line.RowHeight, area.Width - line.Left) : area.Width - line.Left) / scale - 4),
                };
                if (line.Ink.Dark) (text.StrokeThickness, text.ShadowOffset) = (0, 0);
                text.FontSize = SizeFor(line.RowHeight / scale, line.Rows, size =>
                {
                    OutlinedTextBlock.MeasureText(translation, size, text.FontFamily, text.FontWeight, FontStyles.Normal, text.MaxTextWidth,
                        text.StrokeThickness, dpi, text.LetterSpacing, false, out int lines);
                    return lines;
                });
                Paint(line, text);
                _answers.Add((line, text));
                AddVisualChild(text);
            }
            // One menu, one size. Only a long answer is smaller.
            foreach (var menu in _answers.GroupBy(a => (a.Line.Left, a.Line.Rows)).Where(g => g.Count() > 1))
            {
                double most = menu.Max(a => a.Text.FontSize), common = menu.Where(a => a.Text.FontSize >= most * .8).Min(a => a.Text.FontSize);
                foreach (var (_, text) in menu) text.FontSize = Math.Min(text.FontSize, common);
            }
            // An answer whose translation finds no room stays as the game prints it.
            for (int i = _answers.Count - 1; i >= 0; i--)
            {
                var (line, text) = _answers[i];
                text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                if (HasRoom(line.Menu, line.Bounds, text.DesiredSize.Height * scale, area.Height)) continue;
                _answers.RemoveAt(i);
                RemoveVisualChild(text);
            }
            InvalidateMeasure();
            InvalidateVisual();
        }

        internal void Repaint()
        {
            foreach (var (line, text) in _answers) Paint(line, text);
            InvalidateVisual();
        }

        // The game greys an answer that was asked before and gilds an important one. The translation says the same.
        private static void Paint(AnswerLine line, OutlinedTextBlock text)
        {
            Color ink = line.Ink.Letters;
            int light = Math.Max(ink.R, Math.Max(ink.G, ink.B));
            if (!line.Ink.Dark && light is > 0 and < 150)
                ink = Color.FromRgb((byte)(ink.R * 150 / light), (byte)(ink.G * 150 / light), (byte)(ink.B * 150 / light));
            if (text.Foreground is SolidColorBrush { Color: var now } && text.Tag != null && Math.Abs(now.R - ink.R) + Math.Abs(now.G - ink.G) + Math.Abs(now.B - ink.B) < 48) return;
            var brush = new SolidColorBrush(ink);
            brush.Freeze();
            (text.Foreground, text.Tag) = (brush, line);
        }

        /// <summary>As large as the game's letters. A longer translation takes two rows of smaller ones, as the game's own long answers do.</summary>
        internal static double SizeFor(double rowHeight, int rows, Func<double, int> linesAt)
        {
            double game = Math.Max(10, Math.Floor(rowHeight / DialogueFit.RowToFontSize)), least = Math.Ceiling(game * .55);
            for (double size = game; size >= game * .68; size -= .5)
                if (linesAt(size) <= rows) return size;
            for (double size = Math.Floor(game * .72); size > least; size -= .5)
                if (linesAt(size) <= Math.Max(2, rows)) return size;
            return least;
        }

        // Too long a translation would lie on the next answer, and the player would click the wrong one.
        internal static bool HasRoom(IReadOnlyList<System.Drawing.Rectangle> menu, System.Drawing.Rectangle row, double height, int areaHeight)
        {
            if (height <= row.Height) return true;
            double middle = (row.Top + row.Bottom) / 2.0, slack = row.Height / 5.0, top = middle - height / 2 + slack, bottom = middle + height / 2 - slack;
            return top >= 0 && bottom <= areaHeight && !menu.Where(other => other.Left < row.Right && row.Left < other.Right && Math.Abs(other.Top + other.Bottom - row.Top - row.Bottom) > row.Height)
                .Any(other => other.Top < bottom && top < other.Bottom);
        }

        protected override Size MeasureOverride(Size available)
        {
            foreach (var (_, text) in _answers) text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return new Size(double.IsInfinity(available.Width) ? 0 : available.Width, double.IsInfinity(available.Height) ? 0 : available.Height);
        }

        protected override Size ArrangeOverride(Size final)
        {
            foreach (var (line, text) in _answers)
            {
                double middle = (line.Bounds.Top + line.Bounds.Bottom) / 2.0 / _scale;
                text.Arrange(new Rect(new Point(line.Left / _scale, middle - text.DesiredSize.Height / 2), text.DesiredSize));
            }
            return final;
        }

        protected override void OnRender(DrawingContext dc)
        {
            foreach (var (line, _) in _answers)
            {
                Rect At(System.Drawing.Rectangle r) => new(r.X / _scale, r.Y / _scale, r.Width / _scale, r.Height / _scale);
                // The game's icon before the words stays.
                dc.PushClip(new RectangleGeometry(new Rect((line.Left - 2) / _scale, 0, Math.Max(0, RenderSize.Width - (line.Left - 2) / _scale), RenderSize.Height)));
                if (!line.Ink.Dark && line.Patch.Picture != null) dc.DrawImage(line.Patch.Picture, At(line.Patch.Bounds));
                else
                    foreach (var row in line.Spot.Body) dc.DrawRoundedRectangle(new SolidColorBrush(line.Ink.Behind), null, At(row), 4, 4);
                dc.Pop();
            }
        }
    }
}
