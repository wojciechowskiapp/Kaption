using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using GI_Subtitles.Core.Input;

namespace GI_Subtitles.Views
{
    // Windows routes registered shortcuts before key events. Release all bindings during recording and restore them
    // only after key-up so auto-repeat cannot trigger the newly assigned action.
    public partial class SettingsWindow
    {
        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int virtualKey);

        private bool _recordingShortcut;
        private DispatcherTimer _recordedKeysUp;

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
            var keys = HotkeySettingsManager.AvailableKeys().Concat(_hotkeys?.Select(h => h.SelectedKey) ?? []); // F1 to F24 are only in the second
            if (keys.Any(c => GetAsyncKeyState((int)GetVirtualKeyFromChar(c)) < 0)) return;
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
