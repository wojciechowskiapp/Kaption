using System;
using System.Windows;
using System.Windows.Interop;
using GI_Subtitles.Services.Capture;
using GI_Subtitles.Services.Hints;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    public enum HintStripMode
    {
        Sheet,
        Line,
        // Closing a teaching tip suppresses it permanently.
        Teaching,
        Never,
    }

    // Keep buttons in a separate window shown only
    // after a visible pointer rests on the click-through card.
    public partial class HintStripWindow : Window
    {
        private const int WM_MOUSEACTIVATE = 0x0021, MA_NOACTIVATE = 3;

        private IntPtr _hwnd;
        private long _hiddenSinceMs;
        private volatile bool _shown;

        public event Action PinClicked, MoveClicked, CloseClicked, NeverClicked;

        public HintStripWindow()
        {
            InitializeComponent();
            SourceInitialized += OnSourceInitialized;
        }

        public WindowsHideAnswer HideAnswer { get; private set; }

        public System.Drawing.Rectangle PhysicalBounds => HintWindowHost.Bounds(_hwnd);

        public bool CanBeInFrame(bool backendHonoursHiding) =>
            _shown && HintWindowHost.CanBeInFrame(HideAnswer, _hiddenSinceMs, backendHonoursHiding);

        private void OnSourceInitialized(object sender, EventArgs e)
        {
            try
            {
                _hwnd = new WindowInteropHelper(this).Handle;
                HintWindowHost.ApplyStyles(_hwnd, clickThrough: false);
                HideAnswer = HintWindowHost.AskToStayOutOfCapture(_hwnd);
                if (HideAnswer == WindowsHideAnswer.Hidden) _hiddenSinceMs = Environment.TickCount64;
                HwndSource.FromHwnd(_hwnd)?.AddHook(NeverActivate);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Hint strip init: {ex.Message}");
            }
        }

        // Clicking the strip must leave keyboard focus with the game.
        private static IntPtr NeverActivate(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg != WM_MOUSEACTIVATE) return IntPtr.Zero;
            handled = true;
            return new IntPtr(MA_NOACTIVATE);
        }

        public void SetMode(HintStripMode mode, bool pinned)
        {
            NeverButton.Visibility = mode == HintStripMode.Never ? Visibility.Visible : Visibility.Collapsed;
            PinButton.Visibility = mode == HintStripMode.Sheet ? Visibility.Visible : Visibility.Collapsed;
            MoveButton.Visibility = CloseButton.Visibility = mode == HintStripMode.Never ? Visibility.Collapsed : Visibility.Visible;
            CloseButton.SetResourceReference(ToolTipProperty, (mode == HintStripMode.Teaching ? HintCatalog.StripNeverThis : HintCatalog.StripHide).Key);
            PinButton.IsChecked = pinned;
            PinButton.SetResourceReference(ToolTipProperty, (pinned ? HintCatalog.StripUnpin : HintCatalog.StripPin).Key);
        }

        // Measure in DIPs before positioning in screen pixels.
        public Size MeasureContent()
        {
            RootBorder.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            RootBorder.UpdateLayout(); // the mode shows and hides buttons; see HintCardWindow.MeasureContent
            return RootBorder.DesiredSize;
        }

        public void Present(System.Drawing.Point topLeft)
        {
            if (_hwnd == IntPtr.Zero) new WindowInteropHelper(this).EnsureHandle();
            HintWindowHost.ApplyStyles(_hwnd, clickThrough: false);
            UpdateLayout();
            HintWindowHost.MoveTo(_hwnd, topLeft.X, topLeft.Y);
            _shown = true;
            if (!IsVisible) Show();
            HintWindowHost.MoveTo(_hwnd, topLeft.X, topLeft.Y);
        }

        public void Dismiss()
        {
            if (IsVisible) Hide();
            _shown = false;
        }

        private void PinButton_Click(object sender, RoutedEventArgs e) => PinClicked?.Invoke();
        private void MoveButton_Click(object sender, RoutedEventArgs e) => MoveClicked?.Invoke();
        private void CloseButton_Click(object sender, RoutedEventArgs e) => CloseClicked?.Invoke();
        private void NeverButton_Click(object sender, RoutedEventArgs e) => NeverClicked?.Invoke();
    }
}
