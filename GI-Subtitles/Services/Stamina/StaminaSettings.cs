using System;
using System.Globalization;
using GI_Subtitles.Core.Config;

namespace GI_Subtitles.Services.Stamina
{
    // Reader settings and readings stay on this PC.
    public static class StaminaSettings
    {
        public const string EnabledKey = "Stamina.Enabled";
        public const string NoticeKey = "Stamina.Notice";
        public const string NoticeLeadMinutesKey = "Stamina.NoticeLeadMinutes";
        public const string GateRetrySecondsKey = "Stamina.GateRetrySeconds";
        public const string SaveSamplesKey = "Stamina.SaveSamples";
        public const string SampleLimitKey = "Stamina.SampleLimit";
        private const string ReadingKeyPrefix = "Stamina.Reading.";
        private const string ArmedKeyPrefix = "Stamina.NoticeArmed.";
        private const string SeenKeyPrefix = "Stamina.Seen.";

        public const int DefaultNoticeLeadMinutes = 30, MinNoticeLeadMinutes = 0, MaxNoticeLeadMinutes = 600;
        public const int DefaultGateRetrySeconds = 60, MinGateRetrySeconds = 15, MaxGateRetrySeconds = 3600;
        public const int DefaultSampleLimit = 200, MinSampleLimit = 10, MaxSampleLimit = 5000;

        // Changes to reading or notices are raised on the writing thread.
        public static event Action Changed;

        /// <summary>The player's consent to read the number off the game screen. Off until they switch it on.</summary>
        public static bool Enabled
        {
            get => Config.Get(EnabledKey, false);
            set
            {
                if (Config.Get(EnabledKey, false) == value) return;
                Config.Set(EnabledKey, value);
                Changed?.Invoke();
            }
        }

        public static bool Notice
        {
            get => Config.Get(NoticeKey, true);
            set
            {
                if (Config.Get(NoticeKey, true) == value && Config.Has(NoticeKey)) return;
                Config.Set(NoticeKey, value);
                Changed?.Invoke();
            }
        }

        public static TimeSpan NoticeLead =>
            TimeSpan.FromMinutes(Math.Clamp(Config.Get(NoticeLeadMinutesKey, DefaultNoticeLeadMinutes), MinNoticeLeadMinutes, MaxNoticeLeadMinutes));

        public static TimeSpan GateRetry =>
            TimeSpan.FromSeconds(Math.Clamp(Config.Get(GateRetrySecondsKey, DefaultGateRetrySeconds), MinGateRetrySeconds, MaxGateRetrySeconds));

        // Either the stamina sample setting or helper diagnostics can
        // enable local pictures of reads and misses.
        public static bool SaveSamples => Assist.AssistSettings.SaveSamples;

        /// <summary>The most sample pictures kept per game; the oldest go first.</summary>
        public static int SampleLimit => Math.Clamp(Config.Get(SampleLimitKey, DefaultSampleLimit), MinSampleLimit, MaxSampleLimit);

        public static StaminaReading LoadReading(string wireId) =>
            string.IsNullOrEmpty(wireId) ? null : ParseReading(Config.Get<string>(ReadingKeyPrefix + wireId, null));

        public static void SaveReading(string wireId, StaminaReading reading)
        {
            if (string.IsNullOrEmpty(wireId) || reading == null) return;
            Config.Set(ReadingKeyPrefix + wireId, FormatReading(reading));
        }

        // Track confirmations separately so seeing a full pool again never moves its fill time.
        public static DateTimeOffset? LoadSeen(string wireId)
        {
            if (string.IsNullOrEmpty(wireId)) return null;
            long ms = Config.Get(SeenKeyPrefix + wireId, 0L);
            if (ms <= 0) return null;
            try { return DateTimeOffset.FromUnixTimeMilliseconds(ms); }
            catch (ArgumentOutOfRangeException) { return null; }
        }

        public static void SaveSeen(string wireId, DateTimeOffset at)
        {
            if (!string.IsNullOrEmpty(wireId)) Config.Set(SeenKeyPrefix + wireId, at.ToUnixTimeMilliseconds());
        }

        public static bool LoadArmed(string wireId) => !string.IsNullOrEmpty(wireId) && Config.Get(ArmedKeyPrefix + wireId, false);

        public static void SaveArmed(string wireId, bool armed)
        {
            if (string.IsNullOrEmpty(wireId) || Config.Get(ArmedKeyPrefix + wireId, false) == armed) return;
            Config.Set(ArmedKeyPrefix + wireId, armed);
        }

        // Save reading, freshness and notice state atomically so a crash cannot lose a reminder.
        // A one-point correction preserves the existing notice.
        public static void SaveAccepted(string wireId, StaminaReading reading, bool? armed, DateTimeOffset seen)
        {
            if (string.IsNullOrEmpty(wireId) || reading == null) return;
            var values = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, object>>
            {
                new(ReadingKeyPrefix + wireId, FormatReading(reading)),
                new(SeenKeyPrefix + wireId, seen.ToUnixTimeMilliseconds()),
            };
            if (armed is bool owed) values.Add(new(ArmedKeyPrefix + wireId, owed));
            Config.SetMany(values);
        }

        public static void Forget(string wireId)
        {
            if (string.IsNullOrEmpty(wireId)) return;
            Config.SetMany(new System.Collections.Generic.KeyValuePair<string, object>[]
            {
                new(ReadingKeyPrefix + wireId, null), new(SeenKeyPrefix + wireId, null), new(ArmedKeyPrefix + wireId, null),
            });
            Changed?.Invoke();
        }

        /// <summary>"value|unix milliseconds|seconds to the next point", invariant culture.</summary>
        public static string FormatReading(StaminaReading r) => string.Create(CultureInfo.InvariantCulture,
            $"{r.Value}|{r.At.ToUnixTimeMilliseconds()}|{r.NextInSeconds:0.###}");

        public static StaminaReading ParseReading(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            string[] parts = text.Split('|');
            if (parts.Length != 3) return null;
            if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int value) || value > 99999) return null;
            if (!long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out long ms)) return null;
            if (!double.TryParse(parts[2], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double nextIn)
                || !double.IsFinite(nextIn) || nextIn < 0 || nextIn > 86400) return null;
            try { return new StaminaReading(value, DateTimeOffset.FromUnixTimeMilliseconds(ms), nextIn); }
            catch (ArgumentOutOfRangeException) { return null; }
        }
    }
}
