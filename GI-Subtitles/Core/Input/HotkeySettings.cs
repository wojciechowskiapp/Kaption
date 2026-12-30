using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Windows.Input;
using System.Xml.Serialization;
using GI_Subtitles.Common;
using GI_Subtitles.Models;

namespace GI_Subtitles.Core.Input
{
    [XmlRoot("HotkeySettings")]
    public class HotkeySettings
    {
        [XmlArray("Hotkeys")]
        [XmlArrayItem("Hotkey")]
        public List<HotkeyData> Hotkeys { get; set; } = new List<HotkeyData>();

        // Only actions offered in this build participate in editing and duplicate checks.
        internal List<HotkeyData> EditableHotkeys() => Hotkeys.FindAll(h => HotkeyScope.IsAvailable(h.Id));

        internal HotkeySettings WithEdits(IEnumerable<HotkeyViewModel> edited)
        {
            var settings = new HotkeySettings();
            foreach (var h in edited)
            {
                settings.Hotkeys.Add(new HotkeyData
                {
                    Id = h.Id,
                    Description = h.Description,
                    IsCtrl = h.IsCtrl,
                    IsShift = h.IsShift,
                    IsAlt = h.IsAlt,
                    SelectedKey = h.SelectedKey
                });
            }
            // Keep bindings hidden in this build unless the player reassigned their combination.
            return HotkeySettingsManager.MergeMissingDefaults(settings, this);
        }
    }

    public static class HotkeySettingsManager
    {
        private static string _settingsPath = Path.Combine(
            Services.Data.GameDataPaths.Root, "hotkeySettings.xml");

        public static HotkeySettings LoadSettings()
        {
            if (!File.Exists(_settingsPath))
            {
                return GetDefaultSettings();
            }

            try
            {
                using (var reader = new StreamReader(_settingsPath))
                {
                    var serializer = new XmlSerializer(typeof(HotkeySettings));
                    return MergeMissingDefaults((HotkeySettings)serializer.Deserialize(reader), GetDefaultSettings());
                }
            }
            catch
            {
                return GetDefaultSettings();
            }
        }

        // A missing action gets its default, or no keys while the player uses that combination elsewhere:
        // its row stays, so they can give it another one.
        public static HotkeySettings MergeMissingDefaults(HotkeySettings loaded, HotkeySettings defaults)
        {
            if (loaded?.Hotkeys == null) return defaults;
            if (defaults?.Hotkeys == null) return loaded;

            var merged = new HotkeySettings { Hotkeys = new List<HotkeyData>(loaded.Hotkeys) };
            merged.Hotkeys.RemoveAll(h => h.SelectedKey == '\0' || !HotkeyScope.Allowed(h.Id, h.SelectedKey, h.IsCtrl, h.IsShift, h.IsAlt));
            foreach (var d in defaults.Hotkeys)
            {
                if (merged.Hotkeys.Exists(h => h.Id == d.Id)) continue;
                bool taken = merged.Hotkeys.Exists(h => SameCombination(h, d));
                merged.Hotkeys.Add(taken ? new HotkeyData { Id = d.Id, Description = d.Description } : d);
            }
            return merged;
        }

        private static bool SameCombination(HotkeyData a, HotkeyData b) =>
            a.IsCtrl == b.IsCtrl && a.IsShift == b.IsShift && a.IsAlt == b.IsAlt &&
            char.ToUpperInvariant(a.SelectedKey) == char.ToUpperInvariant(b.SelectedKey);

        public static void SaveSettings(HotkeySettings settings)
        {
            try
            {
                using (var writer = new StreamWriter(_settingsPath))
                {
                    var serializer = new XmlSerializer(typeof(HotkeySettings));
                    serializer.Serialize(writer, settings);
                }
            }
            catch (Exception ex) { Logger.Log.Error($"Failed to save hotkey settings: {ex.Message}"); }
        }

        // Persist reset defaults so they survive a restart.
        public static HotkeySettings ResetToDefaults()
        {
            var defaults = GetDefaultSettings();
            SaveSettings(defaults);
            return defaults;
        }

        private static string GetLocalizedString(string resourceKey, string fallback)
        {
            try
            {
                var app = System.Windows.Application.Current;
                if (app != null)
                {
                    var value = app.TryFindResource(resourceKey) as string;
                    if (!string.IsNullOrEmpty(value))
                    {
                        return value;
                    }
                }
            }
            catch
            {
            }
            return fallback;
        }

