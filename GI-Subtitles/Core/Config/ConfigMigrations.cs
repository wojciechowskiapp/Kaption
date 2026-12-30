using GI_Subtitles.Common;

namespace GI_Subtitles.Core.Config
{
    // Stored keys override new defaults. Keep migrations safe to repeat
    // and preserve explicit choices unless noted.
    public static class ConfigMigrations
    {
        private const int CurrentVersion = 6;

        private const string VersionKey = "ConfigMigrationVersion";

        public static void RunAll()
        {
            int storedVersion;
            try
            {
                storedVersion = Config.Get<int>(VersionKey, 0);
            }
            catch
            {
                // A hand-edited version can be invalid. Replay instead of blocking startup.
                storedVersion = 0;
            }

            if (storedVersion >= CurrentVersion) return;

            Logger.Log.Info(
                $"ConfigMigrations: running {storedVersion + 1}..{CurrentVersion}");

            for (int v = storedVersion + 1; v <= CurrentVersion; v++)
            {
                try
                {
                    ApplyMigration(v);
                    Config.Set(VersionKey, v);
                }
                catch (System.Exception ex)
                {
                    // Leave the version unchanged so the next launch retries.
                    Logger.Log.Warn(
                        $"ConfigMigrations: migration v{v} threw ({ex.GetType().Name}: {ex.Message}); " +
                        $"keeping stored version at {v - 1}, will retry next launch.");
                    return;
                }
            }

            Logger.Log.Info($"ConfigMigrations: up-to-date at v{CurrentVersion}.");
        }

        private static void ApplyMigration(int version)
        {
            switch (version)
            {
                case 1:
                    Migration1_OcrInterval_200_to_100();
                    return;

                case 2:
                    Migration2_OcrInterval_Defer_To_GameProfile();
                    return;

                case 3:
                    Migration3_UiRefreshInterval_200_to_150();
                    return;

                case 4:
                    Migration4_ResetPacingToMeasuredProfiles();
                    return;

                case 5:
                    Migration5_UiLanguage_PolishOrEnglish();
                    return;

                case 6:
                    Migration6_StartWithWindows_OnUnlessChosen();
                    return;

                default:
                    Logger.Log.Warn($"ConfigMigrations: unknown version {version} — nothing to apply.");
                    return;
            }
        }

        // Remove only the 200 ms default so each game can use its own interval.
        private static void Migration1_OcrInterval_200_to_100()
        {
            const string key = "OcrInterval";
            if (!Config.Has(key))
            {
                Logger.Log.Info("ConfigMigrations v1: OcrInterval not set — per-game profile will apply.");
                return;
            }

            int current = Config.Get<int>(key, 0);
            if (current == 200)
            {
                Config.Remove(key);
                Logger.Log.Info("ConfigMigrations v1: OcrInterval=200 removed — per-game profile (Genshin=100ms, HSR=60ms) now applies.");
            }
            else
            {
                Logger.Log.Info($"ConfigMigrations v1: OcrInterval={current} is user-tuned; keeping, profile default ignored.");
            }
        }

        // Both 100 and 200 ms were defaults. Either would override Star Rail's 60 ms profile.
        private static void Migration2_OcrInterval_Defer_To_GameProfile()
        {
            const string key = "OcrInterval";
            if (!Config.Has(key))
            {
                Logger.Log.Info("ConfigMigrations v2: OcrInterval not set — per-game profile already applying.");
                return;
            }

            int current = Config.Get<int>(key, 0);
            if (current == 100 || current == 200)
            {
                Config.Remove(key);
                Logger.Log.Info($"ConfigMigrations v2: OcrInterval={current} removed — per-game profile (Genshin=100ms, HSR=60ms) now applies.");
            }
            else
            {
                Logger.Log.Info($"ConfigMigrations v2: OcrInterval={current} is user-tuned; keeping.");
            }
        }

