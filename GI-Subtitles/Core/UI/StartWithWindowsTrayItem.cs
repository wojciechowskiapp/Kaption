using System;
using System.Windows.Forms;
using GI_Subtitles.Services.Startup;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Core.UI
{
    /// <summary>
    /// The tray menu's "Start with Windows": ticked while the setting is on, one click flips it. It stores through
    /// <see cref="StartWithWindowsSwitch"/>, like every other place that shows the setting, and follows them: a change
    /// made in Settings or on the news card ticks or unticks it, and the menu reads the setting again as it opens.
    /// </summary>
    public sealed class StartWithWindowsTrayItem : IDisposable
    {
        private readonly StartWithWindowsSwitch _switch;
        private readonly Func<string> _text;
        private bool _disposed;

        public StartWithWindowsTrayItem(StartWithWindowsSwitch setting, Func<string> text)
        {
            _switch = setting ?? throw new ArgumentNullException(nameof(setting));
            _text = text ?? throw new ArgumentNullException(nameof(text));
            // Ticked by hand: CheckOnClick would flip the tick before the setting took.
            Item = new ToolStripMenuItem(_text()) { CheckOnClick = false, Checked = _switch.IsOn };
            Item.Click += OnClick;
            _switch.Changed += OnChanged;
        }

        public ToolStripMenuItem Item { get; }

        /// <summary>Shows the setting as it is now, in the current language.</summary>
        public void Refresh()
        {
            if (_disposed) return;
            Item.Text = _text();
            Item.Checked = _switch.IsOn;
        }

        private void OnClick(object sender, EventArgs e)
        {
            try { _switch.Set(!_switch.IsOn, "the tray"); }
            catch (Exception ex) { Logger.Log.Warn($"Tray start with Windows failed: {ex.Message}"); }
        }

        private void OnChanged(bool on)
        {
            if (!_disposed) Item.Checked = on;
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
