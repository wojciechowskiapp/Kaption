using System;
using System.Runtime.InteropServices;

namespace GI_Subtitles.Services.Capture
{
    /// <summary>
    /// Windows 10 22H2 accepts WCA_EXCLUDED_FROM_DDA for transparent overlays even when display affinity fails.
    /// Only redrawn pixels change in Desktop Duplication, so OverlayReadCheck must verify the result.
    /// </summary>
    public static class CaptureExclusion
    {
        private const int WcaExcludedFromDda = 24;
        private const uint SwpNoSize = 0x1, SwpNoMove = 0x2, SwpNoZOrder = 0x4, SwpNoActivate = 0x10, SwpFrameChanged = 0x20;

        [StructLayout(LayoutKind.Sequential)]
        private struct WindowCompositionAttribData
        {
            public int Attribute;
            public IntPtr Data;
            public nuint Size;
        }

        // Exported by user32.dll without a header; a Windows that lacks it answers with EntryPointNotFoundException.
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttribData data);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);

        /// <summary>
        /// Without a frame change on a static desktop, exclusion took
        /// over three seconds in one of five trials.
        /// </summary>
        public static bool TrySetOutOfDesktopDuplication(IntPtr hwnd, bool on, bool nudge = true)
        {
            if (hwnd == IntPtr.Zero) return false;
            IntPtr value = Marshal.AllocHGlobal(sizeof(int));
            try
            {
                Marshal.WriteInt32(value, on ? 1 : 0);
                var data = new WindowCompositionAttribData { Attribute = WcaExcludedFromDda, Data = value, Size = sizeof(int) };
                if (!SetWindowCompositionAttribute(hwnd, ref data)) return false;
            }
            catch (EntryPointNotFoundException)
            {
                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(value);
            }
            if (nudge)
                SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
            return true;
        }
    }
}
