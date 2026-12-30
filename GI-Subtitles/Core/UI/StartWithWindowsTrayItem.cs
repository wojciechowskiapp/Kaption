using System;
using System.Windows;
using System.Windows.Controls;
using GI_Subtitles.Services.Startup;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Core.UI
{
    public sealed class StartWithWindowsTrayItem : IDisposable
    {
        private readonly StartWithWindowsSwitch _switch;
        private readonly Func<string> _text;
        private bool _disposed;

        public StartWithWindowsTrayItem(StartWithWindowsSwitch setting, Func<string> text)
        {
            _switch = setting ?? throw new ArgumentNullException(nameof(setting));
            _text = text ?? throw new ArgumentNullException(nameof(text));
            // Checkable, so a screen reader says whether it is ticked.
            Item = new MenuItem { Header = _text(), IsCheckable = true, IsChecked = _switch.IsOn };
            Item.Click += OnClick;
            _switch.Changed += OnChanged;
        }

        public MenuItem Item { get; }

        public void Refresh()
        {
            if (_disposed) return;
            Item.Header = _text();
            Item.IsChecked = _switch.IsOn;
        }

        private void OnClick(object sender, RoutedEventArgs e)
        {
            try { _switch.Set(!_switch.IsOn, "the tray"); }
            catch (Exception ex) { Logger.Log.Warn($"Tray start with Windows failed: {ex.Message}"); }
            // WPF toggles before the click handler. Restore the stored value if saving failed.
            Item.IsChecked = _switch.IsOn;
        }

        private void OnChanged(bool on)
        {
            // The setting can change on a worker thread. Update the tick on the menu's dispatcher.
            if (!Item.CheckAccess()) Item.Dispatcher.BeginInvoke(new Action(() => OnChanged(on)));
            else if (!_disposed) Item.IsChecked = on;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _switch.Changed -= OnChanged;
            Item.Click -= OnClick;
        }
    }
}
