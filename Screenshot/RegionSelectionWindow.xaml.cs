using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using GI_Subtitles.Core.Monitors;

namespace Screenshot
{
    public partial class RegionSelectionWindow
    {
        private Point? _selectionStartPos;
        private readonly DesktopCover _cover;

        public RegionSelectionWindow()
        {
            InitializeComponent();
            _cover = new DesktopCover(this);
            _cover.Placed += () =>
            {
                BackgroundImage.Width = _cover.Desktop.Width / _cover.Scale;
                BackgroundImage.Height = _cover.Desktop.Height / _cover.Scale;
                SelectionLog.Write($"Mask window: {_cover.Desktop}, scale {_cover.Scale:F2}");
            };

            Loaded += (s, e) => Activate();
        }

        /// <summary>In physical screen pixels, like every rectangle this window hands out.</summary>
        public Rect? SelectedRegion { get; private set; }

        public event Action<Rect> SelectionChanged;

        // A red border warns that the subtitle overlay would obscure OCR input.
        public void SetBorderBrush(Brush brush)
        {
            if (brush == null) return;
            if (InnerBorder != null) InnerBorder.BorderBrush = brush;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);

            // Only Esc cancels because the shortcut that opened the picker may still be held.
            if (e.Key == Key.Escape) Close();
        }

        // On the way up, or the release would open a menu in the window underneath.
        protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseRightButtonUp(e);
            e.Handled = true;
            Close();
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);

            _selectionStartPos = e.GetPosition(this);

            Mouse.Capture(this);
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);

            if (!Equals(Mouse.Captured, this) || _selectionStartPos == null)
            {
                return;
            }

            SelectedRegion = _cover.ToPixels(new Rect(_selectionStartPos.Value, e.GetPosition(this)));

            _selectionStartPos = null;

            Mouse.Capture(null);

            Close();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);

            if (!Equals(Mouse.Captured, this) || _selectionStartPos == null)
            {
                return;
            }

            var position = e.GetPosition(this);

            var left = Math.Min(_selectionStartPos.Value.X, position.X);
            var top = Math.Min(_selectionStartPos.Value.Y, position.Y);

            Canvas.SetLeft(SelectionImage, -left);
            Canvas.SetTop(SelectionImage, -top);

            Canvas.SetLeft(SelectionBorder, left);
            Canvas.SetTop(SelectionBorder, top);
            SelectionBorder.Width = Math.Abs(position.X - _selectionStartPos.Value.X);
            SelectionBorder.Height = Math.Abs(position.Y - _selectionStartPos.Value.Y);

            // A failing overlap callback must never interrupt the drag.
            try
            {
                SelectionChanged?.Invoke(_cover.ToPixels(new Rect(left, top, SelectionBorder.Width, SelectionBorder.Height)));
            }
            catch { }
        }
    }
}