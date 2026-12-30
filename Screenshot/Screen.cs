using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;

namespace GI_Subtitles.Core.Monitors
{
    // Read current monitor bounds in physical pixels directly from Windows
    // to avoid a 23 MB Windows Forms dependency.
    public sealed class Screen
    {
        private Screen(string deviceName, Rectangle bounds, Rectangle workingArea, bool primary)
        {
            DeviceName = deviceName;
            Bounds = bounds;
            WorkingArea = workingArea;
            Primary = primary;
        }

        /// <summary>"\\.\DISPLAY1".</summary>
        public string DeviceName { get; }
        public Rectangle Bounds { get; }
        public Rectangle WorkingArea { get; }
        public bool Primary { get; }

        /// <summary>Every monitor; never empty (a locked or disconnected session can list none).</summary>
        public static Screen[] AllScreens
        {
            get
            {
                var found = new List<Screen>();
                EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr monitor, IntPtr _, ref Rect _, IntPtr _) =>
                {
                    if (Read(monitor) is { } screen) found.Add(screen);
                    return true;
                }, IntPtr.Zero);
                return found.Count > 0 ? found.ToArray() : new[] { Whole() };
            }
        }

        public static Screen PrimaryScreen
        {
            get
            {
                Screen[] all = AllScreens;
                return Array.Find(all, s => s.Primary) ?? all[0];
            }
        }

        public static Screen FromPoint(Point point) => Read(MonitorFromPoint(point, Nearest)) ?? PrimaryScreen;

        /// <summary>The monitor holding most of the box, else the nearest one.</summary>
        public static Screen FromRectangle(Rectangle box)
        {
            var rect = new Rect { Left = box.Left, Top = box.Top, Right = box.Right, Bottom = box.Bottom };
            return Read(MonitorFromRect(ref rect, Nearest)) ?? PrimaryScreen;
        }

        /// <summary>The monitor holding most of the window, else the nearest one.</summary>
        public static Screen FromHandle(IntPtr window) => Read(MonitorFromWindow(window, Nearest)) ?? PrimaryScreen;

        private static Screen Read(IntPtr monitor)
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            return monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info)
                ? new Screen(info.Device, info.Monitor.ToRectangle(), info.Work.ToRectangle(), (info.Flags & IsPrimary) != 0)
                : null;
        }

        private static Screen Whole() => new("DISPLAY", DesktopState.VirtualScreen, DesktopState.VirtualScreen, true);

        private const uint Nearest = 2, IsPrimary = 1;

        private delegate bool MonitorFound(IntPtr monitor, IntPtr dc, ref Rect box, IntPtr data);

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect
        {
            public int Left, Top, Right, Bottom;
            public readonly Rectangle ToRectangle() => Rectangle.FromLTRB(Left, Top, Right, Bottom);
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MonitorInfo
        {
            public int Size;
            public Rect Monitor, Work;
            public uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
        }

        [DllImport("user32.dll")]
        private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorFound found, IntPtr data);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
        private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(Point point, uint flags);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromRect(ref Rect box, uint flags);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    }

    // Desktop coordinates use physical pixels.
    public static class DesktopState
    {
        /// <summary>The box around every monitor. Its corner is negative when a monitor stands left of or above the main one.</summary>
        public static Rectangle VirtualScreen => new(GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79));

        public static int SmallIconWidth => GetSystemMetrics(49);

        public static Point CursorPosition => GetCursorPos(out Point at) ? at : Point.Empty;

        /// <summary>A laptop running on its battery. False when Windows does not know.</summary>
        public static bool OnBattery => GetSystemPowerStatus(out PowerStatus power) && power.AcLine == 0;

        [StructLayout(LayoutKind.Sequential)]
        private struct PowerStatus
        {
            public byte AcLine, BatteryFlag, BatteryPercent, Saver;
            public uint SecondsLeft, SecondsFull;
        }

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int index);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out Point at);

        [DllImport("kernel32.dll")]
        private static extern bool GetSystemPowerStatus(out PowerStatus power);
    }
}