        // A 150 ms refresh shows matched lines sooner without running OCR more often.
        // Preserve custom intervals.
        private static void Migration3_UiRefreshInterval_200_to_150()
        {
            const string key = "UiRefreshInterval";
            int? target = GetUiRefreshMigrationTarget(
                Config.Has(key),
                Config.Get<int>(key, 0));

            if (target.HasValue)
            {
                Config.Set(key, target.Value);
                Logger.Log.Info("ConfigMigrations v3: UiRefreshInterval=200 migrated to 150 ms.");
            }
            else if (Config.Has(key))
            {
                Logger.Log.Info(
                    $"ConfigMigrations v3: UiRefreshInterval={Config.Get<int>(key, 0)} is user-tuned; keeping.");
            }
            else
            {
                Logger.Log.Info("ConfigMigrations v3: UiRefreshInterval not set — new 150 ms default will apply.");
            }
        }

        internal static int? GetUiRefreshMigrationTarget(bool keyExists, int currentValue)
            => keyExists && currentValue == 200 ? 150 : null;

        // Use the resolver's list so no global override survives the reset.
        internal static string[] PacingKeys =>
            GI_Subtitles.Services.Detection.GameOcrTuning.ConfigKeys;

        // Reset even custom values once because OCR became 3.66 times faster. Log them so players can restore them.
        // Profiles were measured on 4,700 frames across eight scenes and three games at 1–5 times the processing cost.
        private static void Migration4_ResetPacingToMeasuredProfiles()
        {
            var cleared = new System.Collections.Generic.List<string>();

            foreach (string key in PacingKeys)
            {
                if (!Config.Has(key)) continue;

                // Reading JSON numbers as strings would report a conversion error
                // to Sentry for every key.
                double value = Config.Get<double>(key, double.NaN);
                cleared.Add(double.IsNaN(value)
                    ? key
                    : $"{key}={value.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)}");

                Config.Remove(key);
            }

            if (cleared.Count == 0)
            {
                Logger.Log.Info(
                    "ConfigMigrations v4: no pinned OCR pacing keys — measured per-game profiles already apply.");
                return;
            }

            Logger.Log.Info(
                $"ConfigMigrations v4: cleared {cleared.Count} pinned OCR pacing key(s) " +
                $"[{string.Join(", ", cleared)}] so the measured per-game profiles apply. " +
                "Re-pin in Settings > Advanced if a machine needs different pacing.");
        }

        // Match number and date formatting to the English fallback.
        // Leave an absent key to Windows language detection.
        private static void Migration5_UiLanguage_PolishOrEnglish()
        {
            string saved = Config.Get<string>("UILang", null);
            if (string.IsNullOrEmpty(saved)) return;
            string normalized = GI_Subtitles.Views.Shell.UiLanguage.Normalize(saved);
            if (string.Equals(saved, normalized, System.StringComparison.Ordinal)) return;
            Config.Set("UILang", normalized);
            Logger.Log.Info($"ConfigMigrations v5: UILang {saved} -> {normalized} (only Polish and English ship).");
        }

        // Daily notices rely on Windows startup. Enable it only if the player has never chosen or deferred it.
        // The tray repairs the Run entry on launch.
        private static void Migration6_StartWithWindows_OnUnlessChosen()
        {
            const string key = GI_Subtitles.Services.Startup.WindowsStartup.SettingKey;
            const string feature = GI_Subtitles.Services.Notices.WhatsNew.WhatsNewFeatures.StartWithWindows;
            bool has = Config.Has(key);
            // Only read when it decides: a stored value of another shape would be reported as an error by Config.Get.
            var answer = has ? null : GI_Subtitles.Services.Notices.WhatsNew.ConfigWhatsNewMemory.Default.AnswerOf(feature);
            if (!ShouldTurnOnStartWithWindows(has, answer))
            {
                Logger.Log.Info(has
                    ? "ConfigMigrations v6: start with Windows was chosen before; keeping it."
                    : $"ConfigMigrations v6: start with Windows was declined on the news card ({answer}); staying off.");
                return;
            }
            Config.Set(key, true);
            Logger.Log.Info("ConfigMigrations v6: start with Windows switched on (never chosen before).");
        }

        internal static bool ShouldTurnOnStartWithWindows(bool keyExists, GI_Subtitles.Services.Notices.WhatsNew.WhatsNewAnswer? newsCardAnswer) =>
            !keyExists && newsCardAnswer is not (GI_Subtitles.Services.Notices.WhatsNew.WhatsNewAnswer.Later
                or GI_Subtitles.Services.Notices.WhatsNew.WhatsNewAnswer.Never);
    }
}
