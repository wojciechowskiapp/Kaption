using System;
using System.Linq;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Stamina;

namespace GI_Subtitles.Services.Assist
{
    // Each reader requires separate opt-in. Preserve Stamina.Enabled so existing choices survive.
    public static class AssistSettings
    {
        public const string StaminaReader = "stamina";
        public const string ReaderKeyPrefix = "Assist.Reader.";
        public const string SaveSamplesKey = "Assist.SaveSamples";
        public const string SampleLimitKey = "Assist.SampleLimit";
        public const string SampleMegabytesKey = "Assist.SampleMegabytes";

        public const int DefaultSampleLimit = 200, MinSampleLimit = 10, MaxSampleLimit = 5000;
        public const int DefaultSampleMegabytes = 20, MinSampleMegabytes = 1, MaxSampleMegabytes = 500;

        /// <summary>Raised after a reader's switch or the samples switch changes, from the thread that changed it.</summary>
        public static event Action Changed;

        static AssistSettings()
        {
            StaminaSettings.Changed += () => Changed?.Invoke();
        }

        public static bool IsOn(string readerId)
        {
            if (string.IsNullOrEmpty(readerId)) return false;
            return readerId == StaminaReader ? StaminaSettings.Enabled : Config.Get(ReaderKeyPrefix + readerId, false);
        }

        public static void SetOn(string readerId, bool on)
        {
            if (string.IsNullOrEmpty(readerId) || IsOn(readerId) == on) return;
            if (readerId == StaminaReader)
            {
                StaminaSettings.Enabled = on; // raises Changed through the forward above
                return;
            }
            Config.Set(ReaderKeyPrefix + readerId, on);
            Changed?.Invoke();
        }

        public static bool AnyOn(GameRegistry games) =>
            games != null && games.Listed.Any(g => g.Desktop?.Assist?.Readers != null && g.Desktop.Assist.Readers.Keys.Any(IsOn));

        // Samples include refusals and near misses, never full frames.
        // Honor Stamina.SaveSamples and clear it when switching off so the checkbox reflects actual capture.
        public static bool SaveSamples
        {
            get => Config.Get(SaveSamplesKey, false) || Config.Get(StaminaSettings.SaveSamplesKey, false);
            set
            {
                if (SaveSamples == value) return;
                Config.SetMany(new System.Collections.Generic.KeyValuePair<string, object>[]
                {
                    new(SaveSamplesKey, value), new(StaminaSettings.SaveSamplesKey, null),
                });
                Changed?.Invoke();
            }
        }

        // Evict the oldest samples first.
        public static int SampleLimit => Math.Clamp(Config.Get(SampleLimitKey, DefaultSampleLimit), MinSampleLimit, MaxSampleLimit);

        /// <summary>The most a sample folder may hold, in bytes.</summary>
        public static long SampleBytes =>
            Math.Clamp(Config.Get(SampleMegabytesKey, DefaultSampleMegabytes), MinSampleMegabytes, MaxSampleMegabytes) * 1024L * 1024L;
    }
}
