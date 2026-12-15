// ConfigMigrations v6 (2026-12-05): start with Windows is switched on once for a profile that never chose. The app's
// Config is static and lives in the test run's temporary profile (TestEnvironment); each test starts at migration
// level 5 and restores what it found. Nothing here touches the registry: the migration writes Config only.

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
            // "Turn on" on the card writes the key too; an answer of On with the key gone is not a refusal.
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

            // The player switches it off afterwards: the next start leaves it off.
            AppConfig.Set(Key, false);
            ConfigMigrations.RunAll();
            Assert.IsFalse(AppConfig.Get(Key, true));
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void AChoiceInSettingsOrSetup_IsKept(bool chosen)
        {
            // The checkbox writes the key on a click, either way: the stored shape of a choice.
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
            // What "Nie teraz" and "Nie pytaj wiecej" leave in Config.json, among other features' answers.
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
