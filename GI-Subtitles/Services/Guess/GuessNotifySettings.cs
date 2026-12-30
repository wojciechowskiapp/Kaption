using System;
using System.Linq;
using System.Text.Json.Nodes;
using GI_Subtitles.Core.Config;

namespace GI_Subtitles.Services.Guess
{
    public static class GuessNotifySettings
    {
        public const string EnabledKey = "GuessNotify.Enabled";
        public const string LastShownDayKey = "GuessNotify.LastShownDay";
        public const string BaselineKey = "GuessNotify.Baseline";
        /// <summary>Debug builds only: a fixture URL in place of the standing endpoint. Never ApiUrl.</summary>
        public const string StandingUrlKey = "GuessNotify.StandingUrl";

        // The read cadence (GuessPollSchedule): unset keys follow the server's `poll`, then the defaults.
        public const string FirstDelaySecondsKey = "GuessNotify.FirstDelaySeconds";
        public const string PollMinutesKey = "GuessNotify.PollMinutes";
        public const string IdlePollMinutesKey = "GuessNotify.IdlePollMinutes";
        public const string NoSessionRecheckMinutesKey = "GuessNotify.NoSessionRecheckMinutes";
        public const string RetryMinutesKey = "GuessNotify.RetryMinutes";
        public const string GateRetrySecondsKey = "GuessNotify.GateRetrySeconds";

        // Read raw JSON so a malformed override is ignored without reporting an error on every poll.
        public static GuessPollPins Pins => PinsFrom(key => Config.Has(key) ? Config.Get<JsonNode>(key, null) : null);

        public static GuessPollSchedule Schedule(GuessStanding standing) =>
            GuessPollSchedule.Resolve(Pins, standing?.PollEvery, standing?.PollIdle);

        public static GuessPollPins PinsFrom(Func<string, JsonNode> read)
        {
            int? Pin(string key) => Number(read(key));
            int[] steps = read(RetryMinutesKey) is JsonArray a ? a.Select(Number).Where(n => n.HasValue).Select(n => n.Value).ToArray() : null;
            return new GuessPollPins(Pin(FirstDelaySecondsKey), Pin(PollMinutesKey), Pin(IdlePollMinutesKey), Pin(NoSessionRecheckMinutesKey),
                steps, Pin(GateRetrySecondsKey));
        }

        private static int? Number(JsonNode n)
        {
            if (n is not JsonValue v) return null;
            if (v.TryGetValue(out int i)) return i;
            // Clamped before the cast: a cast of a double past int's range does not saturate.
            if (v.TryGetValue(out double d) && double.IsFinite(d)) return (int)Math.Clamp(Math.Round(d), int.MinValue, int.MaxValue);
            return null;
        }

        // Notify all switches and the poller when the setting changes.
        public static event Action EnabledChanged;

        public static bool Enabled
        {
            get => Config.Get(EnabledKey, true);
            set
            {
                if (Config.Get(EnabledKey, true) == value && Config.Has(EnabledKey)) return;
                Config.Set(EnabledKey, value);
                EnabledChanged?.Invoke();
            }
        }

        // The daily cap uses the local delivery date in yyyy-MM-dd format.
        public static string LastShownDay
        {
            get => Config.Get<string>(LastShownDayKey, null);
            set => Config.Set(LastShownDayKey, value);
        }

        public static GuessBaselines Baselines
        {
            get => GuessBaselines.Parse(Config.Get<string>(BaselineKey, null));
            set => Config.Set(BaselineKey, (value ?? GuessBaselines.Empty).ToJson());
        }

        public static string StandingUrlOverride
        {
            get
            {
#if DEBUG
                string url = Config.Get<string>(StandingUrlKey, null)?.Trim();
                return IsAllowedFixtureUrl(url) ? url : null;
#else
                return null;
#endif
            }
        }

        /// <summary>A fixture may be local http or any https address; nothing else is fetched.</summary>
        internal static bool IsAllowedFixtureUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out Uri u)) return false;
            if (u.Scheme == Uri.UriSchemeHttps) return true;
            return u.Scheme == Uri.UriSchemeHttp && u.IsLoopback;
        }

        public static string Today(DateTime localNow) => localNow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
    }
}
