// Enable Windows startup only for profiles without a saved choice.
// This migration updates the shared test Config without touching the registry.

using AppConfig = GI_Subtitles.Core.Config.Config;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Notices.WhatsNew;
using GI_Subtitles.Services.Startup;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    [TestClass]
    [DoNotParallelize]
    public class ConfigMigrationsStartWithWindowsTests
    {
        private const string Key = WindowsStartup.SettingKey;
        private const string AnswersKey = ConfigWhatsNewMemory.AnswersKey;
        private const string VersionKey = "ConfigMigrationVersion";

        private bool _hadKey, _value, _hadAnswers, _hadVersion;
        private string[] _answers;
        private int _version;

        [TestInitialize]
        public void SetUp()
        {
            _hadKey = AppConfig.Has(Key);
            _value = AppConfig.Get(Key, false);
            _hadAnswers = AppConfig.Has(AnswersKey);
            _answers = AppConfig.Get<string[]>(AnswersKey, null);
            _hadVersion = AppConfig.Has(VersionKey);
            _version = AppConfig.Get<int>(VersionKey, 0);
            AppConfig.Remove(Key);
            AppConfig.Remove(AnswersKey);
            AppConfig.Set(VersionKey, 5);
        }

        [TestCleanup]
        public void TearDown()
        {
            if (_hadKey) AppConfig.Set(Key, _value); else AppConfig.Remove(Key);
            if (_hadAnswers) AppConfig.Set(AnswersKey, _answers); else AppConfig.Remove(AnswersKey);
            if (_hadVersion) AppConfig.Set(VersionKey, _version); else AppConfig.Remove(VersionKey);
        }

        [TestMethod]
        public void TheRule_OnOnlyWhereNothingWasEverSaid()
        {
            Assert.IsTrue(ConfigMigrations.ShouldTurnOnStartWithWindows(keyExists: false, newsCardAnswer: null));
            // A saved “Turn on” answer still counts as consent if the setting key disappears.
            Assert.IsTrue(ConfigMigrations.ShouldTurnOnStartWithWindows(false, WhatsNewAnswer.On));
            Assert.IsFalse(ConfigMigrations.ShouldTurnOnStartWithWindows(false, WhatsNewAnswer.Later));
            Assert.IsFalse(ConfigMigrations.ShouldTurnOnStartWithWindows(false, WhatsNewAnswer.Never));
            foreach (WhatsNewAnswer? a in new WhatsNewAnswer?[] { null, WhatsNewAnswer.On, WhatsNewAnswer.Later, WhatsNewAnswer.Never })
                Assert.IsFalse(ConfigMigrations.ShouldTurnOnStartWithWindows(true, a), "a key that exists is a choice");
        }

        [TestMethod]
        public void NeverChosen_IsSwitchedOn_Once()
        {
            ConfigMigrations.RunAll();

            Assert.IsTrue(AppConfig.Has(Key));
            Assert.IsTrue(AppConfig.Get(Key, false));
            Assert.AreEqual(6, AppConfig.Get<int>(VersionKey, 0));

            AppConfig.Set(Key, false);
            ConfigMigrations.RunAll();
            Assert.IsFalse(AppConfig.Get(Key, true));
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void AChoiceInSettingsOrSetup_IsKept(bool chosen)
        {
            AppConfig.Set(Key, chosen);

            ConfigMigrations.RunAll();

            Assert.AreEqual(chosen, AppConfig.Get(Key, !chosen));
            Assert.AreEqual(6, AppConfig.Get<int>(VersionKey, 0));
        }

        [TestMethod]
        [DataRow("start-with-windows=later")]
        [DataRow("start-with-windows=never")]
        public void DeclinedOnTheNewsCard_StaysOff_AndTheKeyStaysAbsent(string stored)
        {
            // Stored answers for “Not now” and “Don't ask again” share the file with other features.
            AppConfig.Set(AnswersKey, new[] { "stamina-notice=on", stored });

            ConfigMigrations.RunAll();

            Assert.IsFalse(AppConfig.Has(Key));
            Assert.IsFalse(AppConfig.Get(Key, false));
            Assert.AreEqual(6, AppConfig.Get<int>(VersionKey, 0));
        }

        [TestMethod]
        public void AnotherFeaturesRefusal_DoesNotCount()
        {
            AppConfig.Set(AnswersKey, new[] { "show-in-recordings=never", "stamina-notice=later" });

            ConfigMigrations.RunAll();

            Assert.IsTrue(AppConfig.Get(Key, false));
        }

        [TestMethod]
        public void RunAgainFromTheSameLevel_ChangesNothing()
        {
            ConfigMigrations.RunAll();
            AppConfig.Set(VersionKey, 5);
            ConfigMigrations.RunAll();
            Assert.IsTrue(AppConfig.Get(Key, false));
        }
    }
}
