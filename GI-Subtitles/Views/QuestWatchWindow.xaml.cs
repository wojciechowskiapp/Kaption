using System;
using System.Runtime.InteropServices;
using GI_Subtitles.Services.Guess;
using System.Windows;
using System.Windows.Interop;

namespace GI_Subtitles.Views
{
    // Visible for the entire temporary watch. Use the same non-activating host as in-game hint controls.
    public partial class QuestWatchWindow : Window
    {
        private IntPtr _handle;
        private readonly Action _stop;

        internal QuestWatchWindow(Action stop)
        {
            InitializeComponent();
            _stop = stop;
            SourceInitialized += (_, _) =>
            {
                _handle = new WindowInteropHelper(this).Handle;
                HintWindowHost.ApplyStyles(_handle, clickThrough: false);
                HintWindowHost.AskToStayOutOfCapture(_handle);
            };
        }

        private void Stop_Click(object sender, RoutedEventArgs e) => _stop();
        internal System.Drawing.Rectangle Bounds => HintWindowHost.Bounds(_handle);

        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(System.Drawing.Point point);

        [StructLayout(LayoutKind.Sequential)]
        private struct RectPx { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")]
        private static extern bool GetClipCursor(out RectPx clip);

        [StructLayout(LayoutKind.Sequential)]
        private struct GuiThreadInfo
        {
            public uint Size, Flags;
            public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
            public RectPx CaretRect;
        }

        [DllImport("user32.dll")]
        private static extern bool GetGUIThreadInfo(uint threadId, ref GuiThreadInfo info);

        internal static bool AcceptsClick(bool queried, IntPtr capture, IntPtr indicator) =>
            queried && (capture == IntPtr.Zero || capture == indicator);

        private static bool CanClick(IntPtr indicator)
        {
            // Thread 0 queries the foreground input queue. A captured mouse can bypass WindowFromPoint.
            var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
            return AcceptsClick(GetGUIThreadInfo(0, ref info), info.Capture, indicator);
        }

        internal static bool AllowsStop(int state)
        {
            const int qunsBusy = 2, qunsQuietTime = 6;
            return state is qunsBusy or GuessNoticeGate.QunsAcceptsNotifications or qunsQuietTime;
        }

        // IsVisible can remain true under a fullscreen surface. Capture only the native
        // handle and centre of Stop so a delayed worker can repeat the hit test without WPF.
        internal Func<bool> StopProbe()
        {
            var handle = _handle;
            if (!IsVisible || handle == IntPtr.Zero || !StopButton.IsVisible || StopButton.ActualWidth <= 0 ||
                StopButton.ActualHeight <= 0) return null;
            try
            {
                var target = StopButton.PointToScreen(new Point(StopButton.ActualWidth / 2, StopButton.ActualHeight / 2));
                var centre = new System.Drawing.Point((int)target.X, (int)target.Y);
                return () => AllowsStop(GuessNoticeGate.QueryNotificationState()) && GetClipCursor(out var clip)
                    && System.Drawing.Rectangle.FromLTRB(clip.Left, clip.Top, clip.Right, clip.Bottom).Contains(centre)
                    && WindowFromPoint(centre) == handle && CanClick(handle);
            }
            catch (InvalidOperationException) { return null; } // Detached during shutdown.
        }

        internal void Place(System.Drawing.Rectangle client)
        {
            var bounds = Bounds;
            HintWindowHost.MoveTo(_handle, client.Right - bounds.Width - 12, client.Bottom - bounds.Height - 12);
        }
    }
}