        internal static HotkeySettings GetDefaultSettings()
        {
            return new HotkeySettings
            {
                Hotkeys = new List<HotkeyData>
                {
                    new HotkeyData
                    {
                        Id = 9000, IsCtrl = true, IsShift = true, SelectedKey = 'S',
                        Description = GetLocalizedString("Hotkey_9000_Description", "开始/停止识别字幕")
                    },
                    new HotkeyData
                    {
                        Id = 9001, IsCtrl = true, IsShift = true, SelectedKey = 'R',
                        Description = GetLocalizedString("Hotkey_9001_Description", "选择字幕区域（第一行）")
                    },
                    new HotkeyData
                    {
                        Id = 9002, IsCtrl = true, IsShift = true, SelectedKey = 'H',
                        Description = GetLocalizedString("Hotkey_9002_Description", "隐藏双语字幕")
                    },
                    new HotkeyData
                    {
                        Id = 9003, IsCtrl = true, IsShift = true, SelectedKey = 'D',
                        Description = GetLocalizedString("Hotkey_9003_Description", "Show the dialogue frame and the shortcuts")
                    },
                    new HotkeyData
                    {
                        // Ctrl+1 is near WASD and avoids dead keys on layouts
                        // where backtick is hard to type.
                        Id = 9004, IsCtrl = true, IsShift = false, SelectedKey = '1',
                        Description = GetLocalizedString("Hotkey_9004_Description", "立即识别翻译")
                    },
                    new HotkeyData
                    {
                        Id = 9005, IsCtrl = true, IsShift = false, SelectedKey = 'Q',
                        Description = GetLocalizedString("Hotkey_9005_Description", "Quick translate selected area")
                    },
                    new HotkeyData
                    {
                        Id = 9006, IsCtrl = true, IsShift = true, SelectedKey = 'Q',
                        Description = GetLocalizedString("Hotkey_9006_Description", "Translate the last area again")
                    },
                    new HotkeyData
                    {
                        Id = FixLineHotkeyId, IsCtrl = true, IsShift = true, SelectedKey = 'E',
                        Description = GetLocalizedString("Hotkey_9007_Description", "Fix the last subtitle")
                    },
                    new HotkeyData
                    {
                        Id = PlayerChatHotkeyId, IsCtrl = true, SelectedKey = 'K',
                        Description = GetLocalizedString("Hotkey_9008_Description", "Open or close player chat")
                    }
                }
            };
        }

        public const int FixLineHotkeyId = 9007;
        public const int PlayerChatHotkeyId = 9008;

        public static List<char> AvailableKeys()
        {
            var keys = new List<char>(37);
            for (char c = 'A'; c <= 'Z'; c++) keys.Add(c);
            for (char c = '0'; c <= '9'; c++) keys.Add(c);
            keys.Add('`');
            return keys;
        }

        private static readonly object RegistrationGate = new object();
        private static readonly HashSet<int> NotRegistered = new HashSet<int>();

        /// <summary>Settings reports each RegisterHotKey result, so copy never names a shortcut another app owns.</summary>
        public static void ReportRegistration(int id, bool registered)
        {
            lock (RegistrationGate)
            {
                if (registered) NotRegistered.Remove(id);
                else NotRegistered.Add(id);
            }
        }

        // A binding can be absent after a conflict or unavailable because Windows refused it.
        public static string DescribeBinding(int id)
        {
            if (!HotkeyScope.IsWanted(id, GI_Subtitles.Services.Chat.PlayerChatClient.SwitchedOn)) return null;
            lock (RegistrationGate)
            {
                if (NotRegistered.Contains(id)) return null;
            }
            try
            {
                var hotkey = LoadSettings().Hotkeys?.Find(h => h.Id == id);
                return hotkey == null || hotkey.SelectedKey == '\0' ? null : Describe(hotkey);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Could not read the hotkey settings: {ex.Message}");
                return null;
            }
        }

