using System;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using GI_Subtitles.Core.Input;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    /// <summary>
    /// Keeps the game-only shortcuts to the game (HotkeyScope): registered while the selected game or one of Kaption's
    /// windows is in front, let go otherwise. Windows says at once when the window in front changes (a WinEvent hook,
    /// so the first key pressed in the game works); a cheap look every half second covers an event that never came.
    /// The auto-start probe is too slow for this (1.5 s), so the window is classified the way the reading loop does it.
    /// </summary>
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

        /// <summary>After <see cref="SettingsWindow.InitializeKey"/>: decides once now, then on every change of the window in front.</summary>
        private void InitHotkeyScope()
        {
            if (Common.E2EMode.IsActive || data == null) return;
            // Out of context: Windows calls back through this thread's message loop, where the reading loop's memo lives.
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

        /// <summary>
        /// A game-only key that reached us after the player left the game (pressed before the foreground event was
        /// handled): it does nothing, and the keys are let go now.
        /// </summary>
        private bool IsStaleScopedHotkey(int id)
        {
            // Only while the scope is followed (the overlay is up and holds the keys); a message posted by a test is not stale.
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

        /// <summary>
        /// Classifies the window in front on every look, not only when it changes: the same window can become the game
        /// (its process confirmed by the start gate, another game selected). The process name is memoized per window,
        /// and SetHotkeyScope does nothing when the answer has not changed.
        /// </summary>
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
