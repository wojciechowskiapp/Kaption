using System;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using GI_Subtitles.Core.Input;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    // Register on foreground change so the first game shortcut works. Poll every 500 ms for missed events.
    // The 1.5 s auto-start probe is too slow for keyboard input.
    public partial class MainWindow
    {
        private const uint EventSystemForeground = 0x0003;
        private const uint WinEventOutOfContext = 0x0000;
        private static readonly TimeSpan HotkeyScopeLook = TimeSpan.FromMilliseconds(500);

        private delegate void WinEventProc(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module, WinEventProc proc, uint processId, uint threadId, uint flags);

        [DllImport("user32.dll")]
        private static extern bool UnhookWinEvent(IntPtr hook);

        // Held in a field: a collected delegate would be called by Windows after it is gone.
        private WinEventProc _foregroundChanged;
        private IntPtr _foregroundHook;
        private DispatcherTimer _hotkeyScopeTimer;

        private void InitHotkeyScope()
        {
            if (Common.E2EMode.IsActive || data == null) return;
            // Windows delivers out-of-context events on this message loop,
            // which owns the process cache.
            _foregroundChanged = (_, _, _, _, _, _, _) => UpdateHotkeyScope();
            _foregroundHook = SetWinEventHook(EventSystemForeground, EventSystemForeground, IntPtr.Zero, _foregroundChanged, 0, 0, WinEventOutOfContext);
            if (_foregroundHook == IntPtr.Zero)
                Logger.Log.Warn($"Shortcuts: no foreground hook (error {Marshal.GetLastWin32Error()}); the half-second look decides alone.");
            _hotkeyScopeTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = HotkeyScopeLook };
            _hotkeyScopeTimer.Tick += (_, _) => UpdateHotkeyScope();
            _hotkeyScopeTimer.Start();
            UpdateHotkeyScope();
            Closed += (_, _) => StopHotkeyScope();
        }

        private bool HotkeyInScopeNow() => HotkeyScope.InScope(ClassifyForegroundWindow(GetForegroundWindow()));

        // A shortcut can arrive before the focus change event.
        // Ignore it and release the bindings.
        private bool IsStaleScopedHotkey(int id)
        {
            if (_hotkeyScopeTimer == null || HotkeyScope.IsAlwaysOn(id) || HotkeyInScopeNow()) return false;
            UpdateHotkeyScope();
            return true;
        }

        private void StopHotkeyScope()
        {
            _hotkeyScopeTimer?.Stop();
            if (_foregroundHook != IntPtr.Zero) UnhookWinEvent(_foregroundHook);
            _foregroundHook = IntPtr.Zero;
        }

        // Recheck even the same window because game selection
        // or process confirmation can change its classification.
        private void UpdateHotkeyScope()
        {
            try
            {
                IntPtr front = GetForegroundWindow();
                var target = ClassifyForegroundWindow(front);
                data?.SetHotkeyScope(HotkeyScope.InScope(target));
                if (front != IntPtr.Zero) KeepPanelToTheGame(target);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Shortcuts: could not follow the window in front: {ex.Message}");
            }
        }
    }
}
