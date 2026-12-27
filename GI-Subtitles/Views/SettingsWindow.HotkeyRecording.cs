using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using GI_Subtitles.Core.Input;

namespace GI_Subtitles.Views
{
    /// <summary>
    /// While a shortcut is being recorded Kaption holds no global shortcut at all, so the keys reach the recording chip:
    /// Windows gives a registered combination to its owner first, and pressing Ctrl+Shift+S there used to start
    /// translating instead. The shortcuts come back once the recorded keys are up again: a key still held repeats, and
    /// would fire the shortcut it was just given, or the one it was refused for.
    /// </summary>
    public partial class SettingsWindow
    {
        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int virtualKey);

        private bool _recordingShortcut;
        private DispatcherTimer _recordedKeysUp;

        /// <summary>Every way a recording starts or ends goes through <see cref="HotkeyViewModel.IsEditing"/>.</summary>
        private void FollowShortcutRecording(IEnumerable<HotkeyViewModel> rows)
        {
            foreach (var row in rows)
                row.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(HotkeyViewModel.IsEditing)) ShortcutRecordingChanged(); };
        }

        private void ShortcutRecordingChanged()
        {
            if (_hotkeys?.Any(h => h.IsEditing) == true)
            {
                _recordedKeysUp?.Stop();
                SetShortcutRecording(true);
                return;
            }
            if (!_recordingShortcut) return;
            if (_recordedKeysUp == null)
            {
                _recordedKeysUp = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(30) };
                _recordedKeysUp.Tick += (_, _) => EndRecordingOnceKeysAreUp();
            }
            _recordedKeysUp.Start();
        }

        private void EndRecordingOnceKeysAreUp()
        {
            if (HotkeySettingsManager.AvailableKeys().Any(c => GetAsyncKeyState((int)GetVirtualKeyFromChar(c)) < 0)) return;
            _recordedKeysUp.Stop();
            SetShortcutRecording(false);
        }

        private void SetShortcutRecording(bool recording)
        {
            if (_recordingShortcut == recording) return;
            _recordingShortcut = recording;
            if (Common.E2EMode.IsActive || _windowHandle == IntPtr.Zero || _hotkeys == null) return;
            ApplyHotkeyPlan(_hotkeysRefused, forceNotify: false);
        }
    }
}
