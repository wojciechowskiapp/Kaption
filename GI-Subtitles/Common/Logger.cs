using GI_Subtitles.Core.Config;
using GI_Subtitles.Core.Logging;

namespace GI_Subtitles.Common
{
    public static class Logger
    {
        public static log4net.ILog Log = log4net.LogManager.GetLogger("LogFileAppender");

        // In a single-file release the entry assembly lives inside Kaption.exe,
        // so log4net cannot locate the config by attribute.
        internal static void ConfigureFromFile() =>
            log4net.Config.XmlConfigurator.ConfigureAndWatch(
                log4net.LogManager.GetRepository(),
                new System.IO.FileInfo(System.IO.Path.Combine(System.AppContext.BaseDirectory, "Kaption.dll.config")));

        // Guard interpolated debug messages here.
        // Otherwise each frame allocates a string before log4net checks the level.
        public static bool IsDebugEnabled => Log.IsDebugEnabled;

        // Mark game text and names on one line so diagnostic bundles can omit them.
        // Log only lengths at Warn or Error because crash reports can include these messages.
        public static string Dialogue(string message) => Services.Diagnostics.DialogueRecords.Mark
            + message?.Replace("\r", "", System.StringComparison.Ordinal).Replace("\n", " / ", System.StringComparison.Ordinal);

        public static void RegisterInMemoryAppender()
        {
            var appender = new InMemoryAppender();
            appender.ActivateOptions();
            var hierarchy = (log4net.Repository.Hierarchy.Hierarchy)log4net.LogManager.GetRepository();
            hierarchy.Root.AddAppender(appender);
        }

        // Initialize crash reporting first. The appender checks consent on every Error and Fatal event.
        public static void RegisterSentryAppender()
        {
            var appender = new SentryAppender();
            appender.ActivateOptions();
            var hierarchy = (log4net.Repository.Hierarchy.Hierarchy)log4net.LogManager.GetRepository();
            hierarchy.Root.AddAppender(appender);
        }

        // Must match the rolling file appender in app.config.
        private const string FileAppenderName = "LogFileAppender";

        private static readonly log4net.Core.Level DefaultFileThreshold = log4net.Core.Level.Info;

        // Reapply the player's LogLevel whenever log4net reloads its
        // configuration or the override is lost.
        public static void ApplyConfiguredLevel()
        {
            string raw = Config.Get<string>("LogLevel", null);
            var repo = (log4net.Repository.Hierarchy.Hierarchy)log4net.LogManager.GetRepository();

            if (string.IsNullOrWhiteSpace(raw))
            {
#if DEBUG
                ApplyLevel(repo, log4net.Core.Level.Debug, DefaultFileThreshold);
#else
                ApplyLevel(repo, log4net.Core.Level.Info, DefaultFileThreshold);
#endif
                return;
            }

            var level = repo.LevelMap[raw.Trim()];
            if (level == null)
            {
                Log.Warn($"Logger: ignoring unknown LogLevel '{raw}'. Valid: ALL, DEBUG, INFO, WARN, ERROR, FATAL, OFF.");
                return;
            }

            // An explicit LogLevel applies to both memory and disk.
            ApplyLevel(repo, level, level);
            Log.Info($"Logger: level overridden to {level.Name} via Config.LogLevel.");
        }

        // Changes take effect immediately but cannot recover startup
        // messages logged at the default level.
        public static void SetDetailedLogging(bool enabled)
        {
            Config.Set("LogLevel", enabled ? "DEBUG" : "");
            ApplyConfiguredLevel();
        }

        public static bool IsDetailedLoggingEnabled()
        {
            var repo = (log4net.Repository.Hierarchy.Hierarchy)log4net.LogManager.GetRepository();
            var appender = FindFileAppender(repo);
            var threshold = appender?.Threshold ?? repo.Root.Level;
            return threshold != null && threshold <= log4net.Core.Level.Debug;
        }

        private static void ApplyLevel(
            log4net.Repository.Hierarchy.Hierarchy repo,
            log4net.Core.Level rootLevel,
            log4net.Core.Level fileThreshold)
        {
            // log4net checks the root first. A stricter root would
            // discard records before they reach the file.
            repo.Root.Level = rootLevel != null && rootLevel <= fileThreshold
                ? rootLevel
                : fileThreshold;

            var appender = FindFileAppender(repo);
            if (appender != null) appender.Threshold = fileThreshold;

            repo.RaiseConfigurationChanged(System.EventArgs.Empty);
        }

        private static log4net.Appender.AppenderSkeleton FindFileAppender(
            log4net.Repository.Hierarchy.Hierarchy repo)
        {
            foreach (var appender in repo.Root.Appenders)
            {
                if (appender is log4net.Appender.RollingFileAppender rolling &&
                    string.Equals(rolling.Name, FileAppenderName, System.StringComparison.Ordinal))
                {
                    return rolling;
                }
            }
            return null;
        }
    }
}
