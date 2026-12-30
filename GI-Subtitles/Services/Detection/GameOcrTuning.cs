using System;
using System.Text;
using GI_Subtitles.Core.Config;

namespace GI_Subtitles.Services.Detection
{
    /// <summary>
    /// Keep pacing defaults in game profiles. Even a default saved to Config overrides every game's timing,
    /// which can cause flicker on typed dialogue or missed lines in faster games.
    /// </summary>
    public static class GameOcrTuning
    {
        // Benchmarks must share the application's fallback values.
        public const int DefaultOcrIntervalMs = 100;
        public const int DefaultStabilityWindow = 5;
        public const int DefaultStableFramesChain = 2;
        public const int DefaultStableFramesDefault = 3;
        public const double DefaultForceOcrAfterSeconds = 1.0;

        // Settings must use these same bounds to avoid silently changing valid values.
        public const int MinOcrIntervalMs = 50;
        public const int MaxOcrIntervalMs = 1000;
        public const int MinStabilityWindow = 1;
        public const int MaxStabilityWindow = 30;
        public const int MinStableFrames = 1;
        public const int MaxStableFrames = 30;
        public const double MinForceOcrAfterSeconds = 0.1;
        public const double MaxForceOcrAfterSeconds = 10.0;

        /// <summary>
        /// The pacing migration clears these keys so profile defaults can take effect.
        /// </summary>
        public static readonly string[] ConfigKeys =
        {
            "OcrInterval",
            "StabilityWindow",
            "StableFramesChain",
            "StableFramesDefault",
            "ForceOcrAfterSeconds",
        };

        public static int OcrIntervalMs() =>
            Math.Clamp(ResolveInt("OcrInterval", p => p.OcrIntervalMs, DefaultOcrIntervalMs),
                       MinOcrIntervalMs, MaxOcrIntervalMs);

        /// <summary>Measured in capture ticks.</summary>
        public static int StabilityWindow() =>
            Math.Clamp(ResolveInt("StabilityWindow", p => p.StabilityWindowFrames, DefaultStabilityWindow),
                       MinStabilityWindow, MaxStabilityWindow);

        public static int StableFramesChain() =>
            Math.Clamp(ResolveInt("StableFramesChain", p => p.StableFramesChain, DefaultStableFramesChain),
                       MinStableFrames, MaxStableFrames);

        public static int StableFramesDefault() =>
            Math.Clamp(ResolveInt("StableFramesDefault", p => p.StableFramesDefault, DefaultStableFramesDefault),
                       MinStableFrames, MaxStableFrames);

        public static double ForceOcrAfterSeconds() =>
            Math.Clamp(ResolveDouble("ForceOcrAfterSeconds", p => p.ForceOcrAfterSeconds, DefaultForceOcrAfterSeconds),
                       MinForceOcrAfterSeconds, MaxForceOcrAfterSeconds);

        internal static int ResolvePrecedence(bool keyIsSet, int configValue, int? profileValue, int globalFallback)
            => keyIsSet ? configValue : (profileValue ?? globalFallback);

        internal static double ResolvePrecedence(bool keyIsSet, double configValue, double? profileValue, double globalFallback)
            => keyIsSet ? configValue : (profileValue ?? globalFallback);

        /// <summary>
        /// Log once at startup to expose settings that override a game's pacing.
        /// </summary>
        public static string Describe()
        {
            GameRegionProfile p = CurrentProfile();
            var sb = new StringBuilder();
            sb.Append("OCR pacing for ").Append(p.GameId).Append(": ");
            Append(sb, "interval", "OcrInterval", OcrIntervalMs(), p.OcrIntervalMs.HasValue);
            sb.Append(", ");
            Append(sb, "window", "StabilityWindow", StabilityWindow(), p.StabilityWindowFrames.HasValue);
            sb.Append(", ");
            Append(sb, "stableChain", "StableFramesChain", StableFramesChain(), p.StableFramesChain.HasValue);
            sb.Append(", ");
            Append(sb, "stableDefault", "StableFramesDefault", StableFramesDefault(), p.StableFramesDefault.HasValue);
            sb.Append(", ");
            Append(sb, "forceAfter", "ForceOcrAfterSeconds", ForceOcrAfterSeconds(), p.ForceOcrAfterSeconds.HasValue);
            return sb.ToString();
        }

        private static void Append(StringBuilder sb, string label, string configKey, object value, bool profileHasValue)
        {
            string source = Config.Has(configKey)
                ? "user pin"
                : profileHasValue ? "profile" : "global default";
            sb.Append(label).Append('=').Append(value).Append(" (").Append(source).Append(')');
        }

        private static GameRegionProfile CurrentProfile() =>
            GameRegionProfile.Get(Config.Get<string>("Game", "Genshin"));

        // Skip unused profile lookups on every tick.
        // Each takes a config lock and can allocate a fallback profile.

        private static int ResolveInt(
            string configKey,
            Func<GameRegionProfile, int?> profileField,
            int globalFallback)
        {
            if (Config.Has(configKey))
                return ResolvePrecedence(true, Config.Get<int>(configKey, globalFallback), null, globalFallback);

            return ResolvePrecedence(false, globalFallback, profileField(CurrentProfile()), globalFallback);
        }

        private static double ResolveDouble(
            string configKey,
            Func<GameRegionProfile, double?> profileField,
            double globalFallback)
        {
            if (Config.Has(configKey))
                return ResolvePrecedence(true, Config.Get<double>(configKey, globalFallback), null, globalFallback);

            return ResolvePrecedence(false, globalFallback, profileField(CurrentProfile()), globalFallback);
        }
    }
}
