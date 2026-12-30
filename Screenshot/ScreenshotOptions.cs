using System;
using System.Windows.Media;

namespace Screenshot
{
    /// <summary>The app points this at its own log.</summary>
    public static class SelectionLog
    {
        public static Action<string> Write { get; set; } = _ => { };
    }

    public class ScreenshotOptions
    {
        public ScreenshotOptions()
        {
            BackgroundOpacity = 0.5;
            SelectionRectangleBorderBrush = Brushes.Red;
        }

        public double BackgroundOpacity { get; set; }

        public Brush SelectionRectangleBorderBrush { get; set; }
    }
}
