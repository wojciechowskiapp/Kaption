using System;
using GI_Subtitles.Core.Settings;

namespace GI_Subtitles.Services.QuickTranslate
{
    public enum QuickTranslateCloseMode
    {
        Auto,
        Timed,
        Manual
    }

    /// <summary>
    /// User options for the Ctrl+Q popup. Read fresh for every popup, so Settings changes
    /// apply without a restart. Defaults live here, never in Config.json.
    /// </summary>
    public sealed class QuickTranslateSettings
    {
        public const string CloseModeKey = "QuickTranslateCloseMode";
        public const string SecondsKey = "QuickTranslateSeconds";
        public const string FontSizeKey = "QuickTranslateFontSize";
        public const string AutoGuideKey = "QuickTranslateAutoGuide";

        public const int DefaultSeconds = 8;
        public const int MinSeconds = 2;
        public const int MaxSeconds = 120;
        public const int DefaultFontSize = 16;
        public const int MinFontSize = 12;
        public const int MaxFontSize = 28;

        public QuickTranslateCloseMode CloseMode { get; }
        public int Seconds { get; }
        public int FontSize { get; }
        public bool AutoGuide { get; private init; } = true;

        private QuickTranslateSettings(QuickTranslateCloseMode mode, int seconds, int fontSize)
        {
            CloseMode = mode;
            Seconds = seconds;
            FontSize = fontSize;
        }

        public static QuickTranslateSettings FromValues(string mode, int seconds, int fontSize, bool autoGuide = true)
        {
            if (!Enum.TryParse(mode ?? "", ignoreCase: true, out QuickTranslateCloseMode parsed) ||
                !Enum.IsDefined(typeof(QuickTranslateCloseMode), parsed))
            {
                parsed = QuickTranslateCloseMode.Auto;
            }
            return new QuickTranslateSettings(
                parsed,
                Math.Clamp(seconds, MinSeconds, MaxSeconds),
                Math.Clamp(fontSize, MinFontSize, MaxFontSize)) { AutoGuide = autoGuide };
        }

        public static QuickTranslateSettings Load() => Load(ConfigSettingsStore.Instance);

        public static QuickTranslateSettings Load(ISettingsStore store)
        {
            bool autoGuide;
            try { autoGuide = store.Get(AutoGuideKey, true); }
            catch { autoGuide = true; }
            try
            {
                return FromValues(
                    store.Get(CloseModeKey, nameof(QuickTranslateCloseMode.Auto)),
                    store.Get(SecondsKey, DefaultSeconds),
                    store.Get(FontSizeKey, DefaultFontSize),
                    autoGuide);
            }
            catch
            {
                // A hand-edited Config.json with the wrong value type must not break Ctrl+Q.
                return FromValues(null, DefaultSeconds, DefaultFontSize, autoGuide);
            }
        }
    }
}
