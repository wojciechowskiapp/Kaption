// Logging changes must take effect without restarting.
// Restore process-wide log4net and Config state afterward.

using AppLogger = GI_Subtitles.Common.Logger;
using GI_Subtitles.Core.Config;
using log4net.Core;
using log4net.Repository.Hierarchy;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    [TestClass]
    public class LoggerLevelSwitchTests
    {
        private string _originalLogLevel;
        private log4net.Appender.RollingFileAppender _temporaryAppender;

        [TestInitialize]
        public void SetUp()
        {
            _originalLogLevel = Config.Get<string>("LogLevel", null);

            // The CI test host lacks a log4net section, so supply a temporary appender there.
            if (FileAppender() == null)
            {
                _temporaryAppender = new log4net.Appender.RollingFileAppender
                {
                    Name = "LogFileAppender",
                    File = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "kaption-leveltest.log"),
                    AppendToFile = true,
                    Layout = new log4net.Layout.PatternLayout("%message%newline"),
                    Threshold = Level.Info,
                };
                _temporaryAppender.ActivateOptions();
                Repo.Root.AddAppender(_temporaryAppender);
            }
        }

        [TestCleanup]
        public void TearDown()
        {
            if (_temporaryAppender != null)
            {
                Repo.Root.RemoveAppender(_temporaryAppender);
                _temporaryAppender.Close();
                _temporaryAppender = null;
            }

            Config.Set("LogLevel", _originalLogLevel ?? "");
            AppLogger.ApplyConfiguredLevel();
        }

        // log4net chooses a repository per calling assembly. Query the one that owns Logger.
        private static Hierarchy Repo =>
            (Hierarchy)log4net.LogManager.GetRepository(typeof(AppLogger).Assembly);

        private static log4net.Appender.AppenderSkeleton FileAppender()
        {
            foreach (var appender in Repo.Root.Appenders)
            {
                if (appender is log4net.Appender.RollingFileAppender rolling &&
                    rolling.Name == "LogFileAppender")
                {
                    return rolling;
                }
            }
            return null;
        }

        private static log4net.Appender.AppenderSkeleton RequireFileAppender()
        {
            var appender = FileAppender();
            if (appender == null)
            {
                Assert.Inconclusive("No file appender configured in this test host.");
            }
            return appender;
        }

        [TestMethod]
        public void SetDetailedLogging_On_TakesEffectWithoutRestart()
        {
            AppLogger.SetDetailedLogging(true);

            Assert.IsTrue(AppLogger.IsDetailedLoggingEnabled(),
                "Detailed logging did not report as enabled immediately after being switched on.");
            Assert.IsTrue(Repo.Root.Level <= Level.Debug,
                $"Root level is {Repo.Root.Level}; debug records would still be dropped, "
                + "so the switch did not take effect live.");
        }

        [TestMethod]
        public void SetDetailedLogging_Off_ReturnsTheFileToInfo()
        {
            AppLogger.SetDetailedLogging(true);
            AppLogger.SetDetailedLogging(false);

            Assert.IsFalse(AppLogger.IsDetailedLoggingEnabled());

#if DEBUG
            Assert.AreEqual(Level.Debug, Repo.Root.Level);
#else
            Assert.AreEqual(Level.Info, Repo.Root.Level);
#endif
            var appender = RequireFileAppender();
            Assert.AreEqual(Level.Info, appender.Threshold,
                "Turning detailed logging off should put the on-disk log back to INFO.");
        }

        [TestMethod]
        public void SetDetailedLogging_Toggling_IsIdempotent()
        {
            AppLogger.SetDetailedLogging(true);
            AppLogger.SetDetailedLogging(true);
            Assert.IsTrue(AppLogger.IsDetailedLoggingEnabled());

            AppLogger.SetDetailedLogging(false);
            AppLogger.SetDetailedLogging(false);
            Assert.IsFalse(AppLogger.IsDetailedLoggingEnabled());
        }

        [TestMethod]
        public void RootLevel_NeverSitsAboveTheFileThreshold()
        {
            // log4net checks the root before the appender. A higher root threshold silently loses diagnostic history.
            foreach (bool detailed in new[] { true, false, true })
            {
                AppLogger.SetDetailedLogging(detailed);

                var appender = RequireFileAppender();
                Assert.IsTrue(Repo.Root.Level <= appender.Threshold,
                    $"Root level {Repo.Root.Level} is above the file threshold {appender.Threshold}; " +
                    "records between the two would be dropped before reaching any appender.");
            }
        }

        [TestMethod]
        public void ApplyConfiguredLevel_UnknownValue_IsIgnored()
        {
            AppLogger.SetDetailedLogging(false);
            var before = Repo.Root.Level;

            Config.Set("LogLevel", "NOT_A_LEVEL");
            AppLogger.ApplyConfiguredLevel();

            Assert.AreEqual(before, Repo.Root.Level,
                "A typo in Config.json should leave the configured default in force, not change the level.");
        }
    }
}
