using System;
using System.Reflection;
using System.Threading;
using GI_Subtitles.Common;
using GI_Subtitles.Core.Config;

namespace GI_Subtitles.Services.OCR
{
    // Retry DirectML on a new build because runtime or model changes may fix stalls.
    // Keep the player's GPU preference intact. Explicit retry or re-enabling acceleration clears quarantine.
    internal static class OcrGpuQuarantine
    {
        public const string FlagKey = "OcrGpuQuarantine";
        public const string VersionKey = "OcrGpuQuarantineVersion";
        public const string ReasonKey = "OcrGpuQuarantineReason";
        public const string TimestampKey = "OcrGpuQuarantineUtc";
        public const string StrikesKey = "OcrGpuStrikes";
        public const string StrikesVersionKey = "OcrGpuStrikesVersion";

        /// <summary>
        /// Track live stalls separately.
        /// A GPU can warm up successfully and still stall during play.
        /// </summary>
        public const string RuntimeStrikeVersionKey = "OcrGpuRuntimeStrikeVersion";

        private static int _strikeThisSession;
        private static int _runtimeStrikeThisSession;

        public static bool StrikeThisSession => Volatile.Read(ref _strikeThisSession) == 1;

        // Show one tray notice per process even across several rebuilds.
        private static int _pendingUserNotice;

        public static string CurrentAppVersion =>
            Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.0.0.0";

        internal static bool IsActive(bool storedFlag, string storedVersion, string currentVersion)
        {
            if (!storedFlag) return false;
            if (string.IsNullOrWhiteSpace(storedVersion)) return false;
            if (string.IsNullOrWhiteSpace(currentVersion)) return false;
            return string.Equals(storedVersion.Trim(), currentVersion.Trim(), StringComparison.Ordinal);
        }

        public static bool IsActiveForCurrentVersion()
        {
            bool storedFlag = Config.Get(FlagKey, false);
            if (!storedFlag) return false;

            string storedVersion = Config.Get<string>(VersionKey, null);
            string currentVersion = CurrentAppVersion;
            if (IsActive(storedFlag, storedVersion, currentVersion))
                return true;

            Logger.Log.Info(
                $"Clearing GPU OCR quarantine from version '{storedVersion ?? "(none)"}' — " +
                $"this build is {currentVersion} and gets a fresh DirectML attempt.");
            ClearKeys();
            return false;
        }

        public static string Reason => Config.Get<string>(ReasonKey, null);

        /// <summary>ISO 8601 UTC.</summary>
        public static string EngagedUtc => Config.Get<string>(TimestampKey, null);

        /// <summary>
        /// Keep the first timestamp when the same build enters quarantine again.
        /// </summary>
        public static void Engage(string reason)
        {
            try
            {
                string currentVersion = CurrentAppVersion;
                bool alreadyActive = IsActive(
                    Config.Get(FlagKey, false),
                    Config.Get<string>(VersionKey, null),
                    currentVersion);

                Config.Set(FlagKey, true);
                Config.Set(VersionKey, currentVersion);
                Config.Set(ReasonKey, reason ?? "unspecified");
                if (!alreadyActive)
                {
                    Config.Set(TimestampKey, DateTime.UtcNow.ToString("o"));
                    Interlocked.Exchange(ref _pendingUserNotice, 1);
                    Logger.Log.Warn(
                        $"GPU OCR quarantined for version {currentVersion}: {reason}. " +
                        "Kaption will load the OCR engine on the CPU until the next update, " +
                        "or until \"Use GPU acceleration\" is re-ticked in Settings.");
                }
                else
                {
                    Logger.Log.Warn($"GPU OCR quarantine refreshed for version {currentVersion}: {reason}.");
                }
            }
            catch (Exception ex)
            {
                // A settings write failure must not block engine startup.
                Logger.Log.Warn($"Could not persist the GPU OCR quarantine: {ex.Message}");
            }
        }

        /// <summary>
        /// Require stalls in two sessions of this build.
        /// Exclude stalls explained by memory pressure.
        /// </summary>
        public static void RuntimeStall(string reason, bool counts)
        {
            NoteProcessorSession();
            if (!counts || Interlocked.Exchange(ref _runtimeStrikeThisSession, 1) == 1) return;
            try
            {
                string version = CurrentAppVersion;
                if (string.Equals(Config.Get<string>(RuntimeStrikeVersionKey, null), version, StringComparison.Ordinal))
                    Engage(reason + ", in a second session");
                else
                    Config.Set(RuntimeStrikeVersionKey, version);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Could not persist a GPU OCR strike: {ex.Message}");
            }
        }

        public static void NoteProcessorSession() => Interlocked.Exchange(ref _strikeThisSession, 1);

        public static void Clear(string source)
        {
            try
            {
                ClearStrikes();
                Interlocked.Exchange(ref _runtimeStrikeThisSession, 0);
                if (Config.Has(RuntimeStrikeVersionKey)) Config.Remove(RuntimeStrikeVersionKey);
                if (!Config.Has(FlagKey) && !Config.Has(VersionKey)) return;
                ClearKeys();
                Interlocked.Exchange(ref _pendingUserNotice, 0);
                Logger.Log.Info($"GPU OCR quarantine cleared ({source}); DirectML will be attempted on the next engine load.");
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Could not clear the GPU OCR quarantine: {ex.Message}");
            }
        }

        public static int RecordStrike()
        {
            Interlocked.Exchange(ref _strikeThisSession, 1);
            try
            {
                string version = CurrentAppVersion;
                int before = string.Equals(Config.Get<string>(StrikesVersionKey, null), version, StringComparison.Ordinal)
                    ? Config.Get(StrikesKey, 0)
                    : 0;
                Config.Set(StrikesKey, before + 1);
                Config.Set(StrikesVersionKey, version);
                return before;
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Could not persist a GPU OCR strike: {ex.Message}");
                return 0;
            }
        }

        /// <summary>A warm-up that passed resets the count, so only consecutive strikes quarantine.</summary>
        public static void ClearStrikes()
        {
            try
            {
                if (!Config.Has(StrikesKey) && !Config.Has(StrikesVersionKey)) return;
                Config.Remove(StrikesKey);
                Config.Remove(StrikesVersionKey);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Could not clear GPU OCR strikes: {ex.Message}");
            }
        }

        public static bool TryConsumeUserNotice() =>
            Interlocked.Exchange(ref _pendingUserNotice, 0) == 1;

        private static void ClearKeys()
        {
            Config.Remove(FlagKey);
            Config.Remove(VersionKey);
            Config.Remove(ReasonKey);
            Config.Remove(TimestampKey);
        }
    }
}
