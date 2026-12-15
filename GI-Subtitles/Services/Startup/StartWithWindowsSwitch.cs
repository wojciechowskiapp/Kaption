using System;
using GI_Subtitles.Core.Settings;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Services.Startup
{
    /// <summary>
    /// The one door to "Start with Windows". Setup's last step, the switch in Settings, the "New in Kaption" card's
    /// button, the list's switch and the tray icon's menu all read and write the setting here, so what one of them
    /// stores is what every other shows. A click always stores the value, also when it equals the one in force: that
    /// is the player's choice, and ConfigMigrations v6 keeps a choice (it switches the setting on only for a profile
    /// whose key is absent).
    /// </summary>
    public sealed class StartWithWindowsSwitch
    {
        private readonly ISettingsStore _store;
        private readonly Action<bool> _applyRunKey;

        /// <summary>The app's own: Config.json, and the real Run key (WindowsStartup.ApplySetting touches it only for Kaption's own executable).</summary>
        public static StartWithWindowsSwitch Default { get; } = new(ConfigSettingsStore.Instance, WindowsStartup.ApplySetting);

        /// <param name="store">Where the setting is kept.</param>
        /// <param name="applyRunKey">Makes the Run key match the setting now; tests pass a recorder.</param>
        public StartWithWindowsSwitch(ISettingsStore store, Action<bool> applyRunKey)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _applyRunKey = applyRunKey ?? throw new ArgumentNullException(nameof(applyRunKey));
        }

        /// <summary>Raised after every <see cref="Set"/>, from the thread that called it, with the value now in force.</summary>
        public event Action<bool> Changed;

        public bool IsOn => _store.Get(WindowsStartup.SettingKey, false);

        /// <summary>Stores the choice, makes the Run key follow at once (unticking must leave nothing in it), tells the other doors.</summary>
        /// <param name="where">For the log: which door the player used.</param>
        public void Set(bool on, string where)
        {
            _store.Set(WindowsStartup.SettingKey, on);
            try { _applyRunKey(on); }
            catch (Exception ex)
            {
                // ApplySetting never throws; a replacement that does must not lose the choice, which is saved. The next launch repairs the entry.
                Logger.Log.Warn($"Start with Windows: the Run entry could not follow ({ex.Message}).");
            }
            Logger.Log.Info($"Start with Windows turned {(on ? "on" : "off")} on {where}.");
            Changed?.Invoke(on);
        }
    }
}
