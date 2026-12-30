using System;
using GI_Subtitles.Core.Settings;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Services.Startup
{
    // All controls share this switch. Save even an unchanged value
    // because a missing key means the player never chose.
    public sealed class StartWithWindowsSwitch
    {
        private readonly ISettingsStore _store;
        private readonly Action<bool> _applyRunKey;

        public static StartWithWindowsSwitch Default { get; } = new(ConfigSettingsStore.Instance, WindowsStartup.ApplySetting);

        public StartWithWindowsSwitch(ISettingsStore store, Action<bool> applyRunKey)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _applyRunKey = applyRunKey ?? throw new ArgumentNullException(nameof(applyRunKey));
        }

        // Notify other controls on the caller's thread after every choice.
        public event Action<bool> Changed;

        public bool IsOn => _store.Get(WindowsStartup.SettingKey, false);

        // Apply the Run key immediately so disabling startup leaves no entry.
        public void Set(bool on, string where)
        {
            _store.Set(WindowsStartup.SettingKey, on);
            try { _applyRunKey(on); }
            catch (Exception ex)
            {
                // Preserve the saved choice if registry access fails. The next launch repairs it.
                Logger.Log.Warn($"Start with Windows: the Run entry could not follow ({ex.Message}).");
            }
            Logger.Log.Info($"Start with Windows turned {(on ? "on" : "off")} on {where}.");
            Changed?.Invoke(on);
        }
    }
}