        public static string Describe(HotkeyData hotkey)
        {
            var parts = new List<string>(4);
            if (hotkey.IsCtrl) parts.Add("Ctrl");
            if (hotkey.IsShift) parts.Add("Shift");
            if (hotkey.IsAlt) parts.Add("Alt");
            if (hotkey.SelectedKey != '\0') parts.Add(HotkeyScope.KeyName(hotkey.SelectedKey));
            return string.Join("+", parts);
        }
    }

    public class HotkeyViewModel : INotifyPropertyChanged
    {
        private int _id;
        private string _description;
        private bool _isCtrl;
        private bool _isShift;
        private bool _isAlt;
        private char _selectedKey;
        private bool _isEditing;
        private List<char> _availableKeys;

        public event PropertyChangedEventHandler PropertyChanged;

        public int Id
        {
            get => _id;
            set
            {
                _id = value;
                OnPropertyChanged(nameof(Id));
            }
        }

        public string Description
        {
            get => _description;
            set
            {
                _description = value;
                OnPropertyChanged(nameof(Description));
            }
        }

        private string _infoText;
        public string InfoText
        {
            get => _infoText;
            set { _infoText = value; OnPropertyChanged(nameof(InfoText)); }
        }

        // XAML uses this flag to group advanced shortcuts in the same list.
        private bool _isAdvanced;
        public bool IsAdvanced
        {
            get => _isAdvanced;
            set { _isAdvanced = value; OnPropertyChanged(nameof(IsAdvanced)); }
        }

        public bool IsCtrl
        {
            get => _isCtrl;
            set
            {
                _isCtrl = value;
                OnPropertyChanged(nameof(IsCtrl));
                OnPropertyChanged(nameof(GetHotkeyText));
                OnPropertyChanged(nameof(DisplayText));
            }
        }

        public bool IsShift
        {
            get => _isShift;
            set
            {
                _isShift = value;
                OnPropertyChanged(nameof(IsShift));
                OnPropertyChanged(nameof(GetHotkeyText));
                OnPropertyChanged(nameof(DisplayText));
            }
        }

        public bool IsAlt
        {
            get => _isAlt;
            set
            {
                _isAlt = value;
                OnPropertyChanged(nameof(IsAlt));
                OnPropertyChanged(nameof(GetHotkeyText));
                OnPropertyChanged(nameof(DisplayText));
            }
        }

        public char SelectedKey
        {
            get => _selectedKey;
            set
            {
                _selectedKey = value;
                OnPropertyChanged(nameof(SelectedKey));
                OnPropertyChanged(nameof(GetHotkeyText));
                OnPropertyChanged(nameof(DisplayText));
            }
        }

        public bool IsEditing
        {
            get => _isEditing;
            set
            {
                _isEditing = value;
                OnPropertyChanged(nameof(IsEditing));
                OnPropertyChanged(nameof(ButtonText));
                OnPropertyChanged(nameof(DisplayText));
            }
        }

        public string DisplayText
        {
            get
            {
                if (IsEditing)
                {
                    try
                    {
                        var prompt = System.Windows.Application.Current?
                            .TryFindResource("Hotkey_Recording_Prompt") as string;
                        if (!string.IsNullOrEmpty(prompt)) return prompt;
                    }
                    catch { }
                    return "Press a shortcut…";
                }
                if (SelectedKey == '\0')
                    return System.Windows.Application.Current?.TryFindResource("Hotkey_Unset") as string ?? "Set a shortcut";
                var parts = new List<string>();
                if (IsCtrl) parts.Add("Ctrl");
                if (IsShift) parts.Add("Shift");
                if (IsAlt) parts.Add("Alt");
                parts.Add(HotkeyScope.KeyName(SelectedKey));
                return string.Join(" + ", parts);
            }
        }

        public List<char> AvailableKeys
        {
            get => _availableKeys;
            set
            {
                _availableKeys = value;
                OnPropertyChanged(nameof(AvailableKeys));
            }
        }

        public string ButtonText => IsEditing ? "Cancel" : "Edit";

        public string GetHotkeyText()
        {
            var parts = new List<string>();
            if (IsCtrl) parts.Add("Ctrl");
            if (IsShift) parts.Add("Shift");
            if (IsAlt) parts.Add("Alt");
            parts.Add(HotkeyScope.KeyName(SelectedKey));
            return string.Join("+", parts);
        }

        protected virtual void OnPropertyChanged(string propertyName)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}

